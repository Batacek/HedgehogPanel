using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel;
using HedgehogPanel.Application.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// Boots the real application in-memory against the test PostgreSQL database.
/// Database settings and the Development environment are exported as environment
/// variables in the static constructor — before the host is built — because
/// <c>ConfigLoader</c> reads them directly during startup and the cookie security
/// policy depends on the environment being Development (so cookies work over HTTP).
/// </summary>
public class HedgehogWebApplicationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Where the test applications keep the keys that protect sessions.</summary>
    public static readonly string KeysDirectory =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hedgehog-test-keys-" + Guid.NewGuid().ToString("N"));

    static HedgehogWebApplicationFactory()
    {
        // Database credentials are taken from the project's .env file (see TestDatabaseConfig).
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("DB_HOST", TestDatabaseConfig.Host);
        Environment.SetEnvironmentVariable("DB_PORT", TestDatabaseConfig.Port.ToString());
        Environment.SetEnvironmentVariable("DB_USER", TestDatabaseConfig.Username);
        Environment.SetEnvironmentVariable("DB_PASSWORD", TestDatabaseConfig.Password);
        Environment.SetEnvironmentVariable("DB_NAME", TestDatabaseConfig.Database);

        // The background checks would change node status behind the tests' backs.
        Environment.SetEnvironmentVariable("Daemon__PollingEnabled", "false");

        // The lowest bcrypt work factor, accepted in Development only, keeps the many logins fast.
        Environment.SetEnvironmentVariable("Security__Passwords__WorkFactor", TestPasswords.WorkFactor.ToString());

        // The same key as repositories the tests build themselves, so both read each other's daemon tokens.
        Environment.SetEnvironmentVariable("Security__SecretKey", TestSecrets.Key);

        // Endpoint tests replace the daemon service with a mock; pairing without TLS keeps their codes short.
        Environment.SetEnvironmentVariable("Daemon__UseTls", "false");

        // Session keys go to a directory of the test run, not into the source tree. Every test
        // application of the run shares it, as restarts of one panel would.
        Environment.SetEnvironmentVariable("Security__DataProtectionKeysPath", KeysDirectory);
    }

    /// <summary>
    /// Starts the application before the class's first test. The test host runs in
    /// Development, so it is a demo panel and creates the demo accounts and sample servers as
    /// it starts; starting it here means each test's own database cleanup removes them again,
    /// instead of the first test of a class finding them.
    /// </summary>
    public Task InitializeAsync()
    {
        _ = Services;
        return Task.CompletedTask;
    }

    // WebApplicationFactory disposes itself; xUnit calls Dispose on class fixtures.
    Task IAsyncLifetime.DisposeAsync() => Task.CompletedTask;

    /// <summary>When true, antiforgery validation is replaced with a no-op so POST/PUT/DELETE
    /// endpoints can be exercised directly without juggling CSRF tokens.</summary>
    protected virtual bool DisableAntiforgery => true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            // Tests seed security events and sessions from long ago; the hourly cleanups would
            // delete them behind their backs. Tests of the cleanups run them themselves.
            foreach (var cleanup in services.Where(s => s.ServiceType == typeof(IHostedService)
                         && (s.ImplementationType == typeof(AuditLogRetention) || s.ImplementationType == typeof(SessionCleanup)
                             || s.ImplementationType == typeof(KnownAddressCleanup))).ToList())
                services.Remove(cleanup);
        });
        if (DisableAntiforgery)
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAntiforgery, NoOpAntiforgery>();
            });
        }
    }

    /// <summary>No-op antiforgery so state-changing requests skip CSRF validation in tests.</summary>
    private sealed class NoOpAntiforgery : IAntiforgery
    {
        private static AntiforgeryTokenSet Tokens =>
            new("test-request-token", "test-cookie-token", "__RequestVerificationToken", "X-CSRF-Token");

        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => Tokens;
        public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => Tokens;
        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);
        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
        public void SetCookieTokenAndHeader(HttpContext httpContext) { }
    }
}

/// <summary>
/// Variant of the factory that keeps the real antiforgery middleware active,
/// used to verify that CSRF protection rejects unprotected state-changing requests.
/// </summary>
public class AntiforgeryEnabledWebApplicationFactory : HedgehogWebApplicationFactory
{
    protected override bool DisableAntiforgery => false;
}
