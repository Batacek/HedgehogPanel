using HedgehogPanel.Application.Services;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class PasswordPolicyTests
{
    private static PasswordPolicy Policy(int minLength = 12, PanelMode mode = PanelMode.Production)
    {
        var settings = new Mock<IPanelSettings>();
        settings.SetupGet(s => s.PasswordMinLength).Returns(minLength);
        var panelMode = new Mock<IPanelModeProvider>();
        panelMode.SetupGet(m => m.Mode).Returns(mode);
        return new PasswordPolicy(settings.Object, panelMode.Object);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(64)]
    public void TheMinimum_IsTheOneSetNow(int minLength)
    {
        var policy = Policy(minLength);

        Assert.Equal(minLength, policy.MinLength);
        Assert.Null(policy.Check("somebody", new string('a', minLength)));
        if (minLength > 1)
            Assert.Equal($"Password must be at least {minLength} characters long.", policy.Check("somebody", new string('a', minLength - 1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t \u00a0\n")]
    [InlineData("                    ")]
    public void AnEmptyOrBlankPassword_IsAlwaysRefused(string? password)
    {
        Assert.NotNull(Policy(minLength: 1).Check("somebody", password));
    }

    [Fact]
    public void APasswordOverTheLimit_IsAlwaysRefused_OneAtTheLimitIsNot()
    {
        Assert.Null(Policy(minLength: 1).Check("somebody", new string('a', PasswordPolicy.MaxLength)));
        Assert.NotNull(Policy(minLength: 1).Check("somebody", new string('a', PasswordPolicy.MaxLength + 1)));
    }

    [Theory]
    [InlineData("admin", "admin123")]
    [InlineData("Admin", "admin123")]
    [InlineData(" admin ", "admin123")]
    [InlineData("default_user", "user123")]
    [InlineData("DEFAULT_USER", "user123")]
    public void APublicDefaultPassword_IsRefusedForItsAccount_ButNotInADemo(string username, string password)
    {
        Assert.NotNull(Policy(minLength: 1).Check(username, password));
        Assert.Null(Policy(minLength: 1, PanelMode.Demo).Check(username, password));
    }

    [Theory]
    [InlineData("somebody", "admin123")]
    [InlineData("default_user", "admin123")]
    [InlineData("admin", "user123")]
    [InlineData("admin", "Admin123")]
    [InlineData("admin", "admin1234")]
    [InlineData(null, "admin123")]
    public void AnythingButTheExactPair_IsAcceptedWhenTheMinimumAllowsIt(string? username, string password)
    {
        Assert.Null(Policy(minLength: 7).Check(username, password));
        Assert.NotNull(Policy(minLength: 12).Check(username, password));
    }

    [Theory]
    [InlineData(1, "admin123")]
    [InlineData(12, "short1")]
    public void TheReason_DoesNotRepeatThePassword(int minLength, string password)
    {
        Assert.DoesNotContain(password, Policy(minLength).Check("admin", password)!);
    }
}
