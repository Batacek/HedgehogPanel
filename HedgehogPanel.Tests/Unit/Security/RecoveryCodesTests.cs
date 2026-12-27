using System;
using System.Linq;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

public class RecoveryCodesTests
{
    private static readonly Guid Alice = Guid.NewGuid();

    [Fact]
    public void ASet_HasTenDifferentCodes_Of80BitsEach()
    {
        var codes = RecoveryCodes.NewSet();

        Assert.Equal(10, codes.Distinct().Count());
        // 16 characters out of 32.
        Assert.All(codes, code => Assert.Matches("^([A-HJ-NP-Z2-9]{4}-){3}[A-HJ-NP-Z2-9]{4}$", code));
        Assert.Empty(codes.Intersect(RecoveryCodes.NewSet()));
    }

    [Theory]
    [InlineData("ABCD-EFGH-JKLM-2345", "ABCDEFGHJKLM2345")]
    [InlineData("  abcd efgh jklm 2345 ", "ABCDEFGHJKLM2345")]
    [InlineData("ABCDEFGHJKLM234", null)]
    [InlineData("ABCDEFGHJKLM23456", null)]
    [InlineData("ABCDEFGHJKLM2340", null)] // no zero
    [InlineData("123456", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ACode_IsReadHoweverItIsWritten(string? typed, string? code)
    {
        Assert.Equal(code, RecoveryCodes.Read(typed));
    }

    [Fact]
    public void AHash_IsTheSameHoweverTheCodeIsWritten_AndAnotherOneForAnotherAccount()
    {
        var hash = RecoveryCodes.HashOf(Alice, "ABCD-EFGH-JKLM-2345");

        Assert.Equal(64, hash.Length);
        Assert.Equal(hash, RecoveryCodes.HashOf(Alice, "abcdefghjklm2345"));
        Assert.NotEqual(hash, RecoveryCodes.HashOf(Guid.NewGuid(), "ABCD-EFGH-JKLM-2345"));
        Assert.Throws<ArgumentException>(() => RecoveryCodes.HashOf(Alice, "nonsense"));
    }
}
