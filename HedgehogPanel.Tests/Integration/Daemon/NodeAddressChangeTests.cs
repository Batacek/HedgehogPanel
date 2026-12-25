using System;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Daemon;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Daemon;

/// <summary>
/// Giving a paired node another address, with the real database, the real background checks and
/// two daemons that record what reaches them: the token must not end up at the new address
/// unless the daemon there has the node's pinned key.
/// </summary>
[Collection("IntegrationTests")]
public sealed class NodeAddressChangeTests : IAsyncLifetime
{
    private const string Address = "127.0.0.1";
    private const string Token = "token-of-this-node";

    private readonly PostgreSqlFixture _db;
    private readonly X509Certificate2 _certificate = TestCertificates.SelfSigned();
    private readonly X509Certificate2 _otherCertificate = TestCertificates.SelfSigned();
    private FakeDaemonServer _old = null!;
    private FakeDaemonServer _new = null!;

    public NodeAddressChangeTests(PostgreSqlFixture db) => _db = db;

    public Task InitializeAsync() => _db.CleanDatabaseAsync();

    public async Task DisposeAsync()
    {
        if (_old != null) await _old.DisposeAsync();
        if (_new != null) await _new.DisposeAsync();
        _certificate.Dispose();
        _otherCertificate.Dispose();
    }

    private string Pin => DaemonKeys.PinOf(_certificate);

    /// <summary>The parts of the panel that keep and contact nodes, wired as the application wires them.</summary>
    private sealed class Panel
    {
        public Panel(string connectionString, bool useTls, bool insecure = false)
        {
            var config = new HedgehogConfig
            {
                Daemon = new DaemonConfig
                {
                    UseTls = useTls, AllowInsecureConnections = insecure,
                    RequestTimeoutSeconds = 5, RetryCount = 0
                }
            };
            var identity = new Mock<IPanelIdentityProvider>();
            identity.Setup(i => i.PanelUuid).Returns(Guid.NewGuid());
            Store = new InMemoryStore(new Mock<ILoggerService>().Object, config);
            Nodes = new NodeRepository(new EndpointTestConnectionFactory(connectionString), Store, config, TestSecrets.Protector());
            var daemons = new NodeDaemonService(new DaemonGrpcClientFactory(new DaemonAddressPolicy(config.Daemon)), identity.Object, config);
            Connections = new NodeConnectionService(Nodes, daemons, config);
            _poller = new NodeHealthPoller(Nodes, Connections, config);
        }

        private readonly NodeHealthPoller _poller;

        public InMemoryStore Store { get; }
        public INodeRepository Nodes { get; }
        public NodeConnectionService Connections { get; }

        public Task PollAsync() => _poller.PollOnceAsync(CancellationToken.None);
    }

    private async Task<Panel> PanelAsync(bool useTls, bool insecure = false, X509Certificate2? newCertificate = null)
    {
        _old = await FakeDaemonServer.StartAsync(useTls ? _certificate : null);
        _new = await FakeDaemonServer.StartAsync(useTls ? newCertificate ?? _otherCertificate : null);
        // A daemon that copies the paired one's identity, as an attacker's would.
        _new.Daemon.OnHandshake = (_, _) => Task.FromResult(new Hedgehog.V1.HandshakeResponse
        {
            DaemonUuid = _old.Daemon.DaemonUuid.ToString(), DaemonVersion = "9.9.9", ProtocolVersion = "2.0.0"
        });
        return new Panel(_db.ConnectionString, useTls, insecure);
    }

    private async Task<Node> PairedNodeAsync(Panel panel, string? pin)
    {
        var node = new Node(Guid.NewGuid(), "moving", Address, _old.Port);
        await panel.Nodes.CreateAsync(node);
        var paired = node.WithPairing(_old.Daemon.DaemonUuid, Token, "2.0.0", DateTime.UtcNow, pin);
        Assert.True(await panel.Nodes.SavePairingAsync(paired));
        return paired;
    }

    private Node Moved(Node node) => new(node.Guid, node.Name, Address, _new.Port, node.Description);

    private static void AssertUnpaired(Node? node)
    {
        Assert.NotNull(node);
        Assert.Equal(NodeStatus.Unpaired, node.Status);
        Assert.Null(node.DaemonToken);
        Assert.Null(node.DaemonUuid);
        Assert.Null(node.DaemonVersion);
        Assert.Null(node.ProtocolVersion);
        Assert.Null(node.DaemonKeyPin);
        Assert.Null(node.LastError);
        Assert.Null(node.LastSeen);
    }

