using System;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public class PanelModeTests
{
    [Theory]
    [InlineData(null, true, PanelMode.Demo)]
    [InlineData("", true, PanelMode.Demo)]
    [InlineData(null, false, PanelMode.Production)]
    [InlineData("  ", false, PanelMode.Production)]
    public void WithoutASetting_DevelopmentIsADemoAndAnythingElseProduction(string? configured, bool isDevelopment, PanelMode expected)
    {
        Assert.Equal(expected, PanelModeProvider.Resolve(configured, isDevelopment));
    }

    [Theory]
    [InlineData("Production", true, PanelMode.Production)]
    [InlineData("prod", true, PanelMode.Production)]
    [InlineData("Demo", false, PanelMode.Demo)]
    [InlineData(" DEMO ", false, PanelMode.Demo)]
    public void TheSetting_Wins(string configured, bool isDevelopment, PanelMode expected)
    {
        Assert.Equal(expected, PanelModeProvider.Resolve(configured, isDevelopment));
    }

    [Fact]
    public void AnUnknownMode_StopsStartup()
    {
        Assert.Throws<InvalidOperationException>(() => PanelModeProvider.Resolve("staging", false));
    }
}
