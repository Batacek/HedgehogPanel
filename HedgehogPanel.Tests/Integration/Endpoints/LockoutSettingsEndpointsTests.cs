using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static HedgehogPanel.Tests.Integration.TestFixtures.SignInWebApplicationFactory;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The application with other settings for failed sign-ins in its configuration.</summary>
public sealed class ConfiguredLockoutWebApplicationFactory : SignInWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // Reach the application as command-line arguments.
        builder.UseSetting("Security:Lockout:MaxFailedAttempts", "4");
        builder.UseSetting("Security:Lockout:AccountLockoutMinutes", "30");
    }
}

/// <summary>Administrators changing the settings for failed sign-ins and unlocking accounts.</summary>
[Collection("IntegrationTests")]
public class LockoutSettingsEndpointsTests : IClassFixture<ConfiguredLockoutWebApplicationFactory>, IAsyncLifetime
{
    private const string Route = "/api/admin/settings/lockout";

    private readonly PostgreSqlFixture _db;
    private readonly ConfiguredLockoutWebApplicationFactory _app;
    private HedgehogPanel.Domain.Entities.Account _admin = null!;
    private string _cookie = null!;

    public LockoutSettingsEndpointsTests(PostgreSqlFixture db, ConfiguredLockoutWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    public async Task InitializeAsync()
    {
        await _db.CleanDatabaseAsync();
        await _app.Settings.LoadAsync();
        _admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "lockout_admin");
        _cookie = await _app.SignInAsync(_admin.Username);
    }

    public Task DisposeAsync() => _app.Settings.ResetLockoutAsync();

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    private Task<HttpResponseMessage> PutAsync(object body) => _app.SendAsync(HttpMethod.Put, Route, _cookie, body);

    private async Task<JsonElement> GetAsync() =>
        await (await _app.SendAsync(HttpMethod.Get, Route, _cookie)).Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task TheSettings_AreShownWithTheirDefaultsAndBounds()
    {
        var settings = await GetAsync();

        Assert.Equal((4, 5, "lock", true), (settings.GetProperty("maxFailedAttempts").GetInt32(), settings.GetProperty("lockoutMinutes").GetInt32(),
            settings.GetProperty("mode").GetString(), settings.GetProperty("isDefault").GetBoolean()));
        Assert.Equal(30, settings.GetProperty("defaults").GetProperty("accountLockoutMinutes").GetInt32());
        Assert.Equal("""{"min":1,"max":1000}""", settings.GetProperty("bounds").GetProperty("accountMaxFailedAttempts").GetRawText());
        foreach (var setting in LockoutSettings.All) Assert.True(settings.TryGetProperty(setting.Name, out _), setting.Name);
    }

    [Fact]
    public async Task TheTwoValuesThePageUsedToSend_AreStillTaken_AndNowOutliveARestart()
    {
        var changed = await PutAsync(new { maxFailedAttempts = 3, lockoutMinutes = 10 });

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var answer = await changed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((3, 10, false), (answer.GetProperty("maxFailedAttempts").GetInt32(), answer.GetProperty("lockoutMinutes").GetInt32(), answer.GetProperty("isDefault").GetBoolean()));

        var user = (await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "three")).Username;
        var home = PasswordWebApplicationFactory.NewAddress();
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        Assert.Equal((HttpStatusCode.Locked, "10:00"), ((await _app.TryAsync(user, Wrong, home)).Status, (await _app.TryAsync(user, Wrong, home)).Wait));

