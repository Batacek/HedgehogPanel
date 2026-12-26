using System;
using System.Net;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

/// <summary>What the per-client limits count a client's address by.</summary>
public class ClientNetworkTests
{
    private static readonly RateLimitConfig Off = new();
    private static RateLimitConfig Grouped(int prefix = 64) => new() { GroupIpv6Networks = true, Ipv6PrefixLength = prefix };

    private static string Key(string address, RateLimitConfig config) => ClientNetwork.KeyOf(IPAddress.Parse(address), config);

    [Theory]
    [InlineData("198.51.100.7")]
    [InlineData("2001:db8:1:2:3:4:5:6")]
    [InlineData("::ffff:198.51.100.7")]
    public void Off_EachAddressCountsAsItIs(string address)
    {
        Assert.Equal(IPAddress.Parse(address).ToString(), Key(address, Off));
    }

    [Fact]
    public void Off_IsTheDefault()
    {
        Assert.False(new RateLimitConfig().GroupIpv6Networks);
        Assert.Equal(64, new RateLimitConfig().Ipv6PrefixLength);
    }

    [Fact]
    public void Grouped_AddressesOfOneNetwork_ShareAKey()
    {
        var a = Key("2001:db8:1:2::1", Grouped());
        var b = Key("2001:db8:1:2:ffff:ffff:ffff:ffff", Grouped());
        var otherNetwork = Key("2001:db8:1:3::1", Grouped());

        Assert.Equal("2001:db8:1:2::/64", a);
        Assert.Equal(a, b);
        Assert.NotEqual(a, otherNetwork);
    }

    [Theory]
    [InlineData(48, "2001:db8:1:2::1", "2001:db8:1::/48")]
    [InlineData(56, "2001:db8:1:2ff::1", "2001:db8:1:200::/56")]
    [InlineData(60, "2001:db8:1:2ff::1", "2001:db8:1:2f0::/60")]
    [InlineData(128, "2001:db8:1:2::1", "2001:db8:1:2::1/128")]
    public void Grouped_ThePrefixLengthDecidesTheNetwork(int prefix, string address, string key)
    {
        Assert.Equal(key, Key(address, Grouped(prefix)));
    }

    [Fact]
    public void Grouped_IPv4CountsByAddress_AlsoWhenWrittenAsIPv6()
    {
        Assert.Equal("198.51.100.7", Key("198.51.100.7", Grouped()));
        Assert.Equal("198.51.100.7", Key("::ffff:198.51.100.7", Grouped()));
        Assert.NotEqual(Key("198.51.100.7", Grouped()), Key("198.51.100.8", Grouped()));
    }

    [Fact]
    public void Grouped_AScopeIsNotPartOfTheKey()
    {
        Assert.Equal(Key("fe80::1", Grouped()), Key("fe80::2%3", Grouped()));
    }

    [Fact]
    public void NoAddress_IsUnknown()
    {
        Assert.Equal("unknown", ClientNetwork.KeyOf((IPAddress?)null, Grouped()));
        Assert.Equal("unknown", ClientNetwork.KeyOf((string?)null, Grouped()));
        Assert.Equal("unknown", ClientNetwork.KeyOf(" ", Off));
    }

    [Fact]
    public void AddressesAsText_AreReadTheSameWay()
    {
        Assert.Equal("2001:db8:1:2::/64", ClientNetwork.KeyOf(" 2001:db8:1:2::abcd ", Grouped()));
        Assert.Equal("not-an-address", ClientNetwork.KeyOf("not-an-address", Grouped()));
    }

    [Theory]
    [InlineData(" 198.51.100.7 ", "198.51.100.7")]
    [InlineData("2001:DB8:1:2:0:0:0:abcd", "2001:db8:1:2::abcd")]
    [InlineData("::ffff:198.51.100.7", "::ffff:198.51.100.7")]
    [InlineData("10", null)] // .NET would read it as 0.0.0.10
    [InlineData("198.51.100", null)]
    [InlineData("0300.51.100.7", null)]
    [InlineData("198.51.100.7:5050", null)]
    [InlineData("198.51.100.7, 198.51.100.8", null)]
    [InlineData("198.51.100.0/24", null)]
    [InlineData("2001:db8:1:2::/64", null)]
    [InlineData("panel.example.com", null)]
    [InlineData("unknown", null)]
    public void ATypedAddress_HasToBeAnAddress(string text, string? key)
    {
        Assert.Equal(key, ClientNetwork.KeyOfTyped(text, Off));
    }

    [Theory]
    [InlineData("2001:db8:1:2::abcd", "2001:db8:1:2::/64")]
    [InlineData("2001:DB8:1:2::/64", "2001:db8:1:2::/64")] // as the audit log shows a lockout of the network
    [InlineData("198.51.100.7", "198.51.100.7")]
    [InlineData("2001:db8:1::/48", null)]
    [InlineData("198.51.100.7/32", null)]
    [InlineData("not-an-address", null)]
    public void Grouped_ATypedAddress_MayAlsoBeAGroupedNetwork(string text, string? key)
    {
        Assert.Equal(key, ClientNetwork.KeyOfTyped(text, Grouped()));
    }

    [Theory]
    [InlineData(31)]
    [InlineData(129)]
    [InlineData(0)]
    [InlineData(-64)]
    public void APrefixLengthOutOfRange_IsRefusedWhenGroupingIsOn(int prefix)
    {
        Assert.Throws<InvalidOperationException>(() => ClientNetwork.Validate(Grouped(prefix)));
        ClientNetwork.Validate(new RateLimitConfig { Ipv6PrefixLength = prefix }); // off: not used, not checked
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void APrefixLengthInRange_IsAccepted(int prefix)
    {
        ClientNetwork.Validate(Grouped(prefix));
    }
}
