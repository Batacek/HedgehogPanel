using Xunit;
using System;
using System.Reflection;
using HedgehogPanel.API.Auth;

namespace HedgehogPanel.Tests.Unit.Auth;

/// <summary>How the login endpoint formats the remaining lockout time (mm:ss).</summary>
public class LockoutTimeFormatTests
{
    [Fact]
    public void FormatTime_WithPositiveTimeSpan_ReturnsFormattedString()
    {
        // Arrange
        var span = TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(30));

        // Act
        var result = InvokeFormatTime(span);

        // Assert
        Assert.Equal("05:30", result);
    }

    [Fact]
    public void FormatTime_WithZeroTimeSpan_ReturnsZeroString()
    {
        // Arrange
        var span = TimeSpan.Zero;

        // Act
        var result = InvokeFormatTime(span);

        // Assert
        Assert.Equal("00:00", result);
    }

    [Fact]
    public void FormatTime_WithNegativeTimeSpan_ReturnsZeroString()
    {
        // Arrange
        var span = TimeSpan.FromMinutes(-5);

        // Act
        var result = InvokeFormatTime(span);

        // Assert
        Assert.Equal("00:00", result);
    }

    [Fact]
    public void FormatTime_WithLargeTimeSpan_ReturnsFormattedString()
    {
        // Arrange
        var span = TimeSpan.FromMinutes(125).Add(TimeSpan.FromSeconds(45));

        // Act
        var result = InvokeFormatTime(span);

        // Assert
        Assert.Equal("125:45", result);
    }

    [Fact]
    public void FormatTime_WithOnlySeconds_ReturnsFormattedString()
    {
        // Arrange
        var span = TimeSpan.FromSeconds(45);

        // Act
        var result = InvokeFormatTime(span);

        // Assert
        Assert.Equal("00:45", result);
    }

    private string InvokeFormatTime(TimeSpan span)
    {
        var method = typeof(AuthEndpoints).GetMethod("FormatTime", BindingFlags.NonPublic | BindingFlags.Static);
        return (string)method!.Invoke(null, new object[] { span })!;
    }
}
