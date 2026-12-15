# [<img src="AppleArt/wwwroot/assets/logo.png" width="40" alt="" style="vertical-align: middle;">](https://amaa.tromme.app) AppleArt

[![Website](https://img.shields.io/badge/Public_Instance-blue?style=for-the-badge)](https://amaa.tromme.app)
[![Build Status](https://img.shields.io/github/actions/workflow/status/sweatyeggs69/AppleArt/docker-publish.yml?style=for-the-badge)](https://github.com/sweatyeggs69/AppleArt/actions)

A lightweight tool to fetch and display Apple Music’s animated album covers (HLS/m3u8) and static album covers (1000x1000). Supports both square and tall animated variants, as well as playlist artworks. Built with .NET 10 and a minimal Tailwind CSS frontend. Powers animated artwork in [Tromme](https://github.com/sweatyeggs69/Tromme).

**Test it out:** [https://amaa.tromme.app](https://amaa.tromme.app)

## What it does
- Search: Accepts artist and album names, or Apple Music URLs, to find the corresponding animated artwork.
- Catalog: Every lookup (animated, static, artist, album details) goes through the Apple Music catalog API.
- Multiple Variants: Supports both the standard square cover and the taller variant used for lock screen & expanded artwork views.
- API: Provides a simple REST API for programmatic access to the artwork data.
- Cache: Saves results in local cache files. It only hits Apple's servers once per album.
- Web UI: Minimal page showing the most recently cached animated artwork and cache stats.

## API Reference

Base URL: https://amaa.tromme.app

**Get Artwork by Details**

```GET /api/v1/artwork/search?artist=Linkin+Park&album=Living+Things```

**Get Artwork by URL**

```GET /api/v1/artwork/url?url=https://music.apple.com/us/album/...```

**Get Static Artwork by Details**

```GET /api/v1/artwork/static/search?artist=Gorillaz&album=Plastic+Beach```

**Get Static Artwork by URL** (albums only)

```GET /api/v1/artwork/static/url?url=https://music.apple.com/us/album/...```

Both return `results`, closest album title first, each with `url` (1000x1000), `thumbnail` (600x600), `artist`, `album`, `appleMusicUrl` and `releaseDate`. Lookups go to the Apple Music catalog and are saved in the SQLite cache like animated artwork: found results are kept, no-matches expire after 30 days (exact query only), and count against the same Apple lookup limits.

**Get Artist Images**

```GET /api/v1/artwork/artist/search?artist=Gorillaz```

Same response shape (empty `album`, no `releaseDate`, plus `logo`: a transparent HEIC wordmark when Apple has one), from the Apple Music catalog, with the same caching and limits, except artist results (photo and logo) are rechecked with Apple after 30 days.

Animated artwork, static artwork, artist images and album details also return Apple Music's artwork colors: `bgColor` and `textColor1` to `textColor4`, six-digit hex without `#`, or `null` when Apple has none (and for artists without a photo). Results cached before these fields existed are fetched again on their next request.

Every lookup endpoint sends `X-AppleArt-Cache`: `hit` (answered from the cache), `miss` (asked Apple, logged as `Apple lookup <key>: <status>`) or `stale` (Apple failed or rate limited, so an expired saved answer was served).

**Get Album Details**

```GET /api/v1/album/details?id=1440935467&country=us```

The album (`title`, `artist`, `releaseDate`, `genre`, `copyright`, `artwork` at 1400x1400) and its `tracks` (`title`, `artist`, `trackNumber`, `discNumber`, `durationMs`) from the Apple Music catalog. `id` is the number at the end of an `appleMusicUrl`, `country` defaults to `us`. Saved in the SQLite cache and rechecked after 30 days (no-matches after a day); counted against the Apple lookup limits.

```GET /api/v1/album/details/batch?ids=1440935467,1440935468&country=us```

Up to 10 albums in one Apple request: `albums` (each with its `id` plus the fields above) and `notFound` (ids Apple doesn't have). Shares the same cache; one lookup permit covers the uncached ids.

**Get Song Credits**

```GET /api/v1/song/credits?artist=The+Weeknd&title=Blinding+Lights&album=After+Hours&durationMs=200040```

The credits the Apple Music web player shows for the closest matching song: `sections` (each a `title` such as "Production & Engineering" and `credits` with `name` and `roles`), plus `songId`, `title`, `artist`, `album` and `composer`. `album` and `durationMs` are optional tie-breakers. Uses the web player's catalog, not Apple's documented API, so it may change. Two Apple lookups per request (search, credits). Saved in the SQLite cache by the exact query and rechecked after 90 days (no-matches after 7).

**Get Artist Details**

```GET /api/v1/artist/details?artist=Radiohead```

The Apple Music artist that best matches the name (exact name first): `id`, `name`, `topSongs` (`title`, `album`, most popular first) and `similarArtists` (names). Two Apple lookups per request (search, artist with its top songs and similar artists views). Saved in the SQLite cache by name and rechecked after 7 days (no-matches after a day).

**Get Global History**

```GET /api/v1/artwork/history```

## Admin
Set `ADMIN_PASSWORD` to turn on the admin page at `/admin` (unset, `/admin` answers 404). It signs in with that password (5 tries a minute) and keeps a 30-day session cookie.

- **Overview:** requests, cache hit rate, Apple calls and failures since the last restart, database counts and the last 200 requests (no client addresses).
- **No Matches:** artists and albums Apple had nothing for. Retry clears the saved no-match; Link searches Apple Music (or takes a pasted artist link) and pins that artist to the name.
- **Overrides:** pinned artists (artist search and artist details for that name use the pinned Apple artist, returned under the requested name), hidden logos (by Apple artist) and blocked artwork (animated and static covers, by Apple album). Overrides apply to every response at once; pins clear the saved artist results so they are fetched again. The Tromme API Worker and the app still keep their own copies until those expire.
- **Cache:** browse, search, view and delete saved entries, or clear one artist so the next request asks Apple again.

## Origin Secret
Set `ORIGIN_SECRET` to make `/api` require a matching `X-Origin-Secret` header (the Tromme API Worker adds it). Unset, the API is open.

Every Apple catalog call is limited to `APPLE_LOOKUPS_PER_CLIENT_PER_MINUTE` (default 40) per client (`APPLE_BULK_LOOKUPS_PER_CLIENT_PER_MINUTE`, default 120, for Worker requests marked `X-Tromme-Bulk: 1`). Overall, requests relayed by the Worker share `APPLE_LOOKUPS_PER_MINUTE` (default 240) and direct callers share `APPLE_DIRECT_LOOKUPS_PER_MINUTE` (default 60). When Apple answers 429, new calls pause for 1 minute, doubling on each further 429 up to an hour, and the first success clears it. Clients are identified by `CF-Connecting-IP` when the connection comes from a local or private address (the Cloudflare tunnel), otherwise by the connecting address; `X-Forwarded-For` is ignored. Requests relayed by the Tromme API Worker all share the Worker's `CF-Connecting-IP`, so when `PROXY_SECRET` is set and a request's `X-Origin-Secret` matches it, the Worker's `X-Client-IP` header identifies the client instead. Set `PROXY_SECRET` to the Worker's `ARTWORK_ORIGIN_SECRET`; unlike `ORIGIN_SECRET`, it never blocks direct callers.

## Caching Strategy
This project is designed to be "Apple-friendly" to avoid rate limits:
1. **Edition Matching:** Searches pick the closest album title, so an exact match beats editions such as "Deluxe" or "Anniversary". Cached lookups match the normalized album name exactly.
2. Negative Artwork Caching: Albums that are confirmed to have no animated artwork are cached as NONE to prevent repeated futile scraping.
3. Negative Search Caching: If a search query returns no matches, that result is cached to avoid repeated searches for the same non-existent album.

## Legal Disclaimer
This project is for educational purposes only. It uses web scraping techniques to retrieve publicly available metadata. Please respect Apple Music's Terms of Service and use this tool responsibly.
