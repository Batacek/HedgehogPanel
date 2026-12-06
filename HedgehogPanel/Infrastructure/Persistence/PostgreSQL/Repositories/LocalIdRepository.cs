using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Addressing;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;
using NpgsqlTypes;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

/// <summary>
/// The numbers and labels for short addresses in PostgreSQL. Every change to a list runs in a
/// transaction holding that list's row in <c>local_id_cursors</c>, so two changes to one list
/// never pick the same number or label; the unique constraints back this up. Locks are taken in
/// one order: the users list, then the user's server list, then a service list.
/// </summary>
public sealed class LocalIdRepository : ILocalIdRepository
{
    private const int MaxAttempts = 3;
    private const string UsersScope = "users";

    private const string UserColumns = "user_uuid, local_id, local_dn";
    private const string ServerColumns = "user_uuid, server_uuid, local_id, local_dn, is_alias";
    private const string ServiceColumns = "user_uuid, server_uuid, service_uuid, local_id, local_dn, is_alias";

    private readonly IDbConnectionFactory _connectionFactory;

    public LocalIdRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    // ---- Reading ------------------------------------------------------------------------------

    public Task<LocalIdEntries> LoadAllAsync() => ReadAsync(async conn =>
    {
        var users = await QueryAsync(conn, null, $"SELECT {UserColumns} FROM user_local_ids ORDER BY local_id NULLS LAST, local_dn", ReadUser);
        var servers = await QueryAsync(conn, null, $"SELECT {ServerColumns} FROM server_local_ids ORDER BY user_uuid, local_id NULLS LAST, local_dn", ReadServer);
        var services = await QueryAsync(conn, null, $"SELECT {ServiceColumns} FROM service_local_ids ORDER BY user_uuid, server_uuid, local_id NULLS LAST, local_dn", ReadService);
        return new LocalIdEntries(users, servers, services);
    });

    public Task<UserLocalId?> GetUserAsync(Guid userGuid) => ReadAsync(async conn =>
    {
        var found = await QueryAsync(conn, null, $"SELECT {UserColumns} FROM user_local_ids WHERE user_uuid = @u", ReadUser,
            ("u", userGuid));
        return found.Count > 0 ? found[0] : null;
    });

    public Task<UserLocalId?> FindUserAsync(AddressPart part) => ReadAsync(async conn =>
    {
        var found = await QueryAsync(conn, null, $"SELECT {UserColumns} FROM user_local_ids WHERE {PartFilter(part)}", ReadUser,
            PartParameter(part));
        return found.Count > 0 ? found[0] : null;
    });

    public Task<IReadOnlyList<ServerLocalId>> ListServersAsync(Guid userGuid) => ReadAsync<IReadOnlyList<ServerLocalId>>(async conn =>
    {
        return await QueryAsync(conn, null,
            $"SELECT {ServerColumns} FROM server_local_ids WHERE user_uuid = @u ORDER BY local_id NULLS LAST, local_dn", ReadServer,
            ("u", userGuid));
    });

    public Task<ServerLocalId?> FindServerAsync(Guid userGuid, AddressPart part) => ReadAsync(async conn =>
    {
        var found = await QueryAsync(conn, null,
            $"SELECT {ServerColumns} FROM server_local_ids WHERE user_uuid = @u AND {PartFilter(part)}", ReadServer,
            ("u", userGuid), PartParameter(part));
        return found.Count > 0 ? found[0] : null;
    });

    public Task<IReadOnlyList<ServiceLocalId>> ListServicesAsync(Guid userGuid, Guid serverGuid) => ReadAsync<IReadOnlyList<ServiceLocalId>>(async conn =>
    {
        return await QueryAsync(conn, null,
            $"SELECT {ServiceColumns} FROM service_local_ids WHERE user_uuid = @u AND server_uuid = @s ORDER BY local_id NULLS LAST, local_dn",
            ReadService, ("u", userGuid), ("s", serverGuid));
    });

    public Task<ServiceLocalId?> FindServiceAsync(Guid userGuid, Guid serverGuid, AddressPart part) => ReadAsync(async conn =>
    {
        var found = await QueryAsync(conn, null,
            $"SELECT {ServiceColumns} FROM service_local_ids WHERE user_uuid = @u AND server_uuid = @s AND {PartFilter(part)}",
            ReadService, ("u", userGuid), ("s", serverGuid), PartParameter(part));
        return found.Count > 0 ? found[0] : null;
    });

