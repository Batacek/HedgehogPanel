using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Configuration;

/// <summary>
/// Forwarded headers and HTTPS behind a reverse proxy, on a minimal pipeline that reports
/// what the panel would see as the client's address and scheme.
/// </summary>
public class ReverseProxySupportTests
{
    private const string RemoteHeader = "X-Test-Remote-Address";

    [Fact]
    public async Task TrustedProxy_PassesOnTheClientsAddressAndScheme()
    {
        var seen = await SendAsync("10.0.0.1", "10.0.0.1", forwardedFor: "203.0.113.5", forwardedProto: "https");

        Assert.Equal("203.0.113.5 https", seen);
    }

    [Fact]
    public async Task UntrustedSender_CannotClaimAnotherAddress()
    {
        var seen = await SendAsync("10.0.0.1", "10.0.0.9", forwardedFor: "203.0.113.5", forwardedProto: "https");

        Assert.Equal("10.0.0.9 http", seen);
    }

    [Fact]
    public async Task TrustedNetwork_CoversEveryAddressInIt()
    {
        var seen = await SendAsync("10.0.0.0/8", "10.1.2.3", forwardedFor: "203.0.113.5");

        Assert.Equal("203.0.113.5 http", seen);
    }

    [Fact]
    public async Task ClientSuppliedHeader_IsNotBelievedPastTheTrustedProxy()
    {
        // The client sent "X-Forwarded-For: 192.0.2.66" itself; the proxy appended the real address.
        var seen = await SendAsync("10.0.0.1", "10.0.0.1", forwardedFor: "192.0.2.66, 203.0.113.5");

        Assert.Equal("203.0.113.5 http", seen);
    }

    [Fact]
    public async Task ChainOfTrustedProxies_EndsAtTheClient()
    {
        var seen = await SendAsync("10.0.0.0/8", "10.0.0.1", forwardedFor: "198.51.100.1, 10.0.0.2");

        Assert.Equal("198.51.100.1 http", seen);
    }

    [Fact]
    public async Task WithoutTrustedProxies_OnlyLoopbackIsBelieved()
    {
        Assert.Equal("203.0.113.5 http", await SendAsync("", "127.0.0.1", forwardedFor: "203.0.113.5"));
        Assert.Equal("10.0.0.1 http", await SendAsync("", "10.0.0.1", forwardedFor: "203.0.113.5"));
    }

    [Fact]
    public async Task Hsts_IsSentOnHttpsResponses()
    {
        var response = await SendRawAsync(Config("10.0.0.1"), development: false, "10.0.0.1", forwardedProto: "https");

        Assert.True(response.Headers.TryGetValues("Strict-Transport-Security", out var values));
        Assert.Contains("max-age=31536000", string.Join(",", values));
    }

    [Fact]
    public async Task Hsts_IsNotSentOverPlainHttp()
    {
        var response = await SendRawAsync(Config("10.0.0.1"), development: false, "10.0.0.1");

        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task Hsts_IsNotSentInDevelopment()
    {
        var response = await SendRawAsync(Config("10.0.0.1"), development: true, "10.0.0.1", forwardedProto: "https");

        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task Hsts_CanBeTurnedOff()
    {
        var config = Config("10.0.0.1");
        config.Security.Https.Hsts = false;

        var response = await SendRawAsync(config, development: false, "10.0.0.1", forwardedProto: "https");

        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task RedirectToHttps_SendsPlainHttpToHttps()
    {
        var config = Config("10.0.0.1");
        config.Security.Https.RedirectToHttps = true;

        var plain = await SendRawAsync(config, development: false, "10.0.0.1");
        var secure = await SendRawAsync(config, development: false, "10.0.0.1", forwardedProto: "https");

        Assert.Equal(HttpStatusCode.PermanentRedirect, plain.StatusCode);
        Assert.Equal("https://panel.example.com/", plain.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.OK, secure.StatusCode);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/x")]
    [InlineData("example.com/8")]
    public void InvalidTrustedProxies_StopStartup(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ReverseProxyExtensions.ParseTrustedProxies(value));
        Assert.Contains("Security.TrustedProxies", ex.Message);
    }

    [Fact]
    public void TrustedProxies_AcceptAddressesAndNetworksOfBothFamilies()
    {
        var (proxies, networks) = ReverseProxyExtensions.ParseTrustedProxies(" 10.0.0.5 ; ::1, 172.16.0.0/12;fd00::/8 ");

        Assert.Equal(2, proxies.Length);
        Assert.Equal(2, networks.Length);
    }

    private static HedgehogConfig Config(string trustedProxies)
    {
        var config = new HedgehogConfig();
        config.Security.TrustedProxies = trustedProxies;
        return config;
    }

    private static async Task<string> SendAsync(string trustedProxies, string remote, string? forwardedFor = null, string? forwardedProto = null)
    {
        var response = await SendRawAsync(Config(trustedProxies), development: true, remote, forwardedFor, forwardedProto);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<HttpResponseMessage> SendRawAsync(HedgehogConfig config, bool development, string remote,
        string? forwardedFor = null, string? forwardedProto = null)
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .UseEnvironment(development ? Environments.Development : Environments.Production)
                .ConfigureServices(services => services.AddReverseProxySupport(config, new Mock<ILoggerService>().Object))
                .Configure(app =>
                {
                    // Stands in for the network: the address the connection came from.
                    app.Use((ctx, next) =>
                    {
                        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ctx.Request.Headers[RemoteHeader].ToString());
                        return next();
                    });
                    app.UseReverseProxySupport(config, development);
                    app.Run(ctx => ctx.Response.WriteAsync($"{ctx.Connection.RemoteIpAddress} {ctx.Request.Scheme}"));
                }))
            .StartAsync();

        var request = new HttpRequestMessage(HttpMethod.Get, "http://panel.example.com/");
        request.Headers.Add(RemoteHeader, remote);
        if (forwardedFor != null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        if (forwardedProto != null) request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        return await host.GetTestClient().SendAsync(request);
    }
}
