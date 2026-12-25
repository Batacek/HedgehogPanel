using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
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
/// Which addresses nodes can be given through the API, what giving another one does to the
/// pairing, and what the audit log says about it.
/// </summary>
/// <remarks>
/// Login is rate limited to ten attempts per five minutes for each application, and this
/// class gets an application of its own. Keep the logins in this class under that limit.
/// </remarks>
[Collection("IntegrationTests")]
public class NodeAddressEndpointsTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string DaemonToken = "daemon-token-that-must-stay-on-the-server";

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public NodeAddressEndpointsTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task Create_WithARefusedAddress_Returns400_AndIsRecorded()
    {
        var (client, admin) = await AdminAsync("addr_create");
        string[] refused =
        [
            "169.254.169.254", "0251.0376.0251.0376", "0xa9.0xfe.0xa9.0xfe", "::ffff:169.254.169.254", "[fe80::1]",
            "fe80::1%1", "64:ff9b::a9fe:a9fe", "2002:a9fe:a9fe::", "::169.254.169.254", "0.0.0.0", "::", "224.0.0.1",
            "255.255.255.255", "fd00:ec2::254"
        ];

        foreach (var address in refused)
        {
            var response = await client.PostAsJsonAsync("/api/nodes", Request("Node-Refused", address));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
            Assert.Contains("is not allowed", error);
        }

        Assert.Empty(await Nodes().ListAsync(100, 0));
        var events = await EventsAsync(client, "Node.Created");
        Assert.Equal(refused.Length, events.Count);
        Assert.All(events, e => Assert.False(e.GetProperty("success").GetBoolean()));
        var first = events[^1];
        Assert.Equal(admin.Guid, first.GetProperty("actorUserId").GetGuid());
        Assert.Equal("Node-Refused", Detail(first, "name"));
        Assert.Equal("169.254.169.254", Detail(first, "address"));
        Assert.Equal("50051", Detail(first, "port"));
        Assert.Contains("link-local", Detail(first, "reason"));
        Assert.False(first.GetProperty("details").TryGetProperty("nodeId", out _));
    }

    [Fact]
    public async Task Create_WithAnyOtherAddress_IsStoredAndRecorded_AndNamesAreNotResolved()
    {
        var (client, admin) = await AdminAsync("addr_allowed");
        // Names are judged when the panel connects, so even one that leads to a refused address is stored.
        string[] allowed = ["127.0.0.1", "[::1]", "10.0.0.5", "100.100.1.2", "fd7a:115c:a1e0::1", "metadata.google.internal"];

        foreach (var address in allowed)
        {
            var response = await client.PostAsJsonAsync("/api/nodes", Request($"Node at {address}", address));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var events = await EventsAsync(client, "Node.Created");
        Assert.Equal(allowed.Length, events.Count);
        Assert.All(events, e => Assert.True(e.GetProperty("success").GetBoolean()));
        var stored = await Nodes().ListAsync(100, 0);
        foreach (var entry in events)
        {
            var node = stored.Single(n => n.Guid.ToString() == Detail(entry, "nodeId"));
            Assert.Equal(admin.Guid, entry.GetProperty("actorUserId").GetGuid());
            Assert.Equal(node.Name, Detail(entry, "name"));
            Assert.Equal(node.IpAddress, Detail(entry, "address"));
            Assert.Equal("50051", Detail(entry, "port"));
        }
    }

    [Fact]
    public async Task Update_ToARefusedAddress_Returns400_ChangesNothing_AndIsRecorded()
    {
        var (client, _) = await AdminAsync("addr_update");
        var node = await SeedPairedNodeAsync("Node-Stays", "10.0.0.20");

        var response = await client.PutAsJsonAsync($"/api/nodes/{node.Guid}", Request("Node-Renamed", "::ffff:169.254.169.254", 80));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("is not allowed", await response.Content.ReadAsStringAsync());
        var stored = await Nodes().GetByGuidAsync(node.Guid);
        Assert.Equal("Node-Stays", stored!.Name);
        Assert.Equal("10.0.0.20", stored.IpAddress);
        Assert.Equal(DaemonToken, stored.DaemonToken);
        var entry = Assert.Single(await EventsAsync(client, "Node.Updated"));
        Assert.False(entry.GetProperty("success").GetBoolean());
        Assert.Equal(node.Guid.ToString(), Detail(entry, "nodeId"));
        Assert.Equal("::ffff:169.254.169.254", Detail(entry, "address"));
        Assert.Equal("80", Detail(entry, "port"));
        Assert.Equal("10.0.0.20", Detail(entry, "previousAddress"));
        Assert.Equal("50051", Detail(entry, "previousPort"));
        Assert.Contains("link-local", Detail(entry, "reason"));
    }

    [Fact]
    public async Task Update_SaysWhetherThePairingWasRemoved()
    {
        // The test applications talk to daemons without TLS, so no key protects the token.
        var (client, _) = await AdminAsync("addr_move");
        var node = await SeedPairedNodeAsync("Node-Moves", "10.0.0.21");

        var renamed = await PutAsync(client, node, Request("Node-Moved", "10.0.0.21"));
        var moved = await PutAsync(client, node, Request("Node-Moved", "10.0.0.22", 50052));
        var movedAgain = await PutAsync(client, node, Request("Node-Moved", "10.0.0.23", 50052));

        Assert.False(renamed.GetProperty("pairingRemoved").GetBoolean());
        Assert.True(moved.GetProperty("pairingRemoved").GetBoolean());
        Assert.Contains("pair the node again", moved.GetProperty("message").GetString());
        Assert.False(movedAgain.GetProperty("pairingRemoved").GetBoolean());

        var listed = Assert.Single((await client.GetFromJsonAsync<JsonElement>("/api/nodes")).EnumerateArray());
        Assert.Equal("Unpaired", listed.GetProperty("status").GetString());
        Assert.False(listed.GetProperty("paired").GetBoolean());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("daemonUuid").ValueKind);

        var events = await EventsAsync(client, "Node.Updated");
        Assert.Equal(3, events.Count);
        var move = events[1];
        Assert.True(move.GetProperty("success").GetBoolean());
        Assert.Equal("10.0.0.22", Detail(move, "address"));
        Assert.Equal("50052", Detail(move, "port"));
        Assert.Equal("10.0.0.21", Detail(move, "previousAddress"));
        Assert.Equal("50051", Detail(move, "previousPort"));
        Assert.Equal("True", Detail(move, "pairingRemoved"));
        Assert.Equal("False", Detail(events[2], "pairingRemoved"));
        Assert.DoesNotContain(DaemonToken, events.Select(e => e.GetRawText()).Aggregate(string.Concat));
    }

    [Fact]
    public async Task Delete_RecordsWhatWasDeleted()
    {
        var (client, admin) = await AdminAsync("addr_delete");
        var node = await SeedPairedNodeAsync("Node-Gone", "10.0.0.24");

        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/nodes/{node.Guid}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/nodes/{node.Guid}")).StatusCode);

        var entry = Assert.Single(await EventsAsync(client, "Node.Deleted"));
        Assert.True(entry.GetProperty("success").GetBoolean());
        Assert.Equal(admin.Guid, entry.GetProperty("actorUserId").GetGuid());
        Assert.Equal(node.Guid.ToString(), Detail(entry, "nodeId"));
        Assert.Equal("Node-Gone", Detail(entry, "name"));
        Assert.Equal("10.0.0.24", Detail(entry, "address"));
        Assert.Equal("50051", Detail(entry, "port"));
    }

    [Fact]
    public async Task ControlCharactersAndLongAddresses_DoNotKeepAnAttemptOutOfTheLog()
    {
        var (client, _) = await AdminAsync("addr_control");

        // PostgreSQL refuses JSON with a NUL character, and with it the whole event.
        await client.PostAsJsonAsync("/api/nodes", Request("nul\0 line\r\nbreak \u001b[31m \"quoted\"", "169.254.169.254"));
        await client.PostAsJsonAsync("/api/nodes", Request("Node-Long", "fe80::1%" + new string('z', 100_000)));

        var events = await EventsAsync(client, "Node.Created");
        Assert.Equal(2, events.Count);
        Assert.Equal("nul\\u0000 line\\r\\nbreak \\u001b[31m \"quoted\"", Detail(events[1], "name"));
        Assert.True(Detail(events[0], "address")!.Length <= 256);
        Assert.StartsWith("fe80::1%zzz", Detail(events[0], "address"));
    }

    [Fact]
    public async Task ANodeStoredEarlierWithARefusedAddress_Stays_AndGoesOfflineWithTheReason()
    {
        var (client, _) = await AdminAsync("addr_stored");
        var node = await SeedPairedNodeAsync("Node-Old", "169.254.10.10");

        var response = await client.PostAsync($"/api/nodes/{node.Guid}/ping", null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("InvalidAddress", body.GetProperty("failure").GetString());
        Assert.Contains("The address 169.254.10.10 is not allowed", body.GetProperty("error").GetString());
        var stored = await Nodes().GetByGuidAsync(node.Guid);
        Assert.Equal(NodeStatus.Offline, stored!.Status);
        Assert.Contains("is not allowed", stored.LastError);
        Assert.Equal(DaemonToken, stored.DaemonToken);
    }

    private static object Request(string name, string address, int port = 50051) =>
        new { name, ipAddress = address, port, description = (string?)null };

    private static async Task<JsonElement> PutAsync(HttpClient client, Node node, object request)
    {
        var response = await client.PutAsJsonAsync($"/api/nodes/{node.Guid}", request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The events of one type as the audit log shows them, newest first.</summary>
    private static async Task<List<JsonElement>> EventsAsync(HttpClient client, string type)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/admin/audit?eventType={type}");
        return page.GetProperty("items").EnumerateArray().ToList();
    }

    private static string? Detail(JsonElement entry, string key) =>
        entry.GetProperty("details").TryGetProperty(key, out var value) ? value.ToString() : null;

    private NodeRepository Nodes()
    {
        var config = new HedgehogConfig { Cache = new CacheConfig { Enabled = false } };
        var store = new InMemoryStore(new Mock<ILoggerService>().Object, config);
        return new NodeRepository(new EndpointTestConnectionFactory(_db.ConnectionString), store, config, TestSecrets.Protector());
    }

    private async Task<Node> SeedPairedNodeAsync(string name, string ipAddress)
    {
        var node = new Node(Guid.NewGuid(), name, ipAddress, 50051,
            status: NodeStatus.Online, daemonUuid: Guid.NewGuid(), daemonVersion: "0.1.0",
            protocolVersion: "2.0.0", daemonToken: DaemonToken);
        await Nodes().CreateAsync(node);
        return node;
    }

    private async Task<(HttpClient Client, Account Admin)> AdminAsync(string prefix)
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return (client, admin);
    }
}
