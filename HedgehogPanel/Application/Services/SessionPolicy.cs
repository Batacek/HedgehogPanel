using System;
using System.Globalization;
using HedgehogPanel.Application.Repositories;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// How long sessions last and who may stay signed in, decided the same way at sign-in and on
/// every request. A session lasts at most the lifetime set in the panel, counted from sign-in.
/// Without "stay signed in" its cookie also ends when the browser closes.
/// </summary>
public static class SessionPolicy
{
    /// <summary>When the session was signed in, in Unix seconds.</summary>
    public const string StartedClaimType = "session_started";

    /// <summary>"true" when the session stays signed in after the browser closes.</summary>
    public const string PersistentClaimType = "session_persistent";

    /// <summary>Whether this account may stay signed in now: allowed in the panel and not denied for it or its groups.</summary>
    public static bool MayStaySignedIn(IPanelSettings settings, AccountSessionState state) =>
        settings.StaySignedInAllowed && !state.StaySignedInDenied;

    /// <summary>When a session started at <paramref name="started"/> ends under the current lifetime.</summary>
    public static DateTimeOffset EndsAt(DateTimeOffset started, IPanelSettings settings) =>
        started.AddHours(settings.SessionLifetimeHours);

    public static string FormatStarted(DateTimeOffset started) =>
        started.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a start written by <see cref="FormatStarted"/>; anything else gives false.</summary>
    public static bool TryParseStarted(string? value, out DateTimeOffset started)
    {
        started = default;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        try
        {
            started = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