    // ---------- moving a paired node ----------

    [Theory]
    [InlineData(false, false, false)] // no TLS
    [InlineData(false, false, true)] // no TLS, with a pin from when there was
    [InlineData(true, true, true)] // a pin that is not checked
    [InlineData(true, true, false)]
    public async Task WithoutAProtectingKey_ThePairingIsRemoved_AndNoTokenIsSent(bool useTls, bool insecure, bool pinned)
    {
        var panel = await PanelAsync(useTls, insecure);
        var node = await PairedNodeAsync(panel, pinned ? Pin : null);
        await panel.PollAsync();
        // The checks do run and do send the token, so its absence below means something.
        Assert.Equal($"Bearer {Token}", Assert.Single(_old.Daemon.Calls).Authorization);

        var update = await panel.Nodes.UpdateAsync(Moved(node));
        await panel.PollAsync();
        var ping = await Assert.ThrowsAsync<DaemonException>(() => panel.Connections.PingAsync(node.Guid));

        Assert.Equal(new NodeUpdate(Address, _old.Port, PairingRemoved: true), update);
        Assert.Equal(DaemonFailure.NotPaired, ping.Failure);
        Assert.Empty(_new.Daemon.Calls);
        Assert.Single(_old.Daemon.Calls);
        AssertUnpaired(await panel.Nodes.GetByGuidAsync(node.Guid));
    }

    [Fact]
    public async Task ANodePairedBeforeTls_LosesItsPairingToo_UntilItsKeyIsPinned()
    {
        var panel = await PanelAsync(useTls: true);
        var node = await PairedNodeAsync(panel, pin: null);

        var update = await panel.Nodes.UpdateAsync(Moved(node));
        await panel.PollAsync();

        // The new daemon's key would have been the first one seen, and so trusted.
        Assert.True(update!.PairingRemoved);
        Assert.Empty(_new.Daemon.Calls);
        AssertUnpaired(await panel.Nodes.GetByGuidAsync(node.Guid));
    }

    [Fact]
    public async Task WithAPinnedKey_ThePairingStays_AndADaemonWithAnotherKeyGetsNothing()
    {
        var panel = await PanelAsync(useTls: true);
        var node = await PairedNodeAsync(panel, Pin);

        var update = await panel.Nodes.UpdateAsync(Moved(node));
        await panel.PollAsync();

        Assert.False(update!.PairingRemoved);
        Assert.Empty(_new.Daemon.Calls);
        var stored = await panel.Nodes.GetByGuidAsync(node.Guid);
        Assert.Equal(NodeStatus.KeyMismatch, stored!.Status);
        Assert.Equal(Token, stored.DaemonToken);
        Assert.Equal(Pin, stored.DaemonKeyPin);
        Assert.Equal(_old.Daemon.DaemonUuid, stored.DaemonUuid);
    }

    [Fact]
    public async Task WithAPinnedKey_TheSameDaemonIsFoundAtItsNewAddress()
    {
        var panel = await PanelAsync(useTls: true, newCertificate: _certificate);
        var node = await PairedNodeAsync(panel, Pin);

        var update = await panel.Nodes.UpdateAsync(Moved(node));
        await panel.PollAsync();

        Assert.False(update!.PairingRemoved);
        Assert.Equal($"Bearer {Token}", Assert.Single(_new.Daemon.Calls).Authorization);
        Assert.Equal(NodeStatus.Online, (await panel.Nodes.GetByGuidAsync(node.Guid))!.Status);
    }

    [Theory]
    [InlineData(Address, Address)]
    [InlineData(Address, "0177.0.0.1")]
    [InlineData("localhost", "LocalHost")]
    [InlineData("fd00::1", "FD00:0::1")]
    public async Task OtherChanges_AndAnotherWayOfWritingTheAddress_LeaveThePairing(string before, string after)
    {
        var panel = await PanelAsync(useTls: false);
        var node = new Node(Guid.NewGuid(), "steady", before, _old.Port);
        await panel.Nodes.CreateAsync(node);
        await panel.Nodes.SavePairingAsync(node.WithPairing(_old.Daemon.DaemonUuid, Token, "2.0.0", DateTime.UtcNow));

        var update = await panel.Nodes.UpdateAsync(new Node(node.Guid, "renamed", after, _old.Port, "described"));

        Assert.Equal(new NodeUpdate(before, _old.Port, PairingRemoved: false), update);
        var stored = await panel.Nodes.GetByGuidAsync(node.Guid);
        Assert.Equal("renamed", stored!.Name);
        Assert.Equal(after, stored.IpAddress);
        Assert.Equal(NodeStatus.Online, stored.Status);
        Assert.Equal(Token, stored.DaemonToken);
    }

