using System.Linq;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Admin;

/// <summary>
/// The audit log: the security events the panel records, such as sign-ins, lockouts and
/// changes made by administrators. Admins only, read only, one bounded page at a time.
/// </summary>
public static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/admin/audit", async ([AsParameters] AuditRequest request, ISecurityEventRepository events) =>
            {
                if (!AuditLogQuery.TryParse(request.EventType, request.UserId, request.Username, request.Success,
                        request.From, request.To, request.IpAddress, request.Limit, request.Cursor,
                        out var query, out var error))
                    return Results.BadRequest(new { error });

                // One more than the page shows tells whether another page follows.
                var found = await events.ListAsync(query.Filter, query.PageSize + 1);
                var page = found.Take(query.PageSize).ToList();
                var nextCursor = found.Count > query.PageSize
                    ? AuditLogQuery.EncodeCursor(new SecurityEventCursor(page[^1].OccurredAtUtc, page[^1].Id))
                    : null;

                return Results.Ok(new { items = page.Select(View), nextCursor });
            })
            .RequireAuthorization(policy => policy.RequireRole("Admin"))
            // A script asking for the log gets 401 or 403, not a redirect to the login page.
            .DisableCookieRedirect();

        return endpoints;
    }

    private static object View(SecurityEventRecord e) => new
    {
        id = e.Id,
        occurredAt = e.OccurredAtUtc,
        eventType = e.EventType,
        success = e.Success,
        userId = e.UserId,
        username = e.Username,
        actorUserId = e.ActorUserId,
        actorUsername = e.ActorUsername,
        ipAddress = e.IpAddress,
        userAgent = e.UserAgent,
        details = AuditEventDetails.From(e.MetadataJson)
    };

    /// <summary>The query string, checked by <see cref="AuditLogQuery.TryParse"/> rather than by
    /// binding, so a wrong value gets an answer that says what is wrong.</summary>
    public record AuditRequest(
        string? EventType, string? UserId, string? Username, string? Success,
        string? From, string? To, string? IpAddress, string? Limit, string? Cursor);
}
