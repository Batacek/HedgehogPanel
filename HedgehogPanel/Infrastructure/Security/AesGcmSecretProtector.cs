using System;
using System.Security.Cryptography;
using System.Text;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Infrastructure.Security;

/// <summary>
/// AES-256-GCM with the <see cref="SecretKey"/>. A stored value is <c>enc1:</c> followed by
/// Base64 of the nonce, the authentication tag and the ciphertext. The context (such as a
/// node's UUID) is authenticated with it, so a value moved to another record fails to decrypt.
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    public const string ProtectedPrefix = "enc1:";

    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(AesGcmSecretProtector));

    private readonly SecretKey _key;

    public AesGcmSecretProtector(SecretKey key)
    {
        _key = key;
    }

    public string Protect(string secret, string context)
    {
        var plaintext = Encoding.UTF8.GetBytes(secret);
        var output = new byte[NonceBytes + TagBytes + plaintext.Length];
        var nonce = output.AsSpan(0, NonceBytes);
        var tag = output.AsSpan(NonceBytes, TagBytes);
        var ciphertext = output.AsSpan(NonceBytes + TagBytes);

        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key.Key, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(context));

        return ProtectedPrefix + Convert.ToBase64String(output);
    }

    public string? Unprotect(string stored, string context)
    {
        if (!IsProtected(stored)) return stored;

        try
        {
            var input = Convert.FromBase64String(stored[ProtectedPrefix.Length..]);
            if (input.Length < NonceBytes + TagBytes) throw new CryptographicException("Too short.");

            var plaintext = new byte[input.Length - NonceBytes - TagBytes];
            using var aes = new AesGcm(_key.Key, TagBytes);
            aes.Decrypt(
                input.AsSpan(0, NonceBytes),
                input.AsSpan(NonceBytes + TagBytes),
                input.AsSpan(NonceBytes, TagBytes),
                plaintext,
                Encoding.UTF8.GetBytes(context));
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Another key, or the value was changed or copied from another record.
            Logger.Error("A secret stored for {Context} cannot be decrypted with the current secret key.", context);
            return null;
        }
    }

    public bool IsProtected(string stored) => stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal);
}
