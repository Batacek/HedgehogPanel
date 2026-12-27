using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Signing in, session cookies and sending them, without a cookie jar.</summary>
internal static class Sessions
{
    public static HttpClient NewClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    /// <summary>Signs in; returns the response body and the full Set-Cookie line of the session.</summary>
    public static async Task<(JsonElement Body, string SetCookie)> SignInAsync(WebApplicationFactory<Program> factory, string username, bool? staySignedIn)
    {
        var login = await NewClient(factory).PostAsJsonAsync("/api/login",
            new { username, password = EndpointTestSupport.Password, staySignedIn });
        Assert.True(login.IsSuccessStatusCode, $"Login failed: {(int)login.StatusCode}");
        var setCookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("HedgehogAuth=", StringComparison.Ordinal));
        return (await login.Content.ReadFromJsonAsync<JsonElement>(), setCookie);
    }

    public static string CookieOf(string setCookie) => setCookie.Split(';')[0];

    /// <summary>When the browser drops the cookie; null for one that ends with the browser.</summary>
    public static DateTimeOffset? ExpiresOf(string setCookie)
    {
        var part = setCookie.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("expires=", StringComparison.OrdinalIgnoreCase));
        return part == null ? null : DateTimeOffset.Parse(part["expires=".Length..], CultureInfo.InvariantCulture);
    }

    public static async Task<HttpStatusCode> GetAsync(WebApplicationFactory<Program> factory, string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return (await NewClient(factory).SendAsync(request)).StatusCode;
    }

    public static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<string?> ScalarAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    /// <summary>Back to the defaults, in the database and in the running application.</summary>
    public static async Task ResetAsync(string connectionString, WebApplicationFactory<Program> factory)
    {
        await ExecuteAsync(connectionString,
            "DELETE FROM panel_settings; UPDATE users SET stay_signed_in_denied = false; UPDATE groups SET stay_signed_in_denied = false");
        await factory.Services.GetRequiredService<PanelSettings>().LoadAsync();
    }
}

