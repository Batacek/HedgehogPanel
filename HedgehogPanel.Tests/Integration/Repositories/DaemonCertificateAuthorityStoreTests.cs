using System;
using System.Data;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Daemon;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

[Collection("IntegrationTests")]
public sealed class DaemonCertificateAuthorityStoreTests
{
    private readonly PostgreSqlFixture _fixture;
    private readonly DaemonCertificateAuthorityStore _store;

    public DaemonCertificateAuthorityStoreTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
        _store = new DaemonCertificateAuthorityStore(new ConnectionFactory(fixture.ConnectionString));
    }

    [Fact]
    public async Task AnAddedAuthority_IsListedAndTrusted()
    {
        await _fixture.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority("Office CA");

        var added = await _store.AddAsync("  Office  ", TestCertificates.Pem(authority));

        Assert.Equal("Office", added.Name);
        Assert.Equal(DaemonKeys.Fingerprint(DaemonKeys.PinOf(authority)), added.Fingerprint);
        Assert.Equal("CN=Office CA", added.Subject);
        var listed = Assert.Single(await _store.ListAsync());
        Assert.Equal(added.Id, listed.Id);
        Assert.Equal(added.Fingerprint, listed.Fingerprint);
        var trusted = Assert.Single(await _store.CertificatesAsync());
        Assert.Equal(authority.Thumbprint, trusted.Thumbprint);
    }

    [Fact]
    public async Task TheSameCertificateTwice_IsADuplicate()
    {
        await _fixture.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority();
        await _store.AddAsync("First", TestCertificates.Pem(authority));

        await Assert.ThrowsAsync<DuplicateEntityException>(() => _store.AddAsync("Second", TestCertificates.Pem(authority)));
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public async Task ARemovedAuthority_IsNoLongerTrusted()
    {
        await _fixture.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority();
        var added = await _store.AddAsync("Gone soon", TestCertificates.Pem(authority));
        Assert.Single(await _store.CertificatesAsync());

        Assert.True(await _store.RemoveAsync(added.Id));

        Assert.Empty(await _store.ListAsync());
        Assert.Empty(await _store.CertificatesAsync());
        Assert.False(await _store.RemoveAsync(added.Id));
    }

    [Fact]
    public async Task APrivateKey_IsRefusedAndNotStored()
    {
        await _fixture.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority();
        var withKey = TestCertificates.Pem(authority) + authority.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem();

        await Assert.ThrowsAsync<ValidationException>(() => _store.AddAsync("Leaky", withKey));
        Assert.Empty(await _store.ListAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a certificate")]
    public async Task SomethingThatIsNotACertificate_IsRefused(string pem)
    {
        await _fixture.CleanDatabaseAsync();

        await Assert.ThrowsAsync<ValidationException>(() => _store.AddAsync("Broken", pem));
    }

    [Fact]
    public async Task AMissingOrOverlongName_IsRefused()
    {
        await _fixture.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority();
        var pem = TestCertificates.Pem(authority);

        await Assert.ThrowsAsync<ValidationException>(() => _store.AddAsync("  ", pem));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _store.AddAsync(new string('a', DaemonCertificateAuthorityStore.MaxNameLength + 1), pem));
        await Assert.ThrowsAsync<ValidationException>(() => _store.AddAsync("\u200b", pem));
        await Assert.ThrowsAsync<ValidationException>(() => _store.AddAsync("Office\nCA", pem));
        Assert.Empty(await _store.ListAsync());
    }

    [Fact]
    public async Task OnlyTheCertificateIsStored()
    {
        await _fixture.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority();
        var pem = "Bag Attributes: something an export tool added\n" + TestCertificates.Pem(authority);

        await _store.AddAsync("Exported", pem);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT certificate FROM daemon_certificate_authorities", connection);
        var stored = (string)(await command.ExecuteScalarAsync())!;
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", stored);
        Assert.DoesNotContain("Bag Attributes", stored);
    }

    private sealed class ConnectionFactory(string connectionString) : IDbConnectionFactory
    {
        public IDbConnection CreateConnection()
        {
            var connection = new NpgsqlConnection(connectionString);
            connection.Open();
            return connection;
        }

        public async ValueTask<IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
    }
}
