using System;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Admin;

/// <summary>
/// Panel settings stored in the database, which administrators change in the panel. Each
/// change is recorded in the audit log with the value before and after.
/// </summary>
public static class PanelSettingsEndpoints
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(PanelSettingsEndpoints));

    public static IEndpointRouteBuilder MapPanelSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/admin/settings")
            .RequireAuthorization(policy => policy.RequireRole("Admin"))
            .DisableCookieRedirect();

        group.MapGet("/audit", (IPanelSettings settings) => Results.Ok(AuditView(settings)));

        group.MapPut("/audit", async (HttpContext ctx, AuditSettingsRequest? request, IPanelSettings settings) =>
        {
            if (request?.RetentionDays is not int days)
                return Results.BadRequest(new { error = "retentionDays is required." });

            var before = settings.AuditRetentionDays;
            try
            {
                await settings.SetAuditRetentionDaysAsync(days, Actor(ctx));
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (before != days)
            {
                Logger.Warning("The audit log retention was changed from {Before} to {After} days.", before, days);
                await AuditAsync(ctx, "Security.AuditRetentionUpdated", new { from = before, to = days });
            }
            return Results.Ok(AuditView(settings));
        });

        return endpoints;
    }

    private static object AuditView(IPanelSettings settings) => new
    {
        retentionDays = settings.AuditRetentionDays,
        defaultRetentionDays = PanelSettings.DefaultAuditRetentionDays,
        minRetentionDays = PanelSettings.MinAuditRetentionDays,
        maxRetentionDays = PanelSettings.MaxAuditRetentionDays
    };

    private static Guid? Actor(HttpContext ctx) =>
        Guid.TryParse(ctx.User?.FindFirst("guid")?.Value, out var id) ? id : null;

    private static System.Threading.Tasks.Task AuditAsync(HttpContext ctx, string type, object metadata) =>
        Logger.LogSecurityEventAsync(new SecurityEvent(
            type, null, Actor(ctx), ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            ctx.Request.Headers["User-Agent"], true, metadata));

    public record AuditSettingsRequest(int? RetentionDays);
}
