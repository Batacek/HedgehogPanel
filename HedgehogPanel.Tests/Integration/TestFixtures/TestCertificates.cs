using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// ECDSA P-256 certificates like the ones a daemon makes for itself, plus a certificate
/// authority and certificates it issues. Each one carries its private key, so a test server can
/// present it.
/// </summary>
public static class TestCertificates
{
    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");

    /// <summary>A self-signed daemon certificate naming <paramref name="addresses"/>.</summary>
    public static X509Certificate2 SelfSigned(params string[] addresses)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = ServerRequest(key, addresses);
        return Loadable(request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1)));
    }

    /// <summary>A certificate authority that can issue daemon certificates.</summary>
    public static X509Certificate2 Authority(string name = "Test CA")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return Loadable(request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1)));
    }

    /// <summary>A daemon certificate for <paramref name="addresses"/> issued by <paramref name="authority"/>.</summary>
    public static X509Certificate2 IssuedBy(X509Certificate2 authority, params string[] addresses)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = ServerRequest(key, addresses);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var issued = request.Create(authority, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30),
            RandomNumberGenerator.GetBytes(8));
        using var withKey = issued.CopyWithPrivateKey(key);
        return Loadable(withKey);
    }

    /// <summary>The certificate alone in PEM, as an operator would upload it.</summary>
    public static string Pem(X509Certificate2 certificate) => certificate.ExportCertificatePem();

    private static CertificateRequest ServerRequest(ECDsa key, string[] addresses)
    {
        var request = new CertificateRequest("CN=hedgehog-daemon", key, HashAlgorithmName.SHA256);
        if (addresses.Length > 0)
        {
            var names = new SubjectAlternativeNameBuilder();
            foreach (var address in addresses)
            {
                if (IPAddress.TryParse(address, out var ip)) names.AddIpAddress(ip);
                else names.AddDnsName(address);
            }

            request.CertificateExtensions.Add(names.Build());
        }

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { ServerAuthentication }, false));
        return request;
    }

    /// <summary>
    /// Round-trips through PKCS#12, so the private key is a persisted one that a TLS server can
    /// use on every platform rather than an ephemeral one.
    /// </summary>
    private static X509Certificate2 Loadable(X509Certificate2 certificate)
    {
        using (certificate)
        {
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
        }
    }
}
