using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class KnownAddressRepository : IKnownAddressRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public KnownAddressRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<SignInHistory> FindAsync(string username, string client, DateTimeOffset after)
    {
        ArgumentException.ThrowIfNullOrEmpty(username);
        ArgumentException.ThrowIfNullOrEmpty(client);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // Always one row, and always every lookup: without an account, what belongs to one that
        // cannot exist is searched.
        const string sql = """
            SELECT u.uuid, u.password_hash,
                   EXISTS (SELECT 1 FROM user_known_addresses k
                           WHERE k.user_uuid = coalesce(u.uuid, '00000000-0000-0000-0000-000000000000')
                             AND k.client = @client AND k.last_signed_in_at > @after),
                   (SELECT t.uuid FROM user_totp t
                    WHERE t.user_uuid = coalesce(u.uuid, '00000000-0000-0000-0000-000000000000'))
            FROM (SELECT 1) AS one
            LEFT JOIN users u ON u.username = @username
            """;
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("username", username);
        cmd.Parameters.AddWithValue("client", client);
        cmd.Parameters.AddWithValue("after", after);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        await reader.ReadAsync();
        return reader.IsDBNull(0)
            ? new SignInHistory(null, null, false)
            : new SignInHistory(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    public async Task<bool> RememberAsync(AccountSessionState account, string client, DateTimeOffset at, DateTimeOffset expired)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrEmpty(client);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var transaction = await npgsqlConn.BeginTransactionAsync();

        // Changing the password locks the account's row too, so either that is done, and the
        // comparison sees it, or it comes later and forgets this address with the others. Sign-ins of
        // one account take turns, so together they cannot leave more addresses than allowed.
        await ExecuteAsync(npgsqlConn, transaction, "SELECT 1 FROM users WHERE uuid = @user FOR NO KEY UPDATE", new NpgsqlParameter("user", account.Id));
        var current = await AccountRepository.ReadSessionStateAsync(npgsqlConn, transaction, account.Id);
        if (current is null || !SessionStamp.Matches(SessionStamp.Of(account), current)) return false;

        // One that has expired is new again, even if it has not been cleaned up yet.
        await ExecuteAsync(npgsqlConn, transaction,
            "DELETE FROM user_known_addresses WHERE user_uuid = @user AND last_signed_in_at <= @expired",
            new NpgsqlParameter("user", account.Id), new NpgsqlParameter("expired", expired));

        var known = await ExecuteAsync(npgsqlConn, transaction,
            "UPDATE user_known_addresses SET last_signed_in_at = greatest(last_signed_in_at, @at) WHERE user_uuid = @user AND client = @client",
            new NpgsqlParameter("user", account.Id), new NpgsqlParameter("client", client), new NpgsqlParameter("at", at)) > 0;
        if (!known)
        {
            await ExecuteAsync(npgsqlConn, transaction,
                "INSERT INTO user_known_addresses (user_uuid, client, last_signed_in_at) VALUES (@user, @client, @at)",
                new NpgsqlParameter("user", account.Id), new NpgsqlParameter("client", client), new NpgsqlParameter("at", at));
            await ExecuteAsync(npgsqlConn, transaction, """
                DELETE FROM user_known_addresses
                WHERE user_uuid = @user
                  AND client IN (SELECT client FROM user_known_addresses
                                 WHERE user_uuid = @user
                                 ORDER BY last_signed_in_at DESC, client
                                 OFFSET @keep)
                """,
                new NpgsqlParameter("user", account.Id), new NpgsqlParameter("keep", IKnownAddressRepository.MaxPerAccount));
        }
        await transaction.CommitAsync();
        return !known;
    }

    public async Task<int> DeleteLastUsedUpToAsync(DateTimeOffset cutoff)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        return await ExecuteAsync(npgsqlConn, null, "DELETE FROM user_known_addresses WHERE last_signed_in_at <= @cutoff",
            new NpgsqlParameter("cutoff", cutoff));
    }

    /// <summary>Forgets every address of an account, within a transaction that has locked its row.</summary>
    internal static Task ForgetAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId) =>
        ExecuteAsync(connection, transaction, "DELETE FROM user_known_addresses WHERE user_uuid = @user", new NpgsqlParameter("user", userId));

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.AddRange(parameters);
        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
    }
}
