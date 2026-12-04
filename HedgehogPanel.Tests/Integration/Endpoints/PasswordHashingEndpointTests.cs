using System;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// How passwords are stored and upgraded, seen through the running application: what reaches
/// the database when an account is created, and what happens to a hash made by PostgreSQL's
/// crypt() when its owner signs in.
/// </summary>
/// <remarks>Its own class, and so its own application, to stay clear of the login rate limit.</remarks>
[Collection("IntegrationTests")]
public class PasswordHashingEndpointTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string LegacyPassword = "Legacy_Password_1";

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public PasswordHashingEndpointTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task Login_WithAHashFromPostgresCrypt_ReplacesItWithAPanelHash()
    {
        await _db.CleanDatabaseAsync();
        var username = await SeedLegacyUserAsync("legacy_upgrade");

        var login = await EndpointTestSupport.NewClient(_factory).PostAsJsonAsync("/api/login",
            new { username, password = LegacyPassword });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var stored = await StoredHashAsync(username);
        Assert.StartsWith(BcryptPasswordHasher.HashPrefix, stored);
        // The work factor the test host runs with, written as bcrypt's two-digit cost.
        Assert.Contains($"${TestPasswords.WorkFactor:00}$", stored);
    }

    [Fact]
    public async Task Login_AfterTheUpgrade_StillWorksWithTheSamePassword()
    {
        await _db.CleanDatabaseAsync();
        var username = await SeedLegacyUserAsync("legacy_again");
        var first = await EndpointTestSupport.NewClient(_factory).PostAsJsonAsync("/api/login",
            new { username, password = LegacyPassword });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var upgraded = await StoredHashAsync(username);

        var second = await EndpointTestSupport.NewClient(_factory).PostAsJsonAsync("/api/login",
            new { username, password = LegacyPassword });

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(upgraded, await StoredHashAsync(username));
    }

    [Fact]
    public async Task CreatingAUser_StoresAPanelHash_NotThePassword()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "hash_admin");
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);

        var created = await client.PostAsJsonAsync("/api/admin/users", new
        {
            username = "hashed_new_user",
            email = "hashed_new_user@hedgehog.batacek.eu",
            password = "New_User_Password_1"
        });

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var stored = await StoredHashAsync("hashed_new_user");
        Assert.StartsWith(BcryptPasswordHasher.HashPrefix, stored);
        Assert.DoesNotContain("New_User_Password_1", stored);
    }

    /// <summary>Inserts a user the way create.sql seeds its accounts, with crypt() in the database.</summary>
    private async Task<string> SeedLegacyUserAsync(string prefix)
    {
        var username = $"{prefix}_{Guid.NewGuid():N}"[..30];
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO users (uuid, username, email, password_hash) VALUES (@id, @u, @e, crypt(@p, gen_salt('bf')))", conn);
        cmd.Parameters.AddWithValue("id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("u", username);
        cmd.Parameters.AddWithValue("e", $"{username}@hedgehog.batacek.eu");
        cmd.Parameters.AddWithValue("p", LegacyPassword);
        await cmd.ExecuteNonQueryAsync();
        return username;
    }

    private async Task<string> StoredHashAsync(string username)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT password_hash FROM users WHERE username = @u", conn);
        cmd.Parameters.AddWithValue("u", username);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
