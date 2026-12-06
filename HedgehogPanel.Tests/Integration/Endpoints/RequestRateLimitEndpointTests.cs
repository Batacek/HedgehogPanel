using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The application with a low general request limit, to see which requests count against it.</summary>
public class LowRequestLimitWebApplicationFactory : HedgehogWebApplicationFactory
{
    public const int GeneralLimit = 5;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            // The configuration comes from the environment, which every test application shares.
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            config.Security.RateLimit.RequestsPerMinute = GeneralLimit;
            config.Security.RateLimit.StaticFilesPerMinute = 1_000;
        });
    }
}

/// <summary>
/// The request limit in the running application. Every request from the test client shares one
/// address, so the steps build on each other and stay in one test.
/// </summary>
[Collection("IntegrationTests")]
public class RequestRateLimitEndpointTests : IClassFixture<LowRequestLimitWebApplicationFactory>
{
    private readonly LowRequestLimitWebApplicationFactory _factory;

    public RequestRateLimitEndpointTests(LowRequestLimitWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PageAssets_DoNotUseUpTheLimit_ButEverythingElseDoes()
    {
        var client = EndpointTestSupport.NewClient(_factory);

        // Far more asset requests than the general limit, as a few page loads make.
        for (var i = 0; i < 30; i++)
        {
            var asset = await client.GetAsync("/html/css/app.css");
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        }

        // A path that names no file counts against the general limit, like any other request.
        for (var i = 0; i < LowRequestLimitWebApplicationFactory.GeneralLimit; i++)
        {
            var missing = await client.GetAsync($"/html/css/missing-{i}.css");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, missing.StatusCode);
        }

        var api = await client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.TooManyRequests, api.StatusCode);

        // The assets still load while the general limit is used up.
        var stillLoads = await client.GetAsync("/html/css/app.css");
        Assert.Equal(HttpStatusCode.OK, stillLoads.StatusCode);
    }
}
