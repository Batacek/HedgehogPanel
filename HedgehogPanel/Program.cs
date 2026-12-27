using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace HedgehogPanel;

public class Program
{
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "migrate")
        {
            return Migrate(args.Skip(1).ToArray());
        }
        if (args.FirstOrDefault() == "reset-two-factor")
        {
            return ResetTwoFactorAsync(args.Skip(1).ToArray()).GetAwaiter().GetResult();
        }

        var builder = WebApplication.CreateBuilder(args);

        builder.AddHedgehogServices(args);

        var app = builder.Build();

        app.UseHedgehogMiddleware();

        app.Run();
        return 0;
    }

    /// <summary>
    /// <c>migrate</c>: brings the database schema up to date and exits. It connects as
    /// DB_MIGRATION_USER / DB_MIGRATION_PASSWORD when they are set, so the panel itself can keep
    /// a role that may not change the schema; otherwise as the panel's own role.
    /// </summary>
    private static int Migrate(string[] args)
    {
        try
        {
            DotNetEnv.Env.Load();
        }
        catch { /* no .env file */ }

        var database = ConfigLoader.Load(args).Database;
        var user = Environment.GetEnvironmentVariable("DB_MIGRATION_USER");
        if (!string.IsNullOrEmpty(user))
        {
            database.Username = user;
            database.Password = Environment.GetEnvironmentVariable("DB_MIGRATION_PASSWORD");
        }

        try
        {
            var migrator = new SchemaMigrator(database.ConnectionString);
            var before = migrator.CurrentVersionAsync().GetAwaiter().GetResult();
            var applied = migrator.MigrateAsync().GetAwaiter().GetResult();
            foreach (var warning in migrator.Warnings)
            {
                Console.WriteLine($"Warning: {warning}");
            }

            Console.WriteLine(applied == 0
                ? $"The database schema is up to date (version {before})."
                : $"Applied {applied} migration(s); the database schema is at version {SchemaMigrator.LatestVersion}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Migrating the database failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// <c>reset-two-factor &lt;username&gt;</c>: turns off the two-factor authentication of a user who
    /// has lost the phone and the recovery codes, when no administrator can do it in the panel. Running
    /// it takes access to the server and the panel's configuration. It works while the panel is running.
    /// </summary>
    private static async Task<int> ResetTwoFactorAsync(string[] args)
    {
        var username = args.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(username) || username.StartsWith('-'))
        {
            Console.Error.WriteLine("Usage: dotnet HedgehogPanel.dll reset-two-factor <username>");
            return 1;
        }

        try
        {
            DotNetEnv.Env.Load();
        }
        catch { /* no .env file */ }

        var config = ConfigLoader.Load(args.Skip(1).ToArray());
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(config.Database.ConnectionString);
            var connections = new NpgsqlConnectionFactory(dataSource);
            var account = await new AccountRepository(connections).GetByUsernameAsync(username);
            if (account is null)
            {
                Console.Error.WriteLine($"There is no user called {username}.");
                return 1;
            }

            // The key is not loaded: nothing here reads a secret.
            var twoFactor = new TwoFactorRepository(connections, new AesGcmSecretProtector(new SecretKey(config)));
            if (!await twoFactor.ResetAsync(account.Guid, "two-factor authentication reset on the server"))
            {
                Console.WriteLine($"{account.Username} has no two-factor authentication; nothing was changed.");
                return 0;
            }

            await new DatabaseLoggerService(connections).LogSecurityEventAsync(new SecurityEvent(
                "User.TwoFactor.Reset", account.Guid, null, "command line", null, true,
                new { username = account.Username, performedBy = "command on the server" }));
            Console.WriteLine($"Two-factor authentication of {account.Username} is off, and every session of the account has ended. " +
                              "The password alone is enough to sign in until it is turned on again.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Resetting the two-factor authentication failed: {ex.Message}");
            return 1;
        }
    }
}
