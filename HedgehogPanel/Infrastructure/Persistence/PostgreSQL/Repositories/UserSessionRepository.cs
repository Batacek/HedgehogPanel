using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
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

    public async Task<bool> StartAsync(NewUserSession session, AccountSessionState account, Guid? replaces = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(account);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // All or nothing, so a failure leaves neither a second session nor a browser without one.
        await using var transaction = await npgsqlConn.BeginTransactionAsync();

        // Whoever changes the password or the membership in the admin group locks the account's row
        // too. So either that is done, and the comparison below sees it, or it waits until the session
        // is stored and then ends it like the others. The comparison needs a statement of its own:
        // one that waited for the lock would still see the groups as they were before.
        await ExecuteAsync(npgsqlConn, transaction, "SELECT 1 FROM users WHERE uuid = @user FOR SHARE", new NpgsqlParameter("user", session.UserId));
        var current = await AccountRepository.ReadSessionStateAsync(npgsqlConn, transaction, session.UserId);
        if (current is null || !SessionStamp.Matches(SessionStamp.Of(account), current)) return false;

        if (replaces is { } old)
        {
            // Not only a session of the same account: somebody else may have been signed in in this browser.
            await ExecuteAsync(npgsqlConn, transaction,
                "UPDATE user_sessions SET revoked_at = @started, revoked_reason = @reason WHERE uuid = @replaces AND revoked_at IS NULL",
                new NpgsqlParameter("started", session.StartedAt),
                new NpgsqlParameter("reason", ReplacedReason),
                new NpgsqlParameter("replaces", old));
        }
        await InsertAsync(npgsqlConn, transaction, session);
        await transaction.CommitAsync();
        return true;
    }

    /// <summary>Stores a session within a transaction that has locked the row of its account.</summary>
    internal static Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, NewUserSession session) =>
        ExecuteAsync(connection, transaction, """
            INSERT INTO user_sessions (uuid, user_uuid, started_at, last_seen_at, persistent, ip_address, user_agent)
            VALUES (@id, @user, @started, @started, @persistent, @ip, @agent)
            """,
            new NpgsqlParameter("id", session.Id),
            new NpgsqlParameter("user", session.UserId),
            new NpgsqlParameter("started", session.StartedAt),
            new NpgsqlParameter("persistent", session.Persistent),
            new NpgsqlParameter("ip", session.IpAddress),
            new NpgsqlParameter("agent", NpgsqlDbType.Text) { Value = (object?)Shorten(session.UserAgent) ?? DBNull.Value });

    /// <summary>
    /// Ends every session of <paramref name="userId"/>, within a transaction that has locked the row
    /// of the account. Sessions that have ended already keep their first reason.
    /// </summary>
    internal static Task EndAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, string reason) =>
        ExecuteAsync(connection, transaction,
            "UPDATE user_sessions SET revoked_at = now(), revoked_reason = @reason WHERE user_uuid = @user AND revoked_at IS NULL",
            new NpgsqlParameter("user", userId),
            new NpgsqlParameter("reason", reason));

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

        return await ExecuteAsync(npgsqlConn, null, sql, parameters);
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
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
