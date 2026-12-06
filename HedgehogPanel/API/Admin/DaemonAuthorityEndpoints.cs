using System;
using System.Linq;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Admin;

/// <summary>
/// The certificate authorities the panel trusts for daemon certificates. Admins only: a trusted
/// authority can vouch for any daemon key at an address it names.
/// </summary>
public static class DaemonAuthorityEndpoints
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(DaemonAuthorityEndpoints));

    public static IEndpointRouteBuilder MapDaemonAuthorityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/admin/daemon-authorities")
            .RequireAuthorization(policy => policy.RequireRole("Admin"));

        group.MapGet("", async (IDaemonCertificateAuthorities authorities) =>
            Results.Ok((await authorities.ListAsync()).Select(View)));

        group.MapPost("", async (HttpContext ctx, AddAuthorityRequest request, IDaemonCertificateAuthorities authorities) =>
        {
            try
            {
                var added = await authorities.AddAsync(request.Name ?? string.Empty, request.Certificate ?? string.Empty);
                Logger.Warning("Trusted the certificate authority {Name} ({Fingerprint}) for daemon certificates.", added.Name, added.Fingerprint);
                await AuditAsync(ctx, "Daemon.AuthorityAdded", new { name = added.Name, fingerprint = added.Fingerprint });
                return Results.Ok(View(added));
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (DuplicateEntityException)
            {
                return Results.Conflict(new { error = "This certificate authority is already trusted." });
            }
        });

        group.MapDelete("/{id}", async (HttpContext ctx, string id, IDaemonCertificateAuthorities authorities) =>
        {
            if (!Guid.TryParse(id, out var guid)) return Results.BadRequest(new { error = "Invalid id." });
            if (!await authorities.RemoveAsync(guid)) return Results.NotFound(new { error = "Not found." });

            Logger.Warning("Stopped trusting the certificate authority {Id} for daemon certificates.", guid);
            await AuditAsync(ctx, "Daemon.AuthorityRemoved", new { id = guid });
            return Results.Ok(new { success = true });
        });

        return endpoints;
    }

    private static object View(DaemonCertificateAuthority authority) => new
    {
        id = authority.Id,
        name = authority.Name,
        fingerprint = authority.Fingerprint,
        subject = authority.Subject,
        notAfter = authority.NotAfter,
        createdAt = authority.CreatedAt
    };

    private static System.Threading.Tasks.Task AuditAsync(HttpContext ctx, string type, object metadata)
    {
        Guid? actor = Guid.TryParse(ctx.User?.FindFirst("guid")?.Value, out var parsed) ? parsed : null;
        return Logger.LogSecurityEventAsync(new SecurityEvent(
            type, null, actor, ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", ctx.Request.Headers["User-Agent"], true, metadata));
    }

    public record AddAuthorityRequest(string? Name, string? Certificate);
}
