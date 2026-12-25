using System;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Application.Services;

public class NodeConnectionService : INodeConnectionService
{
    // A code is shown as ABCD-EFGH-WXYZ. The limit only keeps junk away from the parser.
    private const int MaxCodeLength = 32;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(NodeConnectionService));

    private readonly INodeRepository _nodes;
    private readonly INodeDaemonService _daemons;
    private readonly bool _useTls;

    public NodeConnectionService(INodeRepository nodes, INodeDaemonService daemons, HedgehogConfig config)
    {
        _nodes = nodes;
        _daemons = daemons;
        _useTls = config.Daemon.UseTls;
    }

    public async Task<NodeConnection> PairAsync(Guid nodeId, string oneTimeCode)
    {
        var typed = oneTimeCode?.Trim();
        if (string.IsNullOrEmpty(typed)) throw new ValidationException("A pairing code is required.");
        if (typed.Length > MaxCodeLength) throw new ValidationException("The pairing code is too long.");

        var (code, check) = DaemonKeys.ParsePairingCode(typed);

        // Without TLS there is no key to check the third part against.
        var keyCheck = _useTls && check != null ? new PairingKeyCheck(code, check) : null;
        if (_useTls && keyCheck == null)
        {
            throw new ValidationException(
                "Enter the whole pairing code, including its third part, for example K7QM-3XRA-5FQ2. The third part lets " +
                "the panel check that it is talking to the right daemon.");
        }

        var node = await LoadAsync(nodeId);

        // No cancellation token on purpose: once the daemon has accepted the code, the token
        // it returns has to be stored even if the caller has gone away. Every daemon call
        // still ends at its deadline.
        var probe = await _daemons.ProbeAsync(node, keyCheck);
        if (probe.Compatibility == ProtocolCompatibility.Incompatible)
        {
            throw new DaemonException(DaemonFailure.Incompatible,
                $"The daemon speaks protocol {probe.ProtocolVersion}, which cannot work with protocol {DaemonProtocol.Version} of this panel.");
        }

        var pairing = await _daemons.RegisterAsync(node, code, keyCheck);

        if (node.DaemonUuid is { } previous && previous != pairing.DaemonUuid)
        {
            Logger.Warning("Node {NodeId} was paired with daemon {PreviousDaemon} and is now paired with daemon {DaemonUuid}.",
                node.Guid, previous, pairing.DaemonUuid);
        }

        var paired = node.WithPairing(pairing.DaemonUuid, pairing.Token, probe.ProtocolVersion, DateTime.UtcNow, pairing.KeyPin);
        try
        {
            // The daemon has issued a token by now. If it cannot be stored, it is lost and
            // the daemon has to print a new code.
            if (!await _nodes.SavePairingAsync(paired))
            {
                if (await _nodes.GetByGuidAsync(nodeId) != null)
                {
                    // The token belongs to the daemon at the old address and must not be used at the new one.
                    Logger.Warning("The address of node {NodeId} was changed while it was being paired; the daemon's token is lost.", nodeId);
                    throw new DaemonException(DaemonFailure.AddressChanged,
                        $"The address of node '{node.Name}' was changed while it was being paired with the daemon at " +
                        $"{node.IpAddress}:{node.Port}, so the pairing was not stored. Pair the node again with a new code.");
                }

                Logger.Warning("Node {NodeId} was deleted while it was being paired; the daemon's token is lost.", nodeId);
                throw new EntityNotFoundException("Node", nodeId);
            }
        }
        catch (DatabaseConstraintException ex)
        {
            Logger.Warning(ex, "Daemon {DaemonUuid} is already paired as another node; node {NodeId} was not paired.",
                pairing.DaemonUuid, nodeId);
            throw new DuplicateEntityException("Node", "daemon", pairing.DaemonUuid);
        }

        Logger.Information("Node {NodeId} paired with daemon {DaemonUuid}, protocol {ProtocolVersion}.",
            nodeId, pairing.DaemonUuid, probe.ProtocolVersion);
        return new NodeConnection(paired, probe.Compatibility);
    }

    public async Task<NodeConnection> PingAsync(Guid nodeId, CancellationToken cancellationToken = default)
    {
        var node = await LoadAsync(nodeId);

        try
        {
            var handshake = await _daemons.HandshakeAsync(node, cancellationToken);
            var status = handshake.Compatibility == ProtocolCompatibility.Incompatible
                ? NodeStatus.Incompatible
                : NodeStatus.Online;

            node = await PinIfNewAsync(node, handshake);
            var contacted = node.WithContact(status, handshake.DaemonVersion, handshake.ProtocolVersion, DateTime.UtcNow);
            await StoreAsync(contacted);
            return new NodeConnection(contacted, handshake.Compatibility);
        }
        catch (DaemonException ex) when (ex.Failure != DaemonFailure.NotPaired)
        {
            // An unpaired node has nothing to record; every other failure says something
            // about the daemon and is kept on the node.
            await StoreAsync(node.WithFailure(StatusAfter(ex.Failure), ex.Message));
            throw;
        }
    }

    public async Task<DaemonHealth> GetHealthAsync(Guid nodeId, CancellationToken cancellationToken = default)
    {
        var node = await LoadAsync(nodeId);
        return await _daemons.GetHealthAsync(node, cancellationToken);
    }

    public async Task<NodeConnection> TrustKeyAsync(Guid nodeId, string? fingerprint, string? certificatePem,
        CancellationToken cancellationToken = default)
    {
        if (!_useTls) throw new ValidationException("The panel talks to daemons without TLS, so there is no key to trust.");

        string pin;
        if (!string.IsNullOrWhiteSpace(certificatePem))
        {
            using var certificate = DaemonKeys.ParseCertificate(certificatePem);
            pin = DaemonKeys.PinOf(certificate);
        }
        else
        {
            pin = DaemonKeys.ParseFingerprint(fingerprint);
        }

        var node = await LoadAsync(nodeId);
        if (!node.IsPaired) throw new ValidationException("Pair the node first; pairing pins the daemon's key.");

        // The daemon has to present exactly this key; a handshake checked against it proves it does.
        var handshake = await _daemons.HandshakeAsync(node.WithKeyPin(pin), cancellationToken);

        // A trusted authority can vouch for a key other than the one given; that is no reason to pin this one.
        if (handshake.KeyPin != null && handshake.KeyPin != pin)
        {
            throw new DaemonException(DaemonFailure.KeyMismatch,
                $"The daemon presented the key {DaemonKeys.Fingerprint(handshake.KeyPin)}, not {DaemonKeys.Fingerprint(pin)}. " +
                "Nothing was changed.");
        }

        if (!await _nodes.SaveKeyPinAsync(node, pin))
        {
            throw new ValidationException("The node's key or address was changed at the same moment. Look at the node again and retry.");
        }

        Logger.Warning("Node {NodeId} now trusts the TLS key {Fingerprint}, replacing {Previous}.",
            node.Guid, DaemonKeys.Fingerprint(pin), node.DaemonKeyPin == null ? "none" : DaemonKeys.Fingerprint(node.DaemonKeyPin));

        var status = handshake.Compatibility == ProtocolCompatibility.Incompatible ? NodeStatus.Incompatible : NodeStatus.Online;
        var contacted = node.WithKeyPin(pin).WithContact(status, handshake.DaemonVersion, handshake.ProtocolVersion, DateTime.UtcNow);
        await StoreAsync(contacted);
        return new NodeConnection(contacted, handshake.Compatibility);
    }

    /// <summary>
    /// Stores the key a handshake was trusted with when it is not the node's pin yet: the first
    /// TLS key of a node paired before TLS, or a new key a trusted authority vouched for.
    /// </summary>
    private async Task<Node> PinIfNewAsync(Node node, DaemonHandshake handshake)
    {
        if (handshake.KeyPin is not { } pin || pin == node.DaemonKeyPin) return node;
        if (handshake.KeyTrust is not (DaemonKeyTrust.FirstUse or DaemonKeyTrust.Authority)) return node;

        if (!await _nodes.SaveKeyPinAsync(node, pin)) return node;

        if (handshake.KeyTrust == DaemonKeyTrust.FirstUse)
        {
            Logger.Warning("Node {NodeId} was paired before TLS; its daemon's key {Fingerprint} is now pinned from the first " +
                           "TLS connection. Compare it with the fingerprint the daemon prints.", node.Guid, DaemonKeys.Fingerprint(pin));
        }
        else
        {
            Logger.Information("Node {NodeId} now trusts the key {Fingerprint}, which a trusted certificate authority vouched for.",
                node.Guid, DaemonKeys.Fingerprint(pin));
        }

        return node.WithKeyPin(pin);
    }

    private async Task<Node> LoadAsync(Guid nodeId) =>
        await _nodes.GetByGuidAsync(nodeId) ?? throw new EntityNotFoundException("Node", nodeId);

    private async Task StoreAsync(Node node)
    {
        if (!await _nodes.SaveDaemonStateAsync(node))
        {
            Logger.Debug("Daemon state of node {NodeId} was not stored: the node was paired again, moved or deleted meanwhile.", node.Guid);
        }
    }

    /// <summary>What a failed contact says about the node.</summary>
    private static NodeStatus StatusAfter(DaemonFailure failure) => failure switch
    {
        DaemonFailure.Unreachable or DaemonFailure.Timeout or DaemonFailure.InvalidAddress => NodeStatus.Offline,
        DaemonFailure.Incompatible => NodeStatus.Incompatible,
        DaemonFailure.KeyMismatch => NodeStatus.KeyMismatch,
        // The daemon answered but something is wrong with the pairing or the answer.
        _ => NodeStatus.Unknown
    };
}
