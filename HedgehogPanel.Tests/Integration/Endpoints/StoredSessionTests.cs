using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Endpoints;

/// <summary>
/// Requests with a session cookie given by hand and none kept, so a test can use a cookie again
/// after the browser would have dropped it, as someone with a copy would.
/// </summary>
internal static class SessionRequests
{
    public const string Me = "/api/me";

    public static async Task<string> SignInAsync(WebApplicationFactory<Program> factory, string username)
    {
        var (_, setCookie) = await Sessions.SignInAsync(factory, username, staySignedIn: true);
        return Sessions.CookieOf(setCookie);
    }

    public static Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> factory, HttpMethod method, string path, string? cookie, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        if (body != null) request.Content = JsonContent.Create(body);
        return Sessions.NewClient(factory).SendAsync(request);
    }

    public static Task<HttpResponseMessage> SignOutAsync(WebApplicationFactory<Program> factory, string cookie) =>
        SendAsync(factory, HttpMethod.Post, "/api/logout", cookie);

    public static bool DropsTheCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("HedgehogAuth=;", StringComparison.Ordinal));

    public static SessionTicket Open(WebApplicationFactory<Program> factory, string cookie)
    {
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
        return new SessionTicket(options, options.TicketDataFormat.Unprotect(Uri.UnescapeDataString(cookie.Split('=', 2)[1]))!);
    }

    /// <summary>What a session cookie holds, read with the application's own keys.</summary>
    public sealed record SessionTicket(CookieAuthenticationOptions Options, AuthenticationTicket Ticket)
    {
        public Guid SessionId => Guid.Parse(Ticket.Principal.FindFirst(SessionPolicy.IdClaimType)!.Value);

        /// <summary>The same cookie with other claims, which only the holder of the keys can make.</summary>
        public string With(Func<IEnumerable<Claim>, IEnumerable<Claim>> change)
        {
            var identity = new ClaimsIdentity(change(Ticket.Principal.Claims), CookieAuthenticationDefaults.AuthenticationScheme);
            return $"HedgehogAuth={Options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity), Ticket.Properties, Ticket.AuthenticationScheme))}";
        }
    }
}

/// <summary>Signing out ends the session itself, not only the browser's copy of its cookie.</summary>
[Collection("IntegrationTests")]
public class SignOutTests : IClassFixture<ThrottledWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly ThrottledWebApplicationFactory _factory;

    public SignOutTests(PostgreSqlFixture db, ThrottledWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    [Fact]
    public async Task ACookieThatWasSignedOut_IsRefusedEverywhere_WhileAnotherSessionOfTheUserGoesOn()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedAdminAsync(_db.ConnectionString, "out_user");
        var cookie = await SessionRequests.SignInAsync(_factory, user.Username);
        var other = await SessionRequests.SignInAsync(_factory, user.Username);

        var signOut = await SessionRequests.SignOutAsync(_factory, cookie);

        Assert.Equal(HttpStatusCode.OK, signOut.StatusCode);
        Assert.True(SessionRequests.DropsTheCookie(signOut));
        foreach (var path in new[] { SessionRequests.Me, "/api/servers", "/api/nodes", "/api/admin/users" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, path, cookie));
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, path, other));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionRequests.SignOutAsync(_factory, cookie)).StatusCode);

        // Signing out is recorded once, and so is using the cookie afterwards, however often.
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_security_events WHERE event_type = 'User.Logout' AND user_id = @user", ("user", user.Guid)));
        Assert.Equal("logout", await ScalarAsync(
            "SELECT string_agg(metadata->>'reason', ',') FROM user_security_events WHERE event_type = 'Session.Revoked' AND user_id = @user", ("user", user.Guid)));
        Assert.Equal("logout", await ScalarAsync(
            "SELECT revoked_reason FROM user_sessions WHERE uuid = @id", ("id", SessionRequests.Open(_factory, cookie).SessionId)));
    }

    [Fact]
    public async Task ARestart_KeepsSessionsAsTheyWere_SignedOutOrNot()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "out_restart");
        var signedOut = await SessionRequests.SignInAsync(_factory, user.Username);
        var signedIn = await SessionRequests.SignInAsync(_factory, user.Username);
        Assert.Equal(HttpStatusCode.OK, (await SessionRequests.SignOutAsync(_factory, signedOut)).StatusCode);

        // A new process with the same database and the same keys.
        await using var restarted = new HedgehogWebApplicationFactory();
        await restarted.InitializeAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(restarted, SessionRequests.Me, signedOut));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(restarted, SessionRequests.Me, signedIn));
    }

    [Fact]
    public async Task SigningInAgainInTheSameBrowser_EndsTheSessionItHad()
    {
        await _db.CleanDatabaseAsync();
        var first = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "out_first");
        var second = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "out_second");
        var elsewhere = await SessionRequests.SignInAsync(_factory, first.Username);
        var before = await SessionRequests.SignInAsync(_factory, first.Username);

        // A failed sign-in changes nothing.
        var failed = await SessionRequests.SendAsync(_factory, HttpMethod.Post, "/api/login", before, new { username = second.Username, password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, before));

        // The same browser signs in as somebody else, still holding its old cookie.
        var login = await SessionRequests.SendAsync(_factory, HttpMethod.Post, "/api/login", before,
            new { username = second.Username, password = EndpointTestSupport.Password });
        var after = Sessions.CookieOf(login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("HedgehogAuth=", StringComparison.Ordinal)));

        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, before));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, after));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, elsewhere));
        Assert.NotEqual(SessionRequests.Open(_factory, before).SessionId, SessionRequests.Open(_factory, after).SessionId);
        Assert.Equal(UserSessionRepository.ReplacedReason, await ScalarAsync(
            "SELECT revoked_reason FROM user_sessions WHERE uuid = @id", ("id", SessionRequests.Open(_factory, before).SessionId)));
    }
}

