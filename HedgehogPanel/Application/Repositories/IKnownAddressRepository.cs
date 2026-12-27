using System;
using System.Threading.Tasks;

namespace HedgehogPanel.Application.Repositories;

/// <summary>What a sign-in needs to know about the account it names before the password is checked.</summary>
/// <param name="AccountId">The account, or null when no account has the name.</param>
/// <param name="PasswordHash">Its password hash, to recognise what was made with another password.</param>
/// <param name="KnownAddress">Whether the account signed in from the client's address lately.</param>
/// <param name="TwoFactorId">Its two-factor authentication, to recognise what was made without it.</param>
public sealed record SignInHistory(Guid? AccountId, string? PasswordHash, bool KnownAddress, Guid? TwoFactorId = null);

/// <summary>
/// The addresses each account signed in from lately, one per client as
/// <see cref="HedgehogPanel.Infrastructure.Security.ClientNetwork"/> tells clients apart.
/// </summary>
public interface IKnownAddressRepository
{
    /// <summary>The most addresses kept for one account. A new one takes the place of the one used longest ago.</summary>
    public const int MaxPerAccount = 20;

    /// <summary>
    /// Looks up the account called <paramref name="username"/> and whether it signed in from
    /// <paramref name="client"/> after <paramref name="after"/>. The work is the same whether or not
    /// there is such an account, so the time it takes does not tell.
    /// </summary>
    Task<SignInHistory> FindAsync(string username, string client, DateTimeOffset after);

    /// <summary>
    /// Records that <paramref name="account"/> signed in from <paramref name="client"/>. Nothing is
    /// recorded when the account is gone or no longer as given: with the password changed during the
    /// sign-in, whoever used the old one must not be known.
    /// </summary>
    /// <param name="account">The account as it was when the password was checked.</param>
    /// <param name="client">Where the sign-in came from.</param>
    /// <param name="at">When.</param>
    /// <param name="expired">Addresses last used at this time or before it are forgotten.</param>
    /// <returns>Whether the address was not known before.</returns>
    Task<bool> RememberAsync(AccountSessionState account, string client, DateTimeOffset at, DateTimeOffset expired);

    /// <summary>Forgets every address last used at <paramref name="cutoff"/> or before it. Returns how many.</summary>
    Task<int> DeleteLastUsedUpToAsync(DateTimeOffset cutoff);
}
