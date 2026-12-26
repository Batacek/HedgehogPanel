using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Administrators setting somebody's password, and changing who is an administrator: both end the
/// sessions of that user at once.
/// </summary>
[Collection("IntegrationTests")]
public class AdminPasswordTests : IClassFixture<PasswordWebApplicationFactory>
{
    private const string New = "Set_By_The_Admin_1";

    private readonly PostgreSqlFixture _db;
    private readonly PasswordWebApplicationFactory _app;

    public AdminPasswordTests(PostgreSqlFixture db, PasswordWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    private Task<string?> ReasonsAsync(Guid user) =>
        ScalarAsync("SELECT string_agg(coalesce(revoked_reason, 'live'), ',' ORDER BY started_at) FROM user_sessions WHERE user_uuid = @user", ("user", user));

    private Task<HttpResponseMessage> SetAsync(string? cookie, string username, string? newPassword) =>
        _app.SendAsync(HttpMethod.Put, $"/api/admin/users/{username}/password", cookie, new { newPassword });

    [Fact]
    public async Task ASetPassword_SignsTheUserOut_AndReplacesTheOldOne()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "set_admin");
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "set_user");
        var admins = await _app.SignInAsync(admin.Username);
        var users = await _app.SignInAsync(user.Username);

        var set = await SetAsync(admins, user.Username, New);

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Empty(PasswordWebApplicationFactory.SessionCookiesOf(set));
        Assert.Equal("password set by an administrator", await ReasonsAsync(user.Guid));
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(users));
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(admins));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TrySignInAsync(user.Username, EndpointTestSupport.Password)).StatusCode);
        await _app.SignInAsync(user.Username, New);
        Assert.Equal($"{admin.Guid}|{user.Username}", await ScalarAsync(
            "SELECT actor_user_id || '|' || (metadata->>'username') FROM user_security_events WHERE event_type = 'User.PasswordSet' AND user_id = @user AND success", ("user", user.Guid)));
    }

    [Fact]
    public async Task ALockedAccount_CanSignInAgainWithTheNewPassword()
    {
        await _db.CleanDatabaseAsync();
        var admins = await _app.SignInAsync((await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "lock_admin")).Username);
        var locked = await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, "set_locked", DefaultAccounts.LockedForDefaultPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TrySignInAsync(locked.Username, New)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SetAsync(admins, locked.Username, New)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(await _app.SignInAsync(locked.Username, New)));
    }

    [Fact]
    public async Task WhoMayNot_AndWhatIsNotAcceptable_ChangesNothing()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "deny_admin");
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "deny_user");
        var admins = await _app.SignInAsync(admin.Username);
        var users = await _app.SignInAsync(user.Username);
        var before = await ScalarAsync("SELECT string_agg(password_hash, ',' ORDER BY username) FROM users");

        Assert.Equal(HttpStatusCode.Forbidden, (await SetAsync(users, admin.Username, New)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetAsync(users, user.Username, New)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SetAsync(null, user.Username, New)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetAsync(admins, "nobody_here", New)).StatusCode);
        // The own account, however its name is written.
        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(admins, admin.Username, New)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(admins, $"%20{admin.Username}%20", New)).StatusCode);
        foreach (var bad in new[] { null, "", "elevenchars", "               ", new string('x', 257) })
            Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync(admins, user.Username, bad)).StatusCode);

        Assert.Equal(before, await ScalarAsync("SELECT string_agg(password_hash, ',' ORDER BY username) FROM users"));
        Assert.Equal("live", await ReasonsAsync(user.Guid));
        Assert.Equal("live", await ReasonsAsync(admin.Guid));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_security_events WHERE event_type = 'User.PasswordSet'"));
    }

    [Fact]
    public async Task BecomingAnAdministratorAndBack_EndsUnusedSessionsToo_SoNoneComesBack()
    {
        await _db.CleanDatabaseAsync();
        var admins = await _app.SignInAsync((await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "group_admin")).Username);
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "group_user");
        var asUser = await _app.SignInAsync(user.Username);

        Assert.Equal(HttpStatusCode.OK, (await MemberAsync(HttpMethod.Post, "admin", new { username = user.Username, priority = 1 })).StatusCode);
        Assert.Equal("account changed", await ReasonsAsync(user.Guid));
        var asAdmin = await _app.SignInAsync(user.Username);

        // Neither session is used before the membership is what it was at their sign-in.
        Assert.Equal(HttpStatusCode.OK, (await MemberAsync(HttpMethod.Delete, $"admin/members/{user.Username}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(asUser));
        Assert.Equal(HttpStatusCode.OK, (await MemberAsync(HttpMethod.Post, "admin", new { username = user.Username, priority = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(asAdmin, "/api/admin/users"));
        Assert.Equal("account changed,account changed", await ReasonsAsync(user.Guid));

        Task<HttpResponseMessage> MemberAsync(HttpMethod method, string path, object? body) =>
            _app.SendAsync(method, "/api/admin/groups/" + (body == null ? path : path + "/members"), admins, body);
    }

    [Fact]
    public async Task ChangesOfAMembershipThatDoNotMakeAnAdministrator_EndNothing()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "prio_admin");
        var other = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "prio_other");
        var admins = await _app.SignInAsync(admin.Username);
        var others = await _app.SignInAsync(other.Username);
        await Sessions.ExecuteAsync(_db.ConnectionString, "INSERT INTO groups (name) VALUES ('staff')");

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Post, "admin/members", new { username = other.Username, priority = 7 }), // only another priority
                     (HttpMethod.Post, "staff/members", new { username = other.Username, priority = 7 }),
                     (HttpMethod.Delete, $"staff/members/{other.Username}", null),
                     (HttpMethod.Delete, $"staff/members/{other.Username}", null)
                 })
            Assert.Equal(HttpStatusCode.OK, (await _app.SendAsync(method, "/api/admin/groups/" + path, admins, body)).StatusCode);

        Assert.Equal("live", await ReasonsAsync(other.Guid));
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(others, "/api/admin/users"));
    }
}
