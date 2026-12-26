using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Brings the default accounts in line with the panel's mode at startup.
/// </summary>
/// <remarks>
/// <para>Demo: the default accounts exist and can sign in with their public passwords, and a
/// fresh demo also gets the sample servers. An account that has its own password is left alone.</para>
/// <para>Production: every default account that still has its public password is locked. Its
/// hash is replaced by a marker no password matches, so the account and what it owns stay.
/// When no administrator can sign in afterwards, the first-run setup opens.</para>
/// <para>Runs as a hosted service after the password pepper, so passwords hash with the right
/// settings and the setup state is known before the first request arrives.</para>
/// </remarks>
public sealed class PanelModeInitializer : IHostedService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(PanelModeInitializer));

    private readonly IPanelModeProvider _mode;
    private readonly IAccountRepository _accounts;
    private readonly IGroupRepository _groups;
    private readonly IServerRepository _servers;
    private readonly IPasswordHasher _hasher;
    private readonly FirstRunSetup _setup;

    public PanelModeInitializer(
        IPanelModeProvider mode,
        IAccountRepository accounts,
        IGroupRepository groups,
        IServerRepository servers,
        IPasswordHasher hasher,
        FirstRunSetup setup)
    {
        _mode = mode;
        _accounts = accounts;
        _groups = groups;
        _servers = servers;
        _hasher = hasher;
        _setup = setup;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_mode.Mode == PanelMode.Demo)
        {
            await PrepareDemoAsync();
        }
        else
        {
            await PrepareProductionAsync();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Locks default accounts that still use their public passwords and opens the setup if needed.</summary>
    public async Task PrepareProductionAsync()
    {
        foreach (var account in DefaultAccounts.All)
        {
            var stored = await _accounts.GetPasswordHashAsync(account.Username);
            if (stored is null) continue;

            var (id, hash) = stored.Value;
            if (_hasher.Verify(account.Password, hash) == PasswordCheck.Failed) continue;

            // Not when the password was changed since it was read, by another panel on the same database.
            if (await _accounts.SetPasswordAsync(id, DefaultAccounts.LockedForDefaultPassword, "account locked", expectedHash: hash) is null) continue;
            Logger.Warning("Locked the account {Username}: it still used its public default password, which is not " +
                           "allowed in production. Its data stays; an administrator can set it a new password.",
                account.Username);
        }

        var admins = await _accounts.CountAdminsWhoCanSignInAsync(DefaultAccounts.LockedHashPrefix);
        if (admins == 0)
        {
            _setup.Begin();
        }
        else
        {
            _setup.NotRequired();
        }
    }

    /// <summary>Makes sure the default accounts exist and can sign in, and seeds a fresh demo.</summary>
    public async Task PrepareDemoAsync()
    {
        _setup.NotRequired();

        Guid? createdAdmin = null;
        foreach (var account in DefaultAccounts.All)
        {
            var group = await EnsureGroupAsync(account.Group);
            var (id, created) = await EnsureAccountAsync(account);
            await EnsureMemberAsync(group, id, account.GroupPriority);

            if (created && account == DefaultAccounts.Admin) createdAdmin = id;
        }

        // Only a demo that is new gets the sample servers, so ones deleted later do not come back.
        if (createdAdmin.HasValue)
        {
            await SeedServersAsync(createdAdmin.Value);
        }

        Logger.Warning("The panel runs in DEMO mode: {Accounts} can sign in with their public default passwords. " +
                       "Never make a demo panel reachable by people you do not trust. Set Panel__Mode=Production for real use.",
            string.Join(", ", DefaultAccounts.All.Select(a => $"{a.Username}/{a.Password}")));
    }

    private async Task<Group> EnsureGroupAsync(string name)
    {
        var existing = await _groups.GetByNameAsync(name);
        if (existing != null) return existing;

        var description = name == DefaultAccounts.AdminGroup ? "Administrators" : "Default users";
        var group = new Group(Guid.NewGuid(), name, description);
        await _groups.CreateAsync(group);
        return group;
    }

    private async Task<(Guid Id, bool Created)> EnsureAccountAsync(DefaultAccount account)
    {
        var stored = await _accounts.GetPasswordHashAsync(account.Username);
        if (stored is null)
        {
            var id = Guid.NewGuid();
            await _accounts.CreateAsync(
                new Account(id, account.Username, account.Email, true, null, account.FirstName, null, account.LastName),
                _hasher.Hash(account.Password));
            Logger.Information("Created the demo account {Username}.", account.Username);
            return (id, true);
        }

        var (existingId, hash) = stored.Value;
        if (hash.StartsWith(DefaultAccounts.LockedHashPrefix, StringComparison.Ordinal))
        {
            await _accounts.UpdatePasswordHashAsync(existingId, hash, _hasher.Hash(account.Password));
            Logger.Information("Unlocked the demo account {Username} with its default password.", account.Username);
        }
        else if (_hasher.Verify(account.Password, hash) == PasswordCheck.Failed)
        {
            Logger.Warning("The account {Username} has its own password, so it was left as it is; it cannot sign in " +
                           "with the demo password.", account.Username);
        }

        return (existingId, false);
    }

    private async Task EnsureMemberAsync(Group group, Guid accountId, int priority)
    {
        var members = await _groups.GetMembersAsync(group.Guid);
        if (members.Any(m => m.UserGuid == accountId)) return;

        await _groups.AddMemberAsync(group.Guid, accountId, priority);
    }

    private async Task SeedServersAsync(Guid ownerId)
    {
        var existing = (await _servers.ListAsync(500, 0)).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var sample in DefaultAccounts.Servers.Where(s => !existing.Contains(s.Name)))
        {
            var server = new Server(Guid.NewGuid(), sample.Name, sample.Hostname, sample.DaemonPort, description: sample.Description);
            await _servers.CreateAsync(server);
            await _servers.AssignToUserAsync(server.Guid, ownerId);
        }
    }
}
