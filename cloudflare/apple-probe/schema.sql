CREATE TABLE IF NOT EXISTS probes (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  at INTEGER NOT NULL,          -- unix ms
  source TEXT NOT NULL,         -- cron | manual | burst
  colo TEXT,                    -- Cloudflare data centre that ran it
  step TEXT NOT NULL,           -- token | search | album | artist
  status INTEGER,               -- HTTP status from Apple, null on network error
  ms INTEGER NOT NULL,
  detail TEXT
);
CREATE INDEX IF NOT EXISTS probes_at ON probes (at);

-- The catalog token scraped from the web player, shared by every isolate.
CREATE TABLE IF NOT EXISTS token (
  id INTEGER PRIMARY KEY CHECK (id = 1),
  value TEXT NOT NULL,
  fetched_at INTEGER NOT NULL
);
