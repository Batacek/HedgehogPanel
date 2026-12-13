using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class StaySignedInRepository : IStaySignedInRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public StaySignedInRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task<IReadOnlyList<StaySignedInException>> ListDeniedUsersAsync() =>
        ListAsync("SELECT uuid, username FROM users WHERE stay_signed_in_denied ORDER BY username");

    public Task<IReadOnlyList<StaySignedInException>> ListDeniedGroupsAsync() =>
        ListAsync("SELECT uuid, name FROM groups WHERE stay_signed_in_denied ORDER BY name");

    public Task<Guid?> SetUserDeniedAsync(string username, bool denied) =>
        SetAsync("UPDATE users SET stay_signed_in_denied = @denied WHERE username = @name RETURNING uuid", username, denied);

    public Task<Guid?> SetGroupDeniedAsync(string name, bool denied) =>
        SetAsync("UPDATE groups SET stay_signed_in_denied = @denied WHERE name = @name RETURNING uuid", name, denied);

    private async Task<IReadOnlyList<StaySignedInException>> ListAsync(string sql)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        var list = new List<StaySignedInException>();
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        while (await reader.ReadAsync())
            list.Add(new StaySignedInException(reader.GetGuid(0), reader.GetString(1)));
        return list;
    }

    private async Task<Guid?> SetAsync(string sql, string name, bool denied)
    {
        ArgumentNullException.ThrowIfNull(name);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("denied", denied);
        cmd.Parameters.AddWithValue("name", name);
        var id = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteScalarAsync());
        return id is Guid guid ? guid : null;
    }
}
