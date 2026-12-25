using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// The application with a request that can be made to fail: the antiforgery service, which every
/// request goes through, throws when the request asks for it.
/// </summary>
public class FailingRequestsWebApplicationFactory : HedgehogWebApplicationFactory
{
    public const string FailHeader = "X-Test-Fail";
    public const string Unexpected = "unexpected";
    public const string DatabaseDown = "database";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<IAntiforgery, FailingAntiforgery>());
    }

    private sealed class FailingAntiforgery : IAntiforgery
    {
        private static readonly AntiforgeryTokenSet Tokens = new("request", "cookie", "field", "X-CSRF-Token");

        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) =>
            httpContext.Request.Headers[FailHeader].ToString() switch
            {
                Unexpected => throw new InvalidOperationException("Something broke."),
                DatabaseDown => throw new DatabaseConnectionException("db.example", new TimeoutException()),
                _ => Tokens
            };

        public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => Tokens;
        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);
        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
        public void SetCookieTokenAndHeader(HttpContext httpContext) { }
    }
}

/// <summary>The security headers on every kind of response, each exactly once.</summary>
[Collection("IntegrationTests")]
public class SecurityHeadersTests : IClassFixture<FailingRequestsWebApplicationFactory>, IClassFixture<LowRequestLimitWebApplicationFactory>
{
    private const string RobotsTag = "X-Robots-Tag";

    private readonly PostgreSqlFixture _db;
    private readonly FailingRequestsWebApplicationFactory _factory;
    private readonly LowRequestLimitWebApplicationFactory _limited;

    public SecurityHeadersTests(PostgreSqlFixture db, FailingRequestsWebApplicationFactory factory, LowRequestLimitWebApplicationFactory limited)
    {
        _db = db;
        _factory = factory;
        _limited = limited;
    }

    [Theory]
    [InlineData("/api/login/options", HttpStatusCode.OK)]
    [InlineData("/html/css/app.css", HttpStatusCode.OK)]
    [InlineData("/", HttpStatusCode.Redirect)]
    [InlineData("/old/index.html", HttpStatusCode.Forbidden)]
    [InlineData("/dev/status/404", HttpStatusCode.NotFound)]
    public async Task ResponsesWithoutSigningIn_CarryTheHeaders(string path, HttpStatusCode expected)
    {
        var response = await EndpointTestSupport.NewClient(_factory).GetAsync(path);

        Assert.Equal(expected, response.StatusCode);
        AssertSecurityHeaders(response);
        Assert.False(response.Headers.Contains(RobotsTag));
    }

    [Fact]
    public async Task SignInPage_CarriesTheHeadersAndItsOwnNonce_AndIsNotToBeIndexed()
    {
        var client = EndpointTestSupport.NewClient(_factory);

        var first = await client.GetAsync("/html/login.html");
        var second = await client.GetAsync("/html/login.html");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var nonce = AssertSecurityHeaders(first);
        Assert.Contains($"<script nonce=\"{nonce}\">", await first.Content.ReadAsStringAsync());
        Assert.Equal("noindex, nofollow", Assert.Single(first.Headers.GetValues(RobotsTag)));
        Assert.NotEqual(nonce, AssertSecurityHeaders(second));
    }

    [Fact]
    public async Task RefusedSignIn_CarriesTheHeaders()
    {
        await _db.CleanDatabaseAsync();

        var response = await EndpointTestSupport.NewClient(_factory)
            .PostAsJsonAsync("/api/login", new { username = "nobody", password = "wrong_password" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task ResponsesToASignedInUser_CarryTheHeaders()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "headers_user");
        var client = EndpointTestSupport.NewClient(_factory);
        await EndpointTestSupport.LoginAsync(client, user.Username);

        foreach (var (path, expected) in new[]
                 {
                     ("/", HttpStatusCode.OK),
                     ("/api/me", HttpStatusCode.OK),
                     ("/missing-page", HttpStatusCode.NotFound),
                     ("/api/missing", HttpStatusCode.NotFound)
                 })
        {
            var response = await client.GetAsync(path);

            Assert.Equal(expected, response.StatusCode);
            AssertSecurityHeaders(response);
            Assert.False(response.Headers.Contains(RobotsTag));
        }
    }

    [Fact]
    public async Task RequestsOverTheLimit_CarryTheHeaders()
    {
        var client = EndpointTestSupport.NewClient(_limited);
        HttpResponseMessage response;
        var sent = 0;
        do
        {
            response = await client.GetAsync("/api/login/options");
        } while (response.StatusCode == HttpStatusCode.OK && ++sent <= LowRequestLimitWebApplicationFactory.GeneralLimit);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        AssertSecurityHeaders(response);
    }

    [Theory]
    [InlineData("/api/login/options", FailingRequestsWebApplicationFactory.Unexpected, HttpStatusCode.InternalServerError)]
    [InlineData("/html/login.html", FailingRequestsWebApplicationFactory.Unexpected, HttpStatusCode.InternalServerError)]
    [InlineData("/api/login/options", FailingRequestsWebApplicationFactory.DatabaseDown, HttpStatusCode.ServiceUnavailable)]
    [InlineData("/html/login.html", FailingRequestsWebApplicationFactory.DatabaseDown, HttpStatusCode.ServiceUnavailable)]
    public async Task ErrorsFromTheExceptionHandler_CarryTheHeaders(string path, string failure, HttpStatusCode expected)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(FailingRequestsWebApplicationFactory.FailHeader, failure);

        var response = await EndpointTestSupport.NewClient(_factory).SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        AssertSecurityHeaders(response);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(path.StartsWith("/api") ? "application/json" : "text/html", response.Content.Headers.ContentType?.MediaType);
        // The policy blocks javascript: links, so one on an error page would do nothing.
        Assert.DoesNotContain("javascript:", body);
    }

    /// <summary>Checks every header and returns the nonce the Content-Security-Policy allows.</summary>
    private static string AssertSecurityHeaders(HttpResponseMessage response)
    {
        string Only(string name)
        {
            Assert.True(response.Headers.TryGetValues(name, out var values), $"{name} is missing.");
            return Assert.Single(values!);
        }

        Assert.Equal("nosniff", Only("X-Content-Type-Options"));
        Assert.Equal("DENY", Only("X-Frame-Options"));
        Assert.Equal("strict-origin-when-cross-origin", Only("Referrer-Policy"));
        Assert.Equal("same-origin", Only("Cross-Origin-Opener-Policy"));
        Assert.Equal("same-origin", Only("Cross-Origin-Resource-Policy"));

        var permissions = Only("Permissions-Policy").Split(", ");
        Assert.All(permissions, p => Assert.EndsWith("=()", p));
        foreach (var feature in new[] { "camera", "microphone", "geolocation", "payment", "usb" })
        {
            Assert.Contains($"{feature}=()", permissions);
        }

        var policy = Only("Content-Security-Policy");
        var nonce = Regex.Match(policy, "'nonce-([A-Za-z0-9+/=]+)'").Groups[1].Value;
        Assert.Equal(16, Convert.FromBase64String(nonce).Length);
        Assert.Equal(
            new[]
            {
                "base-uri 'none'",
                "connect-src 'self'",
                "default-src 'self'",
                "font-src 'self'",
                "form-action 'self'",
                "frame-ancestors 'none'",
                "img-src 'self'",
                "object-src 'none'",
                $"script-src 'self' 'nonce-{nonce}'",
                "style-src 'self'"
            },
            policy.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal));
        return nonce;
    }
}
