using System;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Daemon;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Daemon;

public sealed class DaemonTlsPolicyTests : IDisposable
{
    private readonly X509Certificate2 _daemon = TestCertificates.SelfSigned();
    private readonly X509Certificate2 _other = TestCertificates.SelfSigned();
    private readonly X509Certificate2 _authority = TestCertificates.Authority();

    public void Dispose()
    {
        _daemon.Dispose();
        _other.Dispose();
        _authority.Dispose();
    }

    [Fact]
    public void ThePinnedKey_IsTrusted()
    {
        var policy = new DaemonTlsPolicy { PinnedKey = DaemonKeys.PinOf(_daemon) };

        Assert.True(Check(policy, _daemon));
        Assert.Equal(DaemonKeyTrust.Pinned, policy.Trust);
        Assert.Equal(DaemonKeys.PinOf(_daemon), policy.SeenKey);
    }

    [Fact]
    public void AnotherKey_IsRefused_AndRemembered()
    {
        var policy = new DaemonTlsPolicy { PinnedKey = DaemonKeys.PinOf(_daemon) };

        Assert.False(Check(policy, _other));
        Assert.Equal(DaemonKeyTrust.Refused, policy.Trust);
        Assert.Equal(DaemonKeys.PinOf(_other), policy.SeenKey);
    }

    [Fact]
    public void WhilePairing_TheKeyHasToMatchTheCodesCheck()
    {
        var check = new PairingKeyCheck("ABCD-EFGH", DaemonKeys.KeyCheckOf("ABCD-EFGH", DaemonKeys.PinOf(_daemon)));
        var right = new DaemonTlsPolicy { KeyCheck = check };
        var wrong = new DaemonTlsPolicy { KeyCheck = check };

        Assert.True(Check(right, _daemon));
        Assert.Equal(DaemonKeyTrust.PairingCheck, right.Trust);
        Assert.False(Check(wrong, _other));
    }

    [Fact]
    public void ANodePairedBeforeTls_TrustsItsFirstKey()
    {
        var policy = new DaemonTlsPolicy { TrustOnFirstUse = true };

        Assert.True(Check(policy, _other));
        Assert.Equal(DaemonKeyTrust.FirstUse, policy.Trust);
    }

    [Fact]
    public void WithNothingToGoBy_EveryKeyIsRefused()
    {
        Assert.False(Check(new DaemonTlsPolicy(), _daemon));
    }

    [Fact]
    public void ACertificateFromATrustedAuthority_ForTheNodesAddress_IsTrustedOverThePin()
    {
        using var leaf = TestCertificates.IssuedBy(_authority, "10.0.0.5");
        var policy = new DaemonTlsPolicy
        {
            PinnedKey = DaemonKeys.PinOf(_daemon),
            Authorities = [_authority],
            Host = "10.0.0.5"
        };

        Assert.True(Check(policy, leaf));
        Assert.Equal(DaemonKeyTrust.Authority, policy.Trust);
    }

    [Fact]
    public void ACertificateFromATrustedAuthority_ForAnotherAddress_IsRefused()
    {
        using var leaf = TestCertificates.IssuedBy(_authority, "10.0.0.5");
        var policy = new DaemonTlsPolicy { Authorities = [_authority], Host = "10.0.0.6" };

        Assert.False(Check(policy, leaf));
    }

    [Fact]
    public void ACertificateFromAnUntrustedAuthority_IsRefused()
    {
        using var stranger = TestCertificates.Authority("Stranger CA");
        using var leaf = TestCertificates.IssuedBy(stranger, "10.0.0.5");
        var policy = new DaemonTlsPolicy { Authorities = [_authority], Host = "10.0.0.5" };

        Assert.False(Check(policy, leaf));
    }

    [Fact]
    public void AllowingInsecureConnections_AcceptsAnyKey()
    {
        var policy = new DaemonTlsPolicy { PinnedKey = DaemonKeys.PinOf(_daemon), AcceptAnyKey = true };

        Assert.True(Check(policy, _other));
        Assert.Equal(DaemonKeyTrust.Insecure, policy.Trust);
    }

    private static bool Check(DaemonTlsPolicy policy, X509Certificate2 presented) =>
        policy.Validate(new object(), presented, null, SslPolicyErrors.RemoteCertificateChainErrors);
}
