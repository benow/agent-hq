-- 0011_PlanClaimAndWriteScope.sql — agent-hq-collision-guards (R1+R2). Same rules as
-- Migrations/0013_PlanClaimAndWriteScope.sql, each dialect its own script: the live claim
-- (first writer wins; cleared on done/abandoned) and the declared write scope (JSON array of
-- repo-relative path prefixes), projected through worker_plans so spoke-owned claims stay
-- visible in the hub's lens.
ALTER TABLE plans ADD COLUMN claimed_by TEXT;
ALTER TABLE plans ADD COLUMN claimed_at BIGINT;
ALTER TABLE plans ADD COLUMN claim_worktree TEXT;
ALTER TABLE plans ADD COLUMN claim_branch TEXT;
ALTER TABLE plans ADD COLUMN write_scope TEXT;

ALTER TABLE worker_plans ADD COLUMN claimed_by TEXT;
ALTER TABLE worker_plans ADD COLUMN claimed_at BIGINT;
ALTER TABLE worker_plans ADD COLUMN claim_worktree TEXT;
ALTER TABLE worker_plans ADD COLUMN claim_branch TEXT;
ALTER TABLE worker_plans ADD COLUMN write_scope TEXT;