    public Task<IReadOnlyList<Guid>> ListUserGuidsAsync() => ReadAsync<IReadOnlyList<Guid>>(async conn =>
    {
        return await QueryAsync(conn, null, "SELECT uuid FROM users ORDER BY created_at, uuid", r => r.GetGuid(0));
    });

    public Task<VisibleTarget?> GetVisibleServerAsync(Guid userGuid, bool isAdmin, Guid serverGuid) => ReadAsync(async conn =>
    {
        var found = await QueryAsync(conn, null, $"""
            SELECT s.uuid, s.name FROM servers s
            WHERE s.uuid = @s AND {ServerVisible}
            """, r => new VisibleTarget(r.GetGuid(0), r.GetString(1), null),
            ("s", serverGuid), ("u", userGuid), ("admin", isAdmin));
        return found.Count > 0 ? found[0] : null;
    });

    public Task<VisibleTarget?> GetVisibleServiceAsync(Guid userGuid, bool isAdmin, Guid serviceGuid) => ReadAsync(async conn =>
    {
        var found = await QueryAsync(conn, null, $"""
            SELECT v.uuid, v.name, v.server_uuid FROM services v
            JOIN servers s ON s.uuid = v.server_uuid
            WHERE v.uuid = @v AND {ServerVisible}
            """, r => new VisibleTarget(r.GetGuid(0), r.GetString(1), r.GetGuid(2)),
            ("v", serviceGuid), ("u", userGuid), ("admin", isAdmin));
        return found.Count > 0 ? found[0] : null;
    });

    // The same rule as the server list: the user owns the server, or is an administrator and
    // nobody owns it. Expects the server as s and the parameters @u and @admin.
    private const string ServerVisible = """
        (EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = s.uuid AND so.user_uuid = @u)
         OR (@admin AND NOT EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = s.uuid)))
        """;

    // ---- Keeping owners' entries up to date ---------------------------------------------------

    public Task<bool> EnsureAsync(Guid userGuid) => InTransactionAsync(async (conn, tx) =>
    {
        var username = await ScalarAsync<string>(conn, tx, "SELECT username FROM users WHERE uuid = @u", ("u", userGuid));
        if (username is null) return false;

        var changed = 0;

        // The user's own number and label.
        if (!await ExistsAsync(conn, tx, "SELECT 1 FROM user_local_ids WHERE user_uuid = @u", ("u", userGuid)))
        {
            await LockScopeAsync(conn, tx, UsersScope);
            var number = await NextFreeAsync(conn, tx, UsersScope, "user_local_ids", "TRUE");
            var label = await UniqueLabelAsync(conn, tx, "user_local_ids", "TRUE", LocalDn.FromName(username, "user"));
            changed += await ExecuteAsync(conn, tx,
                "INSERT INTO user_local_ids (user_uuid, local_id, local_dn) VALUES (@u, @n, @d)",
                ("u", userGuid), NumberParameter(number), ("d", label));
        }

        // Every change to a user's entries holds their server list first, so changes to one
        // user's entries always take their locks in the same order and cannot deadlock.
        await LockScopeAsync(conn, tx, ServersScope(userGuid));

        // Servers: drop entries for servers no longer owned, turn aliases of servers now owned
        // into owner entries, and add the owned servers that have none.
        changed += await ExecuteAsync(conn, tx, """
            DELETE FROM server_local_ids sl
            WHERE sl.user_uuid = @u AND NOT sl.is_alias
              AND NOT EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = sl.server_uuid AND so.user_uuid = @u)
            """, ("u", userGuid));
        changed += await ExecuteAsync(conn, tx, """
            UPDATE server_local_ids sl SET is_alias = FALSE
            WHERE sl.user_uuid = @u AND sl.is_alias
              AND EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = sl.server_uuid AND so.user_uuid = @u)
            """, ("u", userGuid));

        var missingServers = await QueryAsync(conn, tx, """
            SELECT s.uuid, s.name FROM server_owners so
            JOIN servers s ON s.uuid = so.server_uuid
            WHERE so.user_uuid = @u
              AND NOT EXISTS (SELECT 1 FROM server_local_ids sl WHERE sl.user_uuid = @u AND sl.server_uuid = s.uuid)
            ORDER BY s.created_at, s.uuid
            """, r => (Guid: r.GetGuid(0), Name: r.GetString(1)), ("u", userGuid));
        foreach (var server in missingServers)
        {
            await InsertServerAsync(conn, tx, userGuid, server.Guid, server.Name, null, null, isAlias: false);
            changed++;
        }

        // Services: the same, for the services the user owns or that run on servers they own, on
        // servers they have an entry for.
        changed += await ExecuteAsync(conn, tx, """
            DELETE FROM service_local_ids v
            WHERE v.user_uuid = @u AND NOT v.is_alias
              AND NOT EXISTS (SELECT 1 FROM service_owners so WHERE so.service_uuid = v.service_uuid AND so.user_uuid = @u)
              AND NOT EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = v.server_uuid AND so.user_uuid = @u)
            """, ("u", userGuid));
        changed += await ExecuteAsync(conn, tx, """
            UPDATE service_local_ids v SET is_alias = FALSE
            WHERE v.user_uuid = @u AND v.is_alias
              AND (EXISTS (SELECT 1 FROM service_owners so WHERE so.service_uuid = v.service_uuid AND so.user_uuid = @u)
                   OR EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = v.server_uuid AND so.user_uuid = @u))
            """, ("u", userGuid));

        var missingServices = await QueryAsync(conn, tx, """
            SELECT v.uuid, v.server_uuid, v.name FROM services v
            JOIN server_local_ids sl ON sl.user_uuid = @u AND sl.server_uuid = v.server_uuid
            WHERE (EXISTS (SELECT 1 FROM service_owners so WHERE so.service_uuid = v.uuid AND so.user_uuid = @u)
                   OR EXISTS (SELECT 1 FROM server_owners so WHERE so.server_uuid = v.server_uuid AND so.user_uuid = @u))
              AND NOT EXISTS (SELECT 1 FROM service_local_ids x WHERE x.user_uuid = @u AND x.service_uuid = v.uuid)
            ORDER BY v.server_uuid, v.created_at, v.uuid
            """, r => (Guid: r.GetGuid(0), Server: r.GetGuid(1), Name: r.GetString(2)), ("u", userGuid));
        foreach (var service in missingServices)
        {
            await InsertServiceAsync(conn, tx, userGuid, service.Server, service.Guid, service.Name, null, null, isAlias: false);
            changed++;
        }

        return changed > 0;
    });

