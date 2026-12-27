using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using HedgehogPanel.API.Auth;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;
using static HedgehogPanel.Tests.Integration.TestFixtures.PasswordWebApplicationFactory;
using static HedgehogPanel.Tests.Integration.TestFixtures.SignInWebApplicationFactory;
using static HedgehogPanel.Tests.Integration.TestFixtures.TwoFactorWebApplicationFactory;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Turning two-factor authentication on and off for one's own account, and new recovery codes.</summary>
[Collection("IntegrationTests")]
public class TwoFactorAccountTests(PostgreSqlFixture db, TwoFactorWebApplicationFactory app) : IClassFixture<TwoFactorWebApplicationFactory>, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await db.CleanDatabaseAsync();
        app.Time.Advance(TimeSpan.FromMinutes(5));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(db.ConnectionString, sql, parameters);

    private Task<HttpResponseMessage> PostAsync(string path, string? cookie, object body) => app.SendAsync(HttpMethod.Post, $"{AccountRoute}/{path}", cookie, body);

    private Task<HttpResponseMessage> SetUpAsync(string? cookie, string? password = Right) => PostAsync("setup", cookie, new { currentPassword = password });

    private async Task<bool> IsOnAsync(string cookie) =>
        (await BodyOf(await app.SendAsync(HttpMethod.Get, AccountRoute, cookie))).GetProperty("enabled").GetBoolean();

    private Task<string?> EndedAsync(Account user) => ScalarAsync(
        "SELECT string_agg(coalesce(revoked_reason, 'live'), ',' ORDER BY started_at, revoked_at NULLS LAST) FROM user_sessions WHERE user_uuid = @user", ("user", user.Guid));

    private static string SessionOf(HttpResponseMessage response) => SessionCookieOf(response).Split(';')[0];

    [Fact]
    public async Task FromThePasswordToTheRecoveryCodes()
    {
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "turns_on");
        var here = await app.SignInAsync(user.Username);
        var elsewhere = await app.SignInAsync(user.Username);
        Assert.False(await IsOnAsync(here));

        var setup = await SetUpAsync(here);

        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.True(setup.Headers.CacheControl?.NoStore);
        var shown = await BodyOf(setup);
        var phone = new TestAuthenticator(TestTwoFactor.FromBase32(shown.GetProperty("secret").GetString()!), []);
        Assert.Equal(20, phone.Secret.Length);
        // Only what draws a picture; the text in it would be a link with the secret.
        Assert.Matches("^[MmHhVvZz0-9 ,.-]+$", shown.GetProperty("qr").GetProperty("path").GetString());
        Assert.InRange(shown.GetProperty("qr").GetProperty("size").GetInt32(), 29, 100);
        Assert.DoesNotContain("otpauth", await setup.Content.ReadAsStringAsync());
        // Nothing has happened yet.
        Assert.False(await IsOnAsync(here));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_totp"));
        Assert.Equal(HttpStatusCode.OK, await app.StatusOfAsync(elsewhere));

        app.Time.Advance(TimeSpan.FromMinutes(3));
        var enabled = await PostAsync("enable", here, new { setup = shown.GetProperty("setup").GetString(), code = phone.CodeAt(app.Now) });

        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        Assert.True(enabled.Headers.CacheControl?.NoStore);
        var codes = (await BodyOf(enabled)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(10, codes.Distinct().Count());
        // This browser goes on, with a new session; the others are signed out.
        Assert.True(await IsOnAsync(SessionOf(enabled)));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(here));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(elsewhere));
        Assert.Equal("two-factor authentication turned on,two-factor authentication turned on,live", await EndedAsync(user));
        Assert.Equal("true", await ScalarAsync("SELECT success::text FROM user_security_events WHERE event_type = 'User.TwoFactor.Enabled' AND user_id = @user", ("user", user.Guid)));

        // The code that turned it on is used up; the next one and the recovery codes work.
        var pending = await app.PasswordStepAsync(user.Username);
        Assert.Equal("AlreadyUsed", await FailureOf(await app.CodeStepAsync(pending, phone.CodeAt(app.Now))));
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(pending, phone.CodeAt(app.Now, 1))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), codes[9])).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThisBrowser_StaysSignedInTheWayItWas(bool staySignedIn)
    {
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "keeps");
        var here = await app.SignInAsync(user.Username, staySignedIn: staySignedIn);
        var shown = await BodyOf(await SetUpAsync(here));
        var phone = new TestAuthenticator(TestTwoFactor.FromBase32(shown.GetProperty("secret").GetString()!), []);

        var enabled = await PostAsync("enable", here, new { setup = shown.GetProperty("setup").GetString(), code = phone.CodeAt(app.Now) });
        Assert.Equal(staySignedIn, Sessions.ExpiresOf(SessionCookieOf(enabled)).HasValue);

        var disabled = await PostAsync("disable", SessionOf(enabled), new { currentPassword = Right, code = phone.CodeAt(app.Now, 1) });
        Assert.Equal(staySignedIn, Sessions.ExpiresOf(SessionCookieOf(disabled)).HasValue);
    }

    [Fact]
    public async Task WithoutTheRightPasswordOrCode_ItStaysOff()
    {
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "stays_off");
        var here = await app.SignInAsync(user.Username);

        foreach (var password in new[] { null, "", Wrong, new string('x', 300) })
        {
            var refused = await SetUpAsync(here, password);
            Assert.Equal((HttpStatusCode.BadRequest, "WrongPassword"), (refused.StatusCode, await FailureOf(refused)));
            Assert.False((await BodyOf(refused)).TryGetProperty("secret", out _));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await SetUpAsync(null)).StatusCode);

        var shown = await BodyOf(await SetUpAsync(here));
        var setup = shown.GetProperty("setup").GetString();
        var phone = new TestAuthenticator(TestTwoFactor.FromBase32(shown.GetProperty("secret").GetString()!), []);
        Assert.Equal("Wrong", await FailureOf(await PostAsync("enable", here, new { setup, code = phone.WrongCodeAt(app.Now) })));
        Assert.Equal("Wrong", await FailureOf(await PostAsync("enable", here, new { setup, code = phone.CodeAt(app.Now, 2) })));
        Assert.Equal("NotACode", await FailureOf(await PostAsync("enable", here, new { setup, code = "" })));
        Assert.Equal("NotACode", await FailureOf(await PostAsync("enable", here, new { setup, code = RecoveryCodes.NewSet()[0] })));

        Assert.False(await IsOnAsync(here));
        Assert.Equal("live", await EndedAsync(user));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_totp"));
        // Still the same secret, so the right code works in the end.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("enable", here, new { setup, code = phone.CodeAt(app.Now) })).StatusCode);
    }

    [Fact]
    public async Task AShownSecret_IsWorthNothing_InAnotherSession_ForAnotherAccount_ChangedOrTooLate()
    {
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "sealed");
        var other = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "sealed_other");
        var here = await app.SignInAsync(user.Username);
        var shown = await BodyOf(await SetUpAsync(here));
        var setup = shown.GetProperty("setup").GetString()!;
        var phone = new TestAuthenticator(TestTwoFactor.FromBase32(shown.GetProperty("secret").GetString()!), []);
        var middle = setup.Length / 2;

        foreach (var (cookie, sealedSetup) in new (string, string?)[]
                 {
                     (await app.SignInAsync(user.Username), setup),
                     (await app.SignInAsync(other.Username), setup),
                     (here, setup[..middle] + (setup[middle] == 'A' ? 'B' : 'A') + setup[(middle + 1)..]),
                     (here, "nonsense"),
                     (here, null)
                 })
        {
            var refused = await PostAsync("enable", cookie, new { setup = sealedSetup, code = phone.CodeAt(app.Now) });
            Assert.Equal((HttpStatusCode.BadRequest, "SetupExpired"), (refused.StatusCode, await FailureOf(refused)));
        }

        app.Time.Advance(TwoFactorSetups.Lifetime);
        Assert.Equal("SetupExpired", await FailureOf(await PostAsync("enable", here, new { setup, code = phone.CodeAt(app.Now) })));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_totp"));
    }

    [Fact]
    public async Task ItCannotBeTurnedOnTwice_NorOffWhenItIsOff()
    {
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "twice");
        var here = await app.SignInAsync(user.Username);
        var off = await PostAsync("disable", here, new { currentPassword = Right, code = "123456" });
        Assert.Equal((HttpStatusCode.Conflict, "NotOn"), (off.StatusCode, await FailureOf(off)));
        Assert.Equal("NotOn", await FailureOf(await PostAsync("recovery-codes", here, new { currentPassword = Right, code = "123456" })));

        var phone = await TestTwoFactor.TurnOnAsync(db.ConnectionString, user.Guid, app.Now);
        here = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));

        var again = await SetUpAsync(here);
        Assert.Equal((HttpStatusCode.Conflict, "AlreadyOn"), (again.StatusCode, await FailureOf(again)));
        Assert.False((await BodyOf(again)).TryGetProperty("secret", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningItOff_TakesThePasswordAndACode_AndSignsOutTheOthers(bool withRecoveryCode)
    {
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "turns_off");
        var elsewhere = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now, -1));
        var here = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));

        Assert.Equal("WrongPassword", await FailureOf(await PostAsync("disable", here, new { currentPassword = Wrong, code = phone.CodeAt(app.Now, 1) })));
        Assert.Equal("NotACode", await FailureOf(await PostAsync("disable", here, new { currentPassword = Right })));
        var wrong = await PostAsync("disable", here, new { currentPassword = Right, code = phone.WrongCodeAt(app.Now) });
        // 400, not 401: the session goes on.
        Assert.Equal((HttpStatusCode.BadRequest, "Wrong"), (wrong.StatusCode, await FailureOf(wrong)));
        Assert.Equal("turning it off", await ScalarAsync("SELECT metadata->>'reason' FROM user_security_events WHERE event_type = 'User.TwoFactor.CodeFailed'"));
        Assert.True(await IsOnAsync(here));

        // The code was not used up by the wrong password before it.
        var off = await PostAsync("disable", here, new { currentPassword = Right, code = withRecoveryCode ? phone.RecoveryCodes[0] : phone.CodeAt(app.Now, 1) });

        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.False(await IsOnAsync(SessionOf(off)));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(here));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(elsewhere));
        Assert.True((await app.TryAsync(user.Username, Right)).SignedIn);
        Assert.Equal(withRecoveryCode ? "password and recovery code" : "password and code",
            await ScalarAsync("SELECT metadata->>'authMethod' FROM user_security_events WHERE event_type = 'User.TwoFactor.Disabled' AND success"));
    }

    [Fact]
    public async Task NewRecoveryCodes_TakeThePasswordAndACode_AndEndNoSession()
    {
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "renews");
        var here = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));

        Assert.Equal("WrongPassword", await FailureOf(await PostAsync("recovery-codes", here, new { currentPassword = Wrong, code = phone.CodeAt(app.Now, 1) })));
        Assert.Equal("Wrong", await FailureOf(await PostAsync("recovery-codes", here, new { currentPassword = Right, code = phone.WrongCodeAt(app.Now) })));
        var renewed = await PostAsync("recovery-codes", here, new { currentPassword = Right, code = phone.CodeAt(app.Now, 1) });

        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.True(renewed.Headers.CacheControl?.NoStore);
        var codes = (await BodyOf(renewed)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Empty(codes.Intersect(phone.RecoveryCodes));
        Assert.Equal(HttpStatusCode.OK, await app.StatusOfAsync(here));
        Assert.Equal("Wrong", await FailureOf(await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), phone.RecoveryCodes[0])));
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), codes[0])).StatusCode);
    }

    [Fact]
    public async Task SomebodyWithASessionThatIsNotTheirs_CanGuessNeitherThePasswordNorCodesForLong()
    {
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "stolen");
        var stolen = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));

        // With the password as well: the same count as when signing in.
        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++)
            Assert.Equal("Wrong", await FailureOf(await PostAsync("disable", stolen, new { currentPassword = Right, code = phone.WrongCodeAt(app.Now) })));
        var refused = await PostAsync("disable", stolen, new { currentPassword = Right, code = phone.CodeAt(app.Now, 1) });
        Assert.Equal((HttpStatusCode.TooManyRequests, "TooManyWrong"), (refused.StatusCode, await FailureOf(refused)));
        Assert.Equal("TooManyWrong", await FailureOf(await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), phone.CodeAt(app.Now, 1))));

        // Without the password: the same count as when changing it.
        for (var i = 0; i < PasswordChangeLimiter.MaxPerSession; i++) await SetUpAsync(stolen, Wrong);
        var limited = await SetUpAsync(stolen, Right);
        Assert.Equal((HttpStatusCode.TooManyRequests, "TooManyAttempts"), (limited.StatusCode, await FailureOf(limited)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingThePasswordAgainAndAgain_GivesNoNewGuesses(bool withTheBrowsersCookie)
    {
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "changes");
        var signedIn = await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), phone.CodeAt(app.Now));
        var (session, device) = (SessionOf(signedIn), withTheBrowsersCookie ? CookieOf(signedIn, "HedgehogDevice") : null);
        var password = Right;

        Task<HttpResponseMessage> TryAsync(string code, string? address = null) =>
            app.SendAsync(HttpMethod.Post, AccountRoute + "/disable", $"{session}; {device}", new { currentPassword = password, code }, address);

        // Somebody who has the password, the session and perhaps the cookie that makes the browser known.
        for (var i = 0; i < 2 * (WrongCodeLimit.FreeFailures + 1); i++) await TryAsync(phone.WrongCodeAt(app.Now));
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal("TooManyWrong", await FailureOf(await TryAsync(phone.CodeAt(app.Now, 1))));

            var next = $"A_Brand_New_Password_{round}";
            var address = NewAddress();
            var changed = await app.ChangeAsync($"{session}; {device}", password, next, address);
            (session, device, password) = (SessionOf(changed), CookieOf(changed, "HedgehogDevice"), next);
            Assert.Equal(withTheBrowsersCookie, device != null);
            Assert.Equal("TooManyWrong", await FailureOf(await TryAsync(phone.CodeAt(app.Now, 1), address)));
        }

        Assert.Equal(withTheBrowsersCookie ? "10" : "5", await ScalarAsync("SELECT count(*) FROM user_wrong_codes"));
    }

    [Fact]
    public async Task ABrowserAndAnAddressTheAccountKnows_StayKnown_WhenThePasswordChanges()
    {
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "stays_known");
        var home = NewAddress();
        var signedIn = await app.CodeStepAsync(await app.PasswordStepAsync(user.Username, address: home), phone.CodeAt(app.Now), home);

        var changed = await app.ChangeAsync($"{SessionOf(signedIn)}; {CookieOf(signedIn, "HedgehogDevice")}", Right, "A_Brand_New_Password_1", home);

        Assert.NotNull(CookieOf(changed, "HedgehogDevice"));
        Assert.Equal(home, await ScalarAsync("SELECT string_agg(client, ',') FROM user_known_addresses WHERE user_uuid = @user", ("user", user.Guid)));
    }

    [Fact]
    public async Task APasswordSetByAnAdministrator_LeavesItOn()
    {
        var admins = await app.SignInAsync((await EndpointTestSupport.SeedAdminAsync(db.ConnectionString, "sets")).Username);
        var (user, phone) = await app.SeedAsync(db.ConnectionString, "keeps_it");

        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Put, $"/api/admin/users/{user.Username}/password", admins, new { newPassword = Right })).StatusCode);

        await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));
    }
}