    [Theory]
    [InlineData("127.0.0.2", 0)]
    [InlineData(Address, 1)]
    public async Task AnotherAddressOrAnotherPortAlone_IsAMove(string address, int portOffset)
    {
        var panel = await PanelAsync(useTls: false);
        var node = await PairedNodeAsync(panel, pin: null);

        var update = await panel.Nodes.UpdateAsync(new Node(node.Guid, node.Name, address, _old.Port + portOffset));

        Assert.True(update!.PairingRemoved);
        AssertUnpaired(await panel.Nodes.GetByGuidAsync(node.Guid));
    }

    [Fact]
    public async Task MovingANodeThatWasNeverPaired_RemovesNoPairing()
    {
        var panel = await PanelAsync(useTls: false);
        var node = new Node(Guid.NewGuid(), "fresh", Address, _old.Port);
        await panel.Nodes.CreateAsync(node);

        var update = await panel.Nodes.UpdateAsync(Moved(node));

        Assert.False(update!.PairingRemoved);
        AssertUnpaired(await panel.Nodes.GetByGuidAsync(node.Guid));
    }

    [Fact]
    public async Task AMovedNode_CanBePairedAtItsNewAddress()
    {
        var panel = await PanelAsync(useTls: false);
        var node = await PairedNodeAsync(panel, pin: null);
        await panel.Nodes.UpdateAsync(Moved(node));

        await panel.Connections.PairAsync(node.Guid, "ABCD-EFGH");

        var stored = await panel.Nodes.GetByGuidAsync(node.Guid);
        Assert.Equal("issued-token", stored!.DaemonToken);
        Assert.Equal(_new.Daemon.DaemonUuid, stored.DaemonUuid);
    }

    // ---------- at the same moment ----------

    [Fact]
    public async Task APairingThatEndsAfterTheNodeMoved_IsNotStored()
    {
        var panel = await PanelAsync(useTls: false);
        var node = new Node(Guid.NewGuid(), "racing", Address, _old.Port);
        await panel.Nodes.CreateAsync(node);
        var register = _old.Daemon.OnRegisterPanel;
        _old.Daemon.OnRegisterPanel = async (request, context) =>
        {
            // The administrator moves the node while the daemon is answering.
            await panel.Nodes.UpdateAsync(Moved(node));
            return await register(request, context);
        };

        var ex = await Assert.ThrowsAsync<DaemonException>(() => panel.Connections.PairAsync(node.Guid, "ABCD-EFGH"));
        await panel.PollAsync();

        Assert.Equal(DaemonFailure.AddressChanged, ex.Failure);
        AssertUnpaired(await panel.Nodes.GetByGuidAsync(node.Guid));
        Assert.Empty(_new.Daemon.Calls);
    }

    [Theory]
    [InlineData(false, true)] // paired without a key: the pairing goes
    [InlineData(true, false)] // paired with a pinned key: the pairing stays
    public async Task AMoveThatWaitsForAPairing_IsDecidedByThatPairing(bool pinned, bool removed)
    {
        var panel = await PanelAsync(useTls: true);
        var node = new Node(Guid.NewGuid(), "locked", Address, _old.Port);
        await panel.Nodes.CreateAsync(node);

        // A pairing that has written the row but not committed yet holds the move up.
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await using (var pairing = new NpgsqlCommand(
            "UPDATE nodes SET daemon_token = @token, daemon_uuid = @uuid, daemon_key_pin = @pin, status = 'Online' WHERE uuid = @id", conn, transaction))
        {
            pairing.Parameters.AddWithValue("token", TestSecrets.Protector().Protect(Token, $"nodes.daemon_token:{node.Guid}"));
            pairing.Parameters.AddWithValue("uuid", _old.Daemon.DaemonUuid);
            pairing.Parameters.AddWithValue("pin", pinned ? Pin : DBNull.Value);
            pairing.Parameters.AddWithValue("id", node.Guid);
            await pairing.ExecuteNonQueryAsync();
        }

        var move = panel.Nodes.UpdateAsync(Moved(node));
        await UntilSomethingWaitsForALockAsync();
        Assert.False(move.IsCompleted);
        await transaction.CommitAsync();

        Assert.Equal(new NodeUpdate(Address, _old.Port, removed), await move);
        var stored = await panel.Nodes.GetByGuidAsync(node.Guid);
        Assert.Equal(_new.Port, stored!.Port);
        if (removed) AssertUnpaired(stored);
        else Assert.Equal(Token, stored.DaemonToken);
    }

