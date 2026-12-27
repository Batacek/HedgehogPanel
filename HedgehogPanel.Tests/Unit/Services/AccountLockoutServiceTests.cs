using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>How many passwords can be tried, and what it takes to get past that.</summary>
public class AccountLockoutServiceTests
{
    private const string Owner = "192.0.2.1";

    private readonly TestTimeProvider _time = new();
    private readonly AccountLockoutService _service;
    private LockoutConfig _policy = new();

    public AccountLockoutServiceTests()
    {
        _service = NewService();
    }

    private AccountLockoutService NewService(int maxCounters = AccountLockoutService.MaxCounters)
    {
        var settings = new Mock<IPanelSettings>();
        settings.SetupGet(s => s.Lockout).Returns(() => _policy);
        return new AccountLockoutService(settings.Object, _time, maxCounters);
    }

    private ISignInAttempt? Begin(string client, bool known = false, Guid? device = null, string username = "alice", AccountLockoutService? service = null) =>
        (service ?? _service).TryBegin(username, client, known, device, out _);

    /// <summary>One attempt with a wrong password: how long to wait, whether it was refused or let through.</summary>
    private async Task<(bool Checked, double Wait)> FailAsync(string client, bool known = false, Guid? device = null, string username = "alice", AccountLockoutService? service = null)
    {
        using var attempt = (service ?? _service).TryBegin(username, client, known, device, out var wait);
        if (attempt is null) return (false, wait.TotalSeconds);
        return (true, (await attempt.FailAsync())?.TotalSeconds ?? 0);
    }

    private double RefusedFor(string client, bool known = false, Guid? device = null, string username = "alice", AccountLockoutService? service = null)
    {
        using var attempt = (service ?? _service).TryBegin(username, client, known, device, out var wait);
        return attempt is null ? wait.TotalSeconds : 0;
    }

    private static string Address(int number) => $"198.51.{number / 250}.{number % 250 + 1}";

    /// <summary>Failures from as many addresses, which lock the account for everyone it does not know.</summary>
    private async Task FillAccountLimitAsync(AccountLockoutService? service = null, string username = "alice")
    {
        for (var i = 0; i < _policy.AccountMaxFailedAttempts; i++)
            Assert.True((await FailAsync(Address(i), username: username, service: service)).Checked);
    }

    // ---- Locking ------------------------------------------------------------------------------

