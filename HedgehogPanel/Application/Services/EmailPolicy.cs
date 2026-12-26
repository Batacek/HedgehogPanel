using System.Globalization;
using System.Linq;
using System.Text;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// What an e-mail address may be: exactly one plain address. Anything that means something more in
/// a message's header, such as a display name, a comment, a comma or a line break, is refused, so
/// an address can be used as it is stored. Whether it exists only a message to it can tell.
/// </summary>
/// <remarks>
/// <c>MailAddress</c> is no help here: it also reads <c>Jan &lt;jan@example.com&gt;</c> and takes the address out of it.
/// </remarks>
public static class EmailPolicy
{
    /// <summary>The longest address mail servers have to accept (RFC 5321).</summary>
    public const int MaxLength = 254;

    // The longest part of a host name between two dots.
    private const int MaxLabelLength = 63;

    /// <summary>
    /// Returns why <paramref name="email"/> is not acceptable, or null when it is. It judges the text
    /// exactly as given, so trim it first.
    /// </summary>
    public static string? Check(string? email)
    {
        if (email == null || TextPolicy.Normalize(email) == null)
            return "E-mail is required.";

        if (email.Length > MaxLength)
            return $"E-mail must not exceed {MaxLength} characters.";

        return IsAddress(email) ? null : "E-mail must be one address, such as name@example.com.";
    }

    private static bool IsAddress(string email)
    {
        var parts = email.Split('@');
        return parts.Length == 2 && IsMailbox(parts[0]) && parts[1].Split('.').All(IsLabel);
    }

    // What browsers accept before the @, and international characters. Quoted names, which may hold
    // spaces and even another @, are left out: they are all but unused.
    private static bool IsMailbox(string text) =>
        text.Length > 0
        && text.EnumerateRunes().All(r => Rune.IsLetterOrDigit(r) || IsInternational(r)
            || (r.IsAscii && ".!#$%&'*+/=?^_`{|}~-".Contains((char)r.Value)));

    // A name without a dot is a host on the local network.
    private static bool IsLabel(string label) =>
        label.Length is > 0 and <= MaxLabelLength
        && label[0] != '-' && label[^1] != '-'
        && label.EnumerateRunes().All(r => Rune.IsLetterOrDigit(r) || IsInternational(r) || r.Value == '-');

    /// <summary>
    /// Besides letters and digits, what addresses in other scripts need: combining marks, joiners,
    /// the punctuation allowed in international host names, and emoji. Other punctuation stays out,
    /// because software that normalizes text reads the full-width ＠ and ， as @ and a comma.
    /// </summary>
    private static bool IsInternational(Rune rune) =>
        !rune.IsAscii
        && rune != Rune.ReplacementChar // also what half of a two-unit character is read as
        && (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark or UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol
            || rune.Value is 0x200C or 0x200D or 0x00B7 or 0x05F3 or 0x05F4 or 0x30FB);
}
