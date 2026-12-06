namespace HedgehogPanel.Infrastructure.Daemon;

public interface IDaemonGrpcClientFactory
{
    /// <summary>
    /// A client for the daemon at <paramref name="daemonAddress"/>. For an <c>https</c> address,
    /// <paramref name="tls"/> decides whether the daemon's key is trusted.
    /// </summary>
    IDaemonGrpcClient CreateClient(string daemonAddress, DaemonTlsPolicy? tls = null);
}
