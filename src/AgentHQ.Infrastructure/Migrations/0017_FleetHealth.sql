-- 0017_FleetHealth.sql — latest fleet-health report per source (get_fleet_health).
-- Same contract as Migrations.Pg/0015_FleetHealth.sql; each dialect has its own script.
-- One row per reporter source keeps the store bounded (Upsert prunes beyond 50 sources).
CREATE TABLE fleet_health_reports (
  source TEXT PRIMARY KEY,
  reported_at BIGINT NOT NULL,
  received_at BIGINT NOT NULL,
  payload TEXT NOT NULL
);

CREATE INDEX fleet_health_reports_reported_idx ON fleet_health_reports(reported_at DESC);
