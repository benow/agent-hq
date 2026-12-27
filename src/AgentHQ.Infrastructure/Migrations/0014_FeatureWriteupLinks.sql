-- dashboard-evidence-and-filters R2: link completion write-ups to the plan they describe and
-- carry the operator-facing "how to view" line. plan_id is validated by the service (hub plans
-- and spoke projections), not a cross-provider FK.
ALTER TABLE feature_writeups ADD COLUMN plan_id TEXT;
ALTER TABLE feature_writeups ADD COLUMN how_to_view TEXT;
CREATE INDEX IF NOT EXISTS feature_writeups_plan_idx ON feature_writeups(plan_id);
