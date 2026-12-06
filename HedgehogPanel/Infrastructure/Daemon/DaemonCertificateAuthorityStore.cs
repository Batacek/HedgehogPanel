using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;

namespace HedgehogPanel.Infrastructure.Daemon;

/// <summary>Keeps the trusted certificate authorities in <c>daemon_certificate_authorities</c>.</summary>
public sealed class DaemonCertificateAuthorityStore : IDaemonCertificateAuthorities
{
    public const int MaxNameLength = 100;

    private readonly IDbConnectionFactory _connections;
    private readonly SemaphoreSlim _loading = new(1, 1);
    private IReadOnlyList<X509Certificate2>? _cached;

    // Bumped on every change, so a load that read the table before the change does not cache what it read.
    private int _version;

    public DaemonCertificateAuthorityStore(IDbConnectionFactory connections)
    {
        _connections = connections;
    }

    public async Task<IReadOnlyList<DaemonCertificateAuthority>> ListAsync()
    {
        var rows = await ReadAsync();
        return rows.Select(r => Describe(r.Id, r.Name, r.Pem, r.CreatedAt)).ToList();
    }

    public async Task<DaemonCertificateAuthority> AddAsync(string name, string pem)
    {
        name = name?.Trim() ?? string.Empty;
        if (name.Length == 0) throw new ValidationException("A name is required.");
        if (name.Length > MaxNameLength) throw new ValidationException($"The name must not exceed {MaxNameLength} characters.");

        using var certificate = DaemonKeys.ParseCertificate(pem);
        var fingerprint = DaemonKeys.PinOf(certificate);
        var id = Guid.NewGuid();
        var stored = certificate.ExportCertificatePem();

        using var conn = await _connections.CreateConnectionAsync();
        var npgsql = (NpgsqlConnection)conn;
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO daemon_certificate_authorities (uuid, name, certificate, fingerprint) VALUES (@id, @name, @pem, @fp)", npgsql);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("pem", stored);
        cmd.Parameters.AddWithValue("fp", fingerprint);
        try
        {
            await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
        }
        catch (DatabaseConstraintException)
        {
            throw new DuplicateEntityException("Certificate authority", "fingerprint", DaemonKeys.Fingerprint(fingerprint));
        }

        Invalidate();
        return Describe(id, name, stored, DateTime.UtcNow);
    }

    public async Task<bool> RemoveAsync(Guid id)
    {
        using var conn = await _connections.CreateConnectionAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM daemon_certificate_authorities WHERE uuid = @id", (NpgsqlConnection)conn);
        cmd.Parameters.AddWithValue("id", id);
        var removed = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
        Invalidate();
        return removed;
    }

    public async Task<IReadOnlyList<X509Certificate2>> CertificatesAsync()
    {
        if (_cached is { } cached) return cached;

        await _loading.WaitAsync();
        try
        {
            if (_cached is { } loaded) return loaded;
            var version = Volatile.Read(ref _version);
            var rows = await ReadAsync();
            var certificates = rows.Select(r => X509Certificate2.CreateFromPem(r.Pem)).ToList();
            if (version == Volatile.Read(ref _version)) _cached = certificates;
            return certificates;
        }
        finally
        {
            _loading.Release();
        }
    }

    private void Invalidate()
    {
        Interlocked.Increment(ref _version);
        _cached = null;
    }

    private async Task<List<(Guid Id, string Name, string Pem, DateTime? CreatedAt)>> ReadAsync()
    {
        using var conn = await _connections.CreateConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT uuid, name, certificate, created_at FROM daemon_certificate_authorities ORDER BY name", (NpgsqlConnection)conn);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        var rows = new List<(Guid, string, string, DateTime?)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetDateTime(3)));
        }

        return rows;
    }

    private static DaemonCertificateAuthority Describe(Guid id, string name, string pem, DateTime? createdAt)
    {
        using var certificate = X509Certificate2.CreateFromPem(pem);
        return new DaemonCertificateAuthority(id, name, DaemonKeys.Fingerprint(DaemonKeys.PinOf(certificate)),
            certificate.Subject, certificate.NotAfter.ToUniversalTime(), createdAt);
    }
}
