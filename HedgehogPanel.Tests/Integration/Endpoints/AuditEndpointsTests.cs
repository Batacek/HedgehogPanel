using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>The audit log endpoint: who may read it, filters, pages and what it shows.</summary>
[Collection("IntegrationTests")]
public class AuditEndpointsTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string Route = "/api/admin/audit";
    private static readonly DateTime T0 = new(2020, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public AuditEndpointsTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task AnAdmin_ListsAndFiltersTheLog_NewestFirst()
    {
        await _db.CleanDatabaseAsync();
        var (client, admin) = await AdminAsync("audit_list");
        var failedAsAlice = await EventAsync("User.Login.Failed", T0.AddMinutes(2), success: false, ip: "198.51.100.9",
            metadata: """{"username":"alice","failureReason":"Invalid credentials","authMethod":"password"}""");
        var lockout = await EventAsync("Security.AccountLockout", T0.AddMinutes(3), ip: "198.51.100.9",
            metadata: """{"username":"alice","threshold":5,"scope":"per-IP"}""");
        var deleted = await EventAsync("User.Deleted", T0.AddMinutes(1), user: Guid.NewGuid(), actor: admin.Guid, ip: "203.0.113.4",
            metadata: """{"username":"carol","performedBy":"admin"}""");

        var all = await GetAsync(client, Route);

        // The admin's own sign-in just now is the newest; the seeded events follow, newest first.
        var items = all.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, items.Count);
        Assert.Equal("User.Login.Success", items[0].GetProperty("eventType").GetString());
        Assert.Equal(admin.Guid, items[0].GetProperty("userId").GetGuid());
        Assert.Equal(admin.Username, items[0].GetProperty("username").GetString());
        Assert.Equal(new[] { lockout, failedAsAlice, deleted }, items.Skip(1).Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, all.GetProperty("nextCursor").ValueKind);

        var deletion = items[3];
        Assert.Equal(admin.Guid, deletion.GetProperty("actorUserId").GetGuid());
        Assert.Equal(admin.Username, deletion.GetProperty("actorUsername").GetString());
        Assert.Equal(JsonValueKind.Null, deletion.GetProperty("username").ValueKind); // the account is gone
        Assert.Equal("203.0.113.4", deletion.GetProperty("ipAddress").GetString());
        Assert.Equal(T0.AddMinutes(1), deletion.GetProperty("occurredAt").GetDateTime().ToUniversalTime());
        Assert.Equal("carol", deletion.GetProperty("details").GetProperty("username").GetString());

        Assert.Equal(new[] { failedAsAlice },
            Ids(await GetAsync(client, $"{Route}?eventType=User.Login.Failed")));
        Assert.Equal(new[] { lockout, failedAsAlice },
            Ids(await GetAsync(client, $"{Route}?eventType=User.Login.Failed,Security.AccountLockout")));
        Assert.Equal(new[] { lockout, failedAsAlice },
            Ids(await GetAsync(client, $"{Route}?username=alice&ipAddress=198.51.100.9")));
        Assert.Equal(new[] { failedAsAlice },
            Ids(await GetAsync(client, $"{Route}?username=alice&success=false")));
        Assert.Equal(new[] { deleted },
            Ids(await GetAsync(client, $"{Route}?userId={admin.Guid}&eventType=User.Deleted")));
        Assert.Equal(new[] { failedAsAlice, deleted },
            Ids(await GetAsync(client, $"{Route}?from=2020-11-01T08:01:00Z&to=2020-11-01T09:03:00%2B01:00")));
        Assert.Empty(Ids(await GetAsync(client, $"{Route}?eventType={Uri.EscapeDataString("x' OR '1'='1")}")));
    }

    [Fact]
    public async Task PagesFollowTheCursor_UntilTheLogEnds()
    {
        await _db.CleanDatabaseAsync();
        var (client, _) = await AdminAsync("audit_pages");
        var seeded = new List<Guid>();
        for (var i = 0; i < 5; i++)
            seeded.Add(await EventAsync("User.Login.Failed", T0.AddSeconds(i), success: false));

        var seen = new List<Guid>();
        var pages = 0;
        string? cursor = null;
        do
        {
            var url = $"{Route}?eventType=User.Login.Failed&limit=2" + (cursor == null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var page = await GetAsync(client, url);
            var ids = Ids(page);
            Assert.True(ids.Count <= 2);
            seen.AddRange(ids);
            cursor = page.GetProperty("nextCursor").GetString();
            pages++;
        } while (cursor != null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Reverse(seeded), seen);
    }

    [Fact]
    public async Task OnlyListedDetails_AreShown_AsJsonABrowserWillNotRender()
    {
        await _db.CleanDatabaseAsync();
        var (client, _) = await AdminAsync("audit_shape");
        await EventAsync("Security.UnauthorizedAccessAttempt", T0, success: false, userAgent: "<script>alert(1)</script>" + new string('A', 2000),
            metadata: """{"username":"eve","path":"/api/admin/<img src=x onerror=alert(1)>","password":"Hunter2!","token":"abc123"}""");

        var response = await client.GetAsync($"{Route}?eventType=Security.UnauthorizedAccessAttempt");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("Hunter2!", raw);
        Assert.DoesNotContain("abc123", raw);
        // Stored text comes back as it was, markup included, so a page that shows it must
        // escape it. The response itself is never read as HTML.
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));

        var item = Assert.Single(JsonDocument.Parse(raw).RootElement.GetProperty("items").EnumerateArray());
        var details = item.GetProperty("details");
        Assert.Equal(new[] { "path", "username" }, details.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal("/api/admin/<img src=x onerror=alert(1)>", details.GetProperty("path").GetString());
        var userAgent = item.GetProperty("userAgent").GetString()!;
        Assert.StartsWith("<script>alert(1)</script>", userAgent);
        Assert.Equal(512, userAgent.Length);
    }

    [Fact]
    public async Task WrongValues_GetA400ThatSaysWhat()
    {
        await _db.CleanDatabaseAsync();
        var (client, _) = await AdminAsync("audit_bad");
        var cases = new (string Query, string Named)[]
        {
            ("limit=0", "limit"),
            ("limit=201", "limit"),
            ("limit=1000000", "limit"),
            ("userId=42", "userId"),
            ("success=maybe", "success"),
            ("from=yesterday", "from"),
            ("from=2026-12-07T10:00:00+01:00", "from"), // an unencoded + arrives as a space
            ("from=2026-12-07&to=2026-12-01", "from"),
            ("cursor=not-a-cursor", "cursor"),
            ($"username={new string('u', 65)}", "username")
        };

        foreach (var (query, named) in cases)
        {
            var response = await client.GetAsync($"{Route}?{query}");

            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{query} gave {(int)response.StatusCode}.");
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains(named, body.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task AUserWhoIsNotAnAdmin_Gets403_AndAnAdminSeesTheAttemptInTheLog()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "audit_plain");
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, user.Username);

        var response = await client.GetAsync($"{Route}?username={user.Username}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("items", await response.Content.ReadAsStringAsync());

        // Recorded by the panel itself, and found by the name of the user who tried.
        var (admin, _) = await AdminAsync("audit_reader");
        var attempt = Assert.Single((await GetAsync(admin, $"{Route}?eventType=Security.UnauthorizedAccessAttempt&username={user.Username}"))
            .GetProperty("items").EnumerateArray());
        Assert.False(attempt.GetProperty("success").GetBoolean());
        Assert.Equal(Route, attempt.GetProperty("details").GetProperty("path").GetString());
        Assert.Equal(user.Username, attempt.GetProperty("details").GetProperty("username").GetString());
    }

    [Fact]
    public async Task SomeoneNotSignedIn_Gets401_NotARedirect()
    {
        var client = EndpointTestSupport.NewClient(_factory);

        var response = await client.GetAsync(Route);

        // ASP.NET still names the login page in Location, but as information, not a redirect.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("items", await response.Content.ReadAsStringAsync());
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private async Task<(HttpClient Client, Account Admin)> AdminAsync(string prefix)
    {
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return (client, admin);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url} gave {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static List<Guid> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

    private async Task<Guid> EventAsync(string type, DateTime at, Guid? user = null, Guid? actor = null, bool success = true,
        string ip = "10.0.0.1", string? userAgent = null, string? metadata = null)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO user_security_events (id, user_id, actor_user_id, event_type, occurred_at_utc, ip_address, user_agent, success, metadata)
            VALUES (@id, @user, @actor, @type, @at, @ip, @agent, @success, @metadata::jsonb)
            """, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.Add(new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = (object?)user ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("actor", NpgsqlDbType.Uuid) { Value = (object?)actor ?? DBNull.Value });
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("ip", ip);
        cmd.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Text) { Value = (object?)userAgent ?? DBNull.Value });
        cmd.Parameters.AddWithValue("success", success);
        cmd.Parameters.Add(new NpgsqlParameter("metadata", NpgsqlDbType.Text) { Value = (object?)metadata ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync();
        return id;
    }
}
