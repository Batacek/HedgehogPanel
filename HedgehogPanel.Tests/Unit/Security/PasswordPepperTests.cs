using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

public sealed class PasswordPepperTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hh-pepper-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IAccountRepository> _accounts = new();

    private string PepperFile => Path.Combine(_directory, "password-pepper");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Off_WithNoPepperedPasswords_HasNoKey()
    {
        PepperedPasswords(0);
        var pepper = NewPepper(usePepper: false);

        await pepper.StartAsync(CancellationToken.None);

        Assert.Null(pepper.Key);
    }

    [Fact]
    public async Task Off_WithPepperedPasswords_RefusesToStart()
    {
        PepperedPasswords(2);
        var pepper = NewPepper(usePepper: false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pepper.StartAsync(CancellationToken.None));
        Assert.Contains("2 account(s)", error.Message);
    }

    [Fact]
    public async Task Off_WhenTheDatabaseCannotBeReached_StartsAnyway()
    {
        _accounts.Setup(a => a.CountPasswordHashesStartingWithAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("database is down"));
        var pepper = NewPepper(usePepper: false);

        await pepper.StartAsync(CancellationToken.None);

        Assert.Null(pepper.Key);
    }

    [Fact]
    public async Task On_WithConfiguredPepper_UsesIt()
    {
        const string configured = "a-configured-pepper-that-is-long-enough";
        var pepper = NewPepper(usePepper: true, configured: configured);

        await pepper.StartAsync(CancellationToken.None);

        Assert.Equal(Encoding.UTF8.GetBytes(configured), pepper.Key);
        Assert.False(File.Exists(PepperFile));
    }

    [Fact]
    public async Task On_WithShortPepper_RefusesToStart()
    {
        var pepper = NewPepper(usePepper: true, configured: "too-short");

        await Assert.ThrowsAsync<InvalidOperationException>(() => pepper.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task On_WithoutAPepperYet_CreatesOneOnlyItsOwnerCanRead()
    {
        PepperedPasswords(0);
        var pepper = NewPepper(usePepper: true);

        await pepper.StartAsync(CancellationToken.None);

        Assert.True(File.Exists(PepperFile));
        Assert.NotNull(pepper.Key);
        Assert.True(pepper.Key!.Length >= PasswordPepper.MinimumBytes);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PepperFile));
        }
    }

    [Fact]
    public async Task On_ReusesThePepperFileOnTheNextStart()
    {
        PepperedPasswords(0);
        var first = NewPepper(usePepper: true);
        await first.StartAsync(CancellationToken.None);

        PepperedPasswords(1);
        var second = NewPepper(usePepper: true);
        await second.StartAsync(CancellationToken.None);

        Assert.Equal(first.Key, second.Key);
    }

    [Fact]
    public async Task On_WithAMissingPepperFile_ButPepperedPasswords_RefusesToStart()
    {
        PepperedPasswords(3);
        var pepper = NewPepper(usePepper: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pepper.StartAsync(CancellationToken.None));
        Assert.Contains("Restore the pepper file", error.Message);
        Assert.False(File.Exists(PepperFile));
    }

    [Fact]
    public async Task On_WithAnEmptyPepperFile_RefusesToStart()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(PepperFile, "  ");
        var pepper = NewPepper(usePepper: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => pepper.StartAsync(CancellationToken.None));
    }

    [Fact]
    public void Key_BeforeStartup_Throws()
    {
        var pepper = NewPepper(usePepper: false);

        Assert.Throws<InvalidOperationException>(() => pepper.Key);
    }

    private void PepperedPasswords(int count) =>
        _accounts.Setup(a => a.CountPasswordHashesStartingWithAsync(PasswordPepper.PepperedHashPrefix)).ReturnsAsync(count);

    private PasswordPepper NewPepper(bool usePepper, string? configured = null)
    {
        var config = new HedgehogConfig();
        config.Security.Passwords.UsePepper = usePepper;
        config.Security.Passwords.Pepper = configured;
        config.Security.Passwords.PepperFile = PepperFile;
        return new PasswordPepper(config, _accounts.Object);
    }
}
