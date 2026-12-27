using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using HedgehogPanel.API.Auth;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// The whole application with everything that sets cookies, CSRF tokens included, in an
/// environment of its own; the other test applications run in Development.
/// </summary>
public abstract class CookiesWebApplicationFactory(string environment) : ProductionModeWebApplicationFactory
{
    protected override bool DisableAntiforgery => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment(environment);
        builder.ConfigureTestServices(services =>
        {
            // The low work factor the tests use is refused outside Development; the lowest allowed there will do.
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            config.Security.Passwords.WorkFactor = Math.Max(config.Security.Passwords.WorkFactor, 10);
        });
    }
}

public sealed class ProductionCookiesWebApplicationFactory() : CookiesWebApplicationFactory(Environments.Production);

public sealed class DevelopmentCookiesWebApplicationFactory() : CookiesWebApplicationFactory(Environments.Development);

/// <summary>
/// Every cookie the panel sets or deletes, from the first-run setup to signing out, as the
/// browser gets it.
/// </summary>
[Collection("IntegrationTests")]
public class CookieAttributesTests : IClassFixture<ProductionCookiesWebApplicationFactory>, IClassFixture<DevelopmentCookiesWebApplicationFactory>
{
    private const string Xsrf = "XSRF-TOKEN";
    private const string Reservation = "HedgehogSetup";

    private readonly PostgreSqlFixture _db;
    private readonly ProductionCookiesWebApplicationFactory _production;
    private readonly DevelopmentCookiesWebApplicationFactory _development;

    public CookieAttributesTests(PostgreSqlFixture db, ProductionCookiesWebApplicationFactory production, DevelopmentCookiesWebApplicationFactory development)
    {
        _db = db;
        _production = production;
        _development = development;
    }

    // Plain HTTP too: that is what the panel sees on localhost, and behind a proxy that does not say HTTPS or that it does not trust.
    [Theory]
    [InlineData("https")]
    [InlineData("http")]
    public async Task InProduction_EveryCookieIsSecure_AndBoundToTheHostWhereItCanBe(string scheme)
    {
        const string session = "__Host-HedgehogAuth";
        const string antiforgery = "__Host-HedgehogCsrf";
        const string device = "__Host-HedgehogDevice";
        const string pending = "__Host-HedgehogSignIn";

        var browser = await SetUpSignInAndSignOutAsync(_production, scheme, session, antiforgery);
        await SignInWithACodeAsync(_production, browser);

        Assert.Equal(new[] { Reservation, Xsrf, session, antiforgery, device, pending }.Order(StringComparer.Ordinal),
            browser.Received.Select(c => c.Name.Value!).Distinct().Order(StringComparer.Ordinal));
        Assert.All(browser.Received, c => Assert.True(c.Secure, $"Not Secure: {c}"));
        foreach (var cookie in browser.Received.Where(c => c.Name.StartsWith("__Host-", StringComparison.Ordinal)))
        {
            // Deletions included: a browser ignores one that a __Host- cookie could not be set with.
            Assert.Equal("/", cookie.Path.Value);
            Assert.False(cookie.Domain.HasValue);
            Assert.True(cookie.HttpOnly);
            Assert.Equal(SameSiteMode.Strict, cookie.SameSite);
        }
        AssertScriptsCanReadTheToken(browser);
        AssertReservation(browser);
        AssertDevice(browser, device, _production);
        AssertPending(browser, pending, _production);
    }

    [Fact]
    public async Task InDevelopment_CookiesWorkOverPlainHttp()
    {
        const string session = "HedgehogAuth";
        const string antiforgery = "HedgehogCsrf";
        const string device = "HedgehogDevice";
        const string pending = "HedgehogSignIn";

        var browser = await SetUpSignInAndSignOutAsync(_development, "http", session, antiforgery);
        await SignInWithACodeAsync(_development, browser);

        Assert.Equal(new[] { Reservation, Xsrf, session, antiforgery, device, pending }.Order(StringComparer.Ordinal),
            browser.Received.Select(c => c.Name.Value!).Distinct().Order(StringComparer.Ordinal));
        Assert.All(browser.Received, c => Assert.False(c.Secure, $"Secure: {c}"));
        Assert.All(browser.Received.Where(c => c.Name == session || c.Name == antiforgery), c => Assert.True(c.HttpOnly));
        AssertScriptsCanReadTheToken(browser);
        AssertReservation(browser);
        AssertDevice(browser, device, _development);
        AssertPending(browser, pending, _development);
    }

