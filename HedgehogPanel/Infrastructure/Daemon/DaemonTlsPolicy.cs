using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using HedgehogPanel.Application.Services;

namespace HedgehogPanel.Infrastructure.Daemon;

/// <summary>
/// Decides, for one connection, whether to trust the key a daemon presents, and remembers which
/// key that was. A daemon brings its own certificate, so trust comes from the pinned key, the
/// pairing code's key check, a certificate authority the panel was given, or for a node paired
/// before TLS from the first connection.
/// </summary>
public sealed class DaemonTlsPolicy
{
    /// <summary>The key pinned for the node; anything else is refused unless an authority vouches for it.</summary>
    public string? PinnedKey { get; init; }

    /// <summary>While pairing: the code's key check, which the presented key must match.</summary>
    public PairingKeyCheck? KeyCheck { get; init; }

    /// <summary>A node paired before TLS: trust the first key and pin it.</summary>
    public bool TrustOnFirstUse { get; init; }

    /// <summary>Certificate authorities whose certificates for <see cref="Host"/> are accepted.</summary>
    public IReadOnlyList<X509Certificate2> Authorities { get; init; } = [];

    /// <summary>The node's address, which a certificate from an authority has to name.</summary>
    public string Host { get; init; } = string.Empty;

    /// <summary><c>Daemon.AllowInsecureConnections</c>: accept any key. For development only.</summary>
    public bool AcceptAnyKey { get; init; }

    /// <summary>The pin of the key the daemon presented, once the handshake has seen it.</summary>
    public string? SeenKey { get; private set; }

    /// <summary>Why the key was trusted, or <see cref="DaemonKeyTrust.Refused"/>.</summary>
    public DaemonKeyTrust? Trust { get; private set; }

    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            Trust = DaemonKeyTrust.Refused;
            return false;
        }

        var cert = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        SeenKey = DaemonKeys.PinOf(cert);
        Trust = Decide(cert, chain);
        return Trust != DaemonKeyTrust.Refused;
    }

    private DaemonKeyTrust Decide(X509Certificate2 cert, X509Chain? chain)
    {
        if (AcceptAnyKey) return DaemonKeyTrust.Insecure;

        if (PinnedKey != null)
        {
            if (SeenKey == PinnedKey) return DaemonKeyTrust.Pinned;
            return VouchedForByAuthority(cert, chain) ? DaemonKeyTrust.Authority : DaemonKeyTrust.Refused;
        }

        if (KeyCheck != null)
        {
            return KeyCheck.Matches(SeenKey!) ? DaemonKeyTrust.PairingCheck : DaemonKeyTrust.Refused;
        }

        if (TrustOnFirstUse) return DaemonKeyTrust.FirstUse;

        return VouchedForByAuthority(cert, chain) ? DaemonKeyTrust.Authority : DaemonKeyTrust.Refused;
    }

    /// <summary>Whether the certificate chains to one of <see cref="Authorities"/> and names <see cref="Host"/>.</summary>
    private bool VouchedForByAuthority(X509Certificate2 cert, X509Chain? presented)
    {
        if (Authorities.Count == 0) return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(Authorities.ToArray());
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (presented != null)
        {
            foreach (var element in presented.ChainElements.Skip(1))
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        return chain.Build(cert) && cert.MatchesHostname(Host, allowWildcards: true, allowCommonName: false);
    }
}
