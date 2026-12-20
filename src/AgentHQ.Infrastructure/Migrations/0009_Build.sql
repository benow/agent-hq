-- Build-system visibility: latest collector snapshot, named step events, and HQ-local
-- build-system problems. Retention is enforced at ingest (14 days or 500 rows per step id;
-- resolved problems 30 days). Never edit this file after it has been applied.

CREATE TABLE IF NOT EXISTS build_snapshot (
  id INTEGER PRIMARY KEY CHECK (id = 1),
  payload TEXT NOT NULL,
  collected_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS build_step_events (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  step TEXT NOT NULL,
  phase TEXT NOT NULL,
  session TEXT,
  sha TEXT,
  host TEXT,
  resource TEXT,
  ts INTEGER NOT NULL,
  duration_ms INTEGER,
  skipped INTEGER NOT NULL DEFAULT 0,
  payload TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS build_step_events_step_ts_idx ON build_step_events(step, ts);
CREATE INDEX IF NOT EXISTS build_step_events_phase_idx ON build_step_events(phase, step, session);

CREATE TABLE IF NOT EXISTS build_problems (
  fingerprint TEXT PRIMARY KEY,
  title TEXT NOT NULL,
  detail TEXT NOT NULL,
  seen INTEGER NOT NULL DEFAULT 1,
  first_seen INTEGER NOT NULL,
  last_seen INTEGER NOT NULL,
  resolved_at INTEGER
);

CREATE TABLE IF NOT EXISTS build_meta (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);
