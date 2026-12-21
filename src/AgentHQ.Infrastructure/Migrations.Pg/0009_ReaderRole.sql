-- 0009_ReaderRole.sql (PostgreSQL) — add identity role `reader` (read-only MCP).
-- Never edit 0002_Auth.sql: that script is already journaled. Drop the original
-- CHECK by its Postgres default name, then add the five-role CHECK.
-- Journaled by filename in AgentHqPgSchemaVersions.

ALTER TABLE identities DROP CONSTRAINT identities_role_check;
ALTER TABLE identities ADD CONSTRAINT identities_role_check
  CHECK (role IN ('admin','agent','worker','ci','reader'));
