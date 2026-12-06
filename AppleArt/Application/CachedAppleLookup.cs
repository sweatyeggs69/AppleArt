using System;
using System.Threading;
using System.Threading.Tasks;
using AnimatedArtworks.Infrastructure;
using Microsoft.Extensions.Logging;

namespace AnimatedArtworks.Application;

public enum AppleCacheState
{
    Hit,
    Stale,
    Miss
}

public sealed record AppleCacheTtl(TimeSpan Found, TimeSpan NoMatch);

// Fresh rows answer without Apple; stale rows are refetched and served again when Apple fails or rate limits.
public sealed class CachedAppleLookup(AppleResponseCache cache, KeyedLocker locker, ILogger<CachedAppleLookup> logger)
{
    public async Task<(StaticArtworkLookupStatus Status, T? Value, AppleCacheState State)> GetAsync<T>(
        string key, AppleCacheTtl ttl, Func<Task<(StaticArtworkLookupStatus Status, T? Value)>> fetch, CancellationToken ct,
        Func<T, bool>? isOutdated = null) where T : class
    {
        if (TryGet(key, ttl, out StaticArtworkLookupStatus status, out T? value, out bool stale, isOutdated) && !stale)
        {
            return (status, value, AppleCacheState.Hit);
        }

        IDisposable keyLock = await locker.LockAsync("apple|" + key, ct);
        try
        {
            bool hasCached = TryGet(key, ttl, out status, out value, out bool isStale, isOutdated);
            if (hasCached && !isStale)
            {
                return (status, value, AppleCacheState.Hit);
            }

            var fetched = await fetch();
            Record(key, fetched.Status, fetched.Value);
            if (fetched.Status is StaticArtworkLookupStatus.Found or StaticArtworkLookupStatus.NoMatch)
            {
                return (fetched.Status, fetched.Value, AppleCacheState.Miss);
            }
            return hasCached ? (status, value, AppleCacheState.Stale) : (fetched.Status, null, AppleCacheState.Miss);
        }
        finally
        {
            keyLock.Dispose();
        }
    }

    // isOutdated marks a saved value from before a field existed as stale, so it is fetched again but still served if Apple fails.
    public bool TryGet<T>(string key, AppleCacheTtl ttl, out StaticArtworkLookupStatus status, out T? value, out bool isStale,
        Func<T, bool>? isOutdated = null) where T : class
    {
        bool found = cache.TryGet(key, ttl.Found, ttl.NoMatch, out status, out value, out isStale);
        isStale |= value is not null && isOutdated?.Invoke(value) == true;
        return found;
    }

    public void Record<T>(string key, StaticArtworkLookupStatus status, T? value) where T : class
    {
        logger.LogInformation("Apple lookup {Key}: {Status}", key, status);
        cache.Save(key, status, value);
    }

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? "";
}