/// <summary>The session settings, who may stay signed in, and what signing in gives.</summary>
[Collection("IntegrationTests")]
public class SessionSettingsEndpointsTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string Route = "/api/admin/settings/sessions";

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public SessionSettingsEndpointsTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task AnAdmin_ChangesTheSessionSettings_AndTheChangeIsRecorded()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, admin) = await AdminAsync("sess_settings");

            var before = await client.GetFromJsonAsync<JsonElement>(Route);
            Assert.Equal(168, before.GetProperty("lifetimeHours").GetInt32());
            Assert.True(before.GetProperty("staySignedInAllowed").GetBoolean());
            Assert.Equal(1, before.GetProperty("minLifetimeHours").GetInt32());
            Assert.Equal(2160, before.GetProperty("maxLifetimeHours").GetInt32());

            var changed = await client.PutAsJsonAsync(Route, new { lifetimeHours = 8, staySignedInAllowed = false });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            var after = await client.GetFromJsonAsync<JsonElement>(Route);
            Assert.Equal(8, after.GetProperty("lifetimeHours").GetInt32());
            Assert.False(after.GetProperty("staySignedInAllowed").GetBoolean());

            var recorded = JsonDocument.Parse((await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT metadata::text FROM user_security_events WHERE event_type = 'Security.SessionSettingsUpdated' AND actor_user_id = @admin",
                ("admin", admin.Guid)))!).RootElement;
            Assert.Equal(168, recorded.GetProperty("previousLifetimeHours").GetInt32());
            Assert.Equal(8, recorded.GetProperty("lifetimeHours").GetInt32());
            Assert.False(recorded.GetProperty("staySignedInAllowed").GetBoolean());

            foreach (var body in new object[] { new { lifetimeHours = 0, staySignedInAllowed = true }, new { lifetimeHours = 2161, staySignedInAllowed = true },
                                                new { lifetimeHours = 8 }, new { staySignedInAllowed = true } })
                Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Route, body)).StatusCode);
            Assert.Equal(8, (await client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("lifetimeHours").GetInt32());
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task TheIdleTimeout_IsOffUntilAnAdminSetsIt_AndARequestWithoutItLeavesItAsItIs()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, admin) = await AdminAsync("sess_idle");
            async Task<int> CurrentAsync() => (await client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("idleTimeoutMinutes").GetInt32();

            var before = await client.GetFromJsonAsync<JsonElement>(Route);
            Assert.Equal(0, before.GetProperty("idleTimeoutMinutes").GetInt32());
            Assert.Equal(5, before.GetProperty("minIdleTimeoutMinutes").GetInt32());
            Assert.Equal(1440, before.GetProperty("maxIdleTimeoutMinutes").GetInt32());

            var changed = await client.PutAsJsonAsync(Route, new { lifetimeHours = 168, staySignedInAllowed = true, idleTimeoutMinutes = 30 });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.Equal(30, await CurrentAsync());

            // As sent before the setting existed, and out of bounds.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Route, new { lifetimeHours = 168, staySignedInAllowed = true })).StatusCode);
            foreach (var minutes in new[] { 1, 4, 1441, -5 })
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await client.PutAsJsonAsync(Route, new { lifetimeHours = 8, staySignedInAllowed = false, idleTimeoutMinutes = minutes })).StatusCode);
            Assert.Equal(30, await CurrentAsync());

            // Only the request that changed something is recorded, and the audit log shows from what to what.
            var recorded = AuditEventDetails.From(await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT string_agg(metadata::text, ',') FROM user_security_events WHERE event_type = 'Security.SessionSettingsUpdated' AND actor_user_id = @admin",
                ("admin", admin.Guid)));
            Assert.Equal(0L, recorded["previousIdleTimeoutMinutes"]);
            Assert.Equal(30L, recorded["idleTimeoutMinutes"]);
            Assert.Equal(168L, recorded["lifetimeHours"]);

            Assert.Equal(HttpStatusCode.OK,
                (await client.PutAsJsonAsync(Route, new { lifetimeHours = 168, staySignedInAllowed = true, idleTimeoutMinutes = 0 })).StatusCode);
            Assert.Equal(0, await CurrentAsync());
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task AnAdmin_DeniesAndAllowsStayingSignedIn_ForAUserAndAGroup()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, _) = await AdminAsync("sess_except");
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "sess_target");
            await Sessions.ExecuteAsync(_db.ConnectionString, "INSERT INTO groups (name) VALUES ('kiosk')");

            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Route}/users/{user.Username}", new { allowed = false })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Route}/groups/kiosk", new { allowed = false })).StatusCode);
            var denied = await client.GetFromJsonAsync<JsonElement>(Route);
            Assert.Equal(user.Username, Assert.Single(denied.GetProperty("deniedUsers").EnumerateArray()).GetProperty("username").GetString());
            Assert.Equal("kiosk", Assert.Single(denied.GetProperty("deniedGroups").EnumerateArray()).GetProperty("name").GetString());
            Assert.Equal("false", await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT metadata->>'allowed' FROM user_security_events WHERE event_type = 'User.StaySignedInChanged' AND user_id = @user",
                ("user", user.Guid)));

            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Route}/users/{user.Username}", new { allowed = true })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Route}/groups/kiosk", new { allowed = true })).StatusCode);
            var allowed = await client.GetFromJsonAsync<JsonElement>(Route);
            Assert.Empty(allowed.GetProperty("deniedUsers").EnumerateArray());
            Assert.Empty(allowed.GetProperty("deniedGroups").EnumerateArray());

            Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{Route}/users/nobody_here", new { allowed = false })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{Route}/groups/no_such_group", new { allowed = false })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{Route}/users/{user.Username}", new { })).StatusCode);
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task OnlyAdmins_CanReadOrChangeSessionSettings()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "sess_plain");
        var signedIn = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(signedIn, user.Username);
        var anonymous = EndpointTestSupport.NewClient(_factory);

        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.PutAsJsonAsync(Route, new { lifetimeHours = 2160, staySignedInAllowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.PutAsJsonAsync($"{Route}/users/{user.Username}", new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.PutAsJsonAsync($"{Route}/groups/admin", new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(168, _factory.Services.GetRequiredService<IPanelSettings>().SessionLifetimeHours);
    }

    [Fact]
    public async Task TheSignInForm_LearnsWhetherAnyoneMayStaySignedIn()
    {
        try
        {
            var anonymous = EndpointTestSupport.NewClient(_factory);
            Assert.True((await anonymous.GetFromJsonAsync<JsonElement>("/api/login/options")).GetProperty("staySignedInAllowed").GetBoolean());

            await _factory.Services.GetRequiredService<IPanelSettings>().SetSessionSettingsAsync(168, false, null);

            Assert.False((await anonymous.GetFromJsonAsync<JsonElement>("/api/login/options")).GetProperty("staySignedInAllowed").GetBoolean());
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task StayingSignedIn_GivesACookieUntilTheLifetimeEnds_OtherwiseOneThatEndsWithTheBrowser()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "sess_cookie");

        var (stayBody, stayCookie) = await Sessions.SignInAsync(_factory, user.Username, staySignedIn: true);
        var (plainBody, plainCookie) = await Sessions.SignInAsync(_factory, user.Username, staySignedIn: null);

        Assert.True(stayBody.GetProperty("staySignedIn").GetBoolean());
        var expires = Sessions.ExpiresOf(stayCookie);
        Assert.NotNull(expires);
        Assert.InRange(expires!.Value, DateTimeOffset.UtcNow.AddHours(168).AddMinutes(-2), DateTimeOffset.UtcNow.AddHours(168).AddMinutes(1));
        Assert.False(plainBody.GetProperty("staySignedIn").GetBoolean());
        Assert.Null(Sessions.ExpiresOf(plainCookie));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(stayCookie)));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(plainCookie)));
    }

    [Fact]
    public async Task WhoMayNotStaySignedIn_GetsACookieThatEndsWithTheBrowser_AndLosesOneThatStays()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var denied = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "sess_denied");
            var member = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "sess_member");
            await Sessions.ExecuteAsync(_db.ConnectionString,
                "INSERT INTO groups (uuid, name) VALUES ('30000000-0000-0000-0000-000000000001', 'shared_pcs'); " +
                "INSERT INTO user_groups (user_uuid, group_uuid, priority) VALUES (@member, '30000000-0000-0000-0000-000000000001', 10)",
                ("member", member.Guid));
            var (_, memberStays) = await Sessions.SignInAsync(_factory, member.Username, staySignedIn: true);
            var (_, memberPlain) = await Sessions.SignInAsync(_factory, member.Username, staySignedIn: false);

            await Sessions.ExecuteAsync(_db.ConnectionString,
                "UPDATE users SET stay_signed_in_denied = true WHERE uuid = @user; UPDATE groups SET stay_signed_in_denied = true WHERE name = 'shared_pcs'",
                ("user", denied.Guid));
            var (body, cookie) = await Sessions.SignInAsync(_factory, denied.Username, staySignedIn: true);

            // Asked to stay signed in, but may not: the sign-in works, the cookie ends with the browser.
            Assert.False(body.GetProperty("staySignedIn").GetBoolean());
            Assert.Null(Sessions.ExpiresOf(cookie));
            // The group member's session that stays ends at once; the one that ends with the browser goes on.
            Assert.NotEqual(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(memberStays)));
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(memberPlain)));
            Assert.Equal("stay signed in not allowed", await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT metadata->>'reason' FROM user_security_events WHERE event_type = 'Session.Revoked' AND user_id = @user",
                ("user", member.Guid)));
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    private async Task<(HttpClient Client, Account Admin)> AdminAsync(string prefix)
    {
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return (client, admin);
    }
}

