using System;
using HedgehogPanel.Domain.Addressing;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Domain;

public class LocalDnTests
{
    [Theory]
    [InlineData("db1")]
    [InlineData("web-server")]
    [InlineData("a")]
    [InlineData("1a")]
    [InlineData("x123456789012345678901234567890123456789012345678901234567890ab")] // 63 characters
    public void IsValid_AcceptsLabels(string label) => Assert.True(LocalDn.IsValid(label));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123")] // would be taken for a number
    [InlineData("-web")]
    [InlineData("web-")]
    [InlineData("Web")]
    [InlineData("web.db")]
    [InlineData("web db")]
    [InlineData("web_db")]
    [InlineData("wéb")]
    [InlineData("web%")]
    [InlineData("web'; DROP TABLE users;--")]
    [InlineData("x1234567890123456789012345678901234567890123456789012345678901ab")] // 64 characters
    public void IsValid_RefusesWhatIsNotALabel(string? label) => Assert.False(LocalDn.IsValid(label));

    [Fact]
    public void Normalize_TrimsAndLowercases()
    {
        Assert.Equal("db1", LocalDn.Normalize("  DB1 "));
        Assert.Null(LocalDn.Normalize("d b"));
        Assert.Null(LocalDn.Normalize(null));
    }

    [Theory]
    [InlineData("localhost test2", "localhost-test2")]
    [InlineData("Šárka's  Server!", "sarka-s-server")]
    [InlineData("alice.bob", "alice-bob")]
    [InlineData("--web--", "web")]
    [InlineData("42", "server-42")]
    [InlineData("", "server")]
    [InlineData("!!!", "server")]
    [InlineData("日本", "server")]
    public void FromName_MakesAValidLabel(string name, string expected)
    {
        var label = LocalDn.FromName(name, "server");

        Assert.Equal(expected, label);
        Assert.True(LocalDn.IsValid(label));
    }

    [Fact]
    public void FromName_ShortensLongNames()
    {
        var label = LocalDn.FromName(new string('a', 100), "server");

        Assert.Equal(LocalDn.MaxLength, label.Length);
        Assert.True(LocalDn.IsValid(label));
    }

    [Fact]
    public void FromName_RefusesAnInvalidFallback() =>
        Assert.Throws<ArgumentException>(() => LocalDn.FromName("x", "Not Valid"));

    [Fact]
    public void WithSuffix_AppendsAndStaysWithinTheLimit()
    {
        Assert.Equal("web-2", LocalDn.WithSuffix("web", 2));

        var longLabel = new string('a', LocalDn.MaxLength);
        var suffixed = LocalDn.WithSuffix(longLabel, 12);
        Assert.Equal(LocalDn.MaxLength, suffixed.Length);
        Assert.EndsWith("-12", suffixed);
        Assert.True(LocalDn.IsValid(suffixed));
    }

    [Fact]
    public void WithSuffix_KeepsALetterWhenShorteningCutsItOff()
    {
        var digitsThenLetter = new string('1', LocalDn.MaxLength - 1) + "a";

        var suffixed = LocalDn.WithSuffix(digitsThenLetter, 2);

        Assert.True(LocalDn.IsValid(suffixed));
    }
}
