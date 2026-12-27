using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// The application with clients at addresses the tests choose, so the limits per client do not get
/// in the way, and with a hook right after a password was checked, to make something else happen
/// at exactly that moment.
/// </summary>
public class PasswordWebApplicationFactory : HedgehogWebApplicationFactory
{
    private const string RemoteHeader = "X-Test-Remote-Address";

    private static int _clients;
    private int _longestPassword;
    private int _passwordsChecked;

    /// <summary>Runs after every check of a password, with the password and the outcome.</summary>
    public Action<string, PasswordCheck>? AfterCheck { get; set; }

    /// <summary>How many passwords were checked, those for names without an account included.</summary>
    public int PasswordsChecked => Volatile.Read(ref _passwordsChecked);

    /// <summary>The length of the longest password that was ever hashed or checked.</summary>
    public int LongestPassword => Volatile.Read(ref _longestPassword);

    /// <summary>An address nobody else has used.</summary>
    public static string NewAddress()
    {
        var number = Interlocked.Increment(ref _clients);
        return $"198.18.{number / 250}.{number % 250 + 1}";
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddTransient<IStartupFilter, RemoteAddressFromHeader>();
            services.AddSingleton<IPasswordHasher>(sp => new HookedHasher(this, ActivatorUtilities.CreateInstance<BcryptPasswordHasher>(sp)));
        });
    }

    /// <summary>Sends a request with a session cookie given by hand, from a new address unless one is given.</summary>
    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? cookie, object? body = null, string? address = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(RemoteHeader, address ?? NewAddress());
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        if (body != null) request.Content = JsonContent.Create(body);
        return CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false }).SendAsync(request);
    }

    public Task<HttpResponseMessage> TrySignInAsync(string username, string password, bool staySignedIn = false) =>
        SendAsync(HttpMethod.Post, "/api/login", null, new { username, password, staySignedIn });

    /// <summary>Signs in and returns the cookie, or throws.</summary>
    public async Task<string> SignInAsync(string username, string password = EndpointTestSupport.Password, bool staySignedIn = false) =>
        SessionCookieOf(await TrySignInAsync(username, password, staySignedIn)).Split(';')[0];

    public Task<HttpResponseMessage> ChangeAsync(string? cookie, string currentPassword, string newPassword, string? address = null) =>
        SendAsync(HttpMethod.Post, "/api/account/password", cookie, new { currentPassword, newPassword }, address);

    public async Task<HttpStatusCode> StatusOfAsync(string cookie, string path = "/api/me") =>
        (await SendAsync(HttpMethod.Get, path, cookie)).StatusCode;

    /// <summary>The whole Set-Cookie line of the session cookie; fails when there is none.</summary>
    public static string SessionCookieOf(HttpResponseMessage response) =>
        SessionCookiesOf(response).SingleOrDefault()
        ?? throw new Xunit.Sdk.XunitException($"No session cookie in the answer {(int)response.StatusCode}.");

    public static IEnumerable<string> SessionCookiesOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.Where(c => c.StartsWith("HedgehogAuth=", StringComparison.Ordinal))
            : [];

    /// <summary>Inserts a user with the given password hash, made as the application makes them unless given.</summary>
    public static async Task<Account> SeedAsync(string connectionString, string username, string? passwordHash)
    {
        var account = new Account(Guid.NewGuid(), username, $"{username}@hedgehog.batacek.eu");
        await Accounts(connectionString).CreateAsync(account, passwordHash ?? TestPasswords.Hash(EndpointTestSupport.Password));
        return account;
    }

    public static IAccountRepository Accounts(string connectionString) => new AccountRepository(new EndpointTestConnectionFactory(connectionString));

    private sealed class HookedHasher(PasswordWebApplicationFactory state, IPasswordHasher inner) : IPasswordHasher
    {
        public string Hash(string password)
        {
            Note(password);
            return inner.Hash(password);
        }

        public PasswordCheck Verify(string password, string storedHash)
        {
            Note(password);
            Interlocked.Increment(ref state._passwordsChecked);
            var check = inner.Verify(password, storedHash);
            state.AfterCheck?.Invoke(password, check);
            return check;
        }

        public void VerifyAgainstDummy(string password)
        {
            Note(password);
            Interlocked.Increment(ref state._passwordsChecked);
            inner.VerifyAgainstDummy(password);
        }

        private void Note(string password)
        {
            int longest;
            while (password.Length > (longest = state.LongestPassword))
                Interlocked.CompareExchange(ref state._longestPassword, password.Length, longest);
        }
    }

    /// <summary>Stands in for the network, ahead of the whole pipeline: the address the connection came from.</summary>
    private sealed class RemoteAddressFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                var remote = ctx.Request.Headers[RemoteHeader].ToString();
                if (remote.Length > 0) ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
                return nextMiddleware();
            });
            next(app);
        };
    }
}
