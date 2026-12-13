-- Part 6, stage 1 (PostgreSQL twin of Migrations/0007_PlanMessages.sql): plan-anchored
-- messages — hub-side store, routed to the owning spoke, delivered via harness injection,
-- evidence in the plan's Status Log.
CREATE TABLE plan_messages (
  id TEXT NOT NULL PRIMARY KEY,
  plan_id TEXT NOT NULL,
  repository_id TEXT NOT NULL DEFAULT '',
  author_type TEXT NOT NULL DEFAULT 'human',
  author TEXT NOT NULL DEFAULT '',
  body TEXT NOT NULL,
  created_at BIGINT NOT NULL,
  delivered_at BIGINT,
  delivered_via TEXT,
  replied_at BIGINT,
  FOREIGN KEY (plan_id) REFERENCES plans (id)
);
CREATE INDEX plan_messages_plan_idx ON plan_messages (plan_id, created_at);
CREATE INDEX plan_messages_undelivered_idx ON plan_messages (plan_id, delivered_at);
