using System;
using HedgehogPanel.Infrastructure.Configuration;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Configuration;

public class DatabaseConfigTests
{
    [Fact]
    public void ConnectionString_KeepsAPasswordWithSpecialCharactersWhole()
    {
        var config = new DatabaseConfig
        {
            Host = "db", Port = 5432, Username = "panel", Name = "hedgehog",
            Password = "p;ss=word'\"; Host=attacker.example"
        };

        var parsed = new NpgsqlConnectionStringBuilder(config.ConnectionString);

        Assert.Equal("p;ss=word'\"; Host=attacker.example", parsed.Password);
        Assert.Equal("db", parsed.Host);
    }

    [Fact]
    public void ConnectionString_LeavesTheSslModeToNpgsqlByDefault()
    {
        var parsed = new NpgsqlConnectionStringBuilder(new DatabaseConfig { Username = "u", Password = "p", Name = "n" }.ConnectionString);

        Assert.Equal(SslMode.Prefer, parsed.SslMode);
    }

    [Theory]
    [InlineData("Require", SslMode.Require)]
    [InlineData("verifyfull", SslMode.VerifyFull)]
    [InlineData(" Disable ", SslMode.Disable)]
    public void ConnectionString_UsesTheConfiguredSslMode(string configured, SslMode expected)
    {
        var config = new DatabaseConfig { Username = "u", Password = "p", Name = "n", SslMode = configured, RootCertificate = "/certs/ca.pem" };

        var parsed = new NpgsqlConnectionStringBuilder(config.ConnectionString);

        Assert.Equal(expected, parsed.SslMode);
        Assert.Equal("/certs/ca.pem", parsed.RootCertificate);
    }

    [Fact]
    public void ConnectionString_WithAnUnknownSslMode_StopsStartup()
    {
        var config = new DatabaseConfig { Username = "u", Password = "p", Name = "n", SslMode = "sometimes" };

        Assert.Throws<InvalidOperationException>(() => config.ConnectionString);
    }
}
