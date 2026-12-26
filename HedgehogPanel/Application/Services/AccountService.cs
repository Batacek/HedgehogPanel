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
    private readonly ILocalIdRegistry _localIds;

    public AccountService(IAccountRepository accountRepository, IPasswordHasher passwordHasher, ILocalIdRegistry localIds)
    {
        _accountRepository = accountRepository;
        _passwordHasher = passwordHasher;
        _localIds = localIds;
    }

    public async Task<Account?> AuthenticateAsync(string username, string password)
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
        if (check == PasswordCheck.Failed)
            return null;

        if (check == PasswordCheck.SucceededNeedsRehash)
        {
            await UpgradeHashAsync(id, password);
        }

        return await _accountRepository.GetByGuidAsync(id);
    }

    public async Task<Account?> GetAccountByUsernameAsync(string username)
    {
        return await _accountRepository.GetByUsernameAsync(username);
    }

    public async Task<Account?> GetAccountByIdAsync(Guid userId)
    {
        return await _accountRepository.GetByGuidAsync(userId);
    }

    public async Task<Account> CreateAccountAsync(string username, string email, string password, string? firstName = null, string? middleName = null, string? lastName = null)
    {
        EnsureAcceptable(password);
        email = TextPolicy.Normalize(email) ?? string.Empty;
        firstName = TextPolicy.Normalize(firstName);
        middleName = TextPolicy.Normalize(middleName);
        lastName = TextPolicy.Normalize(lastName);
        EnsureTextAcceptable(EmailPolicy.Check(email) ?? TextPolicy.CheckPersonNames(firstName, middleName, lastName));
        var account = new Account(Guid.NewGuid(), username, email, true, null, firstName, middleName, lastName);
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

        EnsureAcceptable(newPassword);
        return await _accountRepository.UpdateAsync(account, _passwordHasher.Hash(newPassword));
    }

    public async Task<bool> DeleteAccountAsync(string username)
    {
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

    private static void EnsureAcceptable(string password)
    {
        var problem = PasswordPolicy.Check(password);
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
    private async Task UpgradeHashAsync(Guid id, string password)
    {
        try
        {
            await _accountRepository.UpdatePasswordHashAsync(id, _passwordHasher.Hash(password));
            Logger.Information("Upgraded the password hash of account {AccountId}.", id);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not upgrade the password hash of account {AccountId}.", id);
        }
    }
}
