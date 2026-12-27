using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

/// <summary>Settings administrators change in the panel. Reading them never waits for the database.</summary>
public interface IPanelSettings
{
    /// <summary>How many days security events stay in the audit log; 0 keeps them for good.</summary>
    int AuditRetentionDays { get; }

    /// <summary>Checks and stores a new retention. Throws <see cref="ValidationException"/> for a value out of range.</summary>
    Task SetAuditRetentionDaysAsync(int days, Guid? updatedBy);

    /// <summary>How long a session lasts from sign-in, whatever happens in between.</summary>
    int SessionLifetimeHours { get; }

    /// <summary>Whether users may stay signed in after the browser closes, unless denied one by one or by group.</summary>
    bool StaySignedInAllowed { get; }

    /// <summary>After how many minutes without a request a session ends, unless it stays signed in; 0 means never.</summary>
    int IdleTimeoutMinutes { get; }

    /// <summary>
    /// Checks and stores the session settings. The idle timeout stays as it is when
    /// <paramref name="idleTimeoutMinutes"/> is null. Throws <see cref="ValidationException"/>,
    /// and changes nothing, for a value out of range.
    /// </summary>
    Task SetSessionSettingsAsync(int lifetimeHours, bool staySignedInAllowed, Guid? updatedBy, int? idleTimeoutMinutes = null);

    /// <summary>The shortest password that can be set: the one set in the panel, otherwise the configured one.</summary>
    int PasswordMinLength { get; }

    /// <summary>The minimum from the configuration, which counts while none is set in the panel.</summary>
    int DefaultPasswordMinLength { get; }

    /// <summary>Whether an administrator set a minimum in the panel.</summary>
    bool PasswordMinLengthIsSet { get; }

    /// <summary>
    /// Checks and stores a new minimum, or goes back to the configured one when
    /// <paramref name="length"/> is null. Throws <see cref="ValidationException"/> for a value out of range.
    /// </summary>
    Task SetPasswordMinLengthAsync(int? length, Guid? updatedBy);

    /// <summary>Whether administrators have their rights only with two-factor authentication, see <see cref="AdministratorRights"/>.</summary>
    bool TwoFactorRequiredForAdmins { get; }

    Task SetTwoFactorRequiredForAdminsAsync(bool required, Guid? updatedBy);

    /// <summary>What happens after failed sign-ins: each value as set in the panel, otherwise as configured.</summary>
    LockoutConfig Lockout { get; }

    /// <summary>What the configuration says, which counts for every value that is not set in the panel.</summary>
    LockoutConfig DefaultLockout { get; }

    /// <summary>Whether an administrator set any of these values in the panel.</summary>
    bool LockoutIsSet { get; }

    /// <summary>
    /// Checks and stores the given values; the others stay as they are. Throws
    /// <see cref="ValidationException"/>, and changes nothing, when they cannot be used together.
    /// </summary>
    Task SetLockoutAsync(IReadOnlyDictionary<LockoutSetting, object> values, Guid? updatedBy);

    /// <summary>Goes back to the configured value for everything about failed sign-ins.</summary>
    Task ResetLockoutAsync();
}

/// <summary>
/// Keeps the settings in memory, loaded from the database before the panel serves requests and
/// read again every minute, so a change made elsewhere arrives without a restart. A stored
/// value that is no longer acceptable is ignored in favour of the default, with a warning.
/// </summary>
public sealed class PanelSettings : BackgroundService, IPanelSettings
{
    public const string AuditRetentionKey = "audit.retention_days";
    public const int DefaultAuditRetentionDays = 365;

    /// <summary>
    /// The shortest retention. An administrator's account in the wrong hands could otherwise
    /// erase the traces of what it did by shortening the retention.
    /// </summary>
    public const int MinAuditRetentionDays = 30;

    public const int MaxAuditRetentionDays = 3650;

    public const string SessionLifetimeKey = "sessions.lifetime_hours";
    public const string StaySignedInAllowedKey = "sessions.stay_signed_in_allowed";
    public const int DefaultSessionLifetimeHours = 7 * 24;
    public const int MinSessionLifetimeHours = 1;

    /// <summary>The longest a session may last: 90 days.</summary>
    public const int MaxSessionLifetimeHours = 90 * 24;

    public const bool DefaultStaySignedInAllowed = true;

    public const string IdleTimeoutKey = "sessions.idle_timeout_minutes";
    public const int DefaultIdleTimeoutMinutes = 0;

