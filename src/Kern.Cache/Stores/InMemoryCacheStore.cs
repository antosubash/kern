using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Caching.Distributed;

namespace Kern.Cache.Stores;

public sealed class InMemoryCacheStore : IKernCacheStore
{
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly KernCacheOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string? _prefix;

    public InMemoryCacheStore(KernCacheOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _options = options;
        _timeProvider = timeProvider;
        _prefix = string.IsNullOrEmpty(options.KeyPrefix) ? null : $"{options.KeyPrefix}:";
    }

    public string DriverName => "memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public byte[]? Get(string key)
    {
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("get");

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
        while (_entries.TryGetValue(fullKey, out CacheEntry? entry))
        {
            if (IsExpired(entry, now))
            {
                _entries.TryRemove(new KeyValuePair<string, CacheEntry>(fullKey, entry));
                KernCacheValidator.CompleteCacheActivity(activity, "get", "miss");
                return null;
            }

            if (entry.SlidingExpirationMs is { } slidingMs)
            {
                CacheEntry renewed = Slide(entry, now, slidingMs);
                if (!_entries.TryUpdate(fullKey, renewed, entry))
                {
                    continue;
                }

                KernCacheValidator.CompleteCacheActivity(activity, "get", "hit");
                return (byte[])renewed.Value.Clone();
            }

            KernCacheValidator.CompleteCacheActivity(activity, "get", "hit");
            return (byte[])entry.Value.Clone();
        }

        KernCacheValidator.CompleteCacheActivity(activity, "get", "miss");
        return null;
    }

    public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Get(key));
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        KernCacheValidator.ValidatePayloadSize(value, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("set");

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
        (DateTimeOffset? expiresAt, long? slidingMs, DateTimeOffset? absoluteExpiration) =
            KernCacheValidator.ComputeExpiration(options, now, _options);

        CacheEntry entry = new((byte[])value.Clone(), expiresAt, slidingMs, absoluteExpiration);
        _entries[fullKey] = entry;

        KernCacheValidator.CompleteCacheActivity(activity, "set", "ok");
    }

    public Task SetAsync(
        string key,
        byte[] value,
        DistributedCacheEntryOptions options,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Set(key, value, options);
        return Task.CompletedTask;
    }

    public void Refresh(string key)
    {
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("refresh");

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
        while (_entries.TryGetValue(fullKey, out CacheEntry? entry))
        {
            if (IsExpired(entry, now))
            {
                _entries.TryRemove(new KeyValuePair<string, CacheEntry>(fullKey, entry));
                KernCacheValidator.CompleteCacheActivity(activity, "refresh", "miss");
                return;
            }

            if (entry.SlidingExpirationMs is not { } slidingMs)
            {
                KernCacheValidator.CompleteCacheActivity(activity, "refresh", "miss");
                return;
            }

            CacheEntry renewed = Slide(entry, now, slidingMs);
            if (_entries.TryUpdate(fullKey, renewed, entry))
            {
                KernCacheValidator.CompleteCacheActivity(activity, "refresh", "hit");
                return;
            }
        }

        KernCacheValidator.CompleteCacheActivity(activity, "refresh", "miss");
    }

    public Task RefreshAsync(string key, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Refresh(key);
        return Task.CompletedTask;
    }

    public void Remove(string key)
    {
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("remove");

        bool removed = _entries.TryRemove(fullKey, out _);
        KernCacheValidator.CompleteCacheActivity(activity, "remove", removed ? "hit" : "miss");
    }

    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Remove(key);
        return Task.CompletedTask;
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Activity? activity = KernCacheValidator.StartCacheActivity("prune");

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
        int removed = 0;

        foreach (KeyValuePair<string, CacheEntry> pair in _entries)
        {
            if (!MatchesPrefix(pair.Key))
            {
                continue;
            }

            if (IsExpired(pair.Value, now) && _entries.TryRemove(pair))
            {
                removed++;
            }
        }

        KernCacheValidator.CompleteCacheActivity(activity, "prune", "ok");
        return Task.FromResult(removed);
    }

    public Task<int> ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Activity? activity = KernCacheValidator.StartCacheActivity("clear");

        int removed = 0;

        foreach (KeyValuePair<string, CacheEntry> pair in _entries)
        {
            if (!MatchesPrefix(pair.Key))
            {
                continue;
            }

            if (_entries.TryRemove(pair))
            {
                removed++;
            }
        }

        KernCacheValidator.CompleteCacheActivity(activity, "clear", "ok");
        return Task.FromResult(removed);
    }

    public Task<long> CountActiveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Activity? activity = KernCacheValidator.StartCacheActivity("count");

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
        long count = 0;

        foreach (KeyValuePair<string, CacheEntry> pair in _entries)
        {
            if (MatchesPrefix(pair.Key) && !IsExpired(pair.Value, now))
            {
                count++;
            }
        }

        KernCacheValidator.CompleteCacheActivity(activity, "count", "ok");
        return Task.FromResult(count);
    }

    private bool MatchesPrefix(string fullKey) =>
        _prefix is null || fullKey.StartsWith(_prefix, StringComparison.Ordinal);

    private static bool IsExpired(CacheEntry entry, DateTimeOffset now) =>
        entry.ExpiresAt is { } expiresAt && expiresAt <= now;

    private static CacheEntry Slide(CacheEntry entry, DateTimeOffset now, long slidingMs)
    {
        DateTimeOffset slidingExpires = now.AddMilliseconds(slidingMs);
        DateTimeOffset nextExpires = entry.AbsoluteExpiration is { } absolute && absolute < slidingExpires
            ? absolute
            : slidingExpires;

        return entry with { ExpiresAt = nextExpires };
    }

    private sealed record CacheEntry(
        byte[] Value,
        DateTimeOffset? ExpiresAt,
        long? SlidingExpirationMs,
        DateTimeOffset? AbsoluteExpiration);
}
