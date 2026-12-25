using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL;

/// <summary>One change to the database schema, applied once and recorded by its version.</summary>
public sealed record SchemaMigration(int Version, string Description, string Sql);

/// <summary>
/// Brings the database schema up to date. <c>create.sql</c> describes the latest schema for a
/// new database and records the latest version; these migrations take an older one there.
/// Each one is idempotent, so a database that already has a change is not harmed.
/// </summary>
public sealed class SchemaMigrator
{
    public static readonly IReadOnlyList<SchemaMigration> Migrations =
    [
        new(1, "TLS to daemons: pinned daemon keys, the key-mismatch status and trusted certificate authorities", """
            ALTER TABLE nodes ADD COLUMN IF NOT EXISTS daemon_key_pin VARCHAR(64);

            ALTER TABLE nodes DROP CONSTRAINT IF EXISTS nodes_status_check;
            ALTER TABLE nodes ADD CONSTRAINT nodes_status_check
                CHECK (status IN ('Unknown', 'Unpaired', 'Online', 'Offline', 'Incompatible', 'KeyMismatch'));

            CREATE TABLE IF NOT EXISTS daemon_certificate_authorities (
                uuid UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                name VARCHAR NOT NULL,
                certificate TEXT NOT NULL,
                fingerprint VARCHAR(64) NOT NULL UNIQUE,
                created_at TIMESTAMP DEFAULT now()
            );
            """),

        new(2, "Short addresses: local numbers and labels of users, servers and services", """
            CREATE TABLE IF NOT EXISTS user_local_ids (
                user_uuid UUID PRIMARY KEY REFERENCES users(uuid) ON DELETE CASCADE,
                local_id SMALLINT UNIQUE CHECK (local_id BETWEEN 1 AND 254),
                local_dn VARCHAR(63) NOT NULL UNIQUE
                    CHECK (local_dn ~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' AND local_dn ~ '[a-z]')
            );

            CREATE TABLE IF NOT EXISTS server_local_ids (
                user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                server_uuid UUID NOT NULL REFERENCES servers(uuid) ON DELETE CASCADE,
                local_id SMALLINT CHECK (local_id BETWEEN 1 AND 254),
                local_dn VARCHAR(63) NOT NULL
                    CHECK (local_dn ~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' AND local_dn ~ '[a-z]'),
                is_alias BOOLEAN NOT NULL DEFAULT false,
                PRIMARY KEY (user_uuid, server_uuid),
                UNIQUE (user_uuid, local_id),
                UNIQUE (user_uuid, local_dn)
            );
            CREATE INDEX IF NOT EXISTS idx_server_local_ids_server ON server_local_ids(server_uuid);

            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'services_uuid_server_uniq') THEN
                    ALTER TABLE services ADD CONSTRAINT services_uuid_server_uniq UNIQUE (uuid, server_uuid);
                END IF;
            END $$;

            CREATE TABLE IF NOT EXISTS service_local_ids (
                user_uuid UUID NOT NULL,
                server_uuid UUID NOT NULL,
                service_uuid UUID NOT NULL,
                local_id SMALLINT CHECK (local_id BETWEEN 1 AND 254),
                local_dn VARCHAR(63) NOT NULL
                    CHECK (local_dn ~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' AND local_dn ~ '[a-z]'),
                is_alias BOOLEAN NOT NULL DEFAULT false,
                PRIMARY KEY (user_uuid, service_uuid),
                UNIQUE (user_uuid, server_uuid, local_id),
                UNIQUE (user_uuid, server_uuid, local_dn),
                FOREIGN KEY (user_uuid, server_uuid) REFERENCES server_local_ids(user_uuid, server_uuid) ON DELETE CASCADE,
                FOREIGN KEY (service_uuid, server_uuid) REFERENCES services(uuid, server_uuid) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_service_local_ids_service ON service_local_ids(service_uuid);

            CREATE TABLE IF NOT EXISTS local_id_cursors (
                scope VARCHAR(100) PRIMARY KEY,
                last_id SMALLINT NOT NULL DEFAULT 0
            );
            """),

        new(3, "Audit log: indexes for listing security events newest first, by username and by address", """
            CREATE INDEX IF NOT EXISTS idx_user_security_events_time
                ON user_security_events (occurred_at_utc DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_user_security_events_username_time
                ON user_security_events ((metadata->>'username'), occurred_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_user_security_events_ip_time
                ON user_security_events (ip_address, occurred_at_utc DESC);
            """),

        new(4, "Panel settings that administrators change in the panel", """
            CREATE TABLE IF NOT EXISTS panel_settings (
                key VARCHAR(100) PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT now(),
                updated_by UUID NULL
            );
            """),

        new(5, "Sessions: users and groups that may not stay signed in", """
            ALTER TABLE users ADD COLUMN IF NOT EXISTS stay_signed_in_denied BOOLEAN NOT NULL DEFAULT false;
            ALTER TABLE groups ADD COLUMN IF NOT EXISTS stay_signed_in_denied BOOLEAN NOT NULL DEFAULT false;
            """),

        new(6, "Sessions: one row per sign-in, so that signing out ends the session itself", """
            CREATE TABLE IF NOT EXISTS user_sessions (
                uuid UUID PRIMARY KEY,
                user_uuid UUID NOT NULL REFERENCES users(uuid) ON DELETE CASCADE,
                started_at TIMESTAMPTZ NOT NULL,
                last_seen_at TIMESTAMPTZ NOT NULL,
                persistent BOOLEAN NOT NULL,
                ip_address VARCHAR(45) NOT NULL,
                user_agent TEXT NULL,
                revoked_at TIMESTAMPTZ NULL,
                revoked_reason VARCHAR(100) NULL
            );
            CREATE INDEX IF NOT EXISTS idx_user_sessions_user ON user_sessions(user_uuid);
            CREATE INDEX IF NOT EXISTS idx_user_sessions_started ON user_sessions(started_at);
            """)
    ];

