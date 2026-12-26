using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The first-run setup of a production panel, through its pages and API.</summary>
[Collection("IntegrationTests")]
public class FirstRunSetupEndpointTests : IClassFixture<ProductionModeWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly ProductionModeWebApplicationFactory _factory;

    public FirstRunSetupEndpointTests(PostgreSqlFixture db, ProductionModeWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task LoginPage_WhileTheSetupIsOpen_SendsPeopleToTheSetup()
    {
        await OpenSetupAsync();

        var response = await NewClient().GetAsync("/html/login.html");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/html/setup.html", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task SetupPage_WhileOpen_IsServedWithItsScriptAllowed()
    {
        await OpenSetupAsync();

        var response = await NewClient().GetAsync("/html/setup.html");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<script nonce=\"", await response.Content.ReadAsStringAsync());
        // Like the sign-in page, it is open to anyone but nothing for a search engine.
        Assert.Equal("noindex, nofollow", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));
    }

    [Fact]
    public async Task SetupPage_OnceSetUp_SendsPeopleToSignIn()
    {
        await _db.CleanDatabaseAsync();
        _factory.Setup.NotRequired();

        var response = await NewClient().GetAsync("/html/setup.html");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/html/login.html", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Status_WhileOpen_ReportsTheModeAndTheWindow()
    {
        await OpenSetupAsync();

        var status = await NewClient().GetFromJsonAsync<JsonElement>("/api/setup/status");

        Assert.Equal("Production", status.GetProperty("mode").GetString());
        Assert.True(status.GetProperty("required").GetBoolean());
        Assert.False(status.GetProperty("codeRequired").GetBoolean());
        Assert.Equal(600, status.GetProperty("openSecondsLeft").GetInt32());
    }

    [Fact]
    public async Task Status_TellsTheShortestPassword_WhileTheSetupIsOpen_AndNotAfterwards()
    {
        await OpenSetupAsync();
        var open = await NewClient().GetFromJsonAsync<JsonElement>("/api/setup/status");
        // The page goes on with this answer, so it has to say it too.
        var started = await NewClient().PostAsJsonAsync("/api/setup/start", new { code = (string?)null });

        _factory.Setup.NotRequired();
        var closed = await NewClient().GetFromJsonAsync<JsonElement>("/api/setup/status");

        Assert.Equal(12, open.GetProperty("passwordMinLength").GetInt32());
        Assert.Equal(12, (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("passwordMinLength").GetInt32());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("passwordMinLength").ValueKind);
    }

    [Fact]
    public async Task Start_WithinTheWindow_ReservesTheSetupForThatBrowser()
    {
        await OpenSetupAsync();
        var first = NewClient();

        var started = await first.PostAsJsonAsync("/api/setup/start", new { code = (string?)null });
        var other = await NewClient().PostAsJsonAsync("/api/setup/start", new { code = (string?)null });

        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.True((await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("yours").GetBoolean());
        Assert.Contains(started.Headers.GetValues("Set-Cookie"), c => c.StartsWith("HedgehogSetup=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
    }

    [Fact]
    public async Task Start_AfterTheWindow_NeedsTheCode()
    {
        await OpenSetupAsync();
        _factory.Time.Advance(TimeSpan.FromMinutes(11));
        var client = NewClient();

        var withoutCode = await client.PostAsJsonAsync("/api/setup/start", new { code = (string?)null });
        var withCode = await client.PostAsJsonAsync("/api/setup/start", new { code = _factory.Setup.DisplayCode });

        Assert.Equal(HttpStatusCode.BadRequest, withoutCode.StatusCode);
        Assert.True((await withoutCode.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codeRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, withCode.StatusCode);
    }

    [Fact]
    public async Task Complete_WithoutStartingTheSetup_IsRefused()
    {
        await OpenSetupAsync();

        var response = await NewClient().PostAsJsonAsync("/api/setup/complete",
            new { username = "sneaky", email = "sneaky@hedgehog.batacek.eu", password = "Sneaky_Password_1" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True(_factory.Setup.IsRequired);
    }

    [Fact]
    public async Task Complete_WithAWeakPassword_IsRefusedAndTheSetupStaysOpen()
    {
        await OpenSetupAsync();
        var client = await StartedClientAsync();

        var response = await client.PostAsJsonAsync("/api/setup/complete",
            new { username = "first_admin", email = "first@hedgehog.batacek.eu", password = "short" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(_factory.Setup.IsRequired);
    }

    [Fact]
    public async Task Complete_WithABadEmail_IsRefusedAndStoresNothing()
    {
        await OpenSetupAsync();
        var client = await StartedClientAsync();

        foreach (var email in new[]
                 {
                     "no address", "First <first@hedgehog.batacek.eu>",
                     "first@hedgehog.batacek.eu\r\nBcc: other@hedgehog.batacek.eu", new string('f', 255) + "@hedgehog.batacek.eu"
                 })
        {
            var response = await client.PostAsJsonAsync("/api/setup/complete",
                new { username = "first_admin", email, password = "First_Admin_Password_1" });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.StartsWith("E-mail", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }

        Assert.True(_factory.Setup.IsRequired);
        await using var connection = new NpgsqlConnection(_db.ConnectionString);
        await connection.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT (SELECT count(*) FROM users) + (SELECT count(*) FROM groups)", connection);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Complete_CreatesAnAdministratorWhoCanSignIn_AndClosesTheSetup()
    {
        await OpenSetupAsync();
        var client = await StartedClientAsync();

        var completed = await client.PostAsJsonAsync("/api/setup/complete",
            new { username = "first_admin", email = "first@hedgehog.batacek.eu", password = "First_Admin_Password_1" });

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.False(_factory.Setup.IsRequired);

        var signedIn = NewClient();
        var login = await signedIn.PostAsJsonAsync("/api/login", new { username = "first_admin", password = "First_Admin_Password_1" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var me = await signedIn.GetFromJsonAsync<JsonElement>("/api/me");
        Assert.True(me.GetProperty("isAdmin").GetBoolean());
        Assert.Equal("Production", me.GetProperty("mode").GetString());

        // The setup is closed for good.
        var again = await NewClient().PostAsJsonAsync("/api/setup/start", new { code = (string?)null });
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await NewClient().GetAsync("/html/login.html")).StatusCode);
    }

    private async Task OpenSetupAsync()
    {
        await _db.CleanDatabaseAsync();
        _factory.Setup.Begin();
    }

    private async Task<HttpClient> StartedClientAsync()
    {
        var client = NewClient();
        var started = await client.PostAsJsonAsync("/api/setup/start", new { code = (string?)null });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        return client;
    }

    private HttpClient NewClient() => EndpointTestSupport.NewClient(_factory);
}