    [Fact]
    public async Task TheFifthFailure_LocksTheAccountForThisAddressOnly_ForFiveMinutes()
    {
        for (var i = 0; i < 4; i++) Assert.Equal((true, 0), await FailAsync(Owner));
        Assert.Equal((true, 300), await FailAsync(Owner));

        Assert.Equal((false, 300), await FailAsync(Owner));
        Assert.Equal(0, RefusedFor("192.0.2.2"));
        Assert.Equal(0, RefusedFor(Owner, username: "bob"));
        _time.Advance(TimeSpan.FromSeconds(299));
        Assert.Equal(1, RefusedFor(Owner));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, RefusedFor(Owner));
    }

    [Fact]
    public async Task AfterALock_WhileTheFailuresStillCount_OneMoreLocksAgain()
    {
        for (var i = 0; i < 5; i++) await FailAsync(Owner);
        _time.Advance(TimeSpan.FromMinutes(5));

        // One at a time, or the end of every lock would let a whole new round through.
        using (var first = Begin(Owner))
        {
            Assert.NotNull(first);
            Assert.Equal(1, RefusedFor(Owner));
        }
        Assert.Equal((true, 300), await FailAsync(Owner));

        _time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal((true, 0), await FailAsync(Owner));
    }

    [Fact]
    public async Task FailuresFromManyAddresses_LockTheAccountForEveryoneElse_ForFifteenMinutes()
    {
        await FillAccountLimitAsync();

        Assert.Equal(900, RefusedFor("203.0.113.99"));
        Assert.Equal(0, RefusedFor("203.0.113.99", username: "bob"));
        _time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(0, RefusedFor("203.0.113.99"));
    }

    [Fact]
    public async Task LetterCaseOfTheUsername_DoesNotGiveMoreAttempts()
    {
        foreach (var name in new[] { "alice", "Alice", "ALICE", "aLICE" }) await FailAsync(Owner, username: name);

        Assert.Equal((true, 300), await FailAsync(Owner, username: "alicE"));
    }

    [Fact]
    public async Task ARightPassword_ForgetsTheFailuresFromThisAddress_ButNotThoseOfAllTogether()
    {
        for (var i = 0; i < 4; i++) await FailAsync(Owner);
        for (var i = 0; i < 10; i++) await FailAsync(Address(i));

        Begin(Owner)!.Succeed();

        // The first for this address, the fifteenth for the account.
        Assert.Equal((true, 900), await FailAsync(Owner));
    }

    [Fact]
    public async Task AnAttemptThatIsNeverJudged_DoesNotCount()
    {
        // As when the database goes away during the sign-in.
        for (var i = 0; i < 20; i++) Begin(Owner)!.Dispose();

        Assert.Equal(0, _service.CounterCount);
        Assert.Equal((true, 0), await FailAsync(Owner));
    }

    [Fact]
    public async Task AnAttempt_IsFinishedOnce()
    {
        var attempt = Begin(Owner)!;
        await attempt.FailAsync();
        attempt.Dispose();
        attempt.Succeed();
        Assert.Null(await attempt.FailAsync());

        for (var i = 0; i < 3; i++) Assert.Equal((true, 0), await FailAsync(Owner));
        Assert.Equal((true, 300), await FailAsync(Owner));
    }

    [Fact]
    public async Task ChangedLimits_CountAtOnce()
    {
        for (var i = 0; i < 3; i++) await FailAsync(Owner);
        _policy = _policy with { MaxFailedAttempts = 4, LockoutMinutes = 60, AccountLimitEnabled = false };

        Assert.Equal((true, 3600), await FailAsync(Owner));
        for (var i = 0; i < 30; i++) Assert.Equal((true, 0), await FailAsync(Address(i)));
    }

    // ---- Attempts at the same time -------------------------------------------------------------

    [Fact]
    public async Task AttemptsAtTheSameTime_CannotCheckMorePasswordsThanTheLimit()
    {
        var attempts = Enumerable.Range(0, 50).Select(_ => Begin(Owner)).ToList();
        Assert.Equal(5, attempts.Count(a => a != null));
        Assert.Equal(AccountLockoutService.InProgressWait.TotalSeconds, RefusedFor(Owner));

        foreach (var attempt in attempts.Where(a => a != null)) await attempt!.FailAsync();
        Assert.Equal(300, RefusedFor(Owner));
    }

    [Fact]
    public void AttemptsAtTheSameTimeFromManyAddresses_CannotCheckMorePasswordsThanTheLimit()
    {
        Assert.Equal(15, Enumerable.Range(0, 60).Count(i => Begin(Address(i)) != null));
    }

    [Fact]
    public async Task ManyThreads_NeitherLoseAFailureNorLetOneTooManyThrough()
    {
        var let = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                using var attempt = Begin(Address(t * 50 + i));
                if (attempt is null) continue;
                Interlocked.Increment(ref let);
                await attempt.FailAsync();
            }
        })));

        Assert.Equal(15, let);
        Assert.Equal(900, RefusedFor("203.0.113.99"));
    }

    [Fact]
    public async Task ARightPassword_DoesNotForgetAttemptsStillInProgress()
    {
        var guesses = Enumerable.Range(0, 4).Select(_ => Begin(Owner)!).ToList();
        Begin(Owner)!.Succeed();

        Assert.NotNull(Begin(Owner));
        Assert.Null(Begin(Owner));
        foreach (var guess in guesses) await guess.FailAsync();
    }

    // ---- Clients the account knows ---------------------------------------------------------------

    [Fact]
    public async Task KnownClients_GetIn_WhileStrangersKeepTheAccountLocked()
    {
        await FillAccountLimitAsync();

        Assert.Equal(0, RefusedFor(Owner, known: true));
        Assert.Equal(0, RefusedFor(Owner, device: Guid.NewGuid()));
        Assert.Equal(900, RefusedFor(Owner));
    }

    [Fact]
    public async Task FailuresOfKnownClients_DoNotLockTheAccountForOthers()
    {
        for (var i = 0; i < 40; i++) await FailAsync(Address(i), known: true);
        for (var i = 0; i < 40; i++) await FailAsync(Address(i + 100), device: Guid.NewGuid());

        Assert.Equal(0, RefusedFor("203.0.113.99"));
        await FillAccountLimitAsync(username: "bob");
    }

    [Fact]
    public async Task KnownClients_AreStillLimitedForEachAddress()
    {
        for (var i = 0; i < 5; i++) await FailAsync(Owner, known: true);
        for (var i = 0; i < 5; i++) await FailAsync("192.0.2.2", device: Guid.NewGuid());

        Assert.Equal(300, RefusedFor(Owner, known: true));
        Assert.Equal(300, RefusedFor(Owner, known: true, device: Guid.NewGuid()));
        Assert.Equal(300, RefusedFor("192.0.2.2", device: Guid.NewGuid()));
    }

    [Fact]
    public async Task AKnownBrowserThatFailsTooOften_CountsAsUnknown_ForAWhile()
    {
        var device = Guid.NewGuid();
        await FillAccountLimitAsync();

        // From a new address each time, as somebody with a stolen cookie would.
        for (var i = 0; i < 5; i++) Assert.Equal((true, 0), await FailAsync(Address(100 + i), device: device));

        Assert.Equal(900, RefusedFor(Address(110), device: device));
        Assert.Equal(0, RefusedFor(Address(110), device: Guid.NewGuid()));
        Assert.Equal(0, RefusedFor(Address(110), known: true, device: device));
        Assert.Equal(0, RefusedFor(Address(110), device: device, username: "bob"));

        _time.Advance(TimeSpan.FromMinutes(15));
        await FillAccountLimitAsync();
        Assert.Equal(0, RefusedFor(Address(110), device: device));
    }

    [Fact]
    public async Task OneBrowserAtTheSameTimeFromManyAddresses_IsTrustedOnlyUpToItsLimit()
    {
        var device = Guid.NewGuid();
        await FillAccountLimitAsync();

        Assert.Equal(5, Enumerable.Range(100, 40).Count(i => Begin(Address(i), device: device) != null));
    }

    // ---- Slowing down ------------------------------------------------------------------------------

    [Fact]
    public async Task SlowingDown_DoublesTheWaitWithEachFailure_UpToTheLongest()
    {
        _policy = _policy with { Mode = LockoutMode.Delay, MaxDelaySeconds = 60, WindowMinutes = 60, AccountLimitEnabled = false };
        for (var i = 0; i < 4; i++) Assert.Equal((true, 0), await FailAsync(Owner));

        foreach (var wait in new[] { 2, 4, 8, 16, 32, 60, 60, 60 })
        {
            Assert.Equal((true, wait), await FailAsync(Owner));
            // Too early: refused with the rest of the time, and not counted.
            _time.Advance(TimeSpan.FromSeconds(wait - 1));
            Assert.Equal((false, 1), await FailAsync(Owner));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Begin(Owner)!.Succeed();
        for (var i = 0; i < 4; i++) Assert.Equal((true, 0), await FailAsync(Owner));
        Assert.Equal((true, 2), await FailAsync(Owner));
    }

    [Fact]
    public async Task SlowingDown_StartsAgain_OnceTheFailuresNoLongerCount()
    {
        _policy = _policy with { Mode = LockoutMode.Delay, MaxFailedAttempts = 1 };
        Assert.Equal((true, 2), await FailAsync(Owner));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal((true, 4), await FailAsync(Owner));

        _time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal((true, 2), await FailAsync(Owner));
    }

    [Fact]
    public async Task SlowingDown_CountsAllAddressesTogether_AndLeavesKnownClientsAlone()
    {
        _policy = _policy with { Mode = LockoutMode.Delay };
        for (var i = 0; i < 14; i++) Assert.Equal((true, 0), await FailAsync(Address(i)));
        Assert.Equal((true, 2), await FailAsync(Address(14)));

        Assert.Equal(2, RefusedFor("203.0.113.99"));
        Assert.Equal(0, RefusedFor(Owner, known: true));
        Assert.Equal(0, RefusedFor(Owner, device: Guid.NewGuid()));
        _time.Advance(TimeSpan.FromSeconds(2));
        // One gets the free attempt, whoever is first.
        using var free = Begin("203.0.113.98");
        Assert.NotNull(free);
        Assert.Equal(1, RefusedFor("203.0.113.99"));
    }

    [Fact]
    public async Task SlowingDown_LetsNoMoreThroughAtTheSameTime()
    {
        _policy = _policy with { Mode = LockoutMode.Delay };

        Assert.Equal(5, Enumerable.Range(0, 30).Count(_ => Begin(Owner) != null));
        Assert.Equal(15, Enumerable.Range(0, 60).Count(i => Begin(Address(i), username: "bob") != null));

        for (var i = 0; i < 5; i++) await FailAsync("192.0.2.9", username: "carol");
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, Enumerable.Range(0, 30).Count(_ => Begin("192.0.2.9", username: "carol") != null));
    }

    [Fact]
    public async Task SlowingDownForLong_KeepsTheLongestWait()
    {
        _policy = _policy with { Mode = LockoutMode.Delay, MaxFailedAttempts = 1, DelaySeconds = 1, MaxDelaySeconds = 1, WindowMinutes = 1440 };

        for (var i = 0; i < 200; i++)
        {
            Assert.Equal((true, 1), await FailAsync(Owner, known: true));
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    // ---- Unlocking -------------------------------------------------------------------------------------

    [Fact]
    public async Task UnlockingForOneAddress_LeavesTheOthersLocked()
    {
        for (var i = 0; i < 5; i++) await FailAsync(Owner);
        for (var i = 0; i < 5; i++) await FailAsync("192.0.2.2");
        for (var i = 0; i < 5; i++) await FailAsync(Address(i));
        Assert.Equal(900, RefusedFor("203.0.113.99"));

        _service.Unlock("Alice", Owner);

        Assert.Equal(0, RefusedFor(Owner));
        Assert.Equal(0, RefusedFor("203.0.113.99"));
        Assert.Equal(300, RefusedFor("192.0.2.2"));
    }

    [Fact]
    public async Task UnlockingEverywhere_LiftsEveryLockOfTheName_AndOfNoOther()
    {
        var device = Guid.NewGuid();
        for (var i = 0; i < 5; i++) await FailAsync(Owner, device: device);
        for (var i = 0; i < 5; i++) await FailAsync("192.0.2.2");
        await FillAccountLimitAsync(username: "bob");
        for (var i = 0; i < 10; i++) await FailAsync(Address(i));

        _service.UnlockEverywhere("ALICE");

        Assert.Equal(0, RefusedFor(Owner));
        Assert.Equal(0, RefusedFor("192.0.2.2"));
        Assert.Equal(900, RefusedFor("192.0.2.2", username: "bob"));
        // The browser is trusted again.
        await FillAccountLimitAsync();
        Assert.Equal(0, RefusedFor("192.0.2.7", device: device));
    }

    // ---- Memory ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task WhatNoLongerCounts_IsForgotten()
    {
        for (var i = 0; i < 100; i++) await FailAsync(Address(i), username: $"made_up_{i}");
        Assert.Equal(200, _service.CounterCount);

        _time.Advance(TimeSpan.FromMinutes(15));
        Begin(Owner)!.Dispose();

        Assert.Equal(0, _service.CounterCount);
    }

    [Fact]
    public async Task AFloodOfNames_NeitherFillsTheMemory_NorLiftsALock()
    {
        var service = NewService(maxCounters: 100);
        for (var i = 0; i < 5; i++) await FailAsync(Owner, service: service);
        await FillAccountLimitAsync(service, "bob");

        for (var i = 0; i < 1000; i++)
        {
            Assert.True((await FailAsync(Address(i % 400), username: $"made_up_{i}", service: service)).Checked);
            Assert.InRange(service.CounterCount, 1, 100);
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        Assert.InRange(RefusedFor(Owner, service: service), 290, 300);
        Assert.InRange(RefusedFor("203.0.113.99", username: "bob", service: service), 890, 900);
    }

    [Fact]
    public async Task AFloodOfNames_DropsTheOnesIdleLongestFirst()
    {
        var service = NewService(maxCounters: 100);
        for (var i = 0; i < 300; i++)
        {
            await FailAsync(Address(i), username: $"made_up_{i}", service: service);
            // Somebody keeps guessing here all the while, and does not get rid of what was counted.
            if (i % 100 == 50) await FailAsync(Owner, service: service);
            if (i % 20 == 0) Begin(Owner, service: service)?.Dispose();
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        await FailAsync(Owner, service: service);
        Assert.Equal((true, 300), await FailAsync(Owner, service: service));
    }

    [Fact]
    public async Task WhenEverythingIsFullOfLocks_StrangersWait_AndKnownClientsDoNot()
    {
        var service = NewService(maxCounters: 40);
        _policy = _policy with { AccountMaxFailedAttempts = 1, MaxFailedAttempts = 1 };
        for (var i = 0; i < 20; i++) await FailAsync(Address(i), username: $"locked_{i}", service: service);
        Assert.Equal(40, service.CounterCount);

        // Until the first lock ends, and the same whether or not there is such an account.
        Assert.Equal(300, RefusedFor(Owner, service: service));
        Assert.Equal(300, RefusedFor(Owner, username: "nobody", service: service));
        Assert.Equal((true, 300), await FailAsync(Owner, known: true, service: service));
        Assert.Equal((true, 300), await FailAsync("192.0.2.2", device: Guid.NewGuid(), service: service));

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, RefusedFor("192.0.2.3", service: service));
    }
}
