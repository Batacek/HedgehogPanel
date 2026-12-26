using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Services;

/// <summary>What starting in demo or production mode does to the default accounts, against a real database.</summary>
[Collection("IntegrationTests")]
public sealed class PanelModeInitializerTests : IDisposable
{
    private readonly PostgreSqlFixture _db;
    private readonly AccountRepository _accounts;
    private readonly GroupRepository _groups;
    private readonly ServerRepository _servers;
    private readonly BcryptPasswordHasher _hasher = TestPasswords.NewHasher();
    private readonly string _codeFile = Path.Combine(Path.GetTempPath(), "hh-setup-" + Guid.NewGuid().ToString("N"), "setup-code");
    private readonly FirstRunSetup _setup;

    public PanelModeInitializerTests(PostgreSqlFixture db)
    {
        _db = db;
        var connections = new EndpointTestConnectionFactory(db.ConnectionString);
        _accounts = new AccountRepository(connections);
        _groups = new GroupRepository(connections);
        _servers = new ServerRepository(connections);

        var config = new HedgehogConfig();
        config.Setup.CodeFile = _codeFile;
        _setup = new FirstRunSetup(config, new TestTimeProvider());
    }

    public void Dispose()
    {
        var directory = Path.GetDirectoryName(_codeFile)!;
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Demo_OnAnEmptyDatabase_CreatesTheDefaultAccountsAndSampleServers()
    {
        await _db.CleanDatabaseAsync();

        await Initializer(PanelMode.Demo).PrepareDemoAsync();

        foreach (var account in DefaultAccounts.All)
        {
            var stored = await _accounts.GetPasswordHashAsync(account.Username);
            Assert.NotNull(stored);
            Assert.Equal(PasswordCheck.Succeeded, _hasher.Verify(account.Password, stored.Value.PasswordHash));
        }

        var admin = await _accounts.GetByUsernameAsync(DefaultAccounts.Admin.Username);
        Assert.True(admin!.IsInGroup(DefaultAccounts.AdminGroup));
        var owned = await _servers.ListByOwnerAsync(admin.Guid, 100, 0);
        Assert.Equal(DefaultAccounts.Servers.Select(s => s.Name).OrderBy(n => n), owned.Select(s => s.Name).OrderBy(n => n));
        Assert.False(_setup.IsRequired);
    }

    [Fact]
    public async Task Demo_StartedAgain_DuplicatesNothing()
    {
        await _db.CleanDatabaseAsync();
        await Initializer(PanelMode.Demo).PrepareDemoAsync();

        await Initializer(PanelMode.Demo).PrepareDemoAsync();

        Assert.Equal(DefaultAccounts.All.Count, (await _accounts.ListAsync(100, 0)).Count);
        Assert.Equal(DefaultAccounts.Servers.Count, (await _servers.ListAsync(100, 0)).Count);
        var adminGroup = await _groups.GetByNameAsync(DefaultAccounts.AdminGroup);
        Assert.Single(await _groups.GetMembersAsync(adminGroup!.Guid));
    }

    [Fact]
    public async Task Demo_UnlocksADefaultAccountLockedInProduction()
    {
        await _db.CleanDatabaseAsync();
        var id = await SeedAsync(DefaultAccounts.Admin.Username, DefaultAccounts.LockedForDefaultPassword);

        await Initializer(PanelMode.Demo).PrepareDemoAsync();

        var stored = await _accounts.GetPasswordHashAsync(DefaultAccounts.Admin.Username);
        Assert.Equal(id, stored!.Value.Id);
        Assert.Equal(PasswordCheck.Succeeded, _hasher.Verify(DefaultAccounts.Admin.Password, stored.Value.PasswordHash));
    }

    [Fact]
    public async Task Demo_LeavesAnAccountWithItsOwnPasswordAlone()
    {
        await _db.CleanDatabaseAsync();
        var ownHash = _hasher.Hash("a password of its own");
        await SeedAsync(DefaultAccounts.Admin.Username, ownHash);

        await Initializer(PanelMode.Demo).PrepareDemoAsync();

        Assert.Equal(ownHash, (await _accounts.GetPasswordHashAsync(DefaultAccounts.Admin.Username))!.Value.PasswordHash);
    }

    [Fact]
    public async Task Production_LocksDefaultAccountsThatStillUseTheirPublicPasswords()
    {
        await _db.CleanDatabaseAsync();
        var adminId = await SeedAsync("admin", _hasher.Hash("admin123"), DefaultAccounts.AdminGroup);
        await SeedAsync("default_user", _hasher.Hash("user123"));

        await Initializer(PanelMode.Production).PrepareProductionAsync();

        foreach (var account in DefaultAccounts.All)
        {
            Assert.Equal(DefaultAccounts.LockedForDefaultPassword,
                (await _accounts.GetPasswordHashAsync(account.Username))!.Value.PasswordHash);
        }

        // Locked, not deleted: the account and its group membership stay.
        var admin = await _accounts.GetByGuidAsync(adminId);
        Assert.True(admin!.IsInGroup(DefaultAccounts.AdminGroup));
        // No administrator can sign in any more, so the setup opens.
        Assert.True(_setup.IsRequired);
        Assert.True(File.Exists(_codeFile));
    }

    [Fact]
    public async Task Production_LockingAnAccount_EndsItsSessions_AndLeavesTheOthers()
    {
        await _db.CleanDatabaseAsync();
        var locked = await SeedAsync("admin", _hasher.Hash("admin123"), DefaultAccounts.AdminGroup);
        var kept = await SeedAsync("default_user", _hasher.Hash("a password of its own"));
        var sessions = new UserSessionRepository(new EndpointTestConnectionFactory(_db.ConnectionString));
        foreach (var user in new[] { locked, kept })
        {
            await sessions.StartAsync(new NewUserSession(user, user, DateTimeOffset.UtcNow, false, "203.0.113.9", null),
                (await _accounts.GetSessionStateAsync(user))!);
        }

        await Initializer(PanelMode.Production).PrepareProductionAsync();

        Assert.Equal("account locked", (await _accounts.GetSessionStateAsync(locked, locked))!.Session!.RevokedReason);
        Assert.False((await _accounts.GetSessionStateAsync(kept, kept))!.Session!.Revoked);
    }

    [Fact]
    public async Task Production_LeavesDefaultUsernamesWithTheirOwnPasswords()
    {
        await _db.CleanDatabaseAsync();
        var ownHash = _hasher.Hash("a real admin password");
        await SeedAsync("admin", ownHash, DefaultAccounts.AdminGroup);

        await Initializer(PanelMode.Production).PrepareProductionAsync();

        Assert.Equal(ownHash, (await _accounts.GetPasswordHashAsync("admin"))!.Value.PasswordHash);
        Assert.False(_setup.IsRequired);
    }

    [Fact]
    public async Task Production_WithoutAnyAdministrator_OpensTheSetup()
    {
        await _db.CleanDatabaseAsync();
        await SeedAsync("plain_user", _hasher.Hash("plain password"));

        await Initializer(PanelMode.Production).PrepareProductionAsync();

        Assert.True(_setup.IsRequired);
    }

    [Fact]
    public async Task Production_WithAnAdministrator_KeepsTheSetupClosed()
    {
        await _db.CleanDatabaseAsync();
        await SeedAsync("real_admin", _hasher.Hash("real admin password"), DefaultAccounts.AdminGroup);

        await Initializer(PanelMode.Production).PrepareProductionAsync();

        Assert.False(_setup.IsRequired);
        Assert.Equal(0, await _accounts.CountPasswordHashesStartingWithAsync(DefaultAccounts.LockedHashPrefix));
    }

    private PanelModeInitializer Initializer(PanelMode mode) =>
        new(new FixedMode(mode), _accounts, _groups, _servers, _hasher, _setup);

    private async Task<Guid> SeedAsync(string username, string passwordHash, string? group = null)
    {
        var id = Guid.NewGuid();
        await _accounts.CreateAsync(new Account(id, username, $"{username}@hedgehog.batacek.eu"), passwordHash);
        if (group != null)
        {
            var existing = await _groups.GetByNameAsync(group);
            var groupId = existing?.Guid ?? Guid.NewGuid();
            if (existing == null) await _groups.CreateAsync(new Group(groupId, group));
            await _groups.AddMemberAsync(groupId, id, 100);
        }

        return id;
    }

    private sealed class FixedMode(PanelMode mode) : IPanelModeProvider
    {
        public PanelMode Mode { get; } = mode;
    }
}
