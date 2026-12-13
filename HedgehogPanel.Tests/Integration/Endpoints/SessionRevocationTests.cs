using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Sessions end as soon as their account is deleted, locked or changed. The client keeps no
/// cookie jar, so a test can send an old cookie again, as someone who copied it would.
/// </summary>
[Collection("IntegrationTests")]
public class SessionRevocationTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string AdminOnly = "/api/admin/audit"; // answers 401 rather than a redirect when signed out
    private const string Me = "/api/me";

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public SessionRevocationTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task AnAdminRemovedFromTheAdminGroup_LosesAccessAtOnce_EvenWithTheOldCookie()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "rev_admin");
        var cookie = await SignInAsync(admin.Username);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(AdminOnly, cookie)).StatusCode);

        await ExecuteAsync("DELETE FROM user_groups WHERE user_uuid = @id", admin.Guid);
        var first = await GetAsync(AdminOnly, cookie);
        var again = await GetAsync(AdminOnly, cookie);

        // Signed out, not merely refused as a non-admin.
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await GetAsync(Me, cookie)).StatusCode);
        // The browser is told to drop the cookie.
        Assert.Contains(first.Headers.GetValues("Set-Cookie"), c => c.StartsWith("HedgehogAuth=;", StringComparison.Ordinal));
        Assert.True(await RevokedCountAsync(admin.Guid, "account changed") >= 1);
    }

    [Fact]
    public async Task ADeletedAccount_IsSignedOut()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "rev_deleted");
        var cookie = await SignInAsync(user.Username);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Me, cookie)).StatusCode);

        await ExecuteAsync("DELETE FROM users WHERE uuid = @id", user.Guid);

        Assert.NotEqual(HttpStatusCode.OK, (await GetAsync(Me, cookie)).StatusCode);
        Assert.Equal(1, await RevokedCountAsync(user.Guid, "account deleted"));
    }

    [Fact]
    public async Task ANewPassword_EndsTheSessionsFromBefore_ButNotTheNextSignIn()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "rev_password");
        var old = await SignInAsync(user.Username);

        await ExecuteAsync("UPDATE users SET password_hash = @hash WHERE uuid = @id", user.Guid,
            ("hash", TestPasswords.Hash(EndpointTestSupport.Password)));
        var fresh = await SignInAsync(user.Username);

        Assert.NotEqual(HttpStatusCode.OK, (await GetAsync(Me, old)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Me, fresh)).StatusCode);
        Assert.Equal(1, await RevokedCountAsync(user.Guid, "account changed"));
    }

    [Fact]
    public async Task ALockedAccount_IsSignedOut()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "rev_locked");
        var cookie = await SignInAsync(user.Username);

        await ExecuteAsync("UPDATE users SET password_hash = @hash WHERE uuid = @id", user.Guid,
            ("hash", DefaultAccounts.LockedForDefaultPassword));

        Assert.NotEqual(HttpStatusCode.OK, (await GetAsync(Me, cookie)).StatusCode);
        Assert.Equal(1, await RevokedCountAsync(user.Guid, "account locked"));
    }

    [Fact]
    public async Task AUserMadeAnAdmin_GetsTheRoleBySigningInAgain()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "rev_promoted");
        var before = await SignInAsync(user.Username);
        Assert.NotEqual(HttpStatusCode.OK, (await GetAsync(AdminOnly, before)).StatusCode);

        // Another admin puts the user into the admin group.
        var other = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "rev_other");
        await ExecuteAsync("INSERT INTO user_groups (user_uuid, group_uuid, priority) SELECT @id, group_uuid, 100 FROM user_groups WHERE user_uuid = @other",
            user.Guid, ("other", other.Guid));

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(AdminOnly, before)).StatusCode);
        var after = await SignInAsync(user.Username);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(AdminOnly, after)).StatusCode);
    }

    [Fact]
    public async Task AnUnchangedSession_KeepsWorking_WhateverHappensToOtherAccounts()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "rev_kept");
        var neighbour = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "rev_neighbour");
        var cookie = await SignInAsync(user.Username);

        await ExecuteAsync("UPDATE users SET password_hash = @hash WHERE uuid = @id", neighbour.Guid,
            ("hash", DefaultAccounts.LockedForDefaultPassword));
        await ExecuteAsync("DELETE FROM users WHERE uuid = @id", neighbour.Guid);

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(Me, cookie)).StatusCode);
        Assert.Equal(0, await RevokedCountAsync(user.Guid, null));
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private HttpClient NewClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    /// <summary>Signs in and returns the session cookie, ready for a Cookie header.</summary>
    private async Task<string> SignInAsync(string username)
    {
        var login = await NewClient().PostAsJsonAsync("/api/login", new { username, password = EndpointTestSupport.Password });
        Assert.True(login.IsSuccessStatusCode, $"Login failed: {(int)login.StatusCode}");
        return login.Headers.GetValues("Set-Cookie")
            .Select(c => c.Split(';')[0])
            .Single(c => c.StartsWith("HedgehogAuth=", StringComparison.Ordinal));
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return await NewClient().SendAsync(request);
    }

    private async Task ExecuteAsync(string sql, Guid id, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<int> RevokedCountAsync(Guid accountId, string? reason)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM user_security_events WHERE event_type = 'Session.Revoked' AND user_id = @id " +
            "AND (@reason::text IS NULL OR metadata->>'reason' = @reason)", conn);
        cmd.Parameters.AddWithValue("id", accountId);
        cmd.Parameters.Add(new NpgsqlParameter("reason", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)reason ?? DBNull.Value });
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }
}
