using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Exceptions;
using Npgsql;
using NpgsqlTypes;
using HedgehogPanel.Infrastructure.Exceptions;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class AccountRepository : IAccountRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public AccountRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<Account?> GetByGuidAsync(Guid guid)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = @"SELECT uuid, username, email, firstname, middlename, lastname, xmin::text::int
                              FROM users WHERE uuid = @id LIMIT 1";
        
        string uname, email;
        string? first, middle, last;
        uint xmin;

        await using (var cmd = new NpgsqlCommand(sql, npgsqlConn))
        {
            cmd.Parameters.AddWithValue("@id", guid);
            await using (var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync()))
            {
                if (!await reader.ReadAsync()) return null;
                
                uname = reader.GetString(1);
                email = reader.GetString(2);
                first = reader.IsDBNull(3) ? null : reader.GetString(3);
                middle = reader.IsDBNull(4) ? null : reader.GetString(4);
                last = reader.IsDBNull(5) ? null : reader.GetString(5);
                xmin = (uint)reader.GetInt32(6);
            }
        }

        var groups = await LoadUserGroupsAsync(guid, npgsqlConn);
        return new Account(guid, uname, email, true, null, first, middle, last, groups, xmin);
    }

    public async Task<Account?> GetByUsernameAsync(string username)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = @"SELECT uuid, username, email, firstname, middlename, lastname, xmin::text::int
                              FROM users WHERE username = @u LIMIT 1";
        
        Guid guid;
        string uname, email;
        string? first, middle, last;
        uint xmin;

        await using (var cmd = new NpgsqlCommand(sql, npgsqlConn))
        {
            cmd.Parameters.AddWithValue("@u", username);
            await using (var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync()))
            {
                if (!await reader.ReadAsync()) return null;
                
                guid = reader.GetGuid(0);
                uname = reader.GetString(1);
                email = reader.GetString(2);
                first = reader.IsDBNull(3) ? null : reader.GetString(3);
                middle = reader.IsDBNull(4) ? null : reader.GetString(4);
                last = reader.IsDBNull(5) ? null : reader.GetString(5);
                xmin = (uint)reader.GetInt32(6);
            }
        }

        var groups = await LoadUserGroupsAsync(guid, npgsqlConn);
        return new Account(guid, uname, email, true, null, first, middle, last, groups, xmin);
    }

    public async Task<IReadOnlyList<Account>> ListAsync(int limit, int offset)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = @"SELECT uuid, username, email, firstname, middlename, lastname, xmin::text::int
                              FROM users ORDER BY username LIMIT @limit OFFSET @offset";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@limit", limit);
        cmd.Parameters.AddWithValue("@offset", offset);
        
        var accounts = new List<Account>();
        var userDatas = new List<(Guid guid, string uname, string email, string? first, string? middle, string? last, uint xmin)>();
        
        await using (var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync()))
        {
            while (await reader.ReadAsync())
            {
                userDatas.Add((
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    (uint)reader.GetInt32(6)
                ));
            }
        }

        foreach (var ud in userDatas)
        {
            var groups = await LoadUserGroupsAsync(ud.guid, npgsqlConn);
            accounts.Add(new Account(ud.guid, ud.uname, ud.email, true, null, ud.first, ud.middle, ud.last, groups, ud.xmin));
        }

        return accounts;
    }

    public async Task<bool> CreateAsync(Account account, string passwordHash)
    {
         using var conn = await _connectionFactory.CreateConnectionAsync();
         if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");
         
         // Undone when it is left without the commit at the end.
         await using var transaction = await npgsqlConn.BeginTransactionAsync();
         const string sql = @"INSERT INTO users (uuid, username, email, password_hash, firstname, middlename, lastname)
                               VALUES (@id, @u, @e, @p, @f, @m, @l)";
         await using var cmd = new NpgsqlCommand(sql, npgsqlConn, transaction);
         cmd.Parameters.AddWithValue("@id", account.Guid);
         cmd.Parameters.AddWithValue("@u", account.Username);
         cmd.Parameters.AddWithValue("@e", account.Email);
         cmd.Parameters.AddWithValue("@p", passwordHash);
         cmd.Parameters.AddWithValue("@f", (object?)account.FirstName ?? DBNull.Value);
         cmd.Parameters.AddWithValue("@m", (object?)account.MiddleName ?? DBNull.Value);
         cmd.Parameters.AddWithValue("@l", (object?)account.LastName ?? DBNull.Value);
         if (await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) == 0) return false;

         foreach (var group in account.Groups)
         {
             // Read from the table, so a group deleted since it was looked up adds no row.
             await using var member = new NpgsqlCommand(
                 "INSERT INTO user_groups (user_uuid, group_uuid, priority) SELECT @id, uuid, @priority FROM groups WHERE uuid = @group", npgsqlConn, transaction);
             member.Parameters.AddWithValue("@id", account.Guid);
             member.Parameters.AddWithValue("@group", group.Guid);
             member.Parameters.AddWithValue("@priority", (int)group.Priority);
             if (await DbExceptionGuard.ExecuteAsync(() => member.ExecuteNonQueryAsync()) == 0)
                 throw new EntityNotFoundException("Group", group.Guid);
         }

         await transaction.CommitAsync();
         return true;
    }

    public async Task<bool> UpdateAsync(Account account, string? newPasswordHash = null)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        string sql = @"UPDATE users SET username = @u, email = @e, firstname = @f, middlename = @m, lastname = @l";
        if (newPasswordHash != null) sql += ", password_hash = @p";
        sql += " WHERE uuid = @id";
        
        if (account.RowVersion > 0) sql += " AND xmin::text::int = @v";
        // As in SetPasswordAsync: an account with another password knows no addresses.
        if (newPasswordHash != null) sql = "WITH forgotten AS (DELETE FROM user_known_addresses WHERE user_uuid = @id) " + sql;

        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@u", account.Username);
        cmd.Parameters.AddWithValue("@e", account.Email);
        cmd.Parameters.AddWithValue("@f", (object?)account.FirstName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@m", (object?)account.MiddleName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@l", (object?)account.LastName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", account.Guid);
        if (newPasswordHash != null) cmd.Parameters.AddWithValue("@p", newPasswordHash);
        if (account.RowVersion > 0) cmd.Parameters.AddWithValue("@v", (int)account.RowVersion);

        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
    }

    public async Task<bool> DeleteAsync(Guid guid)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "DELETE FROM users WHERE uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@id", guid);
        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
    }
    
    public async Task<(Guid Id, string PasswordHash)?> GetPasswordHashAsync(string username)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "SELECT uuid, password_hash FROM users WHERE username = @u LIMIT 1";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@u", username);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        if (!await reader.ReadAsync()) return null;

        return (reader.GetGuid(0), reader.GetString(1));
    }

    public async Task<bool> UpdatePasswordHashAsync(Guid id, string expectedHash, string passwordHash)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        return await StorePasswordHashAsync(npgsqlConn, null, id, passwordHash, expectedHash);
    }

    public async Task<AccountSessionState?> SetPasswordAsync(
        Guid id, string passwordHash, string reason, string? expectedHash = null, NewUserSession? newSession = null)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var transaction = await npgsqlConn.BeginTransactionAsync();
        // First of all, as it locks the account's row until the end: a sign-in that is storing its
        // session has finished by the time the sessions are ended, and one that comes later no
        // longer finds the hash it checked (see UserSessionRepository.StartAsync).
        if (!await StorePasswordHashAsync(npgsqlConn, transaction, id, passwordHash, expectedHash)) return null;

        await UserSessionRepository.EndAllAsync(npgsqlConn, transaction, id, reason);
        // Whoever knew the old password may have signed in from one of them.
        await KnownAddressRepository.ForgetAllAsync(npgsqlConn, transaction, id);
        await TwoFactorRepository.OutdateWrongCodesAsync(npgsqlConn, transaction, id);
        if (newSession != null) await UserSessionRepository.InsertAsync(npgsqlConn, transaction, newSession);
        var state = await ReadSessionStateAsync(npgsqlConn, transaction, id);
        await transaction.CommitAsync();
        return state;
    }

    private static async Task<bool> StorePasswordHashAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid id, string passwordHash, string? expectedHash)
    {
        const string sql = "UPDATE users SET password_hash = @p WHERE uuid = @id AND (@expected IS NULL OR password_hash = @expected)";
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("@p", passwordHash);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.Add(new NpgsqlParameter("@expected", NpgsqlDbType.Text) { Value = (object?)expectedHash ?? DBNull.Value });
        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
    }

    public async Task<int> CountPasswordHashesStartingWithAsync(string prefix)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // starts_with rather than LIKE, so characters such as '_' in the prefix are not wildcards.
        const string sql = "SELECT count(*) FROM users WHERE starts_with(password_hash, @p)";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@p", prefix);
        var count = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteScalarAsync());
        return Convert.ToInt32(count);
    }

    public async Task<int> CountAdminsWhoCanSignInAsync(string lockedHashPrefix)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = @"SELECT count(DISTINCT u.uuid)
                             FROM users u
                             JOIN user_groups ug ON ug.user_uuid = u.uuid
                             JOIN groups g ON g.uuid = ug.group_uuid
                             WHERE g.name = 'admin' AND NOT starts_with(u.password_hash, @locked)";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@locked", lockedHashPrefix);
        var count = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteScalarAsync());
        return Convert.ToInt32(count);
    }

    public async Task<AccountSessionState?> GetSessionStateAsync(Guid id, Guid? sessionId = null)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        return await ReadSessionStateAsync(npgsqlConn, null, id, sessionId);
    }

    /// <summary>What <see cref="GetSessionStateAsync"/> reads, for others that need it within their own transaction.</summary>
    internal static async Task<AccountSessionState?> ReadSessionStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid id, Guid? sessionId = null)
    {
        // lower(), as Account.IsInGroup ignores case.
        const string sql = @"SELECT u.username, u.password_hash,
                                    EXISTS (SELECT 1 FROM user_groups ug
                                            JOIN groups g ON g.uuid = ug.group_uuid
                                            WHERE ug.user_uuid = u.uuid AND lower(g.name) = 'admin'),
                                    u.stay_signed_in_denied
                                    OR EXISTS (SELECT 1 FROM user_groups ug
                                               JOIN groups g ON g.uuid = ug.group_uuid
                                               WHERE ug.user_uuid = u.uuid AND g.stay_signed_in_denied),
                                    s.last_seen_at, s.revoked_at IS NOT NULL, s.revoked_reason,
                                    (SELECT t.uuid FROM user_totp t WHERE t.user_uuid = u.uuid)
                             FROM users u
                             LEFT JOIN user_sessions s ON s.uuid = @session AND s.user_uuid = u.uuid
                             WHERE u.uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.Add(new NpgsqlParameter("@session", NpgsqlDbType.Uuid) { Value = (object?)sessionId ?? DBNull.Value });
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        if (!await reader.ReadAsync()) return null;

        // Every session has been seen at least once, so without that there is no row.
        var session = reader.IsDBNull(4)
            ? null
            : new StoredSession(reader.GetFieldValue<DateTimeOffset>(4), reader.GetBoolean(5), reader.IsDBNull(6) ? null : reader.GetString(6));
        return new AccountSessionState(id, reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3), session,
            reader.IsDBNull(7) ? null : reader.GetGuid(7));
    }

    private async Task<Group[]> LoadUserGroupsAsync(Guid userGuid, NpgsqlConnection connection)
    {
        const string sql = @"SELECT g.uuid, g.name, g.description, ug.priority
                              FROM user_groups ug
                              JOIN groups g ON ug.group_uuid = g.uuid
                              WHERE ug.user_uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("@id", userGuid);
        var groups = new List<Group>();
        await using (var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync()))
        {
            while (await reader.ReadAsync())
            {
                groups.Add(new Group(
                    reader.GetGuid(0), // guid
                    reader.GetString(1), // name
                    reader.IsDBNull(2) ? null : reader.GetString(2), // description
                    null, // localId (not in DB yet)
                    (byte)reader.GetInt32(3) // priority
                ));
            }
        }
        return groups.ToArray();
    }
}
