using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AnimatedArtworks.Application;
using AnimatedArtworks.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AnimatedArtworks.Admin;

public sealed record AdminLoginRequest(string? Password);
public sealed record AdminOverrideRequest(string? Kind, string? Key, string? Value, string? Label);
public sealed record AdminArtistRequest(string? Name);

public static class AdminEndpoints
{
    private const int PageSize = 50;

    // Table names never come from the request; only these are read or written.
    private sealed record CacheTable(string Name, string KeyColumn, string StatusColumn, string FetchedColumn, string? SearchColumns, string? ValueColumn);

    private static readonly Dictionary<string, CacheTable> Tables = new()
    {
        ["static"] = new("static_artworks", "key", "status", "last_fetched", null, "results_json"),
        ["apple"] = new("apple_responses", "key", "status", "last_fetched", null, "value_json"),
        ["animated"] = new("artworks", "apple_music_url", "is_animated", "last_fetched", "artist || ' ' || album", null),
        ["resolutions"] = new("metadata_resolutions", "key", "status", "last_resolved", "artist || ' ' || album", "resolved_apple_music_url")
    };

    public static void MapAdmin(this WebApplication app)
    {
        RouteGroupBuilder api = app.MapGroup("/admin/api");

        api.AddEndpointFilter(async (context, next) =>
        {
            HttpContext http = context.HttpContext;
            AdminAuth auth = http.RequestServices.GetRequiredService<AdminAuth>();
            string path = http.Request.Path.Value ?? "";
            bool isPublic = path.EndsWith("/session", StringComparison.Ordinal) || path.EndsWith("/login", StringComparison.Ordinal);

            if (!isPublic && !auth.IsSignedIn(http))
            {
                return Results.Unauthorized();
            }

            // A custom header can't be sent cross-site without a CORS preflight, which never allows credentials here.
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-AppleArt-Admin"] != "1")
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!isPublic && !http.RequestServices.GetRequiredService<SqliteDatabase>().IsInitialized)
            {
                return Results.Problem("Cache is still initializing.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            http.RequestServices.GetRequiredService<AppleLookupLimiter>().BeginRequest(new AppleLookupClient("admin", Relayed: false));
            return await next(context);
        });

        api.MapGet("/session", (HttpContext http, [FromServices] AdminAuth auth) =>
            Results.Ok(new { signedIn = auth.IsSignedIn(http) }));

        api.MapPost("/login", (AdminLoginRequest request, HttpContext http, [FromServices] AdminAuth auth, [FromServices] ILogger<AdminAuth> logger) =>
        {
            if (!auth.CheckPassword(request.Password))
            {
                logger.LogWarning("Admin sign-in failed");
                return Results.Unauthorized();
            }
            auth.SignIn(http);
            return Results.NoContent();
        }).RequireRateLimiting("AdminLogin");

        api.MapPost("/logout", (HttpContext http, [FromServices] AdminAuth auth) =>
        {
            auth.SignOut(http);
            return Results.NoContent();
        });

        api.MapGet("/overview", ([FromServices] AdminMetrics metrics, [FromServices] SystemStatusService status, [FromServices] SqliteDatabase database) =>
        {
            using SqliteConnection connection = database.OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT
                    (SELECT COUNT(*) FROM artworks),
                    (SELECT COUNT(*) FROM artworks WHERE is_animated = 1),
                    (SELECT COUNT(*) FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.Found}),
                    (SELECT COUNT(*) FROM static_artworks WHERE status = {(int)StaticArtworkLookupStatus.NoMatch}),
                    (SELECT COUNT(*) FROM apple_responses WHERE status = {(int)StaticArtworkLookupStatus.Found}),
                    (SELECT COUNT(*) FROM apple_responses WHERE status = {(int)StaticArtworkLookupStatus.NoMatch}),
                    (SELECT COUNT(*) FROM metadata_resolutions WHERE status = {(int)MetadataResolutionStatus.NoMatch}),
                    (SELECT COUNT(*) FROM admin_overrides)
                """;
            using SqliteDataReader reader = command.ExecuteReader();
            reader.Read();
            long size = File.Exists(database.FilePath) ? new FileInfo(database.FilePath).Length : 0;

            return Results.Ok(new
            {
                rateLimited = status.IsRateLimited,
                backoff = status.IsInBackoff(),
                database = new
                {
                    sizeBytes = size,
                    albums = reader.GetInt64(0),
                    animated = reader.GetInt64(1),
                    staticFound = reader.GetInt64(2),
                    staticNoMatch = reader.GetInt64(3),
                    appleFound = reader.GetInt64(4),
                    appleNoMatch = reader.GetInt64(5),
                    resolutionNoMatch = reader.GetInt64(6),
                    overrides = reader.GetInt64(7)
                },
                metrics = metrics.Snapshot()
            });
        });

        api.MapGet("/overrides", ([FromServices] OverrideStore overrides) => Results.Ok(overrides.List()));

        api.MapPost("/overrides", (AdminOverrideRequest request, [FromServices] OverrideStore overrides, [FromServices] SqliteDatabase database) =>
        {
            string label = Trimmed(request.Label, 200);
            switch (request.Kind)
            {
                case OverrideKind.ArtistPin:
                    string name = Trimmed(request.Key, 200);
                    string? artistId = OverrideStore.ParseArtistId(request.Value);
                    if (name.Length == 0 || artistId == null)
                        return Results.BadRequest("An artist name and an Apple Music artist id or link are required.");
                    overrides.Save(OverrideKind.ArtistPin, OverrideStore.ArtistKey(name), artistId, label.Length > 0 ? label : null);
                    ClearArtist(database, name);
                    return Results.NoContent();
                case OverrideKind.HideLogo:
                    string? logoArtistId = OverrideStore.ParseArtistId(request.Key);
                    if (logoArtistId == null)
                        return Results.BadRequest("An Apple Music artist id or link is required.");
                    overrides.Save(OverrideKind.HideLogo, logoArtistId, null, label.Length > 0 ? label : null);
                    return Results.NoContent();
                case OverrideKind.BlockArtwork:
                    string? albumId = OverrideStore.ParseAlbumId(request.Key);
                    if (albumId == null)
                        return Results.BadRequest("An Apple Music album id or link is required.");
                    overrides.Save(OverrideKind.BlockArtwork, albumId, null, label.Length > 0 ? label : null);
                    return Results.NoContent();
                default:
                    return Results.BadRequest("Unknown override kind.");
            }
        });

        api.MapDelete("/overrides", ([FromQuery] string? kind, [FromQuery] string? key, [FromServices] OverrideStore overrides, [FromServices] SqliteDatabase database) =>
        {
            if (kind == null || key == null || !OverrideKind.IsKnown(kind))
                return Results.BadRequest("Kind and key are required.");
            if (!overrides.Delete(kind, key))
                return Results.NotFound();
            if (kind == OverrideKind.ArtistPin)
                ClearArtist(database, key);
            return Results.NoContent();
        });

        api.MapGet("/apple/artists", async ([FromQuery] string? term, [FromServices] IAppleMusicClient client, CancellationToken ct) =>
        {
            string query = Trimmed(term, 200);
            if (query.Length == 0)
                return Results.BadRequest("A search term is required.");

            StaticArtworkLookupResult result = OverrideStore.ParseArtistId(query) is { } id
                ? await client.LookupArtistArtworkAsync([id], ct)
                : await client.SearchArtistCandidatesAsync(query, ct);

            return result.Status switch
            {
                StaticArtworkLookupStatus.Found => Results.Ok(result.Artworks!.Select(a => new
                {
                    id = OverrideStore.ParseArtistId(a.AppleMusicUrl),
                    name = a.Artist,
                    url = a.AppleMusicUrl,
                    image = a.ThumbnailUrl,
                    logo = a.LogoUrl,
                    genre = a.Genre,
                    albums = a.Albums?.Take(8)
                })),
                StaticArtworkLookupStatus.NoMatch => Results.Ok(Array.Empty<object>()),
                StaticArtworkLookupStatus.RateLimited => Results.Problem("Apple lookups are rate limited right now. Try again in a minute.", statusCode: StatusCodes.Status429TooManyRequests),
                _ => Results.Problem("Apple lookup failed.", statusCode: StatusCodes.Status502BadGateway)
            };
        });

        api.MapGet("/nomatches", ([FromQuery] string? type, [FromQuery] string? q, [FromServices] SqliteDatabase database, [FromServices] OverrideStore overrides) =>
        {
            string search = Trimmed(q, 200).ToLowerInvariant();
            using SqliteConnection connection = database.OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.Parameters.AddWithValue("$noMatch", (int)StaticArtworkLookupStatus.NoMatch);
            command.Parameters.AddWithValue("$resolutionNoMatch", (int)MetadataResolutionStatus.NoMatch);
            command.Parameters.AddWithValue("$q", "%" + EscapeLike(search) + "%");

            if (type == "albums")
            {
                command.CommandText = """
                    SELECT 'static', key, last_fetched, NULL, NULL FROM static_artworks
                    WHERE status = $noMatch AND key LIKE 'search|%' AND key LIKE $q ESCAPE '\'
                    UNION ALL
                    SELECT 'resolutions', key, last_resolved, artist, album FROM metadata_resolutions
                    WHERE status = $resolutionNoMatch AND lower(artist || ' ' || album) LIKE $q ESCAPE '\'
                    ORDER BY 3 DESC LIMIT 500
                    """;
                var albums = new List<object>();
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    string table = reader.GetString(0);
                    string key = reader.GetString(1);
                    string[] parts = key.Split('|', 3);
                    albums.Add(new
                    {
                        table,
                        key,
                        source = table == "static" ? "Cover" : "Animated",
                        artist = reader.IsDBNull(3) ? parts.ElementAtOrDefault(1) : reader.GetString(3),
                        album = reader.IsDBNull(4) ? parts.ElementAtOrDefault(2) : reader.GetString(4),
                        lastFetched = SqliteDatabase.FromUnixMilliseconds(reader.GetInt64(2))
                    });
                }
                return Results.Ok(albums);
            }

            command.CommandText = """
                SELECT 'static', key, substr(key, 8), last_fetched FROM static_artworks
                WHERE status = $noMatch AND key LIKE 'artist|%' AND key LIKE $q ESCAPE '\'
                UNION ALL
                SELECT 'apple', key, substr(key, 16), last_fetched FROM apple_responses
                WHERE status = $noMatch AND key LIKE 'artist-details|%' AND key LIKE $q ESCAPE '\'
                ORDER BY 4 DESC LIMIT 1000
                """;
            var artists = new Dictionary<string, (List<object> Refs, DateTime LastFetched, List<string> Sources)>();
            using (SqliteDataReader reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    string table = reader.GetString(0);
                    string name = reader.GetString(2);
                    if (!artists.TryGetValue(name, out var entry))
                    {
                        entry = ([], SqliteDatabase.FromUnixMilliseconds(reader.GetInt64(3)), []);
                        artists[name] = entry;
                    }
                    entry.Refs.Add(new { table, key = reader.GetString(1) });
                    entry.Sources.Add(table == "static" ? "Photo and logo" : "Popular and similar");
                }
            }

            return Results.Ok(artists.Take(500).Select(pair => new
            {
                name = pair.Key,
                lastFetched = pair.Value.LastFetched,
                sources = pair.Value.Sources,
                refs = pair.Value.Refs,
                pinned = overrides.TryGetPin(pair.Key, out _)
            }));
        });

        api.MapPost("/artist/refresh", (AdminArtistRequest request, [FromServices] SqliteDatabase database) =>
        {
            string name = Trimmed(request.Name, 200);
            if (name.Length == 0)
                return Results.BadRequest("An artist name is required.");
            return Results.Ok(new { removed = ClearArtist(database, name) });
        });

        api.MapGet("/cache", ([FromQuery] string? table, [FromQuery] string? q, [FromQuery] string? status, [FromQuery] int? offset, [FromServices] SqliteDatabase database) =>
        {
            if (table == null || !Tables.TryGetValue(table, out CacheTable? t))
                return Results.BadRequest("Unknown table.");

            string search = Trimmed(q, 200).ToLowerInvariant();
            using SqliteConnection connection = database.OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            var where = new List<string>();
            if (search.Length > 0)
            {
                where.Add(t.SearchColumns == null
                    ? $"{t.KeyColumn} LIKE $q ESCAPE '\\'"
                    : $"({t.KeyColumn} LIKE $q ESCAPE '\\' OR lower({t.SearchColumns}) LIKE $q ESCAPE '\\')");
                command.Parameters.AddWithValue("$q", "%" + EscapeLike(search) + "%");
            }
            if (int.TryParse(status, out int statusValue))
            {
                where.Add($"{t.StatusColumn} = $status");
                command.Parameters.AddWithValue("$status", statusValue);
            }

            string summary = t.SearchColumns ?? "NULL";
            command.CommandText = $"""
                SELECT {t.KeyColumn}, {t.StatusColumn}, {t.FetchedColumn}, {summary}
                FROM {t.Name}
                {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")}
                ORDER BY {t.FetchedColumn} DESC
                LIMIT $limit OFFSET $offset
                """;
            command.Parameters.AddWithValue("$limit", PageSize + 1);
            command.Parameters.AddWithValue("$offset", Math.Max(0, offset ?? 0));

            var rows = new List<object>();
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new
                {
                    key = reader.GetString(0),
                    status = StatusName(table, reader.GetInt32(1)),
                    lastFetched = SqliteDatabase.FromUnixMilliseconds(reader.GetInt64(2)),
                    summary = reader.IsDBNull(3) ? null : reader.GetString(3)
                });
            }
            bool hasMore = rows.Count > PageSize;
            return Results.Ok(new { rows = rows.Take(PageSize), hasMore });
        });

        api.MapGet("/cache/entry", ([FromQuery] string? table, [FromQuery] string? key, [FromServices] SqliteDatabase database) =>
        {
            if (table == null || key == null || !Tables.TryGetValue(table, out CacheTable? t))
                return Results.BadRequest("Table and key are required.");

            using SqliteConnection connection = database.OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {t.Name} WHERE {t.KeyColumn} = $key";
            command.Parameters.AddWithValue("$key", key);
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read())
                return Results.NotFound();

            var row = new Dictionary<string, object?>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string column = reader.GetName(i);
                object? value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                if (value is string text && column.EndsWith("_json", StringComparison.Ordinal))
                {
                    try { value = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException) { }
                }
                else if (value is long millis && column is "last_fetched" or "last_resolved")
                {
                    value = SqliteDatabase.FromUnixMilliseconds(millis);
                }
                row[column] = value;
            }
            return Results.Ok(row);
        });

        api.MapDelete("/cache/entry", ([FromQuery] string? table, [FromQuery] string? key, [FromServices] SqliteDatabase database) =>
        {
            if (table == null || key == null || !Tables.TryGetValue(table, out CacheTable? t))
                return Results.BadRequest("Table and key are required.");

            using SqliteConnection connection = database.OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM {t.Name} WHERE {t.KeyColumn} = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteNonQuery() > 0 ? Results.NoContent() : Results.NotFound();
        });
    }

    // Drops the saved artist search and artist details so the next request asks Apple again (with any pin applied).
    private static int ClearArtist(SqliteDatabase database, string name)
    {
        using SqliteConnection connection = database.OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM static_artworks WHERE key = $artistKey;
            DELETE FROM apple_responses WHERE key = $detailsKey;
            """;
        command.Parameters.AddWithValue("$artistKey", StaticArtworkCache.ArtistKey(name));
        command.Parameters.AddWithValue("$detailsKey", "artist-details|" + CachedAppleLookup.Normalize(name));
        return command.ExecuteNonQuery();
    }

    private static string StatusName(string table, int status) => table switch
    {
        "animated" => status == 1 ? "Animated" : "No animation",
        "resolutions" => status == (int)MetadataResolutionStatus.NoMatch ? "No match" : ((MetadataResolutionStatus)status).ToString(),
        _ => status == (int)StaticArtworkLookupStatus.NoMatch ? "No match" : ((StaticArtworkLookupStatus)status).ToString()
    };

    private static string Trimmed(string? value, int maxLength)
    {
        string text = value?.Trim() ?? "";
        return text.Length > maxLength ? text[..maxLength] : text;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
