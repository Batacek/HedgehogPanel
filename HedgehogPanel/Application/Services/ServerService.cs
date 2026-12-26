using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Infrastructure.Logging;

namespace HedgehogPanel.Application.Services;

public class ServerService : IServerService
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(ServerService));

    private readonly IServerRepository _serverRepository;
    private readonly ILocalIdRegistry _localIds;

    public ServerService(IServerRepository serverRepository, ILocalIdRegistry localIds)
    {
        _serverRepository = serverRepository;
        _localIds = localIds;
    }

    public async Task<Server?> GetServerByIdAsync(Guid id)
    {
        return await _serverRepository.GetByGuidAsync(id);
    }

    public async Task<IReadOnlyList<Server>> ListServersAsync(int limit = 100, int offset = 0)
    {
        return await _serverRepository.ListAsync(limit, offset);
    }

    public async Task<Server> CreateServerAsync(string name, string hostname, int port = 22, string? description = null)
    {
        name = TextPolicy.Normalize(name) ?? string.Empty;
        description = TextPolicy.Normalize(description);
        if (TextPolicy.CheckServer(name, description) is { } problem) throw new ValidationException(problem);

        var server = new Server(Guid.NewGuid(), name, hostname, port, description: description);
        var success = await _serverRepository.CreateAsync(server);
        if (!success) throw new Exception("Failed to create server");
        return server;
    }

    public async Task<bool> UpdateServerAsync(Server server)
    {
        // Only what changes is checked: text stored before these rules must not block other changes.
        var stored = await _serverRepository.GetByGuidAsync(server.Guid);
        if (stored != null)
        {
            var problem = (server.Name == stored.Name ? null : TextPolicy.CheckName("Server name", server.Name, TextPolicy.MaxServerNameLength))
                          ?? (server.Description == stored.Description ? null : TextPolicy.CheckDescription(server.Description));
            if (problem != null) throw new ValidationException(problem);
        }

        return await _serverRepository.UpdateAsync(server);
    }

    public async Task<bool> DeleteServerAsync(Guid id)
    {
        var deleted = await _serverRepository.DeleteAsync(id);
        // The database drops the server's short addresses with it.
        if (deleted) _localIds.Invalidate();
        return deleted;
    }

    public async Task<IReadOnlyList<Server>> ListServersByOwnerAsync(Guid userGuid, int limit = 100, int offset = 0)
    {
        return await _serverRepository.ListByOwnerAsync(userGuid, limit, offset);
    }

    public async Task<IReadOnlyList<Server>> ListUnownedServersAsync(int limit = 100, int offset = 0)
    {
        return await _serverRepository.ListUnownedAsync(limit, offset);
    }

    public async Task<string?> GetServerOwnerUsernameAsync(Guid serverGuid)
    {
        return await _serverRepository.GetOwnerUsernameAsync(serverGuid);
    }

    public async Task<bool> AssignServerToUserAsync(Guid serverGuid, Guid userGuid)
    {
        var assigned = await _serverRepository.AssignToUserAsync(serverGuid, userGuid);
        if (assigned)
        {
            // The new owner numbers the server in their list. The assignment stands even when
            // this fails: the number comes when the panel next starts.
            try
            {
                await _localIds.EnsureAsync(userGuid);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Could not number the server {ServerGuid} for its new owner {UserGuid}.", serverGuid, userGuid);
            }
        }
        return assigned;
    }
}
