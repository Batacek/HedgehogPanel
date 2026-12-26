using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The application with another minimum password length in its configuration.</summary>
public class ConfiguredMinimumWebApplicationFactory : PasswordWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // Reaches the application as a command-line argument.
        builder.UseSetting("Security:Passwords:MinLength", "15");
    }
}

/// <summary>The minimum password length: from the configuration, and set by administrators in the panel.</summary>
[Collection("IntegrationTests")]
public class PasswordSettingsTests : IClassFixture<ConfiguredMinimumWebApplicationFactory>
{
    private const string Route = "/api/admin/settings/passwords";

    private readonly PostgreSqlFixture _db;
    private readonly ConfiguredMinimumWebApplicationFactory _app;

    public PasswordSettingsTests(PostgreSqlFixture db, ConfiguredMinimumWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    private async Task<JsonElement> GetAsync(string path, string cookie) =>
        await (await _app.SendAsync(HttpMethod.Get, path, cookie)).Content.ReadFromJsonAsync<JsonElement>();

    private Task<HttpResponseMessage> PutAsync(string? cookie, object? body) => _app.SendAsync(HttpMethod.Put, Route, cookie, body);

    private async Task<HttpStatusCode> CreateAsync(string cookie, string password) => (await _app.SendAsync(HttpMethod.Post, "/api/admin/users", cookie,
        new { username = $"made_{Guid.NewGuid():N}"[..20], email = $"{Guid.NewGuid():N}@hedgehog.batacek.eu", password })).StatusCode;

    [Fact]
    public async Task TheMinimumSetInThePanel_CountsAtOnce_AndCanBeReset()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "min_admin");
            var cookie = await _app.SignInAsync(admin.Username);

            var before = await GetAsync(Route, cookie);
            Assert.Equal((15, 15, true), (before.GetProperty("minLength").GetInt32(), before.GetProperty("defaultMinLength").GetInt32(), before.GetProperty("isDefault").GetBoolean()));
            Assert.Equal((1, 64, 8), (before.GetProperty("lowestMinLength").GetInt32(), before.GetProperty("highestMinLength").GetInt32(), before.GetProperty("shortMinLength").GetInt32()));
            Assert.Equal(HttpStatusCode.BadRequest, await CreateAsync(cookie, "fourteen chars"));

            var changed = await PutAsync(cookie, new { minLength = 3 });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.False((await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isDefault").GetBoolean());
            Assert.Equal(3, (await GetAsync("/api/me", cookie)).GetProperty("passwordMinLength").GetInt32());
            Assert.Equal(HttpStatusCode.OK, await CreateAsync(cookie, "abc"));
            Assert.Equal(HttpStatusCode.BadRequest, await CreateAsync(cookie, "ab"));
            Assert.Equal("3", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT value FROM panel_settings WHERE key = 'passwords.min_length'"));
            // The same again changes nothing and is not recorded.
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(cookie, new { minLength = 3 })).StatusCode);

            var reset = await PutAsync(cookie, new { useDefault = true });
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
            Assert.Equal(15, (await GetAsync(Route, cookie)).GetProperty("minLength").GetInt32());
            Assert.Equal("0", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM panel_settings"));

            Assert.Equal("15>3 false; 3>15 true", await Sessions.ScalarAsync(_db.ConnectionString,
                "SELECT string_agg(concat(metadata->>'from', '>', metadata->>'to', ' ', metadata->>'isDefault'), '; ' ORDER BY occurred_at_utc) " +
                "FROM user_security_events WHERE event_type = 'Security.PasswordSettingsUpdated' AND actor_user_id = @admin", ("admin", admin.Guid)));
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _app);
        }
    }

    [Fact]
    public async Task WhatIsOutOfBoundsOrUnclear_AndWhoIsNoAdministrator_ChangesNothing()
    {
        await _db.CleanDatabaseAsync();
        var admin = await _app.SignInAsync((await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "min_bounds")).Username);
        var user = await _app.SignInAsync((await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "min_user")).Username);

        foreach (var body in new object[] { new { minLength = 0 }, new { minLength = 65 }, new { minLength = -1 }, new { }, new { minLength = (int?)null },
                                            new { useDefault = false }, new { minLength = 10, useDefault = true } })
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(user, new { minLength = 20 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _app.SendAsync(HttpMethod.Get, Route, user)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(null, new { minLength = 20 })).StatusCode);

        Assert.Equal(15, _app.Services.GetRequiredService<IPanelSettings>().PasswordMinLength);
        Assert.Equal("0", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM panel_settings"));
    }
}

/// <summary>
/// A minimum in the configuration that cannot be stops the panel instead of being ignored. Apart
/// from the tests above, because the applications that fail to start here share a logger with theirs.
/// </summary>
[Collection("IntegrationTests")]
public class PasswordConfigurationStartupTests
{
    private sealed class Misconfigured(string value) : HedgehogWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Security:Passwords:MinLength", value);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    [InlineData("-12")]
    [InlineData("twelve")]
    public void AMinimumInTheConfigurationThatCannotBe_StopsStartup(string value)
    {
        using var factory = new Misconfigured(value);

        var ex = Assert.ThrowsAny<InvalidOperationException>(() => factory.Services);

        Assert.Matches("Passwords[.:]MinLength", ex.Message);
    }
}
