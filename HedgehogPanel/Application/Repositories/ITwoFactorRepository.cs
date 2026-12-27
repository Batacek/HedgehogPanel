using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;

namespace HedgehogPanel.Application.Repositories;

/// <summary>A code somebody typed, and what is known about where it came from.</summary>
/// <param name="AppCode">The digits, when it is one from an authenticator app.</param>
/// <param name="RecoveryCode">The code, when it is a recovery code.</param>
/// <param name="Client">The client's address as <see cref="HedgehogPanel.Infrastructure.Security.ClientNetwork"/> writes it.</param>
/// <param name="Allowances">What wrong codes of the client count against, see <see cref="WrongCodeLimit"/>.</param>
/// <param name="At">When it was typed.</param>
public sealed record TypedCode(string? AppCode, string? RecoveryCode, string Client, IReadOnlyList<string> Allowances, DateTimeOffset At)
{
    /// <summary>Not the codes themselves, should one of these ever be written to a log.</summary>
    public override string ToString() => $"{(RecoveryCode != null ? "recovery code" : "app code")} from {Client}";
}

public enum CodeOutcome
{
    Right,

    Wrong,

    /// <summary>A code of the app that was right, but was used already, or a later one was. Counts as a wrong one.</summary>
    AlreadyUsed,

    /// <summary>Not checked: there were too many wrong ones before.</summary>
    TooManyWrong,

    /// <summary>The stored secret cannot be decrypted, because the panel has another secret key than when it was stored.</summary>
    CannotCheck,

    /// <summary>The account is gone or no longer as it was when the password was checked.</summary>
    AccountChanged
}

/// <summary>What came of checking a code.</summary>
/// <param name="Outcome">Whether it was right, and if not, why.</param>
/// <param name="IsRecoveryCode">Whether it was a recovery code.</param>
/// <param name="Wait">How long the client has to wait before the next code of the app is checked.</param>
/// <param name="Allowance">What a wrong code counted against.</param>
/// <param name="RecoveryCodesLeft">After a recovery code was used, how many are left.</param>
public sealed record CodeCheck(
    CodeOutcome Outcome, bool IsRecoveryCode = false, TimeSpan Wait = default, string? Allowance = null, int? RecoveryCodesLeft = null);

/// <summary>The two-factor authentication of an account that has it on.</summary>
/// <param name="EnabledAt">Since when.</param>
/// <param name="RecoveryCodesLeft">Recovery codes not used yet.</param>
/// <param name="WrongCodes">Wrong codes that somebody typed after the password the account still has.</param>
/// <param name="LastWrongCodeAt">When the last of them was.</param>
public sealed record TwoFactorStatus(DateTimeOffset EnabledAt, int RecoveryCodesLeft, int WrongCodes, DateTimeOffset? LastWrongCodeAt);

/// <summary>
/// Two-factor authentication of accounts. Everything that checks a code or changes something locks the
/// account's row first, as signing in and changing the password do, so of two requests at the same
/// moment the second sees what the first did: a code works for one of them, and wrong ones are counted
/// before the next is checked. Nothing happens unless the account is still as given.
/// </summary>
public interface ITwoFactorRepository
{
    /// <summary>The state for the account page, or null when it is off.</summary>
    Task<TwoFactorStatus?> GetStatusAsync(Guid userId, DateTimeOffset now);

    /// <summary>The accounts that have it on.</summary>
    Task<IReadOnlySet<Guid>> ListUsersAsync();

    /// <summary>Counts stored secrets, which are worth nothing without the secret key they were encrypted with.</summary>
    Task<int> CountSecretsAsync();

    /// <summary>Checks a code and uses it up when it is right.</summary>
    Task<CodeCheck> CheckAsync(AccountSessionState account, TypedCode code);

    /// <summary>
    /// Turns it on: stores the secret and the recovery codes, ends every session of the account,
    /// forgets the addresses it signed in from and starts <paramref name="session"/>, all or nothing.
    /// </summary>
    /// <param name="account">The account as it was when the password was checked.</param>
    /// <param name="secret">The secret of the authenticator app.</param>
    /// <param name="usedStep">The step of the code that proved that the app has the secret, which is used up.</param>
    /// <param name="recoveryCodes">The recovery codes, of which only hashes are stored.</param>
    /// <param name="session">The session that goes on.</param>
    /// <returns>What sessions of the account depend on now, or null when the account has changed and nothing happened.</returns>
    Task<AccountSessionState?> EnableAsync(
        AccountSessionState account, byte[] secret, long usedStep, IReadOnlyCollection<string> recoveryCodes, NewUserSession session);

    /// <summary>
    /// Turns it off, provided that <paramref name="code"/> is right: deletes everything about it, ends
    /// every session of the account and starts <paramref name="session"/>, all or nothing.
    /// </summary>
    /// <returns>What came of the code, and what sessions of the account depend on now when it was right.</returns>
    Task<(CodeCheck Check, AccountSessionState? State)> DisableAsync(AccountSessionState account, TypedCode code, NewUserSession session);

    /// <summary>Replaces the recovery codes by new ones, provided that <paramref name="code"/> is right.</summary>
    Task<CodeCheck> ReplaceRecoveryCodesAsync(AccountSessionState account, TypedCode code, IReadOnlyCollection<string> recoveryCodes);

    /// <summary>
    /// Turns it off without a code, for somebody who has lost the phone and the recovery codes, and
    /// ends every session of the account.
    /// </summary>
    /// <returns>False when it was not on.</returns>
    Task<bool> ResetAsync(Guid userId, string reason);

    /// <summary>Forgets the wrong codes typed for the account called <paramref name="username"/>, and with them any wait.</summary>
    Task ForgetWrongCodesAsync(string username);
}
