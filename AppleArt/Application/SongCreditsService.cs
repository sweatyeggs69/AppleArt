using System.Threading;
using System.Threading.Tasks;

namespace AnimatedArtworks.Application;

public class SongCreditsService(IAppleMusicClient appleMusicClient)
{
    public Task<AppleSongCreditsResult> LookupAsync(
        string artist, string title, string? album, int? durationMs, CancellationToken ct)
        => FetchAsync(artist, title, album, durationMs, ct);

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
