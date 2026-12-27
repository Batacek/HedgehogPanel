using System;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Extensions;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.API.Setup;

/// <summary>
/// The first-run setup that creates a production panel's first administrator. All of it is
/// anonymous by necessity: nobody can sign in yet. What protects it is described on
/// <see cref="FirstRunSetup"/>.
/// </summary>
public static class SetupEndpoints
{
    public const string ReservationCookie = "HedgehogSetup";
    public const string RateLimitPolicy = "SetupRateLimit";

    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(SetupEndpoints));

    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Also tells the login page which mode the panel runs in, so it shows the demo
        // credentials only on a demo panel.
        endpoints.MapGet("/api/setup/status", (HttpContext ctx, FirstRunSetup setup, IPanelModeProvider mode, PasswordPolicy passwordPolicy) =>
        {
            var status = setup.Status(ctx.Request.Cookies[ReservationCookie]);
            return Results.Ok(Describe(status, mode.Mode, passwordPolicy));
        }).AllowAnonymous();

        endpoints.MapPost("/api/setup/start", async (HttpContext ctx, StartSetupRequest? req, FirstRunSetup setup, IPanelModeProvider mode, PasswordPolicy passwordPolicy, IWebHostEnvironment env) =>
        {
            var ip = ClientIp(ctx);
            var token = ctx.Request.Cookies[ReservationCookie];
            var result = setup.Start(req?.Code, token, ip);

            switch (result.Outcome)
            {
                case SetupStartOutcome.Started:
                    if (result.Token != token)
                    {
                        await AuditAsync(ctx, "Setup.Started", true);
                    }

                    ctx.Response.Cookies.Append(ReservationCookie, result.Token!, new CookieOptions
                    {
                        HttpOnly = true,
                        SameSite = SameSiteMode.Strict,
                        Secure = !env.IsDevelopment(),
                        Path = "/api/setup",
                        IsEssential = true
                    });
                    return Results.Ok(Describe(setup.Status(result.Token), mode.Mode, passwordPolicy));

                case SetupStartOutcome.NotRequired:
                    return Results.NotFound(new { error = "The panel is already set up." });

                case SetupStartOutcome.InProgressElsewhere:
                    return Results.Conflict(new
                    {
                        error = "The setup is being completed in another browser. If that is not you, restart the panel."
                    });

                case SetupStartOutcome.CodeRequired:
                    return Results.BadRequest(new { error = "Enter the setup code.", codeRequired = true });

                case SetupStartOutcome.CodeReplaced:
                    await AuditAsync(ctx, "Setup.CodeRejected", false, new { replaced = true });
                    return Results.BadRequest(new
                    {
                        error = "Too many wrong codes. A new setup code was issued; find it in the panel's console or setup code file.",
                        codeRequired = true
                    });

                default:
                    await AuditAsync(ctx, "Setup.CodeRejected", false);
                    return Results.BadRequest(new { error = "Wrong setup code.", codeRequired = true });
            }
        })
        .AllowAnonymous()
        .RequireHttps()
        .RequireRateLimiting(RateLimitPolicy);

        endpoints.MapPost("/api/setup/complete", async (HttpContext ctx, CompleteSetupRequest? req, FirstRunSetup setup,
            IAccountService accounts, IGroupService groups, PasswordPolicy passwordPolicy) =>
        {
            var token = ctx.Request.Cookies[ReservationCookie];
            if (!setup.Holds(token))
            {
                return setup.IsRequired
                    ? Results.Conflict(new { error = "Start the setup first, or it was taken over after a long pause." })
                    : Results.NotFound(new { error = "The panel is already set up." });
            }

            if (req is null || string.IsNullOrWhiteSpace(req.Email))
                return Results.BadRequest(new { error = "Missing required fields." });
            if (EmailPolicy.Check(req.Email.Trim()) is { } emailProblem)
                return Results.BadRequest(new { error = emailProblem });

            var problem = UsernamePolicy.Check(req.Username) ?? passwordPolicy.Check(req.Username, req.Password);
            if (problem != null)
                return Results.BadRequest(new { error = problem });

            var username = req.Username!.Trim();
            var adminGroup = await groups.GetGroupByNameAsync(DefaultAccounts.AdminGroup)
                             ?? await groups.CreateGroupAsync(DefaultAccounts.AdminGroup, "Administrators");

            HedgehogPanel.Domain.Entities.Account account;
            try
            {
                account = await accounts.CreateAccountAsync(username, req.Email.Trim(), req.Password!);
            }
            catch (DatabaseConstraintException)
            {
                return Results.Conflict(new { error = "A user with the same username or email already exists." });
            }

            await groups.AddMemberAsync(adminGroup.Name, username, DefaultAccounts.Admin.GroupPriority);
            setup.Finish(token);
            ctx.Response.Cookies.Delete(ReservationCookie, new CookieOptions { Path = "/api/setup" });

            Logger.Warning("The first-run setup is complete: administrator {Username} was created from {IP}.",
                username, ClientIp(ctx));
            await Logger.LogSecurityEventAsync(new SecurityEvent(
                "Setup.Completed", account.Guid, null, ClientIp(ctx), ctx.Request.Headers["User-Agent"], true,
                new { username }));

            return Results.Ok(new { success = true });
        })
        .AllowAnonymous()
        .RequireHttps()
        .RequireRateLimiting(RateLimitPolicy);

        return endpoints;
    }

    private static object Describe(SetupStatus status, PanelMode mode, PasswordPolicy passwordPolicy) => new
    {
        mode = mode.ToString(),
        required = status.Required,
        codeRequired = status.CodeRequired,
        openSecondsLeft = status.OpenSecondsLeft,
        inProgressElsewhere = status.InProgressElsewhere,
        yours = status.Yours,
        // Only for the form that creates the first administrator.
        passwordMinLength = status.Required ? passwordPolicy.MinLength : (int?)null
    };

    private static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static System.Threading.Tasks.Task AuditAsync(HttpContext ctx, string type, bool success, object? metadata = null) =>
        Logger.LogSecurityEventAsync(new SecurityEvent(
            type, null, null, ClientIp(ctx), ctx.Request.Headers["User-Agent"], success, metadata));

    public record StartSetupRequest(string? Code);

    public record CompleteSetupRequest(string? Username, string? Email, string? Password);
}
