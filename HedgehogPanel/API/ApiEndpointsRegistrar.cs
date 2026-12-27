using HedgehogPanel.API.Addressing;
using HedgehogPanel.API.Auth;
using HedgehogPanel.API.Servers;
using HedgehogPanel.API.Admin;
using HedgehogPanel.API.Nodes;
using HedgehogPanel.API.Fonts;
using HedgehogPanel.API.Setup;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API;

public static class ApiEndpointsRegistrar
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(ApiEndpointsRegistrar));
    public static IEndpointRouteBuilder MapApi(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping API endpoints: Auth, Account, Two-factor, Setup, Servers, LocalIds, Nodes, Node daemons, Admin, Audit, Panel settings and Fonts...");
        endpoints.MapAuthEndpoints();
        endpoints.MapAccountEndpoints();
        endpoints.MapTwoFactorEndpoints();
        endpoints.MapSetupEndpoints();
        endpoints.MapServerEndpoints();
        endpoints.MapLocalIdEndpoints();
        endpoints.MapNodeEndpoints();
        endpoints.MapNodeDaemonEndpoints();
        endpoints.MapAdminEndpoints();
        endpoints.MapDaemonAuthorityEndpoints();
        endpoints.MapAuditEndpoints();
        endpoints.MapPanelSettingsEndpoints();
        endpoints.MapFontEndpoints();
        Logger.Information("API endpoints mapped.");
        return endpoints;
    }
}