    // ---- Changes made by users ----------------------------------------------------------------

    public Task<ServerLocalId> SetServerAsync(Guid userGuid, Guid serverGuid, byte? localId, string? localDn)
    {
        CheckValues(localId, localDn);
        return InTransactionAsync(async (conn, tx) =>
        {
            var name = await ScalarAsync<string>(conn, tx, "SELECT name FROM servers WHERE uuid = @s", ("s", serverGuid))
                       ?? throw new EntityNotFoundException("Server", serverGuid);

            await LockScopeAsync(conn, tx, ServersScope(userGuid));
            var existing = await GetServerAsync(conn, tx, userGuid, serverGuid);
            if (existing is null)
            {
                var owner = await ExistsAsync(conn, tx,
                    "SELECT 1 FROM server_owners WHERE server_uuid = @s AND user_uuid = @u", ("s", serverGuid), ("u", userGuid));
                return await InsertServerAsync(conn, tx, userGuid, serverGuid, name, localId, localDn, isAlias: !owner);
            }

            await ChangeAsync(conn, tx, """
                UPDATE server_local_ids SET local_id = COALESCE(@n, local_id), local_dn = COALESCE(@d, local_dn)
                WHERE user_uuid = @u AND server_uuid = @s
                """, localId, localDn, chosen: true, ("u", userGuid), ("s", serverGuid));
            return (await GetServerAsync(conn, tx, userGuid, serverGuid))!;
        });
    }

