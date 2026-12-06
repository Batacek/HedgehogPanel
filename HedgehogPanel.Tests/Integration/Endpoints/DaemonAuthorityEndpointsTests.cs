using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>Managing the certificate authorities trusted for daemon certificates.</summary>
[Collection("IntegrationTests")]
public class DaemonAuthorityEndpointsTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const string Route = "/api/admin/daemon-authorities";

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public DaemonAuthorityEndpointsTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    [Fact]
    public async Task AnAdmin_AddsListsAndRemovesAnAuthority()
    {
        await _db.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority("Office CA");
        var client = await LoggedInAsync(await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "ca_admin"));

        var added = await client.PostAsJsonAsync(Route, new { name = "Office", certificate = TestCertificates.Pem(authority) });

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var body = await added.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetString();
        Assert.Equal("Office", body.GetProperty("name").GetString());
        Assert.Equal(DaemonKeys.Fingerprint(DaemonKeys.PinOf(authority)), body.GetProperty("fingerprint").GetString());
        Assert.Equal("CN=Office CA", body.GetProperty("subject").GetString());

        var list = await client.GetFromJsonAsync<JsonElement>(Route);
        Assert.Equal(id, Assert.Single(list.EnumerateArray()).GetProperty("id").GetString());

        var duplicate = await client.PostAsJsonAsync(Route, new { name = "Again", certificate = TestCertificates.Pem(authority) });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var removed = await client.DeleteAsync($"{Route}/{id}");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{Route}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"{Route}/not-an-id")).StatusCode);

        var bad = await client.PostAsJsonAsync(Route, new { name = "Leaky",
            certificate = TestCertificates.Pem(authority) + authority.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem() });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var nameless = await client.PostAsJsonAsync(Route, new { certificate = TestCertificates.Pem(authority) });
        Assert.Equal(HttpStatusCode.BadRequest, nameless.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray());
    }

    [Fact]
    public async Task AUserWhoIsNotAnAdmin_CanNeitherSeeNorAdd()
    {
        await _db.CleanDatabaseAsync();
        using var authority = TestCertificates.Authority();
        var client = await LoggedInAsync(await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "ca_plain"));

        var list = await client.GetAsync(Route);
        var add = await client.PostAsJsonAsync(Route, new { name = "Sneaky", certificate = TestCertificates.Pem(authority) });

        AssertForbidden(list);
        AssertForbidden(add);
        var admin = await LoggedInAsync(await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "ca_check"));
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray());
    }

    private async Task<HttpClient> LoggedInAsync(Domain.Entities.Account account)
    {
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, account.Username);
        return client;
    }

    private static void AssertForbidden(HttpResponseMessage response) =>
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect or HttpStatusCode.Found,
            $"Expected 403 or redirect but got {(int)response.StatusCode}.");
}