/// <summary>What a cookie is worth without its stored session, and what signed-out requests get.</summary>
[Collection("IntegrationTests")]
public class StoredSessionTests : IClassFixture<HedgehogWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly HedgehogWebApplicationFactory _factory;

    public StoredSessionTests(PostgreSqlFixture db, HedgehogWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    private Task ExecuteAsync(string sql, params (string, object)[] parameters) => Sessions.ExecuteAsync(_db.ConnectionString, sql, parameters);

    private Task<string?> ScalarAsync(string sql, params (string, object)[] parameters) => Sessions.ScalarAsync(_db.ConnectionString, sql, parameters);

    private Task<string?> ReasonsAsync(Guid user) => ScalarAsync(
        "SELECT string_agg(DISTINCT metadata->>'reason', ',') FROM user_security_events WHERE event_type = 'Session.Revoked' AND user_id = @user", ("user", user));

    [Fact]
    public async Task SigningIn_StoresTheSession()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_new");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = JsonContent.Create(new { username = user.Username, password = EndpointTestSupport.Password, staySignedIn = true })
        };
        request.Headers.TryAddWithoutValidation("User-Agent", new string('x', 2000));

        var login = await Sessions.NewClient(_factory).SendAsync(request);

        var id = SessionRequests.Open(_factory, Sessions.CookieOf(
            login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("HedgehogAuth=", StringComparison.Ordinal)))).SessionId;
        Assert.Equal("true|512|true|true|true", await ScalarAsync(
            "SELECT concat_ws('|', persistent::text, length(user_agent), (user_uuid = @user)::text, (started_at = last_seen_at)::text, (revoked_at IS NULL)::text) " +
            "FROM user_sessions WHERE uuid = @id", ("id", id), ("user", user.Guid)));
    }

    [Fact]
    public async Task ACookieWithoutAStoredSession_IsRefused()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_gone");
        var cookie = await SessionRequests.SignInAsync(_factory, user.Username);
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));

        await ExecuteAsync("DELETE FROM user_sessions");
        var refused = await SessionRequests.SendAsync(_factory, HttpMethod.Get, SessionRequests.Me, cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.True(SessionRequests.DropsTheCookie(refused));
        Assert.Equal("unknown session", await ReasonsAsync(user.Guid));
    }

    [Fact]
    public async Task ACookieWhoseSessionBelongsToAnotherAccount_IsRefused()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_mine");
        var other = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_theirs");
        var cookie = await SessionRequests.SignInAsync(_factory, user.Username);

        await ExecuteAsync("UPDATE user_sessions SET user_uuid = @other", ("other", other.Guid));

        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
        // Nor does that end the other account's session.
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM user_sessions WHERE revoked_at IS NULL"));
    }

    [Fact]
    public async Task ACookieFromBeforeSessionsWereStored_IsOutdated()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_old");
        var ticket = SessionRequests.Open(_factory, await SessionRequests.SignInAsync(_factory, user.Username));
        // Made by hand, the cookie is as good as the panel's own; only the missing claim counts.
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, ticket.With(claims => claims)));

        var old = await SessionRequests.SendAsync(_factory, HttpMethod.Get, SessionRequests.Me,
            ticket.With(claims => claims.Where(c => c.Type != SessionPolicy.IdClaimType)));

        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        Assert.True(SessionRequests.DropsTheCookie(old));
        Assert.Equal("outdated", await ReasonsAsync(user.Guid));
    }

    [Fact]
    public async Task ASessionEndedByAChangeOfItsAccount_StaysEnded_WhenTheAccountChangesBack()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_back");
        var used = await SessionRequests.SignInAsync(_factory, user.Username);

        await ExecuteAsync("UPDATE users SET username = username || '_x' WHERE uuid = @id", ("id", user.Guid));
        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, used));
        await ExecuteAsync("UPDATE users SET username = @name WHERE uuid = @id", ("id", user.Guid), ("name", user.Username));

        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, used));
        Assert.Equal("account changed", await ScalarAsync("SELECT revoked_reason FROM user_sessions"));
    }

    [Fact]
    public async Task ApiCalls_GetAStatusCode_AndPagesARedirect()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "stored_codes");
        var cookie = await SessionRequests.SignInAsync(_factory, user.Username);

        foreach (var (method, path, signedIn) in new[]
                 {
                     (HttpMethod.Get, "/api/me", HttpStatusCode.OK),
                     (HttpMethod.Get, "/api/local-ids/resolve?q=1", HttpStatusCode.OK),
                     (HttpMethod.Get, "/api/admin/users", HttpStatusCode.Forbidden),
                     (HttpMethod.Get, "/api/admin/audit", HttpStatusCode.Forbidden),
                     (HttpMethod.Get, "/api/admin/settings/sessions", HttpStatusCode.Forbidden),
                     (HttpMethod.Get, "/api/admin/daemon-authorities", HttpStatusCode.Forbidden),
                     (HttpMethod.Delete, $"/api/nodes/{Guid.NewGuid()}", HttpStatusCode.Forbidden)
                 })
        {
            var anonymous = await SessionRequests.SendAsync(_factory, method, path, null);
            var plain = await SessionRequests.SendAsync(_factory, method, path, cookie);

            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Null(anonymous.Headers.Location);
            Assert.Equal(signedIn, plain.StatusCode);
            Assert.Null(plain.Headers.Location);
        }

        foreach (var page in new[] { "/", "/html/index.html" })
        {
            var redirected = await SessionRequests.SendAsync(_factory, HttpMethod.Get, page, null);
            Assert.Equal(HttpStatusCode.Redirect, redirected.StatusCode);
            Assert.Equal("/html/login.html", redirected.Headers.Location!.ToString());
        }
    }
}

