using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Enums;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Infrastructure.Security;
using Npgsql;
using NpgsqlTypes;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Exceptions;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class NodeRepository : INodeRepository
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IInMemoryStore _store;
    private readonly HedgehogConfig _config;
    private readonly ISecretProtector _secrets;

    public NodeRepository(IDbConnectionFactory connectionFactory, IInMemoryStore store, HedgehogConfig config, ISecretProtector secrets)
    {
        _connectionFactory = connectionFactory;
        _store = store;
        _config = config;
        _secrets = secrets;
    }

    /// <summary>
    /// The daemon token is encrypted in the database, bound to its node, so a token copied to
    /// another row does not decrypt.
    /// </summary>
    private static string TokenContext(Guid nodeId) => $"nodes.daemon_token:{nodeId}";

    private object ProtectedToken(Node node) =>
        node.DaemonToken == null ? DBNull.Value : _secrets.Protect(node.DaemonToken, TokenContext(node.Guid));

    public async Task<Node?> GetByGuidAsync(Guid guid)
    {
        if (_config.Cache.Enabled)
        {
            var cached = _store.Get<Node>(guid);
            if (cached != null) return cached;
        }

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "SELECT uuid, name, ip_address, port, description, status, daemon_uuid, daemon_version, protocol_version, daemon_token, last_error, last_seen, created_at, daemon_key_pin FROM nodes WHERE uuid = @id LIMIT 1";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@id", guid);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        if (!await reader.ReadAsync()) return null;

        var node = MapNode(reader);
        
        if (_config.Cache.Enabled && node != null)
        {
            _store.Set(guid, node);
        }

        return node;
    }

    public async Task<IReadOnlyList<Node>> ListAsync(int limit, int offset)
    {
        if (_config.Cache.Enabled)
        {
            var relationKey = $"NodesList:{limit}:{offset}";
            var nodeIds = _store.GetRelation(relationKey);

            if (nodeIds.Count > 0)
            {
                var nodes = new List<Node>();
                bool allFound = true;
                foreach (var id in nodeIds)
                {
                    var n = _store.Get<Node>(id);
                    if (n == null)
                    {
                        allFound = false;
                        break;
                    }
                    nodes.Add(n);
                }

                if (allFound) return nodes;
            }
        }

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "SELECT uuid, name, ip_address, port, description, status, daemon_uuid, daemon_version, protocol_version, daemon_token, last_error, last_seen, created_at, daemon_key_pin FROM nodes ORDER BY name LIMIT @limit OFFSET @offset";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@limit", limit);
        cmd.Parameters.AddWithValue("@offset", offset);
        
        var list = new List<Node>();
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        while (await reader.ReadAsync())
        {
            var node = MapNode(reader);
            list.Add(node);
            
            if (_config.Cache.Enabled)
            {
                _store.Set(node.Guid, node);
            }
        }
        
        if (_config.Cache.Enabled && list.Count > 0)
        {
            var relationKey = $"NodesList:{limit}:{offset}";
            _store.SetRelation(relationKey, list.Select(n => n.Guid));
        }
        
        return list;
    }

    public async Task<IReadOnlyList<Node>> ListPairedAsync()
    {
        // Straight from the database and not from the cache: the caller is a periodic check
        // that has to see tokens as they are now, and it reads every paired node anyway.
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "SELECT uuid, name, ip_address, port, description, status, daemon_uuid, daemon_version, protocol_version, daemon_token, last_error, last_seen, created_at, daemon_key_pin FROM nodes WHERE daemon_token IS NOT NULL ORDER BY name";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);

        var list = new List<Node>();
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        while (await reader.ReadAsync())
        {
            list.Add(MapNode(reader));
        }

        return list;
    }

    public async Task<IReadOnlyList<NodeSummary>> ListForOwnerAsync(Guid userGuid)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // Only the columns the owner of a server may see, so the address, the daemon token and the
        // rest are never read here. The same rule of ownership as the server list.
        const string sql = @"
            SELECT n.uuid, n.name, n.status
            FROM nodes n
            WHERE EXISTS (SELECT 1 FROM servers s
                          JOIN server_owners so ON s.uuid = so.server_uuid
                          WHERE s.node_uuid = n.uuid AND so.user_uuid = @userGuid)
            ORDER BY n.name";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@userGuid", userGuid);

        var list = new List<NodeSummary>();
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        while (await reader.ReadAsync())
        {
            list.Add(new NodeSummary(reader.GetGuid(0), reader.GetString(1), Enum.Parse<NodeStatus>(reader.GetString(2))));
        }

        return list;
    }

    public async Task<bool> CreateAsync(Node node)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // Check if node with same name already exists
        const string checkSql = @"SELECT EXISTS(SELECT 1 FROM nodes WHERE name = @name)";
        await using var checkCmd = new NpgsqlCommand(checkSql, npgsqlConn);
        checkCmd.Parameters.AddWithValue("@name", node.Name);
        var existsObj = await DbExceptionGuard.ExecuteAsync(() => checkCmd.ExecuteScalarAsync());
        if (existsObj != null && (bool)existsObj)
        {
            throw new DuplicateEntityException("Node", "name", node.Name);
        }

        const string sql = "INSERT INTO nodes (uuid, name, ip_address, port, description, status, daemon_uuid, daemon_version, protocol_version, daemon_token, last_error, last_seen) VALUES (@id, @name, @ip, @port, @desc, @status, @daemonUuid, @daemonVersion, @protocolVersion, @token, @lastError, @lastSeen)";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@id", node.Guid);
        cmd.Parameters.AddWithValue("@name", node.Name);
        cmd.Parameters.AddWithValue("@ip", node.IpAddress);
        cmd.Parameters.AddWithValue("@port", node.Port);
        cmd.Parameters.AddWithValue("@desc", (object?)node.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@status", node.Status.ToString());
        cmd.Parameters.AddWithValue("@daemonUuid", (object?)node.DaemonUuid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@daemonVersion", (object?)node.DaemonVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@protocolVersion", (object?)node.ProtocolVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@token", ProtectedToken(node));
        cmd.Parameters.AddWithValue("@lastError", (object?)node.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastSeen", NpgsqlDbType.Timestamp, ToTimestamp(node.LastSeen));

        var result = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
        
        if (result && _config.Cache.Enabled)
        {
            _store.Set(node.Guid, node);
            InvalidateListCache();
        }
        
        return result;
    }

    public async Task<bool> UpdateAsync(Node node)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");
        
        // Check whether another node already has this name; the node being updated keeps its own.
        const string checkSql = @"SELECT EXISTS(SELECT 1 FROM nodes WHERE name = @name AND uuid <> @id)";
        await using var checkCmd = new NpgsqlCommand(checkSql, npgsqlConn);
        checkCmd.Parameters.AddWithValue("@name", node.Name);
        checkCmd.Parameters.AddWithValue("@id", node.Guid);
        var existsObj = await DbExceptionGuard.ExecuteAsync(() => checkCmd.ExecuteScalarAsync());
        if (existsObj != null && (bool)existsObj)
        {
            throw new DuplicateEntityException("Node", "name", node.Name);
        }
        
        // Only the operator-editable columns. Pairing and daemon state belong to
        // SavePairingAsync and SaveDaemonStateAsync; writing them here could put a stale
        // token back over a pairing that completed after the node was read.
        const string sql = "UPDATE nodes SET name = @name, ip_address = @ip, port = @port, description = @desc WHERE uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@name", node.Name);
        cmd.Parameters.AddWithValue("@ip", node.IpAddress);
        cmd.Parameters.AddWithValue("@port", node.Port);
        cmd.Parameters.AddWithValue("@desc", (object?)node.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", node.Guid);

        var result = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;

        if (result && _config.Cache.Enabled)
        {
            // Dropped rather than replaced: the node passed in may carry older daemon
            // state than the row, which this method does not write.
            _store.Remove<Node>(node.Guid);
            InvalidateListCache();
        }
        
        return result;
    }

    public async Task<bool> SavePairingAsync(Node node)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "UPDATE nodes SET status = @status, daemon_uuid = @daemonUuid, daemon_version = @daemonVersion, protocol_version = @protocolVersion, daemon_token = @token, last_error = @lastError, last_seen = @lastSeen, daemon_key_pin = @keyPin WHERE uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@status", node.Status.ToString());
        cmd.Parameters.AddWithValue("@daemonUuid", (object?)node.DaemonUuid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@daemonVersion", (object?)node.DaemonVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@protocolVersion", (object?)node.ProtocolVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@token", ProtectedToken(node));
        cmd.Parameters.AddWithValue("@lastError", (object?)node.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastSeen", NpgsqlDbType.Timestamp, ToTimestamp(node.LastSeen));
        cmd.Parameters.AddWithValue("@keyPin", (object?)node.DaemonKeyPin ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", node.Guid);

        var result = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;

        if (result && _config.Cache.Enabled)
        {
            // Dropped rather than replaced: the node passed in may be older than the stored
            // name or address, which this method does not write.
            _store.Remove<Node>(node.Guid);
            InvalidateListCache();
        }

        return result;
    }

    public async Task<bool> SaveDaemonStateAsync(Node node)
    {
        if (node.DaemonToken == null) return false;

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // The state is written only while the node still has the token it was checked with, so a
        // pairing that completed meanwhile is not overwritten. Encrypted tokens differ on every
        // write, so they are compared after decrypting, with the row locked until the update.
        await using var transaction = await npgsqlConn.BeginTransactionAsync();

        await using (var lockCmd = new NpgsqlCommand("SELECT daemon_token FROM nodes WHERE uuid = @id FOR UPDATE", npgsqlConn, transaction))
        {
            lockCmd.Parameters.AddWithValue("@id", node.Guid);
            var stored = await DbExceptionGuard.ExecuteAsync(() => lockCmd.ExecuteScalarAsync()) as string;
            if (stored == null || _secrets.Unprotect(stored, TokenContext(node.Guid)) != node.DaemonToken)
            {
                return false;
            }
        }

        const string sql = "UPDATE nodes SET status = @status, daemon_version = @daemonVersion, protocol_version = @protocolVersion, last_error = @lastError, last_seen = @lastSeen WHERE uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn, transaction);
        cmd.Parameters.AddWithValue("@status", node.Status.ToString());
        cmd.Parameters.AddWithValue("@daemonVersion", (object?)node.DaemonVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@protocolVersion", (object?)node.ProtocolVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastError", (object?)node.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastSeen", NpgsqlDbType.Timestamp, ToTimestamp(node.LastSeen));
        cmd.Parameters.AddWithValue("@id", node.Guid);

        var result = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
        await transaction.CommitAsync();

        if (result && _config.Cache.Enabled)
        {
            _store.Remove<Node>(node.Guid);
            InvalidateListCache();
        }

        return result;
    }

    public async Task<bool> SaveKeyPinAsync(Guid nodeId, string keyPin, string? replacing)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        // Only over the pin the caller saw, so two changes at once cannot silently overwrite each other.
        const string sql = "UPDATE nodes SET daemon_key_pin = @pin WHERE uuid = @id AND daemon_key_pin IS NOT DISTINCT FROM @old";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@pin", keyPin);
        cmd.Parameters.AddWithValue("@id", nodeId);
        cmd.Parameters.Add(new NpgsqlParameter("@old", NpgsqlDbType.Varchar) { Value = (object?)replacing ?? DBNull.Value });
        var result = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;

        if (result && _config.Cache.Enabled)
        {
            _store.Remove<Node>(nodeId);
            InvalidateListCache();
        }

        return result;
    }

    public async Task<int> CountProtectedTokensAsync()
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM nodes WHERE starts_with(daemon_token, @prefix)", npgsqlConn);
        cmd.Parameters.AddWithValue("@prefix", AesGcmSecretProtector.ProtectedPrefix);
        return Convert.ToInt32(await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteScalarAsync()));
    }

    public async Task<int> ProtectPlainTokensAsync()
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        var plain = new List<(Guid Id, string Token)>();
        await using (var select = new NpgsqlCommand(
            "SELECT uuid, daemon_token FROM nodes WHERE daemon_token IS NOT NULL AND NOT starts_with(daemon_token, @prefix)", npgsqlConn))
        {
            select.Parameters.AddWithValue("@prefix", AesGcmSecretProtector.ProtectedPrefix);
            await using var reader = await DbExceptionGuard.ExecuteAsync(() => select.ExecuteReaderAsync());
            while (await reader.ReadAsync()) plain.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        var protectedCount = 0;
        foreach (var (id, token) in plain)
        {
            // Only if the token is still the plain one read above.
            await using var update = new NpgsqlCommand(
                "UPDATE nodes SET daemon_token = @protected WHERE uuid = @id AND daemon_token = @plain", npgsqlConn);
            update.Parameters.AddWithValue("@protected", _secrets.Protect(token, TokenContext(id)));
            update.Parameters.AddWithValue("@id", id);
            update.Parameters.AddWithValue("@plain", token);
            protectedCount += await DbExceptionGuard.ExecuteAsync(() => update.ExecuteNonQueryAsync());
        }

        if (protectedCount > 0 && _config.Cache.Enabled)
        {
            foreach (var (id, _) in plain) _store.Remove<Node>(id);
            InvalidateListCache();
        }

        return protectedCount;
    }

    public async Task<bool> DeleteAsync(Guid guid)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = "DELETE FROM nodes WHERE uuid = @id";
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("@id", guid);
        var result = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync()) > 0;
        
        if (result && _config.Cache.Enabled)
        {
            _store.Remove<Node>(guid);
            InvalidateListCache();
        }
        
        return result;
    }

    private Node MapNode(NpgsqlDataReader reader)
    {
        var guid = reader.GetGuid(0);
        // A token that cannot be decrypted reads as none, so the node shows up as needing a new pairing.
        var token = reader.IsDBNull(9) ? null : _secrets.Unprotect(reader.GetString(9), TokenContext(guid));
        return new Node(
            guid: guid,
            name: reader.GetString(1),
            ipAddress: reader.GetString(2),
            port: reader.GetInt32(3),
            description: reader.IsDBNull(4) ? null : reader.GetString(4),
            status: Enum.Parse<NodeStatus>(reader.GetString(5)),
            daemonUuid: reader.IsDBNull(6) ? (Guid?)null : reader.GetGuid(6),
            daemonVersion: reader.IsDBNull(7) ? null : reader.GetString(7),
            protocolVersion: reader.IsDBNull(8) ? null : reader.GetString(8),
            daemonToken: token,
            lastError: reader.IsDBNull(10) ? null : reader.GetString(10),
            // Stored as UTC without a zone; marking the kind makes it serialize with a Z, so a browser does not read it as local time.
            lastSeen: reader.IsDBNull(11) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc),
            createdAt: reader.IsDBNull(12) ? (DateTime?)null : reader.GetDateTime(12),
            daemonKeyPin: reader.IsDBNull(13) ? null : reader.GetString(13)
        );
    }

    /// <summary>
    /// <c>last_seen</c> is a timestamp without time zone holding UTC. Npgsql refuses to write a
    /// UTC <see cref="DateTime"/> into such a column, so the kind is dropped here.
    /// </summary>
    private static object ToTimestamp(DateTime? value) =>
        value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified) : DBNull.Value;

    private void InvalidateListCache()
    {
        // Invalidate all possible list cache keys
        // Since we don't know all possible limit/offset combinations, we use a simple pattern
        // In production, you might want to track all active keys or use a more sophisticated approach
        for (int limit = 10; limit <= 1000; limit += 10)
        {
            for (int offset = 0; offset <= 100; offset += 10)
            {
                var relationKey = $"NodesList:{limit}:{offset}";
                _store.RemoveRelation(relationKey);
            }
        }
    }
}
