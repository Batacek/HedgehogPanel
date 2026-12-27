using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;
using static HedgehogPanel.Tests.Integration.TestFixtures.SignInWebApplicationFactory;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// What failed sign-ins do, and that somebody who only knows a username cannot keep its owner out:
/// the owner still gets in from an address or in a browser the account knows.
/// </summary>
[Collection("IntegrationTests")]
public class FailedSignInTests : IClassFixture<SignInWebApplicationFactory>, IAsyncLifetime
{
    private readonly PostgreSqlFixture _db;
    private readonly SignInWebApplicationFactory _app;

    public FailedSignInTests(PostgreSqlFixture db, SignInWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    public async Task InitializeAsync()
    {
        await _db.CleanDatabaseAsync();
        await _app.Settings.LoadAsync();
    }

    public async Task DisposeAsync()
    {
        _app.AfterCheck = null;
        await _app.Settings.ResetLockoutAsync();
    }

    private async Task<string> UserAsync(string prefix) => (await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, prefix)).Username;

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    private Task<string?> EventsAsync(string type, string columns) =>
        ScalarAsync($"SELECT string_agg({columns}, ' ' ORDER BY occurred_at_utc) FROM user_security_events WHERE event_type = @type", ("type", type));

    // ---- Known addresses and browsers ----------------------------------------------------------------

