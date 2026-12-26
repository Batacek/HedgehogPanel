using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>Storing, ending and deleting sessions.</summary>
[Collection("IntegrationTests")]
public class UserSessionRepositoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgreSqlFixture _db;
    private readonly UserSessionRepository _sessions;
    private readonly AccountRepository _accounts;

    public UserSessionRepositoryTests(PostgreSqlFixture db)
    {
        _db = db;
        var connections = new EndpointTestConnectionFactory(db.ConnectionString);
        _sessions = new UserSessionRepository(connections);
        _accounts = new AccountRepository(connections);
    }

    private async Task<Guid> UserAsync(string name) => (await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, name)).Guid;

    private async Task<Guid> StartAsync(Guid user, DateTimeOffset? started = null, string? userAgent = null)
    {
        var id = Guid.NewGuid();
        Assert.True(await _sessions.StartAsync(new NewUserSession(id, user, started ?? T0, Persistent: true, "203.0.113.9", userAgent), await StateAsync(user)));
        return id;
    }

    private async Task<AccountSessionState> StateAsync(Guid user) => (await _accounts.GetSessionStateAsync(user))!;

    private static NewUserSession NewSession(Guid user, Guid? id = null) => new(id ?? Guid.NewGuid(), user, T0, false, "203.0.113.9", null);

    private async Task<StoredSession?> FindAsync(Guid user, Guid? session) => (await _accounts.GetSessionStateAsync(user, session))!.Session;

    [Fact]
    public async Task ASession_IsFoundWithItsAccountOnly()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_owner");
        var other = await UserAsync("us_other");
        var id = await StartAsync(user);

        Assert.Equal(new StoredSession(T0), await FindAsync(user, id));
        Assert.Null(await FindAsync(other, id));
        Assert.Null(await FindAsync(user, Guid.NewGuid()));
        Assert.Null(await FindAsync(user, null));
    }

    [Fact]
    public async Task AnEndedSession_KeepsItsFirstReason_AndOnlyItsOwnerCanEndIt()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_revoke");
        var other = await UserAsync("us_revoke_other");
        var id = await StartAsync(user);
        var neighbour = await StartAsync(user);

        await _sessions.RevokeAsync(id, other, "not yours", T0);
        Assert.False((await FindAsync(user, id))!.Revoked);

        await _sessions.RevokeAsync(id, user, "logout", T0);
        await _sessions.RevokeAsync(id, user, "account changed", T0.AddMinutes(1));

        Assert.Equal(new StoredSession(T0, Revoked: true, "logout"), await FindAsync(user, id));
        Assert.False((await FindAsync(user, neighbour))!.Revoked);
    }

    [Fact]
    public async Task ANewSession_EndsTheOneItReplaces_OrNothingHappens()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_replace");
        var old = await StartAsync(user);

        // An account that is gone by now, and a session that cannot be stored: the old one goes on.
        var gone = Guid.NewGuid();
        Assert.False(await _sessions.StartAsync(NewSession(gone), new AccountSessionState(gone, "gone", "hh1$x", false), replaces: old));
        await Assert.ThrowsAnyAsync<DatabaseException>(async () => await _sessions.StartAsync(NewSession(user, id: old), await StateAsync(user), replaces: old));
        Assert.False((await FindAsync(user, old))!.Revoked);

        var fresh = Guid.NewGuid();
        Assert.True(await _sessions.StartAsync(NewSession(user, fresh), await StateAsync(user), replaces: old));

        Assert.Equal(UserSessionRepository.ReplacedReason, (await FindAsync(user, old))!.RevokedReason);
        Assert.False((await FindAsync(user, fresh))!.Revoked);
    }

    [Fact]
    public async Task ASession_IsNotStoredForAnAccountThatChangedSinceItWasChecked()
    {
        await _db.CleanDatabaseAsync();
        var user = (await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "us_changed")).Guid;
        var now = await StateAsync(user);

        foreach (var checkedState in new[] { now with { PasswordHash = "hh1$the-old-password" }, now with { IsAdmin = false }, now with { Username = "before" } })
            Assert.False(await _sessions.StartAsync(NewSession(user), checkedState));

        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM user_sessions"));
        Assert.True(await _sessions.StartAsync(NewSession(user), now));
    }

    [Fact]
    public async Task ASetPassword_EndsEverySessionOfItsAccount_AndMayStartOne_OrNothingHappens()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_password");
        var other = await UserAsync("us_password_other");
        var first = await StartAsync(user);
        var signedOut = await StartAsync(user);
        await _sessions.RevokeAsync(signedOut, user, "logout", T0);
        var neighbour = await StartAsync(other);
        var before = await StateAsync(user);

        // Another hash than expected, an account that is gone, and a new session that cannot be stored.
        Assert.Null(await _accounts.SetPasswordAsync(user, "hh1$new", "password changed", expectedHash: "hh1$not-this"));
        Assert.Null(await _accounts.SetPasswordAsync(Guid.NewGuid(), "hh1$new", "password changed"));
        await Assert.ThrowsAnyAsync<DatabaseException>(() => _accounts.SetPasswordAsync(user, "hh1$new", "password changed", newSession: NewSession(user, id: first)));
        Assert.Equal(before, await StateAsync(user));
        Assert.False((await FindAsync(user, first))!.Revoked);

        var fresh = NewSession(user);
        var after = await _accounts.SetPasswordAsync(user, "hh1$new", "password changed", before.PasswordHash, fresh);

        Assert.Equal(before with { PasswordHash = "hh1$new" }, after);
        Assert.Equal("password changed", (await FindAsync(user, first))!.RevokedReason);
        Assert.Equal("logout", (await FindAsync(user, signedOut))!.RevokedReason);
        Assert.False((await FindAsync(user, fresh.Id))!.Revoked);
        Assert.False((await FindAsync(other, neighbour))!.Revoked);
    }

    // The next three hold a transaction open by hand, so what runs meanwhile is certain to meet it.

    [Theory]
    [InlineData("UPDATE users SET password_hash = 'hh1$new' WHERE uuid = @user")]
    // As a change of the membership locks the account's row, though it does not change it.
    [InlineData("SELECT 1 FROM users WHERE uuid = @user FOR NO KEY UPDATE; DELETE FROM user_groups WHERE user_uuid = @user")]
    public async Task ASessionStoredWhileItsAccountIsChanged_WaitsForTheChange_AndIsRefused(string change)
    {
        await _db.CleanDatabaseAsync();
        var user = (await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "us_race")).Guid;
        var checkedState = await StateAsync(user);
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await ExecuteAsync(conn, change, user);

        var signIn = _sessions.StartAsync(NewSession(user), checkedState);
        await AssertWaitsAsync(signIn);
        await transaction.CommitAsync();

        Assert.False(await signIn);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM user_sessions"));
    }

    [Fact]
    public async Task APasswordSetWhileASessionIsBeingStored_WaitsForIt_AndEndsItToo()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_race_store");
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        // As far as StartAsync gets before it commits.
        await ExecuteAsync(conn, "SELECT 1 FROM users WHERE uuid = @user FOR SHARE; " +
            "INSERT INTO user_sessions (uuid, user_uuid, started_at, last_seen_at, persistent, ip_address) VALUES (gen_random_uuid(), @user, now(), now(), false, '203.0.113.9')", user);

        var set = _accounts.SetPasswordAsync(user, "hh1$new", "password changed");
        await AssertWaitsAsync(set);
        await transaction.CommitAsync();

        Assert.NotNull(await set);
        Assert.Equal("password changed", await ScalarAsync("SELECT revoked_reason FROM user_sessions"));
    }

    private static async Task AssertWaitsAsync(Task task)
    {
        await Task.WhenAny(task, Task.Delay(500));
        Assert.False(task.IsCompleted, "It did not wait for the open transaction.");
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, Guid user)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("user", user);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task TheLastSeenTime_IsWrittenOnlyWhenItIsOldEnough()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_seen");
        var id = await StartAsync(user);
        var later = T0.AddMinutes(1);

        await _sessions.TouchAsync(id, later.AddSeconds(-1), T0.AddSeconds(-1));
        Assert.Equal(T0, (await FindAsync(user, id))!.LastSeenAt);

        await _sessions.TouchAsync(id, later, T0);
        Assert.Equal(later, (await FindAsync(user, id))!.LastSeenAt);

        // Another request that decided at the same moment writes nothing more.
        await _sessions.TouchAsync(id, later.AddSeconds(1), T0.AddSeconds(1));
        Assert.Equal(later, (await FindAsync(user, id))!.LastSeenAt);
    }

    [Fact]
    public async Task TheUserAgent_IsCut_WithoutSplittingACharacter()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_agent");

        var plain = await StartAsync(user, userAgent: new string('a', 5000));
        var split = await StartAsync(user, userAgent: new string('a', 511) + "🦔");
        var none = await StartAsync(user);

        Assert.Equal(new string('a', 512), await UserAgentAsync(plain));
        Assert.Equal(new string('a', 511), await UserAgentAsync(split));
        Assert.Null(await UserAgentAsync(none));
    }

    [Fact]
    public async Task OldSessions_AreDeletedInBatches_OldestFirst_RevokedOrNot()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_delete");
        var oldest = await StartAsync(user, T0.AddHours(-3));
        var revoked = await StartAsync(user, T0.AddHours(-2));
        await _sessions.RevokeAsync(revoked, user, "logout", T0);
        var recentlyRevoked = await StartAsync(user, T0.AddTicks(10));
        await _sessions.RevokeAsync(recentlyRevoked, user, "logout", T0);
        var atTheCutoff = await StartAsync(user, T0);

        Assert.Equal(1, await _sessions.DeleteStartedUpToAsync(T0, 1));
        Assert.Null(await FindAsync(user, oldest));
        Assert.NotNull(await FindAsync(user, revoked));

        Assert.Equal(2, await _sessions.DeleteStartedUpToAsync(T0, 100));
        Assert.Null(await FindAsync(user, revoked));
        Assert.Null(await FindAsync(user, atTheCutoff));
        Assert.Equal("logout", (await FindAsync(user, recentlyRevoked))!.RevokedReason);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sessions.DeleteStartedUpToAsync(T0, 0));
    }

    [Fact]
    public async Task DeletingAnAccount_DeletesItsSessions()
    {
        await _db.CleanDatabaseAsync();
        var user = await UserAsync("us_cascade");
        await StartAsync(user);

        await _accounts.DeleteAsync(user);

        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM user_sessions"));
    }

    private async Task<string?> UserAgentAsync(Guid session) =>
        await ScalarAsync("SELECT user_agent FROM user_sessions WHERE uuid = @id", session) as string;

    private async Task<object?> ScalarAsync(string sql, Guid? id = null)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        if (id is { } value) cmd.Parameters.AddWithValue("id", value);
        return await cmd.ExecuteScalarAsync();
    }
}