/// <summary>The application on a clock the tests move.</summary>
public class MovableClockWebApplicationFactory : HedgehogWebApplicationFactory
{
    public TestTimeProvider Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(Clock));
    }
}

/// <summary>How long sessions last.</summary>
[Collection("IntegrationTests")]
public class SessionLifetimeTests : IClassFixture<MovableClockWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly MovableClockWebApplicationFactory _factory;

    public SessionLifetimeTests(PostgreSqlFixture db, MovableClockWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task ASession_EndsWhenItsLifetimeIsOver_AlsoWhenTheLifetimeIsShortenedAfterSignIn()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "sess_life");
            var (_, first) = await Sessions.SignInAsync(_factory, user.Username, staySignedIn: true);

            // A week less a minute later, the session still works; at a week it is over.
            _factory.Clock.Advance(TimeSpan.FromHours(168) - TimeSpan.FromMinutes(1));
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(first)));
            _factory.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.NotEqual(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(first)));

            // A new session, then the lifetime goes down to two hours: three hours on, it is over.
            var (_, second) = await Sessions.SignInAsync(_factory, user.Username, staySignedIn: true);
            await _factory.Services.GetRequiredService<IPanelSettings>().SetSessionSettingsAsync(2, true, null);
            _factory.Clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(second)));
            _factory.Clock.Advance(TimeSpan.FromHours(2));
            Assert.NotEqual(HttpStatusCode.OK, await Sessions.GetAsync(_factory, "/api/me", Sessions.CookieOf(second)));
            Assert.Equal("session too old", await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT metadata->>'reason' FROM user_security_events WHERE event_type = 'Session.Revoked' AND user_id = @user",
                ("user", user.Guid)));
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }
}

