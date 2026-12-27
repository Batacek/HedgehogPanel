using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.Endpoints;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>Storing two-factor authentication, and checking codes against what is stored.</summary>
[Collection("IntegrationTests")]
public class TwoFactorRepositoryTests(PostgreSqlFixture db) : IAsyncLifetime
{
    private const string Address = "203.0.113.5";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TwoFactorRepository _twoFactor = TestTwoFactor.Repository(db.ConnectionString);
    private readonly IAccountRepository _accounts = PasswordWebApplicationFactory.Accounts(db.ConnectionString);

    public Task InitializeAsync() => db.CleanDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(db.ConnectionString, sql, parameters);

    private async Task<(Account Account, TestAuthenticator App)> UserAsync(string name)
    {
        var account = await PasswordWebApplicationFactory.SeedAsync(db.ConnectionString, name, "hh1$" + name);
        return (account, await TestTwoFactor.TurnOnAsync(db.ConnectionString, account.Guid, T0));
    }

    private async Task<AccountSessionState> StateAsync(Account account) => (await _accounts.GetSessionStateAsync(account.Guid))!;

    private static TypedCode Typed(string code, DateTimeOffset at, string client = Address, params string[] allowances) =>
        new(Totp.Read(code), Totp.Read(code) is null ? RecoveryCodes.Read(code) : null, client,
            allowances.Length > 0 ? allowances : [WrongCodeLimit.Others], at);

    private async Task<CodeCheck> CheckAsync(Account account, string code, DateTimeOffset at, string client = Address, params string[] allowances) =>
        await _twoFactor.CheckAsync(await StateAsync(account), Typed(code, at, client, allowances));

    private static NewUserSession SessionOf(Account account, DateTimeOffset at) => new(Guid.NewGuid(), account.Guid, at, false, Address, null);

    // ---- Codes of the app ------------------------------------------------------------------------------

