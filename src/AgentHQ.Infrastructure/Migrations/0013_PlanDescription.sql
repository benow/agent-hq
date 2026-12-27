-- dashboard-evidence-and-filters R1: terse plan description (explicit or derived at creation).
-- worker_plans carries the same column so the description survives spoke projection snapshots.
ALTER TABLE plans ADD COLUMN description TEXT;
ALTER TABLE worker_plans ADD COLUMN description TEXT;
