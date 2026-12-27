using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Entities;

namespace HedgehogPanel.Application.Repositories;

/// <summary>
/// What a signed-in session depends on. When any of the first four change, such as the password
/// or membership in the admin group, or <see cref="TwoFactorId"/> does, sessions signed in before
/// the change end. <see cref="TwoFactorId"/> is null while the account signs in with its password
/// alone, and another one each time two-factor authentication is turned on.
/// <see cref="StaySignedInDenied"/> is whether the account, or a group it is in, may not keep a
/// session after the browser closes; it ends only such sessions. <see cref="Session"/> is the
/// session that was asked for, or null when this account has no such session.
/// </summary>
public sealed record AccountSessionState(
    Guid Id, string Username, string PasswordHash, bool IsAdmin, bool StaySignedInDenied = false, StoredSession? Session = null,
    Guid? TwoFactorId = null);

public interface IAccountRepository
{
    /// <summary>
    /// Asynchronously retrieves an account by its unique identifier (GUID).
    /// </summary>
    /// <param name="guid">The GUID of the account to retrieve.</param>
    /// <returns>A task representing the asynchronous operation. The task result contains the account corresponding to the provided GUID, or null if no account is found.</returns>
    Task<Account?> GetByGuidAsync(Guid guid);

    /// <summary>
    /// Asynchronously retrieves an account by its unique username.
    /// </summary>
    /// <param name="username">The username of the account to retrieve.</param>
    /// <returns>A task representing the asynchronous operation. The task result contains the account corresponding to the provided username, or null if no account is found.</returns>
    Task<Account?> GetByUsernameAsync(string username);

    /// <summary>
    /// Reads the stored password hash of an account. Passwords are checked by the caller,
    /// not by the database.
    /// </summary>
    /// <param name="username">The username of the account.</param>
    /// <returns>The account's GUID and password hash, or null if no account has this username.</returns>
    Task<(Guid Id, string PasswordHash)?> GetPasswordHashAsync(string username);

    /// <summary>
    /// Replaces the stored password hash of an account by another hash of the same password, for
    /// example when an old hash is upgraded at sign-in. Nothing changes when the account no longer
    /// has <paramref name="expectedHash"/>, so a password changed at the same moment is not undone.
    /// </summary>
    /// <param name="id">The GUID of the account.</param>
    /// <param name="expectedHash">The hash that is replaced.</param>
    /// <param name="passwordHash">The new hash, stored as given.</param>
    /// <returns>True if the hash was replaced.</returns>
    Task<bool> UpdatePasswordHashAsync(Guid id, string expectedHash, string passwordHash);

    /// <summary>
    /// Gives an account another password, or locks it, ends every session it has and forgets the
    /// addresses it signed in from, all or nothing. A sign-in at the same moment either has its
    /// session ended too or fails.
    /// </summary>
    /// <param name="id">The GUID of the account.</param>
    /// <param name="passwordHash">The new hash, stored as given.</param>
    /// <param name="reason">Why the sessions end.</param>
    /// <param name="expectedHash">When given, nothing happens if the account no longer has this hash.</param>
    /// <param name="newSession">A session to start in the same step, the only one the account has afterwards.</param>
    /// <returns>What sessions of the account depend on now, or null if nothing happened.</returns>
    Task<AccountSessionState?> SetPasswordAsync(
        Guid id, string passwordHash, string reason, string? expectedHash = null, NewUserSession? newSession = null);

    /// <summary>Counts accounts whose password hash starts with <paramref name="prefix"/>.</summary>
    Task<int> CountPasswordHashesStartingWithAsync(string prefix);

    /// <summary>
    /// Counts members of the <c>admin</c> group whose password hash does not start with
    /// <paramref name="lockedHashPrefix"/>, that is administrators who can still sign in.
    /// </summary>
    Task<int> CountAdminsWhoCanSignInAsync(string lockedHashPrefix);

    /// <summary>
    /// Reads what a session of the account depends on, in one query. Membership in the admin
    /// group is matched without regard to case, as at sign-in.
    /// </summary>
    /// <param name="id">The GUID of the account.</param>
    /// <param name="sessionId">A session to read along with it; one of another account is not found.</param>
    /// <returns>The current state, or null if no account has this GUID.</returns>
    Task<AccountSessionState?> GetSessionStateAsync(Guid id, Guid? sessionId = null);

    /// <summary>
    /// Asynchronously retrieves a paginated list of accounts.
    /// </summary>
    /// <param name="limit">The maximum number of accounts to retrieve.</param>
    /// <param name="offset">The number of accounts to skip before starting to collect the result set.</param>
    /// <returns>A task representing the asynchronous operation. The task result contains a read-only list of accounts.</returns>
    Task<IReadOnlyList<Account>> ListAsync(int limit, int offset);

    /// <summary>
    /// Asynchronously creates a new account with the specified details and stores it in the repository,
    /// together with its membership in <see cref="Account.Groups"/>, all or nothing.
    /// </summary>
    /// <param name="account">The account entity containing details of the new account to be created.</param>
    /// <param name="passwordHash">The password hash, stored as given (see <see cref="HedgehogPanel.Application.Services.IPasswordHasher"/>).</param>
    /// <returns>A task representing the asynchronous operation. The result of the task is true if the account was successfully created; otherwise, false.</returns>
    /// <exception cref="HedgehogPanel.Domain.Exceptions.EntityNotFoundException">One of the groups does not exist.</exception>
    Task<bool> CreateAsync(Account account, string passwordHash);

    /// <summary>
    /// Asynchronously updates an account with the provided details and optionally updates the password.
    /// </summary>
    /// <param name="account">The account object containing the updated details to persist.</param>
    /// <param name="newPasswordHash">An optional new password hash, stored as given. If null, the password remains unchanged.</param>
    /// <returns>A task representing the asynchronous operation. The task result is a boolean indicating whether the update was successful.</returns>
    Task<bool> UpdateAsync(Account account, string? newPasswordHash = null);

    /// <summary>
    /// Asynchronously deletes an account by its unique identifier (GUID).
    /// </summary>
    /// <param name="guid">The GUID of the account to delete.</param>
    /// <returns>A task representing the asynchronous operation. The task result is true if the account was successfully deleted, or false if no account with the given GUID was found.</returns>
    Task<bool> DeleteAsync(Guid guid);
}
