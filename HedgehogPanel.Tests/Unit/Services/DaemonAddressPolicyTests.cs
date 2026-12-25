using System;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Which addresses the panel may connect to for daemons, however they are written.</summary>
public class DaemonAddressPolicyTests
{
    private static DaemonAddressPolicy Policy(string allowed = "", string denied = "") =>
        new(new DaemonConfig { AllowedNetworks = allowed, DeniedNetworks = denied });

    // Everything a setting could do to let an address in.
    private static readonly DaemonAddressPolicy AllowsEverything = Policy(allowed: "0.0.0.0/0;::/0");

    [Theory]
    // Unspecified
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("::")]
    [InlineData("[::]")]
    [InlineData("0:0:0:0:0:0:0:0")]
    // Link-local, with the metadata service
    [InlineData("169.254.169.254")]
    [InlineData("169.254.0.1")]
    [InlineData("0251.0376.0251.0376")]
    [InlineData("0xa9.0xfe.0xa9.0xfe")]
    [InlineData("0xA9.254.0251.254")]
    [InlineData("fe80::1")]
    [InlineData("[fe80::1]")]
    [InlineData("fe80::1%1")]
    [InlineData("fe80::1%no-such-interface")]
    [InlineData("febf::1")]
    // Multicast, reserved and broadcast
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("ff02::1")]
    [InlineData("ff05::2%1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("0xff.0xff.0xff.0xff")]
    // Metadata over IPv6
    [InlineData("fd00:ec2::254")]
    [InlineData("FD00:0EC2:0:0:0:0:0:254")]
    // IPv4 inside IPv6: mapped, compatible, NAT64, 6to4
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("[::ffff:a9fe:a9fe]")]
    [InlineData("0:0:0:0:0:ffff:a9fe:a9fe")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::ffff:224.0.0.1")]
    [InlineData("::ffff:169.254.169.254%1")]
    [InlineData("::169.254.169.254")]
    [InlineData("::a9fe:a9fe")]
    [InlineData("64:ff9b::169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("64:ff9b::0.0.0.0")]
    [InlineData("64:ff9b::255.255.255.255")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("2002:e000:0001::")]
    [InlineData("[2002:a9fe:a9fe::]")]
    public void SomeAddresses_AreRefusedWhateverTheSettingsSay(string address)
    {
        var refusal = Policy().Check(address);

        Assert.NotNull(refusal);
        Assert.Contains("is not allowed", refusal);
        Assert.Contains("whatever the settings say", refusal);
        Assert.Equal(refusal, AllowsEverything.Check(address));
        Assert.NotNull(Policy(allowed: "169.254.0.0/16;fe80::/10;::ffff:0:0/96;64:ff9b::/96;2002::/16;fd00:ec2::254").Check(address));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.3.4")]
    [InlineData("192.168.1.10")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("fd7a:115c:a1e0::1")]
    [InlineData("fd00::1%1")]
    [InlineData("203.0.113.7")]
    [InlineData("2001:db8::1")]
    [InlineData("169.253.255.255")]
    [InlineData("169.255.0.1")]
    [InlineData("223.255.255.255")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("::10.0.0.5")]
    [InlineData("64:ff9b::10.0.0.5")]
    [InlineData("2002:a00:5::1")]
    public void EverythingElse_IsAllowedByDefault(string address)
    {
        Assert.Null(Policy().Check(address));
    }

    [Theory]
    [InlineData("metadata.google.internal")]
    [InlineData("localhost")]
    [InlineData("169.254.169.254.example.com")]
    public void AHostName_IsNotJudgedHere(string address)
    {
        Assert.Null(Policy(allowed: "10.0.0.0/8").Check(address));
    }

    [Fact]
    public void AnAllowList_LetsInOnlyWhatIsOnIt()
    {
        var policy = Policy(allowed: "10.0.0.0/8; 192.168.1.10 ,fd7a:115c:a1e0::/48;::1");

        Assert.Null(policy.Check("10.20.30.40"));
        Assert.Null(policy.Check("::ffff:10.20.30.40"));
        Assert.Null(policy.Check("192.168.1.10"));
        Assert.Null(policy.Check("fd7a:115c:a1e0::5"));
        Assert.Null(policy.Check("fd7a:115c:a1e0::5%1"));
        Assert.Null(policy.Check("::1"));

        foreach (var other in new[] { "192.168.1.11", "127.0.0.1", "203.0.113.7", "fd7a:115c:a1e1::5", "::2.2.2.2" })
        {
            Assert.Contains("Daemon.AllowedNetworks", policy.Check(other));
        }
    }

    [Fact]
    public void AnIpv4NetworkOnTheAllowList_DoesNotLetInTheGatewaysThatMayLeadToIt()
    {
        var policy = Policy(allowed: "10.0.0.0/8");

        Assert.Contains("Daemon.AllowedNetworks", policy.Check("64:ff9b::10.0.0.5"));
        Assert.Contains("Daemon.AllowedNetworks", policy.Check("2002:a00:5::1"));
        Assert.Contains("Daemon.AllowedNetworks", policy.Check("::10.0.0.5"));
        Assert.Null(Policy(allowed: "64:ff9b::/96").Check("64:ff9b::10.0.0.5"));
    }

    [Fact]
    public void ADenyList_RefusesWhatIsOnIt_InEveryNotation()
    {
        var policy = Policy(denied: "10.0.0.0/8;fd00::5;100.100.100.200");

        foreach (var address in new[]
                 {
                     "10.0.0.5", "012.0.0.5", "::ffff:10.0.0.5", "::10.0.0.5", "64:ff9b::a00:5", "2002:a00:5::1",
                     "fd00::5", "fd00::5%1", "FD00:0:0:0:0:0:0:5", "100.100.100.200"
                 })
        {
            Assert.Contains("Daemon.DeniedNetworks", policy.Check(address));
        }

        Assert.Null(policy.Check("192.168.1.10"));
        Assert.Null(policy.Check("fd00::6"));
        Assert.Null(policy.Check("127.0.0.1"));
    }

    [Fact]
    public void MappedNetworksOnAList_MeanTheIpv4NetworkTheyAre()
    {
        Assert.NotNull(Policy(denied: "::ffff:10.0.0.0/104").Check("10.1.2.3"));
        Assert.NotNull(Policy(denied: "::ffff:10.1.2.3").Check("10.1.2.3"));
        Assert.Null(Policy(allowed: "::ffff:10.0.0.0/104").Check("10.1.2.3"));
        Assert.NotNull(Policy(allowed: "::ffff:10.0.0.0/104").Check("11.1.2.3"));
    }

    [Fact]
    public void Denying_WinsOverAllowing()
    {
        var policy = Policy(allowed: "10.0.0.0/8", denied: "10.0.0.0/24");

        Assert.Contains("Daemon.DeniedNetworks", policy.Check("10.0.0.5"));
        Assert.Null(policy.Check("10.0.1.5"));

        // Also when the lists are the same, or the allowed entry is the narrower one.
        Assert.Contains("Daemon.DeniedNetworks", Policy(allowed: "10.0.0.5", denied: "10.0.0.0/8").Check("10.0.0.5"));
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/x")]
    [InlineData("10.0.0.0/255.0.0.0")]
    [InlineData("example.com/8")]
    [InlineData("/8")]
    [InlineData("10.0.0.5;nonsense")]
    // .NET would read these as another network than the one meant.
    [InlineData("192.168/16")]
    [InlineData("10/8")]
    [InlineData("010.0.0.0/8")]
    [InlineData("0x0a.0.0.1")]
    [InlineData("127.1")]
    public void AnInvalidEntry_IsAnErrorThatNamesTheSetting(string value)
    {
        var allowed = Assert.Throws<InvalidOperationException>(() => Policy(allowed: value));
        var denied = Assert.Throws<InvalidOperationException>(() => Policy(denied: value));

        Assert.Contains("Daemon.AllowedNetworks", allowed.Message);
        Assert.Contains("Daemon.DeniedNetworks", denied.Message);
    }

    [Fact]
    public void TheMessage_NamesTheAddressThatWasMeant()
    {
        Assert.StartsWith("The address 169.254.169.254 is not allowed: ", Policy().Check("0251.0376.0251.0376"));
        Assert.StartsWith("The address 169.254.169.254 is not allowed: ", Policy().Check("::ffff:a9fe:a9fe"));
    }
}
