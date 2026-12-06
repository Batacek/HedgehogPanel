using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Security;

public sealed class DataProtectionKeysTests : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "hh-dpkeys-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Keys(string name = "keys") => Path.Combine(_root, name);

    /// <summary>A panel's Data Protection as it is set up at startup, keeping its keys in <paramref name="keysPath"/>.</summary>
    private static ServiceProvider Panel(string keysPath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new HedgehogConfig { Security = new SecurityConfig { DataProtectionKeysPath = keysPath } });
        services.AddPersistentDataProtection();
        return services.BuildServiceProvider();
    }

    private static IDataProtector Protector(ServiceProvider panel) =>
        panel.GetRequiredService<IDataProtectionProvider>().CreateProtector("session");

    [Fact]
    public void TheKeyDirectory_IsCreatedForThePanelsAccountOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        var directory = DataProtectionKeys.PrepareDirectory(Keys());

        Assert.True(directory.Exists);
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(directory.FullName));
    }

    [Fact]
    public void AnExistingKeyDirectory_IsNarrowedToThePanelsAccount()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Keys();
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                   | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        DataProtectionKeys.PrepareDirectory(path);

        Assert.Equal(OwnerOnly, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void AnEmptyKeyPath_IsRefused(string path)
    {
        Assert.Throws<InvalidOperationException>(() => DataProtectionKeys.PrepareDirectory(path));
    }

    [Fact]
    public void KeysAreKeptInTheConfiguredDirectory()
    {
        using var panel = Panel(Keys());

        Protector(panel).Protect("session of an admin");

        Assert.NotEmpty(Directory.GetFiles(Keys(), "key-*.xml"));
    }

    [Fact]
    public void ASessionProtectedBeforeARestart_IsReadAfterIt()
    {
        string protectedSession;
        using (var before = Panel(Keys()))
        {
            protectedSession = Protector(before).Protect("session of an admin");
        }

        using var after = Panel(Keys());

        Assert.Equal("session of an admin", Protector(after).Unprotect(protectedSession));
    }

    [Fact]
    public void WithoutTheKeys_ASessionCannotBeReadOrForged()
    {
        using var panel = Panel(Keys());
        var protectedSession = Protector(panel).Protect("session of an admin");

        using var stranger = Panel(Keys("other-keys"));

        Assert.ThrowsAny<CryptographicException>(() => Protector(stranger).Unprotect(protectedSession));
    }

    [Fact]
    public void ATamperedSession_IsRefused()
    {
        using var panel = Panel(Keys());
        var protectedSession = Protector(panel).Protect("session of an admin");
        var bytes = WebEncoders.Base64UrlDecode(protectedSession);
        bytes[^1] ^= 0x01;

        Assert.ThrowsAny<CryptographicException>(() => Protector(panel).Unprotect(WebEncoders.Base64UrlEncode(bytes)));
    }

    [Fact]
    public void NoKeyFileIsWrittenOutsideTheKeyDirectory()
    {
        using var panel = Panel(Keys());

        Protector(panel).Protect("session of an admin");

        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
        Assert.All(files, f => Assert.StartsWith(Keys() + Path.DirectorySeparatorChar, f));
        Assert.True(files.Length > 0);
    }
}
