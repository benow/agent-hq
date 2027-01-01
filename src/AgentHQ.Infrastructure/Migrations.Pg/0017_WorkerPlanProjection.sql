-- 0017_WorkerPlanProjection.sql (PostgreSQL) — twin of Migrations/0019_WorkerPlanProjection.sql.
-- Phase 2b: one nullable versioned JSON envelope per projected worker plan. The spoke-local
-- cache-of-record tables (plan_projection / plan_projection_run) are SQLite-only in v1.
ALTER TABLE worker_plans ADD COLUMN derived_projection TEXT;
