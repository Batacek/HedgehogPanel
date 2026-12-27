using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class PanelSettingsRepository : IPanelSettingsRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public PanelSettingsRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<IReadOnlyDictionary<string, string>> LoadAllAsync()
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand("SELECT key, value FROM panel_settings", npgsqlConn);
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        while (await reader.ReadAsync())
            settings[reader.GetString(0)] = reader.GetString(1);
        return settings;
    }

    public Task SetAsync(string key, string value, Guid? updatedBy)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);

        return SetAsync(new Dictionary<string, string> { [key] = value }, updatedBy);
    }

    public async Task SetAsync(IReadOnlyDictionary<string, string> values, Guid? updatedBy)
    {
        ArgumentNullException.ThrowIfNull(values);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = """
            INSERT INTO panel_settings (key, value, updated_at, updated_by)
            SELECT key, value, now(), @by FROM unnest(@keys, @values) AS given (key, value)
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, updated_at = EXCLUDED.updated_at, updated_by = EXCLUDED.updated_by
            """;
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("keys", values.Keys.ToArray());
        cmd.Parameters.AddWithValue("values", values.Values.ToArray());
        cmd.Parameters.Add(new NpgsqlParameter("by", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)updatedBy ?? DBNull.Value });
        await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
    }

    public async Task RemoveAsync(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand("DELETE FROM panel_settings WHERE key = ANY(@keys)", npgsqlConn);
        cmd.Parameters.AddWithValue("keys", keys);
        await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
    }
}
