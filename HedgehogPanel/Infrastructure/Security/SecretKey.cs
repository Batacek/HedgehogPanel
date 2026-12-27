using System;
using System.IO;
using System.Security.Cryptography;
using HedgehogPanel.Infrastructure.Configuration;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// The key for secrets the panel keeps in the database. It lives outside the database, from
/// the configuration or in a file next to the panel identity, so a copy of the database alone
/// does not reveal the secrets.
/// </summary>
public sealed class SecretKey
{
    public const int KeyBytes = 32;

    private readonly string? _configured;
    private readonly string _file;
    private byte[]? _key;

    public SecretKey(HedgehogConfig config)
    {
        _configured = config.Security.SecretKey;
        _file = config.Security.SecretKeyFile;
    }

    public string File => _file;

    /// <summary>The key. Loaded at startup, so reading it earlier is a mistake.</summary>
    public byte[] Key => _key ?? throw new InvalidOperationException(
        "The secret key has not been loaded yet. It is loaded during startup, so reading it earlier " +
        "than that means something is running before the host has started.");

    /// <summary>Whether the key comes from the configuration rather than the key file.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_configured);

    /// <summary>Loads the key from the configuration or the key file; false when neither has one.</summary>
    public bool TryLoad()
    {
        if (IsConfigured)
        {
            _key = Decode(_configured!, "Security.SecretKey");
            return true;
        }

        if (!System.IO.File.Exists(_file)) return false;

        var contents = System.IO.File.ReadAllText(_file).Trim();
        if (contents.Length == 0)
        {
            throw new InvalidOperationException(
                $"The secret key file '{_file}' is empty. Restore it from a backup, or delete it if no daemon " +
                "has been paired and nobody has turned two-factor authentication on since it was created.");
        }

        _key = Decode(contents, _file);
        return true;
    }

    /// <summary>Creates a new key file, readable only by the panel's account.</summary>
    public void Create()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_file));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var key = RandomNumberGenerator.GetBytes(KeyBytes);

        // CreateNew, so a key that appeared in the meantime is never overwritten.
        using (var stream = new FileStream(_file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(Convert.ToBase64String(key));
        }

        if (!OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(_file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        _key = key;
    }

    private static byte[] Decode(string value, string source)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(value.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"The secret key from {source} is not Base64.");
        }

        if (key.Length != KeyBytes)
        {
            throw new InvalidOperationException(
                $"The secret key from {source} has {key.Length} bytes; it needs exactly {KeyBytes}.");
        }

        return key;
    }
}
