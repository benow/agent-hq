-- Feature summary write-ups, per-account seen rows, and sweep metadata.
-- Videos live on disk under $AGENTHQ_DATA/feature-videos, not in this schema.
-- Never edit this file after it has been applied.

CREATE TABLE IF NOT EXISTS feature_writeups (
  id TEXT PRIMARY KEY,
  title TEXT NOT NULL,
  body TEXT NOT NULL,
  audience TEXT NOT NULL DEFAULT 'andy',
  video_key TEXT,
  video_bytes INTEGER,
  video_content_type TEXT,
  recorded_at INTEGER NOT NULL,
  published_at INTEGER,
  notified_at INTEGER,
  created_by TEXT
);
CREATE INDEX IF NOT EXISTS feature_writeups_published_idx ON feature_writeups(published_at);

CREATE TABLE IF NOT EXISTS feature_writeup_seen (
  username TEXT NOT NULL,
  writeup_id TEXT NOT NULL,
  seen_at INTEGER NOT NULL,
  PRIMARY KEY (username, writeup_id)
);

CREATE TABLE IF NOT EXISTS feature_writeup_meta (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);
