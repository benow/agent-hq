-- PostgreSQL twin of Migrations/0010_FeatureWriteups.sql. Same tables.
-- Journaled by filename in AgentHqPgSchemaVersions; never edit an applied script.

CREATE TABLE IF NOT EXISTS feature_writeups (
  id TEXT PRIMARY KEY,
  title TEXT NOT NULL,
  body TEXT NOT NULL,
  audience TEXT NOT NULL DEFAULT 'andy',
  video_key TEXT,
  video_bytes BIGINT,
  video_content_type TEXT,
  recorded_at BIGINT NOT NULL,
  published_at BIGINT,
  notified_at BIGINT,
  created_by TEXT
);
CREATE INDEX IF NOT EXISTS feature_writeups_published_idx ON feature_writeups(published_at);

CREATE TABLE IF NOT EXISTS feature_writeup_seen (
  username TEXT NOT NULL,
  writeup_id TEXT NOT NULL,
  seen_at BIGINT NOT NULL,
  PRIMARY KEY (username, writeup_id)
);

CREATE TABLE IF NOT EXISTS feature_writeup_meta (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);