        // As a panel starting afresh loads them; one with another configuration keeps the panel's values.
        var config = new HedgehogConfig();
        config.Security.Lockout = new LockoutConfig { MaxFailedAttempts = 50, WindowMinutes = 20 };
        var afterRestart = new PanelSettings(_app.Services.GetRequiredService<IPanelSettingsRepository>(), config);
        await afterRestart.LoadAsync();
        Assert.Equal(new LockoutConfig { MaxFailedAttempts = 3, LockoutMinutes = 10, WindowMinutes = 20 }, afterRestart.Lockout);
    }

    [Fact]
    public async Task EveryChange_IsRecordedWithTheValueBefore_AndResettingGoesBackToTheConfiguration()
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { mode = "delay", maxFailedAttempts = 9, trustDevices = false })).StatusCode);
        // The same again changes nothing and is not recorded.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { mode = "delay", maxFailedAttempts = 9 })).StatusCode);

        var reset = await PutAsync(new { useDefault = true });

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var settings = await GetAsync();
        Assert.Equal((4, "lock", true, true), (settings.GetProperty("maxFailedAttempts").GetInt32(), settings.GetProperty("mode").GetString(),
            settings.GetProperty("trustDevices").GetBoolean(), settings.GetProperty("isDefault").GetBoolean()));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM panel_settings"));

        var recorded = await _app.SendAsync(HttpMethod.Get, "/api/admin/audit?eventType=Security.LockoutSettingsUpdated", _cookie);
        var events = (await recorded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().Reverse().ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(_admin.Guid, e.GetProperty("actorUserId").GetGuid()));
        Assert.Equal("isDefault=False maxFailedAttempts=9 mode=delay previousMaxFailedAttempts=4 previousMode=lock previousTrustDevices=True trustDevices=False", Details(events[0]));
        Assert.Equal("isDefault=True maxFailedAttempts=4 mode=lock previousMaxFailedAttempts=9 previousMode=delay previousTrustDevices=False trustDevices=True", Details(events[1]));

        static string Details(JsonElement e) => string.Join(' ', e.GetProperty("details").EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}={p.Value}"));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"maxFailedAttempts":0}""")]
    [InlineData("""{"maxFailedAttempts":101}""")]
    [InlineData("""{"maxFailedAttempts":null}""")]
    [InlineData("""{"maxFailedAttempts":"5"}""")]
    [InlineData("""{"lockoutMinutes":1441}""")]
    [InlineData("""{"windowMinutes":0}""")]
    [InlineData("""{"accountMaxFailedAttempts":0}""")]
    [InlineData("""{"mode":"off"}""")]
    [InlineData("""{"mode":1}""")]
    [InlineData("""{"trustDevices":"yes"}""")]
    [InlineData("""{"maxDelaySeconds":1}""")]
    [InlineData("""{"unknown":1}""")]
    [InlineData("""{"useDefault":false}""")]
    [InlineData("""{"useDefault":true,"maxFailedAttempts":5}""")]
    // One that cannot be keeps the others from being stored, too.
    [InlineData("""{"lockoutMinutes":7,"deviceDays":366}""")]
    public async Task WhatCannotBe_IsRefusedWithAReason_AndChangesNothing(string body)
    {
        var request = JsonDocument.Parse(body).RootElement;

        var refused = await PutAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.NotEmpty((await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!);
        Assert.Equal(new LockoutConfig { MaxFailedAttempts = 4, AccountLockoutMinutes = 30 }, _app.Settings.Lockout);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM panel_settings"));
    }

    [Fact]
    public async Task OnlyAdministrators_MayChangeThem_OrUnlockAccounts()
    {
        var user = await _app.SignInAsync((await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "no_admin")).Username);

        foreach (var (cookie, expected) in new[] { (user, HttpStatusCode.Forbidden), (null, HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(expected, (await _app.SendAsync(HttpMethod.Get, Route, cookie)).StatusCode);
            Assert.Equal(expected, (await _app.SendAsync(HttpMethod.Put, Route, cookie, new { maxFailedAttempts = 100 })).StatusCode);
            Assert.Equal(expected, (await _app.SendAsync(HttpMethod.Post, "/api/admin/users/anyone/unlock", cookie, new { })).StatusCode);
        }
        Assert.Equal(4, _app.Settings.Lockout.MaxFailedAttempts);
    }

    [Fact]
    public async Task Unlocking_WithAnAddress_IsForThatOne_AndWithoutOneForAll()
    {
        var user = (await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "locked_out")).Username;
        var (home, office) = (PasswordWebApplicationFactory.NewAddress(), PasswordWebApplicationFactory.NewAddress());
        var route = $"/api/admin/users/{user}/unlock";
        async Task LockAsync()
        {
            foreach (var address in new[] { home, office })
                for (var i = 0; i < 4; i++) await _app.TryAsync(user, Wrong, address);
            await _app.LockForStrangersAsync(user);
        }

        await LockAsync();
        Assert.Equal(HttpStatusCode.OK, (await _app.SendAsync(HttpMethod.Post, route, _cookie, new { clientIp = home })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, office)).Status);

        foreach (var body in new object?[] { new { }, null, new { clientIp = (string?)null } })
        {
            _app.Unlock(user);
            await LockAsync();
            Assert.Equal(HttpStatusCode.OK, (await _app.SendAsync(HttpMethod.Post, route, _cookie, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong)).Status);
            // These two used up what the general limit lets one address try, so the lock is asked for directly.
            var lockout = _app.Services.GetRequiredService<HedgehogPanel.Infrastructure.Security.IAccountLockoutService>();
            foreach (var address in new[] { home, office }) Assert.NotNull(lockout.TryBegin(user, address, false, null, out _));
            home = PasswordWebApplicationFactory.NewAddress();
            office = PasswordWebApplicationFactory.NewAddress();
        }

        Assert.Equal("all", await ScalarAsync(
            "SELECT string_agg(DISTINCT metadata->>'unlockedIp', ' ') FROM user_security_events WHERE event_type = 'User.Unlocked' AND metadata->>'unlockedIp' NOT LIKE '198.18.%'"));
    }
}

/// <summary>
/// Settings in the configuration that cannot be stop the panel instead of being ignored. Apart from
/// the tests above, because the applications that fail to start here share a logger with theirs.
/// </summary>
[Collection("IntegrationTests")]
public class LockoutConfigurationStartupTests
{
    private sealed class Misconfigured(string name, string value) : HedgehogWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Security:Lockout:" + name, value);
        }
    }

    [Theory]
    [InlineData("MaxFailedAttempts", "0")]
    [InlineData("AccountMaxFailedAttempts", "many")]
    [InlineData("Mode", "Off")]
    [InlineData("Mode", "7")]
    [InlineData("TrustDevices", "sometimes")]
    [InlineData("MaxDelaySeconds", "1")]
    [InlineData("KnownAddressDays", "366")]
    public void ASettingThatCannotBe_StopsStartup(string name, string value)
    {
        using var factory = new Misconfigured(name, value);

        var ex = Assert.ThrowsAny<InvalidOperationException>(() => factory.Services);

        Assert.Matches($"Lockout[.:]{name}", ex.Message);
    }
}
