using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedArtworks.Application;

public class AlbumDetailsService(IAppleMusicClient appleMusicClient, CachedAppleLookup lookup)
{
    private static readonly AppleCacheTtl Ttl = new(System.TimeSpan.FromDays(30), System.TimeSpan.FromDays(1));

    private static string Key(string id, string storefront) => $"album-details|{storefront}|{id}";

    private static bool MissingColors(AppleAlbumDetails details) => details.Colors == null;

    // Cached albums are answered without Apple; the rest share one catalog request and one lookup permit.
    public async Task<(StaticArtworkLookupStatus Status, IReadOnlyDictionary<string, AppleAlbumDetailsResult> Albums, AppleCacheState State)> LookupBatchAsync(
        IReadOnlyList<string> ids, string storefront, CancellationToken ct)
    {
        Dictionary<string, AppleAlbumDetailsResult> albums = [];
        Dictionary<string, AppleAlbumDetailsResult> stale = [];
        List<string> missing = [];
        foreach (string id in ids.Distinct())
        {
            if (lookup.TryGet(Key(id, storefront), Ttl, out StaticArtworkLookupStatus status, out AppleAlbumDetails? details, out bool isStale, MissingColors))
            {
                (isStale ? stale : albums)[id] = new AppleAlbumDetailsResult(status, details);
                if (!isStale) continue;
            }
            missing.Add(id);
        }
        if (missing.Count == 0)
        {
            return (StaticArtworkLookupStatus.Found, albums, AppleCacheState.Hit);
        }

        var (fetchStatus, fetched) = await appleMusicClient.LookupAlbumDetailsBatchAsync(missing, storefront, ct);
        if (fetchStatus != StaticArtworkLookupStatus.Found)
        {
            if (missing.Any(id => !stale.ContainsKey(id)))
            {
                return (fetchStatus, albums, AppleCacheState.Miss);
            }
            foreach (var (id, result) in stale) albums[id] = result;
            return (StaticArtworkLookupStatus.Found, albums, AppleCacheState.Stale);
        }

        foreach (var (id, result) in fetched)
        {
            lookup.Record(Key(id, storefront), result.Status, result.Details);
            albums[id] = result;
        }
        return (StaticArtworkLookupStatus.Found, albums, AppleCacheState.Miss);
    }

    public async Task<(AppleAlbumDetailsResult Result, AppleCacheState State)> LookupAsync(string id, string storefront, CancellationToken ct)
    {
        var (status, details, state) = await lookup.GetAsync(Key(id, storefront), Ttl, async () =>
        {
            AppleAlbumDetailsResult result = await appleMusicClient.LookupAlbumDetailsAsync(id, storefront, ct);
            return (result.Status, result.Details);
        }, ct, MissingColors);
        return (new AppleAlbumDetailsResult(status, details), state);
    }
}
