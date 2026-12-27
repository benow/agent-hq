-- PostgreSQL twin of Migrations/0013_PlanDescription.sql (dashboard-evidence-and-filters R1).
ALTER TABLE plans ADD COLUMN description TEXT;
ALTER TABLE worker_plans ADD COLUMN description TEXT;
