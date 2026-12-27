using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Entities;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// The application for tests of two-factor authentication: every request from an address of its own
/// unless a test gives one, no cookies kept, and a clock the tests move, which decides the codes too.
/// </summary>
public class TwoFactorWebApplicationFactory : SignInWebApplicationFactory
{
    public const string SignInRoute = "/api/login/two-factor";
    public const string AccountRoute = "/api/account/two-factor";

    public DateTimeOffset Now => Time.GetUtcNow();

    /// <summary>An account that has it on, and what its owner has at hand.</summary>
    public async Task<(Account Account, TestAuthenticator App)> SeedAsync(string connectionString, string prefix, bool admin = false)
    {
        var account = admin
            ? await EndpointTestSupport.SeedAdminAsync(connectionString, prefix)
            : await EndpointTestSupport.SeedUserAsync(connectionString, prefix);
        return (account, await TestTwoFactor.TurnOnAsync(connectionString, account.Guid, Now));
    }

    /// <summary>The first step with the right password. Gives the cookie for the second one.</summary>
    public async Task<string> PasswordStepAsync(string username, bool staySignedIn = false, string? address = null, string? device = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/login", device, new { username, password = Right, staySignedIn }, address);
        return CookieOf(response, "HedgehogSignIn")
               ?? throw new Xunit.Sdk.XunitException($"The first step gave no cookie for the second: {(int)response.StatusCode}.");
    }

    public Task<HttpResponseMessage> CodeStepAsync(string? cookies, string code, string? address = null) =>
        SendAsync(HttpMethod.Post, SignInRoute, cookies, new { code }, address);

    /// <summary>Both steps. Gives the session cookie.</summary>
    public async Task<string> SignInWithCodeAsync(string username, string code, bool staySignedIn = false) =>
        SessionCookieOf(await CodeStepAsync(await PasswordStepAsync(username, staySignedIn), code)).Split(';')[0];

    public static string? CookieOf(HttpResponseMessage response, string name) => CookieLineOf(response, name)?.Split(';')[0];

    /// <summary>The whole Set-Cookie line, or null when there is none.</summary>
    public static string? CookieLineOf(HttpResponseMessage response, string name) => CookieLinesOf(response).SingleOrDefault(c => c.StartsWith(name + "=", StringComparison.Ordinal));

    public static IEnumerable<string> CookieLinesOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [];

    public static async Task<JsonElement> BodyOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    public static async Task<string?> FailureOf(HttpResponseMessage response) =>
        (await BodyOf(response)).TryGetProperty("failure", out var failure) ? failure.GetString() : null;
}
