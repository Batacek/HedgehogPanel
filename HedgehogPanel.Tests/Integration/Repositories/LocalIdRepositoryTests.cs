using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Addressing;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

[Collection("IntegrationTests")]
public class LocalIdRepositoryTests
{
    private readonly PostgreSqlFixture _db;
    private readonly LocalIdRepository _repository;

    public LocalIdRepositoryTests(PostgreSqlFixture db)
    {
        _db = db;
        _repository = new LocalIdRepository(new EndpointTestConnectionFactory(db.ConnectionString));
    }

    // ---- Seeding ------------------------------------------------------------------------------

    private async Task<Guid> UserAsync(string username)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync("INSERT INTO users (uuid, username, email, password_hash) VALUES (@a, @b, @c, 'x')",
            id, username, $"{Guid.NewGuid():N}@hedgehog.batacek.eu");
        return id;
    }

    private async Task<Guid> ServerAsync(string name, Guid? owner = null)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync("INSERT INTO servers (uuid, name, hostname, daemon_port) VALUES (@a, @b, '', 22)", id, name);
        if (owner.HasValue) await OwnServerAsync(id, owner.Value);
        return id;
    }

    private Task OwnServerAsync(Guid server, Guid user) =>
        ExecuteAsync("INSERT INTO server_owners (server_uuid, user_uuid) VALUES (@a, @b)", server, user);

    private async Task<Guid> ServiceAsync(Guid server, string name, Guid? owner = null)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync("INSERT INTO services (uuid, server_uuid, name, type) VALUES (@a, @b, @c, 0)", id, server, name);
        if (owner.HasValue)
            await ExecuteAsync("INSERT INTO service_owners (service_uuid, user_uuid) VALUES (@a, @b)", id, owner.Value);
        return id;
    }

    private async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var names = new[] { "a", "b", "c" };
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue(names[i], values[i]);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<ServerLocalId> EntryAsync(Guid user, Guid server) =>
        (await _repository.ListServersAsync(user)).Single(e => e.ServerGuid == server);

    // ---- Owners' entries ----------------------------------------------------------------------

    [Fact]
    public async Task Ensure_NumbersTheUserAndTheirServers()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("Alice.Admin");
        var first = await ServerAsync("localhost test2", alice);
        var second = await ServerAsync("Web", alice);
        var third = await ServerAsync("web", alice);

        Assert.True(await _repository.EnsureAsync(alice));

        var me = await _repository.GetUserAsync(alice);
        Assert.Equal((byte)1, me!.LocalId);
        Assert.Equal("alice-admin", me.LocalDn);

        Assert.Equal((byte)1, (await EntryAsync(alice, first)).LocalId);
        Assert.Equal("localhost-test2", (await EntryAsync(alice, first)).LocalDn);
        Assert.Equal((byte)2, (await EntryAsync(alice, second)).LocalId);
        Assert.Equal("web", (await EntryAsync(alice, second)).LocalDn);
        Assert.Equal("web-2", (await EntryAsync(alice, third)).LocalDn);
        Assert.All(await _repository.ListServersAsync(alice), e => Assert.False(e.IsAlias));
    }

    [Fact]
    public async Task Ensure_DoesNothingTheSecondTime()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await ServerAsync("db", alice);

        Assert.True(await _repository.EnsureAsync(alice));
        Assert.False(await _repository.EnsureAsync(alice));
    }

    [Fact]
    public async Task Ensure_ForAnAccountThatIsGone_DoesNothing()
    {
        await _db.CleanDatabaseAsync();

        Assert.False(await _repository.EnsureAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task UserLabels_AreUniqueAcrossThePanel()
    {
        await _db.CleanDatabaseAsync();
        var a = await UserAsync("alice.bob");
        var b = await UserAsync("alice_bob");

        await _repository.EnsureAsync(a);
        await _repository.EnsureAsync(b);

        Assert.Equal("alice-bob", (await _repository.GetUserAsync(a))!.LocalDn);
        Assert.Equal("alice-bob-2", (await _repository.GetUserAsync(b))!.LocalDn);
        Assert.NotEqual((await _repository.GetUserAsync(a))!.LocalId, (await _repository.GetUserAsync(b))!.LocalId);
    }

    [Fact]
    public async Task ServerLists_OfDifferentUsers_AreSeparate()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var bob = await UserAsync("bob");
        var hers = await ServerAsync("db", alice);
        var his = await ServerAsync("db", bob);

        await _repository.EnsureAsync(alice);
        await _repository.EnsureAsync(bob);

        Assert.Equal((byte)1, (await EntryAsync(alice, hers)).LocalId);
        Assert.Equal((byte)1, (await EntryAsync(bob, his)).LocalId);
        Assert.Equal("db", (await EntryAsync(bob, his)).LocalDn);
    }

    [Fact]
    public async Task ASharedServer_GetsANumberInEveryOwnersList()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var bob = await UserAsync("bob");
        await ServerAsync("first", bob);
        var shared = await ServerAsync("shared", alice);
        await OwnServerAsync(shared, bob);

        await _repository.EnsureAsync(alice);
        await _repository.EnsureAsync(bob);

        Assert.Equal((byte)1, (await EntryAsync(alice, shared)).LocalId);
        Assert.Equal((byte)2, (await EntryAsync(bob, shared)).LocalId);
    }

    [Fact]
    public async Task FreedNumbers_ComeBackOnlyAfterTheOthers()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await ServerAsync("one", alice);
        await ServerAsync("two", alice);
        var three = await ServerAsync("three", alice);
        await _repository.EnsureAsync(alice);

        await ExecuteAsync("DELETE FROM servers WHERE uuid = @a", three);
        var four = await ServerAsync("four", alice);
        await _repository.EnsureAsync(alice);

        Assert.Equal((byte)4, (await EntryAsync(alice, four)).LocalId);
    }

    [Fact]
    public async Task Numbering_WrapsRoundToTheFirstFreeNumber()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await ServerAsync("one", alice);
        var two = await ServerAsync("two", alice);
        await _repository.EnsureAsync(alice);
        await ExecuteAsync("DELETE FROM servers WHERE uuid = @a", two);
        await ExecuteAsync("UPDATE local_id_cursors SET last_id = 254 WHERE scope = @a", $"servers:{alice}");

        var next = await ServerAsync("next", alice);
        await _repository.EnsureAsync(alice);

        Assert.Equal((byte)2, (await EntryAsync(alice, next)).LocalId);
    }

    [Fact]
    public async Task AFullList_StillGivesALabel()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await ExecuteAsync("""
            WITH s AS (
                INSERT INTO servers (uuid, name, hostname, daemon_port)
                SELECT gen_random_uuid(), 'filler ' || g, '', 22 FROM generate_series(1, 254) g
                RETURNING uuid, name)
            INSERT INTO server_local_ids (user_uuid, server_uuid, local_id, local_dn, is_alias)
            SELECT @a, uuid, substring(name from 8)::int, 'filler-' || substring(name from 8), TRUE FROM s
            """, alice);
        var extra = await ServerAsync("extra", alice);

        await _repository.EnsureAsync(alice);

        var entry = await EntryAsync(alice, extra);
        Assert.Null(entry.LocalId);
        Assert.Equal("extra", entry.LocalDn);
    }

    [Fact]
    public async Task Ensure_DropsOwnerEntriesOfServersNoLongerOwned_ButKeepsAliases()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var owned = await ServerAsync("owned", alice);
        var other = await ServerAsync("other");
        await _repository.EnsureAsync(alice);
        await _repository.SetServerAsync(alice, other, 50, null);

        await ExecuteAsync("DELETE FROM server_owners WHERE server_uuid = @a", owned);
        Assert.True(await _repository.EnsureAsync(alice));

        var entries = await _repository.ListServersAsync(alice);
        Assert.DoesNotContain(entries, e => e.ServerGuid == owned);
        Assert.Contains(entries, e => e.ServerGuid == other && e.IsAlias);
    }

    [Fact]
    public async Task AnAlias_BecomesAnOwnerEntryOnceTheServerIsOwned()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var server = await ServerAsync("later");
        await _repository.EnsureAsync(alice);
        await _repository.SetServerAsync(alice, server, 9, "mine");

        await OwnServerAsync(server, alice);
        await _repository.EnsureAsync(alice);

        var entry = await EntryAsync(alice, server);
        Assert.False(entry.IsAlias);
        Assert.Equal((byte)9, entry.LocalId);
        Assert.Equal("mine", entry.LocalDn);
    }

    [Fact]
    public async Task DeletingAServerOrUser_DropsTheirEntries()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var server = await ServerAsync("db", alice);
        await _repository.EnsureAsync(alice);

        await ExecuteAsync("DELETE FROM servers WHERE uuid = @a", server);
        Assert.Empty(await _repository.ListServersAsync(alice));

        await ExecuteAsync("DELETE FROM users WHERE uuid = @a", alice);
        Assert.Null(await _repository.GetUserAsync(alice));
    }

    [Fact]
    public async Task ConcurrentEnsures_NeverGiveOutANumberTwice()
    {
        await _db.CleanDatabaseAsync();
        var users = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => UserAsync($"racer{i}")));
        foreach (var user in users)
            for (var i = 0; i < 5; i++) await ServerAsync($"s{i}", user);

        // Every user twice at once, all users at once.
        await Task.WhenAll(users.Concat(users).Select(u => _repository.EnsureAsync(u)));

        var entries = await _repository.LoadAllAsync();
        Assert.Equal(users.Length, entries.Users.Count);
        Assert.Equal(users.Length, entries.Users.Select(u => u.LocalId).Distinct().Count());
        Assert.Equal(users.Length * 5, entries.Servers.Count);
        foreach (var list in entries.Servers.GroupBy(s => s.UserGuid))
            Assert.Equal(new byte?[] { 1, 2, 3, 4, 5 }, list.Select(s => s.LocalId).OrderBy(n => n));
    }

    [Fact]
    public async Task ConcurrentEnsuresAndChanges_ToOneList_AllSucceed()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var owned = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => ServerAsync($"own{i}", alice)));
        var others = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => ServerAsync($"other{i}")));

        // Aliases with chosen numbers, renames of owned servers and ensures, all at once.
        var work = others.Select((s, i) => (Task)_repository.SetServerAsync(alice, s, (byte)(100 + i), null))
            .Concat(owned.Select((s, i) => (Task)_repository.SetServerAsync(alice, s, null, $"renamed-{i}")))
            .Concat(Enumerable.Range(0, 5).Select(_ => (Task)_repository.EnsureAsync(alice)));
        await Task.WhenAll(work);

        var entries = await _repository.ListServersAsync(alice);
        Assert.Equal(10, entries.Count);
        Assert.Equal(10, entries.Select(e => e.LocalId).Distinct().Count());
        Assert.Equal(10, entries.Select(e => e.LocalDn).Distinct().Count());
        Assert.Equal(5, entries.Count(e => e.IsAlias));
    }

    // ---- Services -----------------------------------------------------------------------------

    [Fact]
    public async Task Ensure_NumbersServicesOnOwnedServers_PerServer()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var db1 = await ServerAsync("db1", alice);
        var db2 = await ServerAsync("db2", alice);
        var web = await ServiceAsync(db1, "Web");
        var api = await ServiceAsync(db1, "API");
        var other = await ServiceAsync(db2, "Web");

        await _repository.EnsureAsync(alice);

        var onDb1 = await _repository.ListServicesAsync(alice, db1);
        Assert.Equal(new byte?[] { 1, 2 }, onDb1.Select(s => s.LocalId));
        Assert.Equal(new[] { "web", "api" }, onDb1.Select(s => s.LocalDn));
        var onDb2 = Assert.Single(await _repository.ListServicesAsync(alice, db2));
        Assert.Equal(other, onDb2.ServiceGuid);
        Assert.Equal((byte)1, onDb2.LocalId);
        Assert.Equal(web, (await _repository.FindServiceAsync(alice, db1, AddressPart.Of("web")))!.ServiceGuid);
        Assert.Equal(api, (await _repository.FindServiceAsync(alice, db1, AddressPart.Of(2)))!.ServiceGuid);
    }

    [Fact]
    public async Task AServiceOwner_WithoutAnEntryForItsServer_GetsNoEntry()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var bob = await UserAsync("bob");
        var bobs = await ServerAsync("bobs", bob);
        await ServiceAsync(bobs, "hers", alice);

        await _repository.EnsureAsync(alice);

        // The server's name is not hers to see, so it is not put into her list for her.
        Assert.Empty(await _repository.ListServersAsync(alice));
        Assert.Empty(await _repository.ListServicesAsync(alice, bobs));
    }

    [Fact]
    public async Task SetService_GivesItsServerAnAliasFirst()
    {
        await _db.CleanDatabaseAsync();
        var admin = await UserAsync("admin");
        var server = await ServerAsync("unowned");
        var service = await ServiceAsync(server, "cache");

        var entry = await _repository.SetServiceAsync(admin, service, 4, null);

        Assert.True(entry.IsAlias);
        Assert.Equal((byte)4, entry.LocalId);
        Assert.Equal("cache", entry.LocalDn);
        var serverEntry = await EntryAsync(admin, server);
        Assert.True(serverEntry.IsAlias);
        Assert.Equal("unowned", serverEntry.LocalDn);
    }

    [Fact]
    public async Task RemovingAServerAlias_RemovesTheServicesUnderIt()
    {
        await _db.CleanDatabaseAsync();
        var admin = await UserAsync("admin");
        var server = await ServerAsync("unowned");
        var service = await ServiceAsync(server, "cache");
        await _repository.SetServiceAsync(admin, service, null, null);

        Assert.Equal(AliasRemoval.Removed, await _repository.RemoveServerAliasAsync(admin, server));

        Assert.Empty(await _repository.ListServicesAsync(admin, server));
    }

    // ---- Changes made by users ----------------------------------------------------------------

    [Fact]
    public async Task SetServer_ChangesTheNumberAndLabel_OrKeepsWhatIsLeftOut()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var server = await ServerAsync("db", alice);
        await _repository.EnsureAsync(alice);

        await _repository.SetServerAsync(alice, server, 200, null);
        Assert.Equal((byte)200, (await EntryAsync(alice, server)).LocalId);
        Assert.Equal("db", (await EntryAsync(alice, server)).LocalDn);

        await _repository.SetServerAsync(alice, server, null, "main");
        Assert.Equal((byte)200, (await EntryAsync(alice, server)).LocalId);
        Assert.Equal("main", (await EntryAsync(alice, server)).LocalDn);
    }

    [Fact]
    public async Task SetServer_RefusesANumberOrLabelTakenInTheList()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var first = await ServerAsync("first", alice);
        var second = await ServerAsync("second", alice);
        await _repository.EnsureAsync(alice);

        var number = await Assert.ThrowsAsync<DuplicateEntityException>(() => _repository.SetServerAsync(alice, second, 1, null));
        var label = await Assert.ThrowsAsync<DuplicateEntityException>(() => _repository.SetServerAsync(alice, second, null, "first"));

        Assert.Equal("number", number.Field);
        Assert.Equal("label", label.Field);
        Assert.Equal((byte)2, (await EntryAsync(alice, second)).LocalId);
        Assert.Equal((byte)1, (await EntryAsync(alice, first)).LocalId);
    }

    [Fact]
    public async Task SetServer_RefusesAnAliasWithATakenNumber()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        await ServerAsync("first", alice);
        var other = await ServerAsync("other");
        await _repository.EnsureAsync(alice);

        await Assert.ThrowsAsync<DuplicateEntityException>(() => _repository.SetServerAsync(alice, other, 1, null));

        Assert.DoesNotContain(await _repository.ListServersAsync(alice), e => e.ServerGuid == other);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(255, null)]
    [InlineData(null, "Bad Label")]
    [InlineData(null, "123")]
    public async Task SetServer_RefusesValuesOutsideTheRules(int? number, string? label)
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var server = await ServerAsync("db", alice);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _repository.SetServerAsync(alice, server, number.HasValue ? (byte)number.Value : null, label));
    }

    [Fact]
    public async Task SetServer_ForAServerThatIsGone_IsNotFound()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");

        await Assert.ThrowsAsync<EntityNotFoundException>(() => _repository.SetServerAsync(alice, Guid.NewGuid(), 5, null));
    }

    [Fact]
    public async Task RemoveServerAlias_OnlyRemovesAliases()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var owned = await ServerAsync("owned", alice);
        var other = await ServerAsync("other");
        await _repository.EnsureAsync(alice);
        await _repository.SetServerAsync(alice, other, null, null);

        Assert.Equal(AliasRemoval.NotAnAlias, await _repository.RemoveServerAliasAsync(alice, owned));
        Assert.Equal(AliasRemoval.Removed, await _repository.RemoveServerAliasAsync(alice, other));
        Assert.Equal(AliasRemoval.NotFound, await _repository.RemoveServerAliasAsync(alice, other));
        Assert.Single(await _repository.ListServersAsync(alice));
    }

    // ---- Who may see what ---------------------------------------------------------------------

    [Fact]
    public async Task Visibility_FollowsTheServerList()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var bob = await UserAsync("bob");
        var hers = await ServerAsync("hers", alice);
        var unowned = await ServerAsync("unowned");
        var hersService = await ServiceAsync(hers, "web");
        var unownedService = await ServiceAsync(unowned, "web");

        // An owner sees their server and its services.
        Assert.NotNull(await _repository.GetVisibleServerAsync(alice, false, hers));
        Assert.Equal(hers, (await _repository.GetVisibleServiceAsync(alice, false, hersService))!.ServerGuid);

        // Others do not, administrators included.
        Assert.Null(await _repository.GetVisibleServerAsync(bob, false, hers));
        Assert.Null(await _repository.GetVisibleServerAsync(bob, true, hers));
        Assert.Null(await _repository.GetVisibleServiceAsync(bob, true, hersService));

        // Servers nobody owns: administrators only.
        Assert.Null(await _repository.GetVisibleServerAsync(bob, false, unowned));
        Assert.NotNull(await _repository.GetVisibleServerAsync(bob, true, unowned));
        Assert.Null(await _repository.GetVisibleServiceAsync(bob, false, unownedService));
        Assert.NotNull(await _repository.GetVisibleServiceAsync(bob, true, unownedService));

        // Nothing for what does not exist.
        Assert.Null(await _repository.GetVisibleServerAsync(alice, true, Guid.NewGuid()));
    }

    [Fact]
    public async Task OwningAServiceAlone_DoesNotShowItsServer()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var bob = await UserAsync("bob");
        var bobs = await ServerAsync("bobs", bob);
        var service = await ServiceAsync(bobs, "hers", alice);

        Assert.Null(await _repository.GetVisibleServerAsync(alice, false, bobs));
        Assert.Null(await _repository.GetVisibleServiceAsync(alice, false, service));
    }
}
