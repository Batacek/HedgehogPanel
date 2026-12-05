using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Cross-cutting security tests: response headers, cookie-only sessions, the Host header
/// check, CORS and what error responses may reveal.
/// </summary>
[Collection("IntegrationTests")]
public class SecurityTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public SecurityTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task Response_IncludesContentSecurityPolicyHeader()
    {
        var client = EndpointTestSupport.NewClient(_factory);

        var response = await client.GetAsync("/html/login.html");

        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        var csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("style-src 'self';", csp);
        Assert.DoesNotContain("'unsafe-inline'", csp);
        Assert.DoesNotContain("data:", csp);
    }

    [Fact]
    public async Task Response_IncludesHardeningHeaders()
    {
        var client = EndpointTestSupport.NewClient(_factory);

        var response = await client.GetAsync("/html/login.html");

        Assert.True(response.Headers.Contains("X-Content-Type-Options"));
        Assert.True(response.Headers.Contains("X-Frame-Options"));
    }

    [Fact]
    public async Task Login_ResponseBodyCarriesNoToken()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "no_token_user");
        var client = EndpointTestSupport.NewClient(_factory);

        var login = await client.PostAsJsonAsync("/api/login",
            new { username = user.Username, password = EndpointTestSupport.Password });

        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("success").GetBoolean());
        Assert.False(body.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task BearerHeader_DoesNotAuthenticate()
    {
        var client = EndpointTestSupport.NewClient(_factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "anything");

        var response = await client.GetAsync("/api/me");

        Assert.True(
            response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.Unauthorized,
            $"Expected redirect or 401 but got {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Request_ForAnUnknownHost_IsRefused()
    {
        var client = EndpointTestSupport.NewClient(_factory);
        var request = new HttpRequestMessage(HttpMethod.Get, "/html/login.html");
        request.Headers.Host = "panel.attacker.example";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Request_ForLocalhost_IsServed()
    {
        var client = EndpointTestSupport.NewClient(_factory);
        var request = new HttpRequestMessage(HttpMethod.Get, "/html/login.html");
        request.Headers.Host = "localhost";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CrossOriginRequest_GetsNoCorsHeaders()
    {
        var client = EndpointTestSupport.NewClient(_factory);
        var request = new HttpRequestMessage(HttpMethod.Get, "/html/login.html");
        request.Headers.Add("Origin", "https://attacker.example");

        var response = await client.SendAsync(request);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task CreateNode_WithDuplicateName_ExplainsTheConflict()
    {
        await _db.CleanDatabaseAsync();
        var client = await AdminClientAsync("err_dup");
        await client.PostAsJsonAsync("/api/nodes",
            new { name = "Node-Err-Dup", ipAddress = "10.0.0.40", port = 50051, description = (string?)null });

        var duplicate = await client.PostAsJsonAsync("/api/nodes",
            new { name = "Node-Err-Dup", ipAddress = "10.0.0.41", port = 50051, description = (string?)null });

        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        var error = (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        Assert.Contains("already exists", error);
    }

    [Fact]
    public async Task CreateNode_WithMissingFields_SaysWhatIsMissing()
    {
        await _db.CleanDatabaseAsync();
        var client = await AdminClientAsync("err_missing");

        var response = await client.PostAsJsonAsync("/api/nodes",
            new { name = (string?)null, ipAddress = (string?)null, port = 50051, description = (string?)null });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        // A message written for people, not the text of an exception ("Value cannot be null. (Parameter 'name')").
        Assert.Equal("Node name is required.", error);
    }

    private async Task<HttpClient> AdminClientAsync(string prefix)
    {
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return client;
    }
}
