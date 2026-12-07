using System;
using System.Collections.Generic;
using System.Linq;

namespace HedgehogPanel.Domain.Addressing;

/// <summary>
/// Reads addresses typed by people. Numbers go from the most general part on the left, like
/// IPv4: <c>user.server.service</c>. Labels go the other way, like DNS:
/// <c>service.server.user</c>. Shorter addresses are relative to the signed-in user, and a 0 in
/// place of the service means the server itself.
/// <list type="bullet">
/// <item><c>22</c> / <c>db1</c>: my server.</item>
/// <item><c>22.3</c> / <c>web.db1</c>: service 3 on my server 22, or server 3 of user 22 (both are
/// looked up).</item>
/// <item><c>1.22.3</c> / <c>web.db1.alice</c>: a service of another user; <c>1.22.0</c> /
/// <c>0.db1.alice</c>: their server itself.</item>
/// </list>
/// Numbers and labels are not mixed in one address, apart from the 0 placeholder.
/// </summary>
public static class LocalAddress
{
    public const int MaxParts = 3;
    public const int MaxLength = MaxParts * LocalDn.MaxLength + MaxParts - 1;

    private readonly record struct Token(byte? Number, string? Label)
    {
        public bool IsPlaceholder => Number == LocalId.Placeholder;
    }

    /// <summary>
    /// Every reading the address may have, most likely first. False with a reason when the text
    /// is not an address or cannot point to anything.
    /// </summary>
    public static bool TryParse(string? input, out IReadOnlyList<LocalIdReference> candidates, out string? error)
    {
        candidates = Array.Empty<LocalIdReference>();
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Enter an address.";
            return false;
        }

        var text = input.Trim();
        if (text.Length > MaxLength)
        {
            error = $"An address has at most {MaxLength} characters.";
            return false;
        }

        var parts = text.Split('.');
        if (parts.Length > MaxParts)
        {
            error = $"An address has at most {MaxParts} parts.";
            return false;
        }

        var tokens = new Token[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryReadToken(parts[i], out tokens[i]))
            {
                error = "Each part of an address is a number from 1 to 254 (0 for the whole server) or a label " +
                        "of letters, digits and hyphens.";
                return false;
            }
        }

        var found = tokens.All(t => t.Number.HasValue)
            ? ReadNumbers(tokens)
            : ReadLabels(tokens, out error);
        if (found is null) return false;

        if (found.Count == 0)
        {
            error = "0 is reserved: it can only stand for the whole server, in place of a service.";
            return false;
        }

        candidates = found;
        return true;
    }

    /// <summary>
    /// The full numeric address (<c>1.22.3</c>, or <c>1.22.0</c> for the server itself), or null
    /// when one of the numbers is missing because its list was full.
    /// </summary>
    public static string? FormatNumbers(byte? user, byte? server, bool forService, byte? service)
    {
        if (user is null || server is null || (forService && service is null)) return null;
        return $"{user}.{server}.{(forService ? service : LocalId.Placeholder)}";
    }

    /// <summary>The full label address (<c>web.db1.alice</c>, or <c>0.db1.alice</c> for the server itself).</summary>
    public static string FormatLabels(string user, string server, string? service) =>
        $"{service ?? LocalId.Placeholder.ToString()}.{server}.{user}";

    private static bool TryReadToken(string part, out Token token)
    {
        token = default;
        if (part.Length == 0) return false;

        if (part.All(char.IsAsciiDigit))
        {
            if (part.Length > 3) return false;
            var value = int.Parse(part);
            if (value != LocalId.Placeholder && !LocalId.IsValid(value)) return false;
            token = new Token((byte)value, null);
            return true;
        }

        var label = LocalDn.Normalize(part);
        if (label is null) return false;
        token = new Token(null, label);
        return true;
    }

    // user.server.service, from the left.
    private static List<LocalIdReference> ReadNumbers(Token[] t)
    {
        var found = new List<LocalIdReference>();
        switch (t.Length)
        {
            case 1:
                if (!t[0].IsPlaceholder) found.Add(new(null, Part(t[0]), null));
                break;
            case 2:
                if (!t[0].IsPlaceholder) found.Add(new(null, Part(t[0]), Service(t[1])));
                if (!t[0].IsPlaceholder && !t[1].IsPlaceholder) found.Add(new(Part(t[0]), Part(t[1]), null));
                break;
            case 3:
                if (!t[0].IsPlaceholder && !t[1].IsPlaceholder) found.Add(new(Part(t[0]), Part(t[1]), Service(t[2])));
                break;
        }
        return found;
    }

    // service.server.user, from the right. Only the service may be the 0 placeholder.
    private static List<LocalIdReference>? ReadLabels(Token[] t, out string? error)
    {
        error = null;
        for (var i = 0; i < t.Length; i++)
        {
            var placeholderAllowed = i == 0 && t.Length > 1;
            if (t[i].Number.HasValue && !(placeholderAllowed && t[i].IsPlaceholder))
            {
                error = "Use either numbers or labels in an address, not both (0 may stand for the whole server).";
                return null;
            }
        }

        var found = new List<LocalIdReference>();
        switch (t.Length)
        {
            case 1:
                found.Add(new(null, Part(t[0]), null));
                break;
            case 2:
                found.Add(new(null, Part(t[1]), Service(t[0])));
                if (!t[0].IsPlaceholder) found.Add(new(Part(t[1]), Part(t[0]), null));
                break;
            case 3:
                found.Add(new(Part(t[2]), Part(t[1]), Service(t[0])));
                break;
        }
        return found;
    }

    private static AddressPart Part(Token token) =>
        token.Number is { } number ? AddressPart.Of(number) : AddressPart.Of(token.Label!);

    private static AddressPart? Service(Token token) => token.IsPlaceholder ? null : Part(token);
}
