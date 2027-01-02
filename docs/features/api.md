# API reference

JSON is camelCase; null fields are omitted. Requests arriving on **loopback are trusted** — no
credentials (the dormant legacy ZCode hook endpoint keeps its no-token contract; the installed hook
entry is removed in v6). The live hub container publishes
`:5317`; a host curl to `127.0.0.1:5317` arrives from the Docker bridge, so that published
port is **not** loopback-trusted. Everything else — the LAN bind, the published port, the
external MCP point — requires a **bearer token or session cookie on every route**: REST, SSE,
MCP and the static UI. See [Authentication](#authentication).

Conventions used below:

- **IDs** — a plan id is a GUID; a repository id is the slug of its absolute root path. Wherever a
  repository is accepted, its full root path is accepted too.
- **Times** — ISO-8601 with offset in responses; integer epoch milliseconds in the database.
- **Status codes** — `400` malformed or unknown values, `401` missing/invalid credentials or bad
  login, `403` an authenticated role not permitted on the route, `404` unknown plan, `422` a rule
  refused the request (the body says which: `{"ok":false,"error":"…"}`), `429` login rate limit.

## Authentication

Name/password identities, per the recorded simplification. Passwords are PBKDF2 hashes
(210k iterations, per-user salt); bearer tokens are random 256-bit values stored **hashed**;
revocable individually and per identity. No expiry by default — a LAN with a handful of named
principals; revisited if exposure widens beyond the external MCP point.

### Roles (not scopes)

| Role | Gets |
|---|---|
| `admin` | Everything, including identity management |
| `agent` | Reads, plan commands, exchange, MCP — the Linda (project-manager) role |
| `reader` | MCP read catalog only (status and diagnosis). No plan writes, no REST board, no identity admin |
| `worker` | The spoke endpoints only (they arrive with the spoke part; nothing yet) |
| `ci` | The hook ingest endpoint only |

Loopback requests carry full trust regardless of identities.

**Actor harness (server-side).** Every write resolves its `actorHarness` from the caller, never
from a request field: cookie session → `human`; bearer token → the identity's `harness` if set,
else its username; loopback hook-feed session → the mirrored session's provider (`zcode`);
loopback with no session → `local`. A `harness` property sent in a REST/MCP request is ignored
(accepted for backward compatibility); new writes never store `unknown`, which survives only on
legacy rows. An identity's harness is read on each request, so changing it takes effect for
existing tokens.

**Cookie = `human` is transport-based, not identity-bound.** A valid token presented in the
`agent_hq_token` cookie resolves as `human` regardless of the identity's configured harness,
while the same token sent as a bearer resolves as the identity's harness/username. The perimeter
is the trusted LAN (plus the paired edge); use distinct identities/harnesses for attribution
when a token may travel in both forms, and do not treat the cookie/bearer distinction as a
security boundary.

### `POST /auth/login`

```json
{"username": "linda", "password": "…", "grant": "token"}
```

- `grant: "token"` (default) → `{"ok":true,"token":"…","identity":{"username","role","harness","resolvedHarness"}}` — for
  API/MCP clients, spokes and CI. Send as `Authorization: Bearer <token>`. `harness` is the
  identity's configured harness (empty when unset); `resolvedHarness` is what the server will
  stamp on writes (`harness` else the username).
- `grant: "cookie"` → `Set-Cookie: agent_hq_token=…; HttpOnly; SameSite=Lax` and no token in the
  body — for the browser; the EventSource SSE reconnect keeps working, and there are no
  query-string tokens (they leak into logs). Its `identity` block carries `harness` (the
  identity's stored value) and `resolvedHarness: "human"`, matching the write-time rule for a
  cookie credential. Login accepts `identity.harness` + `resolvedHarness` on both grants: for a
  token grant `resolvedHarness` is the identity harness else username (the token write rule);
  for a cookie grant it is always `human`.

Failures: `401 {"ok":false,"error":"bad_credentials"}`; after repeated failures from one source,
`429 {"ok":false,"error":"rate_limited"}` (five failures in ten minutes arms a five-minute
backoff per source). Every login, failure, rate-limit and denial writes an `auth_audit` row and a
log line with `Subsystem: auth`.

### `POST /auth/logout`

Revokes the presented credential (cookie or bearer). `422` on loopback (no token to revoke).

### Identity management (admin only)

- `GET /auth/identities` — list; each row carries `harness` (`""` when unset).
- `POST /auth/identities` `{"username","password","role","harness"}` → `201`; `422` on a taken
  username, an unknown role, or an invalid harness (trimmed/lowercased, ≤ 40 chars; `""` or
  `"unknown"` clears it to unset).
- `PATCH /auth/identities/{username}` `{"harness": "dsh"}` — set/clear the identity's harness
  (`""` clears; `404` unknown identity; `422` missing/invalid harness); returns
  `{ok, id, username, role, harness}` and audits `harness_updated`.
- `DELETE /auth/identities/{username}` — deletes the identity and its tokens (audit rows kept).
- `POST /auth/identities/{username}/revoke-tokens` — revoke every live token of one identity.
- `POST /auth/tokens/{id}/revoke` — revoke one token (`404` unknown).

Bootstrap: on first start with `AGENTHQ_ADMIN_USER` and `AGENTHQ_ADMIN_PASSWORD` set, the admin
identity is created before the port opens. Later starts with the same variables warn and ignore
(bootstrap is first-start only; to change the password, delete and recreate the identity).

### External access point (Linda V1)

Requests through the trusted edge proxy (identified by the `X-AgentHQ-Edge` secret header,
`AGENTHQ_EDGE_TOKEN`) are restricted to `POST /auth/login` and `/mcp`. **Every other path
answers `404`, never `401`** — a remote caller must not be able to confirm which surfaces exist.
After the bearer resolves, the edge still applies `AuthPolicy`: a `worker` or `ci` token on
edge `/mcp` is `403`. A `reader` token may call `/mcp`. The UI and everything else stay
LAN-only, permanently. Standing the edge up is a recorded security decision — see
[Operations](../operations.md#identities-and-authentication). The household public door
exposes `/hq/auth/login` and `/hq/mcp` on `home.benow.ca` (rewritten to these hub paths);
unprefixed `/mcp` on that door stays 404.

### MCP

MCP requires the `reader`, `agent`, or `admin` role. A `reader` principal's `tools/list`
returns only the read catalog (`get_overview`, `list_plans`, `read_plan`, `get_events`,
`list_repositories`, `list_lessons`, `get_guide`, `get_build_status`, `list_build_problems`,
`list_sessions`, `get_session_digest`, `get_session_messages`, `feature_writeup_list_unseen`,
`exchange_list_open`, `get_daily_digest`). `tools/call` of any other name is refused and logged. A tool call by
an authenticated identity records that identity as the actor in what the tool writes (plan
history, exchange rows) — attribution parity with sessions.

## Health and overview

### `GET /health`

```json
{"status":"ok","provider":"zcode","providerSchema":"ok","providerDetail":"schema version 24"}
```

`providerSchema` is `ok`, `schema-ahead` or `missing` and describes only the optional
worker-agent integration; the service is healthy in all three cases. Health also reports
`build.lastPruneAt` and row counts so a prune that stops is visible. Health also reports
`featureVideos` (directory, bytes, last sweep, alarm). See [Feature summary](feature-summary.md).

### `GET /overview`

One-call operational picture: `repositories`, `plans` grouped by status (rows carry `title`,
`summary`, `userImpact`, `origin`, `waitingOn`, `blockedReason`, done-state facts,
`factsBackfilled`, `evidenceGaps`/`hasEvidenceGap`), `blocked`
(with `blockedReason`/`waitingOn`), a `waitingOn` count summary (`andy`/`agent`/`external`),
`verificationQueue`, `recentSessions`, `lastEventSeq`. `recentSessions` is the
sessions registry: hub and spoke sessions merged into one recency-ordered list capped at
15, each entry `externalId`, `title`, `worker` (spokes), `repository`, `updated`,
`started`, `status` (active = touched within 30 minutes, else idle; hub entries also
`archived`/`deleted`), `taskType`, `lastOutcome`, and `planSlug` when the session is a
plan's session of record (joined from the plan side). Overview also includes `build`
(same payload as `GET /build/status`).

### Build system

| Route | Role | Purpose |
|---|---|---|
| `POST /build/snapshot` | `agent` or `admin` (loopback synthetic admin) | Collector snapshot: named lease stores including `uat-it` and `uat-it-2`, plus UAT slots `nastv-it` and `nastv-it-2`. Worker and `ci` are refused. |
| `POST /build/events` | `agent` or `admin` | One named step event (`start`/`end`/`fail`, `durationMs` on end/fail, optional `skipped`). `build-events/v2` may also carry `eventId`, `operationId`, `attempt`, `owner`, `plan`, `stage`, `sha`. Duplicate `eventId` is ignored. Legacy rows are stored `incomplete`. |
| `GET /build/status` | authenticated read | Holders, stack, current step, recent durations, open problems, `collectedAt`, and `diagnosis` (stale/unknown, paused, quarantined, already pushed / deployment outstanding, pending delivery, leftover testdb owners, retained demo age, heartbeat). |
| `GET /build/problems` | authenticated read | Open build-system problems. |

Slow-step rule: median of the last 8 successful durations of that step id; skipped and failed samples do not enter the norm; fewer than 3 successful samples records the duration and files nothing; slow when `durationMs > max(1.5 × median, median + 60000)`. Unauthenticated `POST /build/events` on a non-loopback/published port returns 401. A worker bearer returns 403.

Open starts with an `operationId` pair on that id. A terminal close keeps the attempt closed even when an older start is ingested later. Legacy starts without an operation id still pair FIFO on **step + session + resource** (empty resource pairs with empty). One later `end`/`fail` retires the oldest unmatched start of that key; a later end on resource B does not close a start on resource A. A `lease-wait` younger than 5400 s stays a waiter even when the latest snapshot shows that session does not hold the resource. An unmatched start of any step older than 5400 s is not a waiter, not `currentStep`, and not an in-progress slow sample. A snapshot holder with the same session and resource closes a leftover `lease-acquire` even when `pidAlive` is false. Holder-close does not apply to `lease-refresh` or `lease-release`. `currentStep` remains the newest live open start. `recentSteps` rows include `resource` (empty string when the event has none), `startedAt`/`endedAt` when known, and `incomplete` for legacy rows. `get_events` `build.step` is appended for start, end and fail. Two or more open starts of the same step past the slow rule open `build/{step}/repeated-stall`. `lease-refresh` and `lease-release` are ordinary step ids. An in-progress `build/{step}/slow` row resolves when no remaining open start of that step is past the slow rule; a finished slow end stays until triage.

## Activity dashboard

### `GET /dashboard`

The fleet-wide activity snapshot (hub rows + spoke projections), camelCase JSON, same auth as
every other read route.

| Parameter | Effect |
|---|---|
| `finishedMinutes` | Rolling recently-finished window in minutes. Default `30`; clamped `1..10080` |
| `windowDays` | Deprecated legacy days input (default `7`, valid `1..365`; out of range `400 {"ok":false,"error":"…"}`) used only for the `finishedInWindow` count; `recentlyFinished` is always the `finishedMinutes` window |

Response: `{ windowDays, finishedMinutes, finishedInWindow, counts, inProgress, queued,
verificationQueue, recentlyFinished, attention, activeSessions }`.

- `counts`: `{ inProgress, queued, verificationQueue, recentlyFinished, blocked, stalled,
  attention }` — true bucket totals before list bounds; `attention` is the distinct plan count
  across the three attention lists.
- `inProgress`: `implementing`/`verifying`/`fixing`, with linked `session` state
  (`{id, live, status, title?, worker?, updated?}`; `status` is `active`, `idle` or `missing`),
  `sessionLive` and `stalled`.
- `queued`: ready (`in_review`, not blocked, every dependency `verified`/`done`), ordered
  `priority` desc then `createdAt` asc; each card carries `rank` (1 = next up),
  `dependencies` and `unmetDependencies` as `{id, slug, status, met}`.
- `verificationQueue`: `implemented`.
- `recentlyFinished`: `verified`/`done` with `finishedAt` inside the rolling `finishedMinutes`
  window (default 30 min), newest first; `finishedInWindow` is the deprecated
  finished-in-`windowDays` count.
- `attention`: `{ blocked, stalledInProgress, verificationQueue }` — blocked plans (with
  `blockedReason` and blockers), in-progress plans with no live session, and the verification
  queue repeated.
- `activeSessions`: live sessions (`updated` within 30 minutes), newest first, each with
  `id`, `title`, `worker`, `updated`, `status`, and `planId`/`planSlug` when the session is a
  plan's session of record.

Card fields and bucket definitions are documented in
[Activity dashboard](activity-dashboard.md#card-shape). Lists are bounded (60 in-progress, 100
queued, 60 verification, 60 finished, 100/60 attention, 15 active sessions) while `counts`
keeps the totals. The MCP tool `get_dashboard` returns the same snapshot shape.

## Repositories

### `GET /repositories`

List: `id`, `rootPath`, `provider`, `externalId`, `plansDir`, `default`, `firstSeen`, `worker`.
Hub-local repositories and the repositories claimed by paired spokes are merged into one list;
`worker` names the owning spoke for a projected claim (omitted for hub-local rows).

### `POST /repositories`

```json
{"rootPath": "/home/me/projects/my-app", "isDefault": false}
```

Registers an existing directory on the hub, starts its plans watcher and indexes its lessons
file. Returns `201` with `{id, rootPath}`. `400` if the path is not an existing directory.
Spoke-owned repositories are not registered here — they arrive through the spoke's
registration/snapshot (`worker_repos`).

Repositories are also auto-registered when a worker session or a `/plan` hook reports a working
directory Agent HQ has not seen before.

### `GET /repositories/{id}/lessons`

Parsed entries from `docs/plans/lessons.md`: `repositoryId`, `entryId` (`L-<n>`), `title`,
`category`, `sourcePlanId`, `contentHash`, `firstSeenAt`. Accepts a hub repository id or a
spoke repository reference (claim name, repo id, root path); spoke entries come from the
projection's attributed `worker_lessons` rows.

## Plans

### `POST /plans`

```json
{"repo": "workspace", "name": "Export CSV", "markdown": "# Export CSV\n\n## Goal\n…",
 "description": "Optional one-line summary"}
```

`description` is optional (trimmed, max 240 chars, `422` with a clear error when too long —
never truncated). When omitted/empty it is derived deterministically from the plan's first
Summary / Decision ("What this changes" paragraph) / Goal sentence, markdown stripped, capped at
240 chars. **Authors write the plan metadata complete at submission**: Title as the first H1
(`# <title>`), then `Summary:`, `User impact:`, `Origin:` and relationship lines
(`Depends on:` / `Supersedes:` / `Superseded by:`, or a `## Dependencies` bullet list); the hub
parses them deterministically at creation (unresolved slugs come back in `warnings`, never
stored silently). Writes `docs/plans/<slug>.md`, indexes it at status `submitted`, emits `plan.created`.
Returns `201` with `{id, slug, name, title, status, description, summary, userImpact, origin, waitingOn, warnings, file}` — metadata declared in the plan header is parsed deterministically at creation. `warnings` lists convention
sections that are missing (soft validation — the plan is still created). For a spoke-owned repository (by hub
repo id/path or spoke claim name) a markdown submit is queued to the owning spoke and returns
`202 {routed: true, workerId, commandId}`; `filePath` adopt is refused `422` for spoke-owned
repositories (the file lives on the spoke).

### `GET /plans`

| Parameter | Effect |
|---|---|
| `repo` | Repository id, root path, or spoke repo name |
| `status` | Any lifecycle code (`in_review`, `implemented`, …) |
| `ready=true` | `in_review`, not blocked, every dependency `verified` or `done` |
| `blocked=true` | Only blocked plans (the needs-attention queue) |
| `now=true` | The Now set: active statuses (`implementing`/`verifying`/`fixing`/`in_review`), blocked, or touched within 7 days — `done`/`verified` never count |

Hub-local plans and spoke plan projections are merged into one list (spoke rows carry
`worker` and their `repositoryId` is the spoke's repository id). Rows: `id`, `slug`, `name`,
`title`, `summary`, `userImpact`, `origin`, `waitingOn`, `description`, `status`, `priority`,
`blocked`, `blockedReason`, done-state facts (`landedSha`, `deployedSha`, `deployRunId`,
`verifiedBy`, `verifiedAt`, `doneAt`, `factsBackfilled`), `evidenceGaps`/`hasEvidenceGap`,
relationships (`dependsOn`, `unblocks`, `supersedes`,
`supersededBy` as `{id, slug, status}`), `session`, `implementedBy`,
`progress {checkedCount, total}`, `version`, `updated`, `repositoryId`, `worker`.
Ordered by priority desc, then last update desc.

### `GET /plans/{id}`

Metadata (including `description`, `title`, `summary`, `userImpact`, `origin`, `waitingOn`,
blocked fields, done-state facts and `factsBackfilled`, evidence gaps
(`evidenceGaps`: `{kind, reason, detail, recordedAt, recordedBy, actorHarness}` and
`hasEvidenceGap`), and relationship lists, with `dependencies` kept as a
compatibility alias of `dependsOn` — both carry the same `{id, slug, status}` list) plus
`history` — one row per transition: `fromStatus`, `toStatus`, `actorType`, `actorSessionId`,
`actorHarness`, `command`, `gitHead`, `note`, `separationOfDutiesWarning`, `at` — and
`writeups`, the linked completion write-ups (title, body, `howToView`, `videoUrl`,
published/recorded metadata) for the drawer's Evidence tab. A spoke-projected plan answers too:
`worker` names the spoke, and the content, history and relationship lists (`dependsOn` and the
`dependencies` alias, `unblocks`, `supersedes`, `supersededBy`) come from the projection. `PATCH /plans/{id}` (priority/session link) and
`PATCH /plans/{id}/status` (status or blocked toggle) on a spoke-projected plan return `202`
with `{routed: true, workerId, commandId}` — the spoke applies the change and the next snapshot
refreshes the projection.

### `GET /plans/{id}/content` — markdown
### `PUT /plans/{id}/content`

```json
{"markdown": "…"}
```

Rewrites the plan file on Agent HQ's behalf. The indexed hash and progress are updated in the
same step, so this is **not** treated as an external edit: no version bump and no
`plan.updated` event. Returns `{id, version, progress}`.

### `PATCH /plans/{id}`

```json
{"priority": 10, "sessionId": "ses_…"}
```

Sets priority (integer, higher = sooner) and/or manually links the implementing session of record
— the fallback when a hook was missed. Emits `plan.session_linked` when a session is linked for
the first time.

### `POST /plans/{id}/close-archived`

```json
{"archivedPath": "", "sessionId": "", "by": "openclaw", "note": "file already in done/",
 "harness": "dsh", "landedSha": "…", "deployedSha": "…", "deployRunId": "…",
 "verifiedBy": "…", "verifiedAt": "2026-12-27T10:00:00Z", "doneAt": "…"}
```

Closes a plan whose file is already under `docs/plans/done/` or `docs/plans/archive/`:
re-points the registration at that copy and marks `done`. For rows that are inactive before
done (`submitted`/`refining`/`in_review`/`deferred`) or already `done` (re-point); active work
including `verified` is refused, so a verified plan closes through `update_plan_status` /
`record_plan_outcome` with status `done` after archiving. Optional outcome facts
(`landedSha`, `deployedSha`, `deployRunId`, `verifiedBy`, `verifiedAt`, `doneAt`) are
persisted on the `done` transition with the same semantics as `PATCH /plans/{id}/status` /
`POST /plans/{id}/outcome`: omitted is not inferred, `doneAt` defaults to now on entering
done. Entering `done` requires non-empty `userImpact` and `origin` in the **archived** file's
header (or via `set_plan_metadata`); `422` otherwise, naming the missing field(s), and nothing is
re-pointed. The actor harness is resolved server-side (a request `harness` is ignored, accepted
for backward compatibility). `archivedPath` may be
empty (discover `done/<basename>`, then a unique `archive/` match), repository-relative, or
plans-relative. `422` when the live file is still present, the row is active work or
abandoned, the archive copy is missing or ambiguous, or another plan already holds the
target path. A spoke-projected plan returns `202` with `{routed: true, workerId, commandId}`
(the facts and the hub-resolved harness ride the routed close command). This is the same service as MCP
`close_archived_plan`. `PATCH /plans/{id}/status` still cannot jump `submitted → done`.

### `POST /plans/{id}/restore`

```json
{"status": "verified", "sessionId": "ses_…", "by": "openclaw",
 "note": "code landed in 8d8efe593; proof passed", "harness": "dsh"}
```

The audited repair for an accidentally abandoned plan. Only a row currently in `abandoned`
can be restored, and only to `refining`, `in_review`, `implementing`, `implemented`,
`verifying`, `fixing`, `verified` or `deferred` — `done` and `submitted` are refused (a
verified plan closes through the normal `done` path; a restore never erases progress).
`by` is the actor (the authenticated identity or `"andy"` on the browser path) and `note` is
the required reason; `sessionId` is optional and the actor harness is resolved server-side
(a request `harness` is ignored). The move is recorded as history
and a `plan.status_changed` event with command `restore_plan`, not as a `/plan` transition.
`422` for a non-abandoned row, a disallowed target, or a missing reason; `400` for an unknown
status. A spoke-projected plan returns `202` with `{routed: true, workerId, commandId}`
(the target, actor, reason and hub-resolved harness ride the routed restore command) and applies on the
next projection refresh. This is the same service as MCP `restore_plan`.

### `POST /plans/{id}/retire-duplicate`

```json
{"canonicalPlanId": "", "sessionId": "", "by": "openclaw", "note": "watcher duplicate of actionable-items"}
```

Deletes a watcher-created duplicate registration (`{canonical}-N`) and keeps the file.
An archive-path holder unblocks `close_archived_plan`. A live-path holder is deleted
only when the canonical row still owns that same path; the canonical status is left
unchanged. `canonicalPlanId` may be empty (discover by stripping the `-N` suffix).
`422` when the row is not a numeric-suffix duplicate, the canonical row is missing, a
live holder does not share the canonical path, or an archive-path holder is active work.
A spoke-projected plan returns `202` with `{routed: true, workerId, commandId}`. This is
the same service as MCP `retire_duplicate_holder`. After an archive-path retire,
`close_archived_plan` can re-point the canonical row.

### `PATCH /plans/{id}/metadata`

```json
{"title": "…", "summary": "…", "userImpact": "…", "origin": "…", "waitingOn": "andy",
 "dependsOn": ["slug-a"], "supersedes": ["old-slug"], "supersededBy": [], "harness": "dsh",
 "note": "…"}
```

Explicit author-metadata patch. Omitted fields are untouched; an empty string (or empty list)
clears a field. Over-long/invalid values are `422` with a clear message, never truncated;
unresolved relationship slugs are returned as `warnings` and not stored. Records history
(`command = metadata`) and `plan.metadata_changed`; supersession changes emit
`plan.superseded`. A spoke-projected plan returns `202 {routed: true}`. A later document
parse that does not declare a field does not revert this write.

### `POST /plans/{id}/outcome`

```json
{"status": "done", "landedSha": "…", "deployedSha": "…", "deployRunId": "…",
 "verifiedBy": "…", "verifiedAt": "2026-12-27T10:00:00Z", "doneAt": "…", "harness": "dsh"}
```

Records supplied done-state facts; a non-empty `status` applies the manual transition first
(same state machine). `status` omitted/empty records facts on an already verified/done plan.
Facts are never inferred (except `doneAt`, which defaults to now when a plan enters `done` or a
done plan has none); done facts apply only to `done`; leaving a terminal status clears the
terminal-only facts. Entering `done` runs the done gate (`userImpact` + `origin` required;
`422` naming missing fields) and records evidence gaps; facts supplied with the transition are
native, while facts recorded on an already-done plan are a backfill (`backfill: true` on the
event, `factsBackfilled` on the plan). The actor harness is resolved server-side. Spoke-projected
plans route to the owning spoke.

### `PATCH /plans/{id}/status`

Two distinct uses on one route:

```json
{"status": "verifying", "by": "openclaw", "note": "criteria reviewed", "harness": "dsh",
 "verifiedBy": "linda", "verifiedAt": "2026-12-27T10:00:00Z"}
```

Manual lifecycle transition. Enforces the same state machine as `/plan` commands; the history row
records the equivalent command (for example `PATCH:/verify`) and the server-resolved actor
harness (cookie → `human`, bearer → identity harness/username, loopback → `local`; a request
`harness` is ignored). Optional outcome facts (`verifiedBy`/`verifiedAt` on `verified`;
`doneAt`/`landedSha`/`deployedSha`/`deployRunId` on `done`) are recorded only when supplied
(`doneAt` defaults to now on entering `done`). Entering `done` requires non-empty `userImpact`
and `origin` (`422` naming the missing field(s)) and records evidence gaps. `422` if the move is
illegal.

```json
{"blocked": true, "blockedReason": "waiting on credentials", "waitingOn": "andy",
 "by": "openclaw", "harness": "cursor", "note": "…"}
```

Toggles the orthogonal blocked flag instead of moving the lifecycle. Blocking requires a
reason (`blockedReason` or `note`); `waitingOn` must be `andy|agent|external` (invalid is `422`
on **both** block and unblock — it is never silently ignored). Unblocking clears `blockedReason`
and `waitingOn`.

### `POST /plans/{id}/commands`

The path the web UI uses, and a convenient way to drive the lifecycle with attribution:

```json
{"command": "fail", "note": "tab-indented steps are dropped", "by": "andy"}
```

Equivalent to `/plan <command> <slug> [note]`. `422` with the refusal message when the command
is not legal from the current status.

### `POST /plans/{id}/claim`

```json
{"sessionId": "ses-…", "worktree": "wt", "branch": "zcode/wt", "note": "taking it"}
```

Claims the plan for implementing (collision-guards R1): first writer wins. `sessionId` (or
`holder`) is the holder of record; `worktree`/`branch` default to the plan file's
Worktree/Branch header. Returns `200 {ok: true, plan, warnings}`; a live foreign claim is refused
`422 {ok: false, error}` naming the holder, claim time and release path. Same-session re-claim
refreshes; a stale claim (older than the TTL, default 30 min / `AGENTHQ_CLAIM_TTL_MINUTES`) is
taken over. For a spoke-projected plan the projection's claim fields are checked first: a live
foreign claim is refused synchronously with the same `422 {ok: false, error}`; otherwise (holder
re-claim, stale claim, unclaimed) the command routes to the owning spoke and returns
`202 {ok: true, routed: true, workerId, commandId}`. The spoke still enforces first-writer-wins
on its own row, so a stale-projection race resolves there (and is recorded on the failed worker
command).

### `POST /plans/{id}/release`

```json
{"sessionId": "ses-…", "note": "done", "by": "openclaw"}
```

Releases a claim: the holder always may; anyone may release a stale claim (older than the TTL)
with a note; a live foreign claim is refused `422 {ok: false, error}` naming the holder, claim
time and release path. An unclaimed plan returns `200` with a warning (nothing changed). A
spoke-projected plan with a live foreign claim (including an outsider with no `sessionId`) is
refused synchronously `422`; the holder's release and a stale release route to the owning spoke
(`202 {ok: true, routed: true, …}`), which remains the first-writer-wins authority.

### `PUT /plans/{id}/write-scope`

```json
{"writeScope": ["src/x", "docs/y"], "sessionId": "ses-…"}
```

Declares or replaces the whole write scope (an empty array clears it). Entries must be
repository-relative with no `..`; invalid entries are refused `422 {ok: false, error}`. While a
live claim holds, only the claimant may change the scope (`422 {ok: false, error}` naming the
holder, claim time and release path). Overlaps with other live plans are advisory only. For a
spoke-projected plan a live foreign claim is refused synchronously `422`; otherwise the scope
change routes to the owning spoke (`202 {ok: true, routed: true, …}`), which applies it and
still enforces its own claim rule on a stale-projection race.

### `POST /plans/{id}/dependencies`

```json
{"requiresPlanId": "…"}
```

Adds a dependency edge (cycle-checked). `422` on self-reference or cycle.

## Sessions

### `GET /sessions`

| Parameter | Effect |
|---|---|
| `repo` or `repoRootPath` | Restrict to one repository |
| `proper` | Only sessions updated after this time (exclusive) |
| `status` | `active`, `idle`, `archived`, `deleted` |

Read-through from the worker agent's index. Rows: `id`, `title`, `rootPath`, `taskType`,
`lastOutcome`, `timeCreated`, `timeUpdated`, `status`.

### `GET /sessions/{id}`

The session's metadata and a first-user-message excerpt. `404` if the provider does not know it
and it is not mirrored.

### `GET /sessions/{id}/digest?budget=8000`

Deterministic markdown digest, `text/markdown`. The budget is a hard upper bound on characters.
See [Sessions](sessions.md#digests-the-reading-model-for-a-project-manager).

### `GET /sessions/{id}/messages?after=&include=`

Filtered delta: `after` is a sequence cursor; `include` is a comma list of `reasoning`, `tool`,
`steps`. Returns `{id, messages, maxSequence}`.

## Events

### `GET /events` — SSE stream

| Parameter / header | Effect |
|---|---|
| `types=a,b` | Only these event types |
| `?lastEventId=N` or header `Last-Event-ID: N` | Replay from N, then stream live |
| `?sinceSeq=N` | **JSON poll form** instead of SSE: `{events, lastSeq}` |

Each SSE message: `id: <seq>`, `event: <type>`, `data: <payload JSON>`. Heartbeat every 15 s.
See [Events](events.md).

## Hook feed

**Dormant in the normal path (Phase 2b).** The installed ZCode `UserPromptSubmit` hook entry is
removed and the installer no longer adds or re-adds it (see
[the ZCode integration](zcode-integration.md)). The endpoint and `HookFeedService` remain until
Phase 3 removes them, so the contract below is still the code's behavior if a caller posts.

### `POST /hooks/zcode/prompts`

Called by the legacy ZCode `UserPromptSubmit` hook for every prompt:

```json
{"session_id": "ses_…", "prompt": "/plan implemented docs/plans/export-csv.md", "cwd": "/home/me/projects/my-app"}
```

- Prompts that are not `/plan <command> <file>` are acknowledged with
  `{ok:true, matched:false}` and change nothing.
- A matched command resolves the repository from `cwd`, the session from the provider, and the
  plan from the file argument, then applies the transition with the session as actor.
- Anything unresolvable returns `4xx` with `{ok:false, error}` **and** records a `hook.rejected`
  event carrying the prompt and the reason. That event is how "I ran `/plan …` and nothing
  happened" gets diagnosed.

## MCP

### `POST /mcp`

Streamable-HTTP MCP endpoint. The tools are documented in [MCP tools](mcp.md).

## Feature summary

Andy's digest lives at `GET /summary` (own HTML, not the plan board). REST twins are under
`/api/feature-writeups`. Playback is `GET /feature-videos/{id}` with Range. `POST
/api/feature-writeups` and `feature_writeup_record` accept optional `planId` (must match a known
hub or spoke-projected plan; `422` otherwise) and `howToView` (≤ 400 chars); list responses
carry both fields, and `GET /api/feature-writeups/plan/{planId}` returns the write-ups linked to
one plan for its Evidence tab. `PATCH /api/feature-writeups/{id}/link` (same auth as POST; MCP
`feature_writeup_link`) links an existing write-up and/or sets `howToView` — empty/omitted `planId`
keeps an existing link, `howToView=""` clears it, unknown plan `422`, missing id `404`. The MCP
`get_daily_digest` report items carry the plan's linked write-ups inline (id, title, `howToView`,
absolute `videoUrl` and `summaryUrl` built from `FeatureWriteupOptions.PublicOrigin` for published write-ups, null for unpublished step-by-step evidence), plus `factsBackfilled`,
`evidenceGaps`/`hasEvidenceGap`, `transition.backfill`, and a top-level flattened `evidenceGaps`
query list; the REST write-up views keep their relative `videoUrl`. Full contract:
[Feature summary](feature-summary.md).

## Web UI

### `GET /`

The single-page UI. Assets are `/app.js`, `/ui.css`, `/favicon.svg` from the same directory.

## See also

- [MCP tools](mcp.md) — the tool-shaped equivalents of these calls
- [Plan lifecycle](plan-lifecycle.md) — the rules behind `422` responses
- [Operations](../operations.md) — health, logs, deploy
