using System;
using System.Threading;
using System.Threading.Tasks;
using AnimatedArtworks.Infrastructure;
using Microsoft.Extensions.Caching.Memory;

namespace AnimatedArtworks.Application;

public class SongCreditsService(
    IAppleMusicClient appleMusicClient,
    IMemoryCache cache,
    KeyedLocker locker)
{
    private static readonly TimeSpan FoundTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan NoMatchTtl = TimeSpan.FromDays(1);

    public async Task<(AppleSongCreditsResult Result, bool IsCached)> LookupAsync(
        string artist, string title, string? album, int? durationMs, CancellationToken ct)
    {
        string key = $"song-credits|{CacheKeyNormalizer.Normalize(artist)}|{CacheKeyNormalizer.Normalize(title)}|{CacheKeyNormalizer.Normalize(album)}";
        if (cache.TryGetValue(key, out AppleSongCreditsResult cached))
        {
            return (cached, true);
        }

        IDisposable keyLock = await locker.LockAsync(key, ct);
        try
        {
            if (cache.TryGetValue(key, out cached))
            {
                return (cached, true);
            }

            AppleSongCreditsResult result = await FetchAsync(artist, title, album, durationMs, ct);
            switch (result.Status)
            {
                case StaticArtworkLookupStatus.Found:
                    cache.Set(key, result, Entry(FoundTtl));
                    break;
                case StaticArtworkLookupStatus.NoMatch:
                    cache.Set(key, result, Entry(NoMatchTtl));
                    break;
            }
            return (result, false);
        }
        finally
        {
            keyLock.Dispose();
        }
    }

    private async Task<AppleSongCreditsResult> FetchAsync(string artist, string title, string? album, int? durationMs, CancellationToken ct)
    {
        AppleSongMatchResult match = await appleMusicClient.SearchSongAsync(artist, title, album, durationMs, ct);
        if (match.Status != StaticArtworkLookupStatus.Found || match.Song is not { } song)
        {
            return new(match.Status);
        }

        var (status, sections) = await appleMusicClient.LookupSongCreditsAsync(song.Id, ct);
        if (status == StaticArtworkLookupStatus.NoMatch && !string.IsNullOrWhiteSpace(song.Composer))
        {
            return new(StaticArtworkLookupStatus.Found, new AppleSongCredits(song.Id, song.Title, song.Artist, song.Album, song.Composer, []));
        }

        return status == StaticArtworkLookupStatus.Found
            ? new(status, new AppleSongCredits(song.Id, song.Title, song.Artist, song.Album, song.Composer, sections))
            : new(status);
    }

    private static MemoryCacheEntryOptions Entry(TimeSpan ttl) => new() { AbsoluteExpirationRelativeToNow = ttl, Size = 1 };
}
