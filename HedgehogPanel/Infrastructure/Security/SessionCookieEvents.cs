using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Checks every session cookie against the account it belongs to and the session settings. The
/// cookie only proves what was true at sign-in; a session ends here, and its cookie is removed,
/// when its account has since been deleted, locked or changed (password, username, membership
/// in the admin group), when it is older than the session lifetime set now, or when it stays
/// signed in although that is no longer allowed for the account. Everything else the cookie
/// handler does stays as it was.
/// </summary>
public sealed class SessionCookieEvents : CookieAuthenticationEvents
{
    private readonly IAccountRepository _accounts;
    private readonly IPanelSettings _settings;
    private readonly SecurityEventThrottle _throttle;
    private readonly TimeProvider _time;

    // Made with the instance, which the application's own container creates, so security
    // events go to that application's database.
    private readonly ILoggerService _logger;

    public SessionCookieEvents(IAccountRepository accounts, IPanelSettings settings, SecurityEventThrottle throttle, TimeProvider time)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _throttle = throttle ?? throw new ArgumentNullException(nameof(throttle));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = HedgehogLogger.ForContext(typeof(SessionCookieEvents));
    }

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var stamp = principal?.FindFirst(SessionStamp.ClaimType)?.Value;
        if (!Guid.TryParse(principal?.FindFirst("guid")?.Value, out var id) || string.IsNullOrEmpty(stamp))
        {
            // A cookie from before sessions were checked, or one without an account.
            await EndAsync(context, null, "outdated");
            return;
        }

        if (!SessionPolicy.TryParseStarted(principal!.FindFirst(SessionPolicy.StartedClaimType)?.Value, out var started))
        {
            // A cookie from before sessions had a lifetime.
            await EndAsync(context, id, "outdated");
            return;
        }

        if (_time.GetUtcNow() >= SessionPolicy.EndsAt(started, _settings))
        {
            // The lifetime was shortened since sign-in; the cookie itself would have lasted longer.
            await EndAsync(context, id, "session too old");
            return;
        }

        AccountSessionState? state;
        try
        {
            state = await _accounts.GetSessionStateAsync(id);
        }
        catch (Exception ex)
        {
            // Without the database nothing can be checked. This request goes on as signed out,
            // but the cookie stays, so an outage does not sign everyone out.
            _logger.Warning(ex, "Could not check the session of user {UserId}; the request is treated as signed out.", id);
            context.RejectPrincipal();
            return;
        }

        var persistent = principal.FindFirst(SessionPolicy.PersistentClaimType)?.Value == "true";

        if (state is null)
            await EndAsync(context, id, "account deleted");
        else if (state.PasswordHash.StartsWith(DefaultAccounts.LockedHashPrefix, StringComparison.Ordinal))
            await EndAsync(context, id, "account locked");
        else if (!SessionStamp.Matches(stamp, state))
            await EndAsync(context, id, "account changed");
        else if (persistent && !SessionPolicy.MayStaySignedIn(_settings, state))
            await EndAsync(context, id, "stay signed in not allowed");
    }

    private async Task EndAsync(CookieValidatePrincipalContext context, Guid? userId, string reason)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        var http = context.HttpContext;
        var ended = new SecurityEvent(
            "Session.Revoked",
            userId,
            null,
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            http.Request.Headers["User-Agent"],
            true,
            new { reason });

        // An ended cookie can be sent again and again; it is recorded once per user, client and minute.
        if (_throttle.ShouldRecord(ended, userId?.ToString() ?? string.Empty))
        {
            _logger.Warning("Ended a session of user {UserId}: {Reason}.", (object?)userId ?? "unknown", reason);
            await _logger.LogSecurityEventAsync(ended);
        }
    }
}
