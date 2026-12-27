using System;
using System.Linq;
using System.Text;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

/// <summary>The codes of authenticator apps, against the published test vectors.</summary>
public class TotpTests
{
    // The key of RFC 4226 and of the SHA-1 vectors in RFC 6238.
    private static readonly byte[] Rfc = Encoding.ASCII.GetBytes("12345678901234567890");
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 10, TimeSpan.Zero);

    [Theory]
    // RFC 6238, appendix B. It lists eight digits; six-digit codes are the last six of them.
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1111111111, "14050471")]
    [InlineData(1234567890, "89005924")]
    [InlineData(2000000000, "69279037")]
    [InlineData(20000000000, "65353130")]
    public void Codes_AreThoseOfRfc6238(long unixTime, string eightDigits)
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(unixTime);

        Assert.Equal(eightDigits[2..], Totp.CodeAt(Rfc, Totp.StepAt(time)));
        Assert.Equal(Totp.StepAt(time), Totp.FindStep(Rfc, eightDigits[2..], time));
    }

    [Fact]
    public void Codes_AreThoseOfRfc4226()
    {
        // Appendix D, counters 0 to 9.
        string[] expected = ["755224", "287082", "359152", "969429", "338314", "254676", "287922", "162583", "399871", "520489"];

        Assert.Equal(expected, Enumerable.Range(0, 10).Select(step => Totp.CodeAt(Rfc, step)));
    }

    [Theory]
    [InlineData(-2, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void ACode_IsAcceptedOneStepBeforeAndAfter_AndNoMore(int steps, bool accepted)
    {
        var step = Totp.StepAt(Now) + steps;

        Assert.Equal(accepted ? step : null, Totp.FindStep(Rfc, Totp.CodeAt(Rfc, step), Now));
    }

    [Fact]
    public void AStep_ChangesEvery30Seconds()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        Assert.Equal(Totp.StepAt(start), Totp.StepAt(start.AddSeconds(29)));
        Assert.Equal(Totp.StepAt(start) + 1, Totp.StepAt(start.AddSeconds(30)));
    }

    [Fact]
    public void ACodeOfAnotherSecret_IsWrong()
    {
        // One of a few thousand pairs of secrets would share a code by chance; these do not.
        Assert.Null(Totp.FindStep(Encoding.ASCII.GetBytes("abcdefghijklmnopqrst"), Totp.CodeAt(Rfc, Totp.StepAt(Now)), Now));
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("000000", "000000")]
    [InlineData("12345", null)]
    [InlineData("1234567", null)]
    [InlineData("12345a", null)]
    [InlineData("-12345", null)]
    [InlineData("１２３４５６", null)] // digits, but not those of a code
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlySixDigits_CanBeACode(string? typed, string? code)
    {
        Assert.Equal(code, Totp.Read(typed));
    }

    [Theory]
    // RFC 4648, section 10, without the padding.
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_IsThatOfRfc4648(string text, string expected)
    {
        Assert.Equal(expected, Totp.ToBase32(Encoding.ASCII.GetBytes(text)));
    }

    [Fact]
    public void ASecret_Has160RandomBits_AndSurvivesBeingShown()
    {
        var secret = Totp.NewSecret();

        Assert.Equal(20, secret.Length);
        Assert.NotEqual(secret, Totp.NewSecret());
        Assert.Equal(32, Totp.ToBase32(secret).Length);
        Assert.Equal(secret, TestTwoFactor.FromBase32(Totp.ToBase32(secret)));
    }

    [Theory]
    [InlineData("panel.example.com", "Hedgehog%20Panel:alice%40panel.example.com")]
    // Apps split the label at the first colon.
    [InlineData("[::1]", "Hedgehog%20Panel:alice")]
    [InlineData(null, "Hedgehog%20Panel:alice")]
    public void TheQrCode_NamesThePanelAndTheAccount(string? host, string label)
    {
        Assert.Equal($"otpauth://totp/{label}?secret={Totp.ToBase32(Rfc)}&issuer=Hedgehog%20Panel", Totp.SetupUri(Rfc, "alice", host));
    }
}
