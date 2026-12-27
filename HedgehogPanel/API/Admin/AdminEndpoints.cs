using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Infrastructure.Exceptions;
using HedgehogPanel.Domain.Entities;
using HedgehogPanel.Domain.Exceptions;
using HedgehogPanel.Extensions;
using Npgsql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HedgehogPanel.API.Admin;

public static class AdminEndpoints
{
    private static readonly ILoggerService Logger = HedgehogLogger.ForContext(typeof(AdminEndpoints));

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Logger.Information("Mapping Admin endpoints...");

        var group = endpoints.MapGroup("/api/admin").RequireAuthorization(policy => policy.RequireRole("Admin"));

        // Users
        group.MapGet("/users", async (IAccountService accountService, IDbConnectionFactory dbFactory, ITwoFactorRepository twoFactor) =>
        {
            var users = await accountService.ListAccountsAsync(500, 0);
            
            // Fetch highest priority group for each user
            var userGroupsDict = new Dictionary<Guid, string?>();
            await using (var conn = (NpgsqlConnection)await dbFactory.CreateConnectionAsync())
            {
                await using var cmd = new NpgsqlCommand(@"
                    SELECT DISTINCT ON (ug.user_uuid) 
                        ug.user_uuid, 
                        g.name as group_name
                    FROM user_groups ug
                    JOIN groups g ON ug.group_uuid = g.uuid
                    ORDER BY ug.user_uuid, ug.priority DESC", conn);
                
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var userUuid = reader.GetGuid(0);
                    var groupName = reader.IsDBNull(1) ? null : reader.GetString(1);
                    userGroupsDict[userUuid] = groupName;
                }
            }
            
            var withTwoFactor = await twoFactor.ListUsersAsync();
            return Results.Ok(users.Select(u => new
            {
                guid = u.Guid,
                username = u.Username,
                email = u.Email,
                name = u.FullName,
                firstName = u.FirstName,
                middleName = u.MiddleName,
                lastName = u.LastName,
                isAdmin = u.IsInGroup("admin"),
                twoFactor = withTwoFactor.Contains(u.Guid),
                rowVersion = u.RowVersion,
                highestPriorityGroup = userGroupsDict.TryGetValue(u.Guid, out var grp) ? grp : null
            }));
        }).RequireAuthorization();

        group.MapPost("/users", async (HttpContext ctx, CreateUserRequest req, IAccountService accountService, IGroupService groupService, PasswordPolicy passwordPolicy) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrEmpty(req.Password))
                return Results.BadRequest(new { error = "Missing required fields." });
            
            // The same rules the account service enforces.
            var textProblem = EmailPolicy.Check(req.Email.Trim())
                              ?? TextPolicy.CheckPersonNames(TextPolicy.Normalize(req.FirstName), TextPolicy.Normalize(req.MiddleName), TextPolicy.Normalize(req.LastName));
            if (textProblem != null)
                return Results.BadRequest(new { error = textProblem });

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = ctx.Request.Headers["User-Agent"];
            var actorGuidClaim = ctx.User?.FindFirst("guid")?.Value;
            Guid? actorGuid = actorGuidClaim != null ? Guid.Parse(actorGuidClaim) : null;

            // The same rules the login form and the first-run setup apply.
            var usernameProblem = UsernamePolicy.Check(req.Username);
            if (usernameProblem != null)
                return Results.BadRequest(new { error = usernameProblem });

            // The same rules the account service enforces, checked here for a friendly 400.
            var passwordProblem = passwordPolicy.Check(req.Username, req.Password);
            if (passwordProblem != null)
                return Results.BadRequest(new { error = passwordProblem });

            // Looked up before anything is created. The name is matched exactly, as everywhere in the API.
            Group? memberOf = null;
            if (!string.IsNullOrWhiteSpace(req.Group))
            {
                memberOf = await groupService.GetGroupByNameAsync(req.Group.Trim());
                if (memberOf is null) return Results.BadRequest(new { error = "Group not found." });
            }

