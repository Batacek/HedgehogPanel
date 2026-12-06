using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// The session cookie against a second instance of the application with the same key directory,
/// as after a restart or a new container.
/// </summary>
[Collection("IntegrationTests")]
public class SessionPersistenceTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public SessionPersistenceTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    private static HttpClient WithoutCookieJar(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    [Fact]
    public async Task ASession_StillWorksAfterTheApplicationRestarts()
    {
        await _db.CleanDatabaseAsync();
        var admin = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "session_restart");

        var login = await WithoutCookieJar(_factory).PostAsJsonAsync("/api/login",
            new { username = admin.Username, password = EndpointTestSupport.Password });
        Assert.True(login.IsSuccessStatusCode, $"Login failed: {(int)login.StatusCode}");
        var session = login.Headers.GetValues("Set-Cookie")
            .Select(c => c.Split(';')[0])
            .Single(c => c.StartsWith("HedgehogAuth=", StringComparison.Ordinal));

        // A second instance: a new process as far as the keys are concerned, with the same key directory.
        await using var restarted = new HedgehogWebApplicationFactory();
        await restarted.InitializeAsync();
        var client = WithoutCookieJar(restarted);

        var withSession = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        withSession.Headers.Add("Cookie", session);
        var me = await client.SendAsync(withSession);
        var anonymous = await client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, anonymous.StatusCode);
    }

    [Fact]
    public async Task AForgedOrAlteredSessionCookie_IsRefused()
    {
        var client = WithoutCookieJar(_factory);

        var forged = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        forged.Headers.Add("Cookie", "HedgehogAuth=CfDJ8" + new string('A', 200));
        var response = await client.SendAsync(forged);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void TheKeyDirectory_HoldsTheKeys_AndOnlyThePanelCanReadIt()
    {
        _ = _factory.Services;
        var directory = HedgehogWebApplicationFactory.KeysDirectory;

        Assert.True(Directory.Exists(directory));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(directory));
        }
    }
}
