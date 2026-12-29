-- 0015_FleetHealth.sql (PostgreSQL) — latest fleet-health report per source
-- (get_fleet_health). Same rules as the SQLite 0017 script; one row per reporter source,
-- Upsert prunes beyond 50 sources. Journaled by filename; never edit an applied script.
CREATE TABLE fleet_health_reports (
  source TEXT PRIMARY KEY,
  reported_at BIGINT NOT NULL,
  received_at BIGINT NOT NULL,
  payload TEXT NOT NULL
);

CREATE INDEX fleet_health_reports_reported_idx ON fleet_health_reports(reported_at DESC);
