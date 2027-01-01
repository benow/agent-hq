-- 0019_WorkerPlanProjection.sql — Phase 2b projection transport/store slice.
-- Additive: one versioned JSON envelope per projected worker plan (NULL = no derived data),
-- plus the spoke-local cache-of-record tables for the last-good engine run.
-- The PostgreSQL twin is Migrations.Pg/0017_WorkerPlanProjection.sql (hub column only;
-- Phase 2 spokes run SQLite, so the cache tables are SQLite-only). Never edit an applied script.
ALTER TABLE worker_plans ADD COLUMN derived_projection TEXT;

CREATE TABLE IF NOT EXISTS plan_projection (
  repository_id TEXT NOT NULL,
  plan_id TEXT NOT NULL,
  plan_file TEXT NOT NULL DEFAULT '',
  projection_json TEXT NOT NULL,
  updated_at BIGINT NOT NULL,
  PRIMARY KEY (repository_id, plan_id)
);

CREATE INDEX IF NOT EXISTS plan_projection_repo_file_idx ON plan_projection(repository_id, plan_file);

CREATE TABLE IF NOT EXISTS plan_projection_run (
  repository_id TEXT PRIMARY KEY,
  contract_version INTEGER NOT NULL,
  last_attempt_at TEXT NOT NULL DEFAULT '',
  last_success_at TEXT NOT NULL DEFAULT '',
  last_engine_head TEXT NOT NULL DEFAULT '',
  last_fetch_state TEXT NOT NULL DEFAULT '',
  last_ok INTEGER NOT NULL DEFAULT 0,
  last_error TEXT NOT NULL DEFAULT '',
  updated_at BIGINT NOT NULL
);
