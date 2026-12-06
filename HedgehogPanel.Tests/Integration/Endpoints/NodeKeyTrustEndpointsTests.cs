using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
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
/// Pairing and trusting daemon keys through the API with TLS to daemons switched on.
/// </summary>
/// <remarks>
/// Login is rate limited to ten attempts per five minutes for each application, and this
/// class gets an application of its own. Keep the logins in this class under that limit.
/// </remarks>
[Collection("IntegrationTests")]
public class NodeKeyTrustEndpointsTests : IClassFixture<FakeDaemonTlsWebApplicationFactory>
{
    private const string Pin = "9yj0wS5Gw3iLyzrPDX20F1PABn272ejTUAjg/R6vQTU";
    // The check for the secret ABCD-EFGH and the key with Pin.
    private static readonly PairingKeyCheck KeyCheck = new("ABCD-EFGH", "EZ9J");
    private const string OtherPin = "b+onSkmokK9IUx0zbML+leEhNk+0g0b2HqkZcYOGcFY";

    private readonly PostgreSqlFixture _db;
    private readonly FakeDaemonTlsWebApplicationFactory _factory;

    public NodeKeyTrustEndpointsTests(PostgreSqlFixture db, FakeDaemonTlsWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
        _factory.Daemon.Reset();
    }

