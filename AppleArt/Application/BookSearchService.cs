using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedArtworks.Application;

public class BookSearchService(IAppleMusicClient appleMusicClient, CachedAppleLookup lookup)
{
    private static readonly AppleCacheTtl Ttl = new(TimeSpan.FromDays(30), TimeSpan.FromDays(7));

    public async Task<(AppleBookSearchResult Result, AppleCacheState State)> SearchAsync(string title, string? author, CancellationToken ct)
    {
        string key = $"book-search|{CachedAppleLookup.Normalize(title)}|{CachedAppleLookup.Normalize(author)}";
        var (status, books, state) = await lookup.GetAsync<List<AppleBook>>(key, Ttl, async () =>
        {
            AppleBookSearchResult result = await appleMusicClient.SearchBooksAsync(title, author, ct);
            return (result.Status, result.Books is { Count: > 0 } found ? new List<AppleBook>(found) : null);
        }, ct);
        return (new AppleBookSearchResult(status, books), state);
    }
}
