-- 0016_PlanReportMetadata.sql — plan-report-metadata (R1-R6): additive report metadata on
-- plans (title/summary/userImpact/origin/waitingOn + done-state facts), supersession edges,
-- explicit actor harness on history rows, and the same metadata projected through
-- worker_plans/worker_history so spoke plans report identically through the hub lens.
ALTER TABLE plans ADD COLUMN title TEXT;
ALTER TABLE plans ADD COLUMN summary TEXT;
ALTER TABLE plans ADD COLUMN user_impact TEXT;
ALTER TABLE plans ADD COLUMN origin TEXT;
ALTER TABLE plans ADD COLUMN waiting_on TEXT;
ALTER TABLE plans ADD COLUMN landed_sha TEXT;
ALTER TABLE plans ADD COLUMN deployed_sha TEXT;
ALTER TABLE plans ADD COLUMN deploy_run_id TEXT;
ALTER TABLE plans ADD COLUMN verified_by TEXT;
ALTER TABLE plans ADD COLUMN verified_at INTEGER;
ALTER TABLE plans ADD COLUMN done_at INTEGER;

ALTER TABLE worker_plans ADD COLUMN title TEXT;
ALTER TABLE worker_plans ADD COLUMN summary TEXT;
ALTER TABLE worker_plans ADD COLUMN user_impact TEXT;
ALTER TABLE worker_plans ADD COLUMN origin TEXT;
ALTER TABLE worker_plans ADD COLUMN waiting_on TEXT;
ALTER TABLE worker_plans ADD COLUMN landed_sha TEXT;
ALTER TABLE worker_plans ADD COLUMN deployed_sha TEXT;
ALTER TABLE worker_plans ADD COLUMN deploy_run_id TEXT;
ALTER TABLE worker_plans ADD COLUMN verified_by TEXT;
ALTER TABLE worker_plans ADD COLUMN verified_at INTEGER;
ALTER TABLE worker_plans ADD COLUMN done_at INTEGER;
ALTER TABLE worker_plans ADD COLUMN depends_on TEXT;
ALTER TABLE worker_plans ADD COLUMN unblocks TEXT;
ALTER TABLE worker_plans ADD COLUMN supersedes TEXT;
ALTER TABLE worker_plans ADD COLUMN superseded_by TEXT;

ALTER TABLE plan_status_history ADD COLUMN actor_harness TEXT NOT NULL DEFAULT 'unknown';
ALTER TABLE worker_history ADD COLUMN actor_harness TEXT NOT NULL DEFAULT 'unknown';

CREATE TABLE IF NOT EXISTS plan_supersessions (
  plan_id TEXT NOT NULL REFERENCES plans(id),
  supersedes_plan_id TEXT NOT NULL REFERENCES plans(id),
  PRIMARY KEY (plan_id, supersedes_plan_id)
);
