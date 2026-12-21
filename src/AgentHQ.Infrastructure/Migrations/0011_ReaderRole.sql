-- 0011_ReaderRole.sql (SQLite) — add identity role `reader` (read-only MCP).
-- Never edit 0004_Auth.sql: that script is already journaled. SQLite cannot ALTER
-- a CHECK, so rebuild identities and auth_tokens. Child table drops first so
-- foreign keys stay valid without toggling PRAGMA foreign_keys (a no-op inside
-- a DbUp transaction).

CREATE TABLE identities_new (
  id TEXT PRIMARY KEY,
  username TEXT NOT NULL UNIQUE,
  role TEXT NOT NULL CHECK (role IN ('admin','agent','worker','ci','reader')),
  password_hash TEXT NOT NULL,
  created_at BIGINT NOT NULL
);
INSERT INTO identities_new (id, username, role, password_hash, created_at)
  SELECT id, username, role, password_hash, created_at FROM identities;

CREATE TABLE auth_tokens_new (
  id TEXT PRIMARY KEY,
  identity_id TEXT NOT NULL REFERENCES identities_new(id),
  token_hash TEXT NOT NULL UNIQUE,
  label TEXT,
  created_at BIGINT NOT NULL,
  revoked_at BIGINT
);
INSERT INTO auth_tokens_new (id, identity_id, token_hash, label, created_at, revoked_at)
  SELECT id, identity_id, token_hash, label, created_at, revoked_at FROM auth_tokens;

DROP TABLE auth_tokens;
DROP TABLE identities;
ALTER TABLE identities_new RENAME TO identities;
ALTER TABLE auth_tokens_new RENAME TO auth_tokens;