    /// <summary>
    /// The shortest idle timeout. When a session was last used is known to a minute only, and
    /// reading a page sends no requests, so less would end sessions people are still using.
    /// </summary>
    public const int MinIdleTimeoutMinutes = 5;

    /// <summary>The longest idle timeout: a day. Beyond that, the lifetime is the setting to use.</summary>
    public const int MaxIdleTimeoutMinutes = 24 * 60;

    public const string PasswordMinLengthKey = "passwords.min_length";
    public const int LowestPasswordMinLength = 1;
    public const int HighestPasswordMinLength = 64;

    /// <summary>A minimum below this is allowed, for development, but the panel warns about it.</summary>
    public const int ShortPasswordMinLength = 8;

    public const string TwoFactorRequiredForAdminsKey = "two_factor.required_for_admins";

    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(PanelSettings));

    private readonly IPanelSettingsRepository _repository;
    private readonly object _lock = new();

    // Bumped by every change made here, so a reload that started before it cannot undo it.
    private long _version;
    private int _auditRetentionDays = DefaultAuditRetentionDays;
    private int _sessionLifetimeHours = DefaultSessionLifetimeHours;
    private int _staySignedInAllowed = DefaultStaySignedInAllowed ? 1 : 0;
    private int _idleTimeoutMinutes = DefaultIdleTimeoutMinutes;
    private int _passwordMinLength;
    private int _passwordMinLengthIsSet;
    private volatile bool _twoFactorRequiredForAdmins;
    private volatile LockoutConfig _lockout;
    private volatile bool _lockoutIsSet;

    /// <param name="repository">Where the settings are stored.</param>
    /// <param name="config">Has the defaults that can be configured; without it they are the built-in ones.</param>
    public PanelSettings(IPanelSettingsRepository repository, HedgehogConfig? config = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));

        DefaultPasswordMinLength = (config?.Security.Passwords ?? new PasswordConfig()).MinLength;
        if (CheckPasswordMinLength(DefaultPasswordMinLength) != null)
        {
            throw new InvalidOperationException(
                $"Security.Passwords.MinLength is {DefaultPasswordMinLength}; it must be from {LowestPasswordMinLength} to " +
                $"{HighestPasswordMinLength}. The default is {new PasswordConfig().MinLength}.");
        }
        _passwordMinLength = DefaultPasswordMinLength;

        DefaultLockout = config?.Security.Lockout ?? new LockoutConfig();
        LockoutSettings.Validate(DefaultLockout);
        _lockout = DefaultLockout;
    }

    public int AuditRetentionDays => Volatile.Read(ref _auditRetentionDays);

    public int SessionLifetimeHours => Volatile.Read(ref _sessionLifetimeHours);

    public bool StaySignedInAllowed => Volatile.Read(ref _staySignedInAllowed) == 1;

    public int IdleTimeoutMinutes => Volatile.Read(ref _idleTimeoutMinutes);

    public int PasswordMinLength => Volatile.Read(ref _passwordMinLength);

    public int DefaultPasswordMinLength { get; }

    public bool PasswordMinLengthIsSet => Volatile.Read(ref _passwordMinLengthIsSet) == 1;

    public bool TwoFactorRequiredForAdmins => _twoFactorRequiredForAdmins;

    public LockoutConfig Lockout => _lockout;

    public LockoutConfig DefaultLockout { get; }

    public bool LockoutIsSet => _lockoutIsSet;

    /// <summary>Why <paramref name="length"/> is not an acceptable minimum password length, or null when it is.</summary>
    public static string? CheckPasswordMinLength(int length) =>
        length >= LowestPasswordMinLength && length <= HighestPasswordMinLength
            ? null
            : $"The minimum password length must be from {LowestPasswordMinLength} to {HighestPasswordMinLength} characters.";

    /// <summary>Why <paramref name="hours"/> is not an acceptable session lifetime, or null when it is.</summary>
    public static string? CheckSessionLifetimeHours(int hours) =>
        hours >= MinSessionLifetimeHours && hours <= MaxSessionLifetimeHours
            ? null
            : $"The session lifetime must be from {MinSessionLifetimeHours} to {MaxSessionLifetimeHours} hours.";

    /// <summary>Why <paramref name="minutes"/> is not an acceptable idle timeout, or null when it is.</summary>
    public static string? CheckIdleTimeoutMinutes(int minutes) =>
        minutes == 0 || (minutes >= MinIdleTimeoutMinutes && minutes <= MaxIdleTimeoutMinutes)
            ? null
            : $"The time without activity must be 0 (never sign out for it) or from {MinIdleTimeoutMinutes} to {MaxIdleTimeoutMinutes} minutes.";

    /// <summary>Why <paramref name="days"/> is not an acceptable retention, or null when it is.</summary>
    public static string? CheckAuditRetentionDays(int days) =>
        days == 0 || (days >= MinAuditRetentionDays && days <= MaxAuditRetentionDays)
            ? null
            : $"The retention must be 0 (keep events for good) or from {MinAuditRetentionDays} to {MaxAuditRetentionDays} days.";

    public async Task SetAuditRetentionDaysAsync(int days, Guid? updatedBy)
    {
        var problem = CheckAuditRetentionDays(days);
        if (problem != null) throw new ValidationException(problem);

        await _repository.SetAsync(AuditRetentionKey, days.ToString(CultureInfo.InvariantCulture), updatedBy);
        lock (_lock)
        {
            _version++;
            Volatile.Write(ref _auditRetentionDays, days);
        }
    }

    public async Task SetSessionSettingsAsync(int lifetimeHours, bool staySignedInAllowed, Guid? updatedBy, int? idleTimeoutMinutes = null)
    {
        var problem = CheckSessionLifetimeHours(lifetimeHours)
                      ?? (idleTimeoutMinutes is { } wanted ? CheckIdleTimeoutMinutes(wanted) : null);
        if (problem != null) throw new ValidationException(problem);

        await _repository.SetAsync(SessionLifetimeKey, lifetimeHours.ToString(CultureInfo.InvariantCulture), updatedBy);
        await _repository.SetAsync(StaySignedInAllowedKey, staySignedInAllowed ? "true" : "false", updatedBy);
        if (idleTimeoutMinutes is { } idle)
            await _repository.SetAsync(IdleTimeoutKey, idle.ToString(CultureInfo.InvariantCulture), updatedBy);
        lock (_lock)
        {
            _version++;
            Volatile.Write(ref _sessionLifetimeHours, lifetimeHours);
            Volatile.Write(ref _staySignedInAllowed, staySignedInAllowed ? 1 : 0);
            Volatile.Write(ref _idleTimeoutMinutes, idleTimeoutMinutes ?? _idleTimeoutMinutes);
        }
    }

    public async Task SetPasswordMinLengthAsync(int? length, Guid? updatedBy)
    {
        var problem = length is { } wanted ? CheckPasswordMinLength(wanted) : null;
        if (problem != null) throw new ValidationException(problem);

        if (length is { } chosen)
            await _repository.SetAsync(PasswordMinLengthKey, chosen.ToString(CultureInfo.InvariantCulture), updatedBy);
        else
            await _repository.RemoveAsync(PasswordMinLengthKey);

        lock (_lock)
        {
            _version++;
            Volatile.Write(ref _passwordMinLength, length ?? DefaultPasswordMinLength);
            Volatile.Write(ref _passwordMinLengthIsSet, length.HasValue ? 1 : 0);
        }
        WarnAboutShortPasswords();
    }

    public async Task SetTwoFactorRequiredForAdminsAsync(bool required, Guid? updatedBy)
    {
        await _repository.SetAsync(TwoFactorRequiredForAdminsKey, required ? "true" : "false", updatedBy);
        lock (_lock)
        {
            _version++;
            _twoFactorRequiredForAdmins = required;
        }
    }

    public async Task SetLockoutAsync(IReadOnlyDictionary<LockoutSetting, object> values, Guid? updatedBy)
    {
        ArgumentNullException.ThrowIfNull(values);
        LockoutConfig Apply(LockoutConfig to) => values.Aggregate(to, (config, value) => value.Key.With(config, value.Value));

        var wanted = Apply(_lockout);
        if (LockoutSettings.Check(wanted) is { } problem) throw new ValidationException(problem);

        await _repository.SetAsync(values.Keys.ToDictionary(s => s.Key, s => s.Format(wanted)), updatedBy);
        lock (_lock)
        {
            _version++;
            // Not simply what was checked: another administrator may have changed other values meanwhile.
            _lockout = Apply(_lockout);
            _lockoutIsSet = true;
        }
        WarnAboutMissingAccountLimit();
    }

    public async Task ResetLockoutAsync()
    {
        await _repository.RemoveAsync(LockoutSettings.All.Select(s => s.Key).ToArray());
        lock (_lock)
        {
            _version++;
            _lockout = DefaultLockout;
            _lockoutIsSet = false;
        }
        WarnAboutMissingAccountLimit();
    }

    /// <summary>Reads every setting from the database.</summary>
    public async Task LoadAsync()
    {
        long version;
        lock (_lock) version = _version;

        var stored = await _repository.LoadAllAsync();
        var auditRetention = ReadInt(stored, AuditRetentionKey, DefaultAuditRetentionDays, CheckAuditRetentionDays);
        var sessionLifetime = ReadInt(stored, SessionLifetimeKey, DefaultSessionLifetimeHours, CheckSessionLifetimeHours);
        var staySignedIn = ReadBool(stored, StaySignedInAllowedKey, DefaultStaySignedInAllowed);
        var idleTimeout = ReadInt(stored, IdleTimeoutKey, DefaultIdleTimeoutMinutes, CheckIdleTimeoutMinutes);
        var passwordMinLength = ReadInt(stored, PasswordMinLengthKey, DefaultPasswordMinLength, CheckPasswordMinLength);
        var twoFactorRequired = ReadBool(stored, TwoFactorRequiredForAdminsKey, false);
        var lockout = ReadLockout(stored);

        lock (_lock)
        {
            if (version != _version) return; // changed here meanwhile; the next reload catches up
            Volatile.Write(ref _auditRetentionDays, auditRetention);
            Volatile.Write(ref _sessionLifetimeHours, sessionLifetime);
            Volatile.Write(ref _staySignedInAllowed, staySignedIn ? 1 : 0);
            Volatile.Write(ref _idleTimeoutMinutes, idleTimeout);
            Volatile.Write(ref _passwordMinLength, passwordMinLength);
            Volatile.Write(ref _passwordMinLengthIsSet, stored.ContainsKey(PasswordMinLengthKey) ? 1 : 0);
            _twoFactorRequiredForAdmins = twoFactorRequired;
            _lockout = lockout;
            _lockoutIsSet = LockoutSettings.All.Any(s => stored.ContainsKey(s.Key));
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Before the panel serves requests: a setting that tightens security must hold from the start.
        await LoadAsync();
        WarnAboutShortPasswords();
        WarnAboutMissingAccountLimit();
        await base.StartAsync(cancellationToken);
    }

    private void WarnAboutShortPasswords()
    {
        var length = PasswordMinLength;
        if (length >= ShortPasswordMinLength) return;

        Logger.Warning("New passwords may be as short as {MinLength} character(s). Allow less than {Short} only for " +
                       "development; short passwords are easy to guess.", length, ShortPasswordMinLength);
    }

    private void WarnAboutMissingAccountLimit()
    {
        if (_lockout.AccountLimitEnabled) return;

        Logger.Warning("Failed sign-ins are limited for each address only. Somebody with many addresses can go on " +
                       "guessing the password of one account from all of them.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await LoadAsync();
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "Could not reload the panel settings; the ones in memory stay.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private LockoutConfig ReadLockout(IReadOnlyDictionary<string, string> stored)
    {
        var lockout = DefaultLockout;
        foreach (var setting in LockoutSettings.All)
        {
            if (!stored.TryGetValue(setting.Key, out var text)) continue;

            var changed = setting.Parse(text) is { } value ? setting.With(lockout, value) : null;
            if (changed != null && setting.Check(changed) == null)
                lockout = changed;
            else
                Logger.Warning("The stored panel setting {Key} is not acceptable ({Value}); using {Default}.", setting.Key, text, setting.Get(DefaultLockout));
        }
        return lockout;
    }

    private static bool ReadBool(IReadOnlyDictionary<string, string> stored, string key, bool fallback)
    {
        if (!stored.TryGetValue(key, out var text))
            return fallback;
        if (text == "true") return true;
        if (text == "false") return false;

        Logger.Warning("The stored panel setting {Key} is not acceptable ({Value}); using {Default}.", key, text, fallback);
        return fallback;
    }

    private static int ReadInt(IReadOnlyDictionary<string, string> stored, string key, int fallback, Func<int, string?> check)
    {
        if (!stored.TryGetValue(key, out var text))
            return fallback;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && check(value) == null)
            return value;

        Logger.Warning("The stored panel setting {Key} is not acceptable ({Value}); using {Default}.", key, text, fallback);
        return fallback;
    }
}
