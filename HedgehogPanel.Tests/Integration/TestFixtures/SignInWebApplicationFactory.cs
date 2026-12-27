using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>An answer to a sign-in: its status, how long to wait, and the cookie that makes the browser known.</summary>
public sealed record SignInAnswer(HttpStatusCode Status, string Body, string? RetryAfter, string? SetDeviceCookie)
{
    public bool SignedIn => Status == HttpStatusCode.OK;

    /// <summary>The cookie as the browser sends it back.</summary>
    public string? DeviceCookie => SetDeviceCookie?.Split(';')[0];

    public string? Wait => JsonDocument.Parse(Body).RootElement.GetProperty("lockoutTimeRemaining").GetString();
}

/// <summary>
/// The application for tests of failed sign-ins: clients at addresses the tests choose, which also
/// keeps the limit of ten sign-ins per address out of the way, a clock they move, and a count of the
/// passwords that were checked.
/// </summary>
public class SignInWebApplicationFactory : PasswordWebApplicationFactory
{
    public const string Right = EndpointTestSupport.Password;
    public const string Wrong = "Not_The_Password_1";

    public TestTimeProvider Time { get; } = new();

    public PanelSettings Settings => Services.GetRequiredService<PanelSettings>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(Time));
    }

    public async Task<SignInAnswer> TryAsync(string username, string password, string? address = null, string? deviceCookie = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/login", deviceCookie, new { username, password }, address);
        var device = response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.SingleOrDefault(c => c.StartsWith("HedgehogDevice=", StringComparison.Ordinal))
            : null;
        return new SignInAnswer(response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.RetryAfter?.ToString(), device);
    }

    /// <summary>What a stranger who knows only the username does: enough wrong passwords, each from another address, to lock the account.</summary>
    public async Task LockForStrangersAsync(string username)
    {
        for (var i = 0; i < Settings.Lockout.AccountMaxFailedAttempts; i++)
            await TryAsync(username, Wrong);
        var locked = await TryAsync(username, Right);
        if (locked.Status != HttpStatusCode.Locked)
            throw new Xunit.Sdk.XunitException($"The account is not locked for strangers: {(int)locked.Status}.");
    }

    /// <summary>Changes the settings for failed sign-ins as an administrator would.</summary>
    public Task SetAsync(params (string Name, object Value)[] values) =>
        Settings.SetLockoutAsync(values.ToDictionary(v => LockoutSettings.Find(v.Name)!, v => v.Value), null);

    public void Unlock(string username) => Services.GetRequiredService<IAccountLockoutService>().UnlockEverywhere(username);
}

/// <summary>The same with IPv6 networks grouped into one client.</summary>
public sealed class GroupedIpv6SignInWebApplicationFactory : SignInWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            // The configuration comes from the environment, which every test application shares.
            var config = (HedgehogConfig)services.Last(s => s.ServiceType == typeof(HedgehogConfig)).ImplementationInstance!;
            config.Security.RateLimit.GroupIpv6Networks = true;
        });
    }
}
