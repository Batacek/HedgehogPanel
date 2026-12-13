using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The audit log's retention, set by administrators in the panel.</summary>
[Collection("IntegrationTests")]
public class PanelSettingsEndpointsTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string Route = "/api/admin/settings/audit";

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public PanelSettingsEndpointsTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task AnAdmin_ReadsAndChangesTheRetention_AndTheChangeIsRecorded()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, admin) = await AdminAsync("set_retention");

            var before = await client.GetFromJsonAsync<JsonElement>(Route);
            Assert.Equal(365, before.GetProperty("retentionDays").GetInt32());
            Assert.Equal(30, before.GetProperty("minRetentionDays").GetInt32());
            Assert.Equal(3650, before.GetProperty("maxRetentionDays").GetInt32());

            var changed = await client.PutAsJsonAsync(Route, new { retentionDays = 90 });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.Equal(90, (await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("retentionDays").GetInt32());
            Assert.Equal(90, (await client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("retentionDays").GetInt32());

            Assert.Equal("90", (await StoredAsync())[PanelSettings.AuditRetentionKey]);
            var recorded = await ScalarAsync<string>(
                "SELECT metadata::text FROM user_security_events WHERE event_type = 'Security.AuditRetentionUpdated' AND actor_user_id = @admin",
                ("admin", admin.Guid));
            var details = JsonDocument.Parse(recorded).RootElement;
            Assert.Equal(365, details.GetProperty("from").GetInt32());
            Assert.Equal(90, details.GetProperty("to").GetInt32());

            // Keeping events for good is allowed: it only keeps more.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Route, new { retentionDays = 0 })).StatusCode);
        }
        finally
        {
            await ResetAsync();
        }
    }

    [Fact]
    public async Task ARetentionOutOfBounds_IsRefused_AndNothingChanges()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, _) = await AdminAsync("bad_retention");

            foreach (var body in new object[] { new { retentionDays = 1 }, new { retentionDays = 29 }, new { retentionDays = 3651 },
                                                new { retentionDays = -30 }, new { }, new { retentionDays = (int?)null } })
            {
                var response = await client.PutAsJsonAsync(Route, body);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            Assert.Equal(365, (await client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("retentionDays").GetInt32());
            Assert.Empty(await StoredAsync());
        }
        finally
        {
            await ResetAsync();
        }
    }

    [Fact]
    public async Task OnlyAdmins_CanReadOrChangeTheRetention()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "plain_retention");
        var signedIn = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(signedIn, user.Username);
        var anonymous = EndpointTestSupport.NewClient(_factory);

        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.PutAsJsonAsync(Route, new { retentionDays = 30 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync(Route, new { retentionDays = 30 })).StatusCode);
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task TheRetention_DeletesOlderEvents_AndSaysSoInTheLog()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, _) = await AdminAsync("run_retention");
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Route, new { retentionDays = 30 })).StatusCode);
            var now = DateTime.UtcNow;
            var old = await EventAsync(now.AddDays(-31));
            var recent = await EventAsync(now.AddDays(-29));

            var retention = new AuditLogRetention(
                _factory.Services.GetRequiredService<ISecurityEventRepository>(),
                _factory.Services.GetRequiredService<IPanelSettings>(),
                TimeProvider.System);
            Assert.Equal(1, await retention.PruneOnceAsync());

            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM user_security_events WHERE id = @id", ("id", old)));
            Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM user_security_events WHERE id = @id", ("id", recent)));
            var pruned = JsonDocument.Parse(await ScalarAsync<string>(
                "SELECT metadata::text FROM user_security_events WHERE event_type = 'Audit.Pruned'")).RootElement;
            Assert.Equal(1, pruned.GetProperty("count").GetInt32());
            Assert.Equal(30, pruned.GetProperty("retentionDays").GetInt32());
        }
        finally
        {
            await ResetAsync();
        }
    }

    [Fact]
    public async Task TheRetention_SurvivesARestart()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var (client, _) = await AdminAsync("keep_retention");
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Route, new { retentionDays = 120 })).StatusCode);

            // As a panel starting afresh loads them.
            var afterRestart = new PanelSettings(_factory.Services.GetRequiredService<IPanelSettingsRepository>());
            await afterRestart.LoadAsync();

            Assert.Equal(120, afterRestart.AuditRetentionDays);
        }
        finally
        {
            await ResetAsync();
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private async Task<(HttpClient Client, Account Admin)> AdminAsync(string prefix)
    {
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return (client, admin);
    }

    /// <summary>Back to the defaults, in the database and in the running application.</summary>
    private async Task ResetAsync()
    {
        await using (var conn = new NpgsqlConnection(_db.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("DELETE FROM panel_settings", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        await _factory.Services.GetRequiredService<PanelSettings>().LoadAsync();
    }

    private async Task<System.Collections.Generic.IReadOnlyDictionary<string, string>> StoredAsync() =>
        await _factory.Services.GetRequiredService<IPanelSettingsRepository>().LoadAllAsync();

    private async Task<Guid> EventAsync(DateTime at)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_security_events (id, event_type, occurred_at_utc, ip_address, success) VALUES (@id, 'User.Login.Failed', @at, '10.0.0.1', false)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
