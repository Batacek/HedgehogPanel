using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HedgehogPanel.API.Auth;

public static class AuthEndpoints
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(AuthEndpoints));

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping Auth endpoints...");
        
        // Login API
        endpoints.MapPost("/api/login", async (HttpContext ctx, LoginRequest req, IAccountLockoutService lockoutSvc, IAccountService accountService, IAccountRepository accounts, IUserSessionRepository sessions, IDataProvider dataProvider, HedgehogConfig config) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
            {
                return Results.BadRequest(new { error = "Missing username or password.", lockoutTimeRemaining = (string?)null });
            }
            var username = req.Username.Trim();
            var password = req.Password;
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            // What lockouts count by: the address, or its IPv6 network when those are grouped.
            var client = ClientNetwork.KeyOf(ctx.Connection.RemoteIpAddress, config.Security.RateLimit);

            if (username.Length > 64 || password.Length > PasswordPolicy.MaxLength)
            {
                return Results.BadRequest(new { error = "Invalid credentials.", lockoutTimeRemaining = (string?)null });
            }
            foreach (var ch in username)
            {
                if (!(char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-'))
                {
                    return Results.BadRequest(new { error = "Invalid username format.", lockoutTimeRemaining = (string?)null });
                }
            }

            // Check lockout before authenticating
            if (await lockoutSvc.IsAccountLockedAsync(username, client))
            {
                var remaining = await lockoutSvc.GetLockoutTimeRemainingAsync(username, client);
                var mmss = remaining.HasValue ? FormatTime(remaining.Value) : null;
                Logger.Warning("Login attempt while locked out. User={Username}, IP={IP}, Remaining={Remaining}", username, ip, mmss ?? "unknown");

                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.Login.Blocked",
                    null,
                    null,
                    ip,
                    ctx.Request.Headers["User-Agent"],
                    false,
                    new { username, reason = "Account locked" }
                ));

                return Results.Json(new { error = "Account is temporarily locked due to multiple failed login attempts.", lockoutTimeRemaining = mmss }, statusCode: 423);
            }

            try
            {
                var account = await accountService.AuthenticateAsync(username, password);
                // Read after the password check, which may have upgraded the stored hash. The
                // session is tied to this state and ends when it changes.
                var session = account == null ? null : await accounts.GetSessionStateAsync(account.Guid);
                if (account == null || session == null)
                {
                    throw new UnauthorizedAccessException("Invalid username or password.");
                }
                
                // Warmup cache - fire-and-forget (no await, no wrapper)
                _ = dataProvider.WarmupAsync(account.Guid);

                // A session lasts the lifetime set in the panel from now; it outlives the browser only
                // when the user asked to stay signed in and may.
                var settings = ctx.RequestServices.GetRequiredService<IPanelSettings>();
                var started = ctx.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                var staySignedIn = req.StaySignedIn == true && SessionPolicy.MayStaySignedIn(settings, session);

                // Stored before the cookie is made: if that fails, nobody is signed in. A session
                // this browser already has ends with it, since its cookie is replaced and nobody
                // could sign it out any more.
                var sessionId = Guid.NewGuid();
                Guid? replaced = Guid.TryParse(ctx.User.FindFirst(SessionPolicy.IdClaimType)?.Value, out var current) ? current : null;
                await sessions.StartAsync(
                    new NewUserSession(sessionId, account.Guid, started, staySignedIn, ip, ctx.Request.Headers.UserAgent), replaced);

                var claims = new List<Claim>
                {
                    // FullName is empty, never null, for an account without names, such as one from the setup.
                    new Claim(ClaimTypes.Name, string.IsNullOrWhiteSpace(account.FullName) ? account.Username : account.FullName),
                    new Claim(ClaimTypes.NameIdentifier, account.Guid.ToString()),
                    new Claim("username", account.Username),
                    new Claim("guid", account.Guid.ToString()),
                    new Claim(SessionStamp.ClaimType, SessionStamp.Of(session)),
                    new Claim(SessionPolicy.IdClaimType, sessionId.ToString()),
                    new Claim(SessionPolicy.StartedClaimType, SessionPolicy.FormatStarted(started)),
                    new Claim(SessionPolicy.PersistentClaimType, staySignedIn ? "true" : "false")
                };
                
                // The role comes from the same state as the stamp, so the two always agree.
                if (session.IsAdmin)
                {
                    claims.Add(new Claim(ClaimTypes.Role, "Admin"));
                }

                // Issue cookie auth
                var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
                var principal = new ClaimsPrincipal(identity);
                var authProps = new AuthenticationProperties
                {
                    IsPersistent = staySignedIn,
                    IssuedUtc = started,
                    ExpiresUtc = SessionPolicy.EndsAt(started, settings),
                    // A fixed end: using the session does not move it.
                    AllowRefresh = false
                };
                await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, authProps);

                // Reset failed attempts after success
                await lockoutSvc.ResetFailedAttemptsAsync(username, client);
                Logger.Information("User {Username} authenticated successfully from {IP}.", username, ip);

                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.Login.Success",
                    account.Guid,
                    null,
                    ip,
                    ctx.Request.Headers["User-Agent"],
                    true,
                    new { authMethod = "password" }
                ));

                // The session lives only in the HttpOnly cookie, so nothing in the response body
                // can be read and carried off by a script on the page.
                return Results.Ok(new { success = true, staySignedIn, lockoutTimeRemaining = (string?)null });
            }
            catch (UnauthorizedAccessException)
            {
                Logger.Warning("Failed to authenticate user {Username} from {IP}.", username, ip);
                
                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.Login.Failed",
                    null,
                    null,
                    ip,
                    ctx.Request.Headers["User-Agent"],
                    false,
                    new { username, failureReason = "Invalid credentials", authMethod = "password" }
                ));

                await lockoutSvc.RecordFailedAttemptAsync(username, client);
                // If now locked, return 423 with remaining
                if (await lockoutSvc.IsAccountLockedAsync(username, client))
                {
                    var remaining = await lockoutSvc.GetLockoutTimeRemainingAsync(username, client);
                    var mmss = remaining.HasValue ? FormatTime(remaining.Value) : null;
                    return Results.Json(new { error = "Account locked due to too many failed attempts.", lockoutTimeRemaining = mmss }, statusCode: 423);
                }
                // Otherwise standard unauthorized
                return Results.Json(new { error = "Invalid username or password.", lockoutTimeRemaining = (string?)null }, statusCode: 401);
            }
        })
        .AllowAnonymous()
        .RequireRateLimiting("LoginRateLimit");

        // What the sign-in form offers, read before anyone is signed in. Whether an account may
        // stay signed in is decided at sign-in; this only says whether anyone may.
        endpoints.MapGet("/api/login/options", (IPanelSettings settings) =>
            Results.Ok(new { staySignedInAllowed = settings.StaySignedInAllowed }))
            .AllowAnonymous();

        // Logout API
        endpoints.MapPost("/api/logout", async (HttpContext ctx, IUserSessionRepository sessions, TimeProvider time) =>
        {
            // Only signed-in users get here, and every accepted cookie names its account and session.
            var username = ctx.User.Identity?.Name ?? "Unknown";
            var userGuid = Guid.Parse(ctx.User.FindFirst("guid")!.Value);
            var sessionId = Guid.Parse(ctx.User.FindFirst(SessionPolicy.IdClaimType)!.Value);
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // The session itself first, so no copy of the cookie works any more. If that fails, the
            // request fails and the browser keeps its cookie, to try again.
            await sessions.RevokeAsync(sessionId, userGuid, "logout", time.GetUtcNow());
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            Logger.Information("User {Username} logged out.", username);

            await Logger.LogSecurityEventAsync(new SecurityEvent(
                "User.Logout",
                userGuid,
                null,
                ip,
                ctx.Request.Headers["User-Agent"],
                true
            ));

            return Results.Ok(new { success = true });
        });

        // Who am I
        endpoints.MapGet("/api/me", async (HttpContext ctx, IPanelModeProvider panelMode, ILocalIdRegistry localIds) =>
        {
            if (ctx.User?.Identity?.IsAuthenticated == true)
            {
                var username = ctx.User.FindFirst("username")?.Value
                               ?? ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                               ?? ctx.User.Identity?.Name
                               ?? string.Empty;
                var displayName = ctx.User.FindFirst(ClaimTypes.Name)?.Value
                                  ?? (!string.IsNullOrWhiteSpace(username) ? username : "User");
                var isAdmin = ctx.User.IsInRole("Admin") || ctx.User.Claims.Any(c => c.Type == ClaimTypes.Role && c.Value == "Admin");
                Logger.Debug("Retrieved info for user {Username}.", username);
                var localId = await LoadOwnAddressAsync(ctx, localIds);
                // The mode lets the app warn that it runs as a demo.
                return Results.Ok(new
                {
                    username, displayName, isAdmin, mode = panelMode.Mode.ToString(),
                    localId = localId?.LocalId, localDn = localId?.LocalDn
                });
            }
            Logger.Warning("Unauthenticated request to /api/me.");
            return Results.Unauthorized();
        }).RequireAuthorization();

        return endpoints;
    }

    /// <summary>The user's own short address; none when it cannot be read.</summary>
    private static async Task<UserLocalId?> LoadOwnAddressAsync(HttpContext ctx, ILocalIdRegistry localIds)
    {
        if (!Guid.TryParse(ctx.User.FindFirst("guid")?.Value, out var userGuid)) return null;
        try
        {
            return await localIds.GetUserAsync(userGuid);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to load the short address of user {UserGuid}.", userGuid);
            return null;
        }
    }

    private static string FormatTime(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return $"{(int)span.TotalMinutes:00}:{span.Seconds:00}";
    }

    public record LoginRequest(string Username, string Password, bool? StaySignedIn = null);
}