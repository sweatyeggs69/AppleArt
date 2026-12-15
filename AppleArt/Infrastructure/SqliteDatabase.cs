using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace AnimatedArtworks.Infrastructure;

public sealed class SqliteDatabase
{
    private readonly string _connectionString;
    private volatile bool _isInitialized;

    public string FilePath { get; }
    public bool IsInitialized => _isInitialized;

    public SqliteDatabase(string filePath)
    {
        FilePath = filePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    public void Initialize()
    {
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS artworks (
                apple_music_url   TEXT    NOT NULL PRIMARY KEY,
                artist            TEXT    NOT NULL,
                album             TEXT    NOT NULL,
                normalized_artist TEXT    NOT NULL,
                normalized_album  TEXT    NOT NULL,
                m3u8_url          TEXT,
                m3u8_url_tall     TEXT,
                is_animated       INTEGER NOT NULL,
                last_fetched      INTEGER NOT NULL,
                download_count    INTEGER NOT NULL DEFAULT 0,
                search_count      INTEGER NOT NULL DEFAULT 0,
                colors_json       TEXT
            ) WITHOUT ROWID;

            -- Covers the artist/album match: an exact album seek, then the artist check on the matching rows.
            DROP INDEX IF EXISTS ix_artworks_fuzzy_match;
            CREATE INDEX IF NOT EXISTS ix_artworks_album_match
                ON artworks (normalized_album, normalized_artist, is_animated, album);

            CREATE INDEX IF NOT EXISTS ix_artworks_animated_recent
                ON artworks (last_fetched DESC) WHERE is_animated = 1;

            CREATE INDEX IF NOT EXISTS ix_artworks_animated_m3u8_url
                ON artworks (m3u8_url) WHERE is_animated = 1;

            CREATE TABLE IF NOT EXISTS metadata_resolutions (
                key                      TEXT    NOT NULL PRIMARY KEY,
                artist                   TEXT    NOT NULL,
                album                    TEXT    NOT NULL,
                resolved_apple_music_url TEXT,
                status                   INTEGER NOT NULL,
                last_resolved            INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS static_artworks (
                key          TEXT    NOT NULL PRIMARY KEY,
                status       INTEGER NOT NULL,
                results_json TEXT,
                last_fetched INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS apple_responses (
                key          TEXT    NOT NULL PRIMARY KEY,
                status       INTEGER NOT NULL,
                value_json   TEXT,
                last_fetched INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS admin_overrides (
                kind       TEXT    NOT NULL,
                key        TEXT    NOT NULL,
                value      TEXT,
                label      TEXT,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (kind, key)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS legacy_imports (
                name        TEXT    NOT NULL PRIMARY KEY,
                source_file TEXT    NOT NULL,
                entry_count INTEGER NOT NULL,
                imported_at INTEGER NOT NULL
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();

        AddArtworkColorsColumn(connection);
        PurgeStaleMetadataResolutions(connection);
    }

    // Rows without colors_json predate artwork colors and are fetched again on their next request.
    private static void AddArtworkColorsColumn(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('artworks') WHERE name = 'colors_json';";
        if (Convert.ToInt64(check.ExecuteScalar()) > 0)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = "ALTER TABLE artworks ADD COLUMN colors_json TEXT;";
        alter.ExecuteNonQuery();
    }

    // v1: resolutions saved by the old substring search could point at the wrong edition
    // or be a false no-match. Clear them once; artwork rows are keyed by URL and stay valid.
    private static void PurgeStaleMetadataResolutions(SqliteConnection connection)
    {
        using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        long version = Convert.ToInt64(versionCommand.ExecuteScalar());
        if (version < 1)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = "DELETE FROM metadata_resolutions; PRAGMA user_version = 1;";
            purge.ExecuteNonQuery();
        }

        // v2: no-match rows could be written by a punctuation variant of a real name. Drop them once.
        if (version < 2)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"DELETE FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch}; PRAGMA user_version = 2;";
            purge.ExecuteNonQuery();
        }

        // v3: static album searches moved from the iTunes Search API to the Apple Music catalog, which
        // lists newer releases. Drop the album no-matches iTunes left behind once.
        if (version < 3)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch} AND key NOT LIKE 'artist|%'; PRAGMA user_version = 3;";
            purge.ExecuteNonQuery();
        }

        // v4: every lookup now uses the Apple Music catalog instead of the search page and iTunes.
        // Drop the remaining no-matches once so the catalog gets a chance at them.
        if (version < 4)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"""
                DELETE FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch};
                DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch};
                PRAGMA user_version = 4;
                """;
            purge.ExecuteNonQuery();
        }

        // v5: symbol-only titles ("+", "÷", "=") used to normalize to an empty album, so they shared one
        // cache entry and never matched. Drop those entries and the no-matches they caused once.
        if (version < 5)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"""
                DELETE FROM metadata_resolutions WHERE key LIKE '%|';
                UPDATE artworks SET normalized_album = lower(trim(album)) WHERE normalized_album = '';
                DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch};
                PRAGMA user_version = 5;
                """;
            purge.ExecuteNonQuery();
        }

        // v6: title matching now keeps symbols as words ("÷ (Deluxe)" matches "÷"). Drop the album no-matches once.
        if (version < 6)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"""
                DELETE FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch};
                DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch} AND key NOT LIKE 'artist|%';
                PRAGMA user_version = 6;
                """;
            purge.ExecuteNonQuery();
        }

