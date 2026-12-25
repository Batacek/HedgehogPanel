using System.Linq;
using System.Net;
using System.Net.Sockets;
using HedgehogPanel.Infrastructure.Configuration;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Which addresses the panel connects to for daemons. Daemons live on private networks, in a VPN
/// or on the panel's own machine, so those are allowed; what no daemon can have, such as the
/// link-local address of a cloud's metadata service, is refused whatever the settings say.
/// <see cref="DaemonConfig.AllowedNetworks"/> and <see cref="DaemonConfig.DeniedNetworks"/> narrow it further.
/// </summary>
/// <remarks>
/// It judges parsed addresses, never their text: .NET, like most systems, also reads
/// <c>0251.0376.0251.0376</c> as 169.254.169.254.
/// </remarks>
public sealed class DaemonAddressPolicy
{
    private const string LinkLocal = "link-local addresses, which include cloud metadata services, are refused whatever the settings say";
    private const string Unspecified = "unspecified addresses are refused whatever the settings say";
    private const string Multicast = "multicast addresses are refused whatever the settings say";
    private const string Reserved = "reserved and broadcast addresses are refused whatever the settings say";
    private const string Metadata = "cloud metadata services are refused whatever the settings say";

    private static readonly (IPNetwork Network, string Reason)[] AlwaysRefused =
    [
        (IPNetwork.Parse("0.0.0.0/8"), Unspecified),
        (IPNetwork.Parse("169.254.0.0/16"), LinkLocal),
        (IPNetwork.Parse("224.0.0.0/4"), Multicast),
        (IPNetwork.Parse("240.0.0.0/4"), Reserved),
        (IPNetwork.Parse("::/128"), Unspecified),
        (IPNetwork.Parse("fe80::/10"), LinkLocal),
        (IPNetwork.Parse("ff00::/8"), Multicast),
        (IPNetwork.Parse("fd00:ec2::254/128"), Metadata)
    ];

    // IPv6 addresses that lead to an IPv4 address written inside them.
    private static readonly IPNetwork Ipv4Compatible = IPNetwork.Parse("::/96");
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");

    private readonly IPNetwork[] _allowed;
    private readonly IPNetwork[] _denied;

    /// <summary>Reads the lists; an entry that is not an address or a network throws, which stops startup.</summary>
    public DaemonAddressPolicy(DaemonConfig config)
    {
        _allowed = Networks(config.AllowedNetworks, "Daemon.AllowedNetworks");
        _denied = Networks(config.DeniedNetworks, "Daemon.DeniedNetworks");
    }

    /// <summary>
    /// Why a node cannot have this address, in words meant for the administrator, or null when it
    /// can. A host name is not judged here: what it resolves to can change at any time, so its
    /// addresses are judged on every connection.
    /// </summary>
    public string? Check(string address) =>
        IPAddress.TryParse(address, out var ip) && Refusal(ip) is { } reason
            ? $"The address {Plain(ip)} is not allowed: {reason}."
            : null;

    /// <summary>Why the panel does not connect to this address, or null when it does.</summary>
    public string? Refusal(IPAddress address)
    {
        var plain = Plain(address);
        var inner = CarriedIpv4(plain);

        foreach (var (network, reason) in AlwaysRefused)
        {
            if (network.Contains(plain) || (inner != null && network.Contains(inner))) return reason;
        }

        if (_denied.Any(n => n.Contains(plain) || (inner != null && n.Contains(inner))))
            return "it is in Daemon.DeniedNetworks";

        // Only the address itself counts here: an IPv4 network on the list does not let in the
        // gateways and tunnels that may lead to it.
        if (_allowed.Length > 0 && !_allowed.Any(n => n.Contains(plain)))
            return "it is not in Daemon.AllowedNetworks";

        return null;
    }

    /// <summary>
    /// The address without the ways of writing it that hide what it is: an IPv4 address mapped into
    /// IPv6 (<c>::ffff:10.0.0.5</c>) as IPv4, and an IPv6 address without its zone (<c>%eth0</c>).
    /// </summary>
    private static IPAddress Plain(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(address.GetAddressBytes()) : address;
    }

    /// <summary>The IPv4 address that an IPv4-compatible, NAT64 or 6to4 address leads to, or null for any other.</summary>
    private static IPAddress? CarriedIpv4(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (SixToFour.Contains(address)) return new IPAddress(bytes[2..6]);
        // ::1 is in the range of IPv4-compatible addresses but is the loopback address.
        if (Nat64.Contains(address) || (Ipv4Compatible.Contains(address) && !IPAddress.IsLoopback(address)))
            return new IPAddress(bytes[12..16]);
        return null;
    }

    private static IPNetwork[] Networks(string? value, string setting)
    {
        var (addresses, networks) = NetworkList.Parse(value, setting, fullIpv4Only: true);
        return addresses.Select(Plain)
            .Select(a => new IPNetwork(a, a.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
            .Concat(networks.Select(Plain))
            .ToArray();
    }

    /// <summary>A network of mapped addresses as the IPv4 network it is, since addresses are compared that way.</summary>
    private static IPNetwork Plain(IPNetwork network) =>
        network.BaseAddress.IsIPv4MappedToIPv6 && network.PrefixLength >= 96
            ? new IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96)
            : network;
}
