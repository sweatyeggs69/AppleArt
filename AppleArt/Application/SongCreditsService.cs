using System;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedArtworks.Application;

public class SongCreditsService(IAppleMusicClient appleMusicClient, CachedAppleLookup lookup)
{
    private static readonly AppleCacheTtl Ttl = new(TimeSpan.FromDays(90), TimeSpan.FromDays(7));

    public async Task<(AppleSongCreditsResult Result, AppleCacheState State)> LookupAsync(
        string artist, string title, string? album, int? durationMs, CancellationToken ct)
    {
        string key = $"song-credits|{CachedAppleLookup.Normalize(artist)}|{CachedAppleLookup.Normalize(title)}|{CachedAppleLookup.Normalize(album)}|{durationMs}";
        var (status, credits, state) = await lookup.GetAsync(key, Ttl, async () =>
        {
            AppleSongCreditsResult result = await FetchAsync(artist, title, album, durationMs, ct);
            return (result.Status, result.Credits);
        }, ct);
        return (new AppleSongCreditsResult(status, credits), state);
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
}
