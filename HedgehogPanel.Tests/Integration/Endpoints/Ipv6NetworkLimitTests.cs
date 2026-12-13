using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Connections from a chosen address, set ahead of the whole pipeline.</summary>
internal sealed class RemoteAddressFromTestHeader : IStartupFilter
{
    public const string Header = "X-Test-Remote-Address";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((ctx, nextMiddleware) =>
        {
            var remote = ctx.Request.Headers[Header].ToString();
            if (remote.Length > 0) ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
            return nextMiddleware();
        });
        next(app);
    };
}

/// <summary>The application as configured by default, with chosen client addresses.</summary>
public class SeparateIpv6AddressesFactory : HedgehogWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddTransient<IStartupFilter, RemoteAddressFromTestHeader>());
    }
}

/// <summary>The application with IPv6 networks grouped into one client, with chosen client addresses.</summary>
public class GroupedIpv6NetworksFactory : SeparateIpv6AddressesFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            // The configuration comes from the environment, which every test application shares.
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            config.Security.RateLimit.GroupIpv6Networks = true;
        });
    }
}

internal static class Ipv6Requests
{
    // The sign-in limit allows ten attempts per client in five minutes.
    public const int LoginLimit = 10;

    public static async Task<HttpStatusCode> SignInAsync(HttpClient client, string from, string username = "nobody_here")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = JsonContent.Create(new { username, password = "wrong-password" })
        };
        request.Headers.Add(RemoteAddressFromTestHeader.Header, from);
        return (await client.SendAsync(request)).StatusCode;
    }
}

/// <summary>With IPv6 networks grouped, a client cannot dodge the limits by changing address.</summary>
[Collection("IntegrationTests")]
public class GroupedIpv6NetworkLimitTests : IClassFixture<GroupedIpv6NetworksFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly GroupedIpv6NetworksFactory _factory;

    public GroupedIpv6NetworkLimitTests(PostgreSqlFixture db, GroupedIpv6NetworksFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task NewAddressesInTheSameNetwork_ShareTheSignInLimit_OtherNetworksDoNot()
    {
        await _db.CleanDatabaseAsync();
        var client = EndpointTestSupport.NewClient(_factory);
        for (var i = 1; i <= Ipv6Requests.LoginLimit; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, $"2001:db8:aa:1::{i:x}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "2001:db8:aa:1:ffff:ffff:ffff:ffff"));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "2001:db8:aa:2::1"));
    }

    [Fact]
    public async Task FailedSignInsFromOneNetwork_LockTheAccountForThatNetwork()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "v6_locked");
        var client = EndpointTestSupport.NewClient(_factory);

        // Five failed attempts lock an account for one client; each from another address.
        for (var i = 1; i <= 4; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await Ipv6Requests.SignInAsync(client, $"2001:db8:bb:1::{i}", user.Username));
        Assert.Equal(HttpStatusCode.Locked, await Ipv6Requests.SignInAsync(client, "2001:db8:bb:1::5", user.Username));

        Assert.Equal(HttpStatusCode.Locked, await Ipv6Requests.SignInAsync(client, "2001:db8:bb:1::99", user.Username));
        // Another network is another client.
        Assert.Equal(HttpStatusCode.Unauthorized, await Ipv6Requests.SignInAsync(client, "2001:db8:bb:2::1", user.Username));
    }

    [Fact]
    public async Task AnIPv4AddressWrittenAsIPv6_IsTheSameClient()
    {
        await _db.CleanDatabaseAsync();
        var client = EndpointTestSupport.NewClient(_factory);
        for (var i = 0; i < Ipv6Requests.LoginLimit; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "198.51.100.70"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "::ffff:198.51.100.70"));
    }
}

/// <summary>By default, as before, each IPv6 address is a client of its own.</summary>
[Collection("IntegrationTests")]
public class SeparateIpv6AddressLimitTests : IClassFixture<SeparateIpv6AddressesFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly SeparateIpv6AddressesFactory _factory;

    public SeparateIpv6AddressLimitTests(PostgreSqlFixture db, SeparateIpv6AddressesFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task EachAddress_HasItsOwnSignInLimit()
    {
        await _db.CleanDatabaseAsync();
        var client = EndpointTestSupport.NewClient(_factory);
        for (var i = 1; i <= Ipv6Requests.LoginLimit; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "2001:db8:cc:1::1"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "2001:db8:cc:1::1"));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await Ipv6Requests.SignInAsync(client, "2001:db8:cc:1::2"));
    }

    [Fact]
    public async Task FailedSignInsFromChangingAddresses_DoNotLockTheAccountForOneClient()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "v6_separate");
        var client = EndpointTestSupport.NewClient(_factory);

        // What grouping prevents: below the lockout for the whole account, each address is new.
        for (var i = 1; i <= 6; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await Ipv6Requests.SignInAsync(client, $"2001:db8:dd:1::{i}", user.Username));
    }
}
