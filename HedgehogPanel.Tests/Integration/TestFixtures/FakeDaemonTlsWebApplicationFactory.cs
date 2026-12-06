using System.Linq;
using HedgehogPanel.Infrastructure.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// <see cref="FakeDaemonWebApplicationFactory"/> with TLS to daemons switched on, as in
/// production: pairing takes the whole code and nodes have keys to trust.
/// </summary>
public class FakeDaemonTlsWebApplicationFactory : FakeDaemonWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            // The configuration is read from the environment, which every test application shares.
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            config.Daemon.UseTls = true;
        });
    }
}
