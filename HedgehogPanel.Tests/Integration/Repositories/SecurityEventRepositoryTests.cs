using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>Reading the audit log: filters, pages and bounds.</summary>
[Collection("IntegrationTests")]
public class SecurityEventRepositoryTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    private readonly PostgreSqlFixture _db;
    private readonly SecurityEventRepository _repository;

    public SecurityEventRepositoryTests(PostgreSqlFixture db)
    {
        _db = db;
        _repository = new SecurityEventRepository(new EndpointTestConnectionFactory(db.ConnectionString));
    }

    // ---- Seeding ------------------------------------------------------------------------------

    private async Task<Guid> UserAsync(string username)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO users (uuid, username, email, password_hash) VALUES (@id, @name, @mail, 'x')", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", username);
        cmd.Parameters.AddWithValue("mail", $"{Guid.NewGuid():N}@hedgehog.batacek.eu");
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<Guid> EventAsync(string type, DateTime at, Guid? user = null, Guid? actor = null, bool success = true,
        string ip = "10.0.0.1", string? userAgent = null, string? metadata = null, Guid? id = null)
    {
        var eventId = id ?? Guid.NewGuid();
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO user_security_events (id, user_id, actor_user_id, event_type, occurred_at_utc, ip_address, user_agent, success, metadata)
            VALUES (@id, @user, @actor, @type, @at, @ip, @agent, @success, @metadata::jsonb)
            """, conn);
        cmd.Parameters.AddWithValue("id", eventId);
        cmd.Parameters.Add(new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = (object?)user ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("actor", NpgsqlDbType.Uuid) { Value = (object?)actor ?? DBNull.Value });
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("ip", ip);
        cmd.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Text) { Value = (object?)userAgent ?? DBNull.Value });
        cmd.Parameters.AddWithValue("success", success);
        cmd.Parameters.Add(new NpgsqlParameter("metadata", NpgsqlDbType.Text) { Value = (object?)metadata ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync();
        return eventId;
    }

    private async Task<List<Guid>> IdsAsync(SecurityEventFilter filter, int limit = 100) =>
        (await _repository.ListAsync(filter, limit)).Select(e => e.Id).ToList();

    // ---- Order and contents -------------------------------------------------------------------

    [Fact]
    public async Task Events_ComeNewestFirst_WithTheUsernamesOfTheAccountsTheyName()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var admin = await UserAsync("root_admin");
        var gone = Guid.NewGuid(); // a deleted account
        var older = await EventAsync("User.Login.Success", T0, user: alice, userAgent: "Firefox", metadata: """{"authMethod":"password"}""");
        var newer = await EventAsync("User.Deleted", T0.AddMinutes(1), user: gone, actor: admin, ip: "192.0.2.5");

        var events = await _repository.ListAsync(new SecurityEventFilter(), 10);

        Assert.Equal(new[] { newer, older }, events.Select(e => e.Id));
        var deleted = events[0];
        Assert.Equal("User.Deleted", deleted.EventType);
        Assert.Equal(T0.AddMinutes(1), deleted.OccurredAtUtc);
        Assert.Equal(DateTimeKind.Utc, deleted.OccurredAtUtc.Kind);
        Assert.Equal(gone, deleted.UserId);
        Assert.Null(deleted.Username);
        Assert.Equal(admin, deleted.ActorUserId);
        Assert.Equal("root_admin", deleted.ActorUsername);
        Assert.Equal("192.0.2.5", deleted.IpAddress);
        Assert.Null(deleted.UserAgent);
        Assert.Null(deleted.MetadataJson);
        var login = events[1];
        Assert.Equal("alice", login.Username);
        Assert.Null(login.ActorUserId);
        Assert.Equal("Firefox", login.UserAgent);
        Assert.Contains("password", login.MetadataJson);
    }

    [Fact]
    public async Task EventsAtTheSameInstant_HaveAFixedOrder_ByIdDescending()
    {
        await _db.CleanDatabaseAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
            ids.Add(await EventAsync("User.Login.Failed", T0, success: false));

        var listed = await IdsAsync(new SecurityEventFilter());

        // PostgreSQL orders UUIDs by their bytes, the same order as their hex text.
        Assert.Equal(ids.OrderByDescending(id => id.ToString(), StringComparer.Ordinal).ToList(), listed);
    }

    [Fact]
    public async Task ALongUserAgent_IsCutOff()
    {
        await _db.CleanDatabaseAsync();
        await EventAsync("User.Login.Failed", T0, userAgent: new string('A', 20_000));

        var single = Assert.Single(await _repository.ListAsync(new SecurityEventFilter(), 10));

        Assert.Equal(ISecurityEventRepository.MaxUserAgentLength, single.UserAgent!.Length);
    }

    // ---- Filters ------------------------------------------------------------------------------

    [Fact]
    public async Task EachFilter_KeepsOnlyTheMatchingEvents()
    {
        await _db.CleanDatabaseAsync();
        var alice = await UserAsync("alice");
        var bob = await UserAsync("bob");
        var aliceLogin = await EventAsync("User.Login.Success", T0, user: alice, ip: "203.0.113.1");
        var bobDeletesSomeone = await EventAsync("User.Deleted", T0.AddMinutes(1), user: Guid.NewGuid(), actor: bob, ip: "203.0.113.2");
        var failedAsAlice = await EventAsync("User.Login.Failed", T0.AddMinutes(2), success: false, ip: "198.51.100.9",
            metadata: """{"username":"alice","failureReason":"Invalid credentials"}""");
        var failedAsNobody = await EventAsync("User.Login.Failed", T0.AddMinutes(3), success: false, ip: "198.51.100.9",
            metadata: """{"username":"mallory"}""");
        var bobUnlocksAlice = await EventAsync("User.Unlocked", T0.AddMinutes(4), actor: bob, ip: "203.0.113.2",
            metadata: """{"username":"alice","unlockedIp":"198.51.100.9"}""");

        Assert.Equal(new[] { failedAsNobody, failedAsAlice }, await IdsAsync(new SecurityEventFilter { EventTypes = ["User.Login.Failed"] }));
        Assert.Empty(await IdsAsync(new SecurityEventFilter { EventTypes = ["User.Login"] })); // exact, not a prefix
        Assert.Equal(new[] { bobUnlocksAlice, failedAsNobody, failedAsAlice, bobDeletesSomeone },
            await IdsAsync(new SecurityEventFilter { EventTypes = ["User.Login.Failed", "User.Deleted", "User.Unlocked", "No.Such.Type"] }));

        // About the user or done by them.
        Assert.Equal(new[] { aliceLogin }, await IdsAsync(new SecurityEventFilter { UserId = alice }));
        Assert.Equal(new[] { bobUnlocksAlice, bobDeletesSomeone }, await IdsAsync(new SecurityEventFilter { UserId = bob }));

        // By username also the events that only name the user, such as a failed sign-in.
        Assert.Equal(new[] { bobUnlocksAlice, failedAsAlice, aliceLogin }, await IdsAsync(new SecurityEventFilter { Username = "alice" }));
        Assert.Equal(new[] { bobUnlocksAlice, bobDeletesSomeone }, await IdsAsync(new SecurityEventFilter { Username = "bob" }));
        Assert.Equal(new[] { failedAsNobody }, await IdsAsync(new SecurityEventFilter { Username = "mallory" }));
        Assert.Empty(await IdsAsync(new SecurityEventFilter { Username = "Alice" })); // usernames match exactly

        Assert.Equal(new[] { failedAsNobody, failedAsAlice }, await IdsAsync(new SecurityEventFilter { Success = false }));
        Assert.Equal(3, (await IdsAsync(new SecurityEventFilter { Success = true })).Count);

        // From inclusive, to exclusive.
        Assert.Equal(new[] { failedAsAlice, bobDeletesSomeone },
            await IdsAsync(new SecurityEventFilter { FromUtc = T0.AddMinutes(1), ToUtc = T0.AddMinutes(3) }));

        Assert.Equal(new[] { failedAsNobody, failedAsAlice }, await IdsAsync(new SecurityEventFilter { IpAddress = "198.51.100.9" }));

        // Together, every condition must hold.
        Assert.Equal(new[] { failedAsAlice }, await IdsAsync(new SecurityEventFilter
        {
            Username = "alice", Success = false, IpAddress = "198.51.100.9", FromUtc = T0, ToUtc = T0.AddHours(1)
        }));
    }

    [Fact]
    public async Task FilterValuesThatLookLikeSql_AreMatchedAsPlainText()
    {
        await _db.CleanDatabaseAsync();
        var odd = await EventAsync("x' OR '1'='1", T0, ip: "1;DROP TABLE users", metadata: """{"username":"a' OR 'a'='a"}""");
        await EventAsync("User.Login.Success", T0.AddMinutes(1));

        Assert.Empty(await IdsAsync(new SecurityEventFilter { EventTypes = ["' OR '1'='1"] }));
        Assert.Empty(await IdsAsync(new SecurityEventFilter { Username = "' OR 1=1 --" }));
        Assert.Empty(await IdsAsync(new SecurityEventFilter { IpAddress = "x'; DROP TABLE user_security_events; --" }));
        Assert.Equal(new[] { odd }, await IdsAsync(new SecurityEventFilter { EventTypes = ["x' OR '1'='1"] }));
        Assert.Equal(new[] { odd }, await IdsAsync(new SecurityEventFilter { Username = "a' OR 'a'='a" }));
        Assert.Equal(new[] { odd }, await IdsAsync(new SecurityEventFilter { IpAddress = "1;DROP TABLE users" }));
        Assert.Equal(2, (await IdsAsync(new SecurityEventFilter())).Count);
    }

    // ---- Pages and bounds ---------------------------------------------------------------------

    [Fact]
    public async Task PagesFromCursors_CoverEveryEventOnce_EvenAtTheSameInstant()
    {
        await _db.CleanDatabaseAsync();
        for (var i = 0; i < 7; i++)
            await EventAsync("User.Login.Failed", i < 4 ? T0 : T0.AddTicks(10 * i)); // microseconds, as PostgreSQL keeps them
        var all = await IdsAsync(new SecurityEventFilter());

        var paged = new List<Guid>();
        SecurityEventCursor? before = null;
        while (true)
        {
            var page = await _repository.ListAsync(new SecurityEventFilter { Before = before }, 2);
            paged.AddRange(page.Select(e => e.Id));
            if (page.Count < 2) break;
            before = new SecurityEventCursor(page[^1].OccurredAtUtc, page[^1].Id);
        }

        Assert.Equal(7, all.Count);
        Assert.Equal(all, paged);
    }

    [Fact]
    public async Task NoMoreThanTheLimit_IsReturned_AndTheLimitIsBounded()
    {
        await _db.CleanDatabaseAsync();
        for (var i = 0; i < 5; i++)
            await EventAsync("User.Login.Failed", T0.AddSeconds(i));

        Assert.Equal(3, (await IdsAsync(new SecurityEventFilter(), 3)).Count);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _repository.ListAsync(new SecurityEventFilter(), 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _repository.ListAsync(new SecurityEventFilter(), ISecurityEventRepository.MaxLimit + 1));
    }

    [Fact]
    public async Task DeletingOldEvents_TakesOnlyThoseBeforeTheCutoff_OldestFirst_InBatches()
    {
        await _db.CleanDatabaseAsync();
        var oldest = await EventAsync("User.Login.Failed", T0.AddDays(-40));
        var old = await EventAsync("User.Login.Failed", T0.AddDays(-35));
        var atCutoff = await EventAsync("User.Login.Failed", T0.AddDays(-30));
        var recent = await EventAsync("User.Login.Success", T0.AddDays(-1));

        Assert.Equal(1, await _repository.DeleteOlderThanAsync(T0.AddDays(-30), 1));
        Assert.DoesNotContain(oldest, await IdsAsync(new SecurityEventFilter()));
        Assert.Equal(1, await _repository.DeleteOlderThanAsync(T0.AddDays(-30), 10));
        Assert.Equal(0, await _repository.DeleteOlderThanAsync(T0.AddDays(-30), 10));

        Assert.Equal(new[] { recent, atCutoff }, await IdsAsync(new SecurityEventFilter()));
        Assert.DoesNotContain(old, await IdsAsync(new SecurityEventFilter()));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _repository.DeleteOlderThanAsync(T0, 0));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.DeleteOlderThanAsync(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), 10));
    }

    [Fact]
    public async Task ATimeNotInUtc_IsRefused_SoNoTimeZoneCanShiftIt()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.ListAsync(new SecurityEventFilter { FromUtc = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Local) }, 10));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _repository.ListAsync(new SecurityEventFilter { ToUtc = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Unspecified) }, 10));
    }

    [Fact]
    public async Task TheNewestFirstPage_AndTheNarrowFilters_CanBeReadFromAnIndex()
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        // A test table is too small for the planner to prefer an index on its own. SET LOCAL
        // ends with the transaction, so the pooled connection goes back unchanged.
        await using var transaction = await conn.BeginTransactionAsync();
        await using (var settings = new NpgsqlCommand(
            "SET LOCAL enable_seqscan = off; SET LOCAL enable_sort = off; SET LOCAL enable_bitmapscan = off", conn, transaction))
            await settings.ExecuteNonQueryAsync();

        var plan = await PlanAsync(conn, transaction, """
            SELECT id FROM user_security_events e
            WHERE (e.occurred_at_utc, e.id) < (now(), gen_random_uuid())
            ORDER BY e.occurred_at_utc DESC, e.id DESC LIMIT 51
            """);
        var byName = await PlanAsync(conn, transaction, """
            SELECT id FROM user_security_events e
            WHERE e.metadata->>'username' = 'alice'
            ORDER BY e.occurred_at_utc DESC LIMIT 51
            """);
        var byAddress = await PlanAsync(conn, transaction, """
            SELECT id FROM user_security_events e
            WHERE e.ip_address = '192.0.2.1'
            ORDER BY e.occurred_at_utc DESC LIMIT 51
            """);

        Assert.Contains("idx_user_security_events_time", plan);
        Assert.DoesNotContain("Sort", plan);
        Assert.Contains("idx_user_security_events_username_time", byName);
        Assert.Contains("idx_user_security_events_ip_time", byAddress);
    }

    private static async Task<string> PlanAsync(NpgsqlConnection conn, NpgsqlTransaction transaction, string sql)
    {
        await using var explain = new NpgsqlCommand("EXPLAIN " + sql, conn, transaction);
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        return string.Join("\n", lines);
    }
}