/// <summary>The application with a database, or only its sessions, that can be made to fail.</summary>
public class FailingDatabaseWebApplicationFactory : HedgehogWebApplicationFactory
{
    public bool DatabaseIsDown { get; set; }

    public bool SessionsCannotBeWritten { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IDbConnectionFactory>(sp =>
                new Connections(this, new NpgsqlConnectionFactory(sp.GetRequiredService<NpgsqlDataSource>())));
            services.AddSingleton<IUserSessionRepository>(sp =>
                new SessionStore(this, new UserSessionRepository(sp.GetRequiredService<IDbConnectionFactory>())));
        });
    }

    private static DatabaseConnectionException Down() => new("db.example", new TimeoutException());

    private sealed class Connections(FailingDatabaseWebApplicationFactory state, IDbConnectionFactory inner) : IDbConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => state.DatabaseIsDown ? throw Down() : inner.CreateConnection();

        public ValueTask<System.Data.IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
            state.DatabaseIsDown ? throw Down() : inner.CreateConnectionAsync(cancellationToken);
    }

    private sealed class SessionStore(FailingDatabaseWebApplicationFactory state, IUserSessionRepository inner) : IUserSessionRepository
    {
        private Task Write(Func<Task> write) => state.SessionsCannotBeWritten ? Task.FromException(Down()) : write();

        public Task<bool> StartAsync(NewUserSession session, AccountSessionState account, Guid? replaces = null) =>
            state.SessionsCannotBeWritten ? Task.FromException<bool>(Down()) : inner.StartAsync(session, account, replaces);

        public Task RevokeAsync(Guid id, Guid userId, string reason, DateTimeOffset at) => Write(() => inner.RevokeAsync(id, userId, reason, at));

        public Task TouchAsync(Guid id, DateTimeOffset at, DateTimeOffset notAfter) => Write(() => inner.TouchAsync(id, at, notAfter));

        public Task<int> DeleteStartedUpToAsync(DateTimeOffset cutoff, int batchSize) => inner.DeleteStartedUpToAsync(cutoff, batchSize);
    }
}

