using System;
using System.Globalization;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HedgehogPanel.API.Auth;

/// <summary>
/// Reading a code of the second factor, and what is said and recorded when it is not accepted: the
/// same whether somebody signs in or changes something on the account page.
/// </summary>
internal static class CodeAnswers
{
    /// <summary>What a code that was not accepted is recorded as. It means that somebody has the right password.</summary>
    public const string FailedEventType = "User.TwoFactor.CodeFailed";

    /// <summary>The code of an app or a recovery code, whichever it looks like, or null when it can be neither.</summary>
    public static TypedCode? Read(string? typed, ClientTrust trust, string client, DateTimeOffset now)
    {
        var appCode = Totp.Read(typed);
        var recoveryCode = appCode is null ? RecoveryCodes.Read(typed) : null;
        return appCode is null && recoveryCode is null
            ? null
            : new TypedCode(appCode, recoveryCode, client, WrongCodeLimit.AllowancesOf(trust.Device, trust.KnownAddress, client), now);
    }

    /// <summary>For something that cannot be a code. It is no guess either, so it does not count.</summary>
    public static IResult NotACode() =>
        Results.BadRequest(new { error = "Enter the six digits from your authenticator app, or a recovery code.", failure = "NotACode" });

    /// <summary>Records that <paramref name="check"/> did not accept a code and says why.</summary>
    /// <param name="ctx">The request to answer.</param>
    /// <param name="logger">The logger of the endpoint.</param>
    /// <param name="account">The account, whose password was right.</param>
    /// <param name="check">What came of the code; neither right nor a changed account.</param>
    /// <param name="purpose">What the code was for, in words for the audit log.</param>
    /// <param name="wrongStatus">The status code for a wrong code.</param>
    public static async Task<IResult> RefuseAsync(
        HttpContext ctx, ILoggerService logger, AccountSessionState account, CodeCheck check, string purpose, int wrongStatus)
    {
        if (check.Outcome == CodeOutcome.CannotCheck)
        {
            logger.Error("The two-factor secret of user {Username} cannot be decrypted, so no code of the app can be checked. Restore the " +
                         "secret key it was stored with, or reset the user's two-factor authentication.", account.Username);
            return Results.Json(new
            {
                error = "The panel cannot check codes of your app at the moment. Use a recovery code, or ask an administrator.", failure = "CannotCheck"
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var reason = check.Outcome switch
        {
            CodeOutcome.TooManyWrong => "Too many wrong codes",
            CodeOutcome.AlreadyUsed => "Code already used",
            _ => check.IsRecoveryCode ? "Wrong recovery code" : "Wrong code"
        };
        var failed = new SecurityEvent(FailedEventType, account.Id, null, ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            ctx.Request.Headers["User-Agent"], false, new
            {
                username = account.Username, failureReason = reason, reason = purpose, scope = WrongCodeLimit.Describe(check.Allowance),
                signal = "The password was right"
            });

        // Wrong codes of the app are few, since the wait after them grows. Nothing limits how many of the others come.
        var recordEach = check is { IsRecoveryCode: false, Outcome: not CodeOutcome.TooManyWrong };
        if (recordEach || ctx.RequestServices.GetRequiredService<SecurityEventThrottle>().ShouldRecord(failed, $"{account.Id}/{reason}"))
        {
            logger.Warning("A code for user {Username} was not accepted after the right password, while {Purpose}, from {IP}: {Reason}.",
                account.Username, purpose, failed.IpAddress, reason);
            await logger.LogSecurityEventAsync(failed);
        }

        var seconds = (int)Math.Ceiling(check.Wait.TotalSeconds);
        if (seconds > 0) ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        var (error, status) = check.Outcome switch
        {
            CodeOutcome.TooManyWrong => ("Too many wrong codes. Wait before you try another one, or use a recovery code.", StatusCodes.Status429TooManyRequests),
            CodeOutcome.AlreadyUsed => ("This code has been used already. Wait for the next one.", wrongStatus),
            _ => ("The code is wrong.", wrongStatus)
        };
        return Results.Json(new { error, failure = check.Outcome.ToString(), retryAfterSeconds = seconds }, statusCode: status);
    }
}
