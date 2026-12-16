// Test Worker: can AppleArt's Apple Music calls run from Cloudflare?
// It repeats the container's own steps (scrape the catalog token from the web player,
// then catalog search, album with editorialVideo, artist search) and records each
// HTTP status and timing in D1, from a cron and on demand.

const BROWSER_UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
const API_UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";
const TOKEN_LIFETIME_MS = 6 * 60 * 60 * 1000; // same as the container
const MAX_BURST = 40;                          // the container's default per-client limit per minute

// Rotate through a few queries so the cron does not ask Apple the same thing every time.
const QUERIES = [
  { artist: "Linkin Park", album: "Living Things" },
  { artist: "Gorillaz", album: "Plastic Beach" },
  { artist: "Taylor Swift", album: "Midnights" },
  { artist: "Billie Eilish", album: "Hit Me Hard and Soft" },
  { artist: "Kendrick Lamar", album: "GNX" },
];

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === "/") {
      return json(await summary(env));
    }

    if (url.pathname === "/probe" || url.pathname === "/burst") {
      if (env.PROBE_KEY && url.searchParams.get("key") !== env.PROBE_KEY) {
        return json({ error: "missing or wrong key" }, 401);
      }
      const colo = request.cf?.colo ?? null;
      if (url.pathname === "/probe") {
        return json(await runProbe(env, "manual", colo, url.searchParams.get("fresh") === "1"));
      }
      const n = Math.min(Math.max(parseInt(url.searchParams.get("n") ?? "10", 10) || 10, 1), MAX_BURST);
      return json(await runBurst(env, colo, n));
    }

    return json({ error: "not found" }, 404);
  },

  async scheduled(_event, env, ctx) {
    ctx.waitUntil(runProbe(env, "cron", null, false));
  },
};

// ---------- probes ----------

async function runProbe(env, source, colo, forceFreshToken) {
  colo ??= await currentColo();
  const log = new ProbeLog(env, source, colo);
  const q = QUERIES[Math.floor(Date.now() / (15 * 60 * 1000)) % QUERIES.length];

  const token = await getToken(env, log, forceFreshToken);
  if (!token) {
    await log.flush();
    return { colo, query: q, steps: log.rows };
  }

  // 1. Album search, as GetAppleMusicUrlViaWebSearchAsync / SearchStaticArtworkAsync do.
  const search = await catalog(env, log, "search", token,
    `https://amp-api.music.apple.com/v1/catalog/us/search?term=${encodeURIComponent(`${q.artist} ${q.album}`)}&types=albums&limit=25&platform=web`);
  const albums = search.json?.results?.albums?.data ?? [];
  const best = albums.find(a => a.attributes?.name?.toLowerCase() === q.album.toLowerCase()) ?? albums[0];

  // 2. The album with editorialVideo, as ParseAppleMusicPageAsync does for animated artwork.
  if (best?.id) {
    await catalog(env, log, "album", token,
      `https://amp-api.music.apple.com/v1/catalog/us/albums/${best.id}?extend=editorialVideo&platform=web`,
      j => {
        const v = j?.data?.[0]?.attributes?.editorialVideo;
        return v ? `animated: ${Object.keys(v).join(",")}` : "no animated artwork";
      });
  }

  // 3. Artist search, as the artist image lookup does.
  await catalog(env, log, "artist", token,
    `https://amp-api.music.apple.com/v1/catalog/us/search?term=${encodeURIComponent(q.artist)}&types=artists&limit=5&platform=web`);

  await log.flush();
  return { colo, query: q, steps: log.rows };
}

// n searches back to back, to see whether Apple pushes back sooner from Cloudflare.
async function runBurst(env, colo, n) {
  const log = new ProbeLog(env, "burst", colo ?? await currentColo());
  const token = await getToken(env, log, false);
  if (token) {
    for (let i = 0; i < n; i++) {
      const q = QUERIES[i % QUERIES.length];
      const r = await catalog(env, log, "search", token,
        `https://amp-api.music.apple.com/v1/catalog/us/search?term=${encodeURIComponent(`${q.artist} ${q.album}`)}&types=albums&limit=25&platform=web`);
      if (r.status === 429 || r.status === 403) break; // stop as soon as Apple objects
    }
  }
  await log.flush();
  const counts = {};
  for (const row of log.rows) counts[`${row.step} ${row.status}`] = (counts[`${row.step} ${row.status}`] ?? 0) + 1;
  return { colo: log.colo, requested: n, counts, steps: log.rows };
}

// ---------- Apple calls ----------

