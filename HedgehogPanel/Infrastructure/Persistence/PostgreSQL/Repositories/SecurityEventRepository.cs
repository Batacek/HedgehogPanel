using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;
using NpgsqlTypes;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

/// <summary>
/// Reads the audit log in <c>user_security_events</c>. Newest first by time and then id, so a
/// page continues exactly where the previous one ended even while new events arrive. Every
/// value goes in as a parameter; only fixed fragments make up the query.
/// </summary>
public class SecurityEventRepository : ISecurityEventRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public SecurityEventRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<IReadOnlyList<SecurityEventRecord>> ListAsync(SecurityEventFilter filter, int limit)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (limit < 1 || limit > ISecurityEventRepository.MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"The limit must be between 1 and {ISecurityEventRepository.MaxLimit}.");

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand { Connection = npgsqlConn };
        var conditions = new List<string>();

        if (filter.EventTypes is { Count: > 0 } types)
        {
            conditions.Add("e.event_type = ANY(@event_types)");
            cmd.Parameters.Add(new NpgsqlParameter("event_types", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = types.ToArray() });
        }

        if (filter.UserId.HasValue)
        {
            conditions.Add("(e.user_id = @user_id OR e.actor_user_id = @user_id)");
            cmd.Parameters.Add(new NpgsqlParameter("user_id", NpgsqlDbType.Uuid) { Value = filter.UserId.Value });
        }

        if (filter.Username != null)
        {
            // Usernames are unique, so each lookup finds one account or none.
            conditions.Add("""
                (e.metadata->>'username' = @username
                 OR e.user_id = (SELECT uuid FROM users WHERE username = @username)
                 OR e.actor_user_id = (SELECT uuid FROM users WHERE username = @username))
                """);
            cmd.Parameters.Add(new NpgsqlParameter("username", NpgsqlDbType.Text) { Value = filter.Username });
        }

        if (filter.Success.HasValue)
        {
            conditions.Add("e.success = @success");
            cmd.Parameters.Add(new NpgsqlParameter("success", NpgsqlDbType.Boolean) { Value = filter.Success.Value });
        }

        if (filter.FromUtc.HasValue)
        {
            conditions.Add("e.occurred_at_utc >= @from");
            cmd.Parameters.Add(Timestamp("from", filter.FromUtc.Value));
        }

        if (filter.ToUtc.HasValue)
        {
            conditions.Add("e.occurred_at_utc < @to");
            cmd.Parameters.Add(Timestamp("to", filter.ToUtc.Value));
        }

        if (filter.IpAddress != null)
        {
            conditions.Add("e.ip_address = @ip_address");
            cmd.Parameters.Add(new NpgsqlParameter("ip_address", NpgsqlDbType.Text) { Value = filter.IpAddress });
        }

        if (filter.Before != null)
        {
            conditions.Add("(e.occurred_at_utc, e.id) < (@before_time, @before_id)");
            cmd.Parameters.Add(Timestamp("before_time", filter.Before.OccurredAtUtc));
            cmd.Parameters.Add(new NpgsqlParameter("before_id", NpgsqlDbType.Uuid) { Value = filter.Before.Id });
        }

        var where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);
        cmd.CommandText = $"""
            SELECT e.id, e.occurred_at_utc, e.event_type, e.success,
                   e.user_id, u.username, e.actor_user_id, a.username,
                   e.ip_address, left(e.user_agent, @user_agent_length), e.metadata::text
            FROM user_security_events e
            LEFT JOIN users u ON u.uuid = e.user_id
            LEFT JOIN users a ON a.uuid = e.actor_user_id
            {where}
            ORDER BY e.occurred_at_utc DESC, e.id DESC
            LIMIT @limit
            """;
        cmd.Parameters.Add(new NpgsqlParameter("user_agent_length", NpgsqlDbType.Integer) { Value = ISecurityEventRepository.MaxUserAgentLength });
        cmd.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = limit });

        var events = new List<SecurityEventRecord>();
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        while (await reader.ReadAsync())
        {
            events.Add(new SecurityEventRecord(
                reader.GetGuid(0),
                DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }
        return events;
    }

    public async Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, int batchSize)
    {
        if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "The batch size must be at least 1.");

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = """
            DELETE FROM user_security_events
            WHERE id IN (SELECT id FROM user_security_events
                         WHERE occurred_at_utc < @cutoff
                         ORDER BY occurred_at_utc
                         LIMIT @batch)
            """;
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.Add(Timestamp("cutoff", cutoffUtc));
        cmd.Parameters.Add(new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = batchSize });
        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
    }

    /// <summary>A point in time compared with <c>occurred_at_utc</c>. It must be in UTC, so no
    /// server time zone can shift it.</summary>
    private static NpgsqlParameter Timestamp(string name, DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
            throw new ArgumentException($"The time '{name}' must be in UTC.", nameof(value));
        return new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = value };
    }
}
