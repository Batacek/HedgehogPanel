using System;
using System.Collections.Generic;
using System.Linq;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Limits how often the current password can be guessed when a user changes their password or their
/// two-factor authentication, so someone with a session that is not theirs cannot find the password out. Guesses count for the
/// account, from whatever address they come, and apart from failed sign-ins: the owner can still
/// sign in. One session may use up only a part of what the account has, so the owner can still
/// change the password from a session of their own while somebody guesses in another.
/// </summary>
public sealed class PasswordChangeLimiter
{
    /// <summary>Wrong guesses one session has in <see cref="Window"/>.</summary>
    public const int MaxPerSession = 5;

    /// <summary>Wrong guesses all sessions of an account have together, as many as signing in allows.</summary>
    public const int MaxPerAccount = 15;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly object _lock = new();

    // At most one short list per account; only somebody signed in to an account gets here.
    private readonly Dictionary<Guid, List<Attempt>> _attempts = new();
    private readonly TimeProvider _time;

    public PasswordChangeLimiter(TimeProvider time)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>One try at the current password.</summary>
    public sealed record Attempt(Guid AccountId, Guid SessionId, DateTimeOffset At);

    /// <summary>
    /// Asks for a try. It counts from now on, before the password is checked, so tries sent all at
    /// once cannot get past the limit; one that was not a wrong guess is taken back with <see cref="Forget"/>.
    /// </summary>
    /// <returns>The try, or null when there is none left until <paramref name="retryAfter"/> has passed.</returns>
    public Attempt? TryBegin(Guid accountId, Guid sessionId, out TimeSpan retryAfter)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (!_attempts.TryGetValue(accountId, out var attempts))
                _attempts[accountId] = attempts = new List<Attempt>();
            attempts.RemoveAll(a => a.At <= now - Window);

            // Kept in order, so the first one makes room first.
            var session = attempts.Where(a => a.SessionId == sessionId).ToList();
            var sessionWait = session.Count >= MaxPerSession ? session[0].At + Window - now : TimeSpan.Zero;
            var accountWait = attempts.Count >= MaxPerAccount ? attempts[0].At + Window - now : TimeSpan.Zero;
            retryAfter = sessionWait > accountWait ? sessionWait : accountWait;
            if (retryAfter > TimeSpan.Zero) return null;

            var attempt = new Attempt(accountId, sessionId, now);
            attempts.Add(attempt);
            return attempt;
        }
    }

    /// <summary>Takes back a try that was not a wrong guess.</summary>
    public void Forget(Attempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        lock (_lock)
        {
            if (!_attempts.TryGetValue(attempt.AccountId, out var attempts)) return;
            // The very same one: another try of the session at the same moment is equal to it.
            var index = attempts.FindIndex(a => ReferenceEquals(a, attempt));
            if (index >= 0) attempts.RemoveAt(index);
            if (attempts.Count == 0) _attempts.Remove(attempt.AccountId);
        }
    }

    /// <summary>Forgets every try for an account whose password was changed: the guesses were at the old one.</summary>
    public void Reset(Guid accountId)
    {
        lock (_lock) _attempts.Remove(accountId);
    }
}