    [Fact]
    public async Task ACheckThatEndsAfterTheNodeMoved_SaysNothingAboutTheNewAddress()
    {
        var panel = await PanelAsync(useTls: true);
        var node = await PairedNodeAsync(panel, Pin);
        var before = await panel.Nodes.GetByGuidAsync(node.Guid);
        var handshake = _old.Daemon.OnHandshake;
        _old.Daemon.OnHandshake = async (request, context) =>
        {
            await panel.Nodes.UpdateAsync(Moved(node));
            return await handshake(request, context);
        };

        await panel.Connections.PingAsync(node.Guid);

        var stored = await panel.Nodes.GetByGuidAsync(node.Guid);
        Assert.Equal(_new.Port, stored!.Port);
        Assert.Equal(before!.LastSeen, stored.LastSeen);
        Assert.Null(stored.DaemonVersion);
    }

    [Fact]
    public async Task AFirstKeySeenAtTheOldAddress_IsNotPinnedAtTheNewOne()
    {
        var panel = await PanelAsync(useTls: true);
        var node = await PairedNodeAsync(panel, pin: null);
        var handshake = _old.Daemon.OnHandshake;
        _old.Daemon.OnHandshake = async (request, context) =>
        {
            await panel.Nodes.UpdateAsync(Moved(node));
            return await handshake(request, context);
        };

        await panel.Connections.PingAsync(node.Guid);

        AssertUnpaired(await panel.Nodes.GetByGuidAsync(node.Guid));
    }

    [Fact]
    public async Task AKeyTrustedAtTheOldAddress_IsNotPinnedAtTheNewOne()
    {
        var panel = await PanelAsync(useTls: true);
        var pinned = DaemonKeys.PinOf(_otherCertificate);
        var node = await PairedNodeAsync(panel, pinned);
        var handshake = _old.Daemon.OnHandshake;
        _old.Daemon.OnHandshake = async (request, context) =>
        {
            await panel.Nodes.UpdateAsync(Moved(node));
            return await handshake(request, context);
        };

        var error = await Assert.ThrowsAsync<ValidationException>(() => panel.Connections.TrustKeyAsync(node.Guid, Pin, null));

        Assert.Contains("address", error.Message);
        Assert.Equal(pinned, (await panel.Nodes.GetByGuidAsync(node.Guid))!.DaemonKeyPin);
    }

    [Fact]
    public async Task ACachedNodeThatIsOutOfDate_DoesNotKeepTheNodeFromBeingPaired()
    {
        var panel = await PanelAsync(useTls: false);
        var node = new Node(Guid.NewGuid(), "stale", Address, _old.Port);
        await panel.Nodes.CreateAsync(node);
        await panel.Nodes.UpdateAsync(Moved(node));
        // A read that started before the move may put the old node back into the cache after it.
        panel.Store.Set(node.Guid, node);

        var ex = await Assert.ThrowsAsync<DaemonException>(() => panel.Connections.PairAsync(node.Guid, "ABCD-EFGH"));
        Assert.Equal(DaemonFailure.AddressChanged, ex.Failure);

        await panel.Connections.PairAsync(node.Guid, "ABCD-EFGH");
        Assert.Equal(_new.Daemon.DaemonUuid, (await panel.Nodes.GetByGuidAsync(node.Guid))!.DaemonUuid);
    }

    private async Task UntilSomethingWaitsForALockAsync()
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        for (var i = 0; i < 100; i++)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%UPDATE nodes%'", conn);
            if ((long)(await cmd.ExecuteScalarAsync())! > 0) return;
            await Task.Delay(50);
        }

        Assert.Fail("The move did not wait for the pairing.");
    }
}