    [Fact]
    public async Task InProduction_RefusedRequestsAndErrorsOverPlainHttp_AreNotServerErrors()
    {
        var browser = new Browser(_production, "http");

        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "/api/login/options")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "/html/css/app.css")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.SendAsync(HttpMethod.Get, "/")).StatusCode);
        // Without a CSRF token.
        Assert.Equal(HttpStatusCode.BadRequest, (await new Browser(_production, "http").SendAsync(HttpMethod.Post, "/api/login", new { username = "a", password = "b" })).StatusCode);
        Assert.All(browser.Received, c => Assert.True(c.Secure));
    }

    private static void AssertScriptsCanReadTheToken(Browser browser)
    {
        var tokens = browser.Received.Where(c => c.Name == Xsrf).ToList();
        Assert.NotEmpty(tokens);
        Assert.All(tokens, c =>
        {
            Assert.False(c.HttpOnly);
            Assert.Equal(SameSiteMode.Strict, c.SameSite);
            Assert.Equal("/", c.Path.Value);
        });
    }

    private static void AssertReservation(Browser browser)
    {
        // Set when the setup starts, deleted when it is complete, both for the setup's own path.
        var cookies = browser.Received.Where(c => c.Name == Reservation).ToList();
        Assert.Equal(2, cookies.Count);
        Assert.All(cookies, c => Assert.Equal("/api/setup", c.Path.Value));
        Assert.True(cookies[0].HttpOnly);
        Assert.Equal(SameSiteMode.Strict, cookies[0].SameSite);
        Assert.True(IsDeletion(cookies[1]));
    }

    private static void AssertDevice(Browser browser, string name, CookiesWebApplicationFactory factory)
    {
        // Set at each of the two sign-ins. Signing out leaves it: the browser is still one the account knows.
        var cookies = browser.Received.Where(c => c.Name == name).ToList();
        Assert.Equal(2, cookies.Count);
        Assert.All(cookies, cookie =>
        {
            Assert.True(cookie.HttpOnly);
            Assert.Equal(SameSiteMode.Strict, cookie.SameSite);
            Assert.Equal("/", cookie.Path.Value);
            Assert.False(cookie.Domain.HasValue);
            Assert.Equal(factory.Time.GetUtcNow().AddDays(90), cookie.Expires);
        });
    }

    private static void AssertPending(Browser browser, string name, CookiesWebApplicationFactory factory)
    {
        // Set after the password, for a few minutes, and taken away after the code.
        var cookies = browser.Received.Where(c => c.Name == name).ToList();
        Assert.Equal(2, cookies.Count);
        Assert.All(cookies, cookie =>
        {
            Assert.True(cookie.HttpOnly);
            Assert.Equal(SameSiteMode.Strict, cookie.SameSite);
            Assert.Equal("/", cookie.Path.Value);
            Assert.False(cookie.Domain.HasValue);
        });
        Assert.Equal(factory.Time.GetUtcNow() + PendingSignIns.Lifetime, cookies[0].Expires);
        Assert.True(IsDeletion(cookies[1]));
    }

    private static bool IsDeletion(SetCookieHeaderValue cookie) => cookie.Expires <= DateTimeOffset.UnixEpoch;

    /// <summary>What someone does with a new panel, each step checked to have worked.</summary>
    private async Task<Browser> SetUpSignInAndSignOutAsync(CookiesWebApplicationFactory factory, string scheme, string session, string antiforgery)
    {
        await _db.CleanDatabaseAsync();
        factory.Setup.Begin();
        var browser = new Browser(factory, scheme);
        var account = new { username = "cookie_admin", email = "cookie@hedgehog.batacek.eu", password = "Cookie_Admin_Password_1" };

        await browser.ExpectOkAsync(HttpMethod.Get, "/html/setup.html");
        Assert.Contains(browser.Received, c => c.Name == antiforgery);
        await browser.ExpectOkAsync(HttpMethod.Post, "/api/setup/start", new { code = (string?)null });
        await browser.ExpectOkAsync(HttpMethod.Post, "/api/setup/complete", account);

        await browser.ExpectOkAsync(HttpMethod.Post, "/api/login", account);
        var signedIn = Assert.Single(browser.Received, c => c.Name == session);
        Assert.False(IsDeletion(signedIn));
        await browser.ExpectOkAsync(HttpMethod.Get, "/api/me");

        await browser.ExpectOkAsync(HttpMethod.Post, "/api/logout");
        Assert.Equal(2, browser.Received.Count(c => c.Name == session));
        var signedOut = browser.Received.Last(c => c.Name == session);
        Assert.True(IsDeletion(signedOut));
        // The browser drops the cookie only when these match.
        Assert.Equal((signedIn.Path.Value, signedIn.Domain.Value, signedIn.Secure), (signedOut.Path.Value, signedOut.Domain.Value, signedOut.Secure));
        Assert.NotEqual(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "/api/me")).StatusCode);
        return browser;
    }

    /// <summary>The same user signs in once more, with two-factor authentication turned on meanwhile.</summary>
    private async Task SignInWithACodeAsync(CookiesWebApplicationFactory factory, Browser browser)
    {
        var id = Guid.Parse((await Sessions.ScalarAsync(_db.ConnectionString, "SELECT uuid FROM users WHERE username = 'cookie_admin'"))!);
        var phone = await TestTwoFactor.TurnOnAsync(_db.ConnectionString, id, factory.Time.GetUtcNow());

        await browser.ExpectOkAsync(HttpMethod.Post, "/api/login", new { username = "cookie_admin", password = "Cookie_Admin_Password_1" });
        await browser.ExpectOkAsync(HttpMethod.Post, "/api/login/two-factor", new { code = phone.CodeAt(factory.Time.GetUtcNow()) });
        await browser.ExpectOkAsync(HttpMethod.Get, "/api/me");
    }

    /// <summary>
    /// Keeps and sends cookies as a browser on localhost does, which takes Secure cookies over
    /// plain HTTP too, and remembers every Set-Cookie header it was given.
    /// </summary>
    private sealed class Browser(WebApplicationFactory<Program> factory, string scheme)
    {
        private readonly HttpClient _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"{scheme}://localhost"), HandleCookies = false, AllowAutoRedirect = false
        });

        private readonly Dictionary<string, SetCookieHeaderValue> _jar = new(StringComparer.Ordinal);

        public List<SetCookieHeaderValue> Received { get; } = [];

        public async Task ExpectOkAsync(HttpMethod method, string path, object? body = null)
        {
            var response = await SendAsync(method, path, body);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path} gave {(int)response.StatusCode}.");
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (body != null) request.Content = JsonContent.Create(body);
            var cookies = _jar.Values.Where(c => path.StartsWith(c.Path.Value ?? "/", StringComparison.Ordinal)).Select(c => $"{c.Name}={c.Value}").ToList();
            if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
            // As the pages do: the token from the readable cookie goes back in a header.
            if (_jar.TryGetValue(Xsrf, out var token)) request.Headers.Add("X-CSRF-Token", token.Value.Value);

            var response = await _client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var lines))
            {
                foreach (var cookie in SetCookieHeaderValue.ParseList(lines.ToList()))
                {
                    Received.Add(cookie);
                    if (IsDeletion(cookie)) _jar.Remove(cookie.Name.Value!);
                    else _jar[cookie.Name.Value!] = cookie;
                }
            }
            return response;
        }
    }
}
