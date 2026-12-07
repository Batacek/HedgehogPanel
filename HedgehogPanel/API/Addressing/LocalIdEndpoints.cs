using System;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Addressing;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Addressing;

/// <summary>
/// Short addresses: looking them up, and the numbers and labels in the signed-in user's own list.
/// Short addresses are for people; every action elsewhere takes the GUID a lookup returns.
/// </summary>
public static class LocalIdEndpoints
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(LocalIdEndpoints));

    public static IEndpointRouteBuilder MapLocalIdEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping LocalId endpoints...");

        var group = endpoints.MapGroup("/api/local-ids").RequireAuthorization();

        // GET /api/local-ids/resolve?q=1.22.3 - what an address points to, among what the user may see
        group.MapGet("/resolve", async (HttpContext ctx, string? q, ILocalIdResolver resolver) =>
        {
            if (!TryGetUser(ctx, out var userGuid, out var isAdmin)) return Results.Unauthorized();

            var resolution = await resolver.ResolveAsync(q, userGuid, isAdmin);
            if (!resolution.IsValid) return Results.BadRequest(new { error = resolution.Error });

            return Results.Ok(new
            {
                matches = resolution.Matches.Select(m => new
                {
                    kind = m.Kind.ToString().ToLowerInvariant(),
                    id = m.Guid,
                    serverId = m.ServerGuid,
                    name = m.Name,
                    address = m.Address,
                    dnsAddress = m.DnsAddress
                })
            });
        });

        // PUT /api/local-ids/servers/{id} - set the number and/or label of a server in my list
        group.MapPut("/servers/{id}", async (HttpContext ctx, string id, SetLocalIdRequest req, ILocalIdRegistry registry) =>
        {
            if (!TryGetUser(ctx, out var userGuid, out var isAdmin)) return Results.Unauthorized();
            if (!Guid.TryParse(id, out var serverGuid)) return Results.BadRequest(new { error = "Invalid server id." });
            if (!TryReadRequest(req, out var localId, out var localDn, out var problem)) return Results.BadRequest(new { error = problem });

            try
            {
                var entry = await registry.SetServerAsync(userGuid, isAdmin, serverGuid, localId, localDn);
                if (entry is null) return Results.NotFound(new { error = "Server not found." });
                return Results.Ok(new { id = entry.ServerGuid, localId = entry.LocalId, localDn = entry.LocalDn, isAlias = entry.IsAlias });
            }
            catch (DuplicateEntityException ex)
            {
                return Results.Conflict(new { error = $"That {ex.Field} is already used in your list." });
            }
            catch (EntityNotFoundException)
            {
                // Deleted in the meantime.
                return Results.NotFound(new { error = "Server not found." });
            }
        });

        // DELETE /api/local-ids/servers/{id} - remove my alias of a server
        group.MapDelete("/servers/{id}", async (HttpContext ctx, string id, ILocalIdRegistry registry) =>
        {
            if (!TryGetUser(ctx, out var userGuid, out _)) return Results.Unauthorized();
            if (!Guid.TryParse(id, out var serverGuid)) return Results.BadRequest(new { error = "Invalid server id." });

            return AliasRemoved(await registry.RemoveServerAliasAsync(userGuid, serverGuid), "server");
        });

        // PUT /api/local-ids/services/{id} - set the number and/or label of a service in my list
        group.MapPut("/services/{id}", async (HttpContext ctx, string id, SetLocalIdRequest req, ILocalIdRegistry registry) =>
        {
            if (!TryGetUser(ctx, out var userGuid, out var isAdmin)) return Results.Unauthorized();
            if (!Guid.TryParse(id, out var serviceGuid)) return Results.BadRequest(new { error = "Invalid service id." });
            if (!TryReadRequest(req, out var localId, out var localDn, out var problem)) return Results.BadRequest(new { error = problem });

            try
            {
                var entry = await registry.SetServiceAsync(userGuid, isAdmin, serviceGuid, localId, localDn);
                if (entry is null) return Results.NotFound(new { error = "Service not found." });
                return Results.Ok(new
                {
                    id = entry.ServiceGuid, serverId = entry.ServerGuid, localId = entry.LocalId, localDn = entry.LocalDn,
                    isAlias = entry.IsAlias
                });
            }
            catch (DuplicateEntityException ex)
            {
                return Results.Conflict(new { error = $"That {ex.Field} is already used on this server in your list." });
            }
            catch (EntityNotFoundException)
            {
                return Results.NotFound(new { error = "Service not found." });
            }
        });

        // DELETE /api/local-ids/services/{id} - remove my alias of a service
        group.MapDelete("/services/{id}", async (HttpContext ctx, string id, ILocalIdRegistry registry) =>
        {
            if (!TryGetUser(ctx, out var userGuid, out _)) return Results.Unauthorized();
            if (!Guid.TryParse(id, out var serviceGuid)) return Results.BadRequest(new { error = "Invalid service id." });

            return AliasRemoved(await registry.RemoveServiceAliasAsync(userGuid, serviceGuid), "service");
        });

        return endpoints;
    }

    /// <summary>A number from 1 to 254 and/or a label; what is left out stays as it is.</summary>
    public record SetLocalIdRequest(int? LocalId, string? LocalDn);

    private static bool TryGetUser(HttpContext ctx, out Guid userGuid, out bool isAdmin)
    {
        isAdmin = ctx.User.IsInRole("Admin");
        return Guid.TryParse(ctx.User.FindFirst("guid")?.Value, out userGuid);
    }

    private static bool TryReadRequest(SetLocalIdRequest? req, out byte? localId, out string? localDn, out string? problem)
    {
        localId = null;
        localDn = null;
        problem = null;

        if (req is null || (req.LocalId is null && req.LocalDn is null))
        {
            problem = "Give a number, a label, or both.";
            return false;
        }

        if (req.LocalId is { } number)
        {
            if (!LocalId.IsValid(number))
            {
                problem = $"The number must be from {LocalId.Min} to {LocalId.Max}.";
                return false;
            }
            localId = (byte)number;
        }

        if (req.LocalDn is not null)
        {
            localDn = LocalDn.Normalize(req.LocalDn);
            if (localDn is null)
            {
                problem = $"A label has 1 to {LocalDn.MaxLength} lowercase letters, digits and inner hyphens, with at least one letter.";
                return false;
            }
        }

        return true;
    }

    private static IResult AliasRemoved(AliasRemoval removal, string kind) => removal switch
    {
        AliasRemoval.Removed => Results.Ok(new { success = true }),
        AliasRemoval.NotAnAlias => Results.Conflict(new { error = $"This {kind} is yours: its address stays as long as you own it." }),
        _ => Results.NotFound(new { error = $"You have no alias for this {kind}." })
    };
}
