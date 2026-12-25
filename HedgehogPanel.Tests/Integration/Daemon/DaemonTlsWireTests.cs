using System;
using System.Collections.Generic;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Grpc.Core;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Daemon;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Connections.Features;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Daemon;

/// <summary>
/// The panel's daemon client over real TLS against a daemon presenting its own certificate:
/// which keys it accepts, and that nothing is sent to a daemon whose key it refuses.
/// </summary>
public sealed class DaemonTlsWireTests : IAsyncLifetime
{
    private const string Token = "token-of-this-node";
    private const string Secret = "ABCD-EFGH";

    private readonly Guid _panelUuid = Guid.NewGuid();
    private readonly X509Certificate2 _certificate = TestCertificates.SelfSigned();
    private readonly List<X509Certificate2> _authorities = [];
    private FakeDaemonServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeDaemonServer.StartAsync(_certificate);

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _certificate.Dispose();
        foreach (var authority in _authorities) authority.Dispose();
    }

    private FakeDaemon Daemon => _server.Daemon;

    private string Pin => DaemonKeys.PinOf(_certificate);

    private NodeDaemonService Service(int retryCount = 2)
    {
        var config = new HedgehogConfig
        {
            Daemon = new DaemonConfig
            {
                UseTls = true,
                RequestTimeoutSeconds = 7,
                RetryCount = retryCount,
                RetryDelayMilliseconds = 10
            }
        };
        var identity = new Mock<IPanelIdentityProvider>();
        identity.Setup(i => i.PanelUuid).Returns(_panelUuid);
        var authorities = new Mock<IDaemonCertificateAuthorities>();
        authorities.Setup(a => a.CertificatesAsync()).ReturnsAsync(() => _authorities.ToArray());
        return new NodeDaemonService(new DaemonGrpcClientFactory(new DaemonAddressPolicy(config.Daemon)), identity.Object, config, authorities.Object);
    }

    private Node Unpaired() => new(Guid.NewGuid(), "node", "127.0.0.1", _server.Port);

    private Node Paired(string? keyPin) =>
        new(Guid.NewGuid(), "node", "127.0.0.1", _server.Port, status: NodeStatus.Online,
            daemonUuid: Daemon.DaemonUuid, daemonVersion: "0.1.0", protocolVersion: "2.0.0", daemonToken: Token,
            daemonKeyPin: keyPin);

    private static string OtherPin()
    {
        using var other = TestCertificates.SelfSigned();
        return DaemonKeys.PinOf(other);
    }

    /// <summary>The code's key check for the key with <paramref name="pin"/>.</summary>
    private static PairingKeyCheck CheckFor(string pin) => new(Secret, DaemonKeys.KeyCheckOf(Secret, pin));

    /// <summary>A key check that is certainly not the one for <paramref name="pin"/>.</summary>
    private static PairingKeyCheck WrongCheckFor(string pin)
    {
        var check = DaemonKeys.KeyCheckOf(Secret, pin);
        var first = check[0] == DaemonKeys.Alphabet[0] ? DaemonKeys.Alphabet[1] : DaemonKeys.Alphabet[0];
        return new PairingKeyCheck(Secret, first + check[1..]);
    }

    private static async Task<DaemonException> Refusal(Func<Task> call) =>
        await Assert.ThrowsAsync<DaemonException>(call);

    // ---------- pairing ----------

    [Fact]
    public async Task Pairing_WithTheRightKeyCheck_SendsTheCodeAndReturnsTheKeyToPin()
    {
        var check = CheckFor(Pin);
        var service = Service();

        await service.ProbeAsync(Unpaired(), check);
        var pairing = await service.RegisterAsync(Unpaired(), Secret, check);

        Assert.Equal(Pin, pairing.KeyPin);
        Assert.Equal(1, Daemon.CallsTo("PublicHealthCheck"));
        Assert.Equal(1, Daemon.CallsTo("RegisterPanel"));
    }

    [Fact]
    public async Task Pairing_WithAWrongKeyCheck_NeverSendsTheCode()
    {
        var ex = await Refusal(() => Service(retryCount: 3).RegisterAsync(Unpaired(), Secret, WrongCheckFor(Pin)));

        Assert.Equal(DaemonFailure.KeyCheckMismatch, ex.Failure);
        Assert.Contains(DaemonKeys.Fingerprint(Pin), ex.Message);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.Empty(Daemon.Calls);
    }

    [Fact]
    public async Task ACheckMadeForAnotherCode_IsRefused()
    {
        // The check was made for this key, but for another secret: it is bound to both.
        var forAnotherCode = new PairingKeyCheck(Secret, DaemonKeys.KeyCheckOf("WXYZ-WXYZ", Pin));
        if (forAnotherCode.Check == CheckFor(Pin).Check) return; // one chance in 923,521

        var ex = await Refusal(() => Service().RegisterAsync(Unpaired(), Secret, forAnotherCode));

        Assert.Equal(DaemonFailure.KeyCheckMismatch, ex.Failure);
        Assert.Empty(Daemon.Calls);
    }

    [Fact]
    public async Task Probing_WithAWrongKeyCheck_IsRefusedToo()
    {
        var ex = await Refusal(() => Service().ProbeAsync(Unpaired(), WrongCheckFor(Pin)));

        Assert.Equal(DaemonFailure.KeyCheckMismatch, ex.Failure);
        Assert.Empty(Daemon.Calls);
    }

    // ---------- a paired node ----------

    [Fact]
    public async Task ThePinnedKey_IsTrusted_OverTls13()
    {
        SslProtocols? protocol = null;
        var answer = Daemon.OnHandshake;
        Daemon.OnHandshake = (request, context) =>
        {
            protocol = context.GetHttpContext().Features.Get<ITlsHandshakeFeature>()?.Protocol;
            return answer(request, context);
        };

        var handshake = await Service().HandshakeAsync(Paired(Pin));

        Assert.Equal(DaemonKeyTrust.Pinned, handshake.KeyTrust);
        Assert.Equal(Pin, handshake.KeyPin);
        Assert.Equal(SslProtocols.Tls13, protocol);
    }

    [Fact]
    public async Task AnotherKey_IsAKeyMismatch_AndNothingIsSent()
    {
        var pinned = OtherPin();

        var ex = await Refusal(() => Service(retryCount: 3).HandshakeAsync(Paired(pinned)));

        Assert.Equal(DaemonFailure.KeyMismatch, ex.Failure);
        Assert.Contains(DaemonKeys.Fingerprint(Pin), ex.Message);
        Assert.Contains(DaemonKeys.Fingerprint(pinned), ex.Message);
        Assert.Empty(Daemon.Calls);
    }

    [Fact]
    public async Task AnotherKey_IsRefusedForHealthToo()
    {
        var ex = await Refusal(() => Service().GetHealthAsync(Paired(OtherPin())));

        Assert.Equal(DaemonFailure.KeyMismatch, ex.Failure);
        Assert.Empty(Daemon.Calls);
    }

    [Fact]
    public async Task ANodePairedBeforeTls_TrustsTheFirstKeyItMeets()
    {
        var handshake = await Service().HandshakeAsync(Paired(keyPin: null));

        Assert.Equal(DaemonKeyTrust.FirstUse, handshake.KeyTrust);
        Assert.Equal(Pin, handshake.KeyPin);
        Assert.Equal(1, Daemon.CallsTo("Handshake"));
    }

    // ---------- certificate authorities ----------

    [Fact]
    public async Task ACertificateFromATrustedAuthority_ForTheNodesAddress_IsTrustedInPlaceOfThePin()
    {
        var authority = TestCertificates.Authority();
        _authorities.Add(authority);
        using var issued = TestCertificates.IssuedBy(authority, "127.0.0.1");
        await using var server = await FakeDaemonServer.StartAsync(issued);
        var node = new Node(Guid.NewGuid(), "node", "127.0.0.1", server.Port, status: NodeStatus.Online,
            daemonUuid: server.Daemon.DaemonUuid, daemonToken: Token, daemonKeyPin: Pin);

        var handshake = await Service().HandshakeAsync(node);

        Assert.Equal(DaemonKeyTrust.Authority, handshake.KeyTrust);
        Assert.Equal(DaemonKeys.PinOf(issued), handshake.KeyPin);
    }

    [Fact]
    public async Task ACertificateFromATrustedAuthority_ForAnotherAddress_IsRefused()
    {
        var authority = TestCertificates.Authority();
        _authorities.Add(authority);
        using var issued = TestCertificates.IssuedBy(authority, "10.0.0.9");
        await using var server = await FakeDaemonServer.StartAsync(issued);
        var node = new Node(Guid.NewGuid(), "node", "127.0.0.1", server.Port, status: NodeStatus.Online,
            daemonUuid: server.Daemon.DaemonUuid, daemonToken: Token, daemonKeyPin: Pin);

        var ex = await Refusal(() => Service().HandshakeAsync(node));

        Assert.Equal(DaemonFailure.KeyMismatch, ex.Failure);
        Assert.Empty(server.Daemon.Calls);
    }

    // ---------- daemons without TLS 1.3 ----------

    [Fact]
    public async Task ADaemonWithoutTls_IsUnreachable_NotAKeyMismatch()
    {
        await using var plain = await FakeDaemonServer.StartAsync();
        var node = new Node(Guid.NewGuid(), "node", "127.0.0.1", plain.Port, status: NodeStatus.Online,
            daemonUuid: plain.Daemon.DaemonUuid, daemonToken: Token, daemonKeyPin: Pin);

        var ex = await Refusal(() => Service(retryCount: 0).HandshakeAsync(node));

        Assert.Equal(DaemonFailure.Unreachable, ex.Failure);
        Assert.Contains("TLS 1.3", ex.Message);
        Assert.Empty(plain.Daemon.Calls);
    }

    [Fact]
    public async Task ADaemonOfferingOnlyTls12_IsNotConnectedTo()
    {
        await using var old = await FakeDaemonServer.StartAsync(_certificate, SslProtocols.Tls12);
        var node = new Node(Guid.NewGuid(), "node", "127.0.0.1", old.Port, status: NodeStatus.Online,
            daemonUuid: old.Daemon.DaemonUuid, daemonToken: Token, daemonKeyPin: Pin);

        var ex = await Refusal(() => Service(retryCount: 0).HandshakeAsync(node));

        Assert.Equal(DaemonFailure.Unreachable, ex.Failure);
        Assert.Contains("TLS 1.3", ex.Message);
        Assert.Empty(old.Daemon.Calls);
    }
}
