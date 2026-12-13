using System;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Security events reach the database of the application that is running, also through
/// loggers kept in static fields since an earlier application.
/// </summary>
[Collection("IntegrationTests")]
public class SecurityEventLoggingTests
{
    private readonly PostgreSqlFixture _db;

    public SecurityEventLoggingTests(PostgreSqlFixture db)
    {
        _db = db;
    }

    [Fact]
    public async Task ASignIn_IsRecorded_AfterAnEarlierApplicationHasStopped()
    {
        await _db.CleanDatabaseAsync();

        // An application that starts, maps its endpoints (and with them the static loggers)
        // and stops, which disposes its database connections.
        await using (var earlier = new HedgehogWebApplicationFactory())
        {
            await earlier.InitializeAsync();
            EndpointTestSupport.NewClient(earlier);
        }

        await using var current = new HedgehogWebApplicationFactory();
        await current.InitializeAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "log_current");
        await EndpointTestSupport.LoginAsync(EndpointTestSupport.NewClient(current), user.Username);

        Assert.Equal(1L, await CountAsync("User.Login.Success", user.Guid));
    }

    private async Task<long> CountAsync(string eventType, Guid userId)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM user_security_events WHERE event_type = @type AND user_id = @user", conn);
        cmd.Parameters.AddWithValue("type", eventType);
        cmd.Parameters.AddWithValue("user", userId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
