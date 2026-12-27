using System;
using System.Security.Claims;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Net.Codecrete.QrCodeGenerator;

namespace HedgehogPanel.API.Auth;

/// <summary>
/// Two-factor authentication of one's own account. Whatever changes something takes the current
/// password, so a session left open is not enough. Once it is on, it also takes a code.
/// </summary>
public static class TwoFactorEndpoints
{
    // Light modules around the code, without which scanners do not find it.
    private const int QrBorder = 4;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(TwoFactorEndpoints));

    public static IEndpointRouteBuilder MapTwoFactorEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/account/two-factor", async (HttpContext ctx, ITwoFactorRepository twoFactor, IPanelSettings settings, TimeProvider time) =>
        {
            var status = await twoFactor.GetStatusAsync(UserId(ctx), time.GetUtcNow());
            return Results.Ok(new
            {
                enabled = status != null,
                enabledAt = status?.EnabledAt,
                recoveryCodesLeft = status?.RecoveryCodesLeft,
                // An administrator who may not turn it off.
                required = status != null && settings.TwoFactorRequiredForAdmins && ctx.User.IsInRole(AdministratorRights.Role)
            });
        });

        // The first step of turning it on: a new secret, which nothing uses yet.
        endpoints.MapPost("/api/account/two-factor/setup", async (HttpContext ctx, PasswordRequest? req, TwoFactorSetups setups) =>
        {
            var (account, refusal) = await ConfirmPasswordAsync(ctx, req?.CurrentPassword, "User.TwoFactor.Enabled");
            if (account is null) return refusal!;
            if (account.TwoFactorId != null) return Conflict("Two-factor authentication is on already.", "AlreadyOn");

            var secret = Totp.NewSecret();
            var qr = QrCode.EncodeText(Totp.SetupUri(secret, account.Username, ctx.Request.Host.Host), QrCode.Ecc.Medium);
            return Results.Ok(new
            {
                secret = Totp.ToBase32(secret),
                // For an SVG the page draws itself: an image would need an address, and this one holds the secret.
                qr = new { size = qr.Size + 2 * QrBorder, path = qr.ToGraphicsPath(QrBorder) },
                setup = setups.Seal(account, SessionId(ctx), secret)
            });
        })
        .NoStore()
        .RequireHttps()
        .RequireRateLimiting(AccountEndpoints.RateLimitPolicy);

        // The second step: a code shows that the app has the secret.
        endpoints.MapPost("/api/account/two-factor/enable", async (HttpContext ctx, EnableRequest? req, TwoFactorSetups setups, IAccountRepository accounts,
            ITwoFactorRepository twoFactor, TimeProvider time) =>
        {
            if (setups.Open(req?.Setup, UserId(ctx), SessionId(ctx)) is not { } setup)
                return Results.BadRequest(new { error = "This took too long. Start again.", failure = "SetupExpired" });

            var account = await accounts.GetSessionStateAsync(setup.AccountId);
            if (account is null || !SessionStamp.Matches(setup.Stamp, account)) return ChangedMeanwhile();

            if (Totp.Read(req?.Code) is not { } code) return CodeAnswers.NotACode();
            // Not limited like other codes: whoever gets here has just been shown the secret.
            if (Totp.FindStep(setup.Secret, code, time.GetUtcNow()) is not { } step)
            {
                return Results.BadRequest(new
                {
                    error = "The code is wrong. Check that the time on your phone is right.", failure = nameof(CodeOutcome.Wrong)
                });
            }

            var recoveryCodes = RecoveryCodes.NewSet();
            var session = NewSession(ctx, account);
            if (await twoFactor.EnableAsync(account, setup.Secret, step, recoveryCodes, session) is not { } state) return ChangedMeanwhile();

            await GoOnAsync(ctx, state, session);
            Logger.Information("User {Username} turned two-factor authentication on; every other session ended.", account.Username);
            await RecordAsync(ctx, "User.TwoFactor.Enabled", account, true, new { username = account.Username });
            return Results.Ok(new { success = true, recoveryCodes });
        })
        .NoStore()
        .RequireHttps()
        .RequireRateLimiting(AccountEndpoints.RateLimitPolicy);

        endpoints.MapPost("/api/account/two-factor/disable", async (HttpContext ctx, PasswordAndCodeRequest? req, ITwoFactorRepository twoFactor, IPanelSettings settings) =>
        {
            const string type = "User.TwoFactor.Disabled";
            var (account, refusal) = await ConfirmPasswordAsync(ctx, req?.CurrentPassword, type);
            if (account is null) return refusal!;
            if (account.TwoFactorId is null) return NotOn();
            if (account.IsAdmin && settings.TwoFactorRequiredForAdmins)
                return Conflict("The panel requires two-factor authentication of administrators.", "RequiredForAdmins");
            if (await ReadCodeAsync(ctx, account, req?.Code) is not { } code) return CodeAnswers.NotACode();

            var session = NewSession(ctx, account);
            var (check, state) = await twoFactor.DisableAsync(account, code, session);
            if (check.Outcome == CodeOutcome.AccountChanged) return ChangedMeanwhile();
            if (state is null) return await CodeAnswers.RefuseAsync(ctx, Logger, account, check, "turning it off", StatusCodes.Status400BadRequest);

            await GoOnAsync(ctx, state, session);
            Logger.Warning("User {Username} turned two-factor authentication off; every other session ended.", account.Username);
            await RecordAsync(ctx, type, account, true, new { username = account.Username, authMethod = Method(check) });
            return Results.Ok(new { success = true });
        })
        .NoStore()
        .RequireHttps()
        .RequireRateLimiting(AccountEndpoints.RateLimitPolicy);

        endpoints.MapPost("/api/account/two-factor/recovery-codes", async (HttpContext ctx, PasswordAndCodeRequest? req, ITwoFactorRepository twoFactor) =>
        {
            const string type = "User.TwoFactor.RecoveryCodesRenewed";
            var (account, refusal) = await ConfirmPasswordAsync(ctx, req?.CurrentPassword, type);
            if (account is null) return refusal!;
            if (account.TwoFactorId is null) return NotOn();
            if (await ReadCodeAsync(ctx, account, req?.Code) is not { } code) return CodeAnswers.NotACode();

            var recoveryCodes = RecoveryCodes.NewSet();
            var check = await twoFactor.ReplaceRecoveryCodesAsync(account, code, recoveryCodes);
            if (check.Outcome == CodeOutcome.AccountChanged) return ChangedMeanwhile();
            if (check.Outcome != CodeOutcome.Right)
                return await CodeAnswers.RefuseAsync(ctx, Logger, account, check, "making new recovery codes", StatusCodes.Status400BadRequest);

            Logger.Information("User {Username} made new recovery codes.", account.Username);
            await RecordAsync(ctx, type, account, true, new { username = account.Username, authMethod = Method(check) });
            return Results.Ok(new { success = true, recoveryCodes });
        })
        .NoStore()
        .RequireHttps()
        .RequireRateLimiting(AccountEndpoints.RateLimitPolicy);

        return endpoints;
    }

    // Only signed-in users get here, and every accepted cookie names its account and session.
    private static Guid UserId(HttpContext ctx) => Guid.Parse(ctx.User.FindFirst("guid")!.Value);
    private static Guid SessionId(HttpContext ctx) => Guid.Parse(ctx.User.FindFirst(SessionPolicy.IdClaimType)!.Value);

    /// <summary>
    /// Checks the current password, with the same limit as when changing it, so there are no further
    /// guesses here. Gives the account as it was then, or what to answer.
    /// </summary>
    private static async Task<(AccountSessionState? Account, IResult? Refusal)> ConfirmPasswordAsync(HttpContext ctx, string? password, string eventType)
    {
        if (string.IsNullOrEmpty(password)) return (null, Results.BadRequest(new { error = "The current password is required.", failure = "WrongPassword" }));

        var account = await ctx.RequestServices.GetRequiredService<IAccountRepository>().GetSessionStateAsync(UserId(ctx));
        if (account is null) return (null, ChangedMeanwhile());

        var limiter = ctx.RequestServices.GetRequiredService<PasswordChangeLimiter>();
        var attempt = limiter.TryBegin(account.Id, SessionId(ctx), out var retryAfter);
        if (attempt is null)
        {
            await ctx.RequestServices.GetRequiredService<SecurityEventThrottle>().LogAsync(
                Event(ctx, eventType, account, false, new { username = account.Username, failureReason = "Too many wrong current passwords" }), account.Id.ToString());
            ctx.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString("0");
            return (null, Results.Json(new { error = "Too many wrong passwords. Please try again later.", failure = "TooManyAttempts" },
                statusCode: StatusCodes.Status429TooManyRequests));
        }

        // Nobody can have a password over the limit, so a longer one is not worth hashing.
        if (password.Length <= PasswordPolicy.MaxLength
            && ctx.RequestServices.GetRequiredService<IPasswordHasher>().Verify(password, account.PasswordHash) != PasswordCheck.Failed)
        {
            limiter.Forget(attempt);
            return (account, null);
        }

        Logger.Warning("User {Username} gave a wrong current password when changing two-factor authentication.", account.Username);
        await RecordAsync(ctx, eventType, account, false, new { username = account.Username, failureReason = "Wrong current password" });
        // Not 401: that would say that the session is over.
        return (null, Results.BadRequest(new { error = "The current password is wrong.", failure = "WrongPassword" }));
    }

    private static async Task<TypedCode?> ReadCodeAsync(HttpContext ctx, AccountSessionState account, string? typed)
    {
        var services = ctx.RequestServices;
        var client = ClientNetwork.KeyOf(ctx.Connection.RemoteIpAddress, services.GetRequiredService<HedgehogConfig>().Security.RateLimit);
        var trust = await services.GetRequiredService<TrustedClients>().FindAsync(ctx, account.Username, client);
        return CodeAnswers.Read(typed, trust, client, services.GetRequiredService<TimeProvider>().GetUtcNow());
    }

    /// <summary>The session this browser goes on with. It stays signed in the way it was, unless it may no longer.</summary>
    private static NewUserSession NewSession(HttpContext ctx, AccountSessionState account)
    {
        var persistent = ctx.User.FindFirst(SessionPolicy.PersistentClaimType)?.Value == "true"
                         && SessionPolicy.MayStaySignedIn(ctx.RequestServices.GetRequiredService<IPanelSettings>(), account);
        return SessionCookie.NewSession(ctx, account.Id, persistent, ctx.RequestServices.GetRequiredService<TimeProvider>());
    }

    /// <summary>Gives this browser the cookie of its new session and makes it known to the account again.</summary>
    private static async Task GoOnAsync(HttpContext ctx, AccountSessionState state, NewUserSession session)
    {
        var services = ctx.RequestServices;
        await SessionCookie.IssueAsync(ctx, ctx.User.FindFirst(ClaimTypes.Name)?.Value ?? state.Username, state, session,
            services.GetRequiredService<IPanelSettings>());
        await services.GetRequiredService<TrustedClients>().RememberAsync(ctx, state,
            ClientNetwork.KeyOf(ctx.Connection.RemoteIpAddress, services.GetRequiredService<HedgehogConfig>().Security.RateLimit));
    }

    private static string Method(CodeCheck check) => check.IsRecoveryCode ? "password and recovery code" : "password and code";

    private static IResult NotOn() => Conflict("Two-factor authentication is not on.", "NotOn");

    private static IResult ChangedMeanwhile() => Conflict("The account was changed in the meantime. Sign in again.", "ChangedMeanwhile");

    private static IResult Conflict(string error, string failure) => Results.Conflict(new { error, failure });

    private static Task RecordAsync(HttpContext ctx, string type, AccountSessionState account, bool success, object metadata) =>
        Logger.LogSecurityEventAsync(Event(ctx, type, account, success, metadata));

    private static SecurityEvent Event(HttpContext ctx, string type, AccountSessionState account, bool success, object metadata) => new(
        type, account.Id, null, ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", ctx.Request.Headers["User-Agent"], success, metadata);

    public record PasswordRequest(string? CurrentPassword);
    public record PasswordAndCodeRequest(string? CurrentPassword, string? Code);
    public record EnableRequest(string? Setup, string? Code);
}
