using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Hedgehog.V1;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Infrastructure.Daemon;

public class NodeDaemonService : INodeDaemonService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(NodeDaemonService));

    /// <summary>How this panel introduces itself; the daemon shows it in its list of trusted panels.</summary>
    private static readonly string PanelDisplayName = $"Hedgehog Panel ({Environment.MachineName})";

    private readonly IDaemonGrpcClientFactory _clientFactory;
    private readonly IPanelIdentityProvider _identity;
    private readonly DaemonConfig _config;
    private readonly IDaemonCertificateAuthorities? _authorities;

    public NodeDaemonService(IDaemonGrpcClientFactory clientFactory, IPanelIdentityProvider identity, HedgehogConfig config,
        IDaemonCertificateAuthorities? authorities = null)
    {
        _clientFactory = clientFactory;
        _identity = identity;
        _config = config.Daemon;
        _authorities = authorities;
    }

    /// <summary>
    /// The daemon endpoint for a node: HTTPS with TLS, plain HTTP/2 only when TLS is switched
    /// off for development.
    /// </summary>
    public static string AddressOf(Node node, bool tls = false)
    {
        var host = IPAddress.TryParse(node.IpAddress, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{node.IpAddress}]"
            : node.IpAddress;
        return $"{(tls ? "https" : "http")}://{host}:{node.Port}";
    }

    private string Address(Node node) => AddressOf(node, _config.UseTls);

    public async Task<DaemonProbe> ProbeAsync(Node node, PairingKeyCheck? keyCheck = null, CancellationToken cancellationToken = default)
    {
        var tls = await PolicyAsync(node, keyCheck);
        return await CallAsync(node, tls, retry: true, cancellationToken, async (client, deadline, ct) =>
        {
            var response = await client.PublicHealthCheckAsync(deadline, ct);
            var protocolVersion = DaemonText.Version(response.ProtocolVersion);
            return new DaemonProbe(
                protocolVersion,
                DaemonProtocol.Evaluate(protocolVersion),
                TimeSpan.FromSeconds(response.Uptime));
        });
    }

    public async Task<DaemonPairing> RegisterAsync(Node node, string oneTimeCode, PairingKeyCheck? keyCheck = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oneTimeCode);

        // Over TLS the code goes out only once the daemon's key has matched the code's key check.
        var tls = await PolicyAsync(node, keyCheck);

        // Never retried: if the daemon accepted the code but its answer was lost, a retry would
        // present a spent code and fail, leaving a token issued that this panel never learned.
        var response = await CallAsync(node, tls, retry: false, cancellationToken, (client, deadline, ct) =>
            client.RegisterPanelAsync(oneTimeCode, _identity.PanelUuid, PanelDisplayName, deadline, ct));

        switch (response.ErrorCode)
        {
            case ErrorCode.ErrorNone:
                break;
            case ErrorCode.ErrorInvalidOneTimeCode:
                throw new DaemonException(DaemonFailure.InvalidOneTimeCode,
                    $"Daemon at {Address(node)} rejected the pairing code as wrong, expired or already used.");
            case ErrorCode.ErrorAlreadyRegistered:
                throw new DaemonException(DaemonFailure.AlreadyRegistered,
                    $"Daemon at {Address(node)} says this panel is already registered.");
            default:
                throw new DaemonException(DaemonFailure.Unexpected,
                    $"Daemon at {Address(node)} answered the pairing with unknown error code {response.ErrorCode}.");
        }

        if (string.IsNullOrWhiteSpace(response.Token) || !Guid.TryParse(response.DaemonUuid, out var daemonUuid))
        {
            throw new DaemonException(DaemonFailure.Unexpected,
                $"Daemon at {Address(node)} accepted the pairing but returned no usable token or identity.");
        }

        return new DaemonPairing(daemonUuid, response.Token, tls?.SeenKey);
    }

    public async Task<DaemonHandshake> HandshakeAsync(Node node, CancellationToken cancellationToken = default)
    {
        var token = RequireToken(node);
        var tls = await PolicyAsync(node, keyCheck: null);
        var response = await CallAsync(node, tls, retry: true, cancellationToken, (client, deadline, ct) =>
            client.HandshakeAsync(_identity.PanelUuid, token, deadline, ct));

        if (response.ErrorCode != ErrorCode.ErrorNone || !Guid.TryParse(response.DaemonUuid, out var daemonUuid))
        {
            throw new DaemonException(DaemonFailure.Unexpected,
                $"Daemon at {Address(node)} answered the handshake without a usable identity.");
        }

        EnsureSameDaemon(node, daemonUuid);

        var protocolVersion = DaemonText.Version(response.ProtocolVersion);
        return new DaemonHandshake(
            daemonUuid,
            DaemonText.Version(response.DaemonVersion),
            protocolVersion,
            DaemonProtocol.Evaluate(protocolVersion),
            tls?.SeenKey,
            tls?.Trust);
    }

    public async Task<DaemonHealth> GetHealthAsync(Node node, CancellationToken cancellationToken = default)
    {
        var token = RequireToken(node);
        var tls = await PolicyAsync(node, keyCheck: null);
        var response = await CallAsync(node, tls, retry: true, cancellationToken, (client, deadline, ct) =>
            client.GetDetailedHealthAsync(_identity.PanelUuid, token, deadline, ct));

        if (Guid.TryParse(response.DaemonUuid, out var daemonUuid))
        {
            EnsureSameDaemon(node, daemonUuid);
        }

        return new DaemonHealth(
            response.CpuUsagePercent,
            response.RamUsedBytes,
            response.RamTotalBytes,
            response.RunningProcesses,
            TimeSpan.FromSeconds(response.PublicHealthCheck?.Uptime ?? 0));
    }

    /// <summary>
    /// Runs one call against the node's daemon with a deadline, retrying transient failures when
    /// <paramref name="retry"/> allows it, and translates anything that still fails.
    /// </summary>
    private async Task<T> CallAsync<T>(
        Node node,
        DaemonTlsPolicy? tls,
        bool retry,
        CancellationToken cancellationToken,
        Func<IDaemonGrpcClient, DateTime, CancellationToken, Task<T>> call)
    {
        var address = Address(node);
        var attempts = retry ? 1 + Math.Max(0, _config.RetryCount) : 1;

        for (var attempt = 1; ; attempt++)
        {
            RpcException? failure = null;

            await using (var client = CreateClient(address, tls))
            {
                try
                {
                    var deadline = DateTime.UtcNow.AddSeconds(_config.RequestTimeoutSeconds);
                    return await call(client, deadline, cancellationToken);
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("The call to the daemon was cancelled.", ex, cancellationToken);
                }
                catch (RpcException ex)
                {
                    failure = ex;
                }
            }

            // The panel does not connect to this address, so nothing was sent; neither does another try.
            if (RefusedAddress(failure) is { } refused)
            {
                throw new DaemonException(refused.Failure, refused.Message, failure);
            }

            // A refused key is not transient: trying again would only meet the same key.
            if (tls?.Trust == DaemonKeyTrust.Refused)
            {
                throw KeyRefused(node, tls, address, failure);
            }

            // Nor is a daemon that cannot do TLS 1.3, which would otherwise surface as an unexplained internal error.
            if (tls != null && IsTlsFailure(failure))
            {
                throw new DaemonException(DaemonFailure.Unreachable,
                    $"Could not set up a TLS 1.3 connection with the daemon at {address}: {DaemonText.Detail(failure.Status.Detail)} The daemon may " +
                    "have TLS switched off, be a version without TLS, or not be a Hedgehog daemon at all.", failure);
            }

            if (attempt >= attempts || !IsTransient(failure.StatusCode))
            {
                throw Translate(failure, address);
            }

            Logger.Debug("Daemon at {Address} failed with {Status} on attempt {Attempt} of {Attempts}; retrying.",
                address, failure.StatusCode, attempt, attempts);
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, _config.RetryDelayMilliseconds) * attempt), cancellationToken);
        }
    }

    /// <summary>
    /// How to judge the daemon's key on this call, or null without TLS. With a key check the call
    /// belongs to a pairing, and the key has to match the check; otherwise the pinned key decides,
    /// a node paired before TLS trusts its first key, and a trusted authority may vouch for a new one.
    /// </summary>
    private async Task<DaemonTlsPolicy?> PolicyAsync(Node node, PairingKeyCheck? keyCheck)
    {
        if (!_config.UseTls) return null;

        var pairing = keyCheck != null;
        return new DaemonTlsPolicy
        {
            PinnedKey = pairing ? null : node.DaemonKeyPin,
            KeyCheck = keyCheck,
            TrustOnFirstUse = !pairing && node.IsPaired && node.DaemonKeyPin == null,
            Authorities = _authorities == null ? [] : await _authorities.CertificatesAsync(),
            Host = node.IpAddress,
            AcceptAnyKey = _config.AllowInsecureConnections
        };
    }

    private static DaemonException KeyRefused(Node node, DaemonTlsPolicy tls, string address, RpcException failure)
    {
        var seen = tls.SeenKey == null ? "a key" : $"the key {DaemonKeys.Fingerprint(tls.SeenKey)}";
        if (tls.KeyCheck != null)
        {
            return new DaemonException(DaemonFailure.KeyCheckMismatch,
                $"The daemon at {address} presented {seen}, which does not match the end of the pairing code ({tls.KeyCheck.Check}). " +
                "Check that the whole code was typed correctly. If it was, someone between the panel and the daemon may be " +
                "posing as the daemon; the code was not sent.", failure);
        }

        var pinned = tls.PinnedKey == null ? "no key" : DaemonKeys.Fingerprint(tls.PinnedKey);
        return new DaemonException(DaemonFailure.KeyMismatch,
            $"The daemon at {address} presented {seen}, but {pinned} is trusted for node '{node.Name}'. If the daemon's " +
            "certificate was replaced, compare the new fingerprint with the one the daemon prints and trust the new key; " +
            "otherwise someone may be posing as the daemon.", failure);
    }

    private IDaemonGrpcClient CreateClient(string address, DaemonTlsPolicy? tls)
    {
        try
        {
            return _clientFactory.CreateClient(address, tls);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or InvalidOperationException)
        {
            throw new DaemonException(DaemonFailure.InvalidAddress, $"'{address}' is not a usable daemon address.", ex);
        }
    }

    /// <summary>Why the address was refused, when that is what the call failed on.</summary>
    private static DaemonException? RefusedAddress(RpcException ex)
    {
        for (var e = ex.Status.DebugException; e != null; e = e.InnerException)
        {
            if (e is DaemonException { Failure: DaemonFailure.InvalidAddress } refused) return refused;
        }

        return null;
    }

    /// <summary>Whether the call failed while setting up TLS, before any request was sent.</summary>
    private static bool IsTlsFailure(RpcException ex)
    {
        for (var e = ex.Status.DebugException; e != null; e = e.InnerException)
        {
            if (e is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                return true;
        }

        return false;
    }

    private static bool IsTransient(StatusCode status) =>
        status is StatusCode.Unavailable or StatusCode.DeadlineExceeded;

    private static DaemonException Translate(RpcException ex, string address)
    {
        var (failure, what) = ex.StatusCode switch
        {
            StatusCode.Unavailable => (DaemonFailure.Unreachable, "could not be reached"),
            StatusCode.DeadlineExceeded => (DaemonFailure.Timeout, "did not answer in time"),
            StatusCode.Unauthenticated => (DaemonFailure.Unauthenticated, "rejected this panel's credentials"),
            StatusCode.PermissionDenied => (DaemonFailure.PermissionDenied, "does not allow this operation"),
            StatusCode.Unimplemented => (DaemonFailure.NotSupported, "does not support this operation"),
            StatusCode.InvalidArgument => (DaemonFailure.InvalidRequest, "rejected the request as invalid"),
            _ => (DaemonFailure.Unexpected, $"failed with status {ex.StatusCode}")
        };

        return new DaemonException(failure, $"Daemon at {address} {what}: {DaemonText.Detail(ex.Status.Detail)}", ex);
    }

    private static string RequireToken(Node node)
    {
        if (string.IsNullOrWhiteSpace(node.DaemonToken))
        {
            throw new DaemonException(DaemonFailure.NotPaired, $"Node '{node.Name}' is not paired with its daemon yet.");
        }

        return node.DaemonToken;
    }

    private static void EnsureSameDaemon(Node node, Guid answered)
    {
        if (node.DaemonUuid is { } expected && expected != answered)
        {
            throw new DaemonException(DaemonFailure.IdentityMismatch,
                $"Node '{node.Name}' was paired with daemon {expected}, but daemon {answered} answered at {node.IpAddress}:{node.Port}.");
        }
    }
}
