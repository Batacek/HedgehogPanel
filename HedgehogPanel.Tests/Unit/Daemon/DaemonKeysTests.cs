using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Daemon;

public class DaemonKeysTests
{
    // Printed by a real daemon for its key.
    private const string DaemonPin = "9yj0wS5Gw3iLyzrPDX20F1PABn272ejTUAjg/R6vQTU";

    [Theory]
    // Computed independently with Python's hmac module; the daemon's tests use the same vectors.
    [InlineData("ABCD-EFGH", DaemonPin, "EZ9J")]
    [InlineData("K7QM-3XRA", DaemonPin, "8UJF")]
    [InlineData("ABCD-EFGH", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "PYK5")]
    [InlineData("ABCD-EFGH", "q6urq6urq6urq6urq6urq6urq6urq6urq6urq6urq6s", "MB55")]
    public void KeyCheck_MatchesTheDaemon(string secret, string pin, string check)
    {
        Assert.Equal(check, DaemonKeys.KeyCheckOf(secret, pin));
    }

    [Fact]
    public void KeyCheck_IgnoresHowTheSecretIsTyped()
    {
        Assert.Equal(DaemonKeys.KeyCheckOf("ABCD-EFGH", DaemonPin), DaemonKeys.KeyCheckOf("abcd efgh", DaemonPin));
    }

    [Fact]
    public void KeyCheck_DependsOnTheSecretAsWellAsTheKey()
    {
        // Without the secret, nobody can grind a key whose check matches a code.
        Assert.NotEqual(DaemonKeys.KeyCheckOf("ABCD-EFGH", DaemonPin), DaemonKeys.KeyCheckOf("ABCD-EFGJ", DaemonPin));
        Assert.True(new PairingKeyCheck("ABCD-EFGH", "EZ9J").Matches(DaemonPin));
        Assert.False(new PairingKeyCheck("ABCD-EFGJ", "EZ9J").Matches(DaemonPin));
    }

    [Fact]
    public void APairingKeyCheck_DoesNotShowItsSecret()
    {
        Assert.Equal("EZ9J", new PairingKeyCheck("ABCD-EFGH", "EZ9J").ToString());
    }

    [Fact]
    public void Pin_IsTheSha256OfThePublicKeyInBase64WithoutPadding()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=daemon", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var pin = DaemonKeys.PinOf(cert);

        Assert.Equal(Convert.ToBase64String(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).TrimEnd('='), pin);
        Assert.Equal(43, pin.Length);
        Assert.Equal("SHA256:" + pin, DaemonKeys.Fingerprint(pin));
    }

    [Theory]
    [InlineData("K7QM-3XRA-5FQ2", "K7QM-3XRA", "5FQ2")]
    [InlineData("k7qm 3xra 5fq2", "K7QM-3XRA", "5FQ2")]
    [InlineData("K7QM3XRA", "K7QM-3XRA", null)]
    public void PairingCode_SplitsIntoSecretAndKeyCheck(string typed, string secret, string? check)
    {
        Assert.Equal((secret, check), DaemonKeys.ParsePairingCode(typed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("K7QM")]
    [InlineData("K7QM-3XRA-5F")]
    [InlineData("K7QM-3XRA-5FQ2-ABCD")]
    public void PairingCode_OfAnotherLength_IsRefused(string typed)
    {
        Assert.Throws<ValidationException>(() => DaemonKeys.ParsePairingCode(typed));
    }

    [Theory]
    [InlineData("SHA256:" + DaemonPin)]
    [InlineData(DaemonPin)]
    [InlineData("  sha256:" + DaemonPin + "  ")]
    [InlineData(DaemonPin + "=")]
    public void Fingerprint_IsReadAsTheDaemonPrintsIt(string typed)
    {
        Assert.Equal(DaemonPin, DaemonKeys.ParseFingerprint(typed));
    }

    [Fact]
    public void Fingerprint_InHex_IsReadToo()
    {
        var hex = Convert.ToHexString(Convert.FromBase64String(DaemonPin + "="));
        var withColons = string.Join(":", Enumerable.Range(0, 32).Select(i => hex.Substring(i * 2, 2)));

        Assert.Equal(DaemonPin, DaemonKeys.ParseFingerprint(hex.ToLowerInvariant()));
        Assert.Equal(DaemonPin, DaemonKeys.ParseFingerprint(withColons));
    }

    [Theory]
    [InlineData("")]
    [InlineData("SHA256:short")]
    [InlineData("not a fingerprint")]
    public void Fingerprint_ThatIsNot_IsRefused(string typed)
    {
        Assert.Throws<ValidationException>(() => DaemonKeys.ParseFingerprint(typed));
    }

    [Fact]
    public void Certificate_WithAPrivateKey_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=daemon", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pem = cert.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem();

        var error = Assert.Throws<ValidationException>(() => DaemonKeys.ParseCertificate(pem));
        Assert.Contains("private key", error.Message);
    }

    [Fact]
    public void Certificate_IsReadFromPem()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=daemon", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        using var parsed = DaemonKeys.ParseCertificate(cert.ExportCertificatePem());

        Assert.Equal(DaemonKeys.PinOf(cert), DaemonKeys.PinOf(parsed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-----BEGIN CERTIFICATE-----\nnot base64\n-----END CERTIFICATE-----")]
    public void Certificate_ThatIsNot_IsRefused(string pem)
    {
        Assert.Throws<ValidationException>(() => DaemonKeys.ParseCertificate(pem));
    }
}
