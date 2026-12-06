using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Addressing;

namespace HedgehogPanel.Application.Services;

public enum LocalIdTargetKind
{
    Server,
    Service
}

/// <summary>
/// A server or service an address points to. The addresses are the full ones in the list the
/// match was found in; the numeric one is null when a number is missing there.
/// </summary>
public sealed record LocalIdMatch(
    LocalIdTargetKind Kind,
    Guid Guid,
    Guid? ServerGuid,
    string Name,
    string? Address,
    string DnsAddress);

/// <summary>The matches of an address, or why it is not one.</summary>
public sealed record LocalIdResolution(string? Error, IReadOnlyList<LocalIdMatch> Matches)
{
    public bool IsValid => Error is null;
}

public interface ILocalIdResolver
{
    /// <summary>
    /// What the address may point to, among what the user may see. An address with two parts
    /// has two readings and both are looked up, so there may be several matches.
    /// </summary>
    Task<LocalIdResolution> ResolveAsync(string? input, Guid userGuid, bool isAdmin);
}

/// <summary>
/// Turns short addresses into servers and services. Short addresses are only for people to read
/// and type: actions take GUIDs, which a client gets from here.
/// <para>
/// An address may look in another user's list (<c>alice.5</c>), but only at what that user owns
/// (not their aliases, which are their own business), and only finds what the signed-in user may
/// see themselves. Something that does not exist and something they may not see look the same.
/// </para>
/// </summary>
public sealed class LocalIdResolver : ILocalIdResolver
{
    private readonly ILocalIdRegistry _registry;
    private readonly ILocalIdRepository _repository;

    public LocalIdResolver(ILocalIdRegistry registry, ILocalIdRepository repository)
    {
        _registry = registry;
        _repository = repository;
    }

    public async Task<LocalIdResolution> ResolveAsync(string? input, Guid userGuid, bool isAdmin)
    {
        if (!LocalAddress.TryParse(input, out var candidates, out var error))
            return new LocalIdResolution(error, Array.Empty<LocalIdMatch>());

        var matches = new List<LocalIdMatch>();
        var seen = new HashSet<(LocalIdTargetKind, Guid)>();
        foreach (var candidate in candidates)
        {
            var match = await ResolveOneAsync(candidate, userGuid, isAdmin);
            if (match != null && seen.Add((match.Kind, match.Guid))) matches.Add(match);
        }

        return new LocalIdResolution(null, matches);
    }

    private async Task<LocalIdMatch?> ResolveOneAsync(LocalIdReference reference, Guid userGuid, bool isAdmin)
    {
        var scope = reference.User is { } userPart
            ? await _registry.FindUserAsync(userPart)
            : await _registry.GetUserAsync(userGuid);
        if (scope is null) return null;

        var own = scope.UserGuid == userGuid;

        var server = await _registry.FindServerAsync(scope.UserGuid, reference.Server);
        if (server is null || (!own && server.IsAlias)) return null;

        if (reference.Service is not { } servicePart)
        {
            var visibleServer = await _repository.GetVisibleServerAsync(userGuid, isAdmin, server.ServerGuid);
            if (visibleServer is null) return null;

            return new LocalIdMatch(LocalIdTargetKind.Server, visibleServer.Guid, null, visibleServer.Name,
                LocalAddress.FormatNumbers(scope.LocalId, server.LocalId, false, null),
                LocalAddress.FormatLabels(scope.LocalDn, server.LocalDn, null));
        }

        var service = await _registry.FindServiceAsync(scope.UserGuid, server.ServerGuid, servicePart);
        if (service is null || (!own && service.IsAlias)) return null;

        var visibleService = await _repository.GetVisibleServiceAsync(userGuid, isAdmin, service.ServiceGuid);
        if (visibleService is null) return null;

        return new LocalIdMatch(LocalIdTargetKind.Service, visibleService.Guid, visibleService.ServerGuid, visibleService.Name,
            LocalAddress.FormatNumbers(scope.LocalId, server.LocalId, true, service.LocalId),
            LocalAddress.FormatLabels(scope.LocalDn, server.LocalDn, service.LocalDn));
    }
}