    [Fact]
    public async Task WhileStrangersLockTheAccount_ItsOwnerGetsInFromAKnownAddress_AndInAKnownBrowserElsewhere()
    {
        var user = await UserAsync("owner");
        var home = NewAddress();
        var device = (await _app.TryAsync(user, Right, home)).DeviceCookie;

        await _app.LockForStrangersAsync(user);

        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right)).Status);
        Assert.True((await _app.TryAsync(user, Right, home)).SignedIn);
        Assert.True((await _app.TryAsync(user, Right, deviceCookie: device)).SignedIn);
        // A wrong password there is a wrong password, not a locked account.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, deviceCookie: device)).Status);
        // The lock itself goes on.
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right)).Status);
    }

    [Fact]
    public async Task FailuresOfKnownClients_DoNotLockOthersOut()
    {
        await _app.SetAsync(("accountMaxFailedAttempts", 3));
        var user = await UserAsync("clumsy");
        var home = NewAddress();
        var device = (await _app.TryAsync(user, Right, home)).DeviceCookie;

        for (var i = 0; i < 4; i++)
        {
            await _app.TryAsync(user, Wrong, home);
            await _app.TryAsync(user, Wrong, deviceCookie: device);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Wrong)).Status);
    }

    [Fact]
    public async Task AKnownAddress_IsStillLockedAfterFiveFailures_EvenForTheRightPassword()
    {
        var user = await UserAsync("shared");
        var home = NewAddress();
        var device = (await _app.TryAsync(user, Right, home)).DeviceCookie;

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Wrong, home)).Status);

        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, home)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, home, device)).Status);
        Assert.True((await _app.TryAsync(user, Right, deviceCookie: device)).SignedIn);
    }

    [Fact]
    public async Task AStolenBrowserCookie_HasAFewAttempts_ThenItCountsForNothing_AndAnotherBrowserIsNotAffected()
    {
        var user = await UserAsync("stolen");
        var stolen = (await _app.TryAsync(user, Right)).DeviceCookie;
        var other = (await _app.TryAsync(user, Right)).DeviceCookie;
        await _app.LockForStrangersAsync(user);

        // From a new address each time.
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, deviceCookie: stolen)).Status);

        var checkedBefore = _app.PasswordsChecked;
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, deviceCookie: stolen)).Status);
        Assert.Equal(checkedBefore, _app.PasswordsChecked);
        Assert.True((await _app.TryAsync(user, Right, deviceCookie: other)).SignedIn);
        Assert.Equal("account-global device", await EventsAsync("Security.AccountLockout", "metadata->>'scope'"));

        // Signing in gives the browser a new one, which has nothing to do with the copy.
        var renewed = (await _app.TryAsync(user, Right, deviceCookie: other)).DeviceCookie;
        Assert.NotEqual(other, renewed);
    }

    [Fact]
    public async Task ABrowserCookie_ThatIsNotForThisAccount_OrNotAsThePanelMadeIt_IsWorthNothing()
    {
        var user = await UserAsync("target");
        var neighbour = await UserAsync("neighbour");
        var signedIn = await _app.SendAsync(HttpMethod.Post, "/api/login", null, new { username = user, password = Right });
        var session = PasswordWebApplicationFactory.SessionCookieOf(signedIn).Split(';')[0];
        var genuine = (await _app.TryAsync(user, Right)).DeviceCookie!;
        var neighbours = (await _app.TryAsync(neighbour, Right)).DeviceCookie!;
        await _app.LockForStrangersAsync(user);

        var middle = genuine.Length / 2;
        var changed = genuine[..middle] + (genuine[middle] == 'A' ? 'B' : 'A') + genuine[(middle + 1)..];
        foreach (var worthless in new[]
                 {
                     neighbours, changed, genuine[..^10], genuine + "A", "HedgehogDevice=", "HedgehogDevice=nonsense", "HedgehogDevice=" + new string('A', 5000),
                     // A session is no such cookie, even one of the same account.
                     "HedgehogDevice=" + session.Split('=', 2)[1]
                 })
            Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, deviceCookie: worthless)).Status);

        Assert.True((await _app.TryAsync(user, Right, deviceCookie: genuine)).SignedIn);
    }

    [Fact]
    public async Task ABrowserCookie_SignsNobodyIn()
    {
        var device = (await _app.TryAsync(await UserAsync("no_session"), Right)).DeviceCookie!;

        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync(device));
        Assert.Equal(HttpStatusCode.Unauthorized, await _app.StatusOfAsync("HedgehogAuth=" + device.Split('=', 2)[1]));
    }

    [Fact]
    public async Task AddressesAndBrowsers_AreKnownForAsLongAsTheSettingsSay_NotLonger()
    {
        await _app.SetAsync(("knownAddressDays", 10), ("deviceDays", 20));
        var user = await UserAsync("expiring");
        var home = NewAddress();
        var signedIn = await _app.TryAsync(user, Right, home);
        Assert.Equal(_app.Time.GetUtcNow().AddDays(20), Sessions.ExpiresOf(signedIn.SetDeviceCookie!));

        _app.Time.Advance(TimeSpan.FromDays(10) - TimeSpan.FromSeconds(1));
        await _app.LockForStrangersAsync(user);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        _app.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Wrong, home)).Status);

        _app.Time.Advance(TimeSpan.FromDays(10) - TimeSpan.FromSeconds(1));
        await _app.LockForStrangersAsync(user);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, deviceCookie: signedIn.DeviceCookie)).Status);
        _app.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Wrong, deviceCookie: signedIn.DeviceCookie)).Status);

        // Allowed for longer again: the cookie says when the sign-in was, not how long it lasts.
        await _app.SetAsync(("deviceDays", 30));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, deviceCookie: signedIn.DeviceCookie)).Status);
    }

    [Fact]
    public async Task SwitchedOff_KnownAddressesAndBrowsersAreWorthNothing_AndNothingIsRemembered()
    {
        var user = await UserAsync("switched_off");
        var home = NewAddress();
        var device = (await _app.TryAsync(user, Right, home)).DeviceCookie;
        await _app.LockForStrangersAsync(user);

        await _app.SetAsync(("trustKnownAddresses", false));
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, home)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, deviceCookie: device)).Status);

        await _app.SetAsync(("trustKnownAddresses", true), ("trustDevices", false));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, deviceCookie: device)).Status);

        await _app.SetAsync(("trustKnownAddresses", false));
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, home, device)).Status);
        _app.Unlock(user);
        var signedIn = await _app.TryAsync(user, Right);
        Assert.True(signedIn.SignedIn);
        Assert.Null(signedIn.SetDeviceCookie);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_known_addresses"));
    }

    [Fact]
    public async Task ANewAddress_IsRecordedOnce()
    {
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "recorded");
        var (home, office) = (NewAddress(), NewAddress());

        foreach (var address in new[] { home, home, office, home }) Assert.True((await _app.TryAsync(user.Username, Right, address)).SignedIn);
        await _app.TryAsync(user.Username, Wrong);

        Assert.Equal($"{user.Guid}/{home}/{home}/true {user.Guid}/{office}/{office}/true",
            await EventsAsync("User.AddressRemembered", "concat_ws('/', user_id, ip_address, metadata->>'address', success::text)"));
    }

    // ---- Another password -------------------------------------------------------------------------------

    [Fact]
    public async Task ChangingOnesPassword_ForgetsEveryAddressAndBrowser_ExceptTheOneItWasDoneIn()
    {
        const string changedTo = "A_Brand_New_Password_1";
        var user = await UserAsync("changes");
        var (home, elsewhere) = (NewAddress(), NewAddress());
        var old = (await _app.TryAsync(user, Right, elsewhere)).DeviceCookie;
        var session = PasswordWebApplicationFactory.SessionCookieOf(
            await _app.SendAsync(HttpMethod.Post, "/api/login", null, new { username = user, password = Right }, home)).Split(';')[0];

        var changed = await _app.ChangeAsync(session, Right, changedTo, home);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var fresh = changed.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("HedgehogDevice=", StringComparison.Ordinal)).Split(';')[0];

        await _app.LockForStrangersAsync(user);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, changedTo, elsewhere)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, changedTo, deviceCookie: old)).Status);
        Assert.True((await _app.TryAsync(user, changedTo, deviceCookie: fresh)).SignedIn);
        Assert.True((await _app.TryAsync(user, changedTo, home)).SignedIn);
    }

    [Fact]
    public async Task APasswordSetByAnAdministrator_ForgetsEveryAddressAndBrowser()
    {
        const string setTo = "Set_By_An_Administrator_1";
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "sets");
        var adminAddress = NewAddress();
        var cookie = PasswordWebApplicationFactory.SessionCookieOf(
            await _app.SendAsync(HttpMethod.Post, "/api/login", null, new { username = admin.Username, password = Right }, adminAddress)).Split(';')[0];
        var user = await UserAsync("was_set");
        var home = NewAddress();
        var device = (await _app.TryAsync(user, Right, home)).DeviceCookie;

        var set = await _app.SendAsync(HttpMethod.Put, $"/api/admin/users/{user}/password", cookie, new { newPassword = setTo }, adminAddress);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        // The administrator who set it does not become known for the user either.
        Assert.False(set.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("HedgehogDevice=", StringComparison.Ordinal)));
        await _app.LockForStrangersAsync(user);
        foreach (var address in new[] { home, adminAddress })
            Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, setTo, address)).Status);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, setTo, deviceCookie: device)).Status);
    }

    [Fact]
    public async Task ASignInOvertakenByAnotherPassword_LeavesNobodyKnown()
    {
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "overtaken");
        var home = NewAddress();
        _app.AfterCheck = (_, _) =>
        {
            _app.AfterCheck = null;
            PasswordWebApplicationFactory.Accounts(_db.ConnectionString)
                .SetPasswordAsync(user.Guid, TestPasswords.Hash("Changed_Meanwhile_1"), "password changed").GetAwaiter().GetResult();
        };

        var answer = await _app.TryAsync(user.Username, Right, home);

        Assert.Equal(HttpStatusCode.Unauthorized, answer.Status);
        Assert.Null(answer.SetDeviceCookie);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_known_addresses"));
    }

    // ---- Names without an account ---------------------------------------------------------------------------

    public static TheoryData<string> Modes => new() { "lock", "delay" };

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ANameWithoutAnAccount_IsAnsweredLikeOneWithAnAccount(string mode)
    {
        await _app.SetAsync(("mode", mode == "lock" ? LockoutMode.Lock : LockoutMode.Delay));
        var existing = await UserAsync("exists");
        // Somebody's home and browser are known, which must not show from outside either.
        var elsewhere = (await _app.TryAsync(await UserAsync("somebody_else"), Right)).DeviceCookie;
        await _app.TryAsync(existing, Right, NewAddress());

        async Task<List<string>> AnswersAsync(string username)
        {
            var answers = new List<string>();
            async Task TryAsync(string? address, string? cookie = null)
            {
                var before = _app.PasswordsChecked;
                var answer = await _app.TryAsync(username, Wrong, address, cookie);
                answers.Add($"{(int)answer.Status} {answer.RetryAfter} {answer.Body} {answer.SetDeviceCookie} checked {_app.PasswordsChecked - before}");
            }

            var home = NewAddress();
            for (var i = 0; i < 7; i++) await TryAsync(home);
            for (var i = 0; i < 12; i++) await TryAsync(null, i % 2 == 0 ? elsewhere : null);
            await TryAsync(home);
            return answers;
        }

        var real = await AnswersAsync(existing);
        var madeUp = await AnswersAsync("nobody_" + Guid.NewGuid().ToString("N"));

        Assert.Equal(real, madeUp);
        Assert.Contains(real, a => a.StartsWith("401 "));
        Assert.Contains(real, a => a.StartsWith("423 ") && a.EndsWith("checked 0"));
        Assert.Contains(real, a => a.StartsWith("423 ") && a.EndsWith("checked 1"));
    }

    // ---- Many attempts at the same time ----------------------------------------------------------------------

    [Theory]
    [InlineData("lock", true)]
    [InlineData("lock", false)]
    [InlineData("delay", true)]
    [InlineData("delay", false)]
    public async Task AttemptsAtTheSameTime_CheckNoMorePasswordsThanTheLimit(string mode, bool existing)
    {
        await _app.SetAsync(("mode", mode == "lock" ? LockoutMode.Lock : LockoutMode.Delay));
        var user = existing ? await UserAsync("parallel") : "nobody_" + Guid.NewGuid().ToString("N");
        var before = _app.PasswordsChecked;

        // Thirty addresses, so that only the limit of the account stops them.
        var fromMany = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => _app.TryAsync(user, Wrong)));

        Assert.Equal(15, _app.PasswordsChecked - before);
        Assert.Equal(15, fromMany.Count(a => a.Body.Contains("Invalid username or password.") || a.Body.Contains("locked due to too many")));

        // One address, up to what the general limit for signing in lets through.
        _app.Unlock(user);
        before = _app.PasswordsChecked;
        var home = NewAddress();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _app.TryAsync(user, Wrong, home)));
        Assert.Equal(5, _app.PasswordsChecked - before);
    }

    [Fact]
    public async Task RightPasswordsAtTheSameTime_AreNotHeldAgainstAnyone()
    {
        var user = await UserAsync("eager");

        for (var round = 0; round < 6; round++)
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _app.TryAsync(user, Right))), a => Assert.True(a.SignedIn));

        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong)).Status);
    }

    // ---- Trouble with the database -----------------------------------------------------------------------------------

    [Fact]
    public async Task ASignInTheDatabaseFailsDuring_IsNotCounted()
    {
        var user = await UserAsync("outage");
        var home = NewAddress();
        _app.AfterCheck = (_, _) => throw new DatabaseConnectionException("db", new TimeoutException());
        for (var i = 0; i < 8; i++) Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _app.TryAsync(user, Wrong, home)).Status);
        _app.AfterCheck = null;

        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        Assert.True((await _app.TryAsync(user, Right, home)).SignedIn);
    }

    [Fact]
    public async Task WhenKnownAddressesCannotBeReadOrStored_PeopleStillSignIn_AndNobodyCountsAsKnown()
    {
        var user = await UserAsync("no_table");
        var home = NewAddress();
        var device = (await _app.TryAsync(user, Right, home)).DeviceCookie;
        await Sessions.ExecuteAsync(_db.ConnectionString, "ALTER TABLE user_known_addresses RENAME TO user_known_addresses_gone");
        try
        {
            Assert.True((await _app.TryAsync(user, Right, home, device)).SignedIn);
            await _app.LockForStrangersAsync(user);
            Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, home, device)).Status);
        }
        finally
        {
            await Sessions.ExecuteAsync(_db.ConnectionString, "ALTER TABLE user_known_addresses_gone RENAME TO user_known_addresses");
        }
        Assert.True((await _app.TryAsync(user, Right, home)).SignedIn);
    }

    // ---- What the answers say ------------------------------------------------------------------------------------

    [Fact]
    public async Task Locking_RefusesTheFifthWrongPassword_AndThenAnyWithoutCheckingIt()
    {
        var user = await UserAsync("locks");
        var home = NewAddress();

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        var fifth = await _app.TryAsync(user, Wrong, home);
        Assert.Equal((HttpStatusCode.Locked, "05:00", "300"), (fifth.Status, fifth.Wait, fifth.RetryAfter));
        Assert.Contains("Account locked due to too many failed attempts.", fifth.Body);

        _app.Time.Advance(TimeSpan.FromSeconds(61.5));
        var before = _app.PasswordsChecked;
        var refused = await _app.TryAsync(user, Right, home);
        Assert.Equal((HttpStatusCode.Locked, "03:59", "239"), (refused.Status, refused.Wait, refused.RetryAfter));
        Assert.Equal(before, _app.PasswordsChecked);

        _app.Time.Advance(TimeSpan.FromSeconds(238.5));
        Assert.True((await _app.TryAsync(user, Right, home)).SignedIn);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);

        Assert.Equal("per-IP/5", await EventsAsync("Security.AccountLockout", "concat_ws('/', metadata->>'scope', metadata->>'threshold')"));
        Assert.Equal("Account locked", await EventsAsync("User.Login.Blocked", "metadata->>'reason'"));
    }

    [Fact]
    public async Task SlowingDown_SaysHowLongToWait_LongerEachTime_AndHoldsNoRequestOpen()
    {
        await _app.SetAsync(("mode", LockoutMode.Delay), ("maxFailedAttempts", 2), ("delaySeconds", 10), ("maxDelaySeconds", 30));
        var user = await UserAsync("slowed");
        var home = NewAddress();
        var started = DateTimeOffset.UtcNow;

        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);
        foreach (var (wait, seconds) in new[] { ("00:10", 10), ("00:20", 20), ("00:30", 30), ("00:30", 30) })
        {
            var wrong = await _app.TryAsync(user, Wrong, home);
            Assert.Equal((HttpStatusCode.Locked, wait, seconds.ToString()), (wrong.Status, wrong.Wait, wrong.RetryAfter));
            _app.Time.Advance(TimeSpan.FromSeconds(seconds));
        }
        Assert.True((await _app.TryAsync(user, Right, home)).SignedIn);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong, home)).Status);

        // The clock of the panel moved, not the one on the wall.
        Assert.InRange(DateTimeOffset.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        // Recorded when it began, not for every attempt.
        Assert.Equal("per-IP", await EventsAsync("Security.AccountLockout", "metadata->>'scope'"));
    }

    [Fact]
    public async Task WithoutTheLimitForAllAddresses_OnlyTheOneForEachAddressIsLeft()
    {
        await _app.SetAsync(("accountLimitEnabled", false));
        var user = await UserAsync("unlimited");

        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await _app.TryAsync(user, Wrong)).Status);

        var home = NewAddress();
        for (var i = 0; i < 5; i++) await _app.TryAsync(user, Wrong, home);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, home)).Status);
    }

    private static string NewAddress() => PasswordWebApplicationFactory.NewAddress();
}

