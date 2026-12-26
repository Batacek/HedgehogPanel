using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class NodeInputPolicyTests
{
    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("2001:db8::1")]
    [InlineData("[2001:db8::1]")]
    [InlineData("node-1.example.com")]
    [InlineData("daemon")]
    [InlineData("dev.taildeb141.ts.net")]
    public void Check_AcceptsAddressesTheDaemonCanBeDialledAt(string address)
    {
        Assert.Null(NodeInputPolicy.Check("node", address, 50051, null));
    }

    [Theory]
    [InlineData("http://10.0.0.5")]
    [InlineData("10.0.0.5:50051")]
    [InlineData("10.0.0.5/path")]
    [InlineData("user@10.0.0.5")]
    [InlineData("bad_host")]
    [InlineData("-leading-hyphen.example")]
    [InlineData("10.0.5")]
    [InlineData("999.1.1.1")]
    [InlineData("two words")]
    public void Check_RefusesAddressesThatAreNotAPlainHost(string address)
    {
        Assert.NotNull(NodeInputPolicy.Check("node", address, 50051, null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Check_RefusesPortsOutsideTheRange(int port)
    {
        Assert.NotNull(NodeInputPolicy.Check("node", "10.0.0.5", port, null));
    }

    [Fact]
    public void Check_RefusesMissingAndOverlongValues()
    {
        Assert.NotNull(NodeInputPolicy.Check(null, "10.0.0.5", 50051, null));
        Assert.NotNull(NodeInputPolicy.Check("node", "  ", 50051, null));
        Assert.NotNull(NodeInputPolicy.Check(new string('n', NodeInputPolicy.MaxNameLength + 1), "10.0.0.5", 50051, null));
        Assert.NotNull(NodeInputPolicy.Check("node", "10.0.0.5", 50051, new string('d', NodeInputPolicy.MaxDescriptionLength + 1)));
    }

    [Theory]
    [MemberData(nameof(TextPolicyTests.BadInAnyName), MemberType = typeof(TextPolicyTests))]
    public void Check_RefusesNamesWithControlCharactersOrLineBreaks(string name)
    {
        Assert.StartsWith("Node name", NodeInputPolicy.Check(name, "10.0.0.5", 50051, null));
    }

    [Theory]
    [MemberData(nameof(TextPolicyTests.Good), MemberType = typeof(TextPolicyTests))]
    public void Check_AcceptsNamesInAnyScript(string name)
    {
        Assert.Null(NodeInputPolicy.Check(name, "10.0.0.5", 50051, name));
    }

    [Fact]
    public void Check_JudgesTextAsItIsStored()
    {
        Assert.Null(NodeInputPolicy.Check(" node\n", "10.0.0.5", 50051, "first line\r\nsecond line\r\n"));
        Assert.Null(NodeInputPolicy.Check(new string('n', NodeInputPolicy.MaxNameLength), "10.0.0.5", 50051, new string('d', NodeInputPolicy.MaxDescriptionLength)));
        Assert.Equal("Node name is required.", NodeInputPolicy.Check("\u200b", "10.0.0.5", 50051, null));
        Assert.StartsWith("Description", NodeInputPolicy.Check("node", "10.0.0.5", 50051, "a\0b"));
    }

    [Theory]
    [InlineData("fe80::1%eth0")]
    [InlineData("fe80::1%3")]
    [InlineData("[fe80::1%br-1234567890ab]")]
    [InlineData("fe80::1%Ethernet_32769")]
    public void Check_AcceptsZones(string address)
    {
        Assert.Null(NodeInputPolicy.Check("node", address, 50051, null));
    }

    [Fact]
    public void Check_RefusesZonesNoInterfaceHas()
    {
        Assert.Null(NodeInputPolicy.Check("node", "fe80::1%" + new string('z', NodeInputPolicy.MaxZoneLength), 50051, null));
        foreach (var zone in new[] { new string('z', NodeInputPolicy.MaxZoneLength + 1), "eth0\0", "eth0\nx", "a b", "\u001b[31m", "\u202eeth0" })
            Assert.StartsWith("The zone", NodeInputPolicy.Check("node", "fe80::1%" + zone, 50051, null));
    }

    [Fact]
    public void Check_RefusesOverlongAddresses()
    {
        // .NET reads any number of leading zeros in an IPv4 address.
        Assert.Equal("Node address must not exceed 253 characters.",
            NodeInputPolicy.Check("node", new string('0', NodeInputPolicy.MaxAddressLength) + "12.0.0.1", 50051, null));
    }

    [Theory]
    [InlineData(" 10.0.0.5 ", "10.0.0.5")]
    [InlineData("[2001:db8::1]", "2001:db8::1")]
    [InlineData("node.example.com", "node.example.com")]
    public void NormalizeAddress_TrimsAndDropsBrackets(string input, string expected)
    {
        Assert.Equal(expected, NodeInputPolicy.NormalizeAddress(input));
    }

    [Theory]
    [InlineData("node.example.com", "Node.Example.COM")]
    [InlineData("127.0.0.1", "0177.0.0.1")]
    [InlineData("fd00::1", "FD00:0:0:0:0:0:0:1")]
    [InlineData("fd00::1%eth0", "fd00::1%eth0")]
    public void IsSameAddress_SeesThroughTheWayAnAddressIsWritten(string first, string second)
    {
        Assert.True(NodeInputPolicy.IsSameAddress(first, second));
        Assert.True(NodeInputPolicy.IsSameAddress(second, first));
    }

    [Theory]
    [InlineData("node.example.com", "node.example.net")]
    [InlineData("node.example.com", "node.example.com.")]
    [InlineData("10.0.0.1", "10.0.0.2")]
    [InlineData("10.0.0.1", "010.0.0.1")]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData("fd00::1%eth0", "fd00::1%ETH0")]
    [InlineData("fd00::1%eth0", "fd00::1")]
    public void IsSameAddress_TellsDifferentAddressesApart(string first, string second)
    {
        Assert.False(NodeInputPolicy.IsSameAddress(first, second));
        Assert.False(NodeInputPolicy.IsSameAddress(second, first));
    }
}
