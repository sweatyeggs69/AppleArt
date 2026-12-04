public record AppleAlbumTrack(
    string Title,
    string Artist,
    int? TrackNumber,
    int? DiscNumber,
    int? DurationMs,
    bool IsExplicit
);