    public Task<ServiceLocalId> SetServiceAsync(Guid userGuid, Guid serviceGuid, byte? localId, string? localDn)
    {
        CheckValues(localId, localDn);
        return InTransactionAsync(async (conn, tx) =>
        {
            var service = await QueryAsync(conn, tx, """
                SELECT v.server_uuid, v.name, s.name FROM services v JOIN servers s ON s.uuid = v.server_uuid WHERE v.uuid = @v
                """, r => (Server: r.GetGuid(0), Name: r.GetString(1), ServerName: r.GetString(2)), ("v", serviceGuid));
            if (service.Count == 0) throw new EntityNotFoundException("Service", serviceGuid);
            var (serverGuid, name, serverName) = service[0];

            // A service is addressed through its server, so the server needs an entry too.
            await LockScopeAsync(conn, tx, ServersScope(userGuid));
            if (await GetServerAsync(conn, tx, userGuid, serverGuid) is null)
            {
                var ownsServer = await ExistsAsync(conn, tx,
                    "SELECT 1 FROM server_owners WHERE server_uuid = @s AND user_uuid = @u", ("s", serverGuid), ("u", userGuid));
                await InsertServerAsync(conn, tx, userGuid, serverGuid, serverName, null, null, isAlias: !ownsServer);
            }

            await LockScopeAsync(conn, tx, ServicesScope(userGuid, serverGuid));
            var existing = await GetServiceAsync(conn, tx, userGuid, serviceGuid);
            if (existing is null)
            {
                var owner = await ExistsAsync(conn, tx, """
                    SELECT 1 WHERE EXISTS (SELECT 1 FROM service_owners WHERE service_uuid = @v AND user_uuid = @u)
                                OR EXISTS (SELECT 1 FROM server_owners WHERE server_uuid = @s AND user_uuid = @u)
                    """, ("v", serviceGuid), ("s", serverGuid), ("u", userGuid));
                return await InsertServiceAsync(conn, tx, userGuid, serverGuid, serviceGuid, name, localId, localDn, isAlias: !owner);
            }

            await ChangeAsync(conn, tx, """
                UPDATE service_local_ids SET local_id = COALESCE(@n, local_id), local_dn = COALESCE(@d, local_dn)
                WHERE user_uuid = @u AND service_uuid = @v
                """, localId, localDn, chosen: true, ("u", userGuid), ("v", serviceGuid));
            return (await GetServiceAsync(conn, tx, userGuid, serviceGuid))!;
        });
    }

    public Task<AliasRemoval> RemoveServerAliasAsync(Guid userGuid, Guid serverGuid) => InTransactionAsync(async (conn, tx) =>
    {
        await LockScopeAsync(conn, tx, ServersScope(userGuid));
        var existing = await GetServerAsync(conn, tx, userGuid, serverGuid);
        if (existing is null) return AliasRemoval.NotFound;
        if (!existing.IsAlias) return AliasRemoval.NotAnAlias;

        // The user's entries for services on it go with it.
        await ExecuteAsync(conn, tx, "DELETE FROM server_local_ids WHERE user_uuid = @u AND server_uuid = @s",
            ("u", userGuid), ("s", serverGuid));
        return AliasRemoval.Removed;
    });

    public Task<AliasRemoval> RemoveServiceAliasAsync(Guid userGuid, Guid serviceGuid) => InTransactionAsync(async (conn, tx) =>
    {
        await LockScopeAsync(conn, tx, ServersScope(userGuid));
        var existing = await GetServiceAsync(conn, tx, userGuid, serviceGuid);
        if (existing is null) return AliasRemoval.NotFound;
        if (!existing.IsAlias) return AliasRemoval.NotAnAlias;

        await ExecuteAsync(conn, tx, "DELETE FROM service_local_ids WHERE user_uuid = @u AND service_uuid = @v",
            ("u", userGuid), ("v", serviceGuid));
        return AliasRemoval.Removed;
    });

    // ---- Helpers ------------------------------------------------------------------------------

    private static string ServersScope(Guid userGuid) => $"servers:{userGuid}";
    private static string ServicesScope(Guid userGuid, Guid serverGuid) => $"services:{userGuid}:{serverGuid}";

    private static void CheckValues(byte? localId, string? localDn)
    {
        if (localId.HasValue && !LocalId.IsValid(localId.Value))
            throw new ArgumentOutOfRangeException(nameof(localId), $"A local number goes from {LocalId.Min} to {LocalId.Max}.");
        if (localDn != null && !LocalDn.IsValid(localDn))
            throw new ArgumentException("Not a valid label.", nameof(localDn));
    }