            try
            {
                var acc = await accountService.CreateAccountAsync(req.Username.Trim(), req.Email.Trim(), req.Password,
                    string.IsNullOrWhiteSpace(req.FirstName) ? null : req.FirstName?.Trim(),
                    string.IsNullOrWhiteSpace(req.MiddleName) ? null : req.MiddleName?.Trim(),
                    string.IsNullOrWhiteSpace(req.LastName) ? null : req.LastName?.Trim(),
                    memberOf);

                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.Created",
                    acc.Guid,
                    actorGuid,
                    ip,
                    userAgent,
                    true,
                    new { username = acc.Username, group = memberOf?.Name, performedBy = "admin" }
                ));

                return Results.Ok(new
                {
                    guid = acc.Guid,
                    username = acc.Username,
                    email = acc.Email,
                    name = acc.FullName,
                    isAdmin = acc.IsInGroup("admin")
                });
            }
            catch (DatabaseConstraintException ex)
            {
                Logger.Warning(ex, "Constraint violation creating user {Username}", req.Username);
                return Results.Conflict(new { error = "A user with the same username or email already exists." });
            }
            catch (EntityNotFoundException)
            {
                // Deleted since it was looked up. Without it the user would lack what the administrator chose, so there is no user.
                return Results.BadRequest(new { error = "Group not found." });
            }
            // Anything else goes to the global exception handler, which logs it and answers
            // with a generic message instead of the exception's own text.
        }).RequireAuthorization().RequireHttps();

        group.MapDelete("/users/{username}", async (HttpContext ctx, string username, IAccountService accountService, IDataProvider dataProvider) =>
        {
            if (string.IsNullOrWhiteSpace(username)) return Results.BadRequest(new { error = "Username required" });
            // First of all, so that what is checked is what gets deleted.
            username = username.Trim();
            if (DefaultAccounts.IsAdminUser(username))
                return Results.BadRequest(new { error = "Cannot delete built-in admin user." });
            
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = ctx.Request.Headers["User-Agent"];
            var actorGuidClaim = ctx.User?.FindFirst("guid")?.Value;
            Guid? actorGuid = actorGuidClaim != null ? Guid.Parse(actorGuidClaim) : null;

            // Find user first to get GUID
            var acc = await accountService.GetAccountByUsernameAsync(username);
            Guid? targetGuid = acc?.Guid;

            var ok = await accountService.DeleteAccountAsync(username);

            if (ok)
            {
                if (targetGuid.HasValue) dataProvider.InvalidateAccount(targetGuid.Value);
                await Logger.LogSecurityEventAsync(new SecurityEvent(
                    "User.Deleted",
                    targetGuid,
                    actorGuid,
                    ip,
                    userAgent,
                    true,
                    new { username, performedBy = "admin" }
                ));
            }

            return ok ? Results.Ok(new { success = true }) : Results.NotFound(new { error = "User not found." });
        }).RequireAuthorization();

        // For somebody who forgot the password, and for an account locked with a marker instead of a
        // hash. Whoever is signed in to the account is signed out.
        group.MapPut("/users/{username}/password", async (HttpContext ctx, string username, SetPasswordRequest? req, IAccountService accountService,
            PasswordPolicy passwordPolicy, PasswordChangeLimiter passwordChanges) =>
        {
            if (string.IsNullOrWhiteSpace(username)) return Results.BadRequest(new { error = "Username required" });

            var account = await accountService.GetAccountByUsernameAsync(username.Trim());
            if (account is null) return Results.NotFound(new { error = "User not found." });

            Guid? actorGuid = Guid.TryParse(ctx.User?.FindFirst("guid")?.Value, out var actor) ? actor : null;
            if (account.Guid == actorGuid)
            {
                // The account page asks for the current password, so a session left open is not enough.
                return Results.BadRequest(new { error = "Change your own password in your account settings." });
            }

            var problem = passwordPolicy.Check(account.Username, req?.NewPassword);
            if (problem != null) return Results.BadRequest(new { error = problem });

            if (!await accountService.SetPasswordAsync(account, req!.NewPassword!))
                return Results.NotFound(new { error = "User not found." });

            passwordChanges.Reset(account.Guid);
            Logger.Warning("An administrator set a new password for user {Username}; every session of the user ended.", account.Username);
            await Logger.LogSecurityEventAsync(new SecurityEvent(
                "User.PasswordSet",
                account.Guid,
                actorGuid,
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                ctx.Request.Headers["User-Agent"],
                true,
                new { username = account.Username, performedBy = "admin" }
            ));

            return Results.Ok(new { success = true });
        }).RequireAuthorization().RequireHttps();

        // For somebody who has lost the phone and the recovery codes. The password alone is enough
        // afterwards, so whoever is signed in to the account is signed out.
        group.MapDelete("/users/{username}/two-factor", async (HttpContext ctx, string username, IAccountService accountService, ITwoFactorRepository twoFactor) =>
        {
            if (string.IsNullOrWhiteSpace(username)) return Results.BadRequest(new { error = "Username required" });

            var account = await accountService.GetAccountByUsernameAsync(username.Trim());
            if (account is null) return Results.NotFound(new { error = "User not found." });

            Guid? actorGuid = Guid.TryParse(ctx.User?.FindFirst("guid")?.Value, out var actor) ? actor : null;
            if (account.Guid == actorGuid)
            {
                // The account page asks for the password and a code, so a session left open is not enough.
                return Results.BadRequest(new { error = "Turn off your own two-factor authentication in your account settings." });
            }

            if (!await twoFactor.ResetAsync(account.Guid, "two-factor authentication reset by an administrator"))
                return Results.NotFound(new { error = "This user has no two-factor authentication." });

            Logger.Warning("An administrator reset the two-factor authentication of user {Username}; every session of the user ended.", account.Username);
            await Logger.LogSecurityEventAsync(new SecurityEvent(
                "User.TwoFactor.Reset",
                account.Guid,
                actorGuid,
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                ctx.Request.Headers["User-Agent"],
                true,
                new { username = account.Username, performedBy = "admin" }
            ));

            return Results.Ok(new { success = true });
        }).RequireAuthorization();

        group.MapPost("/users/{username}/unlock", async (HttpContext ctx, string username, UnlockUserRequest? req, IAccountLockoutService lockoutService, ITwoFactorRepository twoFactor, HedgehogConfig config) =>
        {
            if (string.IsNullOrWhiteSpace(username)) return Results.BadRequest(new { error = "Username required" });
            // Without an address, everywhere. Lockouts count by the same key as the sign-in: with IPv6 networks grouped, the network.
            var client = req?.ClientIp is { } typed ? ClientNetwork.KeyOfTyped(typed, config.Security.RateLimit) : null;
            if (req?.ClientIp != null && client == null)
                return Results.BadRequest(new { error = "Client IP must be an IP address." });
            
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = ctx.Request.Headers["User-Agent"];
            var actorGuidClaim = ctx.User?.FindFirst("guid")?.Value;
            Guid? actorGuid = actorGuidClaim != null ? Guid.Parse(actorGuidClaim) : null;

            if (client != null) lockoutService.Unlock(username.Trim(), client);
            else lockoutService.UnlockEverywhere(username.Trim());
            await twoFactor.ForgetWrongCodesAsync(username.Trim());

            await Logger.LogSecurityEventAsync(new SecurityEvent(
                "User.Unlocked",
                null,
                actorGuid,
                ip,
                userAgent,
                true,
                new { username = username.Trim(), unlockedIp = client ?? "all", performedBy = "admin" }
            ));

            return Results.Ok(new { success = true });
        }).RequireAuthorization();

        // Servers
        group.MapGet("/servers", async (IServerService serverService) =>
        {
            var servers = await serverService.ListServersAsync(500, 0);
            var result = new List<object>();
            foreach (var s in servers)
            {
                var owner = await serverService.GetServerOwnerUsernameAsync(s.Guid);
                result.Add(new {
                    id = s.Guid,
                    name = s.Name,
                    description = s.Description,
                    createdAt = s.CreatedAt,
                    ownerUsername = owner ?? "Unknown"
                });
            }
            return Results.Ok(result);
        }).RequireAuthorization();

        group.MapPost("/servers", async (CreateServerRequest req, IAccountService accountService, IServerService serverService) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "Name is required." });
            var name = TextPolicy.Normalize(req.Name) ?? string.Empty;
            var description = TextPolicy.Normalize(req.Description);
            if (TextPolicy.CheckServer(name, description) is { } problem)
                return Results.BadRequest(new { error = problem });

            Guid? ownerUserGuid = null;
            if (!string.IsNullOrWhiteSpace(req.OwnerUsername))
            {
                var acc = await accountService.GetAccountByUsernameAsync(req.OwnerUsername.Trim());
                if (acc is null) return Results.BadRequest(new { error = "Owner username not found." });
                ownerUserGuid = acc.Guid;
            }
            // A failure goes to the global exception handler, which logs it and answers with a
            // generic message instead of the exception's own text.
            var server = await serverService.CreateServerAsync(name, "", 22, description);
            if (ownerUserGuid.HasValue)
            {
                await serverService.AssignServerToUserAsync(server.Guid, ownerUserGuid.Value);
            }
            return Results.Ok(server);
        }).RequireAuthorization();

        group.MapDelete("/servers/{id}", async (string id, IServerService serverService, IDataProvider dataProvider) =>
        {
            if (!Guid.TryParse(id, out var guid)) return Results.BadRequest(new { error = "Invalid server id." });
            var ok = await serverService.DeleteServerAsync(guid);
            if (ok) dataProvider.InvalidateServer(guid);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound(new { error = "Server not found." });
        }).RequireAuthorization();;

        // Groups
        group.MapGet("/groups", async (IGroupService groupService) =>
        {
            var groups = await groupService.ListGroupsAsync(500, 0);
            return Results.Ok(groups.Select(g => new
            {
                id = g.Guid,
                name = g.Name,
                description = g.Description
            }));
        }).RequireAuthorization();

        group.MapPost("/groups", async (CreateGroupRequest req, IGroupService groupService) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "Group name is required." });

            var name = TextPolicy.Normalize(req.Name) ?? string.Empty;
            var description = TextPolicy.Normalize(req.Description);
            if (TextPolicy.CheckGroup(name, description) is { } problem)
                return Results.BadRequest(new { error = problem });

            try
            {
                var created = await groupService.CreateGroupAsync(name, description);
                return Results.Ok(new { id = created.Guid, name = created.Name, description = created.Description });
            }
            // The service checks first; the database constraint catches two requests at once.
            catch (Exception ex) when (ex is DuplicateEntityException or DatabaseConstraintException)
            {
                return Results.Conflict(new { error = "A group with the same name already exists." });
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to create group {Name}", name);
                return Results.BadRequest(new { error = "Failed to create group." });
            }
        }).RequireAuthorization();

        group.MapDelete("/groups/{name}", async (string name, IGroupService groupService) =>
        {
            if (string.IsNullOrWhiteSpace(name)) return Results.BadRequest(new { error = "Group name required." });
            // First of all, so that what is checked is what gets deleted.
            name = name.Trim();
            if (DefaultAccounts.IsAdminGroup(name))
                return Results.BadRequest(new { error = "The 'admin' group cannot be deleted." });

            var ok = await groupService.DeleteGroupByNameAsync(name);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound(new { error = "Group not found." });
        }).RequireAuthorization();

        group.MapGet("/groups/{name}/members", async (string name, IGroupService groupService) =>
        {
            if (string.IsNullOrWhiteSpace(name)) return Results.BadRequest(new { error = "Group name required." });

            var members = await groupService.GetMembersByGroupNameAsync(name.Trim());
            if (members is null) return Results.NotFound(new { error = "Group not found." });

            return Results.Ok(members.Select(m => new
            {
                userId = m.UserGuid,
                username = m.Username,
                email = m.Email,
                priority = m.Priority
            }));
        }).RequireAuthorization();

        group.MapPost("/groups/{name}/members", async (string name, AddGroupMemberRequest req, IGroupService groupService) =>
        {
            if (string.IsNullOrWhiteSpace(name)) return Results.BadRequest(new { error = "Group name required." });
            if (req is null || string.IsNullOrWhiteSpace(req.Username))
                return Results.BadRequest(new { error = "Username is required." });

            var result = await groupService.AddMemberAsync(name.Trim(), req.Username.Trim(), req.Priority);
            return result switch
            {
                GroupMemberOperationResult.Success => Results.Ok(new { success = true }),
                GroupMemberOperationResult.GroupNotFound => Results.NotFound(new { error = "Group not found." }),
                GroupMemberOperationResult.UserNotFound => Results.NotFound(new { error = "User not found." }),
                GroupMemberOperationResult.InvalidPriority => Results.BadRequest(new { error = "Priority must be between 0 and 255." }),
                _ => Results.BadRequest(new { error = "Failed to add member." })
            };
        }).RequireAuthorization();

        group.MapDelete("/groups/{name}/members/{username}", async (string name, string username, IGroupService groupService) =>
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(username))
                return Results.BadRequest(new { error = "Group name and username are required." });

            var result = await groupService.RemoveMemberAsync(name.Trim(), username.Trim());
            return result switch
            {
                GroupMemberOperationResult.Success => Results.Ok(new { success = true }),
                GroupMemberOperationResult.GroupNotFound => Results.NotFound(new { error = "Group not found." }),
                GroupMemberOperationResult.UserNotFound => Results.NotFound(new { error = "User not found." }),
                _ => Results.BadRequest(new { error = "Failed to remove member." })
            };
        }).RequireAuthorization();

        Logger.Information("Admin endpoints mapped.");
        return endpoints;
    }

    public record CreateUserRequest(string Username, string Email, string Password, string? FirstName, string? MiddleName, string? LastName, string? Group = null);
    public record CreateServerRequest(string Name, string? Description, string? OwnerUsername);
    public record SetPasswordRequest(string? NewPassword);
    public record UnlockUserRequest(string? ClientIp);
    public record CreateGroupRequest(string Name, string? Description);
    public record AddGroupMemberRequest(string Username, int Priority);
}
