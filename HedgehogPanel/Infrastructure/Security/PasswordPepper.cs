using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// Loads the optional password pepper once at startup and holds it for the process.
/// </summary>
/// <remarks>
/// Runs as a hosted service so a setting that would lock accounts out stops the panel on
/// boot, with an explanation, instead of failing every sign-in later: a pepper that is
/// switched off or lost while some passwords still depend on it, or a new pepper generated
/// over a lost one.
/// </remarks>
public sealed class PasswordPepper : IHostedService
{
    /// <summary>Prefix of hashes made with a pepper, see <see cref="BcryptPasswordHasher"/>.</summary>
    public const string PepperedHashPrefix = "hh1p$";

    public const int MinimumBytes = 32;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(PasswordPepper));

    private readonly PasswordConfig _config;
    private readonly IAccountRepository _accounts;
    private byte[]? _key;
    private bool _loaded;

    public PasswordPepper(HedgehogConfig config, IAccountRepository accounts)
    {
        _config = config.Security.Passwords;
        _accounts = accounts;
    }

    /// <summary>The pepper, or null when peppering is off.</summary>
    public byte[]? Key => _loaded
        ? _key
        : throw new InvalidOperationException(
            "The password pepper has not been loaded yet. It is loaded during startup, so reading it " +
            "earlier than that means something is running before the host has started.");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_config.UsePepper)
        {
            await RefuseIfPasswordsNeedAPepperAsync();
            _key = null;
            _loaded = true;
            return;
        }

        var configured = _config.Pepper;
        if (!string.IsNullOrEmpty(configured))
        {
            _key = Validated(Encoding.UTF8.GetBytes(configured), "Security.Passwords.Pepper");
            Logger.Information("Passwords are hashed with the pepper from the configuration.");
            _loaded = true;
            return;
        }

        var fromFile = ReadFile();
        if (fromFile != null)
        {
            _key = Validated(fromFile, _config.PepperFile);
            Logger.Information("Passwords are hashed with the pepper from {PepperFile}. Back this file up " +
                               "together with the database: without it nobody can sign in.", _config.PepperFile);
            _loaded = true;
            return;
        }

        // A missing pepper may be a lost one. Generating a new pepper over it would lock out
        // every account that depends on the old one, so that is refused.
        var peppered = await _accounts.CountPasswordHashesStartingWithAsync(PepperedHashPrefix);
        if (peppered > 0)
        {
            throw new InvalidOperationException(
                $"{peppered} account(s) have passwords hashed with a pepper, but '{_config.PepperFile}' does not exist " +
                "and Security.Passwords.Pepper is empty. Restore the pepper file from a backup. Generating a new " +
                "pepper would lock those accounts out.");
        }

        _key = CreateFile();
        Logger.Warning("Generated a new password pepper in {PepperFile}. Back this file up together with the " +
                       "database: without it nobody can sign in.", _config.PepperFile);
        _loaded = true;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RefuseIfPasswordsNeedAPepperAsync()
    {
        int peppered;
        try
        {
            peppered = await _accounts.CountPasswordHashesStartingWithAsync(PepperedHashPrefix);
        }
        catch (Exception ex)
        {
            // Nothing is created or lost here, so an unreachable database must not stop the panel;
            // accounts that need a pepper then simply fail to sign in, and say why in the log.
            Logger.Warning(ex, "Could not check whether any passwords need a pepper.");
            return;
        }

        if (peppered > 0)
        {
            throw new InvalidOperationException(
                $"{peppered} account(s) have passwords hashed with a pepper, but Security.Passwords.UsePepper is off. " +
                "Turn it back on with the same pepper, or those accounts cannot sign in.");
        }
    }

    private static byte[] Validated(byte[] key, string source)
    {
        if (key.Length < MinimumBytes)
        {
            throw new InvalidOperationException(
                $"The password pepper from {source} has {key.Length} bytes; it needs at least {MinimumBytes}.");
        }

        return key;
    }

    private byte[]? ReadFile()
    {
        if (!File.Exists(_config.PepperFile))
            return null;

        var contents = File.ReadAllText(_config.PepperFile).Trim();
        if (contents.Length == 0)
        {
            throw new InvalidOperationException(
                $"The password pepper file '{_config.PepperFile}' is empty. Restore it from a backup, or delete it " +
                "if no password has been hashed with a pepper yet.");
        }

        return Encoding.UTF8.GetBytes(contents);
    }

    private byte[] CreateFile()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_config.PepperFile));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var contents = Convert.ToBase64String(RandomNumberGenerator.GetBytes(MinimumBytes));

        // CreateNew, so a pepper that appeared since the check above is never overwritten.
        using (var stream = new FileStream(_config.PepperFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(contents);
        }

        // Windows inherits the directory ACL, as with the panel identity file.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_config.PepperFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return Encoding.UTF8.GetBytes(contents);
    }
}
