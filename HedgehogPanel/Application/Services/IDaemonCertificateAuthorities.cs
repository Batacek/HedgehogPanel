using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace HedgehogPanel.Application.Services;

/// <summary>A certificate authority whose certificates the panel accepts from daemons.</summary>
public sealed record DaemonCertificateAuthority(Guid Id, string Name, string Fingerprint, string Subject, DateTime NotAfter, DateTime? CreatedAt);

/// <summary>
/// Certificate authorities the panel trusts for daemon certificates, for those who run their
/// own PKI: a daemon whose certificate one of them issued for the node's address is accepted
/// without pairing its key again, for example after the certificate was renewed.
/// </summary>
public interface IDaemonCertificateAuthorities
{
    Task<IReadOnlyList<DaemonCertificateAuthority>> ListAsync();

    /// <summary>Adds the certificate in <paramref name="pem"/>. A certificate already in the list is a duplicate.</summary>
    Task<DaemonCertificateAuthority> AddAsync(string name, string pem);

    Task<bool> RemoveAsync(Guid id);

    /// <summary>The certificates themselves, for checking daemons. Cached until the list changes.</summary>
    Task<IReadOnlyList<X509Certificate2>> CertificatesAsync();
}
