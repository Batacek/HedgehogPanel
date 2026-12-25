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
