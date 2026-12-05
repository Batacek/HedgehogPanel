using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The state of the first-run setup that creates a production panel's first administrator.
/// </summary>
/// <remarks>
/// <para>Who may set the panel up:</para>
/// <list type="bullet">
/// <item>Without a code for the first few minutes after startup, unless
/// <see cref="SetupConfig.RequireCode"/> is on. The window is meant for the person who just
/// started the panel; the console and the setup page both say how long it stays open.</item>
/// <item>With the setup code at any time. The code is printed to the console and written to
/// <see cref="SetupConfig.CodeFile"/>; five wrong codes replace it.</item>
/// </list>
/// <para>The first browser to start the setup reserves it. Nobody else can start it until the
/// setup is finished or the reservation has seen no activity for
/// <see cref="SetupConfig.ReservationMinutes"/>. All of this lives in memory: a restart begins
/// a new setup with a new code and a new window.</para>
/// </remarks>
public sealed class FirstRunSetup
{
    public const int MaxWrongCodes = 5;

    // No 0/O or 1/I, so a code read off a console is not misread.
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 8;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(FirstRunSetup));

    private readonly SetupConfig _config;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    private bool _required;
    private string _code = string.Empty;
    private DateTimeOffset? _openUntil;
    private int _wrongCodes;
    private string? _reservation;
    private DateTimeOffset _reservationSeen;

    public FirstRunSetup(HedgehogConfig config, TimeProvider time)
    {
        _config = config.Setup;
        _time = time;
    }

    /// <summary>Whether the panel still needs its first administrator.</summary>
    public bool IsRequired
    {
        get { lock (_gate) return _required; }
    }

    /// <summary>Until when the setup can be started without the code, or null when it cannot.</summary>
    public DateTimeOffset? OpenUntil
    {
        get { lock (_gate) return _required ? _openUntil : null; }
    }

    /// <summary>The current setup code as shown to people, <c>XXXX-XXXX</c>.</summary>
    public string DisplayCode
    {
        get { lock (_gate) return Display(_code); }
    }

    public string CodeFile => _config.CodeFile;

    /// <summary>Opens the setup: a new code, a fresh window and no reservation.</summary>
    public void Begin()
    {
        string code;
        DateTimeOffset? openUntil;
        lock (_gate)
        {
            _required = true;
            _openUntil = _config.RequireCode ? null : _time.GetUtcNow().AddMinutes(_config.OpenMinutes);
            _wrongCodes = 0;
            _reservation = null;
            ReplaceCode();
            code = Display(_code);
            openUntil = _openUntil;
        }

        if (openUntil.HasValue)
        {
            Logger.Warning(
                "No administrator exists yet. Open the panel in a browser to create one. For your security the setup " +
                "can be started without a code only until {OpenUntil:HH:mm:ss} UTC ({Minutes} minutes); after that it " +
                "needs the setup code {Code}, which is also in {CodeFile}.",
                openUntil.Value, _config.OpenMinutes, code, _config.CodeFile);
        }
        else
        {
            Logger.Warning(
                "No administrator exists yet. Open the panel in a browser to create one, using the setup code {Code}, " +
                "which is also in {CodeFile}.", code, _config.CodeFile);
        }
    }

    /// <summary>Marks the setup as not needed and removes a code file left from an earlier run.</summary>
    public void NotRequired()
    {
        lock (_gate)
        {
            _required = false;
            _reservation = null;
            _openUntil = null;
        }

        DeleteCodeFile();
    }

    public SetupStatus Status(string? token)
    {
        lock (_gate)
        {
            if (!_required) return new SetupStatus(false, false, null, false, false);

            var now = _time.GetUtcNow();
            var codeRequired = CodeRequired(now);
            int? secondsLeft = codeRequired ? null : (int)Math.Ceiling((_openUntil!.Value - now).TotalSeconds);
            var reserved = Reserved(now);
            var yours = reserved && Matches(token, _reservation);
            return new SetupStatus(true, codeRequired, secondsLeft, reserved && !yours, yours);
        }
    }

    /// <summary>
    /// Starts the setup for the caller, or resumes it when <paramref name="token"/> already holds
    /// the reservation. The code is checked only once the window without a code has closed.
    /// </summary>
    public SetupStart Start(string? code, string? token, string ip)
    {
        SetupStart result;
        string newCode;

        lock (_gate)
        {
            result = StartLocked(code, token, _time.GetUtcNow());
            newCode = Display(_code);
        }

        // Logged outside the lock; only events worth an administrator's attention.
        switch (result.Outcome)
        {
            case SetupStartOutcome.Started when result.Token != token:
                Logger.Warning("The first-run setup was started from {IP}.", ip);
                break;
            case SetupStartOutcome.WrongCode:
                Logger.Warning("A wrong setup code was entered from {IP}.", ip);
                break;
            case SetupStartOutcome.CodeReplaced:
                Logger.Warning("{Attempts} wrong setup codes in a row, the last from {IP}; the setup code is now {Code}, " +
                               "also in {CodeFile}.", MaxWrongCodes, ip, newCode, _config.CodeFile);
                break;
        }

        return result;
    }

    private SetupStart StartLocked(string? code, string? token, DateTimeOffset now)
    {
        if (!_required)
            return new SetupStart(SetupStartOutcome.NotRequired, null);

        if (Reserved(now))
        {
            if (!Matches(token, _reservation))
                return new SetupStart(SetupStartOutcome.InProgressElsewhere, null);

            _reservationSeen = now;
            return new SetupStart(SetupStartOutcome.Started, _reservation);
        }

        if (CodeRequired(now))
        {
            if (string.IsNullOrWhiteSpace(code))
                return new SetupStart(SetupStartOutcome.CodeRequired, null);

            if (!Matches(Normalize(code), _code))
            {
                _wrongCodes++;
                if (_wrongCodes < MaxWrongCodes)
                    return new SetupStart(SetupStartOutcome.WrongCode, null);

                _wrongCodes = 0;
                ReplaceCode();
                return new SetupStart(SetupStartOutcome.CodeReplaced, null);
            }
        }

        _wrongCodes = 0;
        _reservation = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _reservationSeen = now;
        return new SetupStart(SetupStartOutcome.Started, _reservation);
    }

    /// <summary>
    /// Whether <paramref name="token"/> holds the reservation. Counts as activity, so a
    /// reservation that is being used does not expire.
    /// </summary>
    public bool Holds(string? token)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!_required || !Reserved(now) || !Matches(token, _reservation)) return false;

            _reservationSeen = now;
            return true;
        }
    }

    /// <summary>Closes the setup once the administrator exists. Only the holder of the reservation can.</summary>
    public bool Finish(string? token)
    {
        lock (_gate)
        {
            if (!_required || !Reserved(_time.GetUtcNow()) || !Matches(token, _reservation)) return false;

            _required = false;
            _reservation = null;
            _openUntil = null;
        }

        DeleteCodeFile();
        return true;
    }

    private bool CodeRequired(DateTimeOffset now) => _openUntil is null || now >= _openUntil.Value;

    private bool Reserved(DateTimeOffset now) =>
        _reservation != null && now - _reservationSeen < TimeSpan.FromMinutes(_config.ReservationMinutes);

    private void ReplaceCode()
    {
        var chars = new char[CodeLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        }

        _code = new string(chars);
        WriteCodeFile(Display(_code));
    }

    private void WriteCodeFile(string code)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_config.CodeFile));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.WriteAllText(_config.CodeFile, code + Environment.NewLine);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_config.CodeFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex)
        {
            // The code is in the console log too, so a read-only directory must not stop the setup.
            Logger.Warning(ex, "Could not write the setup code to {CodeFile}.", _config.CodeFile);
        }
    }

    private void DeleteCodeFile()
    {
        try
        {
            if (File.Exists(_config.CodeFile)) File.Delete(_config.CodeFile);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not delete the old setup code file {CodeFile}.", _config.CodeFile);
        }
    }

    private static string Display(string code) => code.Length == CodeLength ? $"{code[..4]}-{code[4..]}" : code;

    private static string Normalize(string code)
    {
        var builder = new StringBuilder(code.Length);
        foreach (var ch in code)
        {
            if (ch != '-' && !char.IsWhiteSpace(ch)) builder.Append(char.ToUpperInvariant(ch));
        }

        return builder.ToString();
    }

    private static bool Matches(string? candidate, string? expected)
    {
        if (candidate == null || expected == null) return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(expected));
    }
}

/// <param name="Required">Whether the panel still needs its first administrator.</param>
/// <param name="CodeRequired">Whether starting the setup needs the setup code.</param>
/// <param name="OpenSecondsLeft">How long the setup can still be started without the code.</param>
/// <param name="InProgressElsewhere">Whether another browser holds the setup.</param>
/// <param name="Yours">Whether the caller holds the setup.</param>
public sealed record SetupStatus(bool Required, bool CodeRequired, int? OpenSecondsLeft, bool InProgressElsewhere, bool Yours);

public sealed record SetupStart(SetupStartOutcome Outcome, string? Token);

public enum SetupStartOutcome
{
    Started,
    NotRequired,
    InProgressElsewhere,
    CodeRequired,
    WrongCode,
    CodeReplaced
}
