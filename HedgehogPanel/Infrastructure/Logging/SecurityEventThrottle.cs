using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;

namespace HedgehogPanel.Infrastructure.Logging;

/// <summary>
/// Keeps events that a client can cause with every request, such as refused requests, from
/// flooding the audit log and the database. Within each window the first event of a kind from
/// one client is recorded and the rest are only counted, up to a cap for all clients together.
/// At the end of the window one summary per kind says how many were left out and from how many
/// addresses, so a flood still shows in the log. Memory stays bounded: only recorded events
/// leave a key behind, and the count of addresses stops growing at a limit.
/// </summary>
public sealed class SecurityEventThrottle
{
    /// <summary>How long a window lasts; the background flush starts a new one this often.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>The most events this throttle lets through in one window, for all clients together.</summary>
    public const int MaxRecordedPerWindow = 100;

    /// <summary>Addresses counted per kind in a window; more are not counted one by one.</summary>
    public const int MaxCountedAddresses = 1_000;

    /// <summary>The event that reports what was left out.</summary>
    public const string SummaryEventType = "Security.EventsSuppressed";

    private readonly object _lock = new();
    private readonly HashSet<(string Type, string Address, string Subject)> _recorded = new();
    private readonly Dictionary<string, Suppressed> _suppressed = new(StringComparer.Ordinal);

    // Made with the instance, which the application's own container creates, so the summaries
    // go to that application's database.
    private readonly ILoggerService _logger = HedgehogLogger.ForContext(typeof(SecurityEventThrottle));

    // Clients are told apart as the request limits tell them apart.
    private readonly RateLimitConfig _clients;

    public SecurityEventThrottle(HedgehogConfig? config = null)
    {
        _clients = config?.Security.RateLimit ?? new RateLimitConfig();
    }

    /// <summary>
    /// Whether <paramref name="securityEvent"/> should be recorded. <paramref name="subject"/>
    /// tells apart events of one kind from one address that are worth a record each, such as
    /// different users; it must come from something the client cannot choose freely.
    /// </summary>
    public bool ShouldRecord(SecurityEvent securityEvent, string subject = "")
    {
        ArgumentNullException.ThrowIfNull(securityEvent);
        var key = (securityEvent.EventType, ClientNetwork.KeyOf(securityEvent.IpAddress, _clients), subject);

        lock (_lock)
        {
            if (_recorded.Contains(key))
            {
                Count(securityEvent);
                return false;
            }

            if (_recorded.Count >= MaxRecordedPerWindow)
            {
                Count(securityEvent);
                return false;
            }

            _recorded.Add(key);
            return true;
        }
    }

    /// <summary>Records <paramref name="securityEvent"/> unless the throttle leaves it out.</summary>
    public Task LogAsync(SecurityEvent securityEvent, string subject = "") =>
        ShouldRecord(securityEvent, subject) ? _logger.LogSecurityEventAsync(securityEvent) : Task.CompletedTask;

    /// <summary>
    /// Ends the window: returns one summary per kind of event that was left out, and starts the
    /// next window with nothing recorded or counted.
    /// </summary>
    public IReadOnlyList<SecurityEvent> Roll()
    {
        lock (_lock)
        {
            var summaries = new List<SecurityEvent>(_suppressed.Count);
            foreach (var (type, suppressed) in _suppressed)
            {
                var addresses = suppressed.Addresses.Count;
                summaries.Add(new SecurityEvent(
                    SummaryEventType,
                    null,
                    null,
                    addresses == 1 ? First(suppressed.Addresses) : "various",
                    null,
                    false,
                    new
                    {
                        type,
                        count = suppressed.Count,
                        addresses = suppressed.AddressesOverflowed ? $"{MaxCountedAddresses}+" : addresses.ToString(),
                        windowSeconds = (int)Window.TotalSeconds
                    }));
            }

            _recorded.Clear();
            _suppressed.Clear();
            return summaries;
        }
    }

    /// <summary>Ends the window and records its summaries.</summary>
    public async Task FlushAsync()
    {
        foreach (var summary in Roll())
            await _logger.LogSecurityEventAsync(summary);
    }

    private void Count(SecurityEvent securityEvent)
    {
        if (!_suppressed.TryGetValue(securityEvent.EventType, out var suppressed))
        {
            suppressed = new Suppressed();
            _suppressed[securityEvent.EventType] = suppressed;
        }

        suppressed.Count++;
        if (suppressed.Addresses.Count < MaxCountedAddresses)
            suppressed.Addresses.Add(securityEvent.IpAddress);
        else if (!suppressed.Addresses.Contains(securityEvent.IpAddress))
            suppressed.AddressesOverflowed = true;
    }

    private static string First(HashSet<string> set)
    {
        foreach (var item in set) return item;
        return "unknown";
    }

    private sealed class Suppressed
    {
        public long Count;
        public readonly HashSet<string> Addresses = new(StringComparer.Ordinal);
        public bool AddressesOverflowed;
    }
}
