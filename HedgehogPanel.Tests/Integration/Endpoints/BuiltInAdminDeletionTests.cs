using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The built-in admin user and group cannot be deleted, however their name is written.</summary>
[Collection("IntegrationTests")]
public class BuiltInAdminDeletionTests : IClassFixture<HedgehogWebApplicationFactory>
{
    // Spaces, tabs, a line break and a no-break space around the name, and other letter case.
    private static readonly string[] Spellings =
    [
        "admin", "ADMIN", "aDmIn", "%20admin", "admin%20", "%20%20admin%20", "%09admin", "admin%09", "%0D%0Aadmin%0A",
        "%C2%A0admin", "admin%E3%80%80", "%20Admin%09"
    ];

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public BuiltInAdminDeletionTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task DeletingTheBuiltInAdmin_IsRefused_HoweverTheNameIsWritten()
    {
        var client = await AdminClientAsync();
        await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, "admin", null);

        foreach (var name in Spellings)
        {
            var response = await client.DeleteAsync($"/api/admin/users/{name}");

            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"\"{name}\" gave {(int)response.StatusCode}.");
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM users WHERE username = 'admin'"));
        }
    }

    [Fact]
    public async Task DeletingTheAdminGroup_IsRefused_HoweverTheNameIsWritten()
    {
        var client = await AdminClientAsync();

        foreach (var name in Spellings)
        {
            var response = await client.DeleteAsync($"/api/admin/groups/{name}");

            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"\"{name}\" gave {(int)response.StatusCode}.");
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM groups WHERE name = 'admin'"));
        }
    }

    [Fact]
    public async Task OtherNamesWithSpacesAround_AreStillDeleted()
    {
        var client = await AdminClientAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "admin2");
        (await client.PostAsJsonAsync("/api/admin/groups", new { name = "admins", description = (string?)null })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/admin/users/%20{user.Username}%09")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync("/api/admin/groups/%20admins%20")).StatusCode);

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM users WHERE username LIKE 'admin2%'"));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM groups WHERE name = 'admins'"));
    }

    private async Task<HttpClient> AdminClientAsync()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "signed_in");
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return client;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
