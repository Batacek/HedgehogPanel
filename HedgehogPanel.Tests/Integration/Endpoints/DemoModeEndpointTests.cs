using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>A panel started for development runs as a demo, without a setup.</summary>
[Collection("IntegrationTests")]
public class DemoModeEndpointTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public DemoModeEndpointTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task Status_ReportsADemoWithoutASetup()
    {
        var status = await EndpointTestSupport.NewClient(_factory).GetFromJsonAsync<JsonElement>("/api/setup/status");

        Assert.Equal("Demo", status.GetProperty("mode").GetString());
        Assert.False(status.GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task LoginPage_IsServed()
    {
        var response = await EndpointTestSupport.NewClient(_factory).GetAsync("/html/login.html");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Start_IsNotAvailable()
    {
        var response = await EndpointTestSupport.NewClient(_factory).PostAsJsonAsync("/api/setup/start", new { code = (string?)null });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Me_TellsTheAppItIsADemo()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "demo_me");
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, user.Username);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/me");

        Assert.Equal(PanelMode.Demo.ToString(), me.GetProperty("mode").GetString());
    }
}
