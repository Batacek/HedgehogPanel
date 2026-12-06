using System;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

public class AesGcmSecretProtectorTests
{
    private readonly HedgehogPanel.Application.Services.ISecretProtector _protector = TestSecrets.Protector();

    [Fact]
    public void Protect_ThenUnprotect_GivesTheSecretBack()
    {
        var stored = _protector.Protect("daemon-token", "node-1");

        Assert.StartsWith(AesGcmSecretProtector.ProtectedPrefix, stored);
        Assert.DoesNotContain("daemon-token", stored);
        Assert.True(_protector.IsProtected(stored));
        Assert.Equal("daemon-token", _protector.Unprotect(stored, "node-1"));
    }

    [Fact]
    public void Protect_TheSameSecretTwice_GivesDifferentValues()
    {
        Assert.NotEqual(_protector.Protect("daemon-token", "node-1"), _protector.Protect("daemon-token", "node-1"));
    }

    [Fact]
    public void Unprotect_WithAnotherContext_Fails()
    {
        var stored = _protector.Protect("daemon-token", "node-1");

        Assert.Null(_protector.Unprotect(stored, "node-2"));
    }

    [Fact]
    public void Unprotect_AChangedValue_Fails()
    {
        var stored = _protector.Protect("daemon-token", "node-1");
        var bytes = Convert.FromBase64String(stored[AesGcmSecretProtector.ProtectedPrefix.Length..]);
        bytes[^1] ^= 0x01;
        var changed = AesGcmSecretProtector.ProtectedPrefix + Convert.ToBase64String(bytes);

        Assert.Null(_protector.Unprotect(changed, "node-1"));
    }

    [Theory]
    [InlineData("enc1:not-base64!")]
    [InlineData("enc1:AAAA")]
    public void Unprotect_AnUnreadableValue_Fails(string stored)
    {
        Assert.Null(_protector.Unprotect(stored, "node-1"));
    }

    [Fact]
    public void Unprotect_WithAnotherKey_Fails()
    {
        var stored = _protector.Protect("daemon-token", "node-1");
        var config = new HedgehogConfig();
        config.Security.SecretKey = Convert.ToBase64String(new byte[SecretKey.KeyBytes]);
        var otherKey = new SecretKey(config);
        otherKey.TryLoad();

        Assert.Null(new AesGcmSecretProtector(otherKey).Unprotect(stored, "node-1"));
    }

    [Fact]
    public void Unprotect_APlainValueFromBeforeEncryption_ReturnsItUnchanged()
    {
        Assert.False(_protector.IsProtected("old-plain-token"));
        Assert.Equal("old-plain-token", _protector.Unprotect("old-plain-token", "node-1"));
    }
}
