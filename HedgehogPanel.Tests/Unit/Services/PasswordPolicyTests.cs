using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class PasswordPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1234567")]
    public void Check_RefusesMissingOrShortPasswords(string? password)
    {
        Assert.NotNull(PasswordPolicy.Check(password));
    }

    [Fact]
    public void Check_RefusesPasswordsOverTheLimit()
    {
        Assert.NotNull(PasswordPolicy.Check(new string('a', PasswordPolicy.MaxLength + 1)));
    }

    [Theory]
    [InlineData("12345678")]
    [InlineData("a perfectly fine passphrase")]
    public void Check_AcceptsPasswordsWithinTheLimits(string password)
    {
        Assert.Null(PasswordPolicy.Check(password));
    }

    [Fact]
    public void Check_AcceptsAPasswordAtTheLimit()
    {
        Assert.Null(PasswordPolicy.Check(new string('a', PasswordPolicy.MaxLength)));
    }
}
