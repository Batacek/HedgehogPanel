using System;
using System.IO;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>
/// The migrations against a database of their own, created afresh for every test from
/// <c>create.sql</c> and, where a test needs it, taken back to the schema from before versions.
/// </summary>
public sealed class SchemaMigratorTests : IAsyncLifetime
{
    private static readonly string Database = TestDatabaseConfig.Database + "_migrations";

    // Without pooling, dropping the database afterwards leaves no idle connection behind.
    private static readonly string ConnectionString = new NpgsqlConnectionStringBuilder(TestDatabaseConfig.ConnectionString)
    {
        Database = Database,
        Pooling = false
    }.ConnectionString;

    private SchemaMigrator Migrator => new(ConnectionString);

    public async Task InitializeAsync()
    {
        await RecreateDatabaseAsync();
        var schema = await File.ReadAllTextAsync(Path.Combine(PostgreSqlFixture.FindProjectRoot(), "create.sql"));
        await ExecuteAsync(schema);
    }

    public async Task DisposeAsync()
    {
        await using var master = new NpgsqlConnection(TestDatabaseConfig.MasterConnectionString);
        await master.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Database}\" WITH (FORCE)", master);
        await drop.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ANewDatabase_IsAtTheLatestVersion_AndNeedsNothing()
    {
        Assert.Equal(SchemaMigrator.LatestVersion, await Migrator.CurrentVersionAsync());
        Assert.Equal(0, await Migrator.MigrateAsync());
    }

    [Fact]
    public async Task ADatabaseFromBeforeVersions_IsBroughtUpToDate()
    {
        await TakeBackToBeforeVersionsAsync();
        Assert.Equal(0, await Migrator.CurrentVersionAsync());

        var applied = await Migrator.MigrateAsync();

        Assert.Equal(SchemaMigrator.Migrations.Count, applied);
        Assert.Equal(SchemaMigrator.LatestVersion, await Migrator.CurrentVersionAsync());
        Assert.True(await ScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'nodes' AND column_name = 'daemon_key_pin')"));
        Assert.True(await ScalarAsync<bool>("SELECT to_regclass('public.daemon_certificate_authorities') IS NOT NULL"));

        // The status a node with a replaced daemon key is stored with is allowed now.
        await ExecuteAsync("INSERT INTO nodes (name, ip_address, port, status) VALUES ('n', '10.0.0.1', 50051, 'KeyMismatch')");

        // Short addresses.
        foreach (var table in new[] { "user_local_ids", "server_local_ids", "service_local_ids", "local_id_cursors" })
            Assert.True(await ScalarAsync<bool>($"SELECT to_regclass('public.{table}') IS NOT NULL"));

        // Settings changed in the panel, and who may not stay signed in.
        Assert.True(await ScalarAsync<bool>("SELECT to_regclass('public.panel_settings') IS NOT NULL"));
        foreach (var table in new[] { "users", "groups" })
            Assert.True(await ScalarAsync<bool>(
                $"SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = '{table}' AND column_name = 'stay_signed_in_denied')"));

        // The audit log's indexes.
        foreach (var index in new[] { "idx_user_security_events_time", "idx_user_security_events_username_time", "idx_user_security_events_ip_time" })
            Assert.True(await ScalarAsync<bool>($"SELECT to_regclass('public.{index}') IS NOT NULL"));
    }

    [Fact]
    public async Task MigratingTwice_AppliesNothingTheSecondTime()
    {
        await TakeBackToBeforeVersionsAsync();

        await Migrator.MigrateAsync();

        Assert.Equal(0, await Migrator.MigrateAsync());
        Assert.Equal(SchemaMigrator.Migrations.Count, await ScalarAsync<long>("SELECT COUNT(*) FROM schema_migrations"));
    }

    [Fact]
    public async Task ADatabaseThatAlreadyHasPartOfAMigration_IsNotHarmed()
    {
        // As after create.sql from this version, but without the record of it.
        await ExecuteAsync("DROP TABLE schema_migrations");

        Assert.Equal(SchemaMigrator.Migrations.Count, await Migrator.MigrateAsync());
        Assert.Equal(SchemaMigrator.LatestVersion, await Migrator.CurrentVersionAsync());
    }

    [Fact]
    public async Task ExistingNodes_SurviveTheMigration()
    {
        await TakeBackToBeforeVersionsAsync();
        await ExecuteAsync("INSERT INTO nodes (name, ip_address, port, status) VALUES ('kept', '10.0.0.2', 50051, 'Online')");

        await Migrator.MigrateAsync();

        Assert.Equal("Online", await ScalarAsync<string>("SELECT status FROM nodes WHERE name = 'kept'"));
        Assert.True(await ScalarAsync<bool>("SELECT daemon_key_pin IS NULL FROM nodes WHERE name = 'kept'"));
    }

    [Fact]
    public async Task ARoleThatMayNotChangeTheSchema_IsRecognised()
    {
        await TakeBackToBeforeVersionsAsync();
        var role = $"hh_migration_test_{Guid.NewGuid():N}"[..40];
        const string password = "not-a-secret";
        try
        {
            await ExecuteAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}'");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // The test database's user may not create roles; nothing to check then.
            return;
        }

        try
        {
            await ExecuteAsync($"GRANT CONNECT ON DATABASE \"{Database}\" TO {role}; GRANT USAGE ON SCHEMA public TO {role}; " +
                               $"GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role}");
            var restricted = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = role, Password = password };

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => new SchemaMigrator(restricted.ConnectionString).MigrateAsync());

            Assert.True(SchemaMigrator.IsMissingPrivilege(ex));
        }
        finally
        {
            await ExecuteAsync($"REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {role}; REVOKE ALL ON SCHEMA public FROM {role}; " +
                               $"REVOKE ALL ON DATABASE \"{Database}\" FROM {role}; DROP ROLE {role}");
        }
    }

    /// <summary>The schema as it was before the panel recorded versions.</summary>
    private Task TakeBackToBeforeVersionsAsync() => ExecuteAsync("""
        DROP TABLE schema_migrations;
        DROP TABLE panel_settings;
        ALTER TABLE users DROP COLUMN stay_signed_in_denied;
        ALTER TABLE groups DROP COLUMN stay_signed_in_denied;
        DROP INDEX idx_user_security_events_time;
        DROP INDEX idx_user_security_events_username_time;
        DROP INDEX idx_user_security_events_ip_time;
        DROP TABLE service_local_ids;
        DROP TABLE server_local_ids;
        DROP TABLE user_local_ids;
        DROP TABLE local_id_cursors;
        ALTER TABLE services DROP CONSTRAINT services_uuid_server_uniq;
        DROP TABLE daemon_certificate_authorities;
        ALTER TABLE nodes DROP COLUMN daemon_key_pin;
        ALTER TABLE nodes DROP CONSTRAINT nodes_status_check;
        ALTER TABLE nodes ADD CONSTRAINT nodes_status_check
            CHECK (status IN ('Unknown', 'Unpaired', 'Online', 'Offline', 'Incompatible'));
        """);

    private static async Task RecreateDatabaseAsync()
    {
        await using var master = new NpgsqlConnection(TestDatabaseConfig.MasterConnectionString);
        await master.OpenAsync();
        await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Database}\" WITH (FORCE)", master))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{Database}\"", master);
        await create.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
