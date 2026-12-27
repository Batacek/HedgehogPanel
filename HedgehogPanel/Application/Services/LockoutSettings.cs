using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using HedgehogPanel.Infrastructure.Configuration;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// One value of <see cref="LockoutConfig"/>: what it is called, what it may be, and how to read
/// and replace it.
/// </summary>
/// <param name="Name">Its name in the API and in the audit log; with a capital letter, the one in the configuration.</param>
/// <param name="Key">Its key among the settings stored by the panel.</param>
/// <param name="Label">What messages call it.</param>
/// <param name="Get">Reads the value: a whole number, true or false, or a <see cref="LockoutMode"/>.</param>
/// <param name="With">A copy of the configuration with another value.</param>
/// <param name="Min">The lowest number; for numbers only.</param>
/// <param name="Max">The highest number; for numbers only.</param>
public sealed record LockoutSetting(
    string Name, string Key, string Label, Func<LockoutConfig, object> Get, Func<LockoutConfig, object, LockoutConfig> With, int Min = 0, int Max = 0)
{
    public bool IsNumber => Max > 0;

    /// <summary>The value as text, the way it is stored.</summary>
    public string Format(LockoutConfig config) =>
        Convert.ToString(Get(config), CultureInfo.InvariantCulture)!.ToLowerInvariant();

    /// <summary>The value written as <paramref name="text"/>, or null when it is none. Its bounds are not checked.</summary>
    public object? Parse(string text) => Get(new LockoutConfig()) switch
    {
        int => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null,
        bool => text == "true" ? true : text == "false" ? false : null,
        _ => text == "lock" ? LockoutMode.Lock : text == "delay" ? LockoutMode.Delay : null
    };

    /// <summary>The value given as JSON, or null when it is none, such as a number written as text.</summary>
    public object? Parse(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Number when IsNumber => Parse(json.GetRawText()),
        JsonValueKind.True or JsonValueKind.False when Get(new LockoutConfig()) is bool => json.GetBoolean(),
        JsonValueKind.String when Get(new LockoutConfig()) is LockoutMode => Parse(json.GetString()!),
        _ => null
    };

    /// <summary>Why the value cannot be used, or null when it can.</summary>
    public string? Check(LockoutConfig config) => Get(config) switch
    {
        int number when number < Min || number > Max => $"must be from {Min} to {Max}.",
        LockoutMode mode when !Enum.IsDefined(mode) => "must be lock or delay.",
        _ => null
    };
}

/// <summary>The settings for failed sign-ins that administrators can change in the panel.</summary>
public static class LockoutSettings
{
    private const int DayInMinutes = 24 * 60;

    public static readonly IReadOnlyList<LockoutSetting> All =
    [
        new("mode", "lockout.mode", "The mode",
            c => c.Mode, (c, v) => c with { Mode = (LockoutMode)v }),
        new("windowMinutes", "lockout.window_minutes", "The minutes a failed sign-in counts",
            c => c.WindowMinutes, (c, v) => c with { WindowMinutes = (int)v }, 1, DayInMinutes),
        new("maxFailedAttempts", "lockout.max_failed_attempts", "The failed attempts allowed from one address",
            c => c.MaxFailedAttempts, (c, v) => c with { MaxFailedAttempts = (int)v }, 1, 100),
        new("lockoutMinutes", "lockout.minutes", "The minutes an account is locked for one address",
            c => c.LockoutMinutes, (c, v) => c with { LockoutMinutes = (int)v }, 1, DayInMinutes),
        new("accountLimitEnabled", "lockout.account_limit_enabled", "The limit for all addresses",
            c => c.AccountLimitEnabled, (c, v) => c with { AccountLimitEnabled = (bool)v }),
        new("accountMaxFailedAttempts", "lockout.account_max_failed_attempts", "The failed attempts allowed from all addresses",
            c => c.AccountMaxFailedAttempts, (c, v) => c with { AccountMaxFailedAttempts = (int)v }, 1, 1000),
        new("accountLockoutMinutes", "lockout.account_minutes", "The minutes an account is locked for all addresses",
            c => c.AccountLockoutMinutes, (c, v) => c with { AccountLockoutMinutes = (int)v }, 1, DayInMinutes),
        new("delaySeconds", "lockout.delay_seconds", "The first wait in seconds",
            c => c.DelaySeconds, (c, v) => c with { DelaySeconds = (int)v }, 1, 3600),
        new("maxDelaySeconds", "lockout.max_delay_seconds", "The longest wait in seconds",
            c => c.MaxDelaySeconds, (c, v) => c with { MaxDelaySeconds = (int)v }, 1, DayInMinutes * 60),
        new("trustKnownAddresses", "lockout.trust_known_addresses", "Leaving known addresses alone",
            c => c.TrustKnownAddresses, (c, v) => c with { TrustKnownAddresses = (bool)v }),
        new("knownAddressDays", "lockout.known_address_days", "The days an address stays known",
            c => c.KnownAddressDays, (c, v) => c with { KnownAddressDays = (int)v }, 1, 365),
        new("trustDevices", "lockout.trust_devices", "Leaving known browsers alone",
            c => c.TrustDevices, (c, v) => c with { TrustDevices = (bool)v }),
        new("deviceDays", "lockout.device_days", "The days a browser stays known",
            c => c.DeviceDays, (c, v) => c with { DeviceDays = (int)v }, 1, 365),
        new("deviceMaxFailedAttempts", "lockout.device_max_failed_attempts", "The failed attempts allowed from a known browser",
            c => c.DeviceMaxFailedAttempts, (c, v) => c with { DeviceMaxFailedAttempts = (int)v }, 1, 100),
        new("deviceLockoutMinutes", "lockout.device_minutes", "The minutes a known browser counts as unknown",
            c => c.DeviceLockoutMinutes, (c, v) => c with { DeviceLockoutMinutes = (int)v }, 1, DayInMinutes)
    ];

    /// <summary>The setting called <paramref name="name"/> in the API, or null.</summary>
    public static LockoutSetting? Find(string name) =>
        All.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why <paramref name="config"/> cannot be used, or null when it can.</summary>
    public static string? Check(LockoutConfig config)
    {
        foreach (var setting in All)
        {
            if (setting.Check(config) is { } problem) return $"{setting.Label} {problem}";
        }

        return CheckDelays(config) is { } delays ? $"The longest wait {delays}" : null;
    }

    /// <summary>Stops the panel when what is configured cannot be used, instead of running with something else.</summary>
    public static void Validate(LockoutConfig config)
    {
        foreach (var setting in All)
        {
            if (setting.Check(config) is { } problem)
                throw new InvalidOperationException($"Security.Lockout.{char.ToUpperInvariant(setting.Name[0])}{setting.Name[1..]} is {setting.Get(config)}; it {problem}");
        }

        if (CheckDelays(config) is { } delays)
            throw new InvalidOperationException($"Security.Lockout.MaxDelaySeconds is {config.MaxDelaySeconds}; it {delays}");
    }

    private static string? CheckDelays(LockoutConfig config) =>
        config.MaxDelaySeconds < config.DelaySeconds ? $"must not be shorter than the first one ({config.DelaySeconds} seconds)." : null;
}
