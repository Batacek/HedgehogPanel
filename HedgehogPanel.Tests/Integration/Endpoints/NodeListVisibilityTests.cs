using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// What GET /api/nodes tells whom: administrators see everything about every node, anyone else
/// only the name and status of the nodes their own servers run on.
/// </summary>
/// <remarks>Each test class may sign in ten times per five minutes; this one signs in four times.</remarks>
[Collection("IntegrationTests")]
public class NodeListVisibilityTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private static readonly string KeyPin = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;
    private readonly NodeRepository _nodes;
    private readonly ServerRepository _servers;

    public NodeListVisibilityTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;

        var connections = new EndpointTestConnectionFactory(_db.ConnectionString);
        var config = new HedgehogConfig { Cache = new CacheConfig { Enabled = false } };
        var store = new InMemoryStore(new Mock<ILoggerService>().Object, config);
        _nodes = new NodeRepository(connections, store, config, TestSecrets.Protector());
        _servers = new ServerRepository(connections);
    }

    [Fact]
    public async Task TheSameNodes_AreShownInFullOnlyToAnAdministrator()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "nodes_admin");
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "nodes_user");
        var other = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "nodes_other");
        var own = await SeedNodeAsync("Node-Own", "10.77.0.1", 50771, user.Guid);
        var foreign = await SeedNodeAsync("Node-Foreign", "10.77.0.2", 50772, other.Guid);
        var empty = await SeedNodeAsync("Node-Empty", "10.77.0.3", 50773, owner: null);
        var adminClient = await LoggedInAsync(admin);
        await ClearCachedNodeListAsync(adminClient);

        // The administrator first, so the user's answer is given with the full list in the cache.
        var full = await adminClient.GetStringAsync("/api/nodes");
        var limited = await (await LoggedInAsync(user)).GetStringAsync("/api/nodes");

        var ownInFull = Entries(full).Single(e => e.GetProperty("name").GetString() == "Node-Own");
        Assert.Equal(
            new[]
            {
                "id", "name", "ipAddress", "port", "description", "status", "paired", "daemonUuid", "daemonVersion",
                "protocolVersion", "compatibility", "keyFingerprint", "lastError", "lastSeen", "createdAt"
            },
            PropertyNames(ownInFull));
        foreach (var node in new[] { own, foreign, empty })
        {
            Assert.All(PrivateParts(node), part => Assert.Contains(part, full));
        }

        var entry = Assert.Single(Entries(limited));
        Assert.Equal(new[] { "id", "name", "status" }, PropertyNames(entry));
        Assert.Equal(own.Guid.ToString(), entry.GetProperty("id").GetString());
        Assert.Equal("Node-Own", entry.GetProperty("name").GetString());
        Assert.Equal("Offline", entry.GetProperty("status").GetString());

        // Nothing of the rest anywhere in the answer, under whatever name.
        foreach (var node in new[] { own, foreign, empty })
        {
            Assert.All(PrivateParts(node), part => Assert.DoesNotContain(part, limited));
        }
        foreach (var hidden in new[] { foreign, empty })
        {
            Assert.DoesNotContain(hidden.Name, limited);
            Assert.DoesNotContain(hidden.Guid.ToString(), limited);
        }
    }

    [Fact]
    public async Task ANode_IsShownOnlyWhileItHostsAServerOfTheUser()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "nodes_moving");
        var other = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "nodes_taker");
        var node = await SeedNodeAsync("Node-Shared", "10.77.0.4", 50774, owner: null);
        var server = TestDataBuilder.CreateTestServer("Moving", nodeUuid: node.Guid);
        await _servers.CreateAsync(server);
        var client = await LoggedInAsync(user);

        Assert.Empty(Entries(await client.GetStringAsync("/api/nodes")));

        await _servers.AssignToUserAsync(server.Guid, user.Guid);
        Assert.Single(Entries(await client.GetStringAsync("/api/nodes")));

        await _servers.DeleteAsync(server.Guid);
        await SeedServerAsync(node.Guid, other.Guid);
        Assert.Empty(Entries(await client.GetStringAsync("/api/nodes")));
    }

    [Fact]
    public async Task AnAdministratorWithoutServers_StillSeesEveryNode()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "nodes_all");
        await SeedNodeAsync("Node-Any", "10.77.0.5", 50775, owner: null);
        var client = await LoggedInAsync(admin);
        await ClearCachedNodeListAsync(client);

        var names = Entries(await client.GetStringAsync("/api/nodes")).Select(e => e.GetProperty("name").GetString());

        Assert.Contains("Node-Any", names);
    }

    /// <summary>
    /// A paired node with something in every column, one server on it for <paramref name="owner"/>,
    /// or none when that is null. Written straight to the database, past the application's cache.
    /// </summary>
    private async Task<Node> SeedNodeAsync(string name, string ipAddress, int port, Guid? owner)
    {
        var node = new Node(Guid.NewGuid(), name, ipAddress, port, description: $"rack of {port}",
            status: NodeStatus.Offline, daemonUuid: Guid.NewGuid(), daemonVersion: $"7.{port}.1", protocolVersion: "2.0.0",
            daemonToken: $"token-{port}", lastError: $"Daemon at https://{ipAddress}:{port} could not be reached",
            lastSeen: new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await _nodes.CreateAsync(node);
        await _nodes.SaveKeyPinAsync(node.Guid, KeyPin, replacing: null);
        if (owner is { } user) await SeedServerAsync(node.Guid, user);
        return node;
    }

    private async Task SeedServerAsync(Guid nodeUuid, Guid owner)
    {
        var server = TestDataBuilder.CreateTestServer(nodeUuid: nodeUuid);
        await _servers.CreateAsync(server);
        await _servers.AssignToUserAsync(server.Guid, owner);
    }

    /// <summary>What only an administrator may read, as it appears in the answer.</summary>
    private static IEnumerable<string> PrivateParts(Node node) =>
    [
        node.IpAddress,
        node.Port.ToString(),
        node.Description!,
        node.DaemonUuid!.Value.ToString(),
        node.DaemonVersion!,
        node.LastError!,
        // Without the padding and signs of Base64 that JSON may escape.
        DaemonKeys.Fingerprint(KeyPin)[..20]
    ];

    /// <summary>
    /// Creating a node through the API drops the application's cached node list, so nodes seeded
    /// directly into the database show up in the administrator's next GET.
    /// </summary>
    private static async Task ClearCachedNodeListAsync(HttpClient adminClient)
    {
        var response = await adminClient.PostAsJsonAsync("/api/nodes",
            new { name = $"Node-Cache-{Guid.NewGuid():N}", ipAddress = "10.0.0.250", port = 50051, description = (string?)null });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static List<JsonElement> Entries(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateArray().ToList();

    private static IEnumerable<string> PropertyNames(JsonElement entry) => entry.EnumerateObject().Select(p => p.Name);

    private async Task<HttpClient> LoggedInAsync(Account account)
    {
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, account.Username);
        return client;
    }
}
