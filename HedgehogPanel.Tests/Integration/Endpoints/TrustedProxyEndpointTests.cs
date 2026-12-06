using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Behind a trusted proxy, the panel tells clients apart by their own addresses, not the
/// proxy's: forwarded headers have to run before the rate limits, lockout and audit log.
/// Otherwise every client would share the proxy's login limit.
/// </summary>
[Collection("IntegrationTests")]
public class TrustedProxyEndpointTests : IClassFixture<TrustedProxyEndpointTests.Factory>
{
    private const string Proxy = "10.0.0.1";
    private const string RemoteHeader = "X-Test-Remote-Address";

    private readonly PostgreSqlFixture _db;
    private readonly Factory _factory;

    public TrustedProxyEndpointTests(PostgreSqlFixture db, Factory factory)
    {
        _db = db;
        _factory = factory;
    }

    // The login limit allows ten attempts per address in five minutes.
    private const int LoginLimit = 10;

    [Fact]
    public async Task ClientsBehindTheTrustedProxy_EachGetTheirOwnLoginLimit()
    {
        await _db.CleanDatabaseAsync();
        for (var i = 0; i < LoginLimit; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await LoginAsync(remote: Proxy, forwardedFor: "203.0.113.5"));
        }

        var sameClient = await LoginAsync(remote: Proxy, forwardedFor: "203.0.113.5");
        var otherClient = await LoginAsync(remote: Proxy, forwardedFor: "203.0.113.6");

        Assert.Equal(HttpStatusCode.TooManyRequests, sameClient);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, otherClient);
    }

    [Fact]
    public async Task AnUntrustedSender_CannotDodgeTheLimitWithForwardedHeaders()
    {
        await _db.CleanDatabaseAsync();
        for (var i = 0; i < LoginLimit; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await LoginAsync(remote: "10.0.0.9", forwardedFor: $"198.51.100.{i + 1}"));
        }

        var anotherClaim = await LoginAsync(remote: "10.0.0.9", forwardedFor: "198.51.100.99");

        Assert.Equal(HttpStatusCode.TooManyRequests, anotherClaim);
    }

    private async Task<HttpStatusCode> LoginAsync(string remote, string forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = JsonContent.Create(new { username = "nobody_here", password = "wrong-password" })
        };
        request.Headers.Add(RemoteHeader, remote);
        request.Headers.Add("X-Forwarded-For", forwardedFor);

        return (await EndpointTestSupport.NewClient(_factory).SendAsync(request)).StatusCode;
    }

    /// <summary>The application with <see cref="Proxy"/> trusted and connections from a chosen address.</summary>
    public class Factory : HedgehogWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<ForwardedHeadersOptions>(options =>
                {
                    options.KnownIPNetworks.Clear();
                    options.KnownProxies.Clear();
                    options.KnownProxies.Add(IPAddress.Parse(Proxy));
                });
                services.AddTransient<IStartupFilter, RemoteAddressFromHeader>();
            });
        }
    }

    /// <summary>Stands in for the network, ahead of the whole pipeline: the address the connection came from.</summary>
    private sealed class RemoteAddressFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                var remote = ctx.Request.Headers[RemoteHeader].ToString();
                if (remote.Length > 0) ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
                return nextMiddleware();
            });
            next(app);
        };
    }
}
