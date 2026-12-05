using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Configuration;

namespace HedgehogPanel.Infrastructure.Persistence.Store;

// ToDo: Add statistics gathering for response times, cache hit/miss ratios, and memory usage to test the effectiveness of this in-memory store implementation and determine if it provides meaningful performance benefits.

public class InMemoryStore : IInMemoryStore
{
    private readonly ILoggerService _logger;
    private readonly HedgehogConfig _config;
    private readonly ConcurrentDictionary<string, CacheEntry> _entities = new();
    private readonly ConcurrentDictionary<string, CacheEntry> _relations = new();
    private readonly ConcurrentDictionary<string, Task> _inflightLoads = new();
    private long _writes;

    /// <param name="Order">When the entry was written, relative to the others, for evicting the oldest.</param>
    private record CacheEntry(object Data, DateTime? Expiry, long Order);

    public InMemoryStore(ILoggerService logger, HedgehogConfig config)
    {
        _logger = logger;
        _config = config;
    }

    private string GetKey<T>(Guid id) => $"{typeof(T).Name}:{id}";

    private DateTime? GetExpiry() 
    {
        if (_config.Cache.TtlMinutes <= 0) return null;
        return DateTime.UtcNow.AddMinutes(_config.Cache.TtlMinutes);
    }

    private bool IsExpired(CacheEntry entry)
    {
        return entry.Expiry.HasValue && entry.Expiry.Value < DateTime.UtcNow;
    }

    public T? Get<T>(Guid id) where T : class
    {
        var key = GetKey<T>(id);
        if (_entities.TryGetValue(key, out var entry))
        {
            if (IsExpired(entry))
            {
                _entities.TryRemove(key, out _);
                _logger.Debug("Entity {Key} expired and was removed.", key);
                return null;
            }
            return (T)entry.Data;
        }
        return null;
    }

    public void Set<T>(Guid id, T entity) where T : class
    {
        var key = GetKey<T>(id);
        MakeRoom(_entities, key);
        _entities[key] = NewEntry(entity);
        _logger.Debug("Stored entity {Type}:{Id} in memory store.", typeof(T).Name, id);
    }

    public void Remove<T>(Guid id) where T : class
    {
        _entities.TryRemove(GetKey<T>(id), out _);
        _logger.Debug("Removed entity {Type}:{Id} from memory store.", typeof(T).Name, id);
    }

    public IReadOnlyList<Guid> GetRelation(string key)
    {
        if (_relations.TryGetValue(key, out var entry))
        {
            if (IsExpired(entry))
            {
                _relations.TryRemove(key, out _);
                _logger.Debug("Relation {Key} expired and was removed.", key);
                return Array.Empty<Guid>();
            }
            return (IReadOnlyList<Guid>)entry.Data;
        }
        return Array.Empty<Guid>();
    }

    public void SetRelation(string key, IEnumerable<Guid> ids)
    {
        MakeRoom(_relations, key);
        _relations[key] = NewEntry(ids.ToList());
    }

    private CacheEntry NewEntry(object data) => new(data, GetExpiry(), Interlocked.Increment(ref _writes));

    /// <summary>
    /// Keeps each map within <see cref="CacheConfig.EntityLimit"/> (0 means no limit), so keys
    /// that requests can influence cannot grow memory without bound. Expired entries go first,
    /// then the oldest tenth, so eviction does not run on every write once the store is full.
    /// </summary>
    private void MakeRoom(ConcurrentDictionary<string, CacheEntry> map, string incomingKey)
    {
        var limit = _config.Cache.EntityLimit;
        if (limit <= 0 || map.Count < limit || map.ContainsKey(incomingKey)) return;

        foreach (var expired in map.Where(e => IsExpired(e.Value)).Select(e => e.Key).ToList())
        {
            map.TryRemove(expired, out _);
        }

        if (map.Count < limit) return;

        var excess = map.Count - limit + Math.Max(1, limit / 10);
        foreach (var oldest in map.OrderBy(e => e.Value.Order).Take(excess).Select(e => e.Key).ToList())
        {
            map.TryRemove(oldest, out _);
        }

        _logger.Debug("Memory store reached its limit of {Limit} entries; evicted the {Count} oldest.", limit, excess);
    }

    public void RemoveRelation(string key)
    {
        _relations.TryRemove(key, out _);
    }

    public async Task<T> GetOrLoadAsync<T>(Guid id, Func<Guid, Task<T>> loader) where T : class
    {
        var key = GetKey<T>(id);

        var cached = Get<T>(id);
        if (cached != null)
        {
            return cached;
        }

        var tcs = new TaskCompletionSource<T>();
        if (_inflightLoads.TryAdd(key, tcs.Task))
        {
            try
            {
                var loaded = await loader(id);
                Set(id, loaded);
                tcs.SetResult(loaded);
                return loaded;
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
                throw;
            }
            finally
            {
                _inflightLoads.TryRemove(key, out _);
            }
        }
        else
        {
            if (_inflightLoads.TryGetValue(key, out var task))
            {
                return await (Task<T>)task;
            }

            var cachedAfter = Get<T>(id);
            if (cachedAfter != null)
            {
                return cachedAfter;
            }
            
            // Should not happen with proper sync, but for safety:
            return await loader(id);
        }
    }
}
