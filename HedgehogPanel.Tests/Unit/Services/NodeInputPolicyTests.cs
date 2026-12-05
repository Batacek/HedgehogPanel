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
}
