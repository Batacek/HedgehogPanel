using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Checks every session cookie against its stored session, the account it belongs to and the
/// session settings. The cookie only proves what was true at sign-in; it is refused, and removed
/// from the browser, when its session was signed out or is not stored, and the session ends here
/// when its account has since been deleted, locked or changed (password, username, membership
/// in the admin group), when it is older than the session lifetime set now, when it stays
/// signed in although that is no longer allowed for the account, or when it does not stay signed
/// in and was not used for the idle timeout set now. API requests that are not allowed get a
/// status code instead of a redirect. Everything else the cookie handler does stays as it was.
/// </summary>
public sealed class SessionCookieEvents : CookieAuthenticationEvents
{
    /// <summary>How exactly the time a session was last used is kept; more would be a write per request.</summary>
    public static readonly TimeSpan LastSeenInterval = TimeSpan.FromMinutes(1);

    // The HttpContext.Items entry of a request whose session could not be checked.
    private const string UncheckedItem = "session-unchecked";

    private readonly IAccountRepository _accounts;
    private readonly IUserSessionRepository _sessions;
    private readonly IPanelSettings _settings;
    private readonly SecurityEventThrottle _throttle;
    private readonly TimeProvider _time;

    // When a session was used, until the database has it: writing it may take a while or fail, and
    // that must not sign out someone who is using the panel. At most one entry for each session.
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _unrecordedUse = new();

    // Made with the instance, which the application's own container creates, so security
    // events go to that application's database.
    private readonly ILoggerService _logger;

    public SessionCookieEvents(IAccountRepository accounts, IUserSessionRepository sessions, IPanelSettings settings, SecurityEventThrottle throttle, TimeProvider time)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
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

        if (!SessionPolicy.TryParseStarted(principal!.FindFirst(SessionPolicy.StartedClaimType)?.Value, out var started)
            || !Guid.TryParse(principal.FindFirst(SessionPolicy.IdClaimType)?.Value, out var sessionId))
        {
            // A cookie from before sessions had a lifetime or were stored.
            await EndAsync(context, id, "outdated");
            return;
        }

        var now = _time.GetUtcNow();
        if (now >= SessionPolicy.EndsAt(started, _settings))
        {
            // The lifetime was shortened since sign-in; the cookie itself would have lasted longer.
            await EndAsync(context, id, "session too old", sessionId);
            return;
        }

        // Before reading the database: an entry goes only after the time is there, so one of them has it.
        _unrecordedUse.TryGetValue(sessionId, out var unrecordedUse);
        AccountSessionState? state;
        try
        {
            state = await _accounts.GetSessionStateAsync(id, sessionId);
        }
        catch (Exception ex)
        {
            // Without the database nothing can be checked. This request goes on as signed out,
            // but the cookie stays, so an outage does not sign everyone out.
            _logger.Warning(ex, "Could not check the session of user {UserId}; the request is treated as signed out.", id);
            context.HttpContext.Items[UncheckedItem] = true;
            context.RejectPrincipal();
            return;
        }

        var persistent = principal.FindFirst(SessionPolicy.PersistentClaimType)?.Value == "true";

        if (state is null)
            await EndAsync(context, id, "account deleted");
        else if (state.Session is not { } session)
            // Never stored for this account, or deleted since: nothing says the session may go on.
            await EndAsync(context, id, "unknown session");
        else if (session.Revoked)
            await EndAsync(context, id, session.RevokedReason ?? "revoked");
        else if (state.PasswordHash.StartsWith(DefaultAccounts.LockedHashPrefix, StringComparison.Ordinal))
            await EndAsync(context, id, "account locked", sessionId);
        else if (!SessionStamp.Matches(stamp, state))
            await EndAsync(context, id, "account changed", sessionId);
        else if (persistent && !SessionPolicy.MayStaySignedIn(_settings, state))
            await EndAsync(context, id, "stay signed in not allowed", sessionId);
        else if (!persistent && SessionPolicy.IsIdleTooLong(LastUse(session, unrecordedUse), now, _settings))
            await EndAsync(context, id, "inactive", sessionId);
        else if (now - session.LastSeenAt >= LastSeenInterval)
            // Not awaited: the request does not depend on it.
            _ = TouchAsync(sessionId, now);

        // For this request only; the cookie stays as it is.
        if (context.Principal is { } accepted && state is not null && AdministratorRights.AreWithheld(_settings, state))
            context.ReplacePrincipal(AdministratorRights.Withhold(accepted));
    }

    /// <summary>An API request gets 401, which a script can tell from success; a page request goes to the sign-in page.</summary>
    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (!IsApi(context.HttpContext)) return base.RedirectToLogin(context);

        if (!context.HttpContext.Items.ContainsKey(UncheckedItem))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        // Not 401: the session may well go on. Someone signing out during an outage would
        // otherwise be told that they are signed out, while the cookie works again after it.
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "30";
        return context.Response.WriteAsJsonAsync(new { error = "The service is temporarily unavailable. Please try again later." });
    }

    /// <summary>An API request without the right gets 403; there is no page to send it to.</summary>
    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (!IsApi(context.HttpContext)) return base.RedirectToAccessDenied(context);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    private static bool IsApi(HttpContext http) => http.Request.Path.StartsWithSegments("/api");

    /// <summary>
    /// The latest time the session may have been used. A request within a minute of the recorded
    /// one is not recorded, so that minute counts for the user: the session ends up to a minute
    /// late, never early.
    /// </summary>
    private static DateTimeOffset LastUse(StoredSession session, DateTimeOffset unrecorded)
    {
        var recorded = session.LastSeenAt + LastSeenInterval;
        return recorded > unrecorded ? recorded : unrecorded;
    }

    private async Task TouchAsync(Guid sessionId, DateTimeOffset now)
    {
        _unrecordedUse[sessionId] = now;
        try
        {
            await _sessions.TouchAsync(sessionId, now, now - LastSeenInterval);
            // Unless a later request has put its own time there.
            _unrecordedUse.TryRemove(new KeyValuePair<Guid, DateTimeOffset>(sessionId, now));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not record that a session was used.");
        }
    }

    /// <summary>
    /// Refuses the cookie and removes it from the browser. With <paramref name="revoke"/> the
    /// stored session ends too, so that a copy of the cookie stays refused when what ended it,
    /// such as a changed account, is changed back.
    /// </summary>
    private async Task EndAsync(CookieValidatePrincipalContext context, Guid? userId, string reason, Guid? revoke = null)
    {
        context.RejectPrincipal();
        if (userId is { } owner && revoke is { } sessionId)
        {
            try
            {
                await _sessions.RevokeAsync(sessionId, owner, reason, _time.GetUtcNow());
            }
            catch (Exception ex)
            {
                // This request is refused either way, and the next one with the cookie tries again.
                _logger.Warning(ex, "Could not mark a session of user {UserId} as ended.", owner);
            }
        }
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
