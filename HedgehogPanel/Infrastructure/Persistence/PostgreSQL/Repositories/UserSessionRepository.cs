using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;
using NpgsqlTypes;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class UserSessionRepository : IUserSessionRepository
{
    /// <summary>The longest user agent stored; the client decides how long the one it sends is.</summary>
    public const int MaxUserAgentLength = 512;

    /// <summary>Why a session ended whose browser signed in again.</summary>
    public const string ReplacedReason = "replaced by a new sign-in";

    private readonly IDbConnectionFactory _connectionFactory;

    public UserSessionRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task StartAsync(NewUserSession session, Guid? replaces = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        // One statement, so a failure leaves neither a second session nor a browser without one.
        const string sql = """
            WITH replaced AS (
                UPDATE user_sessions SET revoked_at = @started, revoked_reason = @reason
                WHERE uuid = @replaces AND revoked_at IS NULL
            )
            INSERT INTO user_sessions (uuid, user_uuid, started_at, last_seen_at, persistent, ip_address, user_agent)
            VALUES (@id, @user, @started, @started, @persistent, @ip, @agent)
            """;
        return ExecuteAsync(sql,
            new NpgsqlParameter("replaces", NpgsqlDbType.Uuid) { Value = (object?)replaces ?? DBNull.Value },
            new NpgsqlParameter("reason", ReplacedReason),
            new NpgsqlParameter("id", session.Id),
            new NpgsqlParameter("user", session.UserId),
            new NpgsqlParameter("started", session.StartedAt),
            new NpgsqlParameter("persistent", session.Persistent),
            new NpgsqlParameter("ip", session.IpAddress),
            new NpgsqlParameter("agent", NpgsqlDbType.Text) { Value = (object?)Shorten(session.UserAgent) ?? DBNull.Value });
    }

    public Task RevokeAsync(Guid id, Guid userId, string reason, DateTimeOffset at) =>
        ExecuteAsync("""
            UPDATE user_sessions SET revoked_at = @at, revoked_reason = @reason
            WHERE uuid = @id AND user_uuid = @user AND revoked_at IS NULL
            """,
            new NpgsqlParameter("id", id),
            new NpgsqlParameter("user", userId),
            new NpgsqlParameter("reason", reason),
            new NpgsqlParameter("at", at));

    public Task TouchAsync(Guid id, DateTimeOffset at, DateTimeOffset notAfter) =>
        ExecuteAsync("UPDATE user_sessions SET last_seen_at = @at WHERE uuid = @id AND last_seen_at <= @notAfter",
            new NpgsqlParameter("id", id),
            new NpgsqlParameter("at", at),
            new NpgsqlParameter("notAfter", notAfter));

    public Task<int> DeleteStartedUpToAsync(DateTimeOffset cutoff, int batchSize)
    {
        if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "The batch size must be at least 1.");

        return ExecuteAsync("""
            DELETE FROM user_sessions
            WHERE uuid IN (SELECT uuid FROM user_sessions
                           WHERE started_at <= @cutoff
                           ORDER BY started_at
                           LIMIT @batch)
            """,
            new NpgsqlParameter("cutoff", cutoff),
            new NpgsqlParameter("batch", batchSize));
    }

    private async Task<int> ExecuteAsync(string sql, params NpgsqlParameter[] parameters)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddRange(parameters);
        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
    }

    private static string? Shorten(string? userAgent)
    {
        if (userAgent is not { Length: > MaxUserAgentLength }) return userAgent;

        // Half of a character that takes two UTF-16 units could not be stored.
        var cut = char.IsHighSurrogate(userAgent[MaxUserAgentLength - 1]) ? MaxUserAgentLength - 1 : MaxUserAgentLength;
        return userAgent[..cut];
    }
}
