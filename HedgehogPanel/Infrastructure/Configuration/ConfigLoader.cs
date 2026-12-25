using System;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace HedgehogPanel.Infrastructure.Configuration;

public static class ConfigLoader
{
    public static HedgehogConfig Load(string[] args)
    {
        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production";

        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            .AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args)
            .Build();

        var config = new HedgehogConfig();
        configuration.Bind(config);

        // Written as a JSON array or as Daemon__AllowedNetworks__0, these would bind to nothing and
        // the panel would run without the restriction somebody meant to set.
        foreach (var name in new[] { nameof(DaemonConfig.AllowedNetworks), nameof(DaemonConfig.DeniedNetworks) })
        {
            if (configuration.GetSection($"{nameof(HedgehogConfig.Daemon)}:{name}").GetChildren().Any())
            {
                throw new InvalidOperationException(
                    $"Daemon.{name} is a list. Write it as one text with semicolons between the entries, such as 10.0.0.0/8;192.168.0.0/16.");
            }
        }

        var dbHost = Environment.GetEnvironmentVariable("DB_HOST");
        if (!string.IsNullOrEmpty(dbHost)) config.Database.Host = dbHost;
        
        var dbPortStr = Environment.GetEnvironmentVariable("DB_PORT");
        if (int.TryParse(dbPortStr, out var dbPort)) config.Database.Port = dbPort;
        
        var dbUser = Environment.GetEnvironmentVariable("DB_USER");
        if (!string.IsNullOrEmpty(dbUser)) config.Database.Username = dbUser;
        
        var dbPass = Environment.GetEnvironmentVariable("DB_PASSWORD");
        if (!string.IsNullOrEmpty(dbPass)) config.Database.Password = dbPass;
        
        var dbName = Environment.GetEnvironmentVariable("DB_NAME");
        if (!string.IsNullOrEmpty(dbName)) config.Database.Name = dbName;

        var dbSslMode = Environment.GetEnvironmentVariable("DB_SSL_MODE");
        if (!string.IsNullOrEmpty(dbSslMode)) config.Database.SslMode = dbSslMode;

        var dbRootCert = Environment.GetEnvironmentVariable("DB_ROOT_CERT");
        if (!string.IsNullOrEmpty(dbRootCert)) config.Database.RootCertificate = dbRootCert;

        return config;
    }
}
