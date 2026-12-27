-- 0013_PlanClaimAndWriteScope.sql — agent-hq-collision-guards (R1+R2): who is implementing a
-- plan, and which paths it declared it will touch. claimed_by/claimed_at/claim_worktree/
-- claim_branch record the live claim (first writer wins at claim time; cleared automatically
-- when a plan enters done or abandoned); write_scope is a JSON array of repo-relative path
-- prefixes (Core WriteScope serializes the canonical form). worker_plans carries the same
-- columns so a spoke's claims and scopes survive the snapshot projection and the hub's lens
-- shows them on the board.
ALTER TABLE plans ADD COLUMN claimed_by TEXT;
ALTER TABLE plans ADD COLUMN claimed_at INTEGER;
ALTER TABLE plans ADD COLUMN claim_worktree TEXT;
ALTER TABLE plans ADD COLUMN claim_branch TEXT;
ALTER TABLE plans ADD COLUMN write_scope TEXT;

ALTER TABLE worker_plans ADD COLUMN claimed_by TEXT;
ALTER TABLE worker_plans ADD COLUMN claimed_at INTEGER;
ALTER TABLE worker_plans ADD COLUMN claim_worktree TEXT;
ALTER TABLE worker_plans ADD COLUMN claim_branch TEXT;
ALTER TABLE worker_plans ADD COLUMN write_scope TEXT;
