using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using Grpc.Net.Client;
using Hedgehog.V1;

namespace HedgehogPanel.Infrastructure.Daemon;

public class DaemonGrpcClientFactory : IDaemonGrpcClientFactory
{
    public IDaemonGrpcClient CreateClient(string daemonAddress, DaemonTlsPolicy? tls = null)
    {
        var handler = new SocketsHttpHandler();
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
}
