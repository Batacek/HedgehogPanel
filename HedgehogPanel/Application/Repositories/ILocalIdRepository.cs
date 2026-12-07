using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Domain.Addressing;

namespace HedgehogPanel.Application.Repositories;

/// <summary>A user's number and label, the same for everyone.</summary>
public sealed record UserLocalId(Guid UserGuid, byte? LocalId, string LocalDn);

/// <summary>
/// A server's number and label in one user's list. <see cref="IsAlias"/> marks an entry for a
/// server the user does not own, which only that user's own addresses use.
/// </summary>
public sealed record ServerLocalId(Guid UserGuid, Guid ServerGuid, byte? LocalId, string LocalDn, bool IsAlias);

/// <summary>A service's number and label in one user's entry for its server.</summary>
public sealed record ServiceLocalId(Guid UserGuid, Guid ServerGuid, Guid ServiceGuid, byte? LocalId, string LocalDn, bool IsAlias);

/// <summary>Every entry, for keeping them in memory.</summary>
public sealed record LocalIdEntries(
    IReadOnlyList<UserLocalId> Users,
    IReadOnlyList<ServerLocalId> Servers,
    IReadOnlyList<ServiceLocalId> Services);

/// <summary>A server or service a user may see, with what is shown of it.</summary>
public sealed record VisibleTarget(Guid Guid, string Name, Guid? ServerGuid);

public enum AliasRemoval
{
    Removed,
    NotFound,

    /// <summary>The entry is the owner's; it is kept as long as they own the server or service.</summary>
    NotAnAlias
}

/// <summary>
/// Stores the numbers and labels for short addresses. Numbers are given out in turn within each
/// list (after the one given last, wrapping round), so a freed number is not handed out again
/// straight away.
/// </summary>
public interface ILocalIdRepository
{
    Task<LocalIdEntries> LoadAllAsync();

    Task<UserLocalId?> GetUserAsync(Guid userGuid);
    Task<UserLocalId?> FindUserAsync(AddressPart part);

    Task<IReadOnlyList<ServerLocalId>> ListServersAsync(Guid userGuid);
    Task<ServerLocalId?> FindServerAsync(Guid userGuid, AddressPart part);

    Task<IReadOnlyList<ServiceLocalId>> ListServicesAsync(Guid userGuid, Guid serverGuid);
    Task<ServiceLocalId?> FindServiceAsync(Guid userGuid, Guid serverGuid, AddressPart part);

    /// <summary>
    /// Gives the user their own entry and entries for what they own: their servers, and the
    /// services they own or that run on their servers. Drops owner entries for what they no
    /// longer own. Returns whether anything changed.
    /// </summary>
    Task<bool> EnsureAsync(Guid userGuid);

    Task<IReadOnlyList<Guid>> ListUserGuidsAsync();

    /// <summary>
    /// Sets the number and/or label of a server in the user's list (null leaves it as it is, or
    /// picks one for a new entry). Makes an alias when the user has no entry for it. Throws
    /// <see cref="HedgehogPanel.Domain.Exceptions.DuplicateEntityException"/> when the number or
    /// label is taken in that list.
    /// </summary>
    Task<ServerLocalId> SetServerAsync(Guid userGuid, Guid serverGuid, byte? localId, string? localDn);

    /// <summary>As <see cref="SetServerAsync"/>, for a service; its server gets an alias first when needed.</summary>
    Task<ServiceLocalId> SetServiceAsync(Guid userGuid, Guid serviceGuid, byte? localId, string? localDn);

    Task<AliasRemoval> RemoveServerAliasAsync(Guid userGuid, Guid serverGuid);
    Task<AliasRemoval> RemoveServiceAliasAsync(Guid userGuid, Guid serviceGuid);

    /// <summary>
    /// The server, when the user may see it: they own it, or they are an administrator and it has
    /// no owner, as in the server list. Null both when it does not exist and when they may not
    /// see it, so the answer tells nothing about servers of others.
    /// </summary>
    Task<VisibleTarget?> GetVisibleServerAsync(Guid userGuid, bool isAdmin, Guid serverGuid);

    /// <summary>The service, when the user may see the server it runs on; null otherwise, as above.</summary>
    Task<VisibleTarget?> GetVisibleServiceAsync(Guid userGuid, bool isAdmin, Guid serviceGuid);
}