/// <summary>Sessions while the database fails: nothing is granted, and nothing is claimed that did not happen.</summary>
[Collection("IntegrationTests")]
public class SessionDatabaseFailureTests : IClassFixture<FailingDatabaseWebApplicationFactory>, IDisposable
{
    private readonly PostgreSqlFixture _db;
    private readonly FailingDatabaseWebApplicationFactory _factory;

    public SessionDatabaseFailureTests(PostgreSqlFixture db, FailingDatabaseWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    public void Dispose()
    {
        _factory.DatabaseIsDown = false;
        _factory.SessionsCannotBeWritten = false;
    }

    private async Task<string> SignInAsync(string prefix)
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, prefix);
        return await SessionRequests.SignInAsync(_factory, user.Username);
    }

    [Fact]
    public async Task WithoutTheDatabase_NobodyIsSignedIn_ButNobodyLosesTheirSessionEither()
    {
        var cookie = await SignInAsync("down_check");

        _factory.DatabaseIsDown = true;
        var api = await SessionRequests.SendAsync(_factory, HttpMethod.Get, SessionRequests.Me, cookie);
        var signOut = await SessionRequests.SignOutAsync(_factory, cookie);
        var page = await SessionRequests.SendAsync(_factory, HttpMethod.Get, "/", cookie);
        var stranger = await SessionRequests.SendAsync(_factory, HttpMethod.Get, SessionRequests.Me, null);
        _factory.DatabaseIsDown = false;

        // Not 401: nobody knows whether the session is over, and it is not.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, api.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, signOut.StatusCode);
        Assert.Equal("/html/login.html", page.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, stranger.StatusCode);
        foreach (var response in new[] { api, signOut, page }) Assert.False(SessionRequests.DropsTheCookie(response));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
    }

    [Fact]
    public async Task WithAnIdleTimeout_AnOutageEndsNoSession_AndBringsNoneBack()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "down_idle");
            await _factory.Services.GetRequiredService<IPanelSettings>().SetSessionSettingsAsync(168, true, null, 15);
            Task LastSeenAsync(int minutesAgo) => Sessions.ExecuteAsync(_db.ConnectionString,
                "UPDATE user_sessions SET last_seen_at = now() - make_interval(mins => @ago)", ("ago", minutesAgo));
            var cookie = Sessions.CookieOf((await Sessions.SignInAsync(_factory, user.Username, staySignedIn: false)).SetCookie);

            _factory.DatabaseIsDown = true;
            var during = await SessionRequests.SendAsync(_factory, HttpMethod.Get, SessionRequests.Me, cookie);
            _factory.DatabaseIsDown = false;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, during.StatusCode);
            Assert.False(SessionRequests.DropsTheCookie(during));
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));

            // Used while that cannot be written: the panel knows better than the database.
            await LastSeenAsync(10);
            _factory.SessionsCannotBeWritten = true;
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
            await LastSeenAsync(20);
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
            _factory.SessionsCannotBeWritten = false;

            // A request that could not be checked is not a use of the session, which was idle for too long already.
            var idle = Sessions.CookieOf((await Sessions.SignInAsync(_factory, user.Username, staySignedIn: false)).SetCookie);
            await LastSeenAsync(20);
            _factory.DatabaseIsDown = true;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Sessions.GetAsync(_factory, SessionRequests.Me, idle));
            _factory.DatabaseIsDown = false;
            Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, idle));
        }
        finally
        {
            Dispose();
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }

    [Fact]
    public async Task ASignOutThatFails_SaysSo_AndCanBeTriedAgain()
    {
        var cookie = await SignInAsync("down_logout");

        _factory.SessionsCannotBeWritten = true;
        var failed = await SessionRequests.SignOutAsync(_factory, cookie);
        _factory.SessionsCannotBeWritten = false;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.False(SessionRequests.DropsTheCookie(failed));
        Assert.Equal("0", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM user_security_events WHERE event_type = 'User.Logout'"));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));

        Assert.Equal(HttpStatusCode.OK, (await SessionRequests.SignOutAsync(_factory, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
    }

    [Fact]
    public async Task ASessionThatCannotBeStored_IsNotStarted()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "down_login");

        _factory.SessionsCannotBeWritten = true;
        var login = await SessionRequests.SendAsync(_factory, HttpMethod.Post, "/api/login", null,
            new { username = user.Username, password = EndpointTestSupport.Password });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);
        Assert.False(login.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("HedgehogAuth", StringComparison.Ordinal)));
        Assert.Equal("0", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM user_security_events WHERE event_type = 'User.Login.Success'"));
    }

    [Fact]
    public async Task WhenAnEndedSessionCannotBeMarked_TheRequestIsRefusedAnyway_AndTheNextOneMarksIt()
    {
        var cookie = await SignInAsync("down_mark");
        await Sessions.ExecuteAsync(_db.ConnectionString, "UPDATE users SET username = username || '_x'");

        _factory.SessionsCannotBeWritten = true;
        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
        _factory.SessionsCannotBeWritten = false;
        Assert.Equal("0", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM user_sessions WHERE revoked_at IS NOT NULL"));

        Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
        Assert.Equal("account changed", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT revoked_reason FROM user_sessions"));
    }
}

/// <summary>What happens to stored sessions as time passes.</summary>
[Collection("IntegrationTests")]
public class StoredSessionTimeTests : IClassFixture<MovableClockWebApplicationFactory>
{
    private readonly PostgreSqlFixture _db;
    private readonly MovableClockWebApplicationFactory _factory;

    public StoredSessionTimeTests(PostgreSqlFixture db, MovableClockWebApplicationFactory factory)
    {
        _db = db;
        _factory = factory;
    }

    private async Task<TimeSpan> SeenAfterAsync() => TimeSpan.FromSeconds(double.Parse(
        (await Sessions.ScalarAsync(_db.ConnectionString, "SELECT extract(epoch FROM last_seen_at - started_at)::bigint FROM user_sessions"))!));

    [Fact]
    public async Task UsingASession_MovesItsLastSeenTime_AtMostOnceAMinute()
    {
        await _db.CleanDatabaseAsync();
        var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "time_seen");
        var cookie = await SessionRequests.SignInAsync(_factory, user.Username);

        _factory.Clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
        // Written behind the request's back, so it may take a moment.
        for (var i = 0; i < 100 && await SeenAfterAsync() == TimeSpan.Zero; i++) await Task.Delay(50);
        Assert.Equal(TimeSpan.FromSeconds(90), await SeenAfterAsync());

        _factory.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, cookie));
        await Task.Delay(300);
        Assert.Equal(TimeSpan.FromSeconds(90), await SeenAfterAsync());
    }

    [Fact]
    public async Task TheCleanup_DeletesSessionsThatAreOver_AndNoOthers()
    {
        await _db.CleanDatabaseAsync();
        try
        {
            var user = await EndpointTestSupport.SeedUserAsync(_db.ConnectionString, "time_clean");
            var old = await SessionRequests.SignInAsync(_factory, user.Username);
            _factory.Clock.Advance(TimeSpan.FromHours(100));
            var signedOut = await SessionRequests.SignInAsync(_factory, user.Username);
            await SessionRequests.SignOutAsync(_factory, signedOut);
            var recent = await SessionRequests.SignInAsync(_factory, user.Username);
            _factory.Clock.Advance(TimeSpan.FromHours(68));

            var cleanup = ActivatorUtilities.CreateInstance<SessionCleanup>(_factory.Services);
            Assert.Equal(1, await cleanup.CleanUpOnceAsync());

            // The signed-out session stays, so that using its cookie is still recorded with the reason.
            Assert.Equal("2", await Sessions.ScalarAsync(_db.ConnectionString, "SELECT count(*) FROM user_sessions"));
            Assert.Equal(HttpStatusCode.OK, await Sessions.GetAsync(_factory, SessionRequests.Me, recent));
            Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, signedOut));

            // A longer lifetime does not bring back what was deleted.
            await _factory.Services.GetRequiredService<IPanelSettings>().SetSessionSettingsAsync(2160, true, null);
            Assert.Equal(HttpStatusCode.Unauthorized, await Sessions.GetAsync(_factory, SessionRequests.Me, old));
        }
        finally
        {
            await Sessions.ResetAsync(_db.ConnectionString, _factory);
        }
    }
}
