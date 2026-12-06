using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class UsernamePolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("<script>")]
    public void Check_RefusesMissingOrOddUsernames(string? username)
    {
        Assert.NotNull(UsernamePolicy.Check(username));
    }

    [Fact]
    public void Check_RefusesUsernamesOverTheLimit()
    {
        Assert.NotNull(UsernamePolicy.Check(new string('a', UsernamePolicy.MaxLength + 1)));
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("jane.doe-2_x")]
    [InlineData("  trimmed  ")]
    public void Check_AcceptsUsernamesTheLoginFormAccepts(string username)
    {
        Assert.Null(UsernamePolicy.Check(username));
    }
}
