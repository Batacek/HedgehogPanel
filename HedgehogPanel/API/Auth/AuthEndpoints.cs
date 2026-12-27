using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Extensions;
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
    public const string CodeRateLimitPolicy = "CodeRateLimit";

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(AuthEndpoints));

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping Auth endpoints...");
        
        // Login API
        endpoints.MapPost("/api/login", async (HttpContext ctx, LoginRequest req, IAccountLockoutService lockoutSvc, IAccountService accountService, IAccountRepository accounts, TrustedClients trustedClients, PendingSignIns pendingSignIns, IPanelSettings settings, HedgehogConfig config) =>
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

            // The attempt counts from here on, before the password is checked, and is taken back at the
            // end unless the password was wrong.
            var slowsDown = settings.Lockout.Mode == LockoutMode.Delay;
            var trust = await trustedClients.FindAsync(ctx, username, client);
            using var attempt = lockoutSvc.TryBegin(username, client, trust.KnownAddress, trust.Device, out var refusedFor);
            if (attempt is null)
            {
                Logger.Warning("Login attempt while locked out. User={Username}, IP={IP}, Remaining={Remaining}", username, ip, FormatTime(refusedFor));

                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.Login.Blocked",
                    null,
                    null,
                    ip,
                    ctx.Request.Headers["User-Agent"],
                    false,
                    new { username, reason = slowsDown ? "Too soon after failed attempts" : "Account locked" }
                ));

                return Wait(ctx, slowsDown
                    ? "Too many failed login attempts. Please wait before you try again."
                    : "Account is temporarily locked due to multiple failed login attempts.", refusedFor, slowsDown);
            }

            try
            {
                var authenticated = await accountService.AuthenticateAsync(username, password);
                var state = authenticated == null ? null : await accounts.GetSessionStateAsync(authenticated.Account.Guid);
                if (authenticated == null || state == null)
                {
                    throw new UnauthorizedAccessException("Invalid username or password.");
                }
                var account = authenticated.Account;
                // The session is tied to this state and ends when it changes: with the hash the password
                // was checked against, which need not be the one stored by now.
                state = state with { PasswordHash = authenticated.PasswordHash };

                if (state.TwoFactorId != null)
                {
                    // Half of a sign-in: no session, the client is not known by it, and earlier failures stay.
                    pendingSignIns.Begin(ctx, state, req.StaySignedIn == true);
                    Logger.Information("The password for user {Username} from {IP} was right; a code is needed too.", username, ip);
                    return Results.Ok(new { success = false, twoFactorRequired = true, lockoutTimeRemaining = (string?)null });
                }

                if (await SignInAsync(ctx, account, state, req.StaySignedIn == true, client, "password", attempt) is not { } session)
                {
                    // The password, two-factor authentication or whether the account is an administrator changed during the sign-in.
                    throw new UnauthorizedAccessException("Invalid username or password.");
                }

                // The session lives only in the HttpOnly cookie, so nothing in the response body
                // can be read and carried off by a script on the page.
                return Results.Ok(new { success = true, staySignedIn = session.Persistent, lockoutTimeRemaining = (string?)null });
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

                // If now locked, return 423 with remaining
                if (await attempt.FailAsync() is { } wait)
                {
                    return Wait(ctx, slowsDown
                        ? "Invalid username or password. Please wait before you try again."
                        : "Account locked due to too many failed attempts.", wait, slowsDown);
                }
                // Otherwise standard unauthorized
                return Results.Json(new { error = "Invalid username or password.", lockoutTimeRemaining = (string?)null }, statusCode: 401);
            }
        })
        .AllowAnonymous()
        .NoStore()
        .RequireHttps()
        .RequireRateLimiting("LoginRateLimit");

        // The second step for an account with two-factor authentication. The cookie of the first one
        // stands for the password; everything else is looked up and compared again.
        endpoints.MapPost("/api/login/two-factor", async (HttpContext ctx, CodeRequest? req, PendingSignIns pendingSignIns, IAccountRepository accounts,
            ITwoFactorRepository twoFactor, TrustedClients trustedClients, IAccountLockoutService lockoutSvc, TimeProvider time, HedgehogConfig config) =>
        {
            IResult Expired()
            {
                pendingSignIns.End(ctx);
                return Results.Json(new { error = "Your sign-in has expired. Enter your password again.", failure = "SignInExpired" },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (pendingSignIns.Find(ctx) is not { } pending) return Expired();
            var state = await accounts.GetSessionStateAsync(pending.AccountId);
            var account = await accounts.GetByGuidAsync(pending.AccountId);
            // Deleted, locked or changed since the password was checked, or two-factor authentication was turned off.
            if (state?.TwoFactorId is null || account is null || !SessionStamp.Matches(pending.Stamp, state)) return Expired();

            var client = ClientNetwork.KeyOf(ctx.Connection.RemoteIpAddress, config.Security.RateLimit);
            var trust = await trustedClients.FindAsync(ctx, state.Username, client);
            if (CodeAnswers.Read(req?.Code, trust, client, time.GetUtcNow()) is not { } code) return CodeAnswers.NotACode();

            var check = await twoFactor.CheckAsync(state, code);
            if (check.Outcome == CodeOutcome.AccountChanged) return Expired();
            if (check.Outcome != CodeOutcome.Right)
                return await CodeAnswers.RefuseAsync(ctx, Logger, state, check, "signing in", StatusCodes.Status401Unauthorized);

            if (check.IsRecoveryCode)
            {
                Logger.Warning("User {Username} used a recovery code; {Left} are left.", state.Username, check.RecoveryCodesLeft ?? 0);
                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.TwoFactor.RecoveryCodeUsed",
                    state.Id,
                    null,
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    ctx.Request.Headers["User-Agent"],
                    true,
                    new { username = state.Username, recoveryCodesLeft = check.RecoveryCodesLeft }
                ));
            }

            // Wrong passwords of this client are forgiven now, not in the first step. None when somebody
            // else locked the account meanwhile: this sign-in no longer has anything to do with that.
            using var attempt = lockoutSvc.TryBegin(state.Username, client, trust.KnownAddress, trust.Device, out _);
            var method = check.IsRecoveryCode ? "password and recovery code" : "password and code";
            if (await SignInAsync(ctx, account, state, pending.StaySignedIn, client, method, attempt) is not { } session) return Expired();

            pendingSignIns.End(ctx);
            return Results.Ok(new { success = true, staySignedIn = session.Persistent, recoveryCodesLeft = check.RecoveryCodesLeft });
        })
        .AllowAnonymous()
        .NoStore()
        .RequireHttps()
        .RequireRateLimiting(CodeRateLimitPolicy);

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
        endpoints.MapGet("/api/me", async (HttpContext ctx, IPanelModeProvider panelMode, ILocalIdRegistry localIds, PasswordPolicy passwordPolicy,
            ITwoFactorRepository twoFactor, TimeProvider time) =>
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
                var twoFactorStatus = await twoFactor.GetStatusAsync(Guid.Parse(ctx.User.FindFirst("guid")!.Value), time.GetUtcNow());
                // The mode lets the app warn that it runs as a demo; the minimum is for the forms that set a password.
                return Results.Ok(new
                {
                    username, displayName, isAdmin, mode = panelMode.Mode.ToString(),
                    localId = localId?.LocalId, localDn = localId?.LocalDn,
                    passwordMinLength = passwordPolicy.MinLength,
                    // A member of the admin group who gets the rights only with two-factor authentication.
                    adminRightsWithheld = ctx.User.HasClaim(c => c.Type == AdministratorRights.WithheldClaimType),
                    // Null while it is off. The rest is what its owner should know without looking for it.
                    twoFactor = twoFactorStatus == null ? null : new
                    {
                        recoveryCodesLeft = twoFactorStatus.RecoveryCodesLeft,
                        fewRecoveryCodes = twoFactorStatus.RecoveryCodesLeft <= RecoveryCodes.Few,
                        wrongCodes = twoFactorStatus.WrongCodes,
                        lastWrongCodeAt = twoFactorStatus.LastWrongCodeAt
                    }
                });
            }
            Logger.Warning("Unauthenticated request to /api/me.");
            return Results.Unauthorized();
        }).RequireAuthorization();

        return endpoints;
    }

    /// <summary>
    /// Signs somebody in who has shown everything the account asks for: starts the session, forgets the
    /// failures of <paramref name="attempt"/>, makes the client known and records it.
    /// </summary>
    /// <returns>The session, or null when the account is no longer as <paramref name="state"/> says and nothing happened.</returns>
    private static async Task<NewUserSession?> SignInAsync(
        HttpContext ctx, Account account, AccountSessionState state, bool staySignedIn, string client, string authMethod, ISignInAttempt? attempt)
    {
        var services = ctx.RequestServices;
        var settings = services.GetRequiredService<IPanelSettings>();

        // Warmup cache - fire-and-forget (no await, no wrapper)
        _ = services.GetRequiredService<IDataProvider>().WarmupAsync(account.Guid);

        // A session lasts the lifetime set in the panel from now; it outlives the browser only
        // when the user asked to stay signed in and may.
        var session = SessionCookie.NewSession(ctx, account.Guid, staySignedIn && SessionPolicy.MayStaySignedIn(settings, state),
            services.GetRequiredService<TimeProvider>());

        // Stored before the cookie is made: if that fails, nobody is signed in. A session
        // this browser already has ends with it, since its cookie is replaced and nobody
        // could sign it out any more.
        Guid? replaced = Guid.TryParse(ctx.User.FindFirst(SessionPolicy.IdClaimType)?.Value, out var current) ? current : null;
        if (!await services.GetRequiredService<IUserSessionRepository>().StartAsync(session, state, replaced)) return null;

        // FullName is empty, never null, for an account without names, such as one from the setup.
        await SessionCookie.IssueAsync(ctx, string.IsNullOrWhiteSpace(account.FullName) ? account.Username : account.FullName,
            state, session, settings);

        // Reset failed attempts after success
        attempt?.Succeed();
        await services.GetRequiredService<TrustedClients>().RememberAsync(ctx, state, client);
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        Logger.Information("User {Username} authenticated successfully from {IP}.", state.Username, ip);

        await Logger.LogSecurityEventAsync(new SecurityEvent(
            "User.Login.Success",
            account.Guid,
            null,
            ip,
            ctx.Request.Headers["User-Agent"],
            true,
            new { authMethod }
        ));
        return session;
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

    /// <summary>
    /// Refuses a sign-in until <paramref name="wait"/> has passed. The request itself is answered at
    /// once; requests held open would be a way to use up the server.
    /// </summary>
    private static IResult Wait(HttpContext ctx, string error, TimeSpan wait, bool slowedDown)
    {
        ctx.Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString("0", CultureInfo.InvariantCulture);
        return Results.Json(new { error, lockoutTimeRemaining = FormatTime(wait), slowedDown }, statusCode: 423);
    }

    private static string FormatTime(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        // Whole seconds, and never too few: an attempt before the time is over would be refused again.
        span = TimeSpan.FromSeconds(Math.Ceiling(span.TotalSeconds));
        return $"{(int)span.TotalMinutes:00}:{span.Seconds:00}";
    }

    public record LoginRequest(string Username, string Password, bool? StaySignedIn = null);
    public record CodeRequest(string? Code);
}