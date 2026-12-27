using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Counts failed sign-ins in memory; a restart forgets them.
/// </summary>
/// <remarks>
/// <para>There are up to three counters for an attempt: one for the username and the address, one for
/// the username alone, and one for the browser when the account knows it. In each, the failures of the
/// window and the attempts in progress together never exceed the limit. Once the failures reach it,
/// further attempts are refused for a fixed time, or in <see cref="LockoutMode.Delay"/> for one that
/// doubles with each failure. When that time is over while the failures still count, attempts get
/// through one by one, and the next failure starts it again.</para>
/// <para>Anyone can make up usernames, so the number of counters is limited. When there is no room for a
/// new one, those go first that have been idle longest without a lock. A lock is never dropped for
/// room. Should everything be full of locks, clients nobody knows have to wait until one ends.
/// Getting there takes tens of thousands of wrong passwords within the time a lock lasts.</para>
/// </remarks>
public sealed class AccountLockoutService : IAccountLockoutService
{
    /// <summary>The most counters kept, some 25 MB of them.</summary>
    public const int MaxCounters = 50_000;

    /// <summary>What a client is told to wait when it is refused only because other attempts have not finished yet.</summary>
    public static readonly TimeSpan InProgressWait = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    // Failures kept beyond the limit. The wait doubles with each, so by then it is the longest there can be.
    private const int FailuresBeyondLimit = 32;

    private enum Scope { Address, Account, Device }

    /// <summary>What a counter counts; <paramref name="Id"/> is the address or the browser.</summary>
    private readonly record struct CounterKey(Scope Scope, string Username, string Id);

    private sealed class Counter
    {
        /// <summary>When the failures were, oldest first.</summary>
        public readonly List<DateTimeOffset> Failures = new();

        /// <summary>Attempts whose password is being checked.</summary>
        public int InProgress;

        public DateTimeOffset? BlockedUntil;

        /// <summary>Whether attempts are slowed down already, so that only the beginning is recorded.</summary>
        public bool SlowedDown;

        public DateTimeOffset LastUsed;

        public bool IsEmpty => Failures.Count == 0 && InProgress == 0 && BlockedUntil is null;

        public void Forgive()
        {
            Failures.Clear();
            BlockedUntil = null;
            SlowedDown = false;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<CounterKey, Counter> _counters = new();
    private readonly int _maxCounters;
    private readonly IPanelSettings _settings;
    private readonly TimeProvider _time;

    // Made with the instance, which the application's own container creates, so security events go
    // to that application's database.
    private readonly ILoggerService _logger = HedgehogLogger.ForContext(typeof(AccountLockoutService));

    private DateTimeOffset _nextSweep;

    /// <param name="settings">Has the limits, which may change at any time.</param>
    /// <param name="time">The clock.</param>
    /// <param name="maxCounters">Fewer counters than usual, for tests, which cannot fill them all.</param>
    public AccountLockoutService(IPanelSettings settings, TimeProvider time, int maxCounters = MaxCounters)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _maxCounters = maxCounters;
    }

    /// <summary>How many counters there are now.</summary>
    public int CounterCount
    {
        get { lock (_lock) return _counters.Count; }
    }

    public ISignInAttempt? TryBegin(string username, string client, bool knownAddress, Guid? device, out TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(client);

        var name = Normalize(username);
        var policy = _settings.Lockout;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (now >= _nextSweep) Sweep(now, policy);

            var keys = new List<CounterKey>(3) { new(Scope.Address, name, client) };
            var known = knownAddress;
            if (device is { } id)
            {
                // After too many failures the browser is one like any other for a while.
                var key = new CounterKey(Scope.Device, name, id.ToString("N"));
                if (WaitFor(key, now, policy) == TimeSpan.Zero)
                {
                    keys.Add(key);
                    known = true;
                }
            }
            if (!known && policy.AccountLimitEnabled) keys.Add(new CounterKey(Scope.Account, name, string.Empty));

            wait = keys.Max(key => WaitFor(key, now, policy));
            if (wait == TimeSpan.Zero && !MakeRoom(keys, now, policy) && !known) wait = UntilFirstBlockEnds(now);
            if (wait > TimeSpan.Zero) return null;

            foreach (var key in keys)
            {
                if (!_counters.TryGetValue(key, out var counter)) _counters[key] = counter = new Counter();
                counter.InProgress++;
                counter.LastUsed = now;
            }
            return new Attempt(this, username, client, keys);
        }
    }

