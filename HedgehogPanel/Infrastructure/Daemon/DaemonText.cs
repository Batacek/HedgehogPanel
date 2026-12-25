using System;
using System.Globalization;
using System.Text;

namespace HedgehogPanel.Infrastructure.Daemon;

/// <summary>
/// Cleans text a daemon sent before it is stored or shown. The daemon decides what it answers,
/// so nothing about the length or the characters can be taken for granted.
/// </summary>
public static class DaemonText
{
    public const int MaxVersionLength = 64;

    // Leaves room for the panel's own description of a failed TLS handshake, about 340 characters
    // with the reason at the very end.
    public const int MaxDetailLength = 400;

    /// <summary>A version the daemon reported, such as <c>2.0.0</c>.</summary>
    public static string Version(string? value) => Clean(value, MaxVersionLength);

    /// <summary>
    /// Why a call failed: the daemon's own words, or the panel's when the connection failed.
    /// </summary>
    public static string Detail(string? value) => Clean(value, MaxDetailLength);

    private static string Clean(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var clean = new StringBuilder(Math.Min(value.Length, maxLength));

        // By rune, so a character made of two UTF-16 units is kept or left out as a whole.
        foreach (var rune in value.EnumerateRunes())
        {
            if (IsUnsafe(rune)) continue;
            if (clean.Length + rune.Utf16SequenceLength > maxLength) break;
            clean.Append(rune.ToString());
        }

        return clean.ToString();
    }

    // Control characters and line breaks, plus invisible formatting characters, some of which
    // reorder the text around them and could make a message read differently from what it says.
    private static bool IsUnsafe(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
