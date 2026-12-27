using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// An account whose password was right, and the stored hash it was checked against. A session is
/// started only while the account still has that hash.
/// </summary>
public sealed record AuthenticatedAccount(Account Account, string PasswordHash);

/// <summary>What came of a user changing their own password.</summary>
public enum PasswordChangeOutcome
{
    Changed,

    /// <summary>The new password breaks a rule; the current one was not checked.</summary>
    NotAcceptable,

    /// <summary>The new password is the one given as the current one, which was not checked.</summary>
    SamePassword,

    WrongPassword,

    /// <summary>The account was deleted, or its password changed, after the current one was checked.</summary>
    ChangedMeanwhile
}

/// <param name="Outcome">What came of it.</param>
/// <param name="Problem">Why the new password is not acceptable.</param>
/// <param name="State">What sessions of the account depend on after the change.</param>
/// <param name="Session">The session started in place of all the others.</param>
public sealed record PasswordChange(
    PasswordChangeOutcome Outcome, string? Problem = null, AccountSessionState? State = null, NewUserSession? Session = null);

public interface IAccountService
{
    /// <summary>
    /// Authenticates a user based on the provided username and password.
    /// </summary>
    /// <param name="username">The username of the account to authenticate.</param>
    /// <param name="password">The password of the account to authenticate.</param>
    /// <returns>
    /// The account and the hash its password matched if the credentials are valid; otherwise, <c>null</c>.
    /// </returns>
    Task<AuthenticatedAccount?> AuthenticateAsync(string username, string password);

    /// <summary>
    /// Retrieves an account by its username asynchronously.
    /// </summary>
    /// <param name="username">The username of the account to retrieve.</param>
    /// <returns>
    /// The <see cref="Account"/> associated with the specified username if found; otherwise, <c>null</c>.
    /// </returns>
    Task<Account?> GetAccountByUsernameAsync(string username);

    /// <summary>
    /// Retrieves an account by its unique identifier asynchronously.
    /// </summary>
    /// <param name="userId">The unique identifier of the account to retrieve.</param>
    /// <returns>
    /// The <see cref="Account"/> associated with the specified unique identifier if found; otherwise, <c>null</c>.
    /// </returns>
    Task<Account?> GetAccountByIdAsync(Guid userId);

    /// <summary>
    /// Creates a new user account with the provided information.
    /// </summary>
    /// <param name="username">The desired username for the new account.</param>
    /// <param name="email">The email address associated with the new account.</param>
    /// <param name="password">The password for the new account.</param>
    /// <param name="firstName">The first name of the account holder. Optional.</param>
    /// <param name="middleName">The middle name of the account holder. Optional.</param>
    /// <param name="lastName">The last name of the account holder. Optional.</param>
    /// <param name="group">A group the new account is a member of from the start. Optional.</param>
    /// <returns>
    /// The created <see cref="Account"/> instance containing account details.
    /// </returns>
    /// <exception cref="Exception">
    /// Thrown when the account creation process fails.
    /// </exception>
    /// <exception cref="HedgehogPanel.Domain.Exceptions.EntityNotFoundException">The group no longer exists; nothing was created.</exception>
    Task<Account> CreateAccountAsync(string username, string email, string password, string? firstName = null, string? middleName = null, string? lastName = null, Group? group = null);

    /// <summary>
    /// Updates the details of an existing account asynchronously.
    /// </summary>
    /// <param name="accountId">The unique identifier of the account to update.</param>
    /// <param name="newDetails">The object containing the updated account details.</param>
    /// <returns>
    /// A task representing the asynchronous operation. The task result contains a value indicating whether the update
    Task<bool> UpdateAccountAsync(Account account, string? newPassword = null);

    /// <summary>
    /// Changes the password of a user who knows the current one. Every session of the account ends
    /// and one new session starts in the same step, for the browser the change was made in.
    /// </summary>
    /// <param name="userId">The unique identifier of the account.</param>
    /// <param name="currentPassword">The password the account has now.</param>
    /// <param name="newPassword">The password it gets.</param>
    /// <param name="newSession">Makes the new session; called once the current password was right.</param>
    Task<PasswordChange> ChangePasswordAsync(
        Guid userId, string currentPassword, string newPassword, Func<AccountSessionState, NewUserSession> newSession);

    /// <summary>
    /// Gives an account another password without asking for the current one, also a locked account,
    /// and ends every session it has. For administrators.
    /// </summary>
    /// <returns><c>false</c> if the account no longer exists.</returns>
    /// <exception cref="HedgehogPanel.Application.Exceptions.ValidationException">The password breaks a rule.</exception>
    Task<bool> SetPasswordAsync(Account account, string newPassword);

    /// <summary>
    /// Deletes an account associated with the specified username asynchronously.
    /// </summary>
    /// <param name="username">The username of the account to be deleted.</param>
    /// <returns>
    /// A <c>bool</c> value indicating whether the account was successfully deleted.
    /// <c>true</c> if the account was deleted; otherwise, <c>false</c>.
    /// </returns>
    /// <exception cref="HedgehogPanel.Application.Exceptions.ValidationException">It is the built-in administrator.</exception>
    Task<bool> DeleteAccountAsync(string username);

    /// <summary>
    /// Retrieves a list of accounts with pagination support.
    /// </summary>
    /// <param name="limit">The maximum number of accounts to retrieve. Defaults to 100.</param>
    /// <param name="offset">The number of accounts to skip before starting to retrieve the list. Defaults to 0.</param>
    /// <returns>
    /// A read-only list of <see cref="Account"/> objects within the specified range.
    /// </returns>
    Task<IReadOnlyList<Account>> ListAccountsAsync(int limit = 100, int offset = 0);
}