/// <summary>Signing out after inactivity.</summary>
[Collection("IntegrationTests")]
public class SessionIdleTimeoutTests : IClassFixture<MovableClockWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly MovableClockWebApplicationFactory _factory;

    public SessionIdleTimeoutTests(PostgreSqlFixture db, MovableClockWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    private Task SetTimeoutAsync(int minutes) =>
        _factory.Services.GetRequiredService<IPanelSettings>().SetSessionSettingsAsync(168, true, null, minutes);

    private async Task<string> SignInAsync(string username, bool staySignedIn = false) =>
        Sessions.CookieOf((await Sessions.SignInAsync(_factory, username, staySignedIn)).SetCookie);

    private async Task AssertAsync(HttpStatusCode expected, string cookie) =>
        Assert.Equal(expected, await Sessions.GetAsync(_factory, "/api/me", cookie));

    [Fact]
    public async Task AnIdleSession_IsOverForGood_WhileOthersOfTheUserGoOn()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "idle_user");
            await SetTimeoutAsync(15);
            var idle = await SignInAsync(user.Username);
            var used = await SignInAsync(user.Username);
            var stays = await SignInAsync(user.Username, staySignedIn: true);

            // Each use starts the time again, so 30 minutes after signing in the session still goes on.
            for (var i = 0; i < 3; i++)
            {
                _factory.Clock.Advance(TimeSpan.FromMinutes(10));
                await AssertAsync(HttpStatusCode.OK, used);
            }

            var refused = await SessionRequests.SendAsync(_factory, HttpMethod.Get, "/api/me", idle);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.True(SessionRequests.DropsTheCookie(refused));
            await AssertAsync(HttpStatusCode.OK, used);
            await AssertAsync(HttpStatusCode.OK, stays);
            Assert.Equal("inactive", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT string_agg(revoked_reason, ',') FROM user_sessions"));
            Assert.Equal("inactive", await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT string_agg(metadata->>'reason', ',') FROM user_security_events WHERE event_type = 'Session.Revoked' AND user_id = @user",
                ("user", user.Guid)));

            await SetTimeoutAsync(0);
            await AssertAsync(HttpStatusCode.Unauthorized, idle);
            await AssertAsync(HttpStatusCode.OK, used);
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task AUseThatWasNotRecorded_BecauseTheLastOneWasLessThanAMinuteBefore_StillCounts()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "idle_minute");
            await SetTimeoutAsync(5);
            var cookie = await SignInAsync(user.Username);

            _factory.Clock.Advance(TimeSpan.FromSeconds(59));
            await AssertAsync(HttpStatusCode.OK, cookie);
            // Not even 5 minutes after that, but more than 5 after what the database says.
            _factory.Clock.Advance(TimeSpan.FromSeconds(299));
            await AssertAsync(HttpStatusCode.OK, cookie);

            _factory.Clock.Advance(TimeSpan.FromMinutes(6));
            await AssertAsync(HttpStatusCode.Unauthorized, cookie);
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task ATimeoutSetWhilePeopleAreSignedIn_EndsIdleSessions_AndNoneInUse()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "idle_change");
            var idle = await SignInAsync(user.Username);
            var used = await SignInAsync(user.Username);
            _factory.Clock.Advance(TimeSpan.FromHours(3));
            // Off by default: three hours do not matter.
            await AssertAsync(HttpStatusCode.OK, used);

            await SetTimeoutAsync(5);

            await AssertAsync(HttpStatusCode.OK, used);
            await AssertAsync(HttpStatusCode.Unauthorized, idle);
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }
}