async function getToken(env, log, forceFresh) {
  if (!forceFresh) {
    const row = await env.DB.prepare("SELECT value, fetched_at FROM token WHERE id = 1").first();
    if (row && Date.now() - row.fetched_at < TOKEN_LIFETIME_MS) {
      return row.value;
    }
  }

  const started = Date.now();
  try {
    const page = await fetch("https://music.apple.com/us/browse", { headers: { "User-Agent": BROWSER_UA } });
    if (!page.ok) {
      log.add("token", page.status, started, "web player page refused");
      return null;
    }
    const html = await page.text();
    const paths = [...new Set([...html.matchAll(/(\/assets\/[^"]+\.js)/gi)].map(m => m[1]))]
      .filter(p => p.includes("index") || p.includes("web-client") || p.includes("apple-music"));

    for (const path of paths) {
      const js = await fetch(`https://music.apple.com${path}`, { headers: { "User-Agent": BROWSER_UA } });
      if (!js.ok) continue;
      const m = (await js.text()).match(/["'](eyJ[A-Za-z0-9\-_=]+\.[A-Za-z0-9\-_=]+\.[A-Za-z0-9\-_=]+)["']/);
      if (m) {
        await env.DB.prepare("INSERT INTO token (id, value, fetched_at) VALUES (1, ?1, ?2) ON CONFLICT(id) DO UPDATE SET value = ?1, fetched_at = ?2")
          .bind(m[1], Date.now()).run();
        log.add("token", 200, started, `fresh, from ${path}`);
        return m[1];
      }
    }
    log.add("token", page.status, started, `no token in ${paths.length} script(s)`);
    return null;
  } catch (e) {
    log.add("token", null, started, String(e));
    return null;
  }
}

async function catalog(env, log, step, token, apiUrl, describe) {
  apiUrl += "&l=en-US";
  const started = Date.now();
  try {
    let res = await appleGet(apiUrl, token);
    if (res.status === 401 || res.status === 403) {
      // The container refreshes a rejected token once; do the same.
      const fresh = await getToken(env, log, true);
      if (fresh) res = await appleGet(apiUrl, fresh);
    }
    let body = null;
    if (res.ok) body = await res.json();
    const detail = res.ok
      ? (describe ? describe(body) : `${countResults(body)} result(s)`)
      : `${res.headers.get("retry-after") ? `retry-after ${res.headers.get("retry-after")}` : ""}`.trim() || null;
    log.add(step, res.status, started, detail);
    return { status: res.status, json: body };
  } catch (e) {
    log.add(step, null, started, String(e));
    return { status: null, json: null };
  }
}

function appleGet(apiUrl, token) {
  return fetch(apiUrl, {
    headers: {
      Authorization: `Bearer ${token}`,
      Origin: "https://music.apple.com",
      "User-Agent": API_UA,
    },
  });
}

function countResults(body) {
  const r = body?.results ?? {};
  return Object.values(r).reduce((n, v) => n + (v?.data?.length ?? 0), 0);
}

// The cron has no request, so ask Cloudflare which data centre we are in.
async function currentColo() {
  try {
    const t = await (await fetch("https://www.cloudflare.com/cdn-cgi/trace")).text();
    return t.match(/^colo=(.+)$/m)?.[1] ?? null;
  } catch {
    return null;
  }
}

// ---------- recording ----------

class ProbeLog {
  constructor(env, source, colo) {
    this.env = env;
    this.source = source;
    this.colo = colo;
    this.rows = [];
  }
  add(step, status, started, detail) {
    this.rows.push({ step, status, ms: Date.now() - started, detail: detail ?? null });
  }
  async flush() {
    if (!this.rows.length) return;
    const now = Date.now();
    const stmt = this.env.DB.prepare("INSERT INTO probes (at, source, colo, step, status, ms, detail) VALUES (?, ?, ?, ?, ?, ?, ?)");
    await this.env.DB.batch(this.rows.map(r => stmt.bind(now, this.source, this.colo, r.step, r.status, r.ms, r.detail)));
  }
}

async function summary(env) {
  const since = Date.now() - 24 * 60 * 60 * 1000;
  const byStatus = await env.DB.prepare(
    "SELECT step, status, COUNT(*) AS n, CAST(AVG(ms) AS INTEGER) AS avg_ms FROM probes WHERE at >= ? GROUP BY step, status ORDER BY step, status"
  ).bind(since).all();
  const recent = await env.DB.prepare(
    "SELECT datetime(at / 1000, 'unixepoch') AS at_utc, source, colo, step, status, ms, detail FROM probes ORDER BY id DESC LIMIT 30"
  ).all();
  const first = await env.DB.prepare("SELECT datetime(MIN(at) / 1000, 'unixepoch') AS t FROM probes").first();
  return { since_utc: first?.t ?? null, last_24h: byStatus.results, recent: recent.results };
}

function json(body, status = 200) {
  return new Response(JSON.stringify(body, null, 2), {
    status,
    headers: { "content-type": "application/json; charset=utf-8" },
  });
}
