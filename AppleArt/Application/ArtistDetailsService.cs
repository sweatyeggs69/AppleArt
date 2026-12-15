using System;
using System.Threading;
using System.Threading.Tasks;
using AnimatedArtworks.Infrastructure;

namespace AnimatedArtworks.Application;

public class ArtistDetailsService(IAppleMusicClient appleMusicClient, CachedAppleLookup lookup, OverrideStore overrides)
{
    private static readonly AppleCacheTtl Ttl = new(TimeSpan.FromDays(7), TimeSpan.FromDays(1));

    public async Task<(AppleArtistDetailsResult Result, AppleCacheState State)> LookupAsync(string artist, CancellationToken ct)
    {
        var (status, details, state) = await lookup.GetAsync($"artist-details|{CachedAppleLookup.Normalize(artist)}", Ttl, async () =>
        {
            AppleArtistDetailsResult result = overrides.TryGetPin(artist, out string artistId)
                ? await appleMusicClient.LookupArtistDetailsByIdAsync(artistId, ct)
                : await appleMusicClient.LookupArtistDetailsAsync(artist, ct);
            return (result.Status, result.Details);
        }, ct);
        return (new AppleArtistDetailsResult(status, details), state);
    }
}
