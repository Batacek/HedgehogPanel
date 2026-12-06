using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Domain.Addressing;
using HedgehogPanel.Infrastructure.Configuration;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The numbers and labels for short addresses, read from the database or, with
/// <see cref="LocalIdConfig.KeepInMemory"/>, from a copy in memory. Changes go to the database
/// and drop the copy, which is read again when next needed.
/// </summary>
public interface ILocalIdRegistry
{
    Task<UserLocalId?> GetUserAsync(Guid userGuid);
    Task<UserLocalId?> FindUserAsync(AddressPart part);
    Task<IReadOnlyList<ServerLocalId>> ListServersAsync(Guid userGuid);
    Task<ServerLocalId?> FindServerAsync(Guid userGuid, AddressPart part);
    Task<IReadOnlyList<ServiceLocalId>> ListServicesAsync(Guid userGuid, Guid serverGuid);
    Task<ServiceLocalId?> FindServiceAsync(Guid userGuid, Guid serverGuid, AddressPart part);

    /// <summary>Brings the user's own entries up to date with what they own.</summary>
    Task EnsureAsync(Guid userGuid);

    /// <summary>Brings every user's entries up to date, for data from before short addresses.</summary>
    Task EnsureAllAsync();

    /// <summary>
    /// Sets the number and/or label of a server in the user's own list (null keeps it, or picks
    /// one for a new entry), making an alias when they have no entry for it yet. Null when the
    /// user may not see the server, or it does not exist. Throws
    /// <see cref="HedgehogPanel.Domain.Exceptions.DuplicateEntityException"/> when the number or
    /// label is taken in their list.
    /// </summary>
    Task<ServerLocalId?> SetServerAsync(Guid userGuid, bool isAdmin, Guid serverGuid, byte? localId, string? localDn);

    /// <summary>As <see cref="SetServerAsync"/>, for a service on a server the user may see.</summary>
    Task<ServiceLocalId?> SetServiceAsync(Guid userGuid, bool isAdmin, Guid serviceGuid, byte? localId, string? localDn);

    Task<AliasRemoval> RemoveServerAliasAsync(Guid userGuid, Guid serverGuid);
    Task<AliasRemoval> RemoveServiceAliasAsync(Guid userGuid, Guid serviceGuid);

    /// <summary>Drops the copy in memory, after a change made around the registry (e.g. a deleted server).</summary>
    void Invalidate();
}

public sealed class LocalIdRegistry : ILocalIdRegistry, IDisposable
{
    private readonly ILocalIdRepository _repository;
    private readonly LocalIdConfig _config;
    private readonly TimeProvider _time;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private Snapshot? _snapshot;
    private long _version;

    public LocalIdRegistry(ILocalIdRepository repository, HedgehogConfig config, TimeProvider time)
    {
        _repository = repository;
        _config = config.LocalIds;
        _time = time;
    }

    public async Task<UserLocalId?> GetUserAsync(Guid userGuid)
    {
        if (!_config.KeepInMemory) return await _repository.GetUserAsync(userGuid);
        return (await SnapshotAsync()).UsersByGuid.GetValueOrDefault(userGuid);
    }

    public async Task<UserLocalId?> FindUserAsync(AddressPart part)
    {
        if (!_config.KeepInMemory) return await _repository.FindUserAsync(part);
        var snapshot = await SnapshotAsync();
        return part.Number is { } number
            ? snapshot.UsersById.GetValueOrDefault(number)
            : snapshot.UsersByDn.GetValueOrDefault(part.Label!);
    }

    public async Task<IReadOnlyList<ServerLocalId>> ListServersAsync(Guid userGuid)
    {
        if (!_config.KeepInMemory) return await _repository.ListServersAsync(userGuid);
        return (await SnapshotAsync()).ServersByUser.GetValueOrDefault(userGuid) ?? (IReadOnlyList<ServerLocalId>)Array.Empty<ServerLocalId>();
    }

    public async Task<ServerLocalId?> FindServerAsync(Guid userGuid, AddressPart part)
    {
        if (!_config.KeepInMemory) return await _repository.FindServerAsync(userGuid, part);
        var servers = (await SnapshotAsync()).ServersByUser.GetValueOrDefault(userGuid);
        return servers?.FirstOrDefault(s => Matches(s.LocalId, s.LocalDn, part));
    }

    public async Task<IReadOnlyList<ServiceLocalId>> ListServicesAsync(Guid userGuid, Guid serverGuid)
    {
        if (!_config.KeepInMemory) return await _repository.ListServicesAsync(userGuid, serverGuid);
        return (await SnapshotAsync()).ServicesByServer.GetValueOrDefault((userGuid, serverGuid))
               ?? (IReadOnlyList<ServiceLocalId>)Array.Empty<ServiceLocalId>();
    }

