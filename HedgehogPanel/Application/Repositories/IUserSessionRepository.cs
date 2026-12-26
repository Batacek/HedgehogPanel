using System;
using System.Threading.Tasks;

namespace HedgehogPanel.Application.Repositories;

/// <summary>
/// A session as it is stored at sign-in. The id goes into the session cookie, but it is no
/// credential: a cookie cannot be made without the panel's keys, so knowing the id, for example
/// from a copy of the database, lets nobody in. That is why it is stored as it is, not hashed.
/// </summary>
public sealed record NewUserSession(
    Guid Id, Guid UserId, DateTimeOffset StartedAt, bool Persistent, string IpAddress, string? UserAgent);

/// <summary>What a request needs to know about its session: when it was last used, and whether and why it was ended.</summary>
public sealed record StoredSession(DateTimeOffset LastSeenAt, bool Revoked = false, string? RevokedReason = null);

/// <summary>
/// The sessions people are signed in with, one per sign-in. A session cookie is accepted only
/// while its session is here and not revoked (see <see cref="IAccountRepository.GetSessionStateAsync"/>).
/// </summary>
public interface IUserSessionRepository
{
    /// <summary>
    /// Stores a new session, provided that its account is still as <paramref name="account"/> says,
    /// which is what the password was checked against and what the cookie is made for. Otherwise a
    /// password changed during the sign-in would leave behind a session made with the old one.
    /// <paramref name="replaces"/>, the session whose cookie the new one takes the place of, ends
    /// in the same step: either both happen or neither.
    /// </summary>
    /// <returns>False when the account is gone or has changed, and nothing was stored.</returns>
    Task<bool> StartAsync(NewUserSession session, AccountSessionState account, Guid? replaces = null);

    /// <summary>
    /// Ends a session of <paramref name="userId"/> for good. One that has ended already keeps
    /// its first reason, and one that is not there is over anyway.
    /// </summary>
    Task RevokeAsync(Guid id, Guid userId, string reason, DateTimeOffset at);

    /// <summary>Records that a session was used, unless that was recorded after <paramref name="notAfter"/>.</summary>
    Task TouchAsync(Guid id, DateTimeOffset at, DateTimeOffset notAfter);

    /// <summary>Deletes up to <paramref name="batchSize"/> sessions started at or before <paramref name="cutoff"/>. Returns how many.</summary>
    Task<int> DeleteStartedUpToAsync(DateTimeOffset cutoff, int batchSize);
}
