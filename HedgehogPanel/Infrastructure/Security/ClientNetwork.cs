using System;
using System.Net;
using System.Net.Sockets;
using HedgehogPanel.Infrastructure.Configuration;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// What the per-client limits count by. Normally that is the client's address. One IPv6
/// connection usually comes with a whole network, often a /64, so a client can take a new
/// address for every request and never reach a limit. With
/// <see cref="RateLimitConfig.GroupIpv6Networks"/> on, all addresses of one IPv6 network count
/// as one client, and an IPv4 address written as IPv6 (<c>::ffff:192.0.2.1</c>) counts as itself.
/// </summary>
public static class ClientNetwork
{
    public const int MinIpv6PrefixLength = 32;
    public const int MaxIpv6PrefixLength = 128;

    /// <summary>The key of clients without an address, all of them together.</summary>
    public const string Unknown = "unknown";

    /// <summary>The key the limits count <paramref name="address"/> by.</summary>
    public static string KeyOf(IPAddress? address, RateLimitConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (address is null) return Unknown;
        if (!config.GroupIpv6Networks) return address.ToString();

        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

        var prefix = Math.Clamp(config.Ipv6PrefixLength, MinIpv6PrefixLength, MaxIpv6PrefixLength);
        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));

        // A new address from the bytes alone, so a scope such as %eth0 is not part of the key.
        return $"{new IPAddress(bytes)}/{prefix}";
    }

    /// <summary>The key for an address given as text; text that is no address is its own key.</summary>
    public static string KeyOf(string? address, RateLimitConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(address)) return Unknown;
        return IPAddress.TryParse(address.Trim(), out var parsed) ? KeyOf(parsed, config) : address.Trim();
    }

    /// <summary>
    /// The key for an address an administrator typed, or null when it is not an address. A grouped
    /// IPv6 network is accepted too, since the audit log shows a lockout with it.
    /// </summary>
    public static string? KeyOfTyped(string text, RateLimitConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var trimmed = text.Trim();

        if (config.GroupIpv6Networks && IPNetwork.TryParse(trimmed, out var network)
            && KeyOf(network.BaseAddress, config) is var key && key.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            return key;

        // Only an IPv4 address written in full: .NET reads "10" as 0.0.0.10 and "010.0.0.1" as 8.0.0.1.
        return IPAddress.TryParse(trimmed, out var address)
               && (address.AddressFamily == AddressFamily.InterNetworkV6 || address.ToString() == trimmed)
            ? KeyOf(address, config)
            : null;
    }

    /// <summary>Refuses a prefix length outside what <see cref="KeyOf(IPAddress?, RateLimitConfig)"/> can use.</summary>
    public static void Validate(RateLimitConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.GroupIpv6Networks
            && (config.Ipv6PrefixLength < MinIpv6PrefixLength || config.Ipv6PrefixLength > MaxIpv6PrefixLength))
        {
            throw new InvalidOperationException(
                $"Security.RateLimit.Ipv6PrefixLength is {config.Ipv6PrefixLength}; it must be from {MinIpv6PrefixLength} to {MaxIpv6PrefixLength}.");
        }
    }
}