    [Fact]
    public async Task Register_WithTheWholeCode_ChecksTheKeyAndPinsIt()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedNodeAsync("Tls-Pair", "10.0.2.1");
        _factory.Daemon.Setup(d => d.ProbeAsync(It.IsAny<Node>(), KeyCheck, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DaemonProbe("2.0.0", ProtocolCompatibility.Full, TimeSpan.FromSeconds(5)));
        _factory.Daemon.Setup(d => d.RegisterAsync(It.IsAny<Node>(), "ABCD-EFGH", KeyCheck, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DaemonPairing(Guid.NewGuid(), "issued-token", Pin));
        var client = await AdminClientAsync("tls_pair");

        var response = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/register", new { code = "abcd-efgh-ez9j" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("SHA256:" + Pin, body.GetProperty("keyFingerprint").GetString());
        var stored = await Repository().GetByGuidAsync(node.Guid);
        Assert.Equal(Pin, stored!.DaemonKeyPin);

        // Only the secret part of the code reaches the daemon.
        _factory.Daemon.Verify(d => d.RegisterAsync(It.IsAny<Node>(), "ABCD-EFGH", KeyCheck, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Register_WithoutTheThirdPart_IsRefusedBeforeTheDaemon()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedNodeAsync("Tls-Short", "10.0.2.2");
        var client = await AdminClientAsync("tls_short");

        var response = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/register", new { code = "ABCD-EFGH" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("third part", await response.Content.ReadAsStringAsync());
        _factory.Daemon.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Register_WhenTheKeyDoesNotMatchTheCode_Returns400AndStoresNothing()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedNodeAsync("Tls-Wrong", "10.0.2.3");
        _factory.Daemon.Setup(d => d.ProbeAsync(It.IsAny<Node>(), It.IsAny<PairingKeyCheck?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DaemonException(DaemonFailure.KeyCheckMismatch, "does not match the end of the pairing code"));
        var client = await AdminClientAsync("tls_wrong");

        var response = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/register", new { code = "ABCD-EFGH-AAAA" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("KeyCheckMismatch", body.GetProperty("failure").GetString());
        _factory.Daemon.Verify(d => d.RegisterAsync(It.IsAny<Node>(), It.IsAny<string>(), It.IsAny<PairingKeyCheck?>(), It.IsAny<CancellationToken>()), Times.Never);
        var stored = await Repository().GetByGuidAsync(node.Guid);
        Assert.Null(stored!.DaemonToken);
    }

    [Fact]
    public async Task Ping_WhenTheDaemonPresentsAnotherKey_Returns409AndMarksTheNode()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedPairedNodeAsync("Tls-Mismatch", "10.0.2.4", Pin);
        _factory.Daemon.Setup(d => d.HandshakeAsync(It.IsAny<Node>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DaemonException(DaemonFailure.KeyMismatch, "presented another key"));
        var client = await AdminClientAsync("tls_mismatch");

        var response = await client.PostAsync($"/api/nodes/{node.Guid}/ping", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var stored = await Repository().GetByGuidAsync(node.Guid);
        Assert.Equal(NodeStatus.KeyMismatch, stored!.Status);
        Assert.Equal(Pin, stored.DaemonKeyPin);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/nodes");
        var listed = Assert.Single(list.EnumerateArray());
        Assert.Equal("KeyMismatch", listed.GetProperty("status").GetString());
        Assert.Equal("SHA256:" + Pin, listed.GetProperty("keyFingerprint").GetString());
    }

    [Fact]
    public async Task TrustKey_ByFingerprintOrCertificate_PinsTheKeyTheDaemonPresents()
    {
        await _db.CleanDatabaseAsync();
        using var certificate = TestCertificates.SelfSigned();
        var certificatePin = DaemonKeys.PinOf(certificate);
        var byFingerprint = await SeedPairedNodeAsync("Tls-Trust-Fp", "10.0.2.5", OtherPin, NodeStatus.KeyMismatch);
        var byCertificate = await SeedPairedNodeAsync("Tls-Trust-Cert", "10.0.2.6", OtherPin, NodeStatus.KeyMismatch);
        _factory.Daemon.Setup(d => d.HandshakeAsync(It.IsAny<Node>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Node n, CancellationToken _) =>
                new DaemonHandshake(n.DaemonUuid!.Value, "0.2.0", "2.0.0", ProtocolCompatibility.Full, n.DaemonKeyPin, DaemonKeyTrust.Pinned));
        var client = await AdminClientAsync("tls_trust");

        var first = await client.PostAsJsonAsync($"/api/nodes/{byFingerprint.Guid}/trust-key", new { fingerprint = "SHA256:" + Pin });
        var second = await client.PostAsJsonAsync($"/api/nodes/{byCertificate.Guid}/trust-key",
            new { certificate = TestCertificates.Pem(certificate) });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var body = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Online", body.GetProperty("status").GetString());
        Assert.Equal("SHA256:" + Pin, body.GetProperty("keyFingerprint").GetString());
        Assert.Equal(Pin, (await Repository().GetByGuidAsync(byFingerprint.Guid))!.DaemonKeyPin);
        Assert.Equal(certificatePin, (await Repository().GetByGuidAsync(byCertificate.Guid))!.DaemonKeyPin);
        Assert.Equal(NodeStatus.Online, (await Repository().GetByGuidAsync(byCertificate.Guid))!.Status);
    }

    [Fact]
    public async Task TrustKey_WhenTheDaemonPresentsAnotherKey_Returns409AndKeepsTheOldKey()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedPairedNodeAsync("Tls-Trust-Wrong", "10.0.2.7", OtherPin, NodeStatus.KeyMismatch);
        _factory.Daemon.Setup(d => d.HandshakeAsync(It.IsAny<Node>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DaemonException(DaemonFailure.KeyMismatch, "presented yet another key"));
        var client = await AdminClientAsync("tls_trust_wrong");

        var response = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/trust-key", new { fingerprint = Pin });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(OtherPin, (await Repository().GetByGuidAsync(node.Guid))!.DaemonKeyPin);
    }

    [Fact]
    public async Task TrustKey_WithNothingUsable_Returns400WithoutContactingTheDaemon()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedPairedNodeAsync("Tls-Trust-Bad", "10.0.2.8", OtherPin);
        var client = await AdminClientAsync("tls_trust_bad");

        var empty = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/trust-key", new { });
        var garbage = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/trust-key", new { fingerprint = "not a fingerprint" });
        using var authority = TestCertificates.Authority();
        var privateKey = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/trust-key",
            new { certificate = authority.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem() });

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, privateKey.StatusCode);
        Assert.Contains("private key", await privateKey.Content.ReadAsStringAsync());
        _factory.Daemon.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TrustKey_AsNonAdmin_IsForbidden()
    {
        await _db.CleanDatabaseAsync();
        var node = await SeedPairedNodeAsync("Tls-Trust-Plain", "10.0.2.9", OtherPin);
        var client = await UserClientAsync("tls_trust_plain");

        var response = await client.PostAsJsonAsync($"/api/nodes/{node.Guid}/trust-key", new { fingerprint = Pin });

        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect or HttpStatusCode.Found,
            $"Expected 403 or redirect but got {(int)response.StatusCode}.");
        _factory.Daemon.VerifyNoOtherCalls();
        Assert.Equal(OtherPin, (await Repository().GetByGuidAsync(node.Guid))!.DaemonKeyPin);
    }

    private NodeRepository Repository()
    {
        var config = new HedgehogConfig { Cache = new CacheConfig { Enabled = false } };
        var store = new InMemoryStore(new Mock<ILoggerService>().Object, config);
        return new NodeRepository(new EndpointTestConnectionFactory(_db.ConnectionString), store, config, TestSecrets.Protector());
    }

    private async Task<Node> SeedNodeAsync(string name, string ipAddress)
    {
        var node = new Node(Guid.NewGuid(), name, ipAddress, 50051);
        await Repository().CreateAsync(node);
        return node;
    }

    private async Task<Node> SeedPairedNodeAsync(string name, string ipAddress, string pin, NodeStatus status = NodeStatus.Online)
    {
        var repository = Repository();
        var node = new Node(Guid.NewGuid(), name, ipAddress, 50051);
        await repository.CreateAsync(node);
        var paired = new Node(node.Guid, name, ipAddress, 50051, status: status, daemonUuid: Guid.NewGuid(),
            daemonVersion: "0.1.0", protocolVersion: "2.0.0", daemonToken: "stored-token", daemonKeyPin: pin);
        await repository.SavePairingAsync(paired);
        return paired;
    }

    private async Task<HttpClient> AdminClientAsync(string prefix)
    {
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return client;
    }

    private async Task<HttpClient> UserClientAsync(string prefix)
    {
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, user.Username);
        return client;
    }
}
