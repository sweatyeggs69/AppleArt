using System.Collections.Generic;

public record AppleArtistDetails(
    string Id,
    string Name,
    IReadOnlyList<AppleTopSong> TopSongs,
    IReadOnlyList<string> SimilarArtists
);
