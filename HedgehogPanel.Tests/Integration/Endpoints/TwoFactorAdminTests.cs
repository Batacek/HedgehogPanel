using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;
using static HedgehogPanel.Tests.Integration.TestFixtures.PasswordWebApplicationFactory;
using static HedgehogPanel.Tests.Integration.TestFixtures.SignInWebApplicationFactory;
using static HedgehogPanel.Tests.Integration.TestFixtures.TwoFactorWebApplicationFactory;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Requiring two-factor authentication of administrators, and turning it off for somebody who has lost
/// the phone, in the panel and on the server.
/// </summary>
[Collection("IntegrationTests")]
public class TwoFactorAdminTests(PostgreSqlFixture db, TwoFactorWebApplicationFactory app) : IClassFixture<TwoFactorWebApplicationFactory>, IAsyncLifetime
{
    private const string SettingRoute = "/api/admin/settings/two-factor";

    // One of each way an endpoint asks for an administrator.
    private static readonly string[] AdminRoutes = ["/api/admin/users", "/api/admin/audit", SettingRoute, "/api/admin/daemon-authorities"];

    public async Task InitializeAsync()
    {
        await db.CleanDatabaseAsync();
        await app.Settings.LoadAsync();
        app.Time.Advance(TimeSpan.FromMinutes(5));
    }

    public Task DisposeAsync() => app.Settings.SetTwoFactorRequiredForAdminsAsync(false, null);

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(db.ConnectionString, sql, parameters);

    private Task<(Account Account, TestAuthenticator App)> AdminAsync(string prefix) => app.SeedAsync(db.ConnectionString, prefix, admin: true);

    private Task<HttpResponseMessage> RequireAsync(string? cookie, object? required) =>
        app.SendAsync(HttpMethod.Put, SettingRoute, cookie, new { requiredForAdmins = required });

    private async Task<JsonElement> MeAsync(string cookie) => await BodyOf(await app.SendAsync(HttpMethod.Get, "/api/me", cookie));

    /// <summary>Whether the session may do what only administrators may, and whether the panel says so.</summary>
    private async Task AssertRightsAsync(string cookie, bool has, bool withheld = false)
    {
        foreach (var route in AdminRoutes)
            Assert.Equal((route, has ? HttpStatusCode.OK : HttpStatusCode.Forbidden), (route, await app.StatusOfAsync(cookie, route)));
        var me = await MeAsync(cookie);
        Assert.Equal((has, withheld), (me.GetProperty("isAdmin").GetBoolean(), me.GetProperty("adminRightsWithheld").GetBoolean()));
    }

    // ---- Requiring it --------------------------------------------------------------------------------------

    [Fact]
    public async Task OnceItIsRequired_AdministratorsWithoutIt_LoseTheRightsAtOnce_AndGetThemByTurningItOn()
    {
        var (alice, phone) = await AdminAsync("requires");
        var bob = await EndpointTestSupport.SeedAdminAsync(db.ConnectionString, "without");
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "no_admin");
        var alices = await app.SignInWithCodeAsync(alice.Username, phone.CodeAt(app.Now));
        var bobs = await app.SignInAsync(bob.Username);
        await AssertRightsAsync(bobs, has: true);

        Assert.Equal(HttpStatusCode.OK, (await RequireAsync(alices, true)).StatusCode);

        await AssertRightsAsync(alices, has: true);
        await AssertRightsAsync(bobs, has: false, withheld: true); // the session from before
        Assert.Equal(HttpStatusCode.Forbidden, (await RequireAsync(bobs, false)).StatusCode);
        var again = await app.SignInAsync(bob.Username);
        await AssertRightsAsync(again, has: false, withheld: true); // and a new one
        await AssertRightsAsync(await app.SignInAsync(user.Username), has: false);