        // v7: Roman numerals now match numbers ("IV" finds "4"). Drop the album no-matches once.
        if (version < 7)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"""
                DELETE FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch};
                DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch} AND key NOT LIKE 'artist|%';
                PRAGMA user_version = 7;
                """;
            purge.ExecuteNonQuery();
        }

        // v8: edition names ("Album (Deluxe Edition)") and looser artist names now match. Drop the album no-matches once.
        if (version < 8)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = $"""
                DELETE FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch};
                DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch} AND key NOT LIKE 'artist|%';
                PRAGMA user_version = 8;
                """;
            purge.ExecuteNonQuery();
        }

        // v9: artist results now carry Apple's artist bio. Drop the saved artist results once so they are fetched with it.
        if (version < 9)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = "DELETE FROM static_artworks WHERE key LIKE 'artist|%'; PRAGMA user_version = 9;";
            purge.ExecuteNonQuery();
        }

        // v10: artist results now carry Apple's main genre. Drop the saved artist results once more.
        if (version < 10)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = "DELETE FROM static_artworks WHERE key LIKE 'artist|%'; PRAGMA user_version = 10;";
            purge.ExecuteNonQuery();
        }

        // v11: label-supplied artist photos (pr_source under "Music…" paths) were treated as album covers, which also hid
        // same-name artists from found results. Drop the saved artist results once more.
        if (version < 11)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = "DELETE FROM static_artworks WHERE key LIKE 'artist|%'; PRAGMA user_version = 11;";
            purge.ExecuteNonQuery();
        }

        // v12: artists without a photo are now returned with empty image URLs. Drop the saved artist results once more.
        if (version < 12)
        {
            using var purge = connection.CreateCommand();
            purge.CommandText = "DELETE FROM static_artworks WHERE key LIKE 'artist|%'; PRAGMA user_version = 12;";
            purge.ExecuteNonQuery();
        }
    }

    public int PurgeExpiredNoMatches(TimeSpan noMatchTtl)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch} AND last_fetched < $cutoff;
            DELETE FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch} AND last_resolved < $cutoff;
            """;
        command.Parameters.AddWithValue("$cutoff", ToUnixMilliseconds(DateTime.UtcNow - noMatchTtl));
        return command.ExecuteNonQuery();
    }

    public void MarkInitialized() => _isInitialized = true;

    public void TruncateWriteAheadLog()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();

            // WAL keeps the database consistent with synchronous = NORMAL; only the last
            // few commits can be lost on power failure, in exchange for far fewer fsyncs.
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA synchronous = NORMAL;";
            pragma.ExecuteNonQuery();

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static long ToUnixMilliseconds(DateTime value)
    {
        // Timestamps without an explicit kind have always been written as UTC.
        DateTime utc = value.Kind == DateTimeKind.Local
            ? value.ToUniversalTime()
            : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
    }

    public static DateTime FromUnixMilliseconds(long value)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(value).UtcDateTime;
    }
}
