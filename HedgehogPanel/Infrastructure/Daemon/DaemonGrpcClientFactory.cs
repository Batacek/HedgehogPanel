using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Net.Client;
using Hedgehog.V1;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;

namespace HedgehogPanel.Infrastructure.Daemon;

/// <summary>
/// Creates the connections to daemons. Every connection goes through <see cref="ConnectAsync"/>,
/// which connects only to addresses the <see cref="DaemonAddressPolicy"/> allows.
/// </summary>
public class DaemonGrpcClientFactory : IDaemonGrpcClientFactory
{
    private readonly DaemonAddressPolicy _addresses;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    /// <param name="addresses">Which addresses may be connected to.</param>
    /// <param name="resolve">Looks up a host name; the system's resolver when null.</param>
    public DaemonGrpcClientFactory(DaemonAddressPolicy addresses, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _addresses = addresses;
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
    }

    public IDaemonGrpcClient CreateClient(string daemonAddress, DaemonTlsPolicy? tls = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync,
            // A proxy, which the environment can name, would make the connection itself and so get
            // around the check of the address. A redirect would lead to a host nobody entered.
            UseProxy = false,
            AllowAutoRedirect = false
        };
        if (daemonAddress.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var policy = tls ?? throw new ArgumentNullException(nameof(tls), "An https daemon address needs a TLS policy.");
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                // The daemon offers only TLS 1.3. Which key exchange is used is up to the TLS
                // library: OpenSSL 3.5 or newer offers the post-quantum X25519MLKEM768 first.
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = policy.Validate
            };
        }

        var channel = GrpcChannel.ForAddress(daemonAddress, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true
        });
        var client = new DaemonService.DaemonServiceClient(channel);
        return new DaemonGrpcClient(client, channel);
    }

    /// <summary>
    /// Connects to the host's allowed addresses, one after another until one answers. The name is
    /// looked up once and only the addresses judged here are connected to, so a name that resolves
    /// differently a moment later gets nowhere.
    /// </summary>
    /// <exception cref="DaemonException">None of the host's addresses is allowed; nothing was connected to.</exception>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var isAddress = IPAddress.TryParse(host, out var given);
        var found = isAddress ? [given!] : await _resolve(host, cancellationToken);

        var refusals = found.Select(_addresses.Refusal).ToArray();
        if (found.Length > 0 && refusals.All(r => r != null))
        {
            throw new DaemonException(DaemonFailure.InvalidAddress, isAddress
                ? _addresses.Check(host)!
                : $"The host name {host} is not allowed, because of what it resolves to: {string.Join("; ", refusals.Distinct())}.");
        }

        SocketException? failure = null;
        foreach (var address in found.Where((_, i) => refusals[i] == null))
        {
            try
            {
                return await DialAsync(address, context.DnsEndPoint.Port, cancellationToken);
            }
            catch (SocketException ex)
            {
                // Also an IPv6 address on a machine without IPv6: the next address may work.
                failure = ex;
            }
        }

        throw failure ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task<Stream> DialAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        // An IPv6 socket does not reach an IPv4 address written as IPv6.
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
