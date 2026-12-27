using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;

namespace HedgehogPanel.API.Auth;

/// <summary>
/// The session a browser gets and its cookie, made the same way whether somebody signs in, changes
/// their own password or turns two-factor authentication on or off.
/// </summary>
internal static class SessionCookie
{
    /// <summary>A session that starts now, for the browser that sent the request.</summary>
    public static NewUserSession NewSession(HttpContext ctx, Guid userId, bool persistent, TimeProvider time) =>
        new(Guid.NewGuid(), userId, time.GetUtcNow(), persistent,
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", ctx.Request.Headers.UserAgent);

    /// <summary>
    /// Gives the browser the cookie of <paramref name="session"/>, which has to be stored already:
    /// if storing it fails, nobody is signed in.
    /// </summary>
    /// <param name="ctx">The request to answer.</param>
    /// <param name="displayName">What the panel calls the user.</param>
    /// <param name="account">What the session depends on, as it was when the session was stored.</param>
    /// <param name="session">The stored session.</param>
    /// <param name="settings">Decides how long the cookie lasts.</param>
    public static Task IssueAsync(HttpContext ctx, string displayName, AccountSessionState account, NewUserSession session, IPanelSettings settings)
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, displayName),
            new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new Claim("username", account.Username),
            new Claim("guid", account.Id.ToString()),
            new Claim(SessionStamp.ClaimType, SessionStamp.Of(account)),
            new Claim(SessionPolicy.IdClaimType, session.Id.ToString()),
            new Claim(SessionPolicy.StartedClaimType, SessionPolicy.FormatStarted(session.StartedAt)),
            new Claim(SessionPolicy.PersistentClaimType, session.Persistent ? "true" : "false")
        };

        // The role comes from the same state as the stamp, so the two always agree. Whether it counts
        // is decided on every request, see AdministratorRights.
        if (account.IsAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, AdministratorRights.Role));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var properties = new AuthenticationProperties
        {
            IsPersistent = session.Persistent,
            IssuedUtc = session.StartedAt,
            ExpiresUtc = SessionPolicy.EndsAt(session.StartedAt, settings),
            // A fixed end: using the session does not move it.
            AllowRefresh = false
        };
        return ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), properties);
    }
}
