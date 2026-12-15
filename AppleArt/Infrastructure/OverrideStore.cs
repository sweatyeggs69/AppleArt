using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AnimatedArtworks.Infrastructure;

public static class OverrideKind
{
    public const string ArtistPin = "artist-pin";
    public const string HideLogo = "hide-logo";
    public const string BlockArtwork = "block-artwork";

    public static bool IsKnown(string kind) => kind is ArtistPin or HideLogo or BlockArtwork;
}

public sealed record OverrideEntry(string Kind, string Key, string? Value, string? Label, DateTime UpdatedAt);

// Admin fixes applied to every response without an app update. Read on each API request, so kept as an in-memory snapshot.
public sealed partial class OverrideStore(SqliteDatabase database)
{
    private sealed record Snapshot(
        FrozenDictionary<string, string> Pins,
        FrozenSet<string> HiddenLogos,
        FrozenSet<string> BlockedAlbums);

    private readonly object _lock = new();
    private volatile Snapshot? _snapshot;

    // Same normalization as the artist cache keys, so a pin answers exactly the requests that share a cache row.
    public static string ArtistKey(string artist) => artist.Trim().ToLowerInvariant();

    public bool TryGetPin(string artist, out string artistId)
    {
        artistId = "";
        return Current()?.Pins.TryGetValue(ArtistKey(artist), out artistId!) == true;
    }

    public bool IsLogoHidden(string? artistId) => artistId != null && Current()?.HiddenLogos.Contains(artistId) == true;

    public bool IsArtworkBlocked(string? albumId) => albumId != null && Current()?.BlockedAlbums.Contains(albumId) == true;

    public IReadOnlyList<OverrideEntry> List()
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, key, value, label, updated_at FROM admin_overrides ORDER BY updated_at DESC";
        using var reader = command.ExecuteReader();
        var entries = new List<OverrideEntry>();
        while (reader.Read())
        {
            entries.Add(new OverrideEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                SqliteDatabase.FromUnixMilliseconds(reader.GetInt64(4))));
        }
        return entries;
    }

    public void Save(string kind, string key, string? value, string? label)
    {
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO admin_overrides (kind, key, value, label, updated_at)
                VALUES ($kind, $key, $value, $label, $updatedAt)
                ON CONFLICT (kind, key) DO UPDATE SET value = excluded.value, label = excluded.label, updated_at = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
            command.Parameters.AddWithValue("$label", (object?)label ?? DBNull.Value);
            command.Parameters.AddWithValue("$updatedAt", SqliteDatabase.ToUnixMilliseconds(DateTime.UtcNow));
            command.ExecuteNonQuery();
        }
        Reload();
    }

    public bool Delete(string kind, string key)
    {
        int removed;
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM admin_overrides WHERE kind = $kind AND key = $key";
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$key", key);
            removed = command.ExecuteNonQuery();
        }
        Reload();
        return removed > 0;
    }

    private Snapshot? Current()
    {
        if (_snapshot != null)
        {
            return _snapshot;
        }
        if (!database.IsInitialized)
        {
            return null;
        }
        Reload();
        return _snapshot;
    }

    private void Reload()
    {
        IReadOnlyList<OverrideEntry> entries = List();
        var snapshot = new Snapshot(
            entries.Where(e => e.Kind == OverrideKind.ArtistPin && !string.IsNullOrEmpty(e.Value))
                .ToFrozenDictionary(e => e.Key, e => e.Value!),
            entries.Where(e => e.Kind == OverrideKind.HideLogo).Select(e => e.Key).ToFrozenSet(),
            entries.Where(e => e.Kind == OverrideKind.BlockArtwork).Select(e => e.Key).ToFrozenSet());
        lock (_lock)
        {
            _snapshot = snapshot;
        }
    }

    [GeneratedRegex(@"^/(?:[a-z]{2}/)?artist/(?:[^/]+/)?(\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistPathRegex();

    // Accepts a bare id or a music.apple.com artist link.
    public static string? ParseArtistId(string? value)
    {
        string text = value?.Trim() ?? "";
        if (text.Length is > 0 and <= 15 && text.All(char.IsAsciiDigit))
        {
            return text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.IdnHost, AppleMusicUrl.Host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        Match match = ArtistPathRegex().Match(uri.AbsolutePath);
        return match.Success ? match.Groups[1].Value : null;
    }

    // Accepts a bare id or a music.apple.com album link.
    public static string? ParseAlbumId(string? value)
    {
        string text = value?.Trim() ?? "";
        if (text.Length is > 0 and <= 15 && text.All(char.IsAsciiDigit))
        {
            return text;
        }
        return AppleMusicUrl.TryParse(text, out AppleMusicCatalogTarget target) && target.ResourceType == "albums" ? target.Id : null;
    }
}
