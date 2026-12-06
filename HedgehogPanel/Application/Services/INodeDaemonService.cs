using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;

namespace HedgehogPanel.Application.Services;

/// <summary>What an unauthenticated probe learns about a daemon before pairing.</summary>
public record DaemonProbe(string ProtocolVersion, ProtocolCompatibility Compatibility, TimeSpan Uptime);

/// <summary>
/// The result of pairing: the daemon's identity, the token every later call presents, and the
/// pin of the TLS key it presented (null without TLS).
/// </summary>
public record DaemonPairing(Guid DaemonUuid, string Token, string? KeyPin = null);

/// <summary>
/// What an authenticated handshake confirms about a paired daemon, and which TLS key it
/// presented and why that key was trusted (both null without TLS).
/// </summary>
public record DaemonHandshake(Guid DaemonUuid, string DaemonVersion, string ProtocolVersion, ProtocolCompatibility Compatibility,
    string? KeyPin = null, DaemonKeyTrust? KeyTrust = null);

/// <summary>Why the panel trusted the TLS key a daemon presented.</summary>
public enum DaemonKeyTrust
{
    /// <summary>It is the key pinned for the node.</summary>
    Pinned,

    /// <summary>While pairing, it matched the key check of the pairing code.</summary>
    PairingCheck,

    /// <summary>The node was paired before TLS and had no pin: the first key is trusted and pinned.</summary>
    FirstUse,

    /// <summary>A trusted certificate authority issued its certificate for the node's address.</summary>
    Authority,

    /// <summary>Certificates are not checked at all (<c>Daemon.AllowInsecureConnections</c>).</summary>
    Insecure,

    /// <summary>Not trusted: the connection was refused.</summary>
    Refused
}

/// <summary>A snapshot of the load on a daemon's host.</summary>
public record DaemonHealth(double CpuUsagePercent, long RamUsedBytes, long RamTotalBytes, int RunningProcesses, TimeSpan Uptime);

/// <summary>
/// Talks to the daemon behind a node. Every failure surfaces as a
/// <see cref="HedgehogPanel.Application.Exceptions.DaemonException"/> whose
/// <see cref="HedgehogPanel.Application.Exceptions.DaemonFailure"/> says what went wrong,
/// never as a raw transport error.
/// </summary>
public interface INodeDaemonService
{
    /// <summary>
    /// Unauthenticated: reads the daemon's protocol version and judges compatibility. While
    /// pairing over TLS, <paramref name="keyCheck"/> is the pairing code's check of the daemon's key.
    /// </summary>
    Task<DaemonProbe> ProbeAsync(Node node, PairingKeyCheck? keyCheck = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pairs this panel with the node's daemon using the secret part of a one-time code. Over
    /// TLS the daemon's key has to match <paramref name="keyCheck"/> before the code is sent.
    /// Never retried, because the code can only be used once.
    /// </summary>
    Task<DaemonPairing> RegisterAsync(Node node, string oneTimeCode, PairingKeyCheck? keyCheck = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Confirms the daemon still accepts this panel and is the one the node was paired with. Over
    /// TLS its key has to be the node's pinned key (or one a trusted authority vouches for); a
    /// node paired before TLS trusts the first key it sees.
    /// </summary>
    Task<DaemonHandshake> HandshakeAsync(Node node, CancellationToken cancellationToken = default);

    /// <summary>Reads CPU, memory and process counts from the daemon's host.</summary>
    Task<DaemonHealth> GetHealthAsync(Node node, CancellationToken cancellationToken = default);
}
