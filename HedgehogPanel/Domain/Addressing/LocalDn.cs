using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace HedgehogPanel.Domain.Addressing;

/// <summary>
/// The DNS-style label a user, server or service gets for addresses such as
/// <c>web.db1.alice</c>. Names may hold spaces, dots or any letters and need not be unique, so the
/// label is kept apart from the name: lowercase a–z, digits and inner hyphens, at most 63
/// characters, with at least one letter so it is never taken for a number.
/// </summary>
public static class LocalDn
{
    public const int MaxLength = 63;

    public static bool IsValid(string? label)
    {
        if (string.IsNullOrEmpty(label) || label.Length > MaxLength) return false;
        if (label[0] == '-' || label[^1] == '-') return false;

        var hasLetter = false;
        foreach (var ch in label)
        {
            if (ch is >= 'a' and <= 'z') hasLetter = true;
            else if (ch is not (>= '0' and <= '9') and not '-') return false;
        }
        return hasLetter;
    }

    /// <summary>The label as typed, trimmed and lowercased, or null when it is not a valid label.</summary>
    public static string? Normalize(string? input)
    {
        if (input is null) return null;
        var label = input.Trim().ToLowerInvariant();
        return IsValid(label) ? label : null;
    }

    /// <summary>
    /// A label made from a display name: accents dropped, everything else that is not a letter or
    /// digit turned into hyphens. When nothing usable is left, or only digits, the label starts
    /// with <paramref name="fallback"/> (e.g. <c>server-42</c>).
    /// </summary>
    public static string FromName(string? name, string fallback)
    {
        if (!IsValid(fallback)) throw new ArgumentException("The fallback must be a valid label.", nameof(fallback));

        var builder = new StringBuilder();
        var decomposed = (name ?? string.Empty).ToLowerInvariant().Normalize(NormalizationForm.FormD);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;

            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') builder.Append(ch);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }

        var label = Trim(builder.ToString());
        if (!label.Any(ch => ch is >= 'a' and <= 'z'))
            label = label.Length == 0 ? fallback : Trim(fallback + "-" + label);

        return label;
    }

    /// <summary>
    /// The label with <c>-n</c> appended, shortened first when needed so it stays within the
    /// limit. Used to make a label unique: <c>web</c>, <c>web-2</c>, <c>web-3</c>…
    /// </summary>
    public static string WithSuffix(string label, int n)
    {
        if (n < 2) throw new ArgumentOutOfRangeException(nameof(n), "Suffixes start at 2.");

        var suffix = "-" + n.ToString(CultureInfo.InvariantCulture);
        var head = (label.Length + suffix.Length > MaxLength ? label[..(MaxLength - suffix.Length)] : label).TrimEnd('-');

        // Shortening may cut off the only letter (a long run of digits ending in one).
        if (!head.Any(ch => ch is >= 'a' and <= 'z')) head = "x" + head[1..];

        return head + suffix;
    }

    private static string Trim(string label)
    {
        label = label.Trim('-');
        return label.Length > MaxLength ? label[..MaxLength].TrimEnd('-') : label;
    }
}
