-- PostgreSQL twin of Migrations/0014_FeatureWriteupLinks.sql (dashboard-evidence-and-filters R2).
ALTER TABLE feature_writeups ADD COLUMN plan_id TEXT;
ALTER TABLE feature_writeups ADD COLUMN how_to_view TEXT;
CREATE INDEX IF NOT EXISTS feature_writeups_plan_idx ON feature_writeups(plan_id);
