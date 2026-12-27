using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// The whole application in a chosen environment, reached under several host names, with one
/// trusted proxy and connections from a chosen address. Keeps what goes to the log and counts
/// how often a request's body was read.
/// </summary>
public abstract class HttpsWebApplicationFactory(string environment, Action<HttpsConfig>? configure = null) : ProductionModeWebApplicationFactory
{
    public const string Panel = "panel.example.com";
    public const string Proxy = "10.0.0.1";
    public const string RemoteHeader = "X-Test-Remote-Address";

    /// <summary>Host names the panel answers to, those that only look like the local machine among them.</summary>
    private static readonly string[] Hosts =
    [
        Panel, "localhost", "127.0.0.1", "127.8.9.10", "[::1]",
        "localhost.example.com", "notlocalhost", "127.0.0.1.example.com", "128.0.0.1", "10.0.0.5", "[fd00::1]"
    ];

    private int _bodyReads;

    public int BodyReads => _bodyReads;

    public CollectedLog Log { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment(environment);
        builder.ConfigureTestServices(services =>
        {
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            // The low work factor the tests use is refused outside Development; the lowest allowed there will do.
            config.Security.Passwords.WorkFactor = Math.Max(config.Security.Passwords.WorkFactor, 10);
            configure?.Invoke(config.Security.Https);

            services.PostConfigure<HostFilteringOptions>(options => options.AllowedHosts = Hosts);
            services.PostConfigure<ForwardedHeadersOptions>(options =>
            {
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
                options.KnownProxies.Add(IPAddress.Parse(Proxy));
            });
            services.AddTransient<IStartupFilter>(_ => new Network(() => Interlocked.Increment(ref _bodyReads)));
            ThrottleTestServices.WithoutTimedFlush(services);

            // The application makes its loggers after this.
            Serilog.Log.Logger = new LoggerConfiguration().Enrich.With<ControlCharacterEnricher>().WriteTo.Sink(Log).CreateLogger();
        });
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string host = Panel, string remote = "203.0.113.5",
        object? body = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path) { Headers = { Host = host } };
        request.Headers.Add(RemoteHeader, remote);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        if (body != null) request.Content = JsonContent.Create(body);
        return EndpointTestSupport.NewClient(this).SendAsync(request);
    }

    /// <summary>Stands in for the network, ahead of the whole pipeline.</summary>
    private sealed class Network(Action bodyRead) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Parse(ctx.Request.Headers[RemoteHeader].ToString());
                ctx.Request.Body = new CountedStream(ctx.Request.Body, bodyRead);
                return nextMiddleware();
            });
            next(app);
        };
    }

    private sealed class CountedStream(Stream inner, Action read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { read(); return inner.Read(buffer, offset, count); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { read(); return inner.ReadAsync(buffer, cancellationToken); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public sealed class CollectedLog : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        public void Emit(LogEvent logEvent)
        {
            lock (_events) _events.Add(logEvent);
        }

        public IReadOnlyList<string> Lines(LogEventLevel from = LogEventLevel.Verbose)
        {
            lock (_events) return _events.Where(e => e.Level >= from).Select(e => $"{e.RenderMessage()} {e.Exception}").ToList();
        }

        public void Clear()
        {
            lock (_events) _events.Clear();
        }
    }
}

public sealed class HttpsRequiredWebApplicationFactory() : HttpsWebApplicationFactory(Environments.Production);

public sealed class HttpsNotRequiredWebApplicationFactory() : HttpsWebApplicationFactory(Environments.Production, https => https.RequireHttps = false);

public sealed class HttpsRedirectWebApplicationFactory() : HttpsWebApplicationFactory(Environments.Production, https => https.RedirectToHttps = true);

public sealed class HttpsDevelopmentWebApplicationFactory() : HttpsWebApplicationFactory(Environments.Development);

/// <summary>Passwords only over HTTPS: what is refused over plain HTTP, and when.</summary>
[Collection("IntegrationTests")]
public class HttpsRequirementTests : IClassFixture<HttpsRequiredWebApplicationFactory>
{
    private const string Panel = HttpsWebApplicationFactory.Panel;
    private const string Proxy = HttpsWebApplicationFactory.Proxy;
    private const string SetupPage = "/html/setup.html";
    private const string Secret = "Never_To_Be_Seen_1";

    private readonly PostgreSqlFixture _db;
    private readonly HttpsRequiredWebApplicationFactory _factory;

    public HttpsRequirementTests(PostgreSqlFixture db, HttpsRequiredWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
        // So that the setup page is served instead of leading to the sign-in page.
        _factory.Setup.Begin();
    }

    [Theory]
    [InlineData("/html/login.html")]
    [InlineData("/html/setup.html")]
    [InlineData("/HTML/Login.HTML")]
    public async Task Pages_AreReplacedByAnExplanation(string path)
    {
        var response = await _factory.SendAsync(HttpMethod.Get, path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("HTTPS required", page);
        Assert.Contains("href=\"https://panel.example.com/\"", page);
        Assert.Contains("X-Forwarded-Proto", page);
        Assert.DoesNotContain("<form", page);
        Assert.DoesNotContain("<script", page);
        Assert.DoesNotContain("javascript:", page);
        AssertRefusal(response);
    }

    [Fact]
    public async Task ThePage_LinksNowhere_WhenAProxyReplacedTheHost()
    {
        var response = await _factory.SendAsync(HttpMethod.Get, "/html/login.html", "127.0.0.1:5050", Proxy, headers: [("X-Forwarded-Proto", "http")]);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("HTTPS required", page);
        Assert.DoesNotContain("<a ", page);
        Assert.DoesNotContain("127.0.0.1", page);
    }

    [Theory]
    [InlineData("POST", "/api/login")]
    [InlineData("POST", "/api/login/two-factor")]
    [InlineData("POST", "/api/setup/start")]
    [InlineData("POST", "/api/setup/complete")]
    [InlineData("POST", "/api/account/password")]
    [InlineData("POST", "/api/account/two-factor/setup")]
    [InlineData("POST", "/api/account/two-factor/enable")]
    [InlineData("POST", "/api/account/two-factor/disable")]
    [InlineData("POST", "/api/account/two-factor/recovery-codes")]
    [InlineData("POST", "/api/admin/users")]
    [InlineData("PUT", "/api/admin/users/alice/password")]
    public async Task RequestsWithAPassword_AreRefused_WithoutBeingRead(string method, string path)
    {
        var reads = _factory.BodyReads;
        _factory.Log.Clear();

        var response = await _factory.SendAsync(new HttpMethod(method), path, body: new
        {
            username = "alice", email = "alice@hedgehog.batacek.eu", password = Secret, currentPassword = Secret, newPassword = Secret, code = Secret
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(answer.GetProperty("httpsRequired").GetBoolean());
        Assert.Contains("https://", answer.GetProperty("error").GetString());
        AssertRefusal(response);
        Assert.Equal(reads, _factory.BodyReads);
        Assert.DoesNotContain(_factory.Log.Lines(), line => line.Contains(Secret));
    }

    [Theory]
    // A trusted proxy that says HTTPS.
    [InlineData(Panel, Proxy, "https", true)]
    [InlineData("localhost", Proxy, "https", true)]
    // One that says plain HTTP or nothing, and somebody else who says HTTPS.
    [InlineData(Panel, Proxy, "http", false)]
    [InlineData(Panel, Proxy, null, false)]
    [InlineData(Panel, "10.0.0.9", "https", false)]
    [InlineData(Panel, "127.0.0.1", null, false)]
    // The panel's own machine, from its loopback address or from Docker's gateway.
    [InlineData("localhost", "127.0.0.1", null, true)]
    [InlineData("localhost", "172.30.120.1", null, true)]
    [InlineData("localhost:5050", "172.30.120.1", null, true)]
    [InlineData("LocalHost", "172.30.120.1", null, true)]
    [InlineData("127.0.0.1", "172.30.120.1", null, true)]
    [InlineData("127.0.0.1:5050", "172.30.120.1", null, true)]
    [InlineData("127.8.9.10", "172.30.120.1", null, true)]
    [InlineData("[::1]", "172.30.120.1", null, true)]
    [InlineData("[::1]:5050", "172.30.120.1", null, true)]
    // Behind a proxy that puts its own address for the panel into the Host header, but says how it was asked.
    [InlineData("localhost", Proxy, "http", false)]
    [InlineData("127.0.0.1:5050", Proxy, "http", false)]
    // Nobody has to believe that from anyone else.
    [InlineData("localhost", "10.0.0.9", "http", true)]
    // Only the names of this machine.
    [InlineData("localhost.example.com", "127.0.0.1", null, false)]
    [InlineData("notlocalhost", "127.0.0.1", null, false)]
    [InlineData("127.0.0.1.example.com", "127.0.0.1", null, false)]
    [InlineData("128.0.0.1", "127.0.0.1", null, false)]
    [InlineData("10.0.0.5", "127.0.0.1", null, false)]
    [InlineData("[fd00::1]", "127.0.0.1", null, false)]
    public async Task TheHostNameAndATrustedProxy_DecideWhetherItIsSafe(string host, string remote, string? forwardedProto, bool allowed)
    {
        var headers = forwardedProto == null ? [] : new[] { ("X-Forwarded-Proto", forwardedProto), ("X-Forwarded-For", "203.0.113.5") };

        var response = await _factory.SendAsync(HttpMethod.Get, SetupPage, host, remote, headers: headers);

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(allowed, (await response.Content.ReadAsStringAsync()).Contains("<form"));
    }

    [Fact]
    public async Task WhatTheForwardedHeadersLeaveBehind_IsNoUseToAClientThatSendsItItself()
    {
        var response = await _factory.SendAsync(HttpMethod.Get, SetupPage, headers: [("X-Original-Proto", "https"), ("X-Original-For", "127.0.0.1:1")]);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AHostThePanelDoesNotAnswerTo_IsStillRefusedFirst()
    {
        var response = await _factory.SendAsync(HttpMethod.Get, SetupPage, host: "elsewhere.example.org");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("elsewhere", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WhatTakesNoPassword_WorksOverPlainHttp()
    {
        Assert.Equal(HttpStatusCode.OK, (await _factory.SendAsync(HttpMethod.Get, "/api/login/options")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _factory.SendAsync(HttpMethod.Get, "/api/setup/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _factory.SendAsync(HttpMethod.Get, "/html/css/login.css")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _factory.SendAsync(HttpMethod.Get, "/html/error-pages/css/error.css")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.SendAsync(HttpMethod.Get, "/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await _factory.SendAsync(HttpMethod.Get, "/")).StatusCode);
    }

    [Fact]
    public async Task ASession_GoesOnWorking_WithoutPasswords()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "https_user");
        var signIn = await _factory.SendAsync(HttpMethod.Post, "/api/login", remote: Proxy, body: new { username = user.Username, password = EndpointTestSupport.Password },
            headers: [("X-Forwarded-Proto", "https"), ("X-Forwarded-For", "203.0.113.20")]);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var cookie = ("Cookie", string.Join("; ", signIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));

        Assert.Equal(HttpStatusCode.OK, (await _factory.SendAsync(HttpMethod.Get, "/api/me", headers: [cookie])).StatusCode);
        // No form there for somebody who is signed in.
        Assert.Equal("/", (await _factory.SendAsync(HttpMethod.Get, "/html/login.html", headers: [cookie])).Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.SendAsync(HttpMethod.Post, "/api/account/password",
            body: new { currentPassword = EndpointTestSupport.Password, newPassword = Secret }, headers: [cookie])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _factory.SendAsync(HttpMethod.Post, "/api/logout", headers: [cookie])).StatusCode);
    }

    [Theory]
    [InlineData(Proxy, "203.0.113.31", null, null, "has no X-Forwarded-Proto header")]
    [InlineData("10.0.0.32", null, "https", null, "from an address the panel does not trust")]
    [InlineData(Proxy, "203.0.113.33", "http", null, "was asked over plain HTTP")]
    // Whatever the client says itself, the header that was not believed comes first.
    [InlineData("10.0.0.34", null, "https", "http", "from an address the panel does not trust")]
    public async Task TheLog_SaysWhoAskedForWhat_AndWhatToChange(string remote, string? forwardedFor, string? forwardedProto, string? originalProto, string advice)
    {
        _factory.Log.Clear();
        var headers = new List<(string, string)>();
        if (forwardedFor != null) headers.Add(("X-Forwarded-For", forwardedFor));
        if (forwardedProto != null) headers.Add(("X-Forwarded-Proto", forwardedProto));
        if (originalProto != null) headers.Add(("X-Original-Proto", originalProto));

        await _factory.SendAsync(HttpMethod.Get, "/html/login.html", remote: remote, headers: headers.ToArray());

        var line = Assert.Single(_factory.Log.Lines(LogEventLevel.Warning));
        Assert.Contains("/html/login.html", line);
        Assert.Contains($"Host=\"{Panel}\"", line);
        Assert.Contains($"IP=\"{forwardedFor ?? remote}\"", line);
        Assert.Contains(advice, line);
    }

    [Fact]
    public async Task AFloodOfRefusals_IsRecordedOncePerClient_WithoutWhatTheClientWrote()
    {
        var throttle = _factory.Services.GetRequiredService<SecurityEventThrottle>();
        throttle.Roll();
        await _db.CleanDatabaseAsync();
        _factory.Log.Clear();

        for (var i = 0; i < 20; i++)
        {
            await _factory.SendAsync(HttpMethod.Put, $"/api/admin/users/forged%0Aline{i}/password", remote: "203.0.113.40", body: new { newPassword = Secret });
        }

        var line = Assert.Single(_factory.Log.Lines(LogEventLevel.Warning), l => l.Contains("over plain HTTP"));
        Assert.Contains("/api/admin/users/{username}/password", line);
        Assert.DoesNotContain("forged", line);
        Assert.Equal(1, await ThrottleTestServices.CountAsync(_db.ConnectionString, HttpsRequirement.EventType));
        await throttle.FlushAsync();
        Assert.Contains(HttpsRequirement.EventType, _factory.Log.Lines().Last(l => l.Contains(SecurityEventThrottle.SummaryEventType)));
    }

    private static void AssertRefusal(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Contains("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }
}

/// <summary>When plain HTTP is not refused: switched off, redirected before that, or in Development.</summary>
[Collection("IntegrationTests")]
public class HttpsRequirementSettingsTests(PostgreSqlFixture db)
{
    [Fact]
    public async Task SwitchedOff_PlainHttpIsAccepted_WithAWarningAtStartup()
    {
        await using var factory = new HttpsNotRequiredWebApplicationFactory();

        await SignInOverPlainHttpAsync(factory);

        Assert.Contains(factory.Log.Lines(LogEventLevel.Warning), line => line.Contains("RequireHttps is off"));
    }

    [Fact]
    public async Task InDevelopment_PlainHttpIsAccepted()
    {
        await using var factory = new HttpsDevelopmentWebApplicationFactory();

        await SignInOverPlainHttpAsync(factory);

        Assert.DoesNotContain(factory.Log.Lines(), line => line.Contains("RequireHttps is off"));
    }

    [Fact]
    public async Task ARedirectToHttps_ComesFirst()
    {
        await using var factory = new HttpsRedirectWebApplicationFactory();

        var page = await factory.SendAsync(HttpMethod.Get, "/html/login.html");
        var signIn = await factory.SendAsync(HttpMethod.Post, "/api/login", body: new { username = "a", password = "b" });

        Assert.Equal(HttpStatusCode.PermanentRedirect, page.StatusCode);
        Assert.Equal("https://panel.example.com/html/login.html", page.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.PermanentRedirect, signIn.StatusCode);
    }

    private async Task SignInOverPlainHttpAsync(HttpsWebApplicationFactory factory)
    {
        await db.CleanDatabaseAsync();
        factory.Setup.Begin();
        var user = await EndpointTestSupport.SeedUserAsync(db.ConnectionString, "plain_user");

        Assert.Equal(HttpStatusCode.OK, (await factory.SendAsync(HttpMethod.Get, "/html/setup.html")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await factory.SendAsync(HttpMethod.Post, "/api/login",
            body: new { username = user.Username, password = EndpointTestSupport.Password })).StatusCode);
    }
}

/// <summary>
/// Which endpoints are refused over plain HTTP. A new endpoint that takes a password or a code but
/// forgets <c>RequireHttps()</c> is caught here.
/// </summary>
[Collection("IntegrationTests")]
public class HttpsRequiredEndpointsTests(HedgehogWebApplicationFactory factory) : IClassFixture<HedgehogWebApplicationFactory>
{
    private static readonly string[] Listed =
    [
        "GET /html/login.html",
        "GET /html/setup.html",
        "POST /api/account/password",
        "POST /api/account/two-factor/disable",
        "POST /api/account/two-factor/enable",
        "POST /api/account/two-factor/recovery-codes",
        "POST /api/account/two-factor/setup", // answers with the secret of the app
        "POST /api/admin/users",
        "POST /api/login",
        "POST /api/login/two-factor",
        "POST /api/setup/complete",
        "POST /api/setup/start", // the setup code
        "PUT /api/admin/users/{username}/password"
    ];

    [Fact]
    public void OnlyTheListedEndpoints_AreRefusedOverPlainHttp()
    {
        Assert.Equal(Listed, Endpoints().Where(IsRefused).Select(Describe).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryEndpointThatTakesAPasswordOrACode_IsRefusedOverPlainHttp()
    {
        var taking = Endpoints().Where(TakesASecret).ToList();
        var forgotten = taking.Where(e => !IsRefused(e)).Select(Describe).ToList();

        // Finds the ones there are, or it would not find a new one either.
        Assert.Contains("POST /api/login", taking.Select(Describe));
        Assert.Contains("PUT /api/admin/users/{username}/password", taking.Select(Describe));
        Assert.Contains("POST /api/login/two-factor", taking.Select(Describe));
        Assert.Contains("POST /api/account/two-factor/enable", taking.Select(Describe));
        Assert.True(forgotten.Count == 0,
            $"These endpoints take a password or a code, but answer over plain HTTP: {string.Join(", ", forgotten)}. Add .RequireHttps().");
    }

    /// <summary>
    /// A daemon's pairing code. It works once, for a panel that reaches the daemon, and says nothing
    /// about anyone's account.
    /// </summary>
    private const string PairingEndpoint = "POST /api/nodes/{id}/register";

    /// <summary>Whether something in the request's body, or in the objects inside it, is named like a password or a code.</summary>
    private static bool TakesASecret(RouteEndpoint endpoint) =>
        Describe(endpoint) != PairingEndpoint &&
        endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType is { } body && HasSecret(body, []);

    private static bool HasSecret(Type type, HashSet<Type> seen) =>
        type.Assembly == typeof(Program).Assembly && seen.Add(type) &&
        type.GetProperties().Any(p => p.Name.Contains("password", StringComparison.OrdinalIgnoreCase)
                                      || p.Name.EndsWith("code", StringComparison.OrdinalIgnoreCase)
                                      || new[] { p.PropertyType, p.PropertyType.GetElementType() }.Concat(p.PropertyType.GetGenericArguments())
                                          .Any(t => t != null && HasSecret(t, seen)));

    private static bool IsRefused(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<HttpsRequiredMetadata>() != null;

    private IEnumerable<RouteEndpoint> Endpoints() => factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

    private static string Describe(RouteEndpoint endpoint) =>
        $"{string.Join("|", endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])} {endpoint.RoutePattern.RawText}";
}
