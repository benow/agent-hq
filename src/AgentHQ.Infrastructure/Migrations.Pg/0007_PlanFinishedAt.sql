-- 0007_PlanFinishedAt.sql — activity-dashboard: when a plan entered verified/done (unix ms).
-- Same rules as Migrations/0009_PlanFinishedAt.sql, each dialect its own script: backfill
-- existing terminal rows from updated_at, and project the column through worker_plans so
-- spoke-owned finished plans keep their finish time in the fleet lens.
ALTER TABLE plans ADD COLUMN finished_at BIGINT;
UPDATE plans SET finished_at = updated_at
 WHERE status IN ('verified', 'done') AND finished_at IS NULL;

ALTER TABLE worker_plans ADD COLUMN finished_at BIGINT;
UPDATE worker_plans SET finished_at = updated_at
 WHERE status IN ('verified', 'done') AND finished_at IS NULL;
