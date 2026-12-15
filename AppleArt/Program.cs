using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.RateLimiting;
using System.Collections.Generic;
using System.Diagnostics;
using AnimatedArtworks.Admin;
using AnimatedArtworks.Application;
using AnimatedArtworks.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Hosting.Server;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http.HttpClient", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console(
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
        theme: Serilog.Sinks.SystemConsole.Themes.AnsiConsoleTheme.Code
    )
    .CreateLogger();

try 
{
    Log.Information("Starting Artwork Finder Web API...");

    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog();

    // The JSON paths are only read once, to import the former JSON caches into the SQLite database.
    var legacyCachePath = builder.Configuration["CACHE_FILE_PATH"] ?? "cache_database.json";
    var legacyMetadataResolutionCachePath = builder.Configuration["METADATA_RESOLUTION_CACHE_FILE_PATH"] ?? "metadata_resolution_cache.json";
    var databasePath = builder.Configuration["DATABASE_FILE_PATH"]
                       ?? Path.Combine(Path.GetDirectoryName(legacyCachePath) ?? string.Empty, "cache.db");

    builder.Services.AddSingleton(_ => new SqliteDatabase(databasePath));
    builder.Services.AddSingleton(new LegacyJsonCachePaths(legacyCachePath, legacyMetadataResolutionCachePath));
    builder.Services.AddSingleton<LegacyJsonCacheImporter>();
    builder.Services.AddSingleton<ArtworkCache>();
    builder.Services.AddSingleton<MetadataResolutionCache>();
    builder.Services.AddHostedService<CacheInitializationHostedService>();

    builder.Services.AddSingleton<SystemStatusService>();
    builder.Services.AddSingleton<OverrideStore>();
    builder.Services.AddSingleton<AdminMetrics>();
    builder.Services.AddSingleton(new AdminAuth(builder.Configuration["ADMIN_PASSWORD"]));
    
    builder.Services.AddSingleton<KeyedLocker>();

    builder.Services.AddSingleton(new AppleLookupLimiter(
        perClientPerMinute: builder.Configuration.GetValue("APPLE_LOOKUPS_PER_CLIENT_PER_MINUTE", 40),
        bulkPerClientPerMinute: builder.Configuration.GetValue("APPLE_BULK_LOOKUPS_PER_CLIENT_PER_MINUTE", 120),
        relayedPerMinute: builder.Configuration.GetValue("APPLE_LOOKUPS_PER_MINUTE", 240),
        directPerMinute: builder.Configuration.GetValue("APPLE_DIRECT_LOOKUPS_PER_MINUTE", 60)));

    builder.Services.AddTransient<AppleEgressHandler>();
    builder.Services.AddHttpClient<IAppleMusicClient, AppleMusicClient>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(5);
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15");
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
    })
    .ConfigurePrimaryHttpMessageHandler(AppleEgressHandler.CreatePrimaryHandler)
    .AddHttpMessageHandler<AppleEgressHandler>();

    builder.Services.AddScoped<ArtworkService>();
    builder.Services.AddSingleton<StaticArtworkCache>();
    builder.Services.AddScoped<StaticArtworkService>();
    builder.Services.AddMemoryCache(options => options.SizeLimit = 50_000);
    builder.Services.AddSingleton<AppleResponseCache>();
    builder.Services.AddSingleton<CachedAppleLookup>();
    builder.Services.AddSingleton<AlbumDetailsService>();
    builder.Services.AddSingleton<SongCreditsService>();
    builder.Services.AddSingleton<ArtistDetailsService>();

    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowAll", policy =>
        {
            policy.AllowAnyOrigin()
                .AllowAnyMethod()
                .AllowAnyHeader();
        });
    });

    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, token) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            {
                context.HttpContext.Response.Headers["Retry-After"] = retryAfter.TotalSeconds.ToString();
            }

            context.HttpContext.Response.ContentType = "text/plain";
            await context.HttpContext.Response.WriteAsync("Too many requests. Please slow down.", token);
        };

        options.AddPolicy("ApiRateLimit", httpContext =>
        {
            return RateLimitPartition.GetFixedWindowLimiter(ClientIdentity.Resolve(httpContext), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromSeconds(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
        });

        options.AddPolicy("AdminLogin", httpContext =>
            RateLimitPartition.GetFixedWindowLimiter("admin-login|" + ClientIdentity.Resolve(httpContext), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    });

    const int MaxQueryLength = 200;

    var app = builder.Build();

    app.UseCors("AllowAll");

    AdminAuth adminAuth = app.Services.GetRequiredService<AdminAuth>();
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/admin"))
        {
            if (!adminAuth.IsEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            context.Response.Headers.CacheControl = "no-store";
        }

        await next();
    });

    app.UseDefaultFiles();
    app.UseStaticFiles();

    app.UseRateLimiter();

    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is { Count: > 0 })
        {
            Log.Information("Running on: {Addresses}", string.Join(", ", addresses));
        }
        else
        {
            Log.Information("Started, but no server addresses were available yet.");
        }
    });

    // Optional: when ORIGIN_SECRET is set, /api only answers requests carrying it (sent by api.tromme.app).
    var originSecret = Environment.GetEnvironmentVariable("ORIGIN_SECRET");
    if (!string.IsNullOrEmpty(originSecret))
    {
        byte[] originSecretBytes = Encoding.UTF8.GetBytes(originSecret);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") &&
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(context.Request.Headers["X-Origin-Secret"].ToString()), originSecretBytes))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next();
        });
    }

    AdminMetrics adminMetrics = app.Services.GetRequiredService<AdminMetrics>();
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
        {
            await next();
            return;
        }

        long started = Stopwatch.GetTimestamp();
        try
        {
            await next();
        }
        finally
        {
            adminMetrics.RecordRequest(context.Request.Path.Value ?? "", context.Request.QueryString.Value ?? "",
                context.Response.StatusCode, Stopwatch.GetElapsedTime(started), context.Response.Headers["X-AppleArt-Cache"].ToString());
        }
    });

    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            var database = context.RequestServices.GetRequiredService<SqliteDatabase>();

            if (!database.IsInitialized)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync("Cache is still initializing. Please retry shortly.");
                return;
            }

            context.RequestServices.GetRequiredService<AppleLookupLimiter>().BeginRequest(ClientIdentity.LookupClient(context));
        }

        await next();
    });
    
    app.MapGet("/api/v1/status", (HttpResponse response, [FromServices] SystemStatusService statusService, [FromServices] ArtworkCache cacheService) =>
    {
        response.Headers.CacheControl = "public, max-age=86400";
        ArtworkCacheStats stats = cacheService.GetStats();

        long totalSearches = stats.TotalSearches;
        long totalDownloads = stats.TotalDownloads;
        long totalCacheEntries = stats.TotalCacheEntries;
        long totalAnimatedEntries = stats.TotalAnimatedEntries;

        if (statusService.IsRateLimited)
        {
            return Results.Ok(new
            {
                status = "degraded",
                message = "Apple Music Rate Limit. May be unstable.",
                totalSearches,
                totalDownloads,
                totalCacheEntries,
                totalAnimatedEntries
            });
        }
        
        return Results.Ok(new
            {
                status = "operational",
                message = "System Operational",
                totalSearches,
                totalDownloads,
                totalCacheEntries,
                totalAnimatedEntries
            });
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/artwork/search", async (
        [FromQuery] string artist, 
        [FromQuery] string album, 
        [FromQuery] string? title,
        [FromServices] ArtworkService service,
        [FromServices] ILogger<Program> logger,
        [FromServices] ArtworkCache cacheService,
        [FromServices] OverrideStore overrides,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        response.Headers.CacheControl = "no-cache";
        logger.LogDebug("Incoming Request: Metadata Search -> Artist: {Artist}, Album: {Album}, Title: {Title}", 
            artist, album, title ?? "N/A");
        
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
            return Results.BadRequest("Artist and Album must be provided.");
        if (artist.Length > MaxQueryLength || album.Length > MaxQueryLength || title?.Length > MaxQueryLength)
            return Results.BadRequest("Artist, Album and Title must be 200 characters or fewer.");
        
        (ArtworkCacheEntry? entry, bool isCached) = await service.GetArtworkByDetailsAsync(artist, album, title, ct);
        if (entry == null && service.WasThrottled)
            return Throttled(response);

        if (entry != null)
        {
            SetCacheState(response, isCached ? AppleCacheState.Hit : AppleCacheState.Miss);
            cacheService.IncrementSearchCount(entry);

            if (((entry.M3u8Url != null && entry.M3u8Url != "NONE") || (entry.M3u8UrlTall != null && entry.M3u8UrlTall != "NONE")) &&
                !overrides.IsArtworkBlocked(OverrideStore.ParseAlbumId(entry.AppleMusicUrl)))
            {
                return Results.Ok(new { 
                    url = entry.M3u8Url == "NONE" ? null : entry.M3u8Url, 
                    url_tall = entry.M3u8UrlTall == "NONE" ? null : entry.M3u8UrlTall, 
                    artist = entry.Artist, 
                    album = entry.Album, 
                    bgColor = entry.Colors?.BgColor,
                    textColor1 = entry.Colors?.TextColor1,
                    textColor2 = entry.Colors?.TextColor2,
                    textColor3 = entry.Colors?.TextColor3,
                    textColor4 = entry.Colors?.TextColor4,
                    isCached 
                });
            }
        }

        return Results.NotFound(new { message = "No animated artwork found." });
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/artwork/url", async (
        [FromQuery] string url, 
        [FromServices] ArtworkService service,
        [FromServices] ILogger<Program> logger,
        [FromServices] ArtworkCache cacheService,
        [FromServices] OverrideStore overrides,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        response.Headers.CacheControl = "public, max-age=86400";
        logger.LogDebug("Incoming Request: URL Search -> {AppleMusicUrl}", url);
        
        if (!AppleMusicUrl.TryParse(url, out _))
            return Results.BadRequest("A valid Apple Music album or playlist URL must be provided.");

        var (entry, isCached) = await service.GetArtworkByUrlAsync(url, ct);
        if (entry == null && service.WasThrottled)
            return Throttled(response);

        if (entry != null)
        {
            SetCacheState(response, isCached ? AppleCacheState.Hit : AppleCacheState.Miss);
            cacheService.IncrementSearchCount(entry);
            
            if (((entry.M3u8Url != null && entry.M3u8Url != "NONE") || (entry.M3u8UrlTall != null && entry.M3u8UrlTall != "NONE")) &&
                !overrides.IsArtworkBlocked(OverrideStore.ParseAlbumId(entry.AppleMusicUrl)))
            {
                return Results.Ok(new { 
                    url = entry.M3u8Url == "NONE" ? null : entry.M3u8Url, 
                    url_tall = entry.M3u8UrlTall == "NONE" ? null : entry.M3u8UrlTall, 
                    artist = entry.Artist, 
                    album = entry.Album, 
                    bgColor = entry.Colors?.BgColor,
                    textColor1 = entry.Colors?.TextColor1,
                    textColor2 = entry.Colors?.TextColor2,
                    textColor3 = entry.Colors?.TextColor3,
                    textColor4 = entry.Colors?.TextColor4,
                    isCached 
                });
            }
        }
    
        return Results.NotFound(new { message = "No animated artwork found." });
    }).RequireRateLimiting("ApiRateLimit");
    
    app.MapGet("/api/v1/artwork/static/search", async (
        [FromQuery] string? artist,
        [FromQuery] string? album,
        [FromServices] StaticArtworkService service,
        [FromServices] OverrideStore overrides,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Static Search -> Artist: {Artist}, Album: {Album}", artist, album);

        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
            return Results.BadRequest("Artist and Album must be provided.");
        if (artist.Length > MaxQueryLength || album.Length > MaxQueryLength)
            return Results.BadRequest("Artist and Album must be 200 characters or fewer.");

        var (result, isCached) = await service.SearchAsync(artist, album, ct);
        return StaticArtworkResponse(result, isCached, response, overrides);
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/artwork/static/url", async (
        [FromQuery] string? url,
        [FromServices] StaticArtworkService service,
        [FromServices] OverrideStore overrides,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Static URL -> {AppleMusicUrl}", url);

        // Static covers are offered for albums only.
        if (!AppleMusicUrl.TryParse(url, out AppleMusicCatalogTarget target) || target.ResourceType != "albums")
            return Results.BadRequest("A valid Apple Music album URL must be provided.");

        var (result, isCached) = await service.LookupAsync(target, ct);
        return StaticArtworkResponse(result, isCached, response, overrides);
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/artwork/artist/search", async (
        [FromQuery] string? artist,
        [FromServices] StaticArtworkService service,
        [FromServices] OverrideStore overrides,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Artist Search -> Artist: {Artist}", artist);

        if (string.IsNullOrWhiteSpace(artist))
            return Results.BadRequest("Artist must be provided.");
        if (artist.Length > MaxQueryLength)
            return Results.BadRequest("Artist must be 200 characters or fewer.");

        var (result, isCached) = await service.SearchArtistAsync(artist, ct);
        return StaticArtworkResponse(result, isCached, response, overrides);
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/album/details", async (
        [FromQuery] string? id,
        [FromQuery] string? country,
        [FromServices] AlbumDetailsService service,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Album Details -> {Id} ({Country})", id, country);

        string storefront = string.IsNullOrWhiteSpace(country) ? "us" : country.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 15 || !id.All(char.IsAsciiDigit))
            return Results.BadRequest("A numeric Apple Music album id must be provided.");
        if (storefront.Length != 2 || !storefront.All(char.IsAsciiLetterLower))
            return Results.BadRequest("Country must be a two-letter storefront code.");

        var (result, cacheState) = await service.LookupAsync(id, storefront, ct);
        SetCacheState(response, cacheState);
        bool isCached = cacheState != AppleCacheState.Miss;
        switch (result.Status)
        {
            case StaticArtworkLookupStatus.Found:
                AppleAlbumDetails details = result.Details!;
                response.Headers.CacheControl = "public, max-age=86400";
                return Results.Ok(new
                {
                    title = details.Title,
                    artist = details.Artist,
                    releaseDate = details.ReleaseDate,
                    genre = details.Genre,
                    copyright = details.Copyright,
                    artwork = details.ArtworkUrl,
                    type = details.ReleaseType,
                    description = details.Description,
                    isExplicit = details.IsExplicit,
                    bgColor = details.Colors?.BgColor,
                    textColor1 = details.Colors?.TextColor1,
                    textColor2 = details.Colors?.TextColor2,
                    textColor3 = details.Colors?.TextColor3,
                    textColor4 = details.Colors?.TextColor4,
                    tracks = details.Tracks.Select(t => new
                    {
                        title = t.Title,
                        artist = t.Artist,
                        trackNumber = t.TrackNumber,
                        discNumber = t.DiscNumber,
                        durationMs = t.DurationMs,
                        isExplicit = t.IsExplicit
                    }),
                    isCached
                });
            case StaticArtworkLookupStatus.NoMatch:
                response.Headers.CacheControl = "public, max-age=3600";
                return Results.NotFound(new { message = "Album not found." });
            case StaticArtworkLookupStatus.RateLimited:
                return Throttled(response);
            default:
                response.Headers.CacheControl = "no-store";
                return Results.Problem("Apple lookup failed.", statusCode: StatusCodes.Status502BadGateway);
        }
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/album/details/batch", async (
        [FromQuery] string? ids,
        [FromQuery] string? country,
        [FromServices] AlbumDetailsService service,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Album Details Batch -> {Ids} ({Country})", ids, country);

        string storefront = string.IsNullOrWhiteSpace(country) ? "us" : country.ToLowerInvariant();
        string[] idList = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (idList.Length is 0 or > 10 || idList.Any(id => id.Length > 15 || !id.All(char.IsAsciiDigit)))
            return Results.BadRequest("Between 1 and 10 numeric Apple Music album ids must be provided.");
        if (storefront.Length != 2 || !storefront.All(char.IsAsciiLetterLower))
            return Results.BadRequest("Country must be a two-letter storefront code.");

        var (status, albums, cacheState) = await service.LookupBatchAsync(idList, storefront, ct);
        SetCacheState(response, cacheState);
        switch (status)
        {
            case StaticArtworkLookupStatus.Found:
                response.Headers.CacheControl = "public, max-age=3600";
                return Results.Ok(new
                {
                    albums = albums
                        .Where(pair => pair.Value.Status == StaticArtworkLookupStatus.Found && pair.Value.Details != null)
                        .Select(pair =>
                        {
                            AppleAlbumDetails details = pair.Value.Details!;
                            return new
                            {
                                id = pair.Key,
                                title = details.Title,
                                artist = details.Artist,
                                releaseDate = details.ReleaseDate,
                                genre = details.Genre,
                                copyright = details.Copyright,
                                artwork = details.ArtworkUrl,
                                type = details.ReleaseType,
                                description = details.Description,
                                isExplicit = details.IsExplicit,
                                bgColor = details.Colors?.BgColor,
                                textColor1 = details.Colors?.TextColor1,
                                textColor2 = details.Colors?.TextColor2,
                                textColor3 = details.Colors?.TextColor3,
                                textColor4 = details.Colors?.TextColor4,
                                tracks = details.Tracks.Select(t => new
                                {
                                    title = t.Title,
                                    artist = t.Artist,
                                    trackNumber = t.TrackNumber,
                                    discNumber = t.DiscNumber,
                                    durationMs = t.DurationMs,
                                    isExplicit = t.IsExplicit
                                })
                            };
                        }),
                    notFound = albums.Where(pair => pair.Value.Status == StaticArtworkLookupStatus.NoMatch).Select(pair => pair.Key)
                });
            case StaticArtworkLookupStatus.RateLimited:
                return Throttled(response);
            default:
                response.Headers.CacheControl = "no-store";
                return Results.Problem("Apple lookup failed.", statusCode: StatusCodes.Status502BadGateway);
        }
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/song/credits", async (
        [FromQuery] string? artist,
        [FromQuery] string? title,
        [FromQuery] string? album,
        [FromQuery] int? durationMs,
        [FromServices] SongCreditsService service,
        [FromServices] ILogger<Program> logger,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Song Credits -> Artist: {Artist}, Title: {Title}, Album: {Album}", artist, title, album);

        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            return Results.BadRequest("Artist and Title must be provided.");
        if (artist.Length > MaxQueryLength || title.Length > MaxQueryLength || album?.Length > MaxQueryLength)
            return Results.BadRequest("Artist, Title and Album must be 200 characters or fewer.");
        if (durationMs is < 0 or > 86_400_000)
            return Results.BadRequest("Duration must be between 0 and 86400000 milliseconds.");

        var (result, cacheState) = await service.LookupAsync(artist, title, string.IsNullOrWhiteSpace(album) ? null : album, durationMs, ct);
        SetCacheState(response, cacheState);
        switch (result.Status)
        {
            case StaticArtworkLookupStatus.Found:
                AppleSongCredits credits = result.Credits!;
                response.Headers.CacheControl = "public, max-age=86400";
                return Results.Ok(new
                {
                    songId = credits.SongId,
                    title = credits.Title,
                    artist = credits.Artist,
                    album = credits.Album,
                    composer = credits.Composer,
                    sections = credits.Sections.Select(section => new
                    {
                        title = section.Title,
                        credits = section.Credits.Select(credit => new { name = credit.Name, roles = credit.Roles })
                    })
                });
            case StaticArtworkLookupStatus.NoMatch:
                response.Headers.CacheControl = "public, max-age=3600";
                return Results.NotFound(new { message = "No credits found." });
            case StaticArtworkLookupStatus.RateLimited:
                return Throttled(response);
            default:
                response.Headers.CacheControl = "no-store";
                return Results.Problem("Apple lookup failed.", statusCode: StatusCodes.Status502BadGateway);
        }
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/artist/details", async (
        [FromQuery] string? artist,
        [FromServices] ArtistDetailsService service,
        [FromServices] ILogger<Program> logger,
        HttpResponse response,
        CancellationToken ct) =>
    {
        logger.LogDebug("Incoming Request: Artist Details -> Artist: {Artist}", artist);

        if (string.IsNullOrWhiteSpace(artist))
            return Results.BadRequest("Artist must be provided.");
        if (artist.Length > MaxQueryLength)
            return Results.BadRequest("Artist must be 200 characters or fewer.");

        var (result, cacheState) = await service.LookupAsync(artist, ct);
        SetCacheState(response, cacheState);
        switch (result.Status)
        {
            case StaticArtworkLookupStatus.Found:
                AppleArtistDetails details = result.Details!;
                response.Headers.CacheControl = "public, max-age=86400";
                return Results.Ok(new
                {
                    id = details.Id,
                    name = details.Name,
                    topSongs = details.TopSongs.Select(song => new { title = song.Title, album = song.Album }),
                    similarArtists = details.SimilarArtists
                });
            case StaticArtworkLookupStatus.NoMatch:
                response.Headers.CacheControl = "public, max-age=3600";
                return Results.NotFound(new { message = "Artist not found." });
            case StaticArtworkLookupStatus.RateLimited:
                return Throttled(response);
            default:
                response.Headers.CacheControl = "no-store";
                return Results.Problem("Apple lookup failed.", statusCode: StatusCodes.Status502BadGateway);
        }
    }).RequireRateLimiting("ApiRateLimit");

    app.MapGet("/api/v1/artwork/history", (HttpResponse response, [FromServices] ArtworkCache cache, [FromServices] OverrideStore overrides) =>
    {
        response.Headers.CacheControl = "public, max-age=86400";
        var recent = cache.GetRecentSearches(18)
            .Where(x => !overrides.IsArtworkBlocked(OverrideStore.ParseAlbumId(x.AppleMusicUrl)))
            .Select(x => new 
        {
            artist = x.Artist,
            album = x.Album,
            url = x.M3u8Url == "NONE" ? null : x.M3u8Url,
            url_tall = x.M3u8UrlTall == "NONE" ? null : x.M3u8UrlTall,
            fetchedAt = x.LastFetched
        });
    
        return Results.Ok(recent);
    }).RequireRateLimiting("ApiRateLimit");

    app.MapAdmin();

    app.Run();

    static IResult StaticArtworkResponse(StaticArtworkLookupResult result, bool isCached, HttpResponse response, OverrideStore overrides)
    {
        List<StaticArtwork> artworks = (result.Artworks ?? [])
            .Where(a => !overrides.IsArtworkBlocked(OverrideStore.ParseAlbumId(a.AppleMusicUrl)))
            .Select(a => a.LogoUrl != null && overrides.IsLogoHidden(OverrideStore.ParseArtistId(a.AppleMusicUrl)) ? a with { LogoUrl = null } : a)
            .ToList();
        if (result.Status == StaticArtworkLookupStatus.Found && artworks.Count == 0)
        {
            result = new StaticArtworkLookupResult(StaticArtworkLookupStatus.NoMatch);
        }
        if (result.Status is StaticArtworkLookupStatus.Found or StaticArtworkLookupStatus.NoMatch)
        {
            SetCacheState(response, isCached ? AppleCacheState.Hit : AppleCacheState.Miss);
        }

        switch (result.Status)
        {
            case StaticArtworkLookupStatus.Found:
                response.Headers.CacheControl = "public, max-age=86400";
                return Results.Ok(new
                {
                    results = artworks.Select(a => new
                    {
                        artist = a.Artist,
                        album = a.Album,
                        url = a.Url,
                        thumbnail = a.ThumbnailUrl,
                        appleMusicUrl = a.AppleMusicUrl,
                        releaseDate = a.ReleaseDate,
                        logo = a.LogoUrl,
                        type = a.ReleaseType,
                        isExplicit = a.IsExplicit,
                        description = a.Description,
                        genre = a.Genre,
                        bgColor = a.Colors?.BgColor,
                        textColor1 = a.Colors?.TextColor1,
                        textColor2 = a.Colors?.TextColor2,
                        textColor3 = a.Colors?.TextColor3,
                        textColor4 = a.Colors?.TextColor4,
                        albums = a.Albums
                    }),
                    isCached
                });
            case StaticArtworkLookupStatus.NoMatch:
                response.Headers.CacheControl = "public, max-age=3600";
                return Results.NotFound(new { message = "No artwork found." });
            case StaticArtworkLookupStatus.RateLimited:
                return Throttled(response);
            default:
                response.Headers.CacheControl = "no-store";
                return Results.Problem("Apple lookup failed.", statusCode: StatusCodes.Status502BadGateway);
        }
    }

    // hit: answered from the database; stale: Apple failed, so an expired row was served; miss: asked Apple.
    static void SetCacheState(HttpResponse response, AppleCacheState state) =>
        response.Headers["X-AppleArt-Cache"] = state.ToString().ToLowerInvariant();

    static IResult Throttled(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.RetryAfter = "60";
        return Results.Text("Too many new lookups. Please slow down.", "text/plain", statusCode: StatusCodes.Status429TooManyRequests);
    }
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

