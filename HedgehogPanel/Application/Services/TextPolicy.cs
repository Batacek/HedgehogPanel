using System;
using System.Globalization;
using System.Text;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The rules for text people type: names, which are a single line, and descriptions, which may
/// have several. They keep out what nobody types on purpose and what could mislead a terminal, a
/// log or an e-mail the text ends up in later. Every script is welcome, and so are characters such
/// as &lt; and quotes: whatever shows the text has to escape it.
/// </summary>
/// <remarks>
/// The checks judge the text exactly as given, so that what was checked is what gets stored;
/// <see cref="Normalize"/> it first. Lengths count UTF-16 units, as <c>maxlength</c> does in a
/// browser. The database counts characters, and those are never more.
/// </remarks>
public static class TextPolicy
{
    public const int MaxPersonNameLength = 100;
    public const int MaxGroupNameLength = 64;
    public const int MaxServerNameLength = 100;
    public const int MaxDescriptionLength = 500;

    /// <summary>
    /// The text as it is stored: without white space around it, or null when nothing of it can be
    /// seen, as with one made only of zero-width characters.
    /// </summary>
    public static string? Normalize(string? text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (!IsInvisible(rune)) return trimmed;
        }

        return null;
    }

    /// <summary>Returns why one of a person's names is not acceptable, or null when all are. Each may be missing.</summary>
    public static string? CheckPersonNames(string? first, string? middle, string? last) =>
        Check("First name", first, MaxPersonNameLength)
        ?? Check("Middle name", middle, MaxPersonNameLength)
        ?? Check("Last name", last, MaxPersonNameLength);

    /// <summary>Returns why a group cannot have this name and description, or null when it can.</summary>
    public static string? CheckGroup(string? name, string? description) =>
        CheckName("Group name", name, MaxGroupNameLength) ?? CheckDescription(description);

    /// <summary>Returns why a server cannot have this name and description, or null when it can.</summary>
    public static string? CheckServer(string? name, string? description) =>
        CheckName("Server name", name, MaxServerNameLength) ?? CheckDescription(description);

    /// <summary>Returns why a name that has to be there is not acceptable, or null when it is.</summary>
    /// <param name="what">What the name is called, for the message.</param>
    public static string? CheckName(string what, string? name, int maxLength) =>
        Normalize(name) == null ? $"{what} is required." : Check(what, name, maxLength);

    /// <summary>Returns why a description is not acceptable, or null when it is or there is none.</summary>
    public static string? CheckDescription(string? description) =>
        Check("Description", description, MaxDescriptionLength, severalLines: true);

    private static string? Check(string what, string? text, int maxLength, bool severalLines = false)
    {
        if (text == null) return null;
        if (text.Length > maxLength) return $"{what} must not exceed {maxLength} characters.";

        Rune rune;
        for (var i = 0; i < text.Length; i += rune.Utf16SequenceLength)
        {
            // Half of a character that takes two UTF-16 units; the database could not store it.
            if (!Rune.TryGetRuneAt(text, i, out rune)) return $"{what} contains a broken character.";

            // A carriage return only counts as part of a line break. Alone it would let the rest
            // of the line overwrite its beginning in a terminal.
            if (severalLines && (text[i] is '\n' or '\t' || (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')))
                continue;

            if (IsUnsafe(rune))
            {
                return severalLines
                    ? $"{what} must not contain control characters or characters that change the direction of the text."
                    : $"{what} must not contain line breaks, control characters or characters that change the direction of the text.";
            }
        }

        return null;
    }

    /// <summary>
    /// Control characters, the separators some programs break lines on, and the bidirectional
    /// overrides and isolates, which make text read differently from what it says. Other invisible
    /// characters stay: some scripts and emoji need the joiners.
    /// </summary>
    internal static bool IsUnsafe(Rune rune) =>
        Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029 or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);

    // Formatting characters, and the few others that are drawn as nothing or as a space. What is
    // unsafe is not among them, so it is refused instead of taken for missing text.
    private static bool IsInvisible(Rune rune) =>
        !IsUnsafe(rune)
        && (Rune.IsWhiteSpace(rune)
            || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format
            || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2800
                or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF));
}
