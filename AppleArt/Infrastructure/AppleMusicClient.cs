using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AnimatedArtworks.Infrastructure;
public partial class AppleMusicClient(HttpClient httpClient, SystemStatusService statusService, AppleLookupLimiter lookupLimiter) : IAppleMusicClient
{
    private static readonly SemaphoreSlim _appleMusicSemaphore = new(2, 2);

    [GeneratedRegex(@"(/assets/[^""]+\.js)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private partial Regex JsAssetRegex();

    [GeneratedRegex(@"[""'](eyJ[A-Za-z0-9-_=]+\.[A-Za-z0-9-_=]+\.[A-Za-z0-9-_=]+)[""']", RegexOptions.NonBacktracking)]
    private partial Regex JwtRegex();
    
    [GeneratedRegex(@"[^\p{L}\p{N}\p{S}]+", RegexOptions.NonBacktracking)]
    private static partial Regex NonAlphanumericRegex();

    [GeneratedRegex(@"\p{S}", RegexOptions.NonBacktracking)]
    private static partial Regex SymbolRegex();

    public async Task<AppleMusicWebSearchResult> GetAppleMusicUrlViaWebSearchAsync(string artist, string album, string? title = null, CancellationToken ct = default)
    {
        // The catalog search lists albums with their artist; the caller still verifies the artist per candidate.
        string query = Uri.EscapeDataString($"{artist} {album}");
        string searchUrl = $"https://amp-api.music.apple.com/v1/catalog/us/search?term={query}&types=albums&limit=25&platform=web";

        var (status, json) = await GetCatalogJsonAsync(searchUrl, ct);
        switch (status)
        {
            case StaticArtworkLookupStatus.RateLimited:
                return new(AppleMusicWebSearchStatus.RateLimited);
            case StaticArtworkLookupStatus.NoMatch:
                return new(AppleMusicWebSearchStatus.NoMatch);
            case StaticArtworkLookupStatus.Error:
                return new(AppleMusicWebSearchStatus.Error);
        }

        // Closest edition first, not the first hit: an exact title beats "The Encore" or
        // "30th Anniversary" variants that merely contain the requested name.
        List<(string Url, int Rank)> candidates = [];
        foreach (JsonNode? item in json?["results"]?["albums"]?["data"]?.AsArray() ?? [])
        {
            string? name = item?["attributes"]?["name"]?.ToString();
            string? pageUrl = item?["attributes"]?["url"]?.ToString();
            if (name == null || !Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri))
            {
                continue;
            }

            string foundUrl = pageUri.GetLeftPart(UriPartial.Path);
            int rank = RankAlbumMatch(name, album);
            if (rank < 0 || !AppleMusicUrl.TryParse(foundUrl, out _) || candidates.Any(c => c.Url == foundUrl))
            {
                continue;
            }

            candidates.Add((foundUrl, rank));
        }

        if (candidates.Count == 0)
        {
            Log.Debug("Found no matching albums in the catalog for query: {Query}", query);
            return new(AppleMusicWebSearchStatus.NoMatch);
        }

        return new(AppleMusicWebSearchStatus.Found, candidates.OrderBy(c => c.Rank).Select(c => c.Url).Take(3).ToList());
    }

    /// <summary>
    /// -1 when the found album does not contain the requested name as whole words, otherwise the
    /// number of extra words (0 = exact title). Lower is closer.
    /// </summary>
    private static int RankAlbumMatch(string foundAlbumName, string requestedAlbumName)
    {
        string found = NormalizeForComparison(foundAlbumName);
        string requested = NormalizeForComparison(requestedAlbumName);

        if (found.Length == 0 || requested.Length == 0)
        {
            return -1;
        }

        // Punctuation-only titles (Ed Sheeran's "-") only survive as a leading word: "- (Deluxe)".
        if (!requested.Any(char.IsLetterOrDigit) && !requested.Any(char.IsSymbol))
        {
            string raw = foundAlbumName.Trim().ToLowerInvariant();
            if (raw == requested)
            {
                return 0;
            }

            return raw.StartsWith(requested + " ", StringComparison.Ordinal) ? found.Split(' ').Length : -1;
        }

        if (found == requested)
        {
            return 0;
        }

        if ($" {found} ".Contains($" {requested} ", StringComparison.Ordinal))
        {
            return found.Split(' ').Length - requested.Split(' ').Length;
        }

        // Plex's "Album (Deluxe Edition)" still finds Apple's plain "Album", ranked just behind closer titles.
        string withoutEdition = AlbumEdition.Strip(requestedAlbumName);
        if (withoutEdition == requestedAlbumName.Trim())
        {
            return -1;
        }

        int rank = RankAlbumMatch(foundAlbumName, withoutEdition);
        return rank >= 0 ? rank + 1 : -1;
    }

    private static string NormalizeForComparison(string input)
    {
        // Apostrophes vanish instead of splitting words, so "Taylor's" matches Apple's slug "taylors".
        // Symbols stay as their own words, so Ed Sheeran's "+" and "÷ (Deluxe)" stay distinct.
        // Roman numerals compare as numbers, so Plex's "IV" matches Apple's "4".
        string normalized = RomanNumerals.ToArabic(input).Trim().ToLowerInvariant()
            .Replace("'", "").Replace("\u2019", "").Replace("\u2018", "").Replace("\u02BC", "");
        normalized = SymbolRegex().Replace(normalized, " $0 ");
        normalized = NonAlphanumericRegex().Replace(normalized, " ");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
        return normalized.Length > 0 ? normalized : Regex.Replace(input.Trim().ToLowerInvariant(), @"\s+", " ");
    }

    private static readonly TimeSpan CatalogTokenLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan CatalogTokenRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly SemaphoreSlim _catalogTokenLock = new(1, 1);
    private static string? _catalogToken;
    private static DateTime _catalogTokenFetchedAt = DateTime.MinValue;
    private static DateTime _catalogTokenFailedAt = DateTime.MinValue;

    private async Task<string?> GetCatalogTokenAsync(string? rejectedToken, CancellationToken ct)
    {
        if (rejectedToken == null && _catalogToken != null && DateTime.UtcNow - _catalogTokenFetchedAt < CatalogTokenLifetime)
        {
            return _catalogToken;
        }

        await _catalogTokenLock.WaitAsync(ct);
        try
        {
            bool fresh = _catalogToken != null && DateTime.UtcNow - _catalogTokenFetchedAt < CatalogTokenLifetime;
            if (fresh && _catalogToken != rejectedToken)
            {
                return _catalogToken;
            }

            if (DateTime.UtcNow - _catalogTokenFailedAt < CatalogTokenRetryDelay)
            {
                return null;
            }

            string? token = await GetBearerTokenAsync("https://music.apple.com/us/browse", ct);
            if (token != null)
            {
                _catalogToken = token;
                _catalogTokenFetchedAt = DateTime.UtcNow;
            }
            else if (!ct.IsCancellationRequested)
            {
                _catalogTokenFailedAt = DateTime.UtcNow;
            }

            return token;
        }
        finally
        {
            _catalogTokenLock.Release();
        }
    }

    // Found carries the parsed body; a 404 is a confirmed NoMatch. An expired token is refreshed once.
    private async Task<(StaticArtworkLookupStatus Status, JsonNode? Json)> GetCatalogJsonAsync(string apiUrl, CancellationToken ct)
    {
        // Without an explicit l= the catalog answers in the storefront's default language (Japanese for /jp/, etc.).
        apiUrl += "&l=en-US";

        if (statusService.IsInBackoff())
        {
            Log.Warning("Global rate-limit backoff active. Skipping catalog request for {Url}", apiUrl);
            return (StaticArtworkLookupStatus.RateLimited, null);
        }

        string? rejectedToken = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!lookupLimiter.TryAcquireForCurrentRequest())
            {
                return (StaticArtworkLookupStatus.RateLimited, null);
            }

            string? token = await GetCatalogTokenAsync(rejectedToken, ct);
            if (token == null)
            {
                return (StaticArtworkLookupStatus.Error, null);
            }

            await _appleMusicSemaphore.WaitAsync(ct);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                request.Headers.Add("Authorization", $"Bearer {token}");
                request.Headers.Add("Origin", "https://music.apple.com");
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                Log.Debug("Outgoing catalog request: {Url}", apiUrl);
                using HttpResponseMessage response = await httpClient.SendAsync(request, ct);

                if (response.StatusCode is (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) && attempt == 0)
                {
                    rejectedToken = token;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    Log.Warning("Rate Limit hit while calling AMP API: {StatusCode}", response.StatusCode);
                    statusService.ReportRateLimit();
                    return (StaticArtworkLookupStatus.RateLimited, null);
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    Log.Warning("Catalog request was refused: {StatusCode} {Url}", response.StatusCode, apiUrl);
                    return (StaticArtworkLookupStatus.Error, null);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return (StaticArtworkLookupStatus.NoMatch, null);
                }

                response.EnsureSuccessStatusCode();
                statusService.ReportSuccess();
                return (StaticArtworkLookupStatus.Found, JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)));
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException ||
                                       (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                Log.Error("Catalog request failed: {Message}", ex.Message);
                return (StaticArtworkLookupStatus.Error, null);
            }
            finally
            {
                _appleMusicSemaphore.Release();
            }
        }

        return (StaticArtworkLookupStatus.Error, null);
    }

    private static StaticArtwork? ParseCatalogAlbum(JsonNode? item)
    {
        JsonNode? attrs = item?["attributes"];
        string? artistName = attrs?["artistName"]?.ToString();
        string? albumName = attrs?["name"]?.ToString();
        string? template = attrs?["artwork"]?["url"]?.ToString();
        string? pageUrl = attrs?["url"]?.ToString();

        if (string.IsNullOrWhiteSpace(artistName) || string.IsNullOrWhiteSpace(albumName) ||
            !TryBuildTemplateArtworkUrl(template, 1000, out string fullUrl) ||
            !TryBuildTemplateArtworkUrl(template, 600, out string thumbnailUrl) ||
            !Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri) ||
            !AppleMusicUrl.TryParse(pageUri.GetLeftPart(UriPartial.Path), out _))
        {
            return null;
        }

        return new StaticArtwork(artistName, albumName, fullUrl, thumbnailUrl, pageUri.GetLeftPart(UriPartial.Path),
            attrs?["releaseDate"]?.ToString(), ReleaseType: ReleaseType(attrs),
            IsExplicit: attrs?["contentRating"]?.ToString() == "explicit",
            Colors: ParseArtworkColors(attrs?["artwork"]));
    }

    // Apple flags singles and compilations; EPs are only marked by the " - EP" title suffix.
    private static string ReleaseType(JsonNode? attrs)
    {
        if ((bool?)attrs?["isCompilation"] == true) return "compilation";
        if ((bool?)attrs?["isSingle"] == true) return "single";
        if (attrs?["name"]?.ToString().EndsWith(" - EP", StringComparison.Ordinal) == true) return "ep";
        return "album";
    }

    private static ArtworkColors ParseArtworkColors(JsonNode? artwork) => new(
        HexColor(artwork?["bgColor"]),
        HexColor(artwork?["textColor1"]),
        HexColor(artwork?["textColor2"]),
        HexColor(artwork?["textColor3"]),
        HexColor(artwork?["textColor4"]));

    private static string? HexColor(JsonNode? node) =>
        node?.GetValueKind() == System.Text.Json.JsonValueKind.String && node.ToString() is { Length: 6 } hex && hex.All(char.IsAsciiHexDigit)
            ? hex
            : null;

    private static StaticArtworkLookupResult CatalogAlbumsResult(JsonNode? data)
    {
        List<StaticArtwork> artworks = [];
        foreach (JsonNode? item in data?.AsArray() ?? [])
        {
            if (ParseCatalogAlbum(item) is { } artwork && artworks.All(a => a.Url != artwork.Url))
            {
                artworks.Add(artwork);
            }
        }

        return artworks.Count > 0
            ? new(StaticArtworkLookupStatus.Found, artworks)
            : new(StaticArtworkLookupStatus.NoMatch);
    }

    private const int MaxStaticArtworks = 10;

    public async Task<StaticArtworkLookupResult> SearchStaticArtworkAsync(string artist, string album, CancellationToken ct)
    {
        StaticArtworkLookupResult result = await SearchStaticArtworkOnceAsync(artist, album, album, ct);
        if (result.Status == StaticArtworkLookupStatus.NoMatch && RomanNumerals.AlternateSpelling(album) is { } alternate)
        {
            return await SearchStaticArtworkOnceAsync(artist, alternate, album, ct);
        }

        return result;
    }

    private async Task<StaticArtworkLookupResult> SearchStaticArtworkOnceAsync(string artist, string searchAlbum, string album, CancellationToken ct)
    {
        string query = Uri.EscapeDataString($"{artist} {searchAlbum}");
        string catalogUrl = $"https://amp-api.music.apple.com/v1/catalog/us/search?term={query}&types=albums&limit=25&platform=web";

        var (status, json) = await GetCatalogJsonAsync(catalogUrl, ct);
        StaticArtworkLookupResult result = status switch
        {
            StaticArtworkLookupStatus.Found => CatalogAlbumsResult(json?["results"]?["albums"]?["data"]),
            _ => new(status)
        };

        if (result.Status != StaticArtworkLookupStatus.Found)
        {
            return result;
        }

        // Search matches loosely, so keep only the requested artist and albums containing the requested title.
        List<StaticArtwork> matches = result.Artworks!
            .Select(artwork => (Artwork: artwork, Rank: RankAlbumMatch(artwork.Album, album)))
            .Where(match => match.Rank >= 0 && CacheKeyNormalizer.ArtistsMatch(artist, match.Artwork.Artist))
            .OrderBy(match => match.Rank)
            .Select(match => match.Artwork)
            .Take(MaxStaticArtworks)
            .ToList();

        return matches.Count > 0
            ? new(StaticArtworkLookupStatus.Found, matches)
            : new(StaticArtworkLookupStatus.NoMatch);
    }

    public async Task<StaticArtworkLookupResult> LookupStaticArtworkAsync(AppleMusicCatalogTarget target, CancellationToken ct)
    {
        string catalogUrl = $"https://amp-api.music.apple.com/v1/catalog/{target.Storefront}/albums/{Uri.EscapeDataString(target.Id)}?platform=web";
        var (status, json) = await GetCatalogJsonAsync(catalogUrl, ct);
        return status switch
        {
            StaticArtworkLookupStatus.Found => CatalogAlbumsResult(json?["data"]),
            _ => new(status)
        };
    }

    public async Task<AppleAlbumDetailsResult> LookupAlbumDetailsAsync(string id, string storefront, CancellationToken ct)
    {
        string catalogUrl = $"https://amp-api.music.apple.com/v1/catalog/{storefront}/albums/{Uri.EscapeDataString(id)}?include=tracks&platform=web";
        var (status, json) = await GetCatalogJsonAsync(catalogUrl, ct);
        return status switch
        {
            StaticArtworkLookupStatus.Found => ParseCatalogAlbumDetails(json?["data"]?[0]),
            _ => new(status)
        };
    }

    // One catalog request for several albums; ids Apple doesn't return come back as NoMatch.
    public async Task<(StaticArtworkLookupStatus Status, IReadOnlyDictionary<string, AppleAlbumDetailsResult> Albums)> LookupAlbumDetailsBatchAsync(
        IReadOnlyList<string> ids, string storefront, CancellationToken ct)
    {
        string joined = string.Join(',', ids.Select(id => Uri.EscapeDataString(id)));
        string catalogUrl = $"https://amp-api.music.apple.com/v1/catalog/{storefront}/albums?ids={joined}&include=tracks&platform=web";
        var (status, json) = await GetCatalogJsonAsync(catalogUrl, ct);
        Dictionary<string, AppleAlbumDetailsResult> albums = [];
        if (status is not (StaticArtworkLookupStatus.Found or StaticArtworkLookupStatus.NoMatch))
        {
            return (status, albums);
        }

        foreach (JsonNode? item in json?["data"]?.AsArray() ?? [])
        {
            if (item?["id"]?.ToString() is { Length: > 0 } id)
            {
                albums[id] = ParseCatalogAlbumDetails(item);
            }
        }
        foreach (string id in ids)
        {
            albums.TryAdd(id, new AppleAlbumDetailsResult(StaticArtworkLookupStatus.NoMatch));
        }
        return (StaticArtworkLookupStatus.Found, albums);
    }

    public async Task<AppleSongMatchResult> SearchSongAsync(string artist, string title, string? album, int? durationMs, CancellationToken ct)
    {
        string query = Uri.EscapeDataString($"{artist} {AlbumEdition.Strip(title)}");
        string catalogUrl = $"https://amp-api.music.apple.com/v1/catalog/us/search?term={query}&types=songs&limit=25&platform=web";
        var (status, json) = await GetCatalogJsonAsync(catalogUrl, ct);
        if (status != StaticArtworkLookupStatus.Found)
        {
            return new(status);
        }

        AppleSongMatch? best = null;
        (int Rank, int DurationGap) bestScore = (int.MaxValue, int.MaxValue);
        foreach (JsonNode? item in json?["results"]?["songs"]?["data"]?.AsArray() ?? [])
        {
            JsonNode? attrs = item?["attributes"];
            string? id = item?["id"]?.ToString();
            string? name = attrs?["name"]?.ToString();
            string? artistName = attrs?["artistName"]?.ToString();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !CacheKeyNormalizer.ArtistsMatch(artist, artistName))
            {
                continue;
            }

            int titleRank = RankSongMatch(name, title);
            if (titleRank < 0)
            {
                continue;
            }

            string? albumName = attrs?["albumName"]?.ToString();
            int albumRank = string.IsNullOrWhiteSpace(album) || albumName == null ? 0 : RankAlbumMatch(albumName, album);
            int rank = titleRank * 10 + (albumRank < 0 ? 50 : albumRank);
            int? foundDuration = (int?)attrs?["durationInMillis"];
            int durationGap = durationMs is { } wanted && foundDuration is { } found ? Math.Abs(wanted - found) : 0;
            if ((rank, durationGap).CompareTo(bestScore) < 0)
            {
                bestScore = (rank, durationGap);
                best = new AppleSongMatch(id, name, artistName!, albumName, attrs?["composerName"]?.ToString());
            }
        }

        return best != null ? new(StaticArtworkLookupStatus.Found, best) : new(StaticArtworkLookupStatus.NoMatch);
    }

    // Plex's "Song (2011 Remaster)" or "Song (feat. Guest)" still finds Apple's "Song", ranked behind exact titles.
    private static int RankSongMatch(string foundTitle, string requestedTitle)
    {
        string found = NormalizeForComparison(StripFeaturing(foundTitle));
        string requested = NormalizeForComparison(StripFeaturing(requestedTitle));
        if (found.Length == 0 || requested.Length == 0)
        {
            return -1;
        }

        if (found == requested)
        {
            return 0;
        }

        string foundBase = NormalizeForComparison(AlbumEdition.Strip(StripFeaturing(foundTitle)));
        string requestedBase = NormalizeForComparison(AlbumEdition.Strip(StripFeaturing(requestedTitle)));
        return foundBase == requestedBase ? 1 : -1;
    }

    private static string StripFeaturing(string title) =>
        Regex.Replace(title, @"\s*[\(\[]\s*(feat\.?|ft\.|featuring|with)\s[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase).Trim();

    // Not part of Apple's documented API: the same credits the Apple Music web player shows. A 404 means the song has none.
    public async Task<(StaticArtworkLookupStatus Status, IReadOnlyList<AppleCreditSection> Sections)> LookupSongCreditsAsync(string songId, CancellationToken ct)
    {
        string catalogUrl = $"https://amp-api.music.apple.com/v1/catalog/us/songs/{Uri.EscapeDataString(songId)}/credits?platform=web";
        var (status, json) = await GetCatalogJsonAsync(catalogUrl, ct);
        if (status != StaticArtworkLookupStatus.Found)
        {
            return (status, []);
        }

        List<AppleCreditSection> sections = ParseCreditSections(json?["data"]);
        if (sections.Count == 0)
        {
            string raw = json?.ToJsonString() ?? "";
            Log.Warning("Credits for song {SongId} had no readable sections: {Json}", songId, raw.Length > 2000 ? raw[..2000] : raw);
            return (StaticArtworkLookupStatus.NoMatch, []);
        }

        return (StaticArtworkLookupStatus.Found, sections);
    }

    private static List<AppleCreditSection> ParseCreditSections(JsonNode? data)
    {
        List<AppleCreditSection> sections = [];
        foreach (JsonNode? category in data as JsonArray ?? [])
        {
            JsonNode? attrs = category?["attributes"];
            string? title = attrs?["title"]?.ToString() ?? attrs?["name"]?.ToString() ?? attrs?["kind"]?.ToString();
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            List<AppleCredit> credits = [];
            foreach (var (_, relationship) in category?["relationships"] as JsonObject ?? new JsonObject())
            {
                foreach (JsonNode? person in relationship?["data"] as JsonArray ?? [])
                {
                    JsonNode? personAttrs = person?["attributes"];
                    string? name = personAttrs?["name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    List<string> roles = (personAttrs?["roleNames"] as JsonArray ?? [])
                        .Select(role => role?.ToString())
                        .Where(role => !string.IsNullOrWhiteSpace(role))
                        .Select(role => role!)
                        .Distinct()
                        .ToList();
                    credits.Add(new AppleCredit(name.Trim(), roles));
                }
            }

            if (credits.Count > 0)
            {
                sections.Add(new AppleCreditSection(SectionTitle(title), credits));
            }
        }

        return sections;
    }

    // The web player's headings arrive upper-cased ("PRODUCTION & ENGINEERING"); show them like Apple's apps do.
    private static string SectionTitle(string title)
    {
        string trimmed = title.Trim();
        return trimmed.Any(char.IsLower)
            ? trimmed
            : System.Globalization.CultureInfo.GetCultureInfo("en-US").TextInfo.ToTitleCase(trimmed.ToLowerInvariant());
    }

    private static AppleAlbumDetailsResult ParseCatalogAlbumDetails(JsonNode? album)
    {
        JsonNode? attrs = album?["attributes"];
        string? title = attrs?["name"]?.ToString();
        string? artist = attrs?["artistName"]?.ToString();
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) ||
            !TryBuildTemplateArtworkUrl(attrs?["artwork"]?["url"]?.ToString(), 1400, out string artworkUrl))
        {
            return new(StaticArtworkLookupStatus.NoMatch);
        }

        List<AppleAlbumTrack> tracks = [];
        foreach (JsonNode? item in album?["relationships"]?["tracks"]?["data"]?.AsArray() ?? [])
        {
            JsonNode? track = item?["attributes"];
            string? trackTitle = track?["name"]?.ToString();
            string? trackArtist = track?["artistName"]?.ToString();
            if (item?["type"]?.ToString() != "songs" || string.IsNullOrWhiteSpace(trackTitle) || string.IsNullOrWhiteSpace(trackArtist))
            {
                continue;
            }

            tracks.Add(new AppleAlbumTrack(
                trackTitle,
                trackArtist,
                (int?)track?["trackNumber"],
                (int?)track?["discNumber"],
                (int?)track?["durationInMillis"],
                track?["contentRating"]?.ToString() == "explicit"));
        }

        tracks.Sort((a, b) => (a.DiscNumber ?? 1, a.TrackNumber ?? 0).CompareTo((b.DiscNumber ?? 1, b.TrackNumber ?? 0)));

        return new(StaticArtworkLookupStatus.Found, new AppleAlbumDetails(
            title,
            artist,
            attrs?["releaseDate"]?.ToString(),
            attrs?["genreNames"]?[0]?.ToString(),
            attrs?["copyright"]?.ToString(),
            artworkUrl,
            tracks,
            ReleaseType(attrs),
            EditorialNotes(attrs),
            attrs?["contentRating"]?.ToString() == "explicit",
            ParseArtworkColors(attrs?["artwork"])));
    }

    [GeneratedRegex("<[^>]+>", RegexOptions.NonBacktracking)]
    private static partial Regex HtmlTagRegex();

    // Apple's editorial notes carry light HTML (<i>, <br />); Plex summaries are plain text.
    private static string? EditorialNotes(JsonNode? attrs)
    {
        string? notes = attrs?["editorialNotes"]?["standard"]?.ToString() ?? attrs?["editorialNotes"]?["short"]?.ToString();
        return PlainText(notes);
    }

    private static string? PlainText(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return null;
        }

        string text = Regex.Replace(notes, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = WebUtility.HtmlDecode(HtmlTagRegex().Replace(text, "")).Trim();
        return text.Length > 0 ? text : null;
    }

    private const int MaxArtistCandidates = 3;

    public async Task<StaticArtworkLookupResult> SearchArtistArtworkAsync(string artist, CancellationToken ct)
    {
        string searchUrl = $"https://amp-api.music.apple.com/v1/catalog/us/search?term={Uri.EscapeDataString(artist)}&types=artists&limit=25&platform=web";
        var (searchStatus, searchJson) = await GetCatalogJsonAsync(searchUrl, ct);
        if (searchStatus != StaticArtworkLookupStatus.Found)
        {
            return new(searchStatus);
        }

        List<(string Id, bool Exact)> candidates = [];
        foreach (JsonNode? item in searchJson?["results"]?["artists"]?["data"]?.AsArray() ?? [])
        {
            string? name = item?["attributes"]?["name"]?.ToString();
            string? id = item?["id"]?.ToString();
            if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit) || !CacheKeyNormalizer.ArtistsMatch(artist, name))
            {
                continue;
            }

            candidates.Add((id, CacheKeyNormalizer.Normalize(name) == CacheKeyNormalizer.Normalize(artist)));
        }

        // "Gorillaz" also matches "Gorillaz Day"; an exact name wins when there is one.
        bool hasExact = candidates.Any(c => c.Exact);
        List<string> artistIds = candidates.Where(c => c.Exact || !hasExact).Select(c => c.Id).Distinct().Take(MaxArtistCandidates).ToList();
        if (artistIds.Count == 0)
        {
            return new(StaticArtworkLookupStatus.NoMatch);
        }

        string apiUrl = $"https://amp-api.music.apple.com/v1/catalog/us/artists?ids={string.Join(',', artistIds)}&platform=web&extend=editorialArtwork,artistBio&include=albums";
        var (status, json) = await GetCatalogJsonAsync(apiUrl, ct);
        if (status != StaticArtworkLookupStatus.Found)
        {
            return new(status);
        }

        List<StaticArtwork> artworks = [];
        foreach (JsonNode? item in json?["data"]?.AsArray() ?? [])
        {
            JsonNode? attrs = item?["attributes"];
            string? name = attrs?["name"]?.ToString();
            string? template = attrs?["artwork"]?["url"]?.ToString();
            string? pageUrl = attrs?["url"]?.ToString();

            if (string.IsNullOrWhiteSpace(name) ||
                !Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri) ||
                !string.Equals(pageUri.IdnHost, AppleMusicUrl.Host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Artists without a photo get one of their album covers (".../Music125/.../195081965314.jpg"); label-supplied
            // photos also live under "Music…" paths but are named pr_source. Photo-less artists are still returned, with
            // empty image URLs, so their bio and genre can be used.
            ArtworkColors colors = ParseArtworkColors(attrs?["artwork"]);
            if (!TryBuildTemplateArtworkUrl(template, 1000, out string fullUrl) ||
                IsAlbumCoverFallback(new Uri(fullUrl).AbsolutePath) ||
                !TryBuildTemplateArtworkUrl(template, 600, out string thumbnailUrl))
            {
                fullUrl = string.Empty;
                thumbnailUrl = string.Empty;
                colors = ArtworkColors.None;
            }

            artworks.Add(new StaticArtwork(name, string.Empty, fullUrl, thumbnailUrl, pageUri.GetLeftPart(UriPartial.Path), null,
                BuildLogoUrl(attrs?["editorialArtwork"]?["musicContentColorLogoTrimmed"]),
                Description: PlainText(attrs?["artistBio"]?.ToString()) ?? EditorialNotes(attrs),
                Genre: attrs?["genreNames"]?.AsArray().Select(g => g?.ToString()).FirstOrDefault(g => !string.IsNullOrWhiteSpace(g) && g != "Music"),
                Colors: colors,
                Albums: AlbumNames(item?["relationships"]?["albums"]?["data"])));
        }

        return artworks.Count > 0
            ? new(StaticArtworkLookupStatus.Found, artworks)
            : new(StaticArtworkLookupStatus.NoMatch);
    }

    // Same-name artists are told apart by the releases they share with the user's library.
    private static List<string> AlbumNames(JsonNode? albums) =>
        (albums?.AsArray() ?? [])
            .Select(album => album?["attributes"]?["name"]?.ToString())
            .OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct()
            .ToList();

    public async Task<AppleArtistDetailsResult> LookupArtistDetailsAsync(string artist, CancellationToken ct)
    {
        string searchUrl = $"https://amp-api.music.apple.com/v1/catalog/us/search?term={Uri.EscapeDataString(artist)}&types=artists&limit=25&platform=web";
        var (searchStatus, searchJson) = await GetCatalogJsonAsync(searchUrl, ct);
        if (searchStatus != StaticArtworkLookupStatus.Found)
        {
            return new(searchStatus);
        }

        string? firstMatch = null;
        string? exactMatch = null;
        foreach (JsonNode? item in searchJson?["results"]?["artists"]?["data"]?.AsArray() ?? [])
        {
            string? name = item?["attributes"]?["name"]?.ToString();
            string? id = item?["id"]?.ToString();
            if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit) || !CacheKeyNormalizer.ArtistsMatch(artist, name))
            {
                continue;
            }

            firstMatch ??= id;
            if (CacheKeyNormalizer.Normalize(name) == CacheKeyNormalizer.Normalize(artist))
            {
                exactMatch = id;
                break;
            }
        }

        string? artistId = exactMatch ?? firstMatch;
        if (artistId == null)
        {
            return new(StaticArtworkLookupStatus.NoMatch);
        }

        string apiUrl = $"https://amp-api.music.apple.com/v1/catalog/us/artists/{artistId}?views=top-songs,similar-artists&platform=web";
        var (status, json) = await GetCatalogJsonAsync(apiUrl, ct);
        if (status != StaticArtworkLookupStatus.Found)
        {
            return new(status);
        }

        JsonNode? data = json?["data"]?[0];
        string? artistName = data?["attributes"]?["name"]?.ToString();
        if (string.IsNullOrWhiteSpace(artistName))
        {
            return new(StaticArtworkLookupStatus.NoMatch);
        }

        List<AppleTopSong> topSongs = [];
        foreach (JsonNode? song in data?["views"]?["top-songs"]?["data"]?.AsArray() ?? [])
        {
            string? title = song?["attributes"]?["name"]?.ToString();
            if (!string.IsNullOrWhiteSpace(title))
            {
                topSongs.Add(new AppleTopSong(title, song?["attributes"]?["albumName"]?.ToString()));
            }
        }

        List<string> similar = [];
        foreach (JsonNode? similarArtist in data?["views"]?["similar-artists"]?["data"]?.AsArray() ?? [])
        {
            string? name = similarArtist?["attributes"]?["name"]?.ToString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                similar.Add(name);
            }
        }

        return new(StaticArtworkLookupStatus.Found, new AppleArtistDetails(artistId, artistName, topSongs, similar));
    }

    // Ebooks come from Apple's documented iTunes Search API: the Music catalog has no books.
    // Its 429s are separate from the Music catalog's, so they pause only book searches.
    private const int MaxBooks = 10;
    private static readonly TimeSpan BookSearchBackoff = TimeSpan.FromMinutes(1);
    private static DateTime _bookSearchBackoffUntil = DateTime.MinValue;

    [GeneratedRegex(@"/\d+x\d+bb\.(jpg|png)$", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ArtworkSizeRegex();

    public async Task<AppleBookSearchResult> SearchBooksAsync(string title, string? author, bool audiobooks, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(author))
        {
            AppleBookSearchResult withAuthor = await SearchBooksOnceAsync($"{title} {author}", audiobooks, ct);
            // Authors are often written differently ("J.R.R." vs "J. R. R."), which can hide the book; retry on the title alone.
            if (withAuthor.Status != StaticArtworkLookupStatus.NoMatch)
            {
                return withAuthor;
            }
        }

        return await SearchBooksOnceAsync(title, audiobooks, ct);
    }

    // Ebook covers are portrait; audiobook covers are square. The two listings name their fields differently.
    private async Task<AppleBookSearchResult> SearchBooksOnceAsync(string term, bool audiobooks, CancellationToken ct)
    {
        if (DateTime.UtcNow < _bookSearchBackoffUntil)
        {
            return new(StaticArtworkLookupStatus.RateLimited);
        }

        if (!lookupLimiter.TryAcquireForCurrentRequest())
        {
            return new(StaticArtworkLookupStatus.RateLimited);
        }

        string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&media={(audiobooks ? "audiobook" : "ebook")}&entity={(audiobooks ? "audiobook" : "ebook")}&country=us&limit=25";
        JsonNode? json;
        await _appleMusicSemaphore.WaitAsync(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            using HttpResponseMessage response = await httpClient.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Log.Warning("Rate Limit hit while calling the iTunes Search API");
                _bookSearchBackoffUntil = DateTime.UtcNow + BookSearchBackoff;
                return new(StaticArtworkLookupStatus.RateLimited);
            }

            response.EnsureSuccessStatusCode();
            json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            Log.Error("Book search failed: {Message}", ex.Message);
            return new(StaticArtworkLookupStatus.Error);
        }
        finally
        {
            _appleMusicSemaphore.Release();
        }

        var books = new List<AppleBook>();
        foreach (JsonNode? item in json?["results"]?.AsArray() ?? [])
        {
            string? bookTitle = item?[audiobooks ? "collectionName" : "trackName"]?.GetValue<string>();
            string? bookAuthor = item?["artistName"]?.GetValue<string>();
            string? artwork = item?["artworkUrl100"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(bookTitle) || string.IsNullOrWhiteSpace(bookAuthor) ||
                string.IsNullOrWhiteSpace(artwork) || !ArtworkSizeRegex().IsMatch(artwork))
            {
                continue;
            }

            // A square size such as 1200x1200bb is a bounding box: ebook covers keep their portrait shape inside it.
            // (Audiobook covers are square already.)
            string fullSize = ArtworkSizeRegex().Replace(artwork, "/1200x1200bb.$1");
            string? releaseDate = item?["releaseDate"]?.GetValue<string>();
            books.Add(new AppleBook(bookTitle, bookAuthor, fullSize, item?[audiobooks ? "collectionViewUrl" : "trackViewUrl"]?.GetValue<string>(),
                releaseDate is { Length: >= 10 } ? releaseDate[..10] : null));
            if (books.Count == MaxBooks)
            {
                break;
            }
        }

        return books.Count > 0 ? new(StaticArtworkLookupStatus.Found, books) : new(StaticArtworkLookupStatus.NoMatch);
    }

    private static bool IsAlbumCoverFallback(string path) =>
        path.StartsWith("/image/thumb/Music", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains("/pr_source.", StringComparison.OrdinalIgnoreCase);

    // The logo is a white wordmark; HEIC keeps its transparent background at the smallest size.
    private static string? BuildLogoUrl(JsonNode? logo)
    {
        string? template = logo?["url"]?.ToString();
        if (logo?["width"]?.GetValue<int>() is not int width || logo["height"]?.GetValue<int>() is not int height ||
            width <= 0 || height <= 0 || string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        int targetWidth = Math.Min(width, 1000);
        int targetHeight = Math.Max(1, (int)Math.Round(targetWidth * (double)height / width));
        string filled = template.Replace("{w}", targetWidth.ToString()).Replace("{h}", targetHeight.ToString())
            .Replace("{c}", "bb").Replace("{f}", "heic");
        if (filled.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            filled = filled[..^4] + ".heic";
        }

        return Uri.TryCreate(filled, UriKind.Absolute, out Uri? uri) &&
               uri.Scheme == Uri.UriSchemeHttps &&
               uri.IdnHost.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase) &&
               uri.Query.Length == 0 && !filled.Contains('{')
            ? uri.GetLeftPart(UriPartial.Path)
            : null;
    }

    // Catalog artwork URLs are templates such as ".../{w}x{h}bb.{f}" or ".../{w}x{h}{c}.{f}".
    private static bool TryBuildTemplateArtworkUrl(string? template, int size, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(template))
        {
            return false;
        }

        string filled = template
            .Replace("{w}", size.ToString())
            .Replace("{h}", size.ToString())
            .Replace("{c}", "bb")
            .Replace("{f}", "jpg");

        if (!Uri.TryCreate(filled, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IdnHost.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Length > 0 ||
            filled.Contains('{'))
        {
            return false;
        }

        url = uri.GetLeftPart(UriPartial.Path);
        return true;
    }

    private async Task<string?> GetBearerTokenAsync(string albumUrl, CancellationToken ct)
    {
        await _appleMusicSemaphore.WaitAsync(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, albumUrl);
            request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

            using var response = await httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;

            var html = await response.Content.ReadAsStringAsync(ct);
            var jsPaths = JsAssetRegex().Matches(html)
                .Select(m => m.Groups[1].Value)
                .Where(p => p.Contains("index") || p.Contains("web-client") || p.Contains("apple-music"))
                .Distinct();

            foreach (var jsPath in jsPaths)
            {
                var jsUrl = $"https://music.apple.com{jsPath}";
                using var jsResponse = await httpClient.GetAsync(jsUrl, ct);
                if (!jsResponse.IsSuccessStatusCode) continue;

                var jsText = await jsResponse.Content.ReadAsStringAsync(ct);
                var tokenMatch = JwtRegex().Match(jsText);
                if (tokenMatch.Success)
                {
                    return tokenMatch.Groups[1].Value;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Token extraction failed: {Message}", ex.Message);
            return null;
        }
        finally
        {
            _appleMusicSemaphore.Release();
        }
    }

    public async Task<AppleMusicPageParseResult> ParseAppleMusicPageAsync(AppleMusicCatalogTarget target, CancellationToken ct)
    {
        string apiUrl = $"https://amp-api.music.apple.com/v1/catalog/{target.Storefront}/{target.ResourceType}/{Uri.EscapeDataString(target.Id)}?extend=editorialVideo&platform=web";

        var (status, json) = await GetCatalogJsonAsync(apiUrl, ct);
        if (status == StaticArtworkLookupStatus.RateLimited)
        {
            return new(AppleMusicPageParseStatus.RateLimited);
        }

        if (status == StaticArtworkLookupStatus.NoMatch)
        {
            return new(AppleMusicPageParseStatus.NotFound);
        }

        if (status != StaticArtworkLookupStatus.Found)
        {
            return new(AppleMusicPageParseStatus.Error);
        }

        JsonNode? data = json?["data"]?[0];
        string? returnedId = data?["id"]?.ToString();
        string? returnedType = data?["type"]?.ToString();
        if (!string.Equals(returnedId, target.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(returnedType, target.ResourceType, StringComparison.Ordinal))
        {
            Log.Warning("Catalog response did not match the requested {ResourceType} {Id} (got {ReturnedType} {ReturnedId})",
                target.ResourceType, target.Id, returnedType, returnedId);
            return new(AppleMusicPageParseStatus.Error);
        }

        JsonNode? attrs = data?["attributes"];
        if (attrs == null)
        {
            return new(AppleMusicPageParseStatus.Error);
        }

        string artistName = attrs["artistName"]?.ToString()
                            ?? attrs["curatorName"]?.ToString()
                            ?? "Unknown Artist";
        string albumName = attrs["name"]?.ToString() ?? "Unknown Album";
        JsonNode? videos = attrs["editorialVideo"];

        return new AppleMusicPageParseResult(
            AppleMusicPageParseStatus.Success,
            videos?["motionDetailSquare"]?["video"]?.ToString(),
            videos?["motionDetailTall"]?["video"]?.ToString(),
            artistName,
            albumName,
            ParseArtworkColors(attrs["artwork"]));
    }
}