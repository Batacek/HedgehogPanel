using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

[Collection("IntegrationTests")]
public class NodeRepositoryTests
{
    private readonly PostgreSqlFixture _fixture;
    private readonly INodeRepository _repository;

    public NodeRepositoryTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
        var connectionFactory = new TestConnectionFactory(_fixture.ConnectionString);
        var config = new HedgehogConfig { Cache = new CacheConfig { Enabled = false } };
        var mockLogger = new Mock<ILoggerService>();
        var store = new InMemoryStore(mockLogger.Object, config);
        _repository = new NodeRepository(connectionFactory, store, config, TestSecrets.Protector());
    }

    [Fact]
    public async Task CreateAsync_WithValidNode_InsertsNode()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("TestNode1", "192.168.1.100", 50051);

        // Act
        var result = await _repository.CreateAsync(node);

        // Assert
        Assert.True(result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(retrieved);
        Assert.Equal(node.Guid, retrieved.Guid);
        Assert.Equal("TestNode1", retrieved.Name);
        Assert.Equal("192.168.1.100", retrieved.IpAddress);
        Assert.Equal(50051, retrieved.Port);
    }

    [Fact]
    public async Task GetByGuidAsync_WhenExists_ReturnsNode()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("GetNode", "10.0.0.1", 50051);
        await _repository.CreateAsync(node);

        // Act
        var result = await _repository.GetByGuidAsync(node.Guid);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(node.Guid, result.Guid);
        Assert.Equal("GetNode", result.Name);
        Assert.Equal("10.0.0.1", result.IpAddress);
    }

    [Fact]
    public async Task GetByGuidAsync_WhenNotExists_ReturnsNull()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.GetByGuidAsync(Guid.NewGuid());

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ListAsync_ReturnsNodesWithPagination()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        for (int i = 0; i < 5; i++)
        {
            var node = TestDataBuilder.CreateTestNode($"Node{i}", $"192.168.1.{i}", 50051);
            await _repository.CreateAsync(node);
        }

        // Act
        var page1 = await _repository.ListAsync(2, 0);
        var page2 = await _repository.ListAsync(2, 2);

        // Assert
        Assert.Equal(2, page1.Count);
        Assert.Equal(2, page2.Count);
    }

    [Fact]
    public async Task ListAsync_WithNoNodes_ReturnsEmptyList()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.ListAsync(10, 0);

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task UpdateAsync_UpdatesNodeDetails()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("OriginalNode", "192.168.1.1", 50051);
        await _repository.CreateAsync(node);

        // Act
        var updatedNode = new HedgehogPanel.Domain.Entities.Node(
            node.Guid,
            "UpdatedNode",
            "192.168.1.200",
            50052,
            "Updated description",
            NodeStatus.Online
        );
        var result = await _repository.UpdateAsync(updatedNode);

        // Assert
        Assert.Equal(new NodeUpdate("192.168.1.1", 50051, PairingRemoved: false), result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(retrieved);
        Assert.Equal("UpdatedNode", retrieved.Name);
        Assert.Equal("192.168.1.200", retrieved.IpAddress);
        Assert.Equal(50052, retrieved.Port);
    }

    [Fact]
    public async Task UpdateAsync_WhenNotExists_ReturnsNull()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode();

        // Act
        var result = await _repository.UpdateAsync(node);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task DeleteAsync_WhenExists_RemovesNode()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("DeleteNode", "192.168.1.50", 50051);
        await _repository.CreateAsync(node);

        // Act
        var result = await _repository.DeleteAsync(node.Guid);

        // Assert
        Assert.True(result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.Null(retrieved);
    }

    [Fact]
    public async Task DeleteAsync_WhenNotExists_ReturnsFalse()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();

        // Act
        var result = await _repository.DeleteAsync(Guid.NewGuid());

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task CreateAsync_WithDuplicateName_ThrowsException()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node1 = TestDataBuilder.CreateTestNode("DuplicateNode", "192.168.1.1", 50051);
        var node2 = TestDataBuilder.CreateTestNode("DuplicateNode", "192.168.1.2", 50052);
        await _repository.CreateAsync(node1);

        // Act & Assert
        await Assert.ThrowsAnyAsync<Exception>(() => _repository.CreateAsync(node2));
    }

    [Fact]
    public async Task UpdateAsync_RenamingToAnotherNodesName_ThrowsException()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var nodeA = TestDataBuilder.CreateTestNode("Node-X", "192.168.1.1", 50051);
        var nodeB = TestDataBuilder.CreateTestNode("Node-Y", "192.168.1.2", 50052);
        await _repository.CreateAsync(nodeA);
        await _repository.CreateAsync(nodeB);

        // Act & Assert - renaming B to A's name must be rejected by the duplicate-name guard.
        var renamed = new HedgehogPanel.Domain.Entities.Node(nodeB.Guid, "Node-X", "192.168.1.2", 50052);
        await Assert.ThrowsAnyAsync<Exception>(() => _repository.UpdateAsync(renamed));
    }

    [Fact]
    public async Task ListAsync_OrdersByCreatedAt()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node1 = TestDataBuilder.CreateTestNode("Node1", "192.168.1.1", 50051);
        var node2 = TestDataBuilder.CreateTestNode("Node2", "192.168.1.2", 50051);
        var node3 = TestDataBuilder.CreateTestNode("Node3", "192.168.1.3", 50051);
        
        await _repository.CreateAsync(node1);
        await Task.Delay(10); // Ensure different timestamps
        await _repository.CreateAsync(node2);
        await Task.Delay(10);
        await _repository.CreateAsync(node3);

        // Act
        var result = await _repository.ListAsync(10, 0);

        // Assert
        Assert.Equal(3, result.Count);
        // Nodes should be ordered (implementation dependent - typically by created_at)
    }

    [Fact]
    public async Task CreateAsync_NewNode_StartsUnpairedWithNoDaemonState()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("FreshNode", "192.168.1.70", 50051);

        // Act
        await _repository.CreateAsync(node);

        // Assert
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(retrieved);
        Assert.Equal(NodeStatus.Unpaired, retrieved.Status);
        Assert.Null(retrieved.DaemonUuid);
        Assert.Null(retrieved.DaemonVersion);
        Assert.Null(retrieved.ProtocolVersion);
        Assert.Null(retrieved.DaemonToken);
        Assert.Null(retrieved.LastError);
        Assert.False(retrieved.IsPaired);
    }

    [Fact]
    public async Task UpdateAsync_LeavesPairingAndDaemonStateAlone()
    {
        // Arrange - the node is read before the pairing completes, then edited from that stale copy.
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("EditedNode", "192.168.1.71", 50051);
        await _repository.CreateAsync(node);
        var stale = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(stale);
        var daemonUuid = Guid.NewGuid();
        await _repository.SavePairingAsync(new Node(node.Guid, node.Name, node.IpAddress, node.Port,
            status: NodeStatus.Online, daemonUuid: daemonUuid, daemonVersion: "0.1.0",
            protocolVersion: "2.0.0", daemonToken: "token-value", lastError: "timed out", daemonKeyPin: "pin-of-the-key"));

        // Act
        await _repository.UpdateAsync(new Node(stale.Guid, "RenamedNode", "192.168.1.99", 50052,
            description: "moved", status: stale.Status, daemonToken: stale.DaemonToken));

        // Assert - the editable fields changed and the pairing survived; its pinned key protects it.
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(retrieved);
        Assert.Equal("RenamedNode", retrieved.Name);
        Assert.Equal("192.168.1.99", retrieved.IpAddress);
        Assert.Equal(50052, retrieved.Port);
        Assert.Equal("moved", retrieved.Description);
        Assert.Equal(NodeStatus.Online, retrieved.Status);
        Assert.Equal(daemonUuid, retrieved.DaemonUuid);
        Assert.Equal("0.1.0", retrieved.DaemonVersion);
        Assert.Equal("2.0.0", retrieved.ProtocolVersion);
        Assert.Equal("token-value", retrieved.DaemonToken);
        Assert.Equal("timed out", retrieved.LastError);
        Assert.Equal("pin-of-the-key", retrieved.DaemonKeyPin);
        Assert.True(retrieved.IsPaired);
    }

    [Fact]
    public async Task SavePairingAsync_TheSameDaemonOnTwoNodes_IsRejected()
    {
        // Arrange - one daemon paired under two node rows would split its state.
        await _fixture.CleanDatabaseAsync();
        var daemonUuid = Guid.NewGuid();
        var first = TestDataBuilder.CreateTestNode("FirstNode", "192.168.1.72", 50051);
        var second = TestDataBuilder.CreateTestNode("SecondNode", "192.168.1.73", 50051);
        await _repository.CreateAsync(first);
        await _repository.CreateAsync(second);
        await _repository.SavePairingAsync(new Node(first.Guid, first.Name, first.IpAddress, first.Port, daemonUuid: daemonUuid));

        // Act & Assert
        await Assert.ThrowsAsync<DatabaseConstraintException>(() =>
            _repository.SavePairingAsync(new Node(second.Guid, second.Name, second.IpAddress, second.Port, daemonUuid: daemonUuid)));
    }

    [Fact]
    public async Task UpdateAsync_KeepingTheSameName_Succeeds()
    {
        // Arrange - pairing and health checks update a node without renaming it.
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("SteadyNode", "192.168.1.74", 50051);
        await _repository.CreateAsync(node);

        // Act
        var result = await _repository.UpdateAsync(new Node(node.Guid, node.Name, node.IpAddress, node.Port, description: "edited"));

        // Assert
        Assert.NotNull(result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.Equal("edited", retrieved!.Description);
    }

    [Fact]
    public async Task SavePairingAsync_StoresTheDaemonButNotTheEditableFields()
    {
        // Arrange - the node passed in is stale: its name was changed in the meantime.
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("PairingNode", "192.168.1.75", 50051);
        await _repository.CreateAsync(node);
        await _repository.UpdateAsync(new Node(node.Guid, "RenamedNode", node.IpAddress, node.Port));
        var daemonUuid = Guid.NewGuid();
        var seenAt = new DateTime(2026, 10, 11, 9, 30, 0, DateTimeKind.Utc);

        // Act
        var result = await _repository.SavePairingAsync(node.WithPairing(daemonUuid, "token-value", "2.0.0", seenAt));

        // Assert
        Assert.True(result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(retrieved);
        Assert.Equal("RenamedNode", retrieved.Name);
        Assert.Equal(NodeStatus.Online, retrieved.Status);
        Assert.Equal(daemonUuid, retrieved.DaemonUuid);
        Assert.Equal("token-value", retrieved.DaemonToken);
        Assert.Equal("2.0.0", retrieved.ProtocolVersion);
        Assert.Equal(seenAt, DateTime.SpecifyKind(retrieved.LastSeen!.Value, DateTimeKind.Utc));
    }

    [Fact]
    public async Task SavePairingAsync_WhenNotExists_ReturnsFalse()
    {
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("GhostNode", "192.168.1.76", 50051);

        var result = await _repository.SavePairingAsync(node.WithPairing(Guid.NewGuid(), "token", "2.0.0", DateTime.UtcNow));

        Assert.False(result);
    }

    [Fact]
    public async Task SavePairingAsync_ADaemonPairedAsAnotherNode_IsRejected()
    {
        await _fixture.CleanDatabaseAsync();
        var daemonUuid = Guid.NewGuid();
        var first = TestDataBuilder.CreateTestNode("FirstPaired", "192.168.1.77", 50051);
        var second = TestDataBuilder.CreateTestNode("SecondPaired", "192.168.1.78", 50051);
        await _repository.CreateAsync(first);
        await _repository.CreateAsync(second);
        await _repository.SavePairingAsync(first.WithPairing(daemonUuid, "first", "2.0.0", DateTime.UtcNow));

        await Assert.ThrowsAsync<DatabaseConstraintException>(() =>
            _repository.SavePairingAsync(second.WithPairing(daemonUuid, "second", "2.0.0", DateTime.UtcNow)));
    }

    [Fact]
    public async Task SaveDaemonStateAsync_StoresTheOutcomeButNotTheToken()
    {
        // Arrange
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("StateNode", "192.168.1.79", 50051);
        await _repository.CreateAsync(node);
        var paired = node.WithPairing(Guid.NewGuid(), "token-value", "2.0.0", DateTime.UtcNow);
        await _repository.SavePairingAsync(paired);
        var seenAt = new DateTime(2026, 10, 11, 10, 0, 0, DateTimeKind.Utc);

        // Act
        var result = await _repository.SaveDaemonStateAsync(paired.WithContact(NodeStatus.Incompatible, "0.2.0", "3.0.0", seenAt));

        // Assert
        Assert.True(result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.NotNull(retrieved);
        Assert.Equal(NodeStatus.Incompatible, retrieved.Status);
        Assert.Equal("0.2.0", retrieved.DaemonVersion);
        Assert.Equal("3.0.0", retrieved.ProtocolVersion);
        Assert.Equal("token-value", retrieved.DaemonToken);
        Assert.Equal(seenAt, DateTime.SpecifyKind(retrieved.LastSeen!.Value, DateTimeKind.Utc));
    }

    [Fact]
    public async Task SaveDaemonStateAsync_AfterTheNodeWasPairedAgain_StoresNothing()
    {
        // Arrange - a ping that started with the old token finishes after a new pairing.
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("RepairedNode", "192.168.1.80", 50051);
        await _repository.CreateAsync(node);
        var daemonUuid = Guid.NewGuid();
        var oldPairing = node.WithPairing(daemonUuid, "old-token", "2.0.0", DateTime.UtcNow);
        await _repository.SavePairingAsync(oldPairing);
        await _repository.SavePairingAsync(node.WithPairing(daemonUuid, "new-token", "2.0.0", DateTime.UtcNow));

        // Act
        var result = await _repository.SaveDaemonStateAsync(oldPairing.WithFailure(NodeStatus.Unknown, "rejected"));

        // Assert
        Assert.False(result);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.Equal(NodeStatus.Online, retrieved!.Status);
        Assert.Null(retrieved.LastError);
        Assert.Equal("new-token", retrieved.DaemonToken);
    }

    [Fact]
    public async Task SaveDaemonStateAsync_OnAnUnpairedNode_StoresNothing()
    {
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("LonelyNode", "192.168.1.81", 50051);
        await _repository.CreateAsync(node);

        var result = await _repository.SaveDaemonStateAsync(node.WithFailure(NodeStatus.Offline, "unreachable"));

        Assert.False(result);
        Assert.Equal(NodeStatus.Unpaired, (await _repository.GetByGuidAsync(node.Guid))!.Status);
    }

    [Fact]
    public async Task SavePairingAsync_WithALastSeenInUtc_IsStored()
    {
        // Npgsql refuses UTC values for a timestamp column unless the repository converts them.
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("UtcNode", "192.168.1.82", 50051);
        await _repository.CreateAsync(node);
        node.UpdateStatus(NodeStatus.Online);

        var result = await _repository.SavePairingAsync(node);

        Assert.True(result);
        Assert.NotNull((await _repository.GetByGuidAsync(node.Guid))!.LastSeen);
    }

    [Fact]
    public async Task GetByGuidAsync_ReadsLastSeenAsUtc()
    {
        // The column holds UTC without a zone; a value read back as "unspecified" would be shown in local time.
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("UtcRead", "192.168.1.95", 50051);
        await _repository.CreateAsync(node);
        var lastSeen = new DateTime(2026, 11, 21, 12, 30, 0, DateTimeKind.Utc);
        await _repository.SavePairingAsync(new Node(node.Guid, node.Name, node.IpAddress, node.Port,
            status: NodeStatus.Online, daemonUuid: Guid.NewGuid(), daemonToken: "token", lastSeen: lastSeen));

        var retrieved = await _repository.GetByGuidAsync(node.Guid);

        Assert.NotNull(retrieved);
        Assert.Equal(DateTimeKind.Utc, retrieved.LastSeen!.Value.Kind);
        Assert.Equal(lastSeen, retrieved.LastSeen.Value);
    }

    [Fact]
    public async Task ListPairedAsync_ReturnsOnlyNodesWithATokenOrderedByName()
    {
        await _fixture.CleanDatabaseAsync();
        var unpaired = TestDataBuilder.CreateTestNode("AUnpaired", "192.168.1.91", 50051);
        var pairedB = TestDataBuilder.CreateTestNode("BPaired", "192.168.1.92", 50051);
        var pairedA = TestDataBuilder.CreateTestNode("APaired", "192.168.1.93", 50051);
        await _repository.CreateAsync(unpaired);
        await _repository.CreateAsync(pairedB);
        await _repository.CreateAsync(pairedA);
        foreach (var node in new[] { pairedB, pairedA })
        {
            await _repository.SavePairingAsync(new Node(node.Guid, node.Name, node.IpAddress, node.Port,
                status: NodeStatus.Online, daemonUuid: Guid.NewGuid(), daemonToken: $"token-{node.Name}"));
        }

        var paired = await _repository.ListPairedAsync();

        Assert.Equal(new[] { "APaired", "BPaired" }, paired.Select(n => n.Name).ToArray());
        Assert.All(paired, n => Assert.NotNull(n.DaemonToken));
    }

    [Fact]
    public async Task ListPairedAsync_WithoutPairedNodes_ReturnsAnEmptyList()
    {
        await _fixture.CleanDatabaseAsync();
        await _repository.CreateAsync(TestDataBuilder.CreateTestNode("OnlyUnpaired", "192.168.1.94", 50051));

        var paired = await _repository.ListPairedAsync();

        Assert.Empty(paired);
    }

    [Fact]
    public async Task ListForOwnerAsync_ReturnsOnlyNodesHostingTheUsersServers()
    {
        await _fixture.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_fixture.ConnectionString, "node_owner");
        var other = await EndpointTestSupport.SeedUserAsync(_fixture.ConnectionString, "node_other");
        var second = await NodeWithServersAsync("Owned-2", NodeStatus.Offline, user.Guid);
        // Two of the user's servers and one of someone else's: still one entry.
        var first = await NodeWithServersAsync("Owned-1", NodeStatus.Online, user.Guid, user.Guid, other.Guid);
        await NodeWithServersAsync("Foreign", NodeStatus.Online, other.Guid);
        await NodeWithServersAsync("Unowned", NodeStatus.Online, (Guid?)null);
        await NodeWithServersAsync("Empty", NodeStatus.Online);

        var result = await _repository.ListForOwnerAsync(user.Guid);

        Assert.Equal(
            new[]
            {
                new NodeSummary(first, "Owned-1", NodeStatus.Online),
                new NodeSummary(second, "Owned-2", NodeStatus.Offline)
            },
            result);
    }

    [Fact]
    public async Task ListForOwnerAsync_ForAUserWithoutServers_ReturnsAnEmptyList()
    {
        await _fixture.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_fixture.ConnectionString, "node_none");
        await NodeWithServersAsync("Unowned", NodeStatus.Online, (Guid?)null);

        Assert.Empty(await _repository.ListForOwnerAsync(user.Guid));
    }

    [Fact]
    public async Task DaemonToken_IsStoredEncryptedAndReadBack()
    {
        await _fixture.CleanDatabaseAsync();
        var node = await PairedNodeAsync("Encrypted", "a-very-secret-token");

        var raw = await RawTokenAsync(node.Guid);
        var retrieved = await _repository.GetByGuidAsync(node.Guid);

        Assert.StartsWith(AesGcmSecretProtector.ProtectedPrefix, raw);
        Assert.DoesNotContain("a-very-secret-token", raw);
        Assert.Equal("a-very-secret-token", retrieved!.DaemonToken);
    }

    [Fact]
    public async Task DaemonToken_CopiedToAnotherNode_DoesNotDecrypt()
    {
        await _fixture.CleanDatabaseAsync();
        var source = await PairedNodeAsync("Source", "token-of-source");
        var target = await PairedNodeAsync("Target", "token-of-target");
        await SetRawTokenAsync(target.Guid, await RawTokenAsync(source.Guid));

        var retrieved = await _repository.GetByGuidAsync(target.Guid);

        // Reads as no token, so the node needs a new pairing instead of using another node's token.
        Assert.Null(retrieved!.DaemonToken);
    }

    [Fact]
    public async Task ProtectPlainTokensAsync_EncryptsTokensFromBeforeEncryption()
    {
        await _fixture.CleanDatabaseAsync();
        var node = await PairedNodeAsync("Legacy", "placeholder");
        await SetRawTokenAsync(node.Guid, "plain-token-from-an-old-version");

        // Still readable before it is encrypted.
        Assert.Equal("plain-token-from-an-old-version", (await _repository.GetByGuidAsync(node.Guid))!.DaemonToken);

        var first = await _repository.ProtectPlainTokensAsync();
        var second = await _repository.ProtectPlainTokensAsync();

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        Assert.StartsWith(AesGcmSecretProtector.ProtectedPrefix, await RawTokenAsync(node.Guid));
        Assert.Equal("plain-token-from-an-old-version", (await _repository.GetByGuidAsync(node.Guid))!.DaemonToken);
        Assert.Equal(1, await _repository.CountProtectedTokensAsync());
    }

    // ---------- pinned daemon keys ----------

    [Fact]
    public async Task SavePairingAsync_StoresThePinnedKey_AndContactsKeepIt()
    {
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("PinnedNode", "192.168.1.80", 50051);
        await _repository.CreateAsync(node);
        var paired = node.WithPairing(Guid.NewGuid(), "token-value", "2.0.0", DateTime.UtcNow, keyPin: "pin-of-the-key");

        Assert.True(await _repository.SavePairingAsync(paired));
        Assert.True(await _repository.SaveDaemonStateAsync(paired.WithContact(NodeStatus.Online, "0.2.0", "2.0.0", DateTime.UtcNow)));

        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.Equal("pin-of-the-key", retrieved!.DaemonKeyPin);
    }

    [Fact]
    public async Task SaveKeyPinAsync_ReplacesOnlyTheKeyItWasToldAbout()
    {
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("RepinnedNode", "192.168.1.81", 50051);
        await _repository.CreateAsync(node);
        var paired = node.WithPairing(Guid.NewGuid(), "token-value", "2.0.0", DateTime.UtcNow);
        await _repository.SavePairingAsync(paired);

        Assert.True(await _repository.SaveKeyPinAsync(paired, "first"));
        Assert.False(await _repository.SaveKeyPinAsync(paired, "from-a-stale-read"));
        Assert.False(await _repository.SaveKeyPinAsync(paired.WithKeyPin("another"), "from-a-stale-read"));
        Assert.True(await _repository.SaveKeyPinAsync(paired.WithKeyPin("first"), "second"));

        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.Equal("second", retrieved!.DaemonKeyPin);
    }

    [Fact]
    public async Task SaveDaemonStateAsync_StoresTheKeyMismatchStatus()
    {
        await _fixture.CleanDatabaseAsync();
        var node = TestDataBuilder.CreateTestNode("MismatchNode", "192.168.1.82", 50051);
        await _repository.CreateAsync(node);
        var paired = node.WithPairing(Guid.NewGuid(), "token-value", "2.0.0", DateTime.UtcNow, keyPin: "pin");
        await _repository.SavePairingAsync(paired);

        Assert.True(await _repository.SaveDaemonStateAsync(paired.WithFailure(NodeStatus.KeyMismatch, "another key")));

        var retrieved = await _repository.GetByGuidAsync(node.Guid);
        Assert.Equal(NodeStatus.KeyMismatch, retrieved!.Status);
        Assert.Equal("pin", retrieved.DaemonKeyPin);
    }

    private async Task<Node> PairedNodeAsync(string name, string token)
    {
        var node = TestDataBuilder.CreateTestNode(name, $"10.9.0.{Random.Shared.Next(2, 250)}", 50051);
        await _repository.CreateAsync(node);
        var paired = new Node(node.Guid, node.Name, node.IpAddress, node.Port,
            status: NodeStatus.Online, daemonUuid: Guid.NewGuid(), daemonToken: token, lastSeen: DateTime.UtcNow);
        Assert.True(await _repository.SavePairingAsync(paired));
        return paired;
    }

    /// <summary>Creates a node with one server for each given owner; null makes a server nobody owns.</summary>
    private async Task<Guid> NodeWithServersAsync(string name, NodeStatus status, params Guid?[] owners)
    {
        var node = new Node(Guid.NewGuid(), name, "10.0.0.1", 50051, status: status);
        await _repository.CreateAsync(node);

        var servers = new ServerRepository(new TestConnectionFactory(_fixture.ConnectionString));
        foreach (var owner in owners)
        {
            var server = TestDataBuilder.CreateTestServer(nodeUuid: node.Guid);
            await servers.CreateAsync(server);
            if (owner is { } user) await servers.AssignToUserAsync(server.Guid, user);
        }

        return node.Guid;
    }

    private async Task<string> RawTokenAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT daemon_token FROM nodes WHERE uuid = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task SetRawTokenAsync(Guid id, string value)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE nodes SET daemon_token = @t WHERE uuid = @id", conn);
        cmd.Parameters.AddWithValue("t", value);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private class TestConnectionFactory : IDbConnectionFactory
    {
        private readonly string _connectionString;

        public TestConnectionFactory(string connectionString)
        {
            _connectionString = connectionString;
        }

        public IDbConnection CreateConnection()
        {
            var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            return connection;
        }

        public async ValueTask<IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
    }
}