    public void Unlock(string username, string client)
    {
        var name = Normalize(username);
        lock (_lock)
        {
            Forgive(new CounterKey(Scope.Address, name, client));
            Forgive(new CounterKey(Scope.Account, name, string.Empty));
        }
        _logger.Information("Manually unlocked account {Username} from {IP} by admin.", username, client);
    }

    public void UnlockEverywhere(string username)
    {
        var name = Normalize(username);
        lock (_lock)
        {
            foreach (var key in _counters.Keys.Where(k => k.Username == name).ToList()) Forgive(key);
        }
        _logger.Information("Manually unlocked account {Username} for every address and browser by admin.", username);
    }

    private static string Normalize(string username) => username.ToLowerInvariant();

    private static int LimitOf(Scope scope, LockoutConfig policy) => scope switch
    {
        Scope.Address => policy.MaxFailedAttempts,
        Scope.Account => policy.AccountMaxFailedAttempts,
        _ => policy.DeviceMaxFailedAttempts
    };

    /// <summary>Whether the wait grows. A known browser is not made to wait in either mode: it counts as unknown instead.</summary>
    private static bool SlowsDown(Scope scope, LockoutConfig policy) => policy.Mode == LockoutMode.Delay && scope != Scope.Device;

    /// <summary>For how long attempts are refused after the last of <paramref name="failures"/>, which have reached the limit.</summary>
    private static TimeSpan BlockFor(Scope scope, int failures, LockoutConfig policy)
    {
        if (!SlowsDown(scope, policy))
        {
            return TimeSpan.FromMinutes(scope switch
            {
                Scope.Address => policy.LockoutMinutes,
                Scope.Account => policy.AccountLockoutMinutes,
                _ => policy.DeviceLockoutMinutes
            });
        }

        var doublings = Math.Min(failures - LimitOf(scope, policy), FailuresBeyondLimit);
        return TimeSpan.FromSeconds(Math.Min(policy.MaxDelaySeconds, policy.DelaySeconds * Math.Pow(2, doublings)));
    }

    /// <summary>How long attempts are refused by this counter; zero when it lets one through.</summary>
    private TimeSpan WaitFor(CounterKey key, DateTimeOffset now, LockoutConfig policy)
    {
        if (!_counters.TryGetValue(key, out var counter)) return TimeSpan.Zero;
        Refresh(key.Scope, counter, now, policy);
        if (counter.BlockedUntil is { } until) return until - now;

        var free = Math.Max(1, LimitOf(key.Scope, policy) - counter.Failures.Count);
        return counter.InProgress < free ? TimeSpan.Zero : InProgressWait;
    }

    /// <summary>Drops what no longer counts.</summary>
    private static void Refresh(Scope scope, Counter counter, DateTimeOffset now, LockoutConfig policy)
    {
        counter.Failures.RemoveAll(at => at <= now - TimeSpan.FromMinutes(policy.WindowMinutes));
        if (counter.BlockedUntil <= now) counter.BlockedUntil = null;
        if (counter.Failures.Count < LimitOf(scope, policy)) counter.SlowedDown = false;
    }

    /// <summary>Whether there is room for the counters of <paramref name="keys"/>, after dropping others if need be.</summary>
    private bool MakeRoom(List<CounterKey> keys, DateTimeOffset now, LockoutConfig policy)
    {
        var limit = _maxCounters - keys.Count(key => !_counters.ContainsKey(key));
        if (_counters.Count <= limit) return true;

        Sweep(now, policy);
        if (_counters.Count <= limit) return true;

        // A few more than needed, so that this is not done again for every attempt of a flood.
        var idle = _counters
            .Where(c => c.Value.BlockedUntil is null && c.Value.InProgress == 0 && !keys.Contains(c.Key))
            .OrderBy(c => c.Value.LastUsed)
            .Select(c => c.Key)
            .Take(_counters.Count - limit + _maxCounters / 16)
            .ToList();
        foreach (var key in idle) _counters.Remove(key);
        if (_counters.Count <= limit) return true;

        _logger.Warning("There are {Count} locks after failed sign-ins and no room for more. Clients their account does not know have to wait.", _counters.Count);
        return false;
    }

