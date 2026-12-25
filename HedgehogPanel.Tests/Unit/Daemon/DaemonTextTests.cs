using HedgehogPanel.Infrastructure.Daemon;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Daemon;

public class DaemonTextTests
{
    [Theory]
    [InlineData("2.0.0")]
    [InlineData("0.1.0-rc.1+build.5")]
    [InlineData("")]
    public void Version_LeavesOrdinaryVersionsAlone(string version)
    {
        Assert.Equal(version, DaemonText.Version(version));
    }

    [Fact]
    public void Detail_LeavesOrdinaryTextAlone()
    {
        const string detail = "Spojení selhalo: přístup odepřen (code 7) – 🦔";

        Assert.Equal(detail, DaemonText.Detail(detail));
    }

    [Fact]
    public void MissingText_IsEmpty()
    {
        Assert.Equal(string.Empty, DaemonText.Version(null));
        Assert.Equal(string.Empty, DaemonText.Detail(null));
    }

    [Fact]
    public void Version_IsCutTo64Characters()
    {
        Assert.Equal(new string('1', 64), DaemonText.Version(new string('1', 64)));
        Assert.Equal(new string('1', 64), DaemonText.Version(new string('1', 100_000)));
    }

    [Fact]
    public void Detail_IsCutTo400Characters()
    {
        Assert.Equal(new string('x', 400), DaemonText.Detail(new string('x', 400)));
        Assert.Equal(new string('x', 400), DaemonText.Detail(new string('x', 100_000)));
    }

    [Theory]
    [InlineData("a\r\nb\tc\0d", "abcd")]            // line breaks, tab, NUL
    [InlineData("a\u001b[31mb\u007fc", "a[31mbc")]  // terminal escape, DEL
    [InlineData("a\u0085b\u009bc", "abc")]          // C1 controls
    [InlineData("a\u2028b\u2029c", "abc")]          // line and paragraph separators
    [InlineData("a\u202eb\u2066c\u200bd", "abcd")]  // text direction, zero-width space
    public void ControlCharacters_AreRemoved(string value, string expected)
    {
        Assert.Equal(expected, DaemonText.Version(value));
        Assert.Equal(expected, DaemonText.Detail(value));
    }

    [Fact]
    public void RemovedCharacters_DoNotCountTowardsTheLength()
    {
        Assert.Equal("2.0.0", DaemonText.Version(new string('\n', 1000) + "2.0.0"));
    }

    [Fact]
    public void ACharacterOfTwoUnitsAtTheLimit_IsLeftOutWhole()
    {
        var cut = DaemonText.Version(new string('a', 63) + "🦔tail");

        Assert.Equal(new string('a', 63), cut);
    }

    [Fact]
    public void ACharacterOfTwoUnitsWithinTheLimit_IsKeptWhole()
    {
        var cut = DaemonText.Version(new string('a', 62) + "🦔tail");

        Assert.Equal(new string('a', 62) + "🦔", cut);
    }

    [Fact]
    public void HalfOfACharacter_IsReplaced()
    {
        Assert.Equal("a\ufffdb", DaemonText.Detail("a\ud83eb"));
    }
}
