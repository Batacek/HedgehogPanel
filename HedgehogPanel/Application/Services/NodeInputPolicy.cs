using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// What a node's name, address and port may be. The address is dialled as
/// <c>http://address:port</c>, so it has to be a plain IP address or host name: no scheme,
/// path, port or user information.
/// </summary>
public static partial class NodeInputPolicy
{
    public const int MaxNameLength = 64;
    public const int MaxDescriptionLength = TextPolicy.MaxDescriptionLength;

    /// <summary>As long as a host name can be. IP addresses are shorter, unless padded with zeros.</summary>
    public const int MaxAddressLength = 253;

    /// <summary>
    /// The longest zone of an IPv6 address (<c>eth0</c> in <c>fe80::1%eth0</c>). Linux, macOS and BSD
    /// allow 15 characters for the name of a network interface.
    /// </summary>
    public const int MaxZoneLength = 32;

    // RFC 1123 host name: dot-separated labels of letters, digits and inner hyphens.
    [GeneratedRegex(@"^(?=.{1,253}$)([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\.?$")]
    private static partial Regex HostName();

    /// <summary>Returns why the input is not acceptable, or null when it is.</summary>
    public static string? Check(string? name, string? address, int port, string? description)
    {
        if (TextPolicy.CheckName("Node name", TextPolicy.Normalize(name), MaxNameLength) is { } nameProblem)
            return nameProblem;

        if (string.IsNullOrWhiteSpace(address))
            return "Node address is required.";
        if (address.Trim().Length > MaxAddressLength)
            return $"Node address must not exceed {MaxAddressLength} characters.";
        if (!IsHost(address.Trim()))
            return "Node address must be an IP address or a host name, without a scheme, port or path.";
        if (!HasPlainZone(NormalizeAddress(address)))
            return $"The zone of an IPv6 address must not exceed {MaxZoneLength} characters or contain spaces or control characters.";

        if (port is < 1 or > 65535)
            return "Port must be between 1 and 65535.";

        return TextPolicy.CheckDescription(TextPolicy.Normalize(description));
    }

    /// <summary>The address as it is stored: trimmed, and an IPv6 address without brackets.</summary>
    public static string NormalizeAddress(string address)
    {
        var trimmed = address.Trim();
        return trimmed.StartsWith('[') && trimmed.EndsWith(']') ? trimmed[1..^1] : trimmed;
    }

    /// <summary>
    /// Whether two stored addresses are the same one, however they are written: IP addresses by
    /// their value, host names without regard to case.
    /// </summary>
    public static bool IsSameAddress(string first, string second)
    {
        // The zone of an IPv6 address (%eth0) names a network interface, and those are case sensitive.
        if (first.Contains('%') || second.Contains('%')) return first == second;

        return IPAddress.TryParse(first, out var one) && IPAddress.TryParse(second, out var other)
            ? one.Equals(other)
            : string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the zone, if the address has one, could be the name or number of a network interface.
    /// Parsing an address accepts anything at all after the %.
    /// </summary>
    private static bool HasPlainZone(string address)
    {
        var zone = address.IndexOf('%') is var start and >= 0 ? address[(start + 1)..] : string.Empty;
        return zone.Length <= MaxZoneLength
               && zone.EnumerateRunes().All(r => r != Rune.ReplacementChar && !Rune.IsWhiteSpace(r) && !TextPolicy.IsUnsafe(r));
    }

    private static bool IsHost(string address)
    {
        // IPv6 may come with brackets; the panel adds them itself when dialling.
        var bare = address.StartsWith('[') && address.EndsWith(']') ? address[1..^1] : address;
        if (IPAddress.TryParse(bare, out var ip))
        {
            // TryParse also accepts forms like "10" or "1.2.3"; only write-outs of the address itself count.
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                   || bare.Split('.').Length == 4;
        }

        // A name made only of digits and dots is a malformed IP address, not a host name.
        return HostName().IsMatch(address) && !Regex.IsMatch(address, @"^[0-9.]+$");
    }
}
