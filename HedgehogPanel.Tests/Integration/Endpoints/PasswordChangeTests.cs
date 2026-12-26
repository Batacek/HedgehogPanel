using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Users changing their own password.</summary>
[Collection("IntegrationTests")]
public class PasswordChangeTests : IClassFixture<PasswordWebApplicationFactory>, IDisposable
{
    private const string Current = EndpointTestSupport.Password;
    private const string New = "A_Brand_New_Password_1";
    private const string Wrong = "Not_The_Password_1";

    private readonly PostgreSqlFixture _db;
    private readonly PasswordWebApplicationFactory _app;

    public PasswordChangeTests(PostgreSqlFixture db, PasswordWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    public void Dispose() => _app.AfterCheck = null;

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    private static async Task<string?> FailureAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("failure").GetString();

    [Fact]
    public async Task ANewPassword_KeepsThisBrowserSignedIn_AndSignsOutEveryOther()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "pw_change");
        var neighbour = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_neighbour");
        var here = await _app.SignInAsync(user.Username);
        var elsewhere = await _app.SignInAsync(user.Username);
        var neighbours = await _app.SignInAsync(neighbour.Username);

        var changed = await _app.ChangeAsync(here, Current, New);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var fresh = PasswordWebApplicationFactory.SessionCookieOf(changed).Split(';')[0];
        // Still an administrator, in a session of its own; a copy of the old cookie is worth nothing.
        Assert.NotEqual(SessionRequests.Open(_app, here).SessionId, SessionRequests.Open(_app, fresh).SessionId);
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(fresh, "/api/admin/users"));
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(here));
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(elsewhere));
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(neighbours));
        Assert.Equal("password changed|2", await ScalarAsync(
            "SELECT string_agg(DISTINCT revoked_reason, ',') || '|' || count(*) FROM user_sessions WHERE user_uuid = @user AND revoked_at IS NOT NULL", ("user", user.Guid)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_sessions WHERE user_uuid = @user AND revoked_at IS NULL", ("user", user.Guid)));

        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TrySignInAsync(user.Username, Current)).StatusCode);
        await _app.SignInAsync(user.Username, New);
        Assert.Equal("true|true", await ScalarAsync(
            "SELECT success::text || '|' || (actor_user_id IS NULL)::text FROM user_security_events WHERE event_type = 'User.PasswordChanged' AND user_id = @user", ("user", user.Guid)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheNewSession_StaysSignedInAfterTheBrowserCloses_OnlyIfTheOldOneDid(bool staySignedIn)
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_stay");

        var changed = await _app.ChangeAsync(await _app.SignInAsync(user.Username, staySignedIn: staySignedIn), Current, New);

        var cookie = PasswordWebApplicationFactory.SessionCookieOf(changed);
        Assert.Equal(staySignedIn, Sessions.ExpiresOf(cookie).HasValue);
        Assert.Equal(staySignedIn ? "True" : "False", await ScalarAsync("SELECT persistent FROM user_sessions WHERE revoked_at IS NULL"));
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(cookie.Split(';')[0]));
    }

    [Fact]
    public async Task TheNewSession_EndsWithTheBrowser_WhenStayingSignedInIsNoLongerAllowed()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_stay_denied");
            var here = await _app.SignInAsync(user.Username, staySignedIn: true);
            // An administrator turns it off while the request is being handled.
            _app.AfterCheck = (_, _) => _app.Services.GetRequiredService<IPanelSettings>().SetSessionSettingsAsync(168, false, null).GetAwaiter().GetResult();

            var changed = await _app.ChangeAsync(here, Current, New);

            var cookie = PasswordWebApplicationFactory.SessionCookieOf(changed);
            Assert.Null(Sessions.ExpiresOf(cookie));
            Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(cookie.Split(';')[0]));
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _app);
        }
    }

    [Fact]
    public async Task AWrongCurrentPassword_ChangesNothing_AndIsRecorded()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_wrong");
        var here = await _app.SignInAsync(user.Username);

        var refused = await _app.ChangeAsync(here, Wrong, New);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("WrongPassword", await FailureAsync(refused));
        Assert.Empty(PasswordWebApplicationFactory.SessionCookiesOf(refused));
        Assert.Equal(HttpStatusCode.OK, await _app.StatusOfAsync(here));
        await _app.SignInAsync(user.Username);
        Assert.Equal("false|Wrong current password", await ScalarAsync(
            "SELECT success::text || '|' || (metadata->>'failureReason') FROM user_security_events WHERE event_type = 'User.PasswordChanged' AND user_id = @user", ("user", user.Guid)));
    }

    [Fact]
    public async Task ANewPasswordThatIsNotAcceptable_IsRefused_AndIsNoGuess()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_rules");
        var here = await _app.SignInAsync(user.Username);

        foreach (var (current, wanted, failure) in new[]
                 {
                     (Current, "elevenchars", "NotAcceptable"), (Current, new string(' ', 20), "NotAcceptable"), (Current, new string('x', 257), "NotAcceptable"),
                     (Current, Current, "SamePassword"),
                     // The same answers with a wrong current password, or they would tell whether it is right.
                     (Wrong, "elevenchars", "NotAcceptable"), (Wrong, Wrong, "SamePassword")
                 })
        {
            var refused = await _app.ChangeAsync(here, current, wanted);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal(failure, await FailureAsync(refused));
        }
        foreach (var body in new object[] { new { }, new { currentPassword = Current }, new { newPassword = New }, new { currentPassword = "", newPassword = New } })
            Assert.Equal(HttpStatusCode.BadRequest, (await _app.SendAsync(HttpMethod.Post, "/api/account/password", here, body)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _app.ChangeAsync(here, Current, New)).StatusCode);
    }

    [Fact]
    public async Task GuessingTheCurrentPassword_IsLimitedPerSession_WhateverTheAddress_AndLocksNobodyOut()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_guess");
        var stolen = await _app.SignInAsync(user.Username);
        var owners = await _app.SignInAsync(user.Username);

        // All at once, each from an address of its own.
        var guesses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => _app.ChangeAsync(stolen, Wrong, New)));
        Assert.Equal(PasswordChangeLimiter.MaxPerSession, guesses.Count(g => g.StatusCode == HttpStatusCode.BadRequest));
        Assert.Equal(12 - PasswordChangeLimiter.MaxPerSession, guesses.Count(g => g.StatusCode == HttpStatusCode.TooManyRequests));

        // Not even the right one any more, so the answer gives nothing away.
        var right = await _app.ChangeAsync(stolen, Current, New);
        Assert.Equal(HttpStatusCode.TooManyRequests, right.StatusCode);
        Assert.Equal("TooManyAttempts", await FailureAsync(right));
        Assert.InRange(right.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromMinutes(13), TimeSpan.FromMinutes(15));

        // The owner signs in as always, and changes the password from their own session.
        await _app.SignInAsync(user.Username);
        Assert.Equal(HttpStatusCode.OK, (await _app.ChangeAsync(owners, Current, New)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(stolen));
    }

    [Fact]
    public async Task GuessingFromManySessions_IsLimitedForTheAccount()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_guess_many");
        for (var guess = 0; guess < PasswordChangeLimiter.MaxPerAccount;)
        {
            var session = await _app.SignInAsync(user.Username);
            for (var i = 0; i < PasswordChangeLimiter.MaxPerSession; i++, guess++)
                Assert.Equal(HttpStatusCode.BadRequest, (await _app.ChangeAsync(session, Wrong, New)).StatusCode);
        }

        // Signing in is not locked, but the new session has no guess left either.
        var next = await _app.SignInAsync(user.Username);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _app.ChangeAsync(next, Wrong, New)).StatusCode);
    }

    [Fact]
    public async Task OneClient_MayTryTenTimesInFiveMinutes_ApartFromSigningIn()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_rate");
        var here = await _app.SignInAsync(user.Username);
        var address = PasswordWebApplicationFactory.NewAddress();

        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await _app.ChangeAsync(here, Current, "short", address)).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _app.ChangeAsync(here, Current, New, address)).StatusCode);
        var signIn = await _app.SendAsync(HttpMethod.Post, "/api/login", null, new { username = user.Username, password = Current }, address);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [Fact]
    public async Task WithoutASession_NobodyChangesAnything()
    {
        await _db.CleanDatabaseAsync();
        await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_anonymous");

        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.ChangeAsync(null, Current, New)).StatusCode);
    }

    [Fact]
    public async Task APasswordFromBeforeTheMinimum_KeepsWorking_AndIsEnoughToChangeIt()
    {
        await _db.CleanDatabaseAsync();
        var user = await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, "pw_short", TestPasswords.Hash("abc"));

        var here = await _app.SignInAsync(user.Username, "abc");

        Assert.Equal(HttpStatusCode.OK, (await _app.ChangeAsync(here, "abc", New)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.ChangeAsync(await _app.SignInAsync(user.Username, New), New, "abc")).StatusCode);
    }

    [Fact]
    public async Task APasswordOverTheLimit_IsNeverHashed()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "pw_long");
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "pw_long_user");
        var here = await _app.SignInAsync(admin.Username);
        var tooLong = new string('x', 100_000);

        Assert.Equal(HttpStatusCode.BadRequest, (await _app.TrySignInAsync(user.Username, tooLong)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.ChangeAsync(here, tooLong, New)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.ChangeAsync(here, Current, tooLong)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _app.SendAsync(HttpMethod.Put, $"/api/admin/users/{user.Username}/password", here, new { newPassword = tooLong })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _app.SendAsync(HttpMethod.Post, "/api/admin/users", here, new { username = "pw_long_new", email = "long@hedgehog.batacek.eu", password = tooLong })).StatusCode);

        Assert.InRange(_app.LongestPassword, Current.Length, PasswordPolicy.MaxLength);
    }

    [Fact]
    public async Task PasswordsAndHashes_AreInNoAnswer_NoAuditRecordAndNoLog()
    {
        await _db.CleanDatabaseAsync();
        const string current = "Current_Secret_71c0", wrong = "Wrong_Secret_71c0", changed = "Changed_Secret_71c0", set = "Set_Secret_71c0_x";
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "pw_quiet_admin");
        var user = await PasswordWebApplicationFactory.SeedAsync(_db.ConnectionString, "pw_quiet", TestPasswords.Hash(current));
        var here = await _app.SignInAsync(user.Username, current);
        var admins = await _app.SignInAsync(admin.Username);

        var answers = new[]
        {
            await _app.ChangeAsync(here, wrong, changed),
            await _app.ChangeAsync(here, current, current),
            await _app.ChangeAsync(here, current, changed),
            await _app.SendAsync(HttpMethod.Put, $"/api/admin/users/{user.Username}/password", admins, new { newPassword = set }),
            await _app.SendAsync(HttpMethod.Get, "/api/admin/audit", admins)
        };

        Assert.Equal([400, 400, 200, 200, 200], answers.Select(a => (int)a.StatusCode));
        var events = await ScalarAsync("SELECT string_agg(e::text, ' ') FROM user_security_events e");
        Assert.Contains("User.PasswordChanged", events);
        Assert.Contains("User.PasswordSet", events);
        var log = await LogAsync();
        Assert.Contains($"User {user.Username} changed the password", log);
        foreach (var text in new[] { events!, log, string.Concat(await Task.WhenAll(answers.Select(a => a.Content.ReadAsStringAsync()))) })
        {
            Assert.DoesNotContain("Secret_71c0", text);
            Assert.DoesNotContain("hh1$", text);
        }
    }

    /// <summary>What the test applications wrote to their log files, which are kept next to the tests.</summary>
    private static async Task<string> LogAsync()
    {
        var text = new StringWriter();
        foreach (var file in Directory.GetFiles("logs"))
        {
            // The applications still have them open.
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            text.WriteLine(await new StreamReader(stream).ReadToEndAsync());
        }
        return text.ToString();
    }
}
