-- 0018_ReportEvidence.sql — report-evidence: identity harness (server-resolved actorHarness),
-- plans.facts_backfilled (post-done outcome facts flagged as backfill), worker_plans projection
-- of facts_backfilled + evidence_gaps, and the first-class plan_evidence_gaps table.
-- Additive; the PG twin is Migrations.Pg/0016_ReportEvidence.sql. Never edit an applied script.
ALTER TABLE identities ADD COLUMN harness TEXT;
ALTER TABLE plans ADD COLUMN facts_backfilled INTEGER NOT NULL DEFAULT 0;
ALTER TABLE worker_plans ADD COLUMN facts_backfilled INTEGER NOT NULL DEFAULT 0;
ALTER TABLE worker_plans ADD COLUMN evidence_gaps TEXT;

CREATE TABLE IF NOT EXISTS plan_evidence_gaps (
  plan_id TEXT NOT NULL,
  kind TEXT NOT NULL,
  reason TEXT NOT NULL,
  detail TEXT,
  recorded_at BIGINT NOT NULL,
  recorded_by TEXT,
  actor_harness TEXT NOT NULL DEFAULT 'unknown',
  PRIMARY KEY (plan_id, kind)
);

CREATE INDEX IF NOT EXISTS plan_evidence_gaps_plan_idx ON plan_evidence_gaps(plan_id);
