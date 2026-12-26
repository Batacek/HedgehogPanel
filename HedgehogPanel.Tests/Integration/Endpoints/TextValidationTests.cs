using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// That every endpoint which stores a name, a description or an e-mail refuses text the rules do
/// not allow with a message, stores nothing then, and stores everything else as it was typed.
/// </summary>
[Collection("IntegrationTests")]
public class TextValidationTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string Czech = "P\u0159\u00ed\u0161 \u017dlu\u0165ou\u010dk\u00fd-K\u016f\u0148";
    private const string Markup = "<img src=x onerror=alert(1)>";

    // One of each kind; the unit tests of the rules have them all.
    private static readonly string[] BadNames = ["line\nbreak", "nul\0", "\u001b[31mred", "a\u202eb", "\u202e"];

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public TextValidationTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task CreateUser_RefusesBadNamesAndEmails()
    {
        var client = await AdminClientAsync("text_user");
        object User(string email = "new@hedgehog.batacek.eu", string? first = null, string? middle = null, string? last = null) =>
            new { username = "new_user", email, password = EndpointTestSupport.Password, firstName = first, middleName = middle, lastName = last };

        foreach (var bad in BadNames.Append(new string('n', 101)))
        {
            await AssertRefusedAsync(await client.PostAsJsonAsync("/api/admin/users", User(first: bad)), "First name");
        }

        await AssertRefusedAsync(await client.PostAsJsonAsync("/api/admin/users", User(middle: "a\r\nb")), "Middle name");
        await AssertRefusedAsync(await client.PostAsJsonAsync("/api/admin/users", User(last: "a\u2028b")), "Last name");

        foreach (var bad in new[]
                 {
                     "no address", "new@", "New <new@hedgehog.batacek.eu>", "new@hedgehog.batacek.eu,other@hedgehog.batacek.eu",
                     "new@hedgehog.batacek.eu\r\nBcc: other@hedgehog.batacek.eu", "new(comment)@hedgehog.batacek.eu",
                     "new@hedgehog.batacek.eu\0", new string('n', 255 - "@hedgehog.batacek.eu".Length) + "@hedgehog.batacek.eu"
                 })
        {
            await AssertRefusedAsync(await client.PostAsJsonAsync("/api/admin/users", User(email: bad)), "E-mail");
        }

        Assert.Equal(0L, await CountAsync("users WHERE username = 'new_user'"));
    }

    [Fact]
    public async Task CreateGroupAndServer_RefuseBadNamesAndDescriptions()
    {
        var client = await AdminClientAsync("text_group");
        var before = await CountAsync("groups");

        foreach (var (route, what, max) in new[] { ("/api/admin/groups", "Group name", 64), ("/api/admin/servers", "Server name", 100) })
        {
            foreach (var bad in BadNames.Append("\u200b\u200c").Append(new string('n', max + 1)))
                await AssertRefusedAsync(await client.PostAsJsonAsync(route, new { name = bad, description = "fine" }), what);
            foreach (var bad in new[] { "nul\0", "over\rwritten", "a\u202eb", new string('d', 501) })
                await AssertRefusedAsync(await client.PostAsJsonAsync(route, new { name = "fine", description = bad }), "Description");
        }

        Assert.Equal(before, await CountAsync("groups"));
        Assert.Equal(0L, await CountAsync("servers"));
    }

    [Fact]
    public async Task CreateAndUpdateNode_RefuseBadTextAndZones()
    {
        var client = await AdminClientAsync("text_node");
        var created = await client.PostAsJsonAsync("/api/nodes", Node("kept"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        foreach (var send in new Func<object, Task<HttpResponseMessage>>[]
                 {
                     node => client.PostAsJsonAsync("/api/nodes", node),
                     node => client.PutAsJsonAsync($"/api/nodes/{id}", node)
                 })
        {
            foreach (var bad in BadNames.Append("\u200b").Append(new string('n', 65)))
                await AssertRefusedAsync(await send(Node(bad)), "Node name");
            foreach (var bad in new[] { "nul\0", "a\u202eb", new string('d', 501) })
                await AssertRefusedAsync(await send(Node("changed", description: bad)), "Description");
            await AssertRefusedAsync(await send(Node("changed", address: "2001:db8::1%" + new string('z', 33))), "The zone");
            await AssertRefusedAsync(await send(Node("changed", address: "2001:db8::1%eth0\nx")), "The zone");
        }

        Assert.Equal(1L, await CountAsync("nodes"));
        Assert.Equal(1L, await CountAsync("nodes WHERE name = 'kept' AND ip_address = '10.0.0.5' AND description IS NULL"));
    }

    [Fact]
    public async Task AddCertificateAuthority_RefusesBadNames()
    {
        var client = await AdminClientAsync("text_ca");
        using var authority = TestCertificates.Authority();
        var certificate = TestCertificates.Pem(authority);

        foreach (var bad in BadNames.Append("\u200b").Append(new string('n', 101)))
            await AssertRefusedAsync(await client.PostAsJsonAsync("/api/admin/daemon-authorities", new { name = bad, certificate }), "Name");

        Assert.Equal(0L, await CountAsync("daemon_certificate_authorities"));
        var good = await client.PostAsJsonAsync("/api/admin/daemon-authorities", new { name = Czech, certificate });
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
    }

    [Fact]
    public async Task HalfOfATwoUnitCharacter_IsNeverStored()
    {
        var client = await AdminClientAsync("text_half");

        // JsonSerializer would repair it, so the request is written by hand.
        var response = await client.PostAsync("/api/admin/servers",
            new StringContent("""{"name":"half \ud83e of one"}""", Encoding.UTF8, "application/json"));

        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(0L, await CountAsync("servers"));
    }

    [Fact]
    public async Task OrdinaryAndOddText_IsStoredTrimmed_AndComesBackAsPlainJson()
    {
        var client = await AdminClientAsync("text_good");

        var user = await client.PostAsJsonAsync("/api/admin/users", new
        {
            username = "good_user", email = " ji\u0159\u00ed+panel@p\u0159\u00edklad.cz ", password = EndpointTestSupport.Password,
            firstName = $" {Czech} ", middleName = "\u200b", lastName = Markup
        });
        Assert.Equal(HttpStatusCode.OK, user.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/groups",
            new { name = $" {Markup}\n", description = "first line\nsecond line" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/servers",
            new { name = Czech, description = $" {Markup}\r\nO'Brien " })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/nodes",
            Node("\u0639\u0644\u06cc\u200c\u0631\u0636\u0627 \U0001f994", description: " \u200b"))).StatusCode);

        var users = await client.GetAsync("/api/admin/users");
        Assert.Equal("application/json", users.Content.Headers.ContentType?.MediaType);
        // The text itself comes back; the page that shows it escapes it.
        var storedUser = Find(await users.Content.ReadFromJsonAsync<JsonElement>(), "username", "good_user");
        Assert.Equal("ji\u0159\u00ed+panel@p\u0159\u00edklad.cz", storedUser.GetProperty("email").GetString());
        Assert.Equal(Czech, storedUser.GetProperty("firstName").GetString());
        Assert.Equal(JsonValueKind.Null, storedUser.GetProperty("middleName").ValueKind);
        Assert.Equal(Markup, storedUser.GetProperty("lastName").GetString());

        var group = Find(await client.GetFromJsonAsync<JsonElement>("/api/admin/groups"), "name", Markup);
        Assert.Equal("first line\nsecond line", group.GetProperty("description").GetString());

        foreach (var route in new[] { "/api/admin/servers", "/api/servers" })
        {
            var server = Find(await client.GetFromJsonAsync<JsonElement>(route), "name", Czech);
            Assert.Equal($"{Markup}\r\nO'Brien", server.GetProperty("description").GetString());
        }

        Assert.Equal(1L, await CountAsync("nodes WHERE name = '\u0639\u0644\u06cc\u200c\u0631\u0636\u0627 \U0001f994' AND description IS NULL"));
    }

    [Fact]
    public async Task UnlockUser_NeedsAnIpAddress()
    {
        var client = await AdminClientAsync("text_unlock");
        const string route = "/api/admin/users/someone/unlock";

        foreach (var bad in new[] { "office", "10", "198.51.100.7:80", "198.51.100.0/24", "198.51.100.7\nforged", "" })
            await AssertRefusedAsync(await client.PostAsJsonAsync(route, new { clientIp = bad }), "Client IP");
        Assert.Equal(0L, await CountAsync("user_security_events WHERE event_type = 'User.Unlocked'"));

        foreach (var good in new[] { " 198.51.100.7 ", "2001:DB8::7" })
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(route, new { clientIp = good })).StatusCode);
        Assert.Equal(1L, await CountAsync("user_security_events WHERE metadata->>'unlockedIp' = '198.51.100.7'"));
        Assert.Equal(1L, await CountAsync("user_security_events WHERE metadata->>'unlockedIp' = '2001:db8::7'"));
    }

    private static object Node(string name, string address = "10.0.0.5", string? description = null) =>
        new { name, ipAddress = address, port = 50051, description };

    private static JsonElement Find(JsonElement list, string key, string value) =>
        list.EnumerateArray().Single(e => e.GetProperty(key).GetString() == value);

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string messageStart)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{messageStart}: {(int)response.StatusCode} {body}");
        Assert.StartsWith(messageStart, JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }

    private async Task<long> CountAsync(string from)
    {
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {from}", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<HttpClient> AdminClientAsync(string prefix)
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, admin.Username);
        return client;
    }
}
