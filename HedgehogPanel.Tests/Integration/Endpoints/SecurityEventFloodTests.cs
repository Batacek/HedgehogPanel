using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Removes the timed end of throttle windows, so a test ends them itself.</summary>
internal static class ThrottleTestServices
{
    public static void WithoutTimedFlush(IServiceCollection services) =>
        services.Remove(services.Single(s => s.ServiceType == typeof(IHostedService)
                                             && s.ImplementationType == typeof(SecurityEventThrottleFlush)));

    public static async Task<long> CountAsync(string connectionString, string eventType, string? username = null)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM user_security_events WHERE event_type = @type " +
            "AND (@username::text IS NULL OR metadata->>'username' = @username)", conn);
        cmd.Parameters.AddWithValue("type", eventType);
        cmd.Parameters.Add(new NpgsqlParameter("username", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)username ?? DBNull.Value });
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    public static async Task<JsonElement> SingleSummaryAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT metadata::text FROM user_security_events WHERE event_type = '{SecurityEventThrottle.SummaryEventType}'", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "No summary was recorded.");
        var summary = JsonDocument.Parse(reader.GetString(0)).RootElement.Clone();
        Assert.False(await reader.ReadAsync(), "More than one summary was recorded.");
        return summary;
    }
}

/// <summary>A low request limit, and windows that end only when a test says so.</summary>
public class ThrottledLowLimitWebApplicationFactory : LowRequestLimitWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(ThrottleTestServices.WithoutTimedFlush);
    }
}

/// <summary>Windows that end only when a test says so.</summary>
public class ThrottledWebApplicationFactory : HedgehogWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(ThrottleTestServices.WithoutTimedFlush);
    }
}

/// <summary>Refused requests cost no database write each.</summary>
[Collection("IntegrationTests")]
public class RefusedRequestFloodTests : IClassFixture<ThrottledLowLimitWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly ThrottledLowLimitWebApplicationFactory _factory;

    public RefusedRequestFloodTests(PostgreSqlFixture db, ThrottledLowLimitWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task AFloodOfRefusedRequests_IsRecordedOnce_AndSummedUpWhenTheWindowEnds()
    {
        var throttle = _factory.Services.GetRequiredService<SecurityEventThrottle>();
        throttle.Roll();
        await _db.CleanDatabaseAsync();
        var client = EndpointTestSupport.NewClient(_factory);

        var refused = 0;
        for (var i = 0; i < 60; i++)
        {
            if ((await client.GetAsync("/api/me")).StatusCode == HttpStatusCode.TooManyRequests)
                refused++;
        }

        Assert.True(refused >= 50, $"Only {refused} requests were refused.");
        Assert.Equal(1, await ThrottleTestServices.CountAsync(_db.ConnectionString, "Security.RateLimited"));

        await throttle.FlushAsync();
        var summary = await ThrottleTestServices.SingleSummaryAsync(_db.ConnectionString);
        Assert.Equal("Security.RateLimited", summary.GetProperty("type").GetString());
        Assert.Equal(refused - 1, summary.GetProperty("count").GetInt64());

        // A new window records the client again.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/me")).StatusCode);
        Assert.Equal(2, await ThrottleTestServices.CountAsync(_db.ConnectionString, "Security.RateLimited"));
    }
}

/// <summary>Repeated attempts at the admin API are recorded once per user and window.</summary>
[Collection("IntegrationTests")]
public class AdminProbeFloodTests : IClassFixture<ThrottledWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly ThrottledWebApplicationFactory _factory;

    public AdminProbeFloodTests(PostgreSqlFixture db, ThrottledWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task RepeatedAttemptsAtTheAdminApi_AreRecordedOncePerUser_AndSummedUp()
    {
        var throttle = _factory.Services.GetRequiredService<SecurityEventThrottle>();
        throttle.Roll();
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "flood_user");
        var signedIn = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(signedIn, user.Username);
        var anonymous = EndpointTestSupport.NewClient(_factory);

        for (var i = 0; i < 30; i++)
        {
            Assert.NotEqual(HttpStatusCode.OK, (await anonymous.GetAsync("/api/admin/users")).StatusCode);
            Assert.NotEqual(HttpStatusCode.OK, (await signedIn.GetAsync("/api/admin/users")).StatusCode);
        }

        // One record for each, though both come from the same address.
        Assert.Equal(1, await ThrottleTestServices.CountAsync(_db.ConnectionString, "Security.UnauthorizedAccessAttempt", "Anonymous"));
        Assert.Equal(1, await ThrottleTestServices.CountAsync(_db.ConnectionString, "Security.UnauthorizedAccessAttempt", user.Username));

        await throttle.FlushAsync();
        var summary = await ThrottleTestServices.SingleSummaryAsync(_db.ConnectionString);
        Assert.Equal("Security.UnauthorizedAccessAttempt", summary.GetProperty("type").GetString());
        Assert.Equal(58, summary.GetProperty("count").GetInt64());
    }
}
