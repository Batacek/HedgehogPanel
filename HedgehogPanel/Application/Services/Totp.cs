using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The codes of authenticator apps (RFC 6238): a new one every 30 seconds, six digits, made with
/// HMAC-SHA-1. Apps support nothing else dependably, and several ignore it when told so.
/// </summary>
public static class Totp
{
    /// <summary>160 bits, as RFC 4226 recommends.</summary>
    public const int SecretBytes = 20;

    public const int Digits = 6;
    public const int StepSeconds = 30;

    /// <summary>
    /// How many steps before and after the current one are accepted too, for a phone whose clock is
    /// a little off and for the time typing takes. Each makes a guess likelier to be right.
    /// </summary>
    public const int Tolerance = 1;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    /// <summary>Which step <paramref name="time"/> is in.</summary>
    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>The code for one step.</summary>
    public static string CodeAt(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);

        var number = BinaryPrimitives.ReadInt32BigEndian(hash[(hash[^1] & 0x0f)..]) & 0x7fffffff;
        return (number % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The step <paramref name="code"/> belongs to, the latest one if there are several, or null when
    /// it is not a code for now. All of them are compared, however early one matches.
    /// </summary>
    public static long? FindStep(ReadOnlySpan<byte> secret, string code, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(code);
        var typed = Encoding.ASCII.GetBytes(code);
        long? found = null;
        for (var step = StepAt(now) - Tolerance; step <= StepAt(now) + Tolerance; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(typed, Encoding.ASCII.GetBytes(CodeAt(secret, step)))) found = step;
        }
        return found;
    }

    /// <summary>The digits of a code as typed, or null when it cannot be one. Apps show a space in the middle.</summary>
    public static string? Read(string? typed)
    {
        var code = string.Concat((typed ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));
        return code.Length == Digits && code.All(char.IsAsciiDigit) ? code : null;
    }

    /// <summary>A secret the way apps take it, both typed and in <see cref="SetupUri"/>.</summary>
    public static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            for (bits += 8; bits >= 5; bits -= 5) text.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) text.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return text.ToString();
    }

    /// <summary>
    /// What the QR code says. It holds the secret, so it is only ever drawn, never opened or logged.
    /// The host tells the panels of somebody with several apart.
    /// </summary>
    public static string SetupUri(ReadOnlySpan<byte> secret, string username, string? host)
    {
        const string issuer = "Hedgehog Panel";
        // Apps split the label at a colon, which an IPv6 address has.
        var account = string.IsNullOrEmpty(host) || host.Contains(':') ? username : $"{username}@{host}";
        return $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}" +
               $"?secret={ToBase32(secret)}&issuer={Uri.EscapeDataString(issuer)}";
    }
}
