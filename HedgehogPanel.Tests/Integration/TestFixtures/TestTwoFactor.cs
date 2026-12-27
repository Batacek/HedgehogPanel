using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>What a user has at hand: the app on the phone and the recovery codes on paper.</summary>
public sealed record TestAuthenticator(byte[] Secret, IReadOnlyList<string> RecoveryCodes)
{
    /// <summary>The code the app shows at a time, or some steps later or earlier.</summary>
    public string CodeAt(DateTimeOffset time, int steps = 0) => Totp.CodeAt(Secret, Totp.StepAt(time) + steps);

    /// <summary>Six digits that are not a code for any step near <paramref name="time"/>.</summary>
    public string WrongCodeAt(DateTimeOffset time) =>
        Enumerable.Range(0, 100).Select(n => n.ToString("D6")).First(code => Enumerable.Range(-3, 7).All(steps => CodeAt(time, steps) != code));
}

/// <summary>Accounts with two-factor authentication, without going through the page that turns it on.</summary>
public static class TestTwoFactor
{
    /// <summary>With the secret key of the test application, so both read each other's secrets.</summary>
    public static TwoFactorRepository Repository(string connectionString) =>
        new(new EndpointTestConnectionFactory(connectionString), TestSecrets.Protector());

    /// <summary>Turns it on for an account at <paramref name="at"/>. No code has been used yet.</summary>
    public static async Task<TestAuthenticator> TurnOnAsync(string connectionString, Guid userId, DateTimeOffset at)
    {
        var authenticator = new TestAuthenticator(Totp.NewSecret(), RecoveryCodes.NewSet());
        var account = (await PasswordWebApplicationFactory.Accounts(connectionString).GetSessionStateAsync(userId))!;
        var session = new NewUserSession(Guid.NewGuid(), userId, at, false, "203.0.113.1", null);
        var state = await Repository(connectionString).EnableAsync(account, authenticator.Secret, Totp.StepAt(at) - 10, authenticator.RecoveryCodes, session);
        if (state?.TwoFactorId is null) throw new Xunit.Sdk.XunitException("Two-factor authentication could not be turned on.");
        return authenticator;
    }

    /// <summary>The opposite of <see cref="Totp.ToBase32"/>, as an app reads the secret.</summary>
    public static byte[] FromBase32(string text)
    {
        var bits = string.Concat(text.Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        return bits.Chunk(8).Where(b => b.Length == 8).Select(b => Convert.ToByte(new string(b), 2)).ToArray();
    }
}
