using System.Collections.Generic;

public readonly record struct AppleBookSearchResult(
    StaticArtworkLookupStatus Status,
    // In Apple's relevance order; the caller decides which one matches.
    IReadOnlyList<AppleBook>? Books = null
);