    [Fact]
    public async Task ACode_WorksOnce_AndSoDoesEveryEarlierOne()
    {
        var (alice, app) = await UserAsync("alice");

        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(T0), T0)).Outcome);
        Assert.Equal(CodeOutcome.AlreadyUsed, (await CheckAsync(alice, app.CodeAt(T0), T0)).Outcome);
        Assert.Equal(CodeOutcome.AlreadyUsed, (await CheckAsync(alice, app.CodeAt(T0, -1), T0)).Outcome);
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(T0, 1), T0)).Outcome);
        // Still shown by a clock that is behind, but used.
        Assert.Equal(CodeOutcome.AlreadyUsed, (await CheckAsync(alice, app.CodeAt(T0, 1), T0.AddSeconds(30))).Outcome);
    }

    [Fact]
    public async Task OfTheSameCodeSentAtOnce_OneIsAccepted()
    {
        var (alice, app) = await UserAsync("alice");

        var checks = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => CheckAsync(alice, app.CodeAt(T0), T0))));

        Assert.Single(checks, c => c.Outcome == CodeOutcome.Right);
        Assert.Equal(3, checks.Count(c => c.Outcome == CodeOutcome.AlreadyUsed));
    }

    [Fact]
    public async Task CodesOfAnotherUser_AreWrong()
    {
        var (alice, _) = await UserAsync("alice");
        var (_, bobs) = await UserAsync("bob");

        Assert.Equal(CodeOutcome.Wrong, (await CheckAsync(alice, bobs.CodeAt(T0), T0)).Outcome);
        Assert.Equal(CodeOutcome.Wrong, (await CheckAsync(alice, bobs.RecoveryCodes[0], T0)).Outcome);
        Assert.Equal("10", await ScalarAsync("SELECT count(*) FROM user_recovery_codes r JOIN users u ON u.uuid = r.user_uuid WHERE u.username = 'bob'"));
    }

    [Fact]
    public async Task ASecret_IsStoredEncrypted_AndCannotBeReadForAnotherUser()
    {
        var (alice, app) = await UserAsync("alice");
        var (bob, _) = await UserAsync("bob");
        var stored = await ScalarAsync("SELECT string_agg(secret, ' ') FROM user_totp");
        Assert.DoesNotContain(Totp.ToBase32(app.Secret), stored);
        Assert.DoesNotContain(Convert.ToBase64String(app.Secret), stored);
        Assert.All(stored!.Split(' '), s => Assert.StartsWith("enc1:", s));

        // Somebody who can write to the database gives Bob the secret of an app they have.
        await Sessions.ExecuteAsync(db.ConnectionString,
            "UPDATE user_totp SET secret = (SELECT secret FROM user_totp WHERE user_uuid = @alice) WHERE user_uuid = @bob", ("alice", alice.Guid), ("bob", bob.Guid));
        Assert.Equal(CodeOutcome.CannotCheck, (await CheckAsync(bob, app.CodeAt(T0), T0)).Outcome);

        // Nor does one in plain text count.
        await Sessions.ExecuteAsync(db.ConnectionString, "UPDATE user_totp SET secret = @plain", ("plain", Convert.ToBase64String(app.Secret)));
        Assert.Equal(CodeOutcome.CannotCheck, (await CheckAsync(alice, app.CodeAt(T0), T0)).Outcome);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_wrong_codes"));
    }

    // ---- Recovery codes --------------------------------------------------------------------------------

    [Fact]
    public async Task ARecoveryCode_WorksOnce_HoweverItIsWritten()
    {
        var (alice, app) = await UserAsync("alice");

        var used = await CheckAsync(alice, app.RecoveryCodes[3].Replace("-", " ").ToLowerInvariant(), T0);

        Assert.Equal((CodeOutcome.Right, true, 9), (used.Outcome, used.IsRecoveryCode, used.RecoveryCodesLeft));
        Assert.Equal(CodeOutcome.Wrong, (await CheckAsync(alice, app.RecoveryCodes[3], T0)).Outcome);
        Assert.Equal(8, (await CheckAsync(alice, app.RecoveryCodes[4], T0)).RecoveryCodesLeft);
        // The database never saw one.
        var stored = await ScalarAsync("SELECT string_agg(code_hash, ' ') FROM user_recovery_codes");
        Assert.All(app.RecoveryCodes, code => Assert.DoesNotContain(code.Replace("-", ""), stored));
    }

    [Fact]
    public async Task OfTheSameRecoveryCodeSentAtOnce_OneIsAccepted()
    {
        var (alice, app) = await UserAsync("alice");

        var checks = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => CheckAsync(alice, app.RecoveryCodes[0], T0))));

        Assert.Single(checks, c => c.Outcome == CodeOutcome.Right);
        Assert.Equal("9", await ScalarAsync("SELECT count(*) FROM user_recovery_codes"));
    }

    [Fact]
    public async Task NewRecoveryCodes_TakeThePlaceOfTheOldOnes_ButOnlyWithARightCode()
    {
        var (alice, app) = await UserAsync("alice");
        var fresh = RecoveryCodes.NewSet();

        Assert.Equal(CodeOutcome.Wrong, (await _twoFactor.ReplaceRecoveryCodesAsync(await StateAsync(alice), Typed(app.WrongCodeAt(T0), T0), fresh)).Outcome);
        Assert.Equal(CodeOutcome.Wrong, (await CheckAsync(alice, fresh[0], T0)).Outcome);

        Assert.Equal(CodeOutcome.Right, (await _twoFactor.ReplaceRecoveryCodesAsync(await StateAsync(alice), Typed(app.RecoveryCodes[0], T0), fresh)).Outcome);
        Assert.Equal(CodeOutcome.Wrong, (await CheckAsync(alice, app.RecoveryCodes[1], T0)).Outcome);
        Assert.Equal(9, (await CheckAsync(alice, fresh[0], T0)).RecoveryCodesLeft);
    }

    // ---- Wrong codes -----------------------------------------------------------------------------------

    [Fact]
    public async Task WrongCodes_MakeEveryStrangerWaitLongerAndLonger_WhateverTheAddress()
    {
        var (alice, app) = await UserAsync("alice");
        var now = T0;
        for (var i = 1; i <= 18; i++)
        {
            var wrong = await CheckAsync(alice, app.WrongCodeAt(now), now, $"198.51.100.{i}");
            Assert.Equal((CodeOutcome.Wrong, WrongCodeLimit.WaitAfter(i)), (wrong.Outcome, wrong.Wait));
            if (wrong.Wait == TimeSpan.Zero) continue;

            // Not even the right code is checked before the time is over, nor does trying make it longer.
            var early = now + wrong.Wait - TimeSpan.FromSeconds(1);
            var refused = await CheckAsync(alice, app.CodeAt(early), early, $"198.51.101.{i}");
            Assert.Equal((CodeOutcome.TooManyWrong, TimeSpan.FromSeconds(1)), (refused.Outcome, refused.Wait));
            now += wrong.Wait;
        }

        Assert.Equal(TimeSpan.FromDays(1), WrongCodeLimit.WaitAfter(18));
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(now), now)).Outcome);
    }

    [Fact]
    public async Task WrongCodesSentAtOnce_AreCountedBeforeTheNextIsChecked()
    {
        var (alice, app) = await UserAsync("alice");
        var state = await StateAsync(alice);

        var checks = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            _twoFactor.CheckAsync(state, Typed(app.WrongCodeAt(T0), T0, $"198.51.100.{i}")))));

        Assert.Equal(WrongCodeLimit.FreeFailures + 1, checks.Count(c => c.Outcome == CodeOutcome.Wrong));
        Assert.Equal(15, checks.Count(c => c.Outcome == CodeOutcome.TooManyWrong));
    }

    [Fact]
    public async Task ACodeUsedBefore_CountsAsAWrongOne()
    {
        var (alice, app) = await UserAsync("alice");
        await CheckAsync(alice, app.CodeAt(T0), T0);

        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++) await CheckAsync(alice, app.CodeAt(T0), T0);

        Assert.Equal(CodeOutcome.TooManyWrong, (await CheckAsync(alice, app.CodeAt(T0, 1), T0)).Outcome);
    }

    [Fact]
    public async Task WhileStrangersHaveToWait_TheOwnerGetsIn_InAKnownBrowser_AtAKnownAddress_OrWithARecoveryCode()
    {
        var (alice, app) = await UserAsync("alice");
        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++) await CheckAsync(alice, app.WrongCodeAt(T0), T0, "198.51.100.1");
        Assert.Equal(CodeOutcome.TooManyWrong, (await CheckAsync(alice, app.CodeAt(T0), T0)).Outcome);

        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(T0, -1), T0, Address, "browser:1", WrongCodeLimit.Others)).Outcome);
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(T0), T0, Address, "address:" + Address, WrongCodeLimit.Others)).Outcome);
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.RecoveryCodes[0], T0)).Outcome);
        // None of that makes it easier for the strangers.
        Assert.Equal(CodeOutcome.TooManyWrong, (await CheckAsync(alice, app.CodeAt(T0, 1), T0)).Outcome);
    }

    [Fact]
    public async Task WrongCodesOfAKnownBrowser_UseUpItsOwnAllowance_AndThenThatOfEverybody()
    {
        var (alice, app) = await UserAsync("alice");
        string[] known = ["browser:1", WrongCodeLimit.Others];

        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++)
            Assert.Equal("browser:1", (await CheckAsync(alice, app.WrongCodeAt(T0), T0, Address, known)).Allowance);

        Assert.Equal(WrongCodeLimit.Others, (await CheckAsync(alice, app.WrongCodeAt(T0), T0, Address, known)).Allowance);
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(T0), T0, "198.51.100.9", "browser:2", WrongCodeLimit.Others)).Outcome);
    }

    [Fact]
    public async Task ARightCode_ForgivesWhatTheSameClientJustMistyped_AndNothingElse()
    {
        var (alice, app) = await UserAsync("alice");
        var now = T0.AddHours(1);
        await CheckAsync(alice, app.WrongCodeAt(T0), T0); // too long ago
        await CheckAsync(alice, app.WrongCodeAt(now), now, "198.51.100.1"); // somebody else
        await CheckAsync(alice, app.WrongCodeAt(now), now, Address, "browser:1"); // another allowance
        await CheckAsync(alice, app.WrongCodeAt(now), now);
        await CheckAsync(alice, app.WrongCodeAt(now), now);

        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(now), now)).Outcome);

        Assert.Equal("3", await ScalarAsync("SELECT count(*) FROM user_wrong_codes"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_wrong_codes WHERE client = @address AND allowance = 'others'", ("address", Address)));
    }

    [Fact]
    public async Task WrongCodes_AreForgottenAfter30Days()
    {
        var (alice, app) = await UserAsync("alice");
        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++) await CheckAsync(alice, app.WrongCodeAt(T0), T0);
        var later = T0 + WrongCodeLimit.CountsFor;

        Assert.Equal(TimeSpan.Zero, (await CheckAsync(alice, app.WrongCodeAt(later), later)).Wait);

        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_wrong_codes"));
    }

    [Fact]
    public async Task ChangingThePassword_DoesNotGiveNewGuesses_ButTheOwnerIsNoLongerWarned()
    {
        var (alice, app) = await UserAsync("alice");
        for (var i = 0; i <= WrongCodeLimit.FreeFailures; i++) await CheckAsync(alice, app.WrongCodeAt(T0), T0);
        Assert.Equal((5, T0), ((await _twoFactor.GetStatusAsync(alice.Guid, T0))!.WrongCodes, (await _twoFactor.GetStatusAsync(alice.Guid, T0))!.LastWrongCodeAt));

        var after = await _accounts.SetPasswordAsync(alice.Guid, "hh1$new", "password changed");

        Assert.NotNull(after!.TwoFactorId);
        Assert.Equal(CodeOutcome.TooManyWrong, (await CheckAsync(alice, app.CodeAt(T0), T0)).Outcome);
        Assert.Equal((0, null), ((await _twoFactor.GetStatusAsync(alice.Guid, T0))!.WrongCodes, (await _twoFactor.GetStatusAsync(alice.Guid, T0))!.LastWrongCodeAt));
    }

    [Fact]
    public async Task AnAdministratorsUnlock_ForgetsTheWrongCodesOfThatUserOnly()
    {
        var (alice, app) = await UserAsync("alice");
        var (bob, bobs) = await UserAsync("bob");
        await CheckAsync(alice, app.WrongCodeAt(T0), T0);
        await CheckAsync(bob, bobs.WrongCodeAt(T0), T0);

        await _twoFactor.ForgetWrongCodesAsync("alice");

        Assert.Equal("bob", await ScalarAsync("SELECT string_agg(username, ',') FROM user_wrong_codes w JOIN users u ON u.uuid = w.user_uuid"));
    }

    // ---- Turning it on and off ---------------------------------------------------------------------------

    [Fact]
    public async Task TurningItOn_EndsTheSessions_AndForgetsTheAddresses()
    {
        var alice = await PasswordWebApplicationFactory.SeedAsync(db.ConnectionString, "alice", "hh1$alice");
        var before = await StateAsync(alice);
        var sessions = new UserSessionRepository(new EndpointTestConnectionFactory(db.ConnectionString));
        await sessions.StartAsync(SessionOf(alice, T0), before);
        await new KnownAddressRepository(new EndpointTestConnectionFactory(db.ConnectionString)).RememberAsync(before, Address, T0, T0.AddDays(-30));
        var goesOn = SessionOf(alice, T0);

        var after = await _twoFactor.EnableAsync(before, Totp.NewSecret(), Totp.StepAt(T0), RecoveryCodes.NewSet(), goesOn);

        Assert.Equal(before with { TwoFactorId = after!.TwoFactorId }, after);
        Assert.NotNull(after.TwoFactorId);
        Assert.Equal(goesOn.Id.ToString(), await ScalarAsync("SELECT string_agg(uuid::text, ',') FROM user_sessions WHERE revoked_at IS NULL"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM user_known_addresses"));
        // Turned on already, in another tab.
        Assert.Null(await _twoFactor.EnableAsync(before, Totp.NewSecret(), 0, RecoveryCodes.NewSet(), SessionOf(alice, T0)));
        Assert.Null(await _twoFactor.EnableAsync(after, Totp.NewSecret(), 0, RecoveryCodes.NewSet(), SessionOf(alice, T0)));
    }

    [Fact]
    public async Task ASignInWithThePasswordAlone_ThatStartedBeforeItWasTurnedOn_GetsNoSession()
    {
        var alice = await PasswordWebApplicationFactory.SeedAsync(db.ConnectionString, "alice", "hh1$alice");
        var checkedAgainst = await StateAsync(alice);

        await TestTwoFactor.TurnOnAsync(db.ConnectionString, alice.Guid, T0);

        var sessions = new UserSessionRepository(new EndpointTestConnectionFactory(db.ConnectionString));
        Assert.False(await sessions.StartAsync(SessionOf(alice, T0), checkedAgainst));
        // And the other way round: the state from before it was turned off, or on again.
        var on = await StateAsync(alice);
        Assert.True(await _twoFactor.ResetAsync(alice.Guid, "test"));
        Assert.False(await sessions.StartAsync(SessionOf(alice, T0), on));
        await TestTwoFactor.TurnOnAsync(db.ConnectionString, alice.Guid, T0);
        Assert.False(await sessions.StartAsync(SessionOf(alice, T0), on));
    }

    [Fact]
    public async Task TurningItOff_TakesARightCode_AndLeavesNothingBehind()
    {
        var (alice, app) = await UserAsync("alice");
        var state = await StateAsync(alice);

        var (wrong, unchanged) = await _twoFactor.DisableAsync(state, Typed(app.WrongCodeAt(T0), T0), SessionOf(alice, T0));
        Assert.Equal((CodeOutcome.Wrong, true), (wrong.Outcome, unchanged is null));
        Assert.Equal(state, await StateAsync(alice));
        Assert.Equal("1|1", await ScalarAsync("SELECT count(*) FILTER (WHERE revoked_at IS NULL) || '|' || (SELECT count(*) FROM user_wrong_codes) FROM user_sessions"));

        var session = SessionOf(alice, T0);
        var (right, after) = await _twoFactor.DisableAsync(state, Typed(app.CodeAt(T0), T0), session);

        Assert.Equal(CodeOutcome.Right, right.Outcome);
        Assert.Equal(state with { TwoFactorId = null }, after);
        Assert.Equal(session.Id.ToString(), await ScalarAsync("SELECT string_agg(uuid::text, ',') FROM user_sessions WHERE revoked_at IS NULL"));
        Assert.Equal("0", await ScalarAsync(
            "SELECT (SELECT count(*) FROM user_totp) + (SELECT count(*) FROM user_recovery_codes) + (SELECT count(*) FROM user_wrong_codes)"));
        Assert.Null(await _twoFactor.GetStatusAsync(alice.Guid, T0));
        Assert.False(await _twoFactor.ResetAsync(alice.Guid, "test"));
    }

    [Fact]
    public async Task NothingHappens_ForAnAccountThatHasChangedSinceThePasswordWasChecked()
    {
        var (alice, app) = await UserAsync("alice");
        var stale = await StateAsync(alice);
        await _accounts.SetPasswordAsync(alice.Guid, "hh1$new", "password changed");

        Assert.Equal(CodeOutcome.AccountChanged, (await _twoFactor.CheckAsync(stale, Typed(app.CodeAt(T0), T0))).Outcome);
        Assert.Equal(CodeOutcome.AccountChanged, (await _twoFactor.DisableAsync(stale, Typed(app.RecoveryCodes[0], T0), SessionOf(alice, T0))).Check.Outcome);
        Assert.Equal(CodeOutcome.AccountChanged, (await _twoFactor.ReplaceRecoveryCodesAsync(stale, Typed(app.CodeAt(T0), T0), RecoveryCodes.NewSet())).Outcome);

        // Neither code was used up.
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.CodeAt(T0), T0)).Outcome);
        Assert.Equal(CodeOutcome.Right, (await CheckAsync(alice, app.RecoveryCodes[0], T0)).Outcome);
    }

    [Fact]
    public async Task DeletingAnAccount_DeletesEverything()
    {
        var (alice, app) = await UserAsync("alice");
        var (bob, _) = await UserAsync("bob");
        await CheckAsync(alice, app.WrongCodeAt(T0), T0);
        Assert.Equal(new HashSet<Guid> { alice.Guid, bob.Guid }, await _twoFactor.ListUsersAsync());
        Assert.Equal(2, await _twoFactor.CountSecretsAsync());

        await _accounts.DeleteAsync(alice.Guid);

        Assert.Equal("1|10|0", await ScalarAsync(
            "SELECT (SELECT count(*) FROM user_totp) || '|' || (SELECT count(*) FROM user_recovery_codes) || '|' || (SELECT count(*) FROM user_wrong_codes)"));
    }

    [Fact]
    public void ATypedCode_IsNotWrittenOut()
    {
        Assert.DoesNotContain("123456", Typed("123456", T0).ToString());
        Assert.DoesNotContain("ABCD", $"{Typed("ABCD-EFGH-JKLM-2345", T0)}");
    }
}