    public async Task<ServiceLocalId?> FindServiceAsync(Guid userGuid, Guid serverGuid, AddressPart part)
    {
        if (!_config.KeepInMemory) return await _repository.FindServiceAsync(userGuid, serverGuid, part);
        var services = (await SnapshotAsync()).ServicesByServer.GetValueOrDefault((userGuid, serverGuid));
        return services?.FirstOrDefault(s => Matches(s.LocalId, s.LocalDn, part));
    }

    public async Task EnsureAsync(Guid userGuid)
    {
        if (await _repository.EnsureAsync(userGuid)) Invalidate();
    }

    public async Task EnsureAllAsync()
    {
        var changed = false;
        foreach (var userGuid in await _repository.ListUserGuidsAsync())
        {
            changed |= await _repository.EnsureAsync(userGuid);
        }
        if (changed) Invalidate();
    }

    public async Task<ServerLocalId?> SetServerAsync(Guid userGuid, bool isAdmin, Guid serverGuid, byte? localId, string? localDn)
    {
        if (await _repository.GetVisibleServerAsync(userGuid, isAdmin, serverGuid) is null) return null;
        return await ChangeAsync(() => _repository.SetServerAsync(userGuid, serverGuid, localId, localDn));
    }

    public async Task<ServiceLocalId?> SetServiceAsync(Guid userGuid, bool isAdmin, Guid serviceGuid, byte? localId, string? localDn)
    {
        if (await _repository.GetVisibleServiceAsync(userGuid, isAdmin, serviceGuid) is null) return null;
        return await ChangeAsync(() => _repository.SetServiceAsync(userGuid, serviceGuid, localId, localDn));
    }

    public Task<AliasRemoval> RemoveServerAliasAsync(Guid userGuid, Guid serverGuid) =>
        ChangeAsync(() => _repository.RemoveServerAliasAsync(userGuid, serverGuid));

    public Task<AliasRemoval> RemoveServiceAliasAsync(Guid userGuid, Guid serviceGuid) =>
        ChangeAsync(() => _repository.RemoveServiceAliasAsync(userGuid, serviceGuid));

    public void Invalidate()
    {
        lock (_gate)
        {
            _version++;
            _snapshot = null;
        }
    }

    public void Dispose() => _loading.Dispose();

    private async Task<T> ChangeAsync<T>(Func<Task<T>> change)
    {
        try
        {
            return await change();
        }
        finally
        {
            // Also after a failure: a change that failed late may still have been stored.
            Invalidate();
        }
    }

    private static bool Matches(byte? localId, string localDn, AddressPart part) =>
        part.Number is { } number ? localId == number : string.Equals(localDn, part.Label, StringComparison.Ordinal);

    private async Task<Snapshot> SnapshotAsync()
    {
        var current = Current();
        if (current != null) return current;

        await _loading.WaitAsync();
        try
        {
            current = Current();
            if (current != null) return current;

            long version;
            lock (_gate) version = _version;

            var loaded = new Snapshot(await _repository.LoadAllAsync(), _time.GetUtcNow());

            lock (_gate)
            {
                // A change stored while this was loading may be missing from it; use it for this
                // lookup only and read again next time.
                if (_version == version) _snapshot = loaded;
            }
            return loaded;
        }
        finally
        {
            _loading.Release();
        }
    }

    private Snapshot? Current()
    {
        lock (_gate)
        {
            if (_snapshot != null && _time.GetUtcNow() - _snapshot.LoadedAt >= TimeSpan.FromSeconds(Math.Max(0, _config.RefreshSeconds)))
                _snapshot = null;
            return _snapshot;
        }
    }

    private sealed class Snapshot
    {
        public DateTimeOffset LoadedAt { get; }
        public Dictionary<Guid, UserLocalId> UsersByGuid { get; }
        public Dictionary<byte, UserLocalId> UsersById { get; }
        public Dictionary<string, UserLocalId> UsersByDn { get; }
        public Dictionary<Guid, IReadOnlyList<ServerLocalId>> ServersByUser { get; }
        public Dictionary<(Guid User, Guid Server), IReadOnlyList<ServiceLocalId>> ServicesByServer { get; }

        public Snapshot(LocalIdEntries entries, DateTimeOffset loadedAt)
        {
            LoadedAt = loadedAt;
            UsersByGuid = entries.Users.ToDictionary(u => u.UserGuid);
            UsersById = entries.Users.Where(u => u.LocalId.HasValue).ToDictionary(u => u.LocalId!.Value);
            UsersByDn = entries.Users.ToDictionary(u => u.LocalDn, StringComparer.Ordinal);
            ServersByUser = entries.Servers.GroupBy(s => s.UserGuid)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<ServerLocalId>)g.ToList());
            ServicesByServer = entries.Services.GroupBy(s => (s.UserGuid, s.ServerGuid))
                .ToDictionary(g => g.Key, g => (IReadOnlyList<ServiceLocalId>)g.ToList());
        }
    }
}
