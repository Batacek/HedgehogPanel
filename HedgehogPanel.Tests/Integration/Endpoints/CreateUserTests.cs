using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Administrators creating users, who are members of a group from the start if one is chosen.</summary>
[Collection("IntegrationTests")]
public class CreateUserTests : IClassFixture<PasswordWebApplicationFactory>
{
    private const string Password = "Chosen_By_The_Admin_1";

    private readonly PostgreSqlFixture _db;
    private readonly PasswordWebApplicationFactory _app;

    public CreateUserTests(PostgreSqlFixture db, PasswordWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    /// <summary>The names of the groups <paramref name="username"/> is in, or null when there is no such user.</summary>
    private Task<string?> GroupsOfAsync(string username) => ScalarAsync(
        "SELECT coalesce(string_agg(g.name, ',' ORDER BY g.name), '') FROM users u LEFT JOIN user_groups ug ON ug.user_uuid = u.uuid " +
        "LEFT JOIN groups g ON g.uuid = ug.group_uuid WHERE u.username = @username GROUP BY u.uuid", ("username", username));

    private Task<HttpResponseMessage> CreateAsync(string? cookie, string username, string? group, string password = Password) =>
        _app.SendAsync(HttpMethod.Post, "/api/admin/users", cookie, new { username, email = $"{username}@hedgehog.batacek.eu", password, group });

    /// <summary>An administrator's cookie, and the groups <paramref name="groups"/> next to <c>admin</c>.</summary>
    private async Task<string> AdminAsync(string prefix, params string[] groups)
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, prefix);
        foreach (var name in groups)
            await ScalarAsync("INSERT INTO groups (uuid, name) VALUES (gen_random_uuid(), @name) RETURNING name", ("name", name));
        return await _app.SignInAsync(admin.Username);
    }

    [Fact]
    public async Task WithAGroup_TheUserIsAMember_ButNoAdministrator()
    {
        var admin = await AdminAsync("create_group", "default");

        var response = await CreateAsync(admin, "new_member", "default");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isAdmin").GetBoolean());
        Assert.Equal("default", await GroupsOfAsync("new_member"));
        var user = await _app.SignInAsync("new_member", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await _app.SendAsync(HttpMethod.Get, "/api/admin/users", user)).StatusCode);
    }

    [Theory]
    [InlineData("admin", "admin")]
    [InlineData(" admin\t", "admin")]
    // Another group, which the panel takes for the one of administrators too.
    [InlineData("ADMIN", "ADMIN")]
    public async Task WithTheGroupOfAdministrators_TheUserIsOne_AndTheAuditLogSaysSo(string requested, string stored)
    {
        var admin = await AdminAsync("create_admin", "ADMIN");

        var response = await CreateAsync(admin, "new_admin", requested);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isAdmin").GetBoolean());
        Assert.Equal(stored, await GroupsOfAsync("new_admin"));
        var user = await _app.SignInAsync("new_admin", Password);
        var log = await _app.SendAsync(HttpMethod.Get, "/api/admin/audit?eventType=User.Created", user);
        Assert.Equal(HttpStatusCode.OK, log.StatusCode);
        var created = Assert.Single((await log.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray());
        Assert.StartsWith("create_admin", created.GetProperty("actorUsername").GetString());
        var details = created.GetProperty("details");
        Assert.Equal("new_admin", details.GetProperty("username").GetString());
        Assert.Equal(stored, details.GetProperty("group").GetString());
        Assert.DoesNotContain(Password, details.GetRawText());
    }

    [Fact]
    public async Task WithoutAGroup_TheUserIsInNone()
    {
        var admin = await AdminAsync("create_none", "default");

        Assert.Equal(HttpStatusCode.OK, (await _app.SendAsync(HttpMethod.Post, "/api/admin/users", admin,
            new { username = "as_before", email = "as_before@hedgehog.batacek.eu", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CreateAsync(admin, "null_group", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CreateAsync(admin, "empty_group", "")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CreateAsync(admin, "blank_group", "  ")).StatusCode);

        foreach (var username in new[] { "as_before", "null_group", "empty_group", "blank_group" })
            Assert.Equal("", await GroupsOfAsync(username));
    }

    [Fact]
    public async Task AGroupThatDoesNotExist_CreatesNothing()
    {
        var admin = await AdminAsync("create_unknown", "default");

        // The last ones differ from a group only in letter case, which makes them other names.
        foreach (var group in new[] { "missing", "admins", "Default", "Admin" })
        {
            var response = await CreateAsync(admin, "not_created", group);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("Group not found.", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }

        Assert.Null(await GroupsOfAsync("not_created"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*)::text FROM user_security_events WHERE event_type = 'User.Created'"));
    }

    [Fact]
    public async Task AGroupDeletedInTheMeantime_CreatesNothing()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "create_race");
        var groups = new Mock<IGroupService>();
        groups.Setup(g => g.GetGroupByNameAsync("staff")).ReturnsAsync(new Group(Guid.NewGuid(), "staff"));
        await using var app = _app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton(groups.Object)));
        var client = EndpointTestSupport.NewClient(app);
        await EndpointTestSupport.LoginAsync(client, admin.Username);

        var response = await client.PostAsJsonAsync("/api/admin/users",
            new { username = "lost_group", email = "lost_group@hedgehog.batacek.eu", password = Password, group = "staff" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await GroupsOfAsync("lost_group"));
    }

    [Fact]
    public async Task ATakenNameOrABadPassword_ChangesNobodysGroups()
    {
        var admin = await AdminAsync("create_twice", "default");
        Assert.Equal(HttpStatusCode.OK, (await CreateAsync(admin, "taken", "default")).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await CreateAsync(admin, "taken", "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(admin, "short_password", "admin", "elevenchars")).StatusCode);

        Assert.Equal("default", await GroupsOfAsync("taken"));
        Assert.Null(await GroupsOfAsync("short_password"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*)::text FROM user_groups ug JOIN groups g ON g.uuid = ug.group_uuid WHERE g.name = 'admin'"));
    }

    [Fact]
    public async Task OnlyAdministrators_MayCreateUsers()
    {
        await AdminAsync("create_denied", "default");
        var user = await _app.SignInAsync((await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "create_plain")).Username);

        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(user, "by_a_user", "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateAsync(null, "by_nobody", "admin")).StatusCode);

        Assert.Null(await GroupsOfAsync("by_a_user"));
        Assert.Null(await GroupsOfAsync("by_nobody"));
    }
}
