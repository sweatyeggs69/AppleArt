using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AnimatedArtworks.Infrastructure;

public interface IAppleMusicClient
{
    Task<AppleMusicWebSearchResult> GetAppleMusicUrlViaWebSearchAsync(string artist, string album, string? title = null,
        CancellationToken ct = default);
    
    Task<AppleMusicPageParseResult> ParseAppleMusicPageAsync(AppleMusicCatalogTarget target, CancellationToken ct);

    Task<StaticArtworkLookupResult> SearchStaticArtworkAsync(string artist, string album, CancellationToken ct);

    Task<StaticArtworkLookupResult> LookupStaticArtworkAsync(AppleMusicCatalogTarget target, CancellationToken ct);

    Task<StaticArtworkLookupResult> SearchArtistArtworkAsync(string artist, CancellationToken ct);

    Task<StaticArtworkLookupResult> SearchArtistCandidatesAsync(string term, CancellationToken ct);

    Task<StaticArtworkLookupResult> LookupArtistArtworkAsync(IReadOnlyList<string> artistIds, CancellationToken ct);

    Task<AppleAlbumDetailsResult> LookupAlbumDetailsAsync(string id, string storefront, CancellationToken ct);

    Task<(StaticArtworkLookupStatus Status, IReadOnlyDictionary<string, AppleAlbumDetailsResult> Albums)> LookupAlbumDetailsBatchAsync(
        IReadOnlyList<string> ids, string storefront, CancellationToken ct);

    Task<AppleSongMatchResult> SearchSongAsync(string artist, string title, string? album, int? durationMs, CancellationToken ct);

    Task<(StaticArtworkLookupStatus Status, IReadOnlyList<AppleCreditSection> Sections)> LookupSongCreditsAsync(string songId, CancellationToken ct);

    Task<AppleArtistDetailsResult> LookupArtistDetailsAsync(string artist, CancellationToken ct);

    Task<AppleArtistDetailsResult> LookupArtistDetailsByIdAsync(string artistId, CancellationToken ct);
}