    public static int LatestVersion => Migrations[^1].Version;

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(SchemaMigrator));

    private readonly string _connectionString;

    public SchemaMigrator(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <summary>The highest version recorded in the database, or 0 for a database from before versions.</summary>
    public async Task<int> CurrentVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return await CurrentVersionAsync(connection, cancellationToken);
    }

    /// <summary>Applies every migration the database does not have yet. Returns how many were applied.</summary>
    public async Task<int> MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        if (!await VersionTableExistsAsync(connection, cancellationToken))
        {
            await using var create = new NpgsqlCommand(
                "CREATE TABLE schema_migrations (version INT PRIMARY KEY, description TEXT NOT NULL, applied_at TIMESTAMPTZ NOT NULL DEFAULT now())",
                connection);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        var current = await CurrentVersionAsync(connection, cancellationToken);
        var pending = Migrations.Where(m => m.Version > current).ToList();

        foreach (var migration in pending)
        {
            // Each migration and its record succeed or fail together.
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var apply = new NpgsqlCommand(migration.Sql, connection, transaction))
            {
                await apply.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var record = new NpgsqlCommand(
                "INSERT INTO schema_migrations (version, description) VALUES (@v, @d)", connection, transaction))
            {
                record.Parameters.AddWithValue("v", migration.Version);
                record.Parameters.AddWithValue("d", migration.Description);
                await record.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            Logger.Information("Applied database migration {Version}: {Description}.", migration.Version, migration.Description);
        }

        return pending.Count;
    }

    private static async Task<bool> VersionTableExistsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass('public.schema_migrations') IS NOT NULL", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<int> CurrentVersionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (!await VersionTableExistsAsync(connection, cancellationToken)) return 0;

        await using var command = new NpgsqlCommand("SELECT COALESCE(MAX(version), 0) FROM schema_migrations", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>
    /// Whether the failure means the connecting role may not change the schema, as with the
    /// restricted role the panel normally connects as.
    /// </summary>
    public static bool IsMissingPrivilege(Exception ex) =>
        ex is PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege };
}

/// <summary>
/// Migrates the schema before anything else starts. When the panel's role may not change the
/// schema, startup stops and says how to run the migration with a role that may.
/// </summary>
public sealed class SchemaMigrationStartup : IHostedService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(SchemaMigrationStartup));

    private readonly SchemaMigrator _migrator;

    public SchemaMigrationStartup(HedgehogConfig config)
    {
        _migrator = new SchemaMigrator(config.Database.ConnectionString);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await _migrator.CurrentVersionAsync(cancellationToken) >= SchemaMigrator.LatestVersion) return;

        try
        {
            await _migrator.MigrateAsync(cancellationToken);
        }
        catch (Exception ex) when (SchemaMigrator.IsMissingPrivilege(ex))
        {
            Logger.Error(ex, "The database schema is out of date and this role may not change it.");
            throw new InvalidOperationException(
                "The database schema is out of date, and the role the panel connects as may not change it. " +
                "Run the migration with a role that may: `dotnet HedgehogPanel.dll migrate` with DB_MIGRATION_USER " +
                "and DB_MIGRATION_PASSWORD set (with compose, the migrate service does this), then start the panel.", ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
