using System;
using System.Threading;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.Extensions.Hosting;
using Moq;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// Password hashes for seeded test accounts, made the way the panel makes them but with the
/// lowest bcrypt work factor, which the panel accepts in Development and the test host runs with.
/// </summary>
public static class TestPasswords
{
    public const int WorkFactor = 4;

    private static readonly Lazy<BcryptPasswordHasher> Hasher = new(() => NewHasher());

    /// <summary>Hashes <paramref name="password"/> as the test host would.</summary>
    public static string Hash(string password) => Hasher.Value.Hash(password);

    /// <summary>A hasher with the test work factor and, optionally, a pepper.</summary>
    public static BcryptPasswordHasher NewHasher(int workFactor = WorkFactor, string? pepper = null, string environment = "Development")
    {
        var config = new HedgehogConfig();
        config.Security.Passwords.WorkFactor = workFactor;
        if (pepper != null)
        {
            config.Security.Passwords.UsePepper = true;
            config.Security.Passwords.Pepper = pepper;
        }

        var accounts = new Mock<IAccountRepository>();
        accounts.Setup(a => a.CountPasswordHashesStartingWithAsync(It.IsAny<string>())).ReturnsAsync(0);
        var loaded = new PasswordPepper(config, accounts.Object);
        loaded.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns(environment);

        return new BcryptPasswordHasher(config, loaded, host.Object);
    }
}
