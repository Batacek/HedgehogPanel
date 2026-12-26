using System;
using System.Linq;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL;
using Microsoft.AspNetCore.Builder;

namespace HedgehogPanel;

public class Program
{
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "migrate")
        {
            return Migrate(args.Skip(1).ToArray());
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
}
