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
        await _sessions.StartAsync(new NewUserSession(id, user, started ?? T0, Persistent: true, "203.0.113.9", userAgent));
        return id;
    }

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

        // An account that is gone by now: the new session cannot be stored, so the old one goes on.
        await Assert.ThrowsAnyAsync<DatabaseException>(() => _sessions.StartAsync(
            new NewUserSession(Guid.NewGuid(), Guid.NewGuid(), T0, false, "203.0.113.9", null), replaces: old));
        Assert.False((await FindAsync(user, old))!.Revoked);

        var fresh = Guid.NewGuid();
        await _sessions.StartAsync(new NewUserSession(fresh, user, T0, false, "203.0.113.9", null), replaces: old);

        Assert.Equal(UserSessionRepository.ReplacedReason, (await FindAsync(user, old))!.RevokedReason);
        Assert.False((await FindAsync(user, fresh))!.Revoked);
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
