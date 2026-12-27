using System;
using System.Security.Claims;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Auth;

/// <summary>What signed-in users do with their own account.</summary>
public static class AccountEndpoints
{
    public const string RateLimitPolicy = "PasswordChangeRateLimit";

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(AccountEndpoints));

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Ends every session of the user, so that nobody who got into the account stays in it, and
        // starts a new one for this browser.
        endpoints.MapPost("/api/account/password", async (HttpContext ctx, ChangePasswordRequest? req, IAccountService accounts,
            PasswordChangeLimiter limiter, IPanelSettings settings, TimeProvider time, SecurityEventThrottle throttle,
            TrustedClients trustedClients, HedgehogConfig config) =>
        {
            if (string.IsNullOrEmpty(req?.CurrentPassword) || string.IsNullOrEmpty(req.NewPassword))
                return Results.BadRequest(new { error = "The current and the new password are required." });

            // Only signed-in users get here, and every accepted cookie names its account and session.
            var userId = Guid.Parse(ctx.User.FindFirst("guid")!.Value);
            var sessionId = Guid.Parse(ctx.User.FindFirst(SessionPolicy.IdClaimType)!.Value);
            var username = ctx.User.FindFirst("username")!.Value;

            SecurityEvent Changed(bool success, object? metadata = null) => new(
                "User.PasswordChanged", userId, null, ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                ctx.Request.Headers["User-Agent"], success, metadata);

            var attempt = limiter.TryBegin(userId, sessionId, out var retryAfter);
            if (attempt is null)
            {
                Logger.Warning("User {Username} may not try to change the password for now: too many wrong current passwords.", username);
                // The limit says nothing about how many of these requests come, so they are not recorded one by one.
                await throttle.LogAsync(Changed(false, new { failureReason = "Too many wrong current passwords" }), userId.ToString());
                ctx.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString("0");
                return Results.Json(new { error = "Too many wrong passwords. Please try again later.", failure = "TooManyAttempts" },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            // Asked now, because the account forgets every client when its password changes.
            var client = ClientNetwork.KeyOf(ctx.Connection.RemoteIpAddress, config.Security.RateLimit);
            var knownBefore = await trustedClients.FindAsync(ctx, username, client);

            // The browser stays signed in the way it was, unless the account may no longer stay signed in.
            var persistent = ctx.User.FindFirst(SessionPolicy.PersistentClaimType)?.Value == "true";
            PasswordChange? change = null;
            try
            {
                change = await accounts.ChangePasswordAsync(userId, req.CurrentPassword, req.NewPassword,
                    state => SessionCookie.NewSession(ctx, userId, persistent && SessionPolicy.MayStaySignedIn(settings, state), time));
            }
            finally
            {
                if (change?.Outcome != PasswordChangeOutcome.WrongPassword) limiter.Forget(attempt);
            }

            var failure = change.Outcome.ToString();
            switch (change.Outcome)
            {
                case PasswordChangeOutcome.Changed:
                    // The cookie of the session that has just ended is replaced; the name shown stays.
                    await SessionCookie.IssueAsync(ctx, ctx.User.FindFirst(ClaimTypes.Name)?.Value ?? username,
                        change.State!, change.Session!, settings);
                    limiter.Reset(userId);
                    // The account has just forgotten every client; this one knows the new password.
                    await trustedClients.RememberAsync(ctx, change.State!, client, change.State!.TwoFactorId is null ? null : knownBefore);
                    Logger.Information("User {Username} changed the password; every other session ended.", username);
                    await Logger.LogSecurityEventAsync(Changed(true));
                    return Results.Ok(new { success = true });

                case PasswordChangeOutcome.NotAcceptable:
                    return Results.BadRequest(new { error = change.Problem, failure });

                case PasswordChangeOutcome.SamePassword:
                    return Results.BadRequest(new { error = "The new password must differ from the current one.", failure });

                case PasswordChangeOutcome.WrongPassword:
                    Logger.Warning("User {Username} gave a wrong current password when changing it.", username);
                    await Logger.LogSecurityEventAsync(Changed(false, new { failureReason = "Wrong current password" }));
                    // Not 401: that would say that the session is over.
                    return Results.BadRequest(new { error = "The current password is wrong.", failure });

                default:
                    await Logger.LogSecurityEventAsync(Changed(false, new { failureReason = "The account changed meanwhile" }));
                    return Results.Conflict(new { error = "The password was changed in the meantime. Sign in again.", failure });
            }
        })
        .RequireHttps()
        .RequireRateLimiting(RateLimitPolicy);

        return endpoints;
    }

    public record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
}
