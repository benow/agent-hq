-- PostgreSQL twin of Migrations/0009_Build.sql. Same tables and retention contract.
-- Journaled by filename in AgentHqPgSchemaVersions; never edit an applied script.

CREATE TABLE IF NOT EXISTS build_snapshot (
  id INTEGER PRIMARY KEY CHECK (id = 1),
  payload TEXT NOT NULL,
  collected_at BIGINT NOT NULL
);

CREATE TABLE IF NOT EXISTS build_step_events (
  id BIGSERIAL PRIMARY KEY,
  step TEXT NOT NULL,
  phase TEXT NOT NULL,
  session TEXT,
  sha TEXT,
  host TEXT,
  resource TEXT,
  ts BIGINT NOT NULL,
  duration_ms BIGINT,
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
  first_seen BIGINT NOT NULL,
  last_seen BIGINT NOT NULL,
  resolved_at BIGINT
);

CREATE TABLE IF NOT EXISTS build_meta (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);