    private static async Task<ServerLocalId> InsertServerAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid userGuid, Guid serverGuid, string name, byte? localId, string? localDn, bool isAlias)
    {
        var scope = ServersScope(userGuid);
        const string list = "server_local_ids";
        const string filter = "user_uuid = @u";

        await LockScopeAsync(conn, tx, scope);
        var number = localId ?? await NextFreeAsync(conn, tx, scope, list, filter, ("u", userGuid));
        var label = localDn ?? await UniqueLabelAsync(conn, tx, list, filter, LocalDn.FromName(name, "server"), ("u", userGuid));

        await ChangeAsync(conn, tx, """
            INSERT INTO server_local_ids (user_uuid, server_uuid, local_id, local_dn, is_alias) VALUES (@u, @s, @n, @d, @alias)
            """, number, label, chosen: localId.HasValue || localDn != null, ("u", userGuid), ("s", serverGuid), ("alias", isAlias));
        return new ServerLocalId(userGuid, serverGuid, number, label, isAlias);
    }

    private static async Task<ServiceLocalId> InsertServiceAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid userGuid, Guid serverGuid, Guid serviceGuid, string name, byte? localId, string? localDn, bool isAlias)
    {
        var scope = ServicesScope(userGuid, serverGuid);
        const string list = "service_local_ids";
        const string filter = "user_uuid = @u AND server_uuid = @s";

        await LockScopeAsync(conn, tx, scope);
        var number = localId ?? await NextFreeAsync(conn, tx, scope, list, filter, ("u", userGuid), ("s", serverGuid));
        var label = localDn ?? await UniqueLabelAsync(conn, tx, list, filter, LocalDn.FromName(name, "service"),
            ("u", userGuid), ("s", serverGuid));

        await ChangeAsync(conn, tx, """
            INSERT INTO service_local_ids (user_uuid, server_uuid, service_uuid, local_id, local_dn, is_alias)
            VALUES (@u, @s, @v, @n, @d, @alias)
            """, number, label, chosen: localId.HasValue || localDn != null, ("u", userGuid), ("s", serverGuid), ("v", serviceGuid), ("alias", isAlias));
        return new ServiceLocalId(userGuid, serverGuid, serviceGuid, number, label, isAlias);
    }

    /// <summary>
    /// Runs a statement that stores a number and label. When a number or label the user chose
    /// is taken by another entry of the list, throws <see cref="DuplicateEntityException"/>;
    /// other clashes are left to <see cref="InTransactionAsync{T}"/> to try again.
    /// </summary>
    private static async Task ChangeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        byte? localId, string? localDn, bool chosen, params (string Name, object Value)[] parameters)
    {
        try
        {
            var all = new List<(string, object)>(parameters) { NumberParameter(localId), LabelParameter(localDn) };
            await ExecuteAsync(conn, tx, sql, all.ToArray());
        }
        catch (PostgresException ex) when (chosen && ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.ConstraintName is { } constraint)
        {
            if (localId.HasValue && constraint.EndsWith("_local_id_key", StringComparison.Ordinal))
                throw new DuplicateEntityException("Address", "number", localId.Value);
            if (localDn != null && constraint.EndsWith("_local_dn_key", StringComparison.Ordinal))
                throw new DuplicateEntityException("Address", "label", localDn);
            throw;
        }
    }

    private static Task LockScopeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope) =>
        ExecuteAsync(conn, tx, """
            INSERT INTO local_id_cursors (scope, last_id) VALUES (@scope, 0) ON CONFLICT (scope) DO NOTHING;
            SELECT last_id FROM local_id_cursors WHERE scope = @scope FOR UPDATE;
            """, ("scope", scope));

    /// <summary>
    /// The next free number after the one given out last in the list, wrapping round; null when
    /// all are taken. Expects the list's scope to be locked.
    /// </summary>
    private static async Task<byte?> NextFreeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scope,
        string list, string filter, params (string Name, object Value)[] parameters)
    {
        var last = await ScalarAsync<short>(conn, tx, "SELECT last_id FROM local_id_cursors WHERE scope = @scope", ("scope", scope));

        var all = new List<(string, object)>(parameters) { ("last", last) };
        var next = await ScalarAsync<int?>(conn, tx, $"""
            SELECT g FROM generate_series({LocalId.Min}, {LocalId.Max}) AS g
            WHERE NOT EXISTS (SELECT 1 FROM {list} WHERE {filter} AND local_id = g)
            ORDER BY (g <= @last), g
            LIMIT 1
            """, all.ToArray());
        if (next is null) return null;

        await ExecuteAsync(conn, tx, "UPDATE local_id_cursors SET last_id = @n WHERE scope = @scope",
            ("n", (short)next.Value), ("scope", scope));
        return (byte)next.Value;
    }

    /// <summary>The label, or the first of label-2, label-3… that the list does not have yet.</summary>
    private static async Task<string> UniqueLabelAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        string list, string filter, string label, params (string Name, object Value)[] parameters)
    {
        var taken = new HashSet<string>(
            await QueryAsync(conn, tx, $"SELECT local_dn FROM {list} WHERE {filter}", r => r.GetString(0), parameters),
            StringComparer.Ordinal);

        if (!taken.Contains(label)) return label;
        for (var n = 2; ; n++)
        {
            var candidate = LocalDn.WithSuffix(label, n);
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    private static Task<ServerLocalId?> GetServerAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userGuid, Guid serverGuid) =>
        FirstAsync(conn, tx, $"SELECT {ServerColumns} FROM server_local_ids WHERE user_uuid = @u AND server_uuid = @s FOR UPDATE",
            ReadServer, ("u", userGuid), ("s", serverGuid));

    private static Task<ServiceLocalId?> GetServiceAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userGuid, Guid serviceGuid) =>
        FirstAsync(conn, tx, $"SELECT {ServiceColumns} FROM service_local_ids WHERE user_uuid = @u AND service_uuid = @v FOR UPDATE",
            ReadService, ("u", userGuid), ("v", serviceGuid));

    private static string PartFilter(AddressPart part) => part.Number.HasValue ? "local_id = @part" : "local_dn = @part";

    private static (string, object) PartParameter(AddressPart part) =>
        ("part", part.Number.HasValue ? (short)part.Number.Value : part.Label!);

    private static (string, object) NumberParameter(byte? localId) =>
        ("n", new NpgsqlParameter("n", NpgsqlDbType.Smallint) { Value = localId.HasValue ? (short)localId.Value : DBNull.Value });

    private static (string, object) LabelParameter(string? localDn) =>
        ("d", new NpgsqlParameter("d", NpgsqlDbType.Varchar) { Value = (object?)localDn ?? DBNull.Value });

    private static UserLocalId ReadUser(NpgsqlDataReader r) =>
        new(r.GetGuid(0), ReadNumber(r, 1), r.GetString(2));

    private static ServerLocalId ReadServer(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), ReadNumber(r, 2), r.GetString(3), r.GetBoolean(4));

    private static ServiceLocalId ReadService(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), ReadNumber(r, 3), r.GetString(4), r.GetBoolean(5));

    private static byte? ReadNumber(NpgsqlDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : (byte)r.GetInt16(ordinal);

    // ---- Database plumbing --------------------------------------------------------------------

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn)
        {
            conn.Dispose();
            throw new InvalidOperationException("Expected NpgsqlConnection");
        }
        return npgsqlConn;
    }

    /// <summary>
    /// Runs the work in a transaction. A clash on a key (two requests adding the same entry at
    /// once) starts it again, and it then sees the other's entry; so does a deadlock with a
    /// change made around this repository (e.g. a server deleted meanwhile).
    /// </summary>
    private Task<T> ReadAsync<T>(Func<NpgsqlConnection, Task<T>> read) =>
        DbExceptionGuard.ExecuteAsync(async () =>
        {
            await using var conn = await OpenAsync();
            return await read(conn);
        });

    private Task<T> InTransactionAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work) =>
        DbExceptionGuard.ExecuteAsync(async () =>
        {
            for (var attempt = 1; ; attempt++)
            {
                await using var conn = await OpenAsync();
                await using var tx = await conn.BeginTransactionAsync();
                try
                {
                    var result = await work(conn, tx);
                    await tx.CommitAsync();
                    return result;
                }
                catch (PostgresException ex) when (IsWorthRetrying(ex) && attempt < MaxAttempts)
                {
                    // Rolled back when the transaction is disposed; try again.
                }
            }
        });

    private static bool IsWorthRetrying(PostgresException ex) =>
        ex.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure;

    private static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
        {
            if (value is NpgsqlParameter typed) cmd.Parameters.Add(typed);
            else cmd.Parameters.AddWithValue(name, value);
        }
        return cmd;
    }

    private static async Task<List<T>> QueryAsync<T>(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql,
        Func<NpgsqlDataReader, T> read, params (string Name, object Value)[] parameters)
    {
        await using var cmd = Command(conn, tx, sql, parameters);
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<T>();
        while (await reader.ReadAsync()) list.Add(read(reader));
        return list;
    }

    private static async Task<T?> FirstAsync<T>(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        Func<NpgsqlDataReader, T> read, params (string Name, object Value)[] parameters) where T : class
    {
        var found = await QueryAsync(conn, tx, sql, read, parameters);
        return found.Count > 0 ? found[0] : null;
    }

    private static async Task<T?> ScalarAsync<T>(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = Command(conn, tx, sql, parameters);
        var value = await cmd.ExecuteScalarAsync();
        if (value is null or DBNull) return default;
        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(value, type);
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = Command(conn, tx, sql, parameters);
        return await cmd.ExecuteScalarAsync() is not (null or DBNull);
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = Command(conn, tx, sql, parameters);
        return await cmd.ExecuteNonQueryAsync();
    }
}
