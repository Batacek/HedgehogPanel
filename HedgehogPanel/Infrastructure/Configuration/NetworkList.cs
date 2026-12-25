using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace HedgehogPanel.Infrastructure.Configuration;

/// <summary>
/// Reads settings that list addresses and CIDR networks separated by semicolons, such as
/// <c>10.0.0.5;172.18.0.0/16</c>. Anything else in one stops startup with an error that names
/// the setting.
/// </summary>
public static class NetworkList
{
    /// <param name="value">The setting's value; empty gives empty lists.</param>
    /// <param name="setting">What the setting is called, for the error.</param>
    /// <param name="fullIpv4Only">
    /// Refuse IPv4 addresses that are not four plain decimal numbers. .NET reads <c>192.168/16</c>
    /// as 192.0.0.0/16 and <c>010.0.0.0/8</c> as 8.0.0.0/8, so a list would silently mean another network.
    /// </param>
    public static (IPAddress[] Addresses, IPNetwork[] Networks) Parse(string? value, string setting, bool fullIpv4Only = false)
    {
        var entries = (value ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (fullIpv4Only && entries.FirstOrDefault(e => !IsFullyWritten(e.Split('/')[0])) is { } unclear)
        {
            throw new InvalidOperationException(
                $"{setting} contains '{unclear}'. Write IPv4 addresses as four decimal numbers without leading zeros, such as 192.168.0.0/16.");
        }

        var addresses = entries.Where(e => !e.Contains('/')).Select(e => ParseAddress(e, setting)).ToArray();
        var networks = entries.Where(e => e.Contains('/')).Select(e => ParseNetwork(e, setting)).ToArray();
        return (addresses, networks);
    }

    private static IPAddress ParseAddress(string entry, string setting) =>
        IPAddress.TryParse(entry, out var address)
            ? address
            : throw new InvalidOperationException(
                $"{setting} contains '{entry}', which is not an IP address or a CIDR network.");

    private static IPNetwork ParseNetwork(string entry, string setting)
    {
        if (entry.IndexOf('/') > 0 && IPNetwork.TryParse(entry, out var network))
        {
            return network;
        }

        throw new InvalidOperationException(
            $"{setting} contains '{entry}', which is not a valid CIDR network such as 10.0.0.0/8.");
    }

    // Text that is no address at all is left to the parsing, which has a clearer error for it.
    private static bool IsFullyWritten(string address) =>
        !IPAddress.TryParse(address, out var parsed)
        || parsed.AddressFamily != AddressFamily.InterNetwork
        || parsed.ToString() == address;
}
