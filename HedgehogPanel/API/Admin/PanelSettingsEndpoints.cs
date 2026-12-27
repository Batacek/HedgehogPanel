using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Exceptions;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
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
            .RequireAuthorization(policy => policy.RequireRole("Admin"));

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

        group.MapGet("/sessions", async (IPanelSettings settings, IStaySignedInRepository exceptions) =>
            Results.Ok(await SessionsViewAsync(settings, exceptions)));

        group.MapPut("/sessions", async (HttpContext ctx, SessionSettingsRequest? request, IPanelSettings settings, IStaySignedInRepository exceptions) =>
        {
            if (request?.LifetimeHours is not int hours || request.StaySignedInAllowed is not bool staySignedIn)
                return Results.BadRequest(new { error = "lifetimeHours and staySignedInAllowed are required." });

            var before = new
            {
                lifetimeHours = settings.SessionLifetimeHours,
                staySignedInAllowed = settings.StaySignedInAllowed,
                idleMinutes = settings.IdleTimeoutMinutes
            };
            // A request without it, as they were before this setting existed, leaves it as it is.
            var idleMinutes = request.IdleTimeoutMinutes ?? before.idleMinutes;
            try
            {
                await settings.SetSessionSettingsAsync(hours, staySignedIn, Actor(ctx), request.IdleTimeoutMinutes);
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (before.lifetimeHours != hours || before.staySignedInAllowed != staySignedIn || before.idleMinutes != idleMinutes)
            {
                Logger.Warning("Session settings changed: lifetime {Before} -> {After} hours, stay signed in {AllowedBefore} -> {AllowedAfter}, " +
                               "idle timeout {IdleBefore} -> {IdleAfter} minutes.",
                    before.lifetimeHours, hours, before.staySignedInAllowed, staySignedIn, before.idleMinutes, idleMinutes);
                await AuditAsync(ctx, "Security.SessionSettingsUpdated", new
                {
                    previousLifetimeHours = before.lifetimeHours,
                    lifetimeHours = hours,
                    previousStaySignedInAllowed = before.staySignedInAllowed,
                    staySignedInAllowed = staySignedIn,
                    previousIdleTimeoutMinutes = before.idleMinutes,
                    idleTimeoutMinutes = idleMinutes
                });
            }
            return Results.Ok(await SessionsViewAsync(settings, exceptions));
        });

        group.MapGet("/passwords", (IPanelSettings settings) => Results.Ok(PasswordsView(settings)));

        group.MapPut("/passwords", async (HttpContext ctx, PasswordSettingsRequest? request, IPanelSettings settings) =>
        {
            // Going back to the configured minimum is asked for in words, so a body without a number does not do it.
            if (request is null || request.MinLength.HasValue == (request.UseDefault == true))
                return Results.BadRequest(new { error = "Either minLength or \"useDefault\": true is required." });

            var before = settings.PasswordMinLength;
            var wasSet = settings.PasswordMinLengthIsSet;
            try
            {
                await settings.SetPasswordMinLengthAsync(request.MinLength, Actor(ctx));
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var after = settings.PasswordMinLength;
            if (before != after || wasSet != request.MinLength.HasValue)
            {
                Logger.Warning("The minimum password length was changed from {Before} to {After} characters.", before, after);
                await AuditAsync(ctx, "Security.PasswordSettingsUpdated", new { from = before, to = after, isDefault = !request.MinLength.HasValue });
            }
            return Results.Ok(PasswordsView(settings));
        });

        group.MapGet("/two-factor", async (HttpContext ctx, IPanelSettings settings, IAccountRepository accounts) =>
            Results.Ok(await TwoFactorViewAsync(ctx, settings, accounts)));

        group.MapPut("/two-factor", async (HttpContext ctx, TwoFactorSettingsRequest? request, IPanelSettings settings, IAccountRepository accounts) =>
        {
            if (request?.RequiredForAdmins is not bool required)
                return Results.BadRequest(new { error = "requiredForAdmins is required." });

            // Whoever turns it on would otherwise lose the rights to turn it off again.
            if (required && !await HasTwoFactorAsync(ctx, accounts))
                return Results.BadRequest(new { error = "Turn on two-factor authentication for your own account first.", failure = "TwoFactorNeeded" });

            var before = settings.TwoFactorRequiredForAdmins;
            await settings.SetTwoFactorRequiredForAdminsAsync(required, Actor(ctx));
            if (before != required)
            {
                Logger.Warning("Two-factor authentication is {Required} for administrators.", required ? "now required" : "no longer required");
                await AuditAsync(ctx, "Security.TwoFactorSettingsUpdated", new { from = before, to = required });
            }
            return Results.Ok(await TwoFactorViewAsync(ctx, settings, accounts));
        });

        group.MapGet("/lockout", (IPanelSettings settings) => Results.Ok(LockoutView(settings)));

        // Takes any of the settings by name; the others stay as they are.
        group.MapPut("/lockout", async (HttpContext ctx, Dictionary<string, JsonElement>? request, IPanelSettings settings) =>
        {
            var values = new Dictionary<LockoutSetting, object>();
            var reset = false;
            foreach (var (name, json) in request ?? [])
            {
                if (name.Equals("useDefault", StringComparison.OrdinalIgnoreCase) && json.ValueKind == JsonValueKind.True)
                    reset = true;
                else if (LockoutSettings.Find(name) is not { } setting)
                    return Results.BadRequest(new { error = $"There is no lockout setting called \"{Shown(name)}\"." });
                else if (setting.Parse(json) is { } value)
                    values[setting] = value;
                else
                    return Results.BadRequest(new { error = $"{setting.Name} has no usable value." });
            }
            if (reset == values.Count > 0)
                return Results.BadRequest(new { error = "Either lockout settings or \"useDefault\": true is required." });

            var before = settings.Lockout;
            var wasSet = settings.LockoutIsSet;
            try
            {
                if (reset) await settings.ResetLockoutAsync();
                else await settings.SetLockoutAsync(values, Actor(ctx));
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var after = settings.Lockout;
            var changes = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var setting in LockoutSettings.All.Where(s => s.Format(before) != s.Format(after)))
            {
                changes[setting.Name] = Shown(setting, after);
                changes[$"previous{char.ToUpperInvariant(setting.Name[0])}{setting.Name[1..]}"] = Shown(setting, before);
            }
            if (changes.Count > 0 || wasSet != settings.LockoutIsSet)
            {
                Logger.Warning("The settings for failed sign-ins were changed: {Changes}.", string.Join(", ", changes.Select(c => $"{c.Key} {c.Value}")));
                changes["isDefault"] = !settings.LockoutIsSet;
                await AuditAsync(ctx, "Security.LockoutSettingsUpdated", changes);
            }
            return Results.Ok(LockoutView(settings));
        });

        // Users and groups that may not stay signed in, whatever the setting for everyone says.
        group.MapPut("/sessions/users/{username}", async (HttpContext ctx, string username, StaySignedInRequest? request,
            IStaySignedInRepository exceptions) =>
        {
            if (request?.Allowed is not bool allowed)
                return Results.BadRequest(new { error = "allowed is required." });

            var name = username.Trim();
            var id = await exceptions.SetUserDeniedAsync(name, !allowed);
            if (id is null) return Results.NotFound(new { error = "User not found." });

            await AuditAsync(ctx, "User.StaySignedInChanged", new { username = name, allowed }, id);
            return Results.Ok(new { id, username = name, allowed });
        });

        group.MapPut("/sessions/groups/{name}", async (HttpContext ctx, string name, StaySignedInRequest? request,
            IStaySignedInRepository exceptions) =>
        {
            if (request?.Allowed is not bool allowed)
                return Results.BadRequest(new { error = "allowed is required." });

            var groupName = name.Trim();
            var id = await exceptions.SetGroupDeniedAsync(groupName, !allowed);
            if (id is null) return Results.NotFound(new { error = "Group not found." });

            await AuditAsync(ctx, "Group.StaySignedInChanged", new { name = groupName, allowed });
            return Results.Ok(new { id, name = groupName, allowed });
        });

        return endpoints;
    }

    private static async System.Threading.Tasks.Task<object> SessionsViewAsync(IPanelSettings settings, IStaySignedInRepository exceptions) => new
    {
        lifetimeHours = settings.SessionLifetimeHours,
        defaultLifetimeHours = PanelSettings.DefaultSessionLifetimeHours,
        minLifetimeHours = PanelSettings.MinSessionLifetimeHours,
        maxLifetimeHours = PanelSettings.MaxSessionLifetimeHours,
        staySignedInAllowed = settings.StaySignedInAllowed,
        // Besides these bounds, 0 turns it off.
        idleTimeoutMinutes = settings.IdleTimeoutMinutes,
        minIdleTimeoutMinutes = PanelSettings.MinIdleTimeoutMinutes,
        maxIdleTimeoutMinutes = PanelSettings.MaxIdleTimeoutMinutes,
        deniedUsers = (await exceptions.ListDeniedUsersAsync()).Select(u => new { id = u.Id, username = u.Name }),
        deniedGroups = (await exceptions.ListDeniedGroupsAsync()).Select(g => new { id = g.Id, name = g.Name })
    };

    private static object AuditView(IPanelSettings settings) => new
    {
        retentionDays = settings.AuditRetentionDays,
        defaultRetentionDays = PanelSettings.DefaultAuditRetentionDays,
        minRetentionDays = PanelSettings.MinAuditRetentionDays,
        maxRetentionDays = PanelSettings.MaxAuditRetentionDays
    };

    private static object PasswordsView(IPanelSettings settings) => new
    {
        minLength = settings.PasswordMinLength,
        isDefault = !settings.PasswordMinLengthIsSet,
        defaultMinLength = settings.DefaultPasswordMinLength,
        lowestMinLength = PanelSettings.LowestPasswordMinLength,
        highestMinLength = PanelSettings.HighestPasswordMinLength,
        // Below this the panel warns.
        shortMinLength = PanelSettings.ShortPasswordMinLength
    };

    private static async System.Threading.Tasks.Task<object> TwoFactorViewAsync(HttpContext ctx, IPanelSettings settings, IAccountRepository accounts) => new
    {
        requiredForAdmins = settings.TwoFactorRequiredForAdmins,
        // Whether whoever asks may require it.
        ownIsOn = await HasTwoFactorAsync(ctx, accounts)
    };

    private static async System.Threading.Tasks.Task<bool> HasTwoFactorAsync(HttpContext ctx, IAccountRepository accounts) =>
        Actor(ctx) is { } actor && await accounts.GetSessionStateAsync(actor) is { TwoFactorId: not null };

    private static Dictionary<string, object> LockoutView(IPanelSettings settings)
    {
        var view = LockoutSettings.All.ToDictionary(s => s.Name, s => Shown(s, settings.Lockout));
        view["isDefault"] = !settings.LockoutIsSet;
        view["defaults"] = LockoutSettings.All.ToDictionary(s => s.Name, s => Shown(s, settings.DefaultLockout));
        view["bounds"] = LockoutSettings.All.Where(s => s.IsNumber).ToDictionary(s => s.Name, s => new { min = s.Min, max = s.Max });
        return view;
    }

    /// <summary>The value as JSON has it: numbers and true or false as they are, the mode as a word.</summary>
    private static object Shown(LockoutSetting setting, LockoutConfig config) =>
        setting.Get(config) is LockoutMode ? setting.Format(config) : setting.Get(config);

    /// <summary>A name from a request, short enough to repeat in the answer.</summary>
    private static string Shown(string name) => name.Length <= 50 ? name : name[..50] + "…";

    private static Guid? Actor(HttpContext ctx) =>
        Guid.TryParse(ctx.User?.FindFirst("guid")?.Value, out var id) ? id : null;

    private static System.Threading.Tasks.Task AuditAsync(HttpContext ctx, string type, object metadata, Guid? userId = null) =>
        Logger.LogSecurityEventAsync(new SecurityEvent(
            type, userId, Actor(ctx), ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            ctx.Request.Headers["User-Agent"], true, metadata));

    public record AuditSettingsRequest(int? RetentionDays);
    public record SessionSettingsRequest(int? LifetimeHours, bool? StaySignedInAllowed, int? IdleTimeoutMinutes = null);
    public record PasswordSettingsRequest(int? MinLength, bool? UseDefault);
    public record StaySignedInRequest(bool? Allowed);
    public record TwoFactorSettingsRequest(bool? RequiredForAdmins);
}
