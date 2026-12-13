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
/// Checks every session cookie against the account it belongs to. The cookie only proves what
/// was true at sign-in; a session whose account has since been deleted, locked or changed
/// (password, username, membership in the admin group) ends here, and its cookie is removed.
/// Everything else the cookie handler does stays as it was.
/// </summary>
public sealed class SessionCookieEvents : CookieAuthenticationEvents
{
    private readonly IAccountRepository _accounts;

    // Made with the instance, which the application's own container creates, so security
    // events go to that application's database.
    private readonly ILoggerService _logger;

    public SessionCookieEvents(IAccountRepository accounts)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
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

        AccountSessionState? state;
        try
        {
            state = await _accounts.GetSessionStateAsync(id);
        }
        catch (Exception ex)
        {
            // Without the database nothing can be checked. This request goes on as signed out,
            // but the cookie stays, so an outage does not sign everyone out.
            _logger.Warning(ex, "Could not check the session of account {AccountId}; the request is treated as signed out.", id);
            context.RejectPrincipal();
            return;
        }

        if (state is null)
            await EndAsync(context, id, "account deleted");
        else if (state.PasswordHash.StartsWith(DefaultAccounts.LockedHashPrefix, StringComparison.Ordinal))
            await EndAsync(context, id, "account locked");
        else if (!SessionStamp.Matches(stamp, state))
            await EndAsync(context, id, "account changed");
    }

    private async Task EndAsync(CookieValidatePrincipalContext context, Guid? accountId, string reason)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        var http = context.HttpContext;
        _logger.Warning("Ended a session of account {AccountId}: {Reason}.", (object?)accountId ?? "unknown", reason);
        await _logger.LogSecurityEventAsync(new SecurityEvent(
            "Session.Revoked",
            accountId,
            null,
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            http.Request.Headers["User-Agent"],
            true,
            new { reason }));
    }
}
