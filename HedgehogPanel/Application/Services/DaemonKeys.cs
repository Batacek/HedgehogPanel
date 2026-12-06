using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HedgehogPanel.Application.Exceptions;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// How the panel identifies a daemon's TLS key, the same way the daemon prints it.
/// </summary>
/// <remarks>
/// <para>The pin is the SHA-256 of the certificate's public key (SubjectPublicKeyInfo) in Base64
/// without padding; shown as <c>SHA256:</c> followed by it. Pinning the key rather than the
/// certificate lets a daemon renew its certificate with the same key.</para>
/// <para>The key check, the third part of a pairing code such as <c>K7QM-3XRA-5FQ2</c>, is
/// HMAC-SHA256 keyed with the code's secret part (upper case, no dash) over
/// <c>hedgehog-pairing-key-check-v1</c> and the 32 bytes of that hash: the tag's first five
/// bytes as a big-endian number, written as four characters of the code alphabet in base 31,
/// least significant digit first. Keyed with the secret, it cannot be matched by grinding keys
/// offline: someone posing as the daemon does not learn the secret before the panel sends it,
/// and the panel sends it only once the check matches.</para>
/// </remarks>
public static class DaemonKeys
{
    /// <summary>The pairing code alphabet: no 0/O or 1/I/L.</summary>
    public const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public const int SecretLength = 8;
    public const int KeyCheckLength = 4;
    public const string FingerprintPrefix = "SHA256:";

    /// <summary>The pin of a public key, from its DER-encoded SubjectPublicKeyInfo.</summary>
    public static string PinOf(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToBase64String(SHA256.HashData(subjectPublicKeyInfo)).TrimEnd('=');

    public static string PinOf(X509Certificate2 certificate) =>
        PinOf(certificate.PublicKey.ExportSubjectPublicKeyInfo());

    public static string Fingerprint(string pin) => FingerprintPrefix + pin;

    private static readonly byte[] KeyCheckLabel = "hedgehog-pairing-key-check-v1"u8.ToArray();

    /// <summary>The key check that binds the pairing code's <paramref name="secret"/> to the key with <paramref name="pin"/>.</summary>
    public static string KeyCheckOf(string secret, string pin)
    {
        var key = Encoding.ASCII.GetBytes(Normalize(secret));
        var message = KeyCheckLabel.Concat(Convert.FromBase64String(Padded(pin))).ToArray();
        var tag = HMACSHA256.HashData(key, message);
        var n = tag.Take(5).Aggregate(0UL, (acc, b) => (acc << 8) | b);
        var check = new StringBuilder(KeyCheckLength);
        for (var i = 0; i < KeyCheckLength; i++)
        {
            check.Append(Alphabet[(int)(n % (ulong)Alphabet.Length)]);
            n /= (ulong)Alphabet.Length;
        }

        return check.ToString();
    }

    /// <summary>
    /// Splits a pairing code as typed into the secret the daemon checks (<c>ABCD-EFGH</c>) and
    /// the key check, if the code has one. Case, spaces and dashes do not matter.
    /// </summary>
    public static (string Secret, string? KeyCheck) ParsePairingCode(string? code)
    {
        var normalized = Normalize(code);
        if (normalized.Length != SecretLength && normalized.Length != SecretLength + KeyCheckLength)
            throw new ValidationException("A pairing code has two or three parts of four characters, such as K7QM-3XRA-5FQ2.");

        var secret = $"{normalized[..4]}-{normalized[4..SecretLength]}";
        return normalized.Length == SecretLength ? (secret, null) : (secret, normalized[SecretLength..]);
    }

    /// <summary>
    /// Reads a key fingerprint as people copy it: <c>SHA256:</c> and Base64 as the daemon prints
    /// it, the Base64 alone, or the hash in hexadecimal (with or without colons).
    /// </summary>
    public static string ParseFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? string.Empty).Trim();
        if (text.StartsWith(FingerprintPrefix, StringComparison.OrdinalIgnoreCase)) text = text[FingerprintPrefix.Length..];

        var hex = text.Replace(":", string.Empty);
        if (hex.Length == 64 && hex.All(Uri.IsHexDigit))
            return Convert.ToBase64String(Convert.FromHexString(hex)).TrimEnd('=');

        try
        {
            var bytes = Convert.FromBase64String(Padded(text));
            if (bytes.Length == 32) return Convert.ToBase64String(bytes).TrimEnd('=');
        }
        catch (FormatException)
        {
        }

        throw new ValidationException("A key fingerprint looks like SHA256:9yj0wS5Gw3iLyzrPDX20F1PABn272ejTUAjg/R6vQTU.");
    }

    /// <summary>Reads a PEM certificate. A file with a private key in it is refused: the panel needs only the public part.</summary>
    public static X509Certificate2 ParseCertificate(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
            throw new ValidationException("A certificate in PEM format is required.");
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
            throw new ValidationException("This file contains a private key. Upload only the certificate; the private key must stay with the daemon.");

        try
        {
            return X509Certificate2.CreateFromPem(pem);
        }
        catch (CryptographicException)
        {
            throw new ValidationException("This is not a certificate in PEM format (-----BEGIN CERTIFICATE-----).");
        }
    }

    private static string Padded(string base64) => base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');

    /// <summary>A code as typed in its canonical form: ASCII letters and digits only, upper case.</summary>
    private static string Normalize(string? code) =>
        new((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}

/// <summary>
/// The pairing code's key check together with the secret it is keyed with, for checking the key
/// a daemon presents while pairing.
/// </summary>
public sealed record PairingKeyCheck(string Secret, string Check)
{
    public bool Matches(string pin) => DaemonKeys.KeyCheckOf(Secret, pin) == Check;

    public override string ToString() => Check;
}
