using System;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>A list of addresses for daemons that cannot be read stops the panel instead of being ignored.</summary>
[Collection("IntegrationTests")]
public class InvalidNetworksStartupTests
{
    private sealed class Factory(string setting, string value) : HedgehogWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Reaches the application as a command-line argument.
            builder.UseSetting(setting, value);
        }
    }

    [Theory]
    [InlineData("Daemon:AllowedNetworks", "10.0.0.0/33")]
    [InlineData("Daemon:DeniedNetworks", "10.0.0.0/8;nonsense")]
    [InlineData("Daemon:AllowedNetworks:0", "10.0.0.0/8")]
    public void AnInvalidList_StopsStartup(string setting, string value)
    {
        using var factory = new Factory(setting, value);

        var ex = Assert.Throws<InvalidOperationException>(() => factory.Services);

        Assert.Contains(string.Join('.', setting.Split(':')[..2]), ex.Message);
    }
}
