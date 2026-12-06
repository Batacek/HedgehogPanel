using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

public sealed class DaemonTokenEncryptionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hh-secret-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<INodeRepository> _nodes = new();

    private string KeyFile => Path.Combine(_directory, "secret-key");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task WithoutAKeyYet_CreatesOneOnlyItsOwnerCanRead()
    {
        var key = NewKey();

        await new DaemonTokenEncryption(key, _nodes.Object).StartAsync(CancellationToken.None);

        Assert.True(File.Exists(KeyFile));
        Assert.Equal(SecretKey.KeyBytes, key.Key.Length);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyFile));
        }
    }

    [Fact]
    public async Task OnTheNextStart_ReusesTheKeyFile()
    {
        var first = NewKey();
        await new DaemonTokenEncryption(first, _nodes.Object).StartAsync(CancellationToken.None);
        var second = NewKey();

        await new DaemonTokenEncryption(second, _nodes.Object).StartAsync(CancellationToken.None);

        Assert.Equal(first.Key, second.Key);
    }

    [Fact]
    public async Task WithAMissingKey_ButEncryptedTokens_RefusesToStart()
    {
        _nodes.Setup(n => n.CountProtectedTokensAsync()).ReturnsAsync(2);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DaemonTokenEncryption(NewKey(), _nodes.Object).StartAsync(CancellationToken.None));

        Assert.Contains("Restore the key file", error.Message);
        Assert.False(File.Exists(KeyFile));
    }

    [Fact]
    public async Task EncryptsTokensLeftInPlainText()
    {
        await new DaemonTokenEncryption(NewKey(), _nodes.Object).StartAsync(CancellationToken.None);

        _nodes.Verify(n => n.ProtectPlainTokensAsync(), Times.Once);
    }

    [Fact]
    public async Task AConfiguredKey_IsUsedWithoutAFile()
    {
        var key = NewKey(Convert.ToBase64String(new byte[SecretKey.KeyBytes]));

        await new DaemonTokenEncryption(key, _nodes.Object).StartAsync(CancellationToken.None);

        Assert.Equal(new byte[SecretKey.KeyBytes], key.Key);
        Assert.False(File.Exists(KeyFile));
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("c2hvcnQ=")]
    public void AConfiguredKeyOfTheWrongShape_StopsStartup(string configured)
    {
        Assert.Throws<InvalidOperationException>(() => NewKey(configured).TryLoad());
    }

    [Fact]
    public void AnEmptyKeyFile_StopsStartup()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(KeyFile, " ");

        Assert.Throws<InvalidOperationException>(() => NewKey().TryLoad());
    }

    [Fact]
    public void Key_BeforeStartup_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => NewKey().Key);
    }

    private SecretKey NewKey(string? configured = null)
    {
        var config = new HedgehogConfig();
        config.Security.SecretKey = configured;
        config.Security.SecretKeyFile = KeyFile;
        return new SecretKey(config);
    }
}
