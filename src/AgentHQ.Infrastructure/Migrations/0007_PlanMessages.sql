-- Part 6, stage 1: plan-anchored messages — Linda's channel. A message is written at the
-- hub (API-first), routed to the owning spoke, delivered into the agent's next prompt via
-- the harness injection, and recorded as evidence in the plan's Status Log. Delivery
-- state is tracked here so nothing is lost: undelivered messages survive spoke downtime
-- (the injection happens on the spoke's next prompt, whenever that is).
CREATE TABLE plan_messages (
  id TEXT NOT NULL PRIMARY KEY,
  plan_id TEXT NOT NULL,
  repository_id TEXT NOT NULL DEFAULT '',
  author_type TEXT NOT NULL DEFAULT 'human',
  author TEXT NOT NULL DEFAULT '',
  body TEXT NOT NULL,
  created_at INTEGER NOT NULL,
  delivered_at INTEGER,
  delivered_via TEXT,
  replied_at INTEGER,
  FOREIGN KEY (plan_id) REFERENCES plans (id)
);
CREATE INDEX plan_messages_plan_idx ON plan_messages (plan_id, created_at);
CREATE INDEX plan_messages_undelivered_idx ON plan_messages (plan_id, delivered_at);
