using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Nodes;

public static class NodeEndpoints
{
    /// <summary>
    /// The rate limit of every endpoint that changes nodes or makes the panel contact a daemon,
    /// here and in <see cref="NodeDaemonEndpoints"/>. Reading the list of nodes is not one of them.
    /// </summary>
    public const string RateLimitPolicy = "NodeRateLimit";

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(NodeEndpoints));

    public static IEndpointRouteBuilder MapNodeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping Node endpoints...");

        // GET /api/nodes - List all nodes for an administrator; anyone else gets a summary of
        // the nodes their own servers run on
        endpoints.MapGet("/api/nodes", async (HttpContext ctx, INodeRepository nodeRepository) =>
        {
            try
            {
                if (!ctx.User.IsInRole("Admin")) return await ListForOwnerAsync(ctx, nodeRepository);

                Logger.Debug("Fetching all nodes...");
                var nodes = await nodeRepository.ListAsync(100, 0);

                var nodeList = new List<object>();
                foreach (var node in nodes)
                {
                    // The daemon token never leaves the server; `paired` says whether there is one.
                    nodeList.Add(new
                    {
                        id = node.Guid.ToString(),
                        name = node.Name,
                        ipAddress = node.IpAddress,
                        port = node.Port,
                        description = node.Description,
                        status = node.Status.ToString(),
                        paired = node.IsPaired,
                        daemonUuid = node.DaemonUuid?.ToString(),
                        daemonVersion = node.DaemonVersion,
                        protocolVersion = node.ProtocolVersion,
                        // Judged here so the browser does not have to repeat the version rules;
                        // null until a daemon has reported a protocol version.
                        compatibility = node.ProtocolVersion == null ? null : DaemonProtocol.Evaluate(node.ProtocolVersion).ToString(),
                        keyFingerprint = node.DaemonKeyPin == null ? null : DaemonKeys.Fingerprint(node.DaemonKeyPin),
                        lastError = node.LastError,
                        lastSeen = node.LastSeen,
                        createdAt = node.CreatedAt
                    });
                }

                Logger.Information("Returning {Count} nodes.", nodeList.Count);
                return Results.Ok(nodeList);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[GET /api/nodes] Failed to load nodes.");
                return Results.Ok(Array.Empty<object>());
            }
        }).RequireAuthorization();

        // POST /api/nodes - Create a new node
        endpoints.MapPost("/api/nodes", async (HttpContext ctx, INodeRepository nodeRepository, DaemonAddressPolicy addresses, CreateNodeRequest request) =>
        {
            try
            {
                var problem = NodeInputPolicy.Check(request.Name, request.IpAddress, request.Port, request.Description);
                if (problem != null) return Results.BadRequest(new { error = problem });

                Logger.Debug("Creating new node: {Name}", request.Name);

                var node = new Node(
                    guid: Guid.NewGuid(),
                    name: request.Name.Trim(),
                    ipAddress: NodeInputPolicy.NormalizeAddress(request.IpAddress),
                    port: request.Port,
                    description: request.Description
                );

                if (addresses.Check(node.IpAddress) is { } refusal)
                {
                    await LogChangeAsync(ctx, "Node.Created", false,
                        new { name = ForAudit(node.Name), address = ForAudit(node.IpAddress), port = node.Port, reason = refusal });
                    return Results.BadRequest(new { error = refusal });
                }

                var created = await nodeRepository.CreateAsync(node);
                if (created)
                {
                    Logger.Information("Node created successfully: {NodeId}", node.Guid);
                    await LogChangeAsync(ctx, "Node.Created", true,
                        new { nodeId = node.Guid, name = ForAudit(node.Name), address = ForAudit(node.IpAddress), port = node.Port });
                    return Results.Ok(new { id = node.Guid.ToString(), message = "Node created successfully" });
                }

                Logger.Warning("Failed to create node: {Name}", request.Name);
                return Results.BadRequest(new { error = "Failed to create node" });
            }
            catch (Exception ex) when (ex is DomainException or ArgumentException)
            {
                return Rejected(ex, "POST /api/nodes");
            }
        }).RequireAuthorization(policy => policy.RequireRole("Admin")).RequireRateLimiting(RateLimitPolicy);

        // PUT /api/nodes/{id} - Update an existing node
        endpoints.MapPut("/api/nodes/{id}", async (HttpContext ctx, INodeRepository nodeRepository, DaemonAddressPolicy addresses, string id, UpdateNodeRequest request) =>
        {
            try
            {
                if (!Guid.TryParse(id, out var nodeGuid))
                {
                    return Results.BadRequest(new { error = "Invalid node ID" });
                }

                var problem = NodeInputPolicy.Check(request.Name, request.IpAddress, request.Port, request.Description);
                if (problem != null) return Results.BadRequest(new { error = problem });

                Logger.Debug("Updating node: {NodeId}", nodeGuid);

                var existingNode = await nodeRepository.GetByGuidAsync(nodeGuid);
                if (existingNode == null)
                {
                    Logger.Warning("Node not found: {NodeId}", nodeGuid);
                    return Results.NotFound(new { error = "Node not found" });
                }

                // Only the operator-editable fields come from the request. UpdateAsync writes nothing
                // else, except that it removes the pairing when the node moves without a pinned key.
                var updatedNode = new Node(
                    guid: nodeGuid,
                    name: request.Name.Trim(),
                    ipAddress: NodeInputPolicy.NormalizeAddress(request.IpAddress),
                    port: request.Port,
                    description: request.Description
                );

                if (addresses.Check(updatedNode.IpAddress) is { } refusal)
                {
                    await LogChangeAsync(ctx, "Node.Updated", false, new
                    {
                        nodeId = nodeGuid,
                        name = ForAudit(updatedNode.Name),
                        address = ForAudit(updatedNode.IpAddress),
                        port = updatedNode.Port,
                        previousAddress = ForAudit(existingNode.IpAddress),
                        previousPort = existingNode.Port,
                        reason = refusal
                    });
                    return Results.BadRequest(new { error = refusal });
                }

                var update = await nodeRepository.UpdateAsync(updatedNode);
                if (update != null)
                {
                    Logger.Information("Node updated successfully: {NodeId}; pairing removed: {PairingRemoved}", nodeGuid, update.PairingRemoved);
                    await LogChangeAsync(ctx, "Node.Updated", true, new
                    {
                        nodeId = nodeGuid,
                        name = ForAudit(updatedNode.Name),
                        address = ForAudit(updatedNode.IpAddress),
                        port = updatedNode.Port,
                        previousAddress = ForAudit(update.PreviousAddress),
                        previousPort = update.PreviousPort,
                        pairingRemoved = update.PairingRemoved
                    });
                    return Results.Ok(new
                    {
                        message = update.PairingRemoved
                            ? "Node updated. Its address changed, so its pairing was removed: pair the node again."
                            : "Node updated successfully",
                        pairingRemoved = update.PairingRemoved
                    });
                }

                Logger.Warning("Failed to update node: {NodeId}", nodeGuid);
                return Results.BadRequest(new { error = "Failed to update node" });
            }
            catch (Exception ex) when (ex is DomainException or ArgumentException)
            {
                return Rejected(ex, "PUT /api/nodes/{id}");
            }
        }).RequireAuthorization(policy => policy.RequireRole("Admin")).RequireRateLimiting(RateLimitPolicy);

        // DELETE /api/nodes/{id} - Delete a node
        // Unexpected failures are left to the global exception handler, which logs them
        // and answers with a generic message.
        endpoints.MapDelete("/api/nodes/{id}", async (HttpContext ctx, INodeRepository nodeRepository, string id) =>
        {
            if (!Guid.TryParse(id, out var nodeGuid))
            {
                return Results.BadRequest(new { error = "Invalid node ID" });
            }

            Logger.Debug("Deleting node: {NodeId}", nodeGuid);

            // Read first, so the audit log can say what was deleted.
            var node = await nodeRepository.GetByGuidAsync(nodeGuid);
            var deleted = await nodeRepository.DeleteAsync(nodeGuid);
            if (deleted)
            {
                Logger.Information("Node deleted successfully: {NodeId}", nodeGuid);
                await LogChangeAsync(ctx, "Node.Deleted", true,
                    new { nodeId = nodeGuid, name = ForAudit(node?.Name), address = ForAudit(node?.IpAddress), port = node?.Port });
                return Results.Ok(new { message = "Node deleted successfully" });
            }

            Logger.Warning("Failed to delete node or node not found: {NodeId}", nodeGuid);
            return Results.NotFound(new { error = "Node not found" });
        }).RequireAuthorization(policy => policy.RequireRole("Admin")).RequireRateLimiting(RateLimitPolicy);

        return endpoints;
    }

    /// <summary>
    /// The nodes that host the caller's own servers, by name and status only. Built apart from
    /// the administrators' list, so a field added there does not show up here.
    /// </summary>
    private static async Task<IResult> ListForOwnerAsync(HttpContext ctx, INodeRepository nodeRepository)
    {
        if (!Guid.TryParse(ctx.User.FindFirst("guid")?.Value, out var userGuid))
        {
            Logger.Warning("/api/nodes requested without valid user guid. Returning 401 Unauthorized.");
            return Results.Unauthorized();
        }

        var nodes = await nodeRepository.ListForOwnerAsync(userGuid);
        Logger.Information("Returning {Count} nodes for user {UserGuid}.", nodes.Count, userGuid);
        return Results.Ok(nodes.Select(node => new
        {
            id = node.Guid.ToString(),
            name = node.Name,
            status = node.Status.ToString()
        }));
    }

    private static Task LogChangeAsync(HttpContext ctx, string eventType, bool success, object metadata)
    {
        var actorGuidClaim = ctx.User?.FindFirst("guid")?.Value;
        Guid? actorGuid = Guid.TryParse(actorGuidClaim, out var parsed) ? parsed : null;

        return Logger.LogSecurityEventAsync(new SecurityEvent(
            eventType,
            null,
            actorGuid,
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            ctx.Request.Headers["User-Agent"],
            success,
            metadata
        ));
    }

    /// <summary>
    /// Text an administrator typed, as it goes into the audit log. The database cannot store a NUL
    /// character in the event's details and would drop the whole event, so control characters are
    /// written out. Text longer than the audit log shows is cut; an IPv6 zone can have any length.
    /// </summary>
    private static string? ForAudit(string? text)
    {
        if (text == null) return null;
        if (text.Length > AuditEventDetails.MaxValueLength) text = text[..AuditEventDetails.MaxValueLength];
        return ControlCharacterEnricher.Escape(text);
    }

    /// <summary>
    /// Answers a node change that broke a rule. A domain rule, such as a unique name, explains
    /// itself in words meant for the user; invalid arguments get a generic message, so the
    /// names of parameters and other internals never reach the client. Any other exception is
    /// not caught here and goes to the global exception handler.
    /// </summary>
    private static IResult Rejected(Exception ex, string route)
    {
        if (ex is DomainException)
        {
            Logger.Warning("[{Route}] Rejected: {Reason}", route, ex.Message);
            return Results.BadRequest(new { error = ex.Message });
        }

        Logger.Warning(ex, "[{Route}] Rejected invalid node data.", route);
        return Results.BadRequest(new { error = "Invalid node data." });
    }
}

public record CreateNodeRequest(string Name, string IpAddress, int Port, string? Description);
public record UpdateNodeRequest(string Name, string IpAddress, int Port, string? Description);
