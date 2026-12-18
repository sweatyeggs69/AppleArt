using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedArtworks.Application;

public partial class BookSearchService(IAppleMusicClient appleMusicClient, CachedAppleLookup lookup)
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

    // Covers are capped at 1000px on the short side: squares at 1000x1000, tall covers 1000 wide (a 1000x1500 box).
    // bb never upscales, so smaller originals come back at their own size; bf always fills its box.
    // Applied when responding, so results cached with older sizes are served at these sizes too.
    public static string FullSizeUrl(string url, bool square) =>
        BoxRegex().Replace(url, match => match.Groups[1].Value.Equals("bf", StringComparison.OrdinalIgnoreCase)
            ? "/1000x1000bf."
            : square ? "/1000x1000bb." : "/1000x1500bb.");

    // bf fits the whole cover into a square with filled sides; cc and the other crops cut off the title.
    public static string SquareUrl(string url) => BoxRegex().Replace(url, "/1000x1000bf.");

    [GeneratedRegex(@"/\d+x\d+(bb|bf)\.", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex BoxRegex();
}
