-- 0012_PlanFinishedAt.sql — activity-dashboard: when a plan entered verified/done (unix ms).
-- Backfill existing terminal rows from updated_at (the closest recorded timestamp: the old
-- schema kept no finish time). worker_plans carries the same column so a spoke's finished
-- plans keep their finish time through the snapshot projection and the hub's lens can show
-- them in the recently-finished window. Cleared when a plan leaves verified/done.
ALTER TABLE plans ADD COLUMN finished_at INTEGER;
UPDATE plans SET finished_at = updated_at
 WHERE status IN ('verified', 'done') AND finished_at IS NULL;

ALTER TABLE worker_plans ADD COLUMN finished_at INTEGER;
UPDATE worker_plans SET finished_at = updated_at
 WHERE status IN ('verified', 'done') AND finished_at IS NULL;
