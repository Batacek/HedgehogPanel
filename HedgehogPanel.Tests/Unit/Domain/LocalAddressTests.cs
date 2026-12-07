using System.Collections.Generic;
using System.Linq;
using HedgehogPanel.Domain.Addressing;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Domain;

public class LocalAddressTests
{
    private static IReadOnlyList<LocalIdReference> Parse(string input)
    {
        Assert.True(LocalAddress.TryParse(input, out var candidates, out var error), error);
        return candidates;
    }

    private static string Refused(string? input)
    {
        Assert.False(LocalAddress.TryParse(input, out var candidates, out var error));
        Assert.Empty(candidates);
        Assert.False(string.IsNullOrEmpty(error));
        return error!;
    }

    private static AddressPart N(byte n) => AddressPart.Of(n);
    private static AddressPart L(string l) => AddressPart.Of(l);

    [Fact]
    public void OneNumber_IsMyServer() =>
        Assert.Equal(new[] { new LocalIdReference(null, N(22), null) }, Parse("22"));

    [Fact]
    public void TwoNumbers_AreLookedUpBothWays()
    {
        var candidates = Parse("22.3");

        Assert.Equal(new[]
        {
            new LocalIdReference(null, N(22), N(3)), // service 3 on my server 22
            new LocalIdReference(N(22), N(3), null)  // server 3 of user 22
        }, candidates);
    }

    [Fact]
    public void TwoNumbersEndingInZero_AreMyServerItself() =>
        Assert.Equal(new[] { new LocalIdReference(null, N(22), null) }, Parse("22.0"));

    [Fact]
    public void ThreeNumbers_AreUserServerService() =>
        Assert.Equal(new[] { new LocalIdReference(N(1), N(22), N(254)) }, Parse("1.22.254"));

    [Fact]
    public void ThreeNumbersEndingInZero_AreTheServerItself() =>
        Assert.Equal(new[] { new LocalIdReference(N(1), N(22), null) }, Parse("1.22.0"));

    [Fact]
    public void OneLabel_IsMyServer() =>
        Assert.Equal(new[] { new LocalIdReference(null, L("db1"), null) }, Parse("db1"));

    [Fact]
    public void TwoLabels_AreReadFromTheRight_BothWays()
    {
        var candidates = Parse("web.db1");

        Assert.Equal(new[]
        {
            new LocalIdReference(null, L("db1"), L("web")), // service web on my server db1
            new LocalIdReference(L("db1"), L("web"), null)  // server web of user db1
        }, candidates);
    }

    [Fact]
    public void ThreeLabels_AreServiceServerUser() =>
        Assert.Equal(new[] { new LocalIdReference(L("alice"), L("db1"), L("web")) }, Parse("web.db1.alice"));

    [Fact]
    public void ZeroInPlaceOfAServiceLabel_IsTheServerItself()
    {
        Assert.Equal(new[] { new LocalIdReference(L("alice"), L("db1"), null) }, Parse("0.db1.alice"));
        Assert.Equal(new[] { new LocalIdReference(null, L("db1"), null) }, Parse("0.db1"));
    }

    [Fact]
    public void Labels_AreCaseInsensitiveAndTrimmed() =>
        Assert.Equal(new[] { new LocalIdReference(L("alice"), L("db1"), L("web")) }, Parse("  WEB.Db1.ALICE "));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.2.3.4")]           // too many parts
    [InlineData("1..3")]              // empty part
    [InlineData(".1")]
    [InlineData("1.")]
    [InlineData("255")]               // reserved, like broadcast
    [InlineData("256")]
    [InlineData("0255")]
    [InlineData("-1")]
    [InlineData("0")]                 // 0 never stands for a server
    [InlineData("0.5")]
    [InlineData("1.0.3")]
    [InlineData("0.2.3")]
    [InlineData("web.5")]             // numbers and labels mixed
    [InlineData("5.db1.alice")]
    [InlineData("web.0.alice")]
    [InlineData("web.db1.0")]
    [InlineData("db_1")]
    [InlineData("web db")]
    [InlineData("web.db1;DROP TABLE users")]
    [InlineData("%")]
    public void NonAddresses_AreRefused(string? input) => Refused(input);

    [Fact]
    public void ControlCharactersInsideAnAddress_AreRefused() => Refused("db\u00001");

    [Fact]
    public void OverlongInput_IsRefusedBeforeItIsSplit()
    {
        var error = Refused(new string('a', LocalAddress.MaxLength + 1));
        Assert.Contains("at most", error);
    }

    [Fact]
    public void TheLongestAddress_IsAccepted()
    {
        var label = new string('a', LocalDn.MaxLength);
        Assert.Single(Parse($"{label}.{label}.{label}"));
    }

    [Fact]
    public void Format_WritesFullAddresses()
    {
        Assert.Equal("1.22.3", LocalAddress.FormatNumbers(1, 22, true, 3));
        Assert.Equal("1.22.0", LocalAddress.FormatNumbers(1, 22, false, null));
        Assert.Null(LocalAddress.FormatNumbers(null, 22, false, null));
        Assert.Null(LocalAddress.FormatNumbers(1, 22, true, null));
        Assert.Equal("web.db1.alice", LocalAddress.FormatLabels("alice", "db1", "web"));
        Assert.Equal("0.db1.alice", LocalAddress.FormatLabels("alice", "db1", null));
    }

    [Fact]
    public void FormattedAddresses_ReadBackToThemselves()
    {
        Assert.Equal(new LocalIdReference(N(1), N(22), N(3)), Parse(LocalAddress.FormatNumbers(1, 22, true, 3)!).Single());
        Assert.Equal(new LocalIdReference(L("alice"), L("db1"), null), Parse(LocalAddress.FormatLabels("alice", "db1", null)).Single());
    }
}