        // What everybody may do still works, and so does turning it on.
        var shown = await BodyOf(await app.SendAsync(HttpMethod.Post, AccountRoute + "/setup", again, new { currentPassword = Right }));
        var bobsPhone = new TestAuthenticator(TestTwoFactor.FromBase32(shown.GetProperty("secret").GetString()!), []);
        var enabled = await app.SendAsync(HttpMethod.Post, AccountRoute + "/enable", again,
            new { setup = shown.GetProperty("setup").GetString(), code = bobsPhone.CodeAt(app.Now) });
        await AssertRightsAsync(SessionCookieOf(enabled).Split(';')[0], has: true);
        await AssertRightsAsync(await app.SignInWithCodeAsync(bob.Username, bobsPhone.CodeAt(app.Now, 1)), has: true);
    }

    [Fact]
    public async Task OnceItIsNoLongerRequired_TheRightsAreBackAtOnce()
    {
        var (alice, phone) = await AdminAsync("relaxes");
        var bob = await EndpointTestSupport.SeedAdminAsync(db.ConnectionString, "relaxed");
        var alices = await app.SignInWithCodeAsync(alice.Username, phone.CodeAt(app.Now));
        await RequireAsync(alices, true);
        var bobs = await app.SignInAsync(bob.Username);
        await AssertRightsAsync(bobs, has: false, withheld: true);

        Assert.Equal(HttpStatusCode.OK, (await RequireAsync(alices, false)).StatusCode);

        await AssertRightsAsync(bobs, has: true);
        Assert.Equal("False True|True False", await ScalarAsync("""
            SELECT string_agg(initcap(metadata->>'from') || ' ' || initcap(metadata->>'to'), '|' ORDER BY occurred_at_utc)
            FROM user_security_events WHERE event_type = 'Security.TwoFactorSettingsUpdated' AND actor_user_id = @alice
            """, ("alice", alice.Guid)));
    }

    [Fact]
    public async Task OnlyAnAdministratorWhoHasIt_CanRequireIt()
    {
        var bob = await EndpointTestSupport.SeedAdminAsync(db.ConnectionString, "needs_it");
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "no_admin");
        var bobs = await app.SignInAsync(bob.Username);

        var refused = await RequireAsync(bobs, true);

        Assert.Equal((HttpStatusCode.BadRequest, "TwoFactorNeeded"), (refused.StatusCode, await FailureOf(refused)));
        Assert.Equal(HttpStatusCode.BadRequest, (await RequireAsync(bobs, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RequireAsync(await app.SignInAsync(user.Username), true)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RequireAsync(null, true)).StatusCode);
        await AssertRightsAsync(bobs, has: true);
        var view = await BodyOf(await app.SendAsync(HttpMethod.Get, SettingRoute, bobs));
        Assert.Equal((false, false), (view.GetProperty("requiredForAdmins").GetBoolean(), view.GetProperty("ownIsOn").GetBoolean()));
    }

    [Fact]
    public async Task WhileItIsRequired_AdministratorsCannotTurnItOff_ButOthersCan()
    {
        var (alice, phone) = await AdminAsync("must_keep");
        var (user, users) = await app.SeedAsync(db.ConnectionString, "may_stop");
        var alices = await app.SignInWithCodeAsync(alice.Username, phone.CodeAt(app.Now));
        await RequireAsync(alices, true);

        var refused = await app.SendAsync(HttpMethod.Post, AccountRoute + "/disable", alices, new { currentPassword = Right, code = phone.CodeAt(app.Now, 1) });

        Assert.Equal((HttpStatusCode.Conflict, "RequiredForAdmins"), (refused.StatusCode, await FailureOf(refused)));
        Assert.True((await BodyOf(await app.SendAsync(HttpMethod.Get, AccountRoute, alices))).GetProperty("required").GetBoolean());
        await AssertRightsAsync(alices, has: true);
        var session = await app.SignInWithCodeAsync(user.Username, users.CodeAt(app.Now));
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, AccountRoute + "/disable", session,
            new { currentPassword = Right, code = users.CodeAt(app.Now, 1) })).StatusCode);
    }

    [Fact]
    public async Task SomebodyWhoLeavesTheAdminGroup_IsAnOrdinaryUser_WithItsTwoFactorAuthentication()
    {
        var (alice, phone) = await AdminAsync("demotes");
        var (bob, bobsPhone) = await AdminAsync("demoted");
        var alices = await app.SignInWithCodeAsync(alice.Username, phone.CodeAt(app.Now));
        await RequireAsync(alices, true);
        var bobs = await app.SignInWithCodeAsync(bob.Username, bobsPhone.CodeAt(app.Now));

        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Delete, $"/api/admin/groups/admin/members/{bob.Username}", alices)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(bobs));
        await AssertRightsAsync(await app.SignInWithCodeAsync(bob.Username, bobsPhone.CodeAt(app.Now, 1)), has: false);
    }

    [Fact]
    public async Task TheSetting_SurvivesARestart()
    {
        await app.Settings.SetTwoFactorRequiredForAdminsAsync(true, null);
        await app.Settings.LoadAsync();
        Assert.True(app.Settings.TwoFactorRequiredForAdmins);

        await Sessions.ExecuteAsync(db.ConnectionString, "DELETE FROM panel_settings");
        await app.Settings.LoadAsync();
        Assert.False(app.Settings.TwoFactorRequiredForAdmins);
    }

    // ---- A lost phone --------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAdministrator_ResetsSomebodyElses_WhichEndsTheirSessions()
    {
        var admin = await EndpointTestSupport.SeedAdminAsync(db.ConnectionString, "resets");
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "lost_phone");
        var admins = await app.SignInAsync(admin.Username);
        var users = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));
        Assert.Equal($"{user.Username} True,{admin.Username} False", await ListedAsync(admins));

        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(admins, user.Username)).StatusCode);

        Assert.Equal($"{user.Username} False,{admin.Username} False", await ListedAsync(admins));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(users));
        Assert.True((await app.TryAsync(user.Username, Right)).SignedIn);
        Assert.Equal($"{user.Username} admin", await ScalarAsync("""
            SELECT (metadata->>'username') || ' ' || (metadata->>'performedBy') FROM user_security_events
            WHERE event_type = 'User.TwoFactor.Reset' AND user_id = @user AND actor_user_id = @admin
            """, ("user", user.Guid), ("admin", admin.Guid)));
        Assert.Equal(HttpStatusCode.NotFound, (await ResetAsync(admins, user.Username)).StatusCode);
    }

    [Fact]
    public async Task NobodyElse_ResetsIt_AndAdministratorsNotTheirOwn()
    {
        var (admin, phone) = await AdminAsync("own");
        var (user, users) = await app.SeedAsync(db.ConnectionString, "asks");
        var admins = await app.SignInWithCodeAsync(admin.Username, phone.CodeAt(app.Now));

        Assert.Equal(HttpStatusCode.BadRequest, (await ResetAsync(admins, admin.Username)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResetAsync(admins, $"%20{admin.Username}%20")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ResetAsync(admins, "nobody_here")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ResetAsync(await app.SignInWithCodeAsync(user.Username, users.CodeAt(app.Now)), admin.Username)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ResetAsync(null, admin.Username)).StatusCode);

        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM user_totp"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_security_events WHERE event_type = 'User.TwoFactor.Reset'"));
    }

    [Fact]
    public async Task Unlocking_AlsoEndsTheWaitAfterWrongCodes()
    {
        var admins = await app.SignInAsync((await EndpointTestSupport.SeedAdminAsync(db.ConnectionString, "unlocks")).Username);
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "waits");
        var pending = await app.PasswordStepAsync(user.Username);
        for (var i = 0; i < 5; i++) await app.CodeStepAsync(pending, phone.WrongCodeAt(app.Now));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.CodeStepAsync(pending, phone.CodeAt(app.Now))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, $"/api/admin/users/{user.Username}/unlock", admins, new { })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(pending, phone.CodeAt(app.Now))).StatusCode);
    }

    [Fact]
    public async Task TheCommandOnTheServer_ResetsIt_ForTheLastAdministratorToo()
    {
        var (admin, phone) = await AdminAsync("last_admin");
        var session = await app.SignInWithCodeAsync(admin.Username, phone.CodeAt(app.Now));
        await app.Settings.SetTwoFactorRequiredForAdminsAsync(true, null);

        var (code, output) = Run("reset-two-factor", admin.Username);

        Assert.Equal(0, code);
        Assert.Contains(admin.Username, output);
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(session));
        Assert.Equal("two-factor authentication reset on the server", await ScalarAsync(
            "SELECT DISTINCT revoked_reason FROM user_sessions WHERE revoked_reason LIKE '%reset%'"));
        Assert.Equal($"{admin.Username}|command on the server|command line|true", await ScalarAsync("""
            SELECT concat_ws('|', metadata->>'username', metadata->>'performedBy', ip_address, (actor_user_id IS NULL)::text)
            FROM user_security_events WHERE event_type = 'User.TwoFactor.Reset' AND user_id = @admin
            """, ("admin", admin.Guid)));
        // In with the password alone, and the rights come back by turning it on again.
        await AssertRightsAsync(await app.SignInAsync(admin.Username), has: false, withheld: true);

        (code, output) = Run("reset-two-factor", admin.Username);
        Assert.Equal(0, code);
        Assert.Contains("nothing was changed", output);
    }

    [Theory]
    [InlineData("Usage: ")]
    [InlineData("Usage: ", "")]
    [InlineData("Usage: ", "--help")]
    [InlineData("There is no user called nobody_here", "nobody_here")]
    public async Task TheCommand_SaysWhatIsMissing(string says, params string[] arguments)
    {
        await AdminAsync("untouched");

        var (code, output) = Run(["reset-two-factor", .. arguments]);

        Assert.Equal(1, code);
        Assert.Contains(says, output);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_totp"));
    }

    private Task<HttpResponseMessage> ResetAsync(string? cookie, string username) =>
        app.SendAsync(HttpMethod.Delete, $"/api/admin/users/{username}/two-factor", cookie);

    private async Task<string> ListedAsync(string cookie) =>
        string.Join(',', (await BodyOf(await app.SendAsync(HttpMethod.Get, "/api/admin/users", cookie))).EnumerateArray()
            .Select(u => $"{u.GetProperty("username").GetString()} {u.GetProperty("twoFactor").GetBoolean()}"));

    /// <summary>Runs the panel's executable with these arguments, against the database of the tests.</summary>
    private static (int Code, string Output) Run(params string[] arguments)
    {
        var (output, error) = (Console.Out, Console.Error);
        using var written = new StringWriter();
        Console.SetOut(written);
        Console.SetError(written);
        try
        {
            return (Program.Main(arguments), written.ToString());
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
    }
}
