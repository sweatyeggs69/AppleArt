using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedArtworks.Application;

public class BookSearchService(IAppleMusicClient appleMusicClient, CachedAppleLookup lookup)
{
    private static readonly AppleCacheTtl Ttl = new(TimeSpan.FromDays(30), TimeSpan.FromDays(7));

    // Tall covers come from the ebook listings. Square covers come from the audiobook listings, which are square
    // already; when a book has no audiobook edition, its ebook cover is fitted into a square instead.
    public async Task<(AppleBookSearchResult Result, AppleCacheState State)> SearchAsync(string title, string? author, bool square, CancellationToken ct)
    {
        string key = $"book-search|{(square ? "square|" : "")}{CachedAppleLookup.Normalize(title)}|{CachedAppleLookup.Normalize(author)}";
        var (status, books, state) = await lookup.GetAsync<List<AppleBook>>(key, Ttl, async () =>
        {
            AppleBookSearchResult result = await appleMusicClient.SearchBooksAsync(title, author, audiobooks: square, ct);
            if (square && result.Status == StaticArtworkLookupStatus.NoMatch)
            {
                result = await appleMusicClient.SearchBooksAsync(title, author, audiobooks: false, ct);
                if (result.Books is { } ebooks)
                {
                    result = result with { Books = ebooks.Select(book => book with { Url = SquareUrl(book.Url) }).ToList() };
                }
            }
            return (result.Status, result.Books is { Count: > 0 } found ? new List<AppleBook>(found) : null);
        }, ct);
        return (new AppleBookSearchResult(status, books), state);
    }

    // bf fits the whole cover into a 1200x1200 square with filled sides; cc and the other crops cut off the title.
    public static string SquareUrl(string url) => url.Replace("/1200x1200bb.", "/1200x1200bf.");
}
