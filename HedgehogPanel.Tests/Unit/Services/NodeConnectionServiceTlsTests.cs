using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Pairing and checking nodes over TLS: the key check, pinning and trusting a new key.</summary>
public class NodeConnectionServiceTlsTests
{
    private const string Pin = "9yj0wS5Gw3iLyzrPDX20F1PABn272ejTUAjg/R6vQTU";
    private const string OtherPin = "b+onSkmokK9IUx0zbML+leEhNk+0g0b2HqkZcYOGcFY";

    private readonly Mock<INodeRepository> _nodes = new();
    private readonly Mock<INodeDaemonService> _daemons = new();
    private readonly NodeConnectionService _service;
    private Node? _savedPairing;
    private Node? _savedState;

    public NodeConnectionServiceTlsTests()
    {
        _service = new NodeConnectionService(_nodes.Object, _daemons.Object,
            new HedgehogConfig { Daemon = new DaemonConfig { UseTls = true } });
        _nodes.Setup(n => n.SavePairingAsync(It.IsAny<Node>())).Callback<Node>(n => _savedPairing = n).ReturnsAsync(true);
        _nodes.Setup(n => n.SaveDaemonStateAsync(It.IsAny<Node>())).Callback<Node>(n => _savedState = n).ReturnsAsync(true);
        _nodes.Setup(n => n.SaveKeyPinAsync(It.IsAny<Node>(), It.IsAny<string>())).ReturnsAsync(true);
        _daemons.Setup(d => d.ProbeAsync(It.IsAny<Node>(), It.IsAny<PairingKeyCheck?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DaemonProbe("2.0.0", ProtocolCompatibility.Full, TimeSpan.FromSeconds(5)));
    }

    private Node Stored(Node node)
    {
        _nodes.Setup(n => n.GetByGuidAsync(node.Guid)).ReturnsAsync(node);
        return node;
    }

    private Node PairedNode(string? pin) => Stored(new Node(Guid.NewGuid(), "node", "10.0.0.1", 50051,
        status: NodeStatus.Online, daemonUuid: Guid.NewGuid(), protocolVersion: "2.0.0", daemonToken: "token", daemonKeyPin: pin));

    private void HandshakeTrusts(string pin, DaemonKeyTrust trust) =>
        _daemons.Setup(d => d.HandshakeAsync(It.IsAny<Node>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DaemonHandshake(Guid.NewGuid(), "0.2.0", "2.0.0", ProtocolCompatibility.Full, pin, trust));

    [Fact]
    public async Task Pair_WithoutTheKeyCheck_IsRefusedBeforeTheDaemonIsContacted()
    {
        var node = Stored(new Node(Guid.NewGuid(), "node", "10.0.0.1", 50051));

        var error = await Assert.ThrowsAsync<ValidationException>(() => _service.PairAsync(node.Guid, "K7QM-3XRA"));

        Assert.Contains("third part", error.Message);
        _daemons.Verify(d => d.ProbeAsync(It.IsAny<Node>(), It.IsAny<PairingKeyCheck?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Pair_SendsOnlyTheSecretAndPinsTheKeyItSaw()
    {
        var node = Stored(new Node(Guid.NewGuid(), "node", "10.0.0.1", 50051));
        _daemons.Setup(d => d.RegisterAsync(It.IsAny<Node>(), "K7QM-3XRA", new PairingKeyCheck("K7QM-3XRA", "5FQ2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DaemonPairing(Guid.NewGuid(), "issued-token", Pin));

        await _service.PairAsync(node.Guid, "k7qm-3xra-5fq2");

        _daemons.Verify(d => d.ProbeAsync(It.IsAny<Node>(), new PairingKeyCheck("K7QM-3XRA", "5FQ2"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(Pin, _savedPairing!.DaemonKeyPin);
    }

    [Fact]
    public async Task Ping_ANodePairedBeforeTls_PinsTheFirstKey()
    {
        var node = PairedNode(pin: null);
        HandshakeTrusts(Pin, DaemonKeyTrust.FirstUse);

        var result = await _service.PingAsync(node.Guid);

        _nodes.Verify(n => n.SaveKeyPinAsync(node, Pin), Times.Once);
        Assert.Equal(Pin, result.Node.DaemonKeyPin);
    }

    [Fact]
    public async Task Ping_ANewKeyAnAuthorityVouchedFor_IsPinned()
    {
        var node = PairedNode(OtherPin);
        HandshakeTrusts(Pin, DaemonKeyTrust.Authority);

        await _service.PingAsync(node.Guid);

        _nodes.Verify(n => n.SaveKeyPinAsync(node, Pin), Times.Once);
    }

    [Fact]
    public async Task Ping_ThePinnedKey_ChangesNoPin()
    {
        var node = PairedNode(Pin);
        HandshakeTrusts(Pin, DaemonKeyTrust.Pinned);

        await _service.PingAsync(node.Guid);

        _nodes.Verify(n => n.SaveKeyPinAsync(It.IsAny<Node>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ping_AnotherKey_MarksTheNodeAsKeyMismatch()
    {
        var node = PairedNode(Pin);
        _daemons.Setup(d => d.HandshakeAsync(It.IsAny<Node>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DaemonException(DaemonFailure.KeyMismatch, "another key"));

        await Assert.ThrowsAsync<DaemonException>(() => _service.PingAsync(node.Guid));

        Assert.Equal(NodeStatus.KeyMismatch, _savedState!.Status);
        Assert.Equal(Pin, _savedState.DaemonKeyPin);
    }

    [Fact]
    public async Task TrustKey_ChecksTheDaemonPresentsThatKeyBeforePinningIt()
    {
        var node = PairedNode(OtherPin);
        HandshakeTrusts(Pin, DaemonKeyTrust.Pinned);

        var result = await _service.TrustKeyAsync(node.Guid, "SHA256:" + Pin, null);

        _daemons.Verify(d => d.HandshakeAsync(It.Is<Node>(n => n.DaemonKeyPin == Pin), It.IsAny<CancellationToken>()), Times.Once);
        _nodes.Verify(n => n.SaveKeyPinAsync(node, Pin), Times.Once);
        Assert.Equal(Pin, result.Node.DaemonKeyPin);
        Assert.Equal(NodeStatus.Online, result.Node.Status);
    }

    [Fact]
    public async Task TrustKey_WhenTheDaemonPresentsAnotherKey_ChangesNothing()
    {
        var node = PairedNode(OtherPin);
        _daemons.Setup(d => d.HandshakeAsync(It.IsAny<Node>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DaemonException(DaemonFailure.KeyMismatch, "another key"));

        await Assert.ThrowsAsync<DaemonException>(() => _service.TrustKeyAsync(node.Guid, Pin, null));

        _nodes.Verify(n => n.SaveKeyPinAsync(It.IsAny<Node>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TrustKey_WhenAnAuthorityVouchesForADifferentKey_PinsNothing()
    {
        var node = PairedNode(OtherPin);
        HandshakeTrusts("key-the-authority-vouched-for", DaemonKeyTrust.Authority);

        var ex = await Assert.ThrowsAsync<DaemonException>(() => _service.TrustKeyAsync(node.Guid, Pin, null));

        Assert.Equal(DaemonFailure.KeyMismatch, ex.Failure);
        _nodes.Verify(n => n.SaveKeyPinAsync(It.IsAny<Node>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TrustKey_WhenTheNodeMovedMeanwhile_IsRefusedAndStoresNoState()
    {
        var node = PairedNode(OtherPin);
        HandshakeTrusts(Pin, DaemonKeyTrust.Pinned);
        _nodes.Setup(n => n.SaveKeyPinAsync(It.IsAny<Node>(), It.IsAny<string>())).ReturnsAsync(false);

        var error = await Assert.ThrowsAsync<ValidationException>(() => _service.TrustKeyAsync(node.Guid, Pin, null));

        Assert.Contains("address", error.Message);
        Assert.Null(_savedState);
    }

    [Fact]
    public async Task TrustKey_OnAnUnpairedNode_IsRefused()
    {
        var node = Stored(new Node(Guid.NewGuid(), "node", "10.0.0.1", 50051));

        await Assert.ThrowsAsync<ValidationException>(() => _service.TrustKeyAsync(node.Guid, Pin, null));
    }
}
