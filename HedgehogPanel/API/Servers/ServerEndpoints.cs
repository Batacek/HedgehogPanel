using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Domain.Addressing;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Persistence.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Servers;

public static class ServerEndpoints
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(ServerEndpoints));
    public static IEndpointRouteBuilder MapServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping Server endpoints...");
        endpoints.MapGet("/api/servers", async (HttpContext ctx, IServerService serverService, ILocalIdRegistry localIds) =>
        {
            var userGuidStr = ctx.User?.FindFirst("guid")?.Value;
            if (string.IsNullOrEmpty(userGuidStr) || !Guid.TryParse(userGuidStr, out var userGuid))
            {
                Logger.Warning("/api/servers requested without valid user guid. Returning 401 Unauthorized.");
                return Results.Unauthorized();
            }

            var isAdmin = ctx.User?.IsInRole("Admin") == true;

            try
            {
                Logger.Debug("Fetching servers for user {UserGuid} (Admin={IsAdmin})...", userGuid, isAdmin);
                
                var userServers = await serverService.ListServersByOwnerAsync(userGuid);
                var servers = userServers.ToList();

                if (isAdmin)
                {
                    var unownedServers = await serverService.ListUnownedServersAsync();
                    foreach (var s in unownedServers)
                    {
                        if (servers.All(existing => existing.Guid != s.Guid))
                        {
                            servers.Add(s);
                        }
                    }
                }
                
                var (me, addresses) = await LoadAddressesAsync(localIds, userGuid);

                var serverList = new List<object>();
                foreach (var server in servers)
                {
                    var owner = await serverService.GetServerOwnerUsernameAsync(server.Guid);
                    var entry = addresses.GetValueOrDefault(server.Guid);
                    serverList.Add(new
                    {
                        id = server.Guid.ToString(),
                        name = server.Name,
                        hostname = server.Hostname,
                        daemonPort = server.DaemonPort,
                        description = server.Description,
                        owner = owner ?? "Unknown",
                        role = owner != null ? "Owner" : "Member",
                        status = server.Status.ToString(),
                        nodeUuid = server.NodeUuid?.ToString(),
                        // The server's short address in this user's list, when it has one.
                        localId = entry?.LocalId,
                        localDn = entry?.LocalDn,
                        isAlias = entry?.IsAlias ?? false,
                        address = me is null || entry is null ? null : LocalAddress.FormatNumbers(me.LocalId, entry.LocalId, false, null),
                        dnsAddress = me is null || entry is null ? null : LocalAddress.FormatLabels(me.LocalDn, entry.LocalDn, null)
                    });
                }
                Logger.Information("Returning {Count} servers for user {UserGuid}.", serverList.Count, userGuid);
                return Results.Ok(serverList);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[GET /api/servers] Failed to load servers for user {UserGuid}.", userGuid);
                return Results.Ok(Array.Empty<object>());
            }
        }).RequireAuthorization();

        return endpoints;
    }

    /// <summary>
    /// The user's own short address and their entries for servers. The list is shown without
    /// addresses when these cannot be read.
    /// </summary>
    private static async Task<(UserLocalId? Me, Dictionary<Guid, ServerLocalId> Servers)> LoadAddressesAsync(
        ILocalIdRegistry localIds, Guid userGuid)
    {
        try
        {
            var me = await localIds.GetUserAsync(userGuid);
            var servers = (await localIds.ListServersAsync(userGuid)).ToDictionary(e => e.ServerGuid);
            return (me, servers);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "[GET /api/servers] Failed to load short addresses for user {UserGuid}.", userGuid);
            return (null, new Dictionary<Guid, ServerLocalId>());
        }
    }
}