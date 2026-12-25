using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.API.Nodes;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The application with a general request limit too high to be met, so only the limit for nodes is.</summary>
public class HighRequestLimitWebApplicationFactory : HedgehogWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            // The configuration comes from the environment, which every test application shares.
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            config.Security.RateLimit.RequestsPerMinute = 10_000;
        });
    }
}

/// <summary>The limit on changing nodes and on making the panel contact daemons.</summary>
[Collection("IntegrationTests")]
public class NodeRateLimitTests : IClassFixture<HighRequestLimitWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly HighRequestLimitWebApplicationFactory _factory;

    public NodeRateLimitTests(PostgreSqlFixture db, HighRequestLimitWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public void EveryNodeEndpoint_HasTheLimit_ExceptTheList()
    {
        var limited = _factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/nodes", StringComparison.Ordinal))
            .ToLookup(e => e.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName, Describe);

        Assert.Equal(["GET /api/nodes"], limited[null]);
        Assert.Equal(
            [
                "DELETE /api/nodes/{id}", "GET /api/nodes/{id}/health", "POST /api/nodes", "POST /api/nodes/{id}/ping",
                "POST /api/nodes/{id}/register", "POST /api/nodes/{id}/trust-key", "PUT /api/nodes/{id}"
            ],
            limited[NodeEndpoints.RateLimitPolicy].Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheLimit_IsSharedByTheEndpoints_AndLeavesTheListAlone()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "node_limit");
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        var none = $"/api/nodes/{Guid.NewGuid()}";
        var body = new { name = "Node", ipAddress = "169.254.169.254", port = 50051, code = "ABCD-EFGH", fingerprint = "x" };
        Func<Task<HttpResponseMessage>>[] calls =
        [
            () => client.PostAsJsonAsync("/api/nodes", body),
            () => client.PutAsJsonAsync(none, body),
            () => client.DeleteAsync(none),
            () => client.PostAsJsonAsync($"{none}/register", body),
            () => client.PostAsync($"{none}/ping", null),
            () => client.PostAsJsonAsync($"{none}/trust-key", body),
            () => client.GetAsync($"{none}/health")
        ];

        // Every node the page can list, pinged once, and then some.
        for (var i = 0; i < 120; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await calls[i % calls.Length]()).StatusCode);
        }

        foreach (var call in calls)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, (await call()).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me")).StatusCode);
    }

    private static string Describe(RouteEndpoint endpoint) =>
        $"{endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {endpoint.RoutePattern.RawText}";
}
