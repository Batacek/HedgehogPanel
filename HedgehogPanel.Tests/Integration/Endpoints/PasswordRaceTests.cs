using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;
using BCryptNet = BCrypt.Net.BCrypt;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// What happens when a password changes between the moment another request has checked it and the
/// moment that request writes. What the database does about it is tested in UserSessionRepositoryTests.
/// </summary>
[Collection("IntegrationTests")]
public class PasswordRaceTests : IClassFixture<PasswordWebApplicationFactory>, IDisposable
{
    private const string Old = EndpointTestSupport.Password;

    private readonly PostgreSqlFixture _db;
    private readonly PasswordWebApplicationFactory _app;

    public PasswordRaceTests(PostgreSqlFixture db, PasswordWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    public void Dispose() => _app.AfterCheck = null;

    private Task<string?> ScalarAsync(string sql) => Sessions.ScalarAsync(_db.ConnectionString, sql);

    private Task<string?> LiveSessionsAsync() => ScalarAsync("SELECT count(*) FROM user_sessions WHERE revoked_at IS NULL");

    /// <summary>Runs <paramref name="action"/> once, right after the next check of a password.</summary>
    private void OnceAfterTheNextCheck(Func<Task> action)
    {
        var done = 0;
        _app.AfterCheck = (_, _) =>
        {
            if (Interlocked.Exchange(ref done, 1) == 0) action().GetAwaiter().GetResult();
        };
    }

    private Task SetPasswordAsync(Account user, string password) =>
        PasswordWebApplicationFactory.Accounts(_db.ConnectionString).SetPasswordAsync(user.Guid, TestPasswords.Hash(password), "password changed");

    [Fact]
    public async Task ASignInWithAPasswordThatIsChangedMeanwhile_GetsNoSession()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "race_signin");
        OnceAfterTheNextCheck(() => SetPasswordAsync(user, "The_New_Password_1"));

        var signIn = await _app.TrySignInAsync(user.Username, Old);

        Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode);
        Assert.Empty(PasswordWebApplicationFactory.SessionCookiesOf(signIn));
        Assert.Equal("0", await LiveSessionsAsync());
    }

    [Fact]
    public async Task ASignInThatUpgradesTheHash_DoesNotBringBackAPasswordThatIsChangedMeanwhile()
    {
        await _db.CleanDatabaseAsync();
        // A hash as PostgreSQL's crypt() made it, which a sign-in replaces.
        var user = await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, "race_upgrade", BCryptNet.HashPassword(Old, 4));
        OnceAfterTheNextCheck(() => SetPasswordAsync(user, "The_New_Password_1"));

        var signIn = await _app.TrySignInAsync(user.Username, Old);

        Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode);
        Assert.Equal("0", await LiveSessionsAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TrySignInAsync(user.Username, Old)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _app.TrySignInAsync(user.Username, "The_New_Password_1")).StatusCode);
    }

    [Fact]
    public async Task TwoSignInsThatBothUpgradeTheHash_BothSucceed()
    {
        await _db.CleanDatabaseAsync();
        var user = await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, "race_two_upgrades", BCryptNet.HashPassword(Old, 4));
        // The other one is done before the first goes on.
        OnceAfterTheNextCheck(async () => await _app.SignInAsync(user.Username));

        var signIn = await _app.SignInAsync(user.Username);

        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(signIn));
        Assert.Equal("2", await LiveSessionsAsync());
        Assert.StartsWith("hh1$", await ScalarAsync("SELECT password_hash FROM users"));
    }

    [Fact]
    public async Task OfTwoChangesAtOnce_OneCounts()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "race_changes");
        var cookies = new[] { await _app.SignInAsync(user.Username), await _app.SignInAsync(user.Username) };
        var passwords = new[] { "The_First_Password_1", "The_Second_Password_1" };
        // Neither goes on before both found the current password right.
        using var bothChecked = new Barrier(2);
        _app.AfterCheck = (_, _) => Assert.True(bothChecked.SignalAndWait(TimeSpan.FromSeconds(20)));

        var answers = await Task.WhenAll(
            Task.Run(() => _app.ChangeAsync(cookies[0], Old, passwords[0])), Task.Run(() => _app.ChangeAsync(cookies[1], Old, passwords[1])));
        _app.AfterCheck = null;

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        var winner = Array.FindIndex(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.Empty(PasswordWebApplicationFactory.SessionCookiesOf(answers[1 - winner]));
        Assert.Equal("1", await LiveSessionsAsync());
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(PasswordWebApplicationFactory.SessionCookieOf(answers[winner]).Split(';')[0]));
        await _app.SignInAsync(user.Username, passwords[winner]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TrySignInAsync(user.Username, passwords[1 - winner])).StatusCode);
    }

    [Fact]
    public async Task APasswordSetByAnAdministrator_WinsOverAChangeAtTheSameMoment()
    {
        await _db.CleanDatabaseAsync();
        var admin = await _app.SignInAsync((await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "race_admin")).Username);
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "race_set");
        var here = await _app.SignInAsync(user.Username);
        OnceAfterTheNextCheck(async () => Assert.Equal(HttpStatusCode.OK, (await _app.SendAsync(
            HttpMethod.Put, $"/api/admin/users/{user.Username}/password", admin, new { newPassword = "Set_By_The_Admin_1" })).StatusCode));

        var change = await _app.ChangeAsync(here, Old, "The_Users_Choice_1");

        Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
        Assert.Equal("1", await LiveSessionsAsync()); // the administrator's own
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TrySignInAsync(user.Username, "The_Users_Choice_1")).StatusCode);
        await _app.SignInAsync(user.Username, "Set_By_The_Admin_1");
    }

    [Fact]
    public async Task ASignInWhileTheUserIsMadeAnAdministrator_GetsNoSessionFromBefore()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "race_group_admin");
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "race_group");
        var admins = await _app.SignInAsync(admin.Username);
        OnceAfterTheNextCheck(async () => Assert.Equal(HttpStatusCode.OK, (await _app.SendAsync(
            HttpMethod.Post, "/api/admin/groups/admin/members", admins, new { username = user.Username, priority = 1 })).StatusCode));

        // The state is read after the check, so the session is an administrator's from the start.
        var cookie = await _app.SignInAsync(user.Username);

        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(cookie, "/api/admin/users"));
    }
}
