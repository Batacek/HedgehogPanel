using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.API.Auth;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Xunit;
using static HedgehogPanel.Tests.Integration.TestFixtures.PasswordWebApplicationFactory;
using static HedgehogPanel.Tests.Integration.TestFixtures.SignInWebApplicationFactory;
using static HedgehogPanel.Tests.Integration.TestFixtures.TwoFactorWebApplicationFactory;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Signing in to an account with two-factor authentication: a password first, then a code.</summary>
[Collection("IntegrationTests")]
public class TwoFactorSignInTests(PostgreSqlFixture db, TwoFactorWebApplicationFactory app) : IClassFixture<TwoFactorWebApplicationFactory>, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await db.CleanDatabaseAsync();
        await app.Settings.LoadAsync();
        // Codes of the last test are over.
        app.Time.Advance(TimeSpan.FromMinutes(5));
    }

    public async Task DisposeAsync()
    {
        app.AfterCheck = null;
        await app.Settings.ResetLockoutAsync();
    }

    private Task<(Account Account, TestAuthenticator App)> UserAsync(string prefix) => app.SeedAsync(db.ConnectionString, prefix);

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(db.ConnectionString, sql, parameters);

    private Task<string?> EventsAsync(string type, string columns = "event_type") =>
        ScalarAsync($"SELECT string_agg({columns}, ' ' ORDER BY occurred_at_utc) FROM user_security_events WHERE event_type = @type", ("type", type));

    /// <summary>Sessions the user can go on with, known addresses, and successful sign-ins on record.</summary>
    private Task<string?> TracesAsync(Account user) => ScalarAsync("""
        SELECT (SELECT count(*) FROM user_sessions WHERE user_uuid = @user AND revoked_at IS NULL AND ip_address <> '203.0.113.1') || ' '
               || (SELECT count(*) FROM user_known_addresses WHERE user_uuid = @user) || ' '
               || (SELECT count(*) FROM user_security_events WHERE user_id = @user AND event_type IN ('User.Login.Success', 'User.AddressRemembered'))
        """, ("user", user.Guid));

    // ---- The two steps ---------------------------------------------------------------------------------

    [Fact]
    public async Task TheFirstStep_AsksForACode_AndLeavesNoTrace()
    {
        var (user, _) = await UserAsync("first");

        var response = await app.SendAsync(HttpMethod.Post, "/api/login", null, new { username = user.Username, password = Right });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyOf(response);
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.True(body.GetProperty("twoFactorRequired").GetBoolean());
        Assert.True(response.Headers.CacheControl?.NoStore);
        // Neither a session nor what makes a browser known.
        Assert.StartsWith("HedgehogSignIn=", Assert.Single(CookieLinesOf(response), c => !c.StartsWith("XSRF-TOKEN=")));
        Assert.Equal("0 0 0", await TracesAsync(user));
    }

    [Fact]
    public async Task TheSecondStep_DoesWhatASignInDoes()
    {
        var (user, phone) = await UserAsync("second");
        var pending = await app.PasswordStepAsync(user.Username);

        var response = await app.CodeStepAsync(pending, phone.CodeAt(app.Now));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await BodyOf(response)).GetProperty("success").GetBoolean());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.OK, await app.StatusOfAsync(SessionCookieOf(response).Split(';')[0]));
        Assert.NotNull(CookieOf(response, "HedgehogDevice"));
        Assert.StartsWith("HedgehogSignIn=;", CookieLineOf(response, "HedgehogSignIn"));
        Assert.Equal("1 1 2", await TracesAsync(user));
        Assert.Equal("password and code", await EventsAsync("User.Login.Success", "metadata->>'authMethod'"));
    }

    [Fact]
    public async Task WhoeverHasNoTwoFactorAuthentication_OrNoAccount_IsAnsweredAsBefore()
    {
        await UserAsync("other");
        var plain = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "plain");

        var right = await app.TryAsync(plain.Username, Right);
        var wrong = await app.TryAsync(plain.Username, Wrong);
        var nobody = await app.TryAsync("nobody_here", Wrong);

        Assert.Equal("""{"success":true,"staySignedIn":false,"lockoutTimeRemaining":null}""", right.Body);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
        Assert.Equal("""{"error":"Invalid username or password.","lockoutTimeRemaining":null}""", wrong.Body);
        Assert.Equal((wrong.Status, wrong.Body), (nobody.Status, nobody.Body));
    }

    [Fact]
    public async Task AWrongPassword_IsAnsweredTheSame_WithAndWithoutTwoFactorAuthentication()
    {
        var (user, _) = await UserAsync("wrongpw");
        var plain = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "plainpw");

        var with = await app.TryAsync(user.Username, Wrong);
        var without = await app.TryAsync(plain.Username, Wrong);

        Assert.Equal((without.Status, without.Body), (with.Status, with.Body));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StayingSignedIn_IsRememberedBetweenTheSteps(bool staySignedIn)
    {
        var (user, phone) = await UserAsync("stay");

        var response = await app.CodeStepAsync(await app.PasswordStepAsync(user.Username, staySignedIn), phone.CodeAt(app.Now));

        Assert.Equal(staySignedIn, Sessions.ExpiresOf(SessionCookieOf(response)).HasValue);
        Assert.Equal(staySignedIn, (await BodyOf(response)).GetProperty("staySignedIn").GetBoolean());
    }

    [Fact]
    public async Task ARecoveryCode_TakesThePlaceOfTheApp_Once()
    {
        var (user, phone) = await UserAsync("recovery");

        var used = await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), phone.RecoveryCodes[0]);

        Assert.Equal(9, (await BodyOf(used)).GetProperty("recoveryCodesLeft").GetInt32());
        Assert.Equal(HttpStatusCode.OK, await app.StatusOfAsync(SessionCookieOf(used).Split(';')[0]));
        Assert.Equal("9", await EventsAsync("User.TwoFactor.RecoveryCodeUsed", "metadata->>'recoveryCodesLeft'"));
        Assert.Equal("password and recovery code", await EventsAsync("User.Login.Success", "metadata->>'authMethod'"));

        var again = await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), phone.RecoveryCodes[0]);
        Assert.Equal((HttpStatusCode.Unauthorized, "Wrong"), (again.StatusCode, await FailureOf(again)));
        Assert.Empty(SessionCookiesOf(again));
    }

    [Fact]
    public async Task ASessionTheBrowserHad_IsReplacedInTheSecondStep_NotInTheFirst()
    {
        var (user, phone) = await UserAsync("replaced");
        var before = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));

        var first = await app.SendAsync(HttpMethod.Post, "/api/login", before, new { username = user.Username, password = Right });
        Assert.Equal(HttpStatusCode.OK, await app.StatusOfAsync(before));

        var after = await app.CodeStepAsync($"{before}; {CookieOf(first, "HedgehogSignIn")}", phone.CodeAt(app.Now, 1));
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync(before));
    }

    // ---- The cookie between them -------------------------------------------------------------------------

    [Fact]
    public async Task TheCookieBetweenTheSteps_IsNoSession_AndNoSessionIsOneOfThem()
    {
        var (user, phone) = await UserAsync("cookie");
        var pending = await app.PasswordStepAsync(user.Username);
        var value = pending.Split('=', 2)[1];

        foreach (var name in new[] { "HedgehogSignIn", "HedgehogAuth", "HedgehogDevice" })
        foreach (var path in new[] { "/api/me", "/api/account/two-factor", "/api/servers" })
            Assert.Equal(HttpStatusCode.Unauthorized, await app.StatusOfAsync($"{name}={value}", path));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.ChangeAsync(pending, Right, "A_Brand_New_Password_1")).StatusCode);

        // The other way round: what a finished sign-in gave does not stand for a password.
        var signedIn = await app.CodeStepAsync(pending, phone.CodeAt(app.Now));
        foreach (var name in new[] { "HedgehogAuth", "HedgehogDevice" })
        {
            var refused = await app.CodeStepAsync($"HedgehogSignIn={CookieOf(signedIn, name)!.Split('=', 2)[1]}", phone.CodeAt(app.Now, 1));
            Assert.Equal((HttpStatusCode.Unauthorized, "SignInExpired"), (refused.StatusCode, await FailureOf(refused)));
        }
    }

    [Fact]
    public async Task WithoutTheCookie_OrWithOneThePanelDidNotMake_TheSecondStepRefusesTheRightCode()
    {
        var (_, phone) = await UserAsync("victim");
        var (mallory, _) = await UserAsync("mallory");
        var genuine = await app.PasswordStepAsync(mallory.Username);
        var middle = genuine.Length / 2;
        var changed = genuine[..middle] + (genuine[middle] == 'A' ? 'B' : 'A') + genuine[(middle + 1)..];

        foreach (var cookie in new[] { null, "HedgehogSignIn=", "HedgehogSignIn=nonsense", changed, "HedgehogSignIn=" + new string('A', 5000) })
        {
            var refused = await app.CodeStepAsync(cookie, phone.CodeAt(app.Now));
            Assert.Equal((HttpStatusCode.Unauthorized, "SignInExpired"), (refused.StatusCode, await FailureOf(refused)));
            Assert.Empty(SessionCookiesOf(refused));
        }

        // The cookie of one account and the code of another.
        var wrong = await app.CodeStepAsync(genuine, phone.CodeAt(app.Now));
        Assert.Equal((HttpStatusCode.Unauthorized, "Wrong"), (wrong.StatusCode, await FailureOf(wrong)));
    }

    [Fact]
    public async Task TheCookie_IsOverAfterFiveMinutes()
    {
        var (user, phone) = await UserAsync("slow");
        var pending = await app.PasswordStepAsync(user.Username);

        app.Time.Advance(PendingSignIns.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal("Wrong", await FailureOf(await app.CodeStepAsync(pending, phone.WrongCodeAt(app.Now))));
        app.Time.Advance(TimeSpan.FromSeconds(1));

        var late = await app.CodeStepAsync(pending, phone.CodeAt(app.Now));
        Assert.Equal((HttpStatusCode.Unauthorized, "SignInExpired"), (late.StatusCode, await FailureOf(late)));
        Assert.StartsWith("HedgehogSignIn=;", CookieLineOf(late, "HedgehogSignIn"));
    }

    [Theory]
    [InlineData("UPDATE users SET password_hash = 'hh1$another' WHERE uuid = @user")]
    [InlineData("UPDATE users SET password_hash = 'locked$default-password' WHERE uuid = @user")]
    [InlineData("UPDATE users SET username = 'renamed' WHERE uuid = @user")]
    [InlineData("INSERT INTO groups (name) VALUES ('admin'); INSERT INTO user_groups (user_uuid, group_uuid) SELECT @user, uuid FROM groups WHERE name = 'admin'")]
    [InlineData("DELETE FROM user_totp WHERE user_uuid = @user")]
    [InlineData("DELETE FROM users WHERE uuid = @user")]
    public async Task AnAccountThatChangesBetweenTheSteps_StartsAgainWithThePassword(string change)
    {
        var (user, phone) = await UserAsync("changes");
        var pending = await app.PasswordStepAsync(user.Username);

        await Sessions.ExecuteAsync(db.ConnectionString, change, ("user", user.Guid));

        var refused = await app.CodeStepAsync(pending, phone.CodeAt(app.Now));
        Assert.Equal((HttpStatusCode.Unauthorized, "SignInExpired"), (refused.StatusCode, await FailureOf(refused)));
        Assert.Empty(SessionCookiesOf(refused));
        Assert.Equal("0 0 0", await TracesAsync(user));
    }

    [Fact]
    public async Task TurningItOnWhileAPasswordIsBeingChecked_MakesThatSignInAskForACodeToo()
    {
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "race");
        app.AfterCheck = (_, _) => TestTwoFactor.TurnOnAsync(db.ConnectionString, user.Guid, app.Now).GetAwaiter().GetResult();

        var response = await app.TrySignInAsync(user.Username, Right);

        Assert.Empty(SessionCookiesOf(response));
        Assert.True((await BodyOf(response)).GetProperty("twoFactorRequired").GetBoolean());
        Assert.Equal("0 0 0", await TracesAsync(user));
    }

    // ---- Guessing codes ----------------------------------------------------------------------------------

    [Fact]
    public async Task GuessingCodes_StopsForAllAddressesTogether_ButNotForTheOwnersOwnOnes()
    {
        var (user, phone) = await UserAsync("guessed");
        var home = NewAddress();
        var signedIn = await app.CodeStepAsync(await app.PasswordStepAsync(user.Username, address: home), phone.CodeAt(app.Now), home);
        var device = CookieOf(signedIn, "HedgehogDevice");
        app.Time.Advance(TimeSpan.FromMinutes(2));
        var stolen = await app.PasswordStepAsync(user.Username);

        for (var i = 0; i < WrongCodeLimit.FreeFailures; i++)
        {
            var wrong = await app.CodeStepAsync(stolen, phone.WrongCodeAt(app.Now));
            Assert.Equal((HttpStatusCode.Unauthorized, 0), (wrong.StatusCode, (await BodyOf(wrong)).GetProperty("retryAfterSeconds").GetInt32()));
        }
        var last = await app.CodeStepAsync(stolen, phone.WrongCodeAt(app.Now));
        Assert.Equal((HttpStatusCode.Unauthorized, "60"), (last.StatusCode, last.Headers.RetryAfter?.ToString()));

        // Another address, and even the right code: not checked.
        var refused = await app.CodeStepAsync(stolen, phone.CodeAt(app.Now));
        Assert.Equal((HttpStatusCode.TooManyRequests, "TooManyWrong"), (refused.StatusCode, await FailureOf(refused)));
        Assert.NotNull(refused.Headers.RetryAfter);

        // The owner, at home without the cookie and elsewhere with it, and anywhere with a recovery code.
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(await app.PasswordStepAsync(user.Username, address: home), phone.CodeAt(app.Now, -1), home)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync($"{await app.PasswordStepAsync(user.Username)}; {device}", phone.CodeAt(app.Now))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(await app.PasswordStepAsync(user.Username), phone.RecoveryCodes[0])).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.CodeStepAsync(stolen, phone.CodeAt(app.Now, 1))).StatusCode);
    }

    [Fact]
    public async Task CodesSentAllAtOnce_AreNotCheckedBeyondTheLimit()
    {
        var (user, phone) = await UserAsync("burst");
        var pending = await app.PasswordStepAsync(user.Username);

        var answers = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => app.CodeStepAsync(pending, phone.WrongCodeAt(app.Now))));

        Assert.Equal(WrongCodeLimit.FreeFailures + 1, answers.Count(a => a.StatusCode == HttpStatusCode.Unauthorized));
        Assert.Equal(10, answers.Count(a => a.StatusCode == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task ABrowserKnownFromBeforeTwoFactorAuthentication_IsNotKnownAfterwards()
    {
        // Somebody with the password could have collected as many of these cookies as they liked,
        // each with its own allowance of wrong codes.
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "collected");
        var home = NewAddress();
        var device = (await app.TryAsync(user.Username, Right, home)).DeviceCookie;
        var phone = await TestTwoFactor.TurnOnAsync(db.ConnectionString, user.Guid, app.Now);
        var pending = await app.PasswordStepAsync(user.Username);

        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++) await app.CodeStepAsync($"{pending}; {device}", phone.WrongCodeAt(app.Now), home);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.CodeStepAsync($"{pending}; {device}", phone.CodeAt(app.Now), home)).StatusCode);
        Assert.Equal("unknown client", await ScalarAsync(
            "SELECT string_agg(DISTINCT metadata->>'scope', ',') FROM user_security_events WHERE event_type = 'User.TwoFactor.CodeFailed' AND metadata->>'failureReason' = 'Wrong code'"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("not a code")]
    public async Task WhatCannotBeACode_DoesNotCount(string typed)
    {
        var (user, phone) = await UserAsync("typo");
        var pending = await app.PasswordStepAsync(user.Username);

        for (var i = 0; i < 6; i++)
        {
            var refused = await app.CodeStepAsync(pending, typed);
            Assert.Equal((HttpStatusCode.BadRequest, "NotACode"), (refused.StatusCode, await FailureOf(refused)));
        }

        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(pending, phone.CodeAt(app.Now))).StatusCode);
    }

    [Fact]
    public async Task TheRightPassword_DoesNotForgiveWrongOnes_UntilTheCodeIsRightToo()
    {
        var (user, phone) = await UserAsync("forgive");
        var address = NewAddress();
        for (var i = 0; i < 4; i++) await app.TryAsync(user.Username, Wrong, address);

        var pending = await app.PasswordStepAsync(user.Username, address: address);
        Assert.Equal(HttpStatusCode.Locked, (await app.TryAsync(user.Username, Wrong, address)).Status);

        address = NewAddress();
        for (var i = 0; i < 4; i++) await app.TryAsync(user.Username, Wrong, address);
        pending = await app.PasswordStepAsync(user.Username, address: address);
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(pending, phone.CodeAt(app.Now), address)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.TryAsync(user.Username, Wrong, address)).Status);
    }

    [Fact]
    public async Task WhenTheSecretCannotBeRead_TheAppIsNoUse_ButARecoveryCodeIs()
    {
        var (user, phone) = await UserAsync("lostkey");
        await Sessions.ExecuteAsync(db.ConnectionString, "UPDATE user_totp SET secret = 'enc1:' || encode(decode(repeat('00', 60), 'hex'), 'base64')");
        var pending = await app.PasswordStepAsync(user.Username);

        var refused = await app.CodeStepAsync(pending, phone.CodeAt(app.Now));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "CannotCheck"), (refused.StatusCode, await FailureOf(refused)));
        Assert.Equal(HttpStatusCode.OK, (await app.CodeStepAsync(pending, phone.RecoveryCodes[0])).StatusCode);
    }

    // ---- What is recorded --------------------------------------------------------------------------------

    [Fact]
    public async Task WrongCodes_AreRecorded_AndTheOwnerIsToldUntilThePasswordIsAnother()
    {
        var (user, phone) = await UserAsync("warned");
        var stolen = await app.PasswordStepAsync(user.Username);
        for (var i = 0; i < 2; i++) await app.CodeStepAsync(stolen, phone.WrongCodeAt(app.Now));

        Assert.Equal("Wrong code|unknown client|signing in|The password was right|false", await ScalarAsync("""
            SELECT DISTINCT concat_ws('|', metadata->>'failureReason', metadata->>'scope', metadata->>'reason', metadata->>'signal', success::text)
            FROM user_security_events WHERE event_type = 'User.TwoFactor.CodeFailed' AND user_id = @user
            """, ("user", user.Guid)));

        var session = await app.SignInWithCodeAsync(user.Username, phone.CodeAt(app.Now));
        var told = (await BodyOf(await app.SendAsync(HttpMethod.Get, "/api/me", session))).GetProperty("twoFactor");
        Assert.Equal(2, told.GetProperty("wrongCodes").GetInt32());
        Assert.Equal(app.Now, told.GetProperty("lastWrongCodeAt").GetDateTimeOffset());
        Assert.False(told.GetProperty("fewRecoveryCodes").GetBoolean());

        var changed = SessionCookieOf(await app.ChangeAsync(session, Right, "A_Brand_New_Password_1")).Split(';')[0];
        told = (await BodyOf(await app.SendAsync(HttpMethod.Get, "/api/me", changed))).GetProperty("twoFactor");
        Assert.Equal(0, told.GetProperty("wrongCodes").GetInt32());
        // The password is another, the second factor is not.
        var again = await app.SendAsync(HttpMethod.Post, "/api/login", null, new { username = user.Username, password = "A_Brand_New_Password_1" });
        Assert.True((await BodyOf(again)).GetProperty("twoFactorRequired").GetBoolean());
    }

    [Fact]
    public async Task NeitherTheAuditLogNorTheLogFile_HoldsACodeOrASecret()
    {
        var (user, phone) = await UserAsync("silent");
        var log = new HttpsWebApplicationFactory.CollectedLog();
        using var _ = Collecting(log, typeof(AuthEndpoints), typeof(TwoFactorEndpoints));
        var wrong = phone.WrongCodeAt(app.Now);

        var pending = await app.PasswordStepAsync(user.Username);
        await app.CodeStepAsync(pending, wrong);
        await app.CodeStepAsync(pending, RecoveryCodes.NewSet()[0]);
        await app.CodeStepAsync(pending, "garbage-that-was-typed");
        var session = await app.SignInWithCodeAsync(user.Username, phone.RecoveryCodes[0]);
        var renewed = await app.SendAsync(HttpMethod.Post, AccountRoute + "/recovery-codes", session, new { currentPassword = Right, code = phone.CodeAt(app.Now) });
        var fresh = (await BodyOf(renewed)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        var off = await app.SendAsync(HttpMethod.Post, AccountRoute + "/disable", session, new { currentPassword = Right, code = fresh[0] });
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        var on = await app.SendAsync(HttpMethod.Post, AccountRoute + "/setup", SessionCookieOf(off).Split(';')[0], new { currentPassword = Right });
        var secret = (await BodyOf(on)).GetProperty("secret").GetString()!;

        var lines = string.Join('\n', log.Lines());
        // It was listening.
        Assert.Contains("Wrong code", lines);
        Assert.Contains("User.TwoFactor.Disabled", lines);
        var rows = (await ScalarAsync("SELECT string_agg(concat_ws(' ', event_type, user_agent, metadata::text), ' ') FROM user_security_events"))!;
        Assert.Contains("User.TwoFactor.RecoveryCodesRenewed", rows);
        var secrets = phone.RecoveryCodes.Concat(fresh).SelectMany(c => new[] { c, c.Replace("-", ""), RecoveryCodes.HashOf(user.Guid, c) })
            .Append(wrong).Append(phone.CodeAt(app.Now)).Append(secret).Append(Totp.ToBase32(phone.Secret)).Append("garbage-that-was-typed").Append(Right)
            .Append(pending.Split('=', 2)[1]);
        foreach (var hidden in secrets)
        {
            Assert.DoesNotContain(hidden, lines);
            Assert.DoesNotContain(hidden, rows);
        }
    }

    /// <summary>
    /// Sends what the static loggers of <paramref name="types"/> write to <paramref name="log"/> too, until it is
    /// disposed. They were made with the first test application, whichever that was, and keep its log.
    /// </summary>
    private static IDisposable Collecting(HttpsWebApplicationFactory.CollectedLog log, params Type[] types)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var restore = types.Select(type =>
        {
            var file = typeof(HedgehogPanel.Infrastructure.Logging.HedgehogLogger).GetField("_fileLogger", hidden)!
                .GetValue(type.GetField("Logger", hidden)!.GetValue(null))!;
            var target = file.GetType().GetField("_logger", hidden)!;
            var before = target.GetValue(file);
            target.SetValue(file, new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger());
            return (Action)(() => target.SetValue(file, before));
        }).ToList();
        return new Restore(() => restore.ForEach(r => r()));
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
