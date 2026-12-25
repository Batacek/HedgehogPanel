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

namespace HedgehogPanel.Tests.Unit.Web;

/// <summary>
/// HSTS together with the security headers and an exception handler, on a minimal pipeline in the
/// same order as the panel's: the test applications run in Development, where there is no HSTS.
/// </summary>
public class SecurityHeadersHstsTests
{
    [Theory]
    [InlineData("/", HttpStatusCode.OK)]
    [InlineData("/fail", HttpStatusCode.InternalServerError)]
    public async Task Hsts_IsSentOnceOverHttps_OnErrorsToo(string path, HttpStatusCode expected)
    {
        var response = await SendAsync("https://panel.example.com" + path);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("max-age=31536000", Assert.Single(response.Headers.GetValues("Strict-Transport-Security")));
        Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("/", HttpStatusCode.OK)]
    [InlineData("/fail", HttpStatusCode.InternalServerError)]
    public async Task Hsts_IsNotAddedToPlainHttp(string path, HttpStatusCode expected)
    {
        var response = await SendAsync("http://panel.example.com" + path);

        Assert.Equal(expected, response.StatusCode);
        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
        Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
    }

    private static async Task<HttpResponseMessage> SendAsync(string url)
    {
        var config = new HedgehogConfig();
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .ConfigureServices(services => services.AddReverseProxySupport(config, new Mock<ILoggerService>().Object))
                .Configure(app =>
                {
                    app.UseReverseProxySupport(config, isDevelopment: false);
                    app.UseSecurityHeaders();
                    app.UseExceptionHandler(error => error.Run(ctx => ctx.Response.WriteAsync("failed")));
                    app.Run(ctx => ctx.Request.Path == "/fail"
                        ? throw new InvalidOperationException("Something broke.")
                        : ctx.Response.WriteAsync("fine"));
                }))
            .StartAsync();

        return await host.GetTestClient().GetAsync(url);
    }
}