/// <summary>With IPv6 networks grouped, the whole network is known, and a lock for it is lifted by any of its addresses.</summary>
[Collection("IntegrationTests")]
public class GroupedIpv6SignInTests : IClassFixture<GroupedIpv6SignInWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly GroupedIpv6SignInWebApplicationFactory _app;

    public GroupedIpv6SignInTests(PostgreSqlFixture db, GroupedIpv6SignInWebApplicationFactory app)
    {
        _db = db;
        _app = app;
    }

    [Fact]
    public async Task ANewAddressInAKnownNetwork_IsKnown_OneInAnotherNetworkIsNot()
    {
        await _db.CleanDatabaseAsync();
        var user = (await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "v6_known")).Username;
        Assert.True((await _app.TryAsync(user, Right, "2001:db8:aa:1::1")).SignedIn);
        Assert.True((await _app.TryAsync(user, Right, "::ffff:203.0.113.7")).SignedIn);

        await _app.LockForStrangersAsync(user);

        Assert.True((await _app.TryAsync(user, Right, "2001:db8:aa:1:ffff::99")).SignedIn);
        Assert.True((await _app.TryAsync(user, Right, "203.0.113.7")).SignedIn);
        Assert.Equal(HttpStatusCode.Locked, (await _app.TryAsync(user, Right, "2001:db8:aa:2::1")).Status);
        Assert.Equal("2001:db8:aa:1::/64 203.0.113.7", await Sessions.ScalarAsync(_db.ConnectionString,
            "SELECT string_agg(client, ' ' ORDER BY client) FROM user_known_addresses"));
    }
}