    private TimeSpan UntilFirstBlockEnds(DateTimeOffset now)
    {
        var first = _counters.Values.Min(c => c.BlockedUntil) ?? now;
        return first - now > InProgressWait ? first - now : InProgressWait;
    }

    private void Sweep(DateTimeOffset now, LockoutConfig policy)
    {
        foreach (var (key, counter) in _counters.ToList())
        {
            Refresh(key.Scope, counter, now, policy);
            if (counter.IsEmpty) _counters.Remove(key);
        }
        _nextSweep = now + SweepInterval;
    }

    private void Forgive(CounterKey key)
    {
        if (!_counters.TryGetValue(key, out var counter)) return;
        counter.Forgive();
        if (counter.IsEmpty) _counters.Remove(key);
    }

    /// <summary>Ends an attempt that did not fail.</summary>
    private void TakeBack(IReadOnlyList<CounterKey> keys, bool succeeded)
    {
        lock (_lock)
        {
            foreach (var key in keys)
            {
                // Always there: a counter with an attempt in progress is never dropped.
                var counter = _counters[key];
                counter.InProgress--;
                if (succeeded && key.Scope == Scope.Address) counter.Forgive();
                if (counter.IsEmpty) _counters.Remove(key);
            }
        }
    }

    private async Task<TimeSpan?> FailAsync(string username, string client, IReadOnlyList<CounterKey> keys)
    {
        var policy = _settings.Lockout;
        var counts = new List<(CounterKey Key, int Failures, DateTimeOffset? BlockedUntil, bool Begins)>(keys.Count);
        TimeSpan wait;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var key in keys)
            {
                var counter = _counters[key];
                Refresh(key.Scope, counter, now, policy);
                counter.InProgress--;
                counter.Failures.Add(now);
                counter.LastUsed = now;

                var limit = LimitOf(key.Scope, policy);
                if (counter.Failures.Count > limit + FailuresBeyondLimit) counter.Failures.RemoveAt(0);
                var slowsDown = SlowsDown(key.Scope, policy);

                var begins = false;
                if (counter.Failures.Count >= limit)
                {
                    begins = counter.BlockedUntil is null && !(slowsDown && counter.SlowedDown);
                    counter.SlowedDown = slowsDown;
                    var until = now + BlockFor(key.Scope, counter.Failures.Count, policy);
                    if (counter.BlockedUntil is not { } already || until > already) counter.BlockedUntil = until;
                }
                counts.Add((key, counter.Failures.Count, counter.BlockedUntil, begins));
            }
            wait = keys.Where(key => key.Scope != Scope.Device)
                .Max(key => _counters[key].BlockedUntil is { } until ? until - now : TimeSpan.Zero);
        }

        foreach (var (key, failures, blockedUntil, begins) in counts)
        {
            var scope = key.Scope switch { Scope.Address => "per-IP", Scope.Account => "account-global", _ => "device" };
            _logger.Warning("Failed login attempt for {Username} from {IP} ({Scope}). Count (last {Window} minutes): {Count}.",
                username, client, scope, policy.WindowMinutes, failures);
            if (!begins) continue;

            var slowedDown = SlowsDown(key.Scope, policy);
            _logger.Warning("Account {Username} {What} after {Count} failed attempts ({Scope}), at first until {Until}.",
                username, slowedDown ? "slowed down" : "locked", failures, scope, blockedUntil!);
            await _logger.LogSecurityEventAsync(new SecurityEvent(
                "Security.AccountLockout",
                null,
                null,
                client,
                null,
                true,
                new
                {
                    username, threshold = LimitOf(key.Scope, policy), scope,
                    signal = slowedDown ? "Slowed down after too many failed attempts" : "Too many failed attempts"
                }
            ));
        }
        return wait > TimeSpan.Zero ? wait : null;
    }

    private sealed class Attempt(AccountLockoutService owner, string username, string client, IReadOnlyList<CounterKey> keys) : ISignInAttempt
    {
        private bool _finished;

        public void Succeed()
        {
            if (Finish()) owner.TakeBack(keys, succeeded: true);
        }

        public async Task<TimeSpan?> FailAsync() => Finish() ? await owner.FailAsync(username, client, keys) : null;

        public void Dispose()
        {
            if (Finish()) owner.TakeBack(keys, succeeded: false);
        }

        // One request has the attempt, so nothing else can finish it at the same time.
        private bool Finish()
        {
            if (_finished) return false;
            return _finished = true;
        }
    }
}
