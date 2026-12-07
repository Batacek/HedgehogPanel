using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>End-to-end tests for short addresses: /api/local-ids and the addresses in other answers.</summary>
[Collection("IntegrationTests")]
public class LocalIdEndpointsTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public LocalIdEndpointsTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    private ServerRepository Servers => new(new EndpointTestConnectionFactory(_db.ConnectionString));

    private async Task<Guid> ServerAsync(string name, Account? owner)
    {
        var server = TestDataBuilder.CreateTestServer(name, "srv.hedgehog.batacek.eu");
        await Servers.CreateAsync(server);
        if (owner != null) await Servers.AssignToUserAsync(server.Guid, owner.Guid);
        return server.Guid;
    }

    private async Task<Guid> ServiceAsync(Guid server, string name)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO services (uuid, server_uuid, name, type) VALUES (@a, @b, @c, 0)", conn);
        cmd.Parameters.AddWithValue("a", id);
        cmd.Parameters.AddWithValue("b", server);
        cmd.Parameters.AddWithValue("c", name);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    /// <summary>Numbers the user's account and what they own, as the panel does after a change or at startup.</summary>
    private Task NumberAsync(params Account[] users) =>
        Task.WhenAll(users.Select(u => _factory.Services.GetRequiredService<ILocalIdRegistry>().EnsureAsync(u.Guid)));

    private static async Task<JsonElement> ResolveAsync(HttpClient client, string address)
    {
        var response = await client.GetAsync($"/api/local-ids/resolve?q={Uri.EscapeDataString(address)}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("matches");
    }

    private static Guid[] Ids(JsonElement matches) => matches.EnumerateArray().Select(m => m.GetProperty("id").GetGuid()).ToArray();

    [Fact]
    public async Task Resolve_WhenNotAuthenticated_IsRejected()
    {
        var client = EndpointTestSupport.NewClient(_factory);

        var response = await client.GetAsync("/api/local-ids/resolve?q=1");

        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.Unauthorized,
            $"Expected redirect or 401 but got {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task AnOwner_FindsTheirServerAndService_InEveryForm()
    {
        await _db.CleanDatabaseAsync();
        var alice = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_alice");
        var server = await ServerAsync("DB One", alice);
        var service = await ServiceAsync(server, "Web");
        await NumberAsync(alice);

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, alice.Username);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/me");
        var myNumber = me.GetProperty("localId").GetInt32();
        var myLabel = me.GetProperty("localDn").GetString();

        foreach (var address in new[] { "1", "db-one", "1.0", "0.db-one", $"{myNumber}.1.0", $"0.db-one.{myLabel}" })
            Assert.Equal(new[] { server }, Ids(await ResolveAsync(client, address)));

        foreach (var address in new[] { "1.1", "web.db-one", $"{myNumber}.1.1", $"web.db-one.{myLabel}" })
            Assert.Contains(service, Ids(await ResolveAsync(client, address)));

        var match = (await ResolveAsync(client, "web.db-one")).EnumerateArray().First();
        Assert.Equal("service", match.GetProperty("kind").GetString());
        Assert.Equal(server, match.GetProperty("serverId").GetGuid());
        Assert.Equal("Web", match.GetProperty("name").GetString());
        Assert.Equal($"{myNumber}.1.1", match.GetProperty("address").GetString());
        Assert.Equal($"web.db-one.{myLabel}", match.GetProperty("dnsAddress").GetString());

        // The server list shows the address too.
        var listed = (await client.GetFromJsonAsync<JsonElement>("/api/servers")).EnumerateArray().Single();
        Assert.Equal(1, listed.GetProperty("localId").GetInt32());
        Assert.Equal("db-one", listed.GetProperty("localDn").GetString());
        Assert.Equal($"{myNumber}.1.0", listed.GetProperty("address").GetString());
    }

    [Fact]
    public async Task Resolve_RefusesWhatIsNotAnAddress()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_bad");
        await NumberAsync(user);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, user.Username);

        foreach (var input in new[] { "", "1.2.3.4", "255", "web.5", "a'; DROP TABLE users;--", new string('a', 500) })
        {
            var response = await client.GetAsync($"/api/local-ids/resolve?q={Uri.EscapeDataString(input)}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var missingQuery = await client.GetAsync("/api/local-ids/resolve");
        Assert.Equal(HttpStatusCode.BadRequest, missingQuery.StatusCode);
    }

    [Fact]
    public async Task AnotherUsersServer_CannotBeFoundOrAliased_AndLooksLikeNothing()
    {
        await _db.CleanDatabaseAsync();
        var alice = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_owner");
        var mallory = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_mallory");
        var server = await ServerAsync("secret", alice);
        var service = await ServiceAsync(server, "vault");
        await NumberAsync(alice, mallory);

        var registry = _factory.Services.GetRequiredService<ILocalIdRegistry>();
        var aliceEntry = (await registry.GetUserAsync(alice.Guid))!;

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, mallory.Username);

        // Exists but hidden, and does not exist: the same empty answer.
        var hidden = await client.GetStringAsync($"/api/local-ids/resolve?q={aliceEntry.LocalId}.1.0");
        var missing = await client.GetStringAsync($"/api/local-ids/resolve?q={aliceEntry.LocalId}.2.0");
        Assert.Equal(missing, hidden);
        Assert.Empty(Ids(await ResolveAsync(client, $"0.secret.{aliceEntry.LocalDn}")));
        Assert.Empty(Ids(await ResolveAsync(client, $"vault.secret.{aliceEntry.LocalDn}")));
        Assert.Empty(Ids(await ResolveAsync(client, $"{aliceEntry.LocalId}.1")));

        // Neither can it be put into their own list.
        var alias = await client.PutAsJsonAsync($"/api/local-ids/servers/{server}", new { localId = 7 });
        var serviceAlias = await client.PutAsJsonAsync($"/api/local-ids/services/{service}", new { localId = 7 });
        var unknown = await client.PutAsJsonAsync($"/api/local-ids/servers/{Guid.NewGuid()}", new { localId = 7 });
        Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, serviceAlias.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await alias.Content.ReadAsStringAsync());
        Assert.Empty(await registry.ListServersAsync(mallory.Guid));
    }

    [Fact]
    public async Task ACoOwner_FindsTheServerInTheOtherOwnersList()
    {
        await _db.CleanDatabaseAsync();
        var alice = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_first");
        var bob = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_second");
        await ServerAsync("only-hers", alice);
        var shared = await ServerAsync("shared", alice);
        await Servers.AssignToUserAsync(shared, bob.Guid);
        await NumberAsync(alice, bob);
        var aliceEntry = (await _factory.Services.GetRequiredService<ILocalIdRegistry>().GetUserAsync(alice.Guid))!;

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, bob.Username);

        Assert.Equal(new[] { shared }, Ids(await ResolveAsync(client, $"{aliceEntry.LocalId}.2.0")));
        Assert.Equal(new[] { shared }, Ids(await ResolveAsync(client, "1")));          // his own number for it
        Assert.Empty(Ids(await ResolveAsync(client, $"{aliceEntry.LocalId}.1.0")));     // hers alone
    }

    [Fact]
    public async Task AUser_RenumbersTheirServer_WithinTheRules()
    {
        await _db.CleanDatabaseAsync();
        var alice = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_renum");
        var first = await ServerAsync("first", alice);
        var second = await ServerAsync("second", alice);
        await NumberAsync(alice);

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, alice.Username);

        var set = await client.PutAsJsonAsync($"/api/local-ids/servers/{first}", new { localId = 254, localDn = "Main" });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var body = await set.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(254, body.GetProperty("localId").GetInt32());
        Assert.Equal("main", body.GetProperty("localDn").GetString());
        Assert.False(body.GetProperty("isAlias").GetBoolean());
        Assert.Equal(new[] { first }, Ids(await ResolveAsync(client, "254")));
        Assert.Equal(new[] { first }, Ids(await ResolveAsync(client, "main")));

        var taken = await client.PutAsJsonAsync($"/api/local-ids/servers/{second}", new { localId = 254 });
        var takenLabel = await client.PutAsJsonAsync($"/api/local-ids/servers/{second}", new { localDn = "main" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, takenLabel.StatusCode);

        foreach (var invalid in new object[] { new { localId = 0 }, new { localId = 255 }, new { localId = -1 }, new { localDn = "1234" },
                     new { localDn = "has space" }, new { localDn = new string('a', 64) }, new { } })
        {
            var response = await client.PutAsJsonAsync($"/api/local-ids/servers/{second}", invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var badId = await client.PutAsJsonAsync("/api/local-ids/servers/not-a-guid", new { localId = 5 });
        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);

        // An owner's own entry is not an alias and stays.
        var remove = await client.DeleteAsync($"/api/local-ids/servers/{first}");
        Assert.Equal(HttpStatusCode.Conflict, remove.StatusCode);
    }

    [Fact]
    public async Task AnAdministrator_AliasesAnUnownedServer_AndRemovesTheAlias()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "lid_admin");
        var unowned = await ServerAsync("orphan", null);
        var service = await ServiceAsync(unowned, "cron");
        await NumberAsync(admin);

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);

        Assert.Empty(Ids(await ResolveAsync(client, "orphan")));

        var alias = await client.PutAsJsonAsync($"/api/local-ids/servers/{unowned}", new { localId = 9 });
        Assert.Equal(HttpStatusCode.OK, alias.StatusCode);
        Assert.True((await alias.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isAlias").GetBoolean());
        var serviceAlias = await client.PutAsJsonAsync($"/api/local-ids/services/{service}", new { localDn = "jobs" });
        Assert.Equal(HttpStatusCode.OK, serviceAlias.StatusCode);

        Assert.Equal(new[] { unowned }, Ids(await ResolveAsync(client, "9")));
        Assert.Equal(new[] { unowned }, Ids(await ResolveAsync(client, "orphan")));
        Assert.Contains(service, Ids(await ResolveAsync(client, "jobs.orphan")));

        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/local-ids/services/{service}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/local-ids/services/{service}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/local-ids/servers/{unowned}")).StatusCode);
        Assert.Empty(Ids(await ResolveAsync(client, "9")));
    }

    [Fact]
    public async Task AnotherUsersAlias_IsNotUsedInTheirQualifiedAddresses()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "lid_aliaser");
        var otherAdmin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "lid_looker");
        var unowned = await ServerAsync("orphan", null);
        await NumberAsync(admin, otherAdmin);
        var registry = _factory.Services.GetRequiredService<ILocalIdRegistry>();
        await registry.SetServerAsync(admin.Guid, true, unowned, 3, null);
        var adminEntry = (await registry.GetUserAsync(admin.Guid))!;

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, otherAdmin.Username);

        // The other administrator may see the server, but not through someone else's alias.
        Assert.Empty(Ids(await ResolveAsync(client, $"{adminEntry.LocalId}.3.0")));
        Assert.Empty(Ids(await ResolveAsync(client, $"0.orphan.{adminEntry.LocalDn}")));
    }

    [Fact]
    public async Task ANewServerOwner_IsNumberedWhenTheServerIsAssigned()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "lid_creator");
        var owner = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "lid_new_owner");
        await NumberAsync(admin);

        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);

        var created = await client.PostAsJsonAsync("/api/admin/servers", new { name = "Fresh", ownerUsername = owner.Username });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var registry = _factory.Services.GetRequiredService<ILocalIdRegistry>();
        Assert.NotNull(await registry.GetUserAsync(owner.Guid));
        var entry = Assert.Single(await registry.ListServersAsync(owner.Guid));
        Assert.Equal((byte)1, entry.LocalId);
        Assert.Equal("fresh", entry.LocalDn);
    }
}
