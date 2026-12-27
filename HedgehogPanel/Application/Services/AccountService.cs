using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Application.Services;

public class AccountService : IAccountService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(AccountService));

    private readonly IAccountRepository _accountRepository;
    private readonly IPasswordHasher _passwordHasher;
    private readonly PasswordPolicy _passwordPolicy;
    private readonly ILocalIdRegistry _localIds;

    public AccountService(IAccountRepository accountRepository, IPasswordHasher passwordHasher, PasswordPolicy passwordPolicy, ILocalIdRegistry localIds)
    {
        _accountRepository = accountRepository;
        _passwordHasher = passwordHasher;
        _passwordPolicy = passwordPolicy;
        _localIds = localIds;
    }

    public async Task<AuthenticatedAccount?> AuthenticateAsync(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return null;

        var stored = await _accountRepository.GetPasswordHashAsync(username);
        if (stored is null)
        {
            // Take as long as a real check, so the response time does not reveal which usernames exist.
            _passwordHasher.VerifyAgainstDummy(password);
            return null;
        }

        var (id, passwordHash) = stored.Value;
        var check = _passwordHasher.Verify(password, passwordHash);
        if (check == PasswordCheck.SucceededNeedsRehash)
        {
            var upgraded = await UpgradeHashAsync(id, passwordHash, password);
            if (upgraded is null)
            {
                // Replaced since it was read. Either another sign-in upgraded it, and the password
                // is still right, or the password was changed; only a second check can tell.
                stored = await _accountRepository.GetPasswordHashAsync(username);
                if (stored is null) return null;
                (id, passwordHash) = stored.Value;
                check = _passwordHasher.Verify(password, passwordHash);
            }
            else
            {
                passwordHash = upgraded;
            }
        }
        if (check == PasswordCheck.Failed)
            return null;

        var account = await _accountRepository.GetByGuidAsync(id);
        return account == null ? null : new AuthenticatedAccount(account, passwordHash);
    }

    public async Task<Account?> GetAccountByUsernameAsync(string username)
    {
        return await _accountRepository.GetByUsernameAsync(username);
    }

    public async Task<Account?> GetAccountByIdAsync(Guid userId)
    {
        return await _accountRepository.GetByGuidAsync(userId);
    }

    public async Task<Account> CreateAccountAsync(string username, string email, string password, string? firstName = null, string? middleName = null, string? lastName = null, Group? group = null)
    {
        EnsureAcceptable(username, password);
        email = TextPolicy.Normalize(email) ?? string.Empty;
        firstName = TextPolicy.Normalize(firstName);
        middleName = TextPolicy.Normalize(middleName);
        lastName = TextPolicy.Normalize(lastName);
        EnsureTextAcceptable(EmailPolicy.Check(email) ?? TextPolicy.CheckPersonNames(firstName, middleName, lastName));
        var account = new Account(Guid.NewGuid(), username, email, true, null, firstName, middleName, lastName, group == null ? null : [group]);
        var success = await _accountRepository.CreateAsync(account, _passwordHasher.Hash(password));
        if (!success) throw new Exception("Failed to create account");
        await GiveLocalIdAsync(account.Guid);
        return account;
    }

    public async Task<bool> UpdateAccountAsync(Account account, string? newPassword = null)
    {
        await EnsureNewTextAcceptableAsync(account);

        if (newPassword == null)
            return await _accountRepository.UpdateAsync(account);

        EnsureAcceptable(account.Username, newPassword);
        return await _accountRepository.UpdateAsync(account, _passwordHasher.Hash(newPassword));
    }

    public async Task<PasswordChange> ChangePasswordAsync(
        Guid userId, string currentPassword, string newPassword, Func<AccountSessionState, NewUserSession> newSession)
    {
        var before = await _accountRepository.GetSessionStateAsync(userId);
        if (before is null) return new PasswordChange(PasswordChangeOutcome.ChangedMeanwhile);

        // The new password first: refusing it says nothing about whether the current one is right.
        var problem = _passwordPolicy.Check(before.Username, newPassword);
        if (problem != null) return new PasswordChange(PasswordChangeOutcome.NotAcceptable, problem);
        if (newPassword == currentPassword) return new PasswordChange(PasswordChangeOutcome.SamePassword);

        // Nobody can have a password over the limit, so a longer one is not worth hashing.
        if (currentPassword.Length > PasswordPolicy.MaxLength
            || _passwordHasher.Verify(currentPassword, before.PasswordHash) == PasswordCheck.Failed)
            return new PasswordChange(PasswordChangeOutcome.WrongPassword);

        var session = newSession(before);
        var after = await _accountRepository.SetPasswordAsync(
            userId, _passwordHasher.Hash(newPassword), "password changed", expectedHash: before.PasswordHash, newSession: session);
        return after is null
            ? new PasswordChange(PasswordChangeOutcome.ChangedMeanwhile)
            : new PasswordChange(PasswordChangeOutcome.Changed, State: after, Session: session);
    }

    public async Task<bool> SetPasswordAsync(Account account, string newPassword)
    {
        EnsureAcceptable(account.Username, newPassword);
        return await _accountRepository.SetPasswordAsync(
            account.Guid, _passwordHasher.Hash(newPassword), "password set by an administrator") != null;
    }

    public async Task<bool> DeleteAccountAsync(string username)
    {
        if (DefaultAccounts.IsAdminUser(username))
            throw new ValidationException("The built-in admin user cannot be deleted.");

        var account = await _accountRepository.GetByUsernameAsync(username);
        if (account == null) return false;
        var deleted = await _accountRepository.DeleteAsync(account.Guid);
        // The database drops the account's short addresses with it.
        if (deleted) _localIds.Invalidate();
        return deleted;
    }

    /// <summary>
    /// Gives a new account its short address. The account is kept even when this fails: it gets
    /// one when the panel next starts.
    /// </summary>
    private async Task GiveLocalIdAsync(Guid userGuid)
    {
        try
        {
            await _localIds.EnsureAsync(userGuid);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not give the new user {UserGuid} a short address.", userGuid);
        }
    }

    public async Task<IReadOnlyList<Account>> ListAccountsAsync(int limit = 100, int offset = 0)
    {
        return await _accountRepository.ListAsync(limit, offset);
    }

    private void EnsureAcceptable(string username, string password)
    {
        var problem = _passwordPolicy.Check(username, password);
        if (problem != null) throw new ValidationException(problem);
    }

    private static void EnsureTextAcceptable(string? problem)
    {
        if (problem != null) throw new ValidationException(problem);
    }

    /// <summary>
    /// Checks the e-mail and names that differ from the stored ones. What is already stored may be
    /// older than the rules, and must not keep the account from being changed in other ways, such
    /// as getting a new password.
    /// </summary>
    private async Task EnsureNewTextAcceptableAsync(Account account)
    {
        var stored = await _accountRepository.GetByGuidAsync(account.Guid);
        if (stored == null) return; // no such account; the update will change nothing

        EnsureTextAcceptable(
            (account.Email == stored.Email ? null : EmailPolicy.Check(account.Email))
            ?? TextPolicy.CheckPersonNames(
                account.FirstName == stored.FirstName ? null : account.FirstName,
                account.MiddleName == stored.MiddleName ? null : account.MiddleName,
                account.LastName == stored.LastName ? null : account.LastName));
    }

    /// <summary>
    /// Replaces a hash made with older or weaker settings. The sign-in has already succeeded,
    /// so a failure here is logged and the old hash is simply tried again next time.
    /// </summary>
    /// <returns>The hash the account has now, or null when it was no longer <paramref name="oldHash"/>.</returns>
    private async Task<string?> UpgradeHashAsync(Guid id, string oldHash, string password)
    {
        try
        {
            var newHash = _passwordHasher.Hash(password);
            if (!await _accountRepository.UpdatePasswordHashAsync(id, oldHash, newHash)) return null;
            Logger.Information("Upgraded the password hash of account {AccountId}.", id);
            return newHash;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not upgrade the password hash of account {AccountId}.", id);
            return oldHash;
        }
    }
}
