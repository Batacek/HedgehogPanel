using System;
using System.IO;
using HedgehogPanel.Infrastructure.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Keeps the ASP.NET Core Data Protection keys, which protect the session cookie and the
/// antiforgery tokens, in a directory of their own, so sessions survive a restart or a new
/// container.
/// </summary>
/// <remarks>
/// Whoever has these keys can forge a session for any account, so the directory is readable by
/// the panel's account only. It is kept apart from <c>data/</c>, which is meant to be backed up:
/// the keys need no backup, as losing them only signs everyone out. They are not encrypted on
/// disk, because a key to encrypt them would have to sit next to them.
/// </remarks>
public static class DataProtectionKeys
{
    /// <summary>Fixed, so the keys stay valid when the panel moves to another directory.</summary>
    public const string ApplicationName = "HedgehogPanel";

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static IServiceCollection AddPersistentDataProtection(this IServiceCollection services)
    {
        services.AddDataProtection().SetApplicationName(ApplicationName);

        // Resolved when the keys are first needed, from the panel's configuration.
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(provider =>
        {
            var config = provider.GetRequiredService<HedgehogConfig>();
            var directory = PrepareDirectory(config.Security.DataProtectionKeysPath);
            var loggers = provider.GetRequiredService<ILoggerFactory>();
            return new ConfigureOptions<KeyManagementOptions>(options =>
                options.XmlRepository = new FileSystemXmlRepository(directory, loggers));
        });

        return services;
    }

    /// <summary>
    /// Creates the key directory, or narrows an existing one, so that only the panel's account
    /// can list or read it.
    /// </summary>
    public static DirectoryInfo PrepareDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Security.DataProtectionKeysPath must name a directory.");

        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            return Directory.CreateDirectory(full);

        var directory = Directory.CreateDirectory(full, OwnerOnly);
        try
        {
            directory.UnixFileMode = OwnerOnly;
        }
        catch (UnauthorizedAccessException ex)
        {
            // A directory the panel does not own, such as a mount: acceptable only if nobody else can read it.
            if ((directory.UnixFileMode & ~(OwnerOnly | UnixFileMode.SetGroup | UnixFileMode.StickyBit)) != 0)
            {
                throw new InvalidOperationException(
                    $"The directory for session keys, {full}, can be read by other accounts, and the panel may not " +
                    "change that. Make it readable only by the panel's account (chmod 700), or set " +
                    "Security__DataProtectionKeysPath to another directory.", ex);
            }
        }

        return directory;
    }
}
