using System.Collections.Generic;

public record AppleSongCredits(
    string SongId,
    string Title,
    string Artist,
    string? Album,
    string? Composer,
    IReadOnlyList<AppleCreditSection> Sections
);
