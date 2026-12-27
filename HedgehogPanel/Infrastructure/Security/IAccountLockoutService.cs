using System;
using System.Threading.Tasks;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// An attempt to sign in whose password may be checked. It counts against the limits from the start;
/// disposing it takes it back, unless it was reported as failed.
/// </summary>
public interface ISignInAttempt : IDisposable
{
    /// <summary>The password was right: forgets the failures for this username and address.</summary>
    void Succeed();

    /// <summary>
    /// The password was wrong. Returns how long the same client has to wait before the next attempt,
    /// or null when it may go on at once.
    /// </summary>
    Task<TimeSpan?> FailAsync();
}

/// <summary>
/// Limits how many passwords can be tried when signing in. Failures are counted for the username and
/// the client's address, and for the username alone, so that using many addresses does not help.
/// Clients the account knows, by their address or by their browser, are left out of the second
/// count: otherwise a stranger who only knows the username could keep its owner out.
/// </summary>
public interface IAccountLockoutService
{
    /// <summary>
    /// Asks to check one password. The attempt counts at once, before the password is checked, so
    /// attempts sent all at the same time cannot get past a limit. Refused ones do not count.
    /// </summary>
    /// <param name="username">The name as typed; nothing here tells whether such an account exists.</param>
    /// <param name="client">The client's address as <see cref="ClientNetwork"/> writes it.</param>
    /// <param name="knownAddress">Whether the account signed in from this address lately.</param>
    /// <param name="device">The browser, when it proved that the account signed in in it lately.</param>
    /// <param name="wait">When refused, how long to wait before trying again.</param>
    /// <returns>The attempt, to be disposed when its outcome is known, or null when it is refused.</returns>
    ISignInAttempt? TryBegin(string username, string client, bool knownAddress, Guid? device, out TimeSpan wait);

    /// <summary>Forgets the failures and locks for the username and this client, and those for all addresses together.</summary>
    void Unlock(string username, string client);

    /// <summary>Forgets every failure and lock for the username: of each address, of all together and of known browsers.</summary>
    void UnlockEverywhere(string username);
}
