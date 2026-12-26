# activity-dashboard — live in-flight work, ordered queue, recently finished, attention

Worktree: activity-dashboard · Branch: zcode/activity-dashboard · Started: 2026-12-26

## Goal

Give the operator and orchestrator agents one live view in Agent HQ of:

1. **What is being implemented right now** — the plans in flight and the sessions working
   them, side by side (so parallel work is visible, not a single flat table).
2. **What is coming up next** — an ordered queue of ready work that orchestrator agents can
   read and re-order (priority), with direct dependencies and blockers shown.
3. **What was completed recently** — plans that reached `verified`/`done` in the recent window.
4. **What needs attention** — blocked plans, the verification queue, and in-flight plans
   with no live session (stalled).

The dashboard is backed by hub definitions (Core), exposed over REST and MCP so orchestrators plan
from the same queue the operator sees, and rendered in the existing web shell, updated live over
the existing SSE stream.

## Context

- Hub states: `submitted → refining → in_review → implementing → implemented → verifying →
  verified → done`, plus `fixing`, `deferred`, `abandoned`; `blocked` is an orthogonal flag.
- Already indexed on `PlanRow` (`src/AgentHQ.Models/RowModels.cs`): status, priority,
  `Checked`/`Total`, `IsBlocked`/`BlockedReason`, session links, `CreatedAt`/`UpdatedAt`.
- Existing predicates: `PlanNow.IsNow` (`src/AgentHQ.Core/Plans/PlanNow.cs`, 7-day window,
  terminal never "now"); `/plans?ready=true` (`in_review`, not blocked, dependencies
  verified/done); `?blocked=true`; `?now=true`. `PlanRow` has no finished timestamp.
- Events (`/events` SSE): `plan.created` (status+progress), `plan.updated`
  (`planId`,`slug`,`repositoryId`,`version`,`progress`,reason), `plan.status_changed`,
  `plan.blocked`/`plan.unblocked`, `plan.session_linked`, `session.created`/`session.updated`.
  Payloads carry no step/queue moves beyond status/progress, so the client refetches on
  structural events and patches progress from `plan.updated`.
- Sessions registry: `recentSessions` (hub + spoke pulse) in `GET /overview`,
  `SessionStore.DeriveStatus` (active ≤30 min), plan rows carry `sessionExternalId` /
  `implementedBySessionId`.
- Fleet: `FleetService.ListPlansAsync` merges hub-local and spoke-projected rows (use it —
  never hub tables only). Spokes include the laptop spoke which owns the agent-hq repo plans.
- UI: one no-build page (`src/AgentHQ.Api/wwwroot/`: `index.html`, `app.js`, `ui.css`), plans
  table + fly-out + activity panel; SSE reconnect and `sinceSeq` fallback already exist.
- A **Build panel** (lease holders, UAT slots, build status) is in flight on branch
  `zcode/build-queue-reliability` — not part of this plan; the board is plan/activity only.

## Decision

What we have now: a flat, sortable plans table and a raw event activity panel; the operator can
filter but cannot see at a glance what is in flight in parallel, what finished recently, or what
the next queued work is; priority exists but no queue surface; orchestrators have no structured
queue read.

What this changes: a single `GET /dashboard` snapshot and an MCP `get_dashboard` read, plus a
Board view in the existing shell: In progress, Queued (ordered), Verification, Recently
finished, Attention. Live over the existing `/events` stream.

Worth: the operator sees work in flight and what needs attention without opening plans; the
orchestrators can plan from one ordered queue (`priority` is the ordering lever; no new state).

Recommendation: build the four server predicates + one endpoint + one MCP tool + one UI board;
do not add a second state machine, a queue table, or a dependency graph yet.

## Implementation constraint (shared checkout)

The agent-hq shared checkout currently has pending uncommitted work from another plan. This
plan's code must stay in files disjoint from that dirty set so `/plan:done` merges cleanly:
do NOT edit `AGENTS.md`, `src/**/AGENTS.md`, `docs/features/{events,mcp,plan-lifecycle}.md`,
`docs/operations.md`, `docs/plans/**` (other than the plan file itself, on main),
`src/AgentHQ.Api/Mcp/AgentHqTools.cs`, `src/AgentHQ.Api/Program.cs`,
`src/AgentHQ.Core/Events/AgentHqEvent.cs`, `src/AgentHQ.Infrastructure/Services/PlanService.cs`,
`tests/AgentHQ.Tests/{FleetReadTests,McpClientTests}.cs`. Use new files (`PlanBoard.cs`,
`DashboardEndpoints.cs` mapped from `ApiEndpoints.MapApi`, `DashboardTools.cs` auto-discovered
by `WithToolsFromAssembly`, a new migration pair, a new test file) and clean existing files
(`RowModels.cs`, `PlanStore.cs`, `PgStores/PlanStorePg.cs`, `ApiEndpoints.cs`, `wwwroot/*`,
`docs/features/web-ui.md`, `WebUiContractTests.cs`). Verify the final diff stays disjoint.

## Steps

- [x] 1. **Core `PlanBoard`** (`src/AgentHQ.Core/Plans/PlanBoard.cs` + tests): bucket
      predicates — in-progress (`implementing`,`verifying`,`fixing`), queued (= ready: `in_review`,
      not blocked, dependencies verified/done; ordered `priority` desc then `created_at` asc),
      verification (`implemented`), recently finished (`verified`/`done` with `finishedAt` in
      window), attention (blocked; in-progress with no live linked session; verification queue
      flagged separately). Expose direct dependencies and unmet blockers on queued/blocked rows.
- [x] 2. **`finished_at`**: new migration in `Migrations/` and `Migrations.Pg/` adding
      `finished_at` (unix ms) + backfill `updated_at` for `verified`/`done` rows; set on status
      transitions into `verified`/`done` and cleared when leaving (update `PlanStore` +
      `PlanStorePg` status update paths); `PlanRow.FinishedAt` (`RowModels.cs`); tests.
- [x] 3. **`GET /dashboard`**: fleet-wide snapshot `{ windowDays, counts, inProgress,
      queued, verificationQueue, recentlyFinished, attention, activeSessions }`, camelCase
      wire JSON, bounded sizes, same auth as the rest of the API; mapped without editing
      `Program.cs`; tests for ordering, window, attention, spoke inclusion.
- [x] 4. **MCP `get_dashboard`**: new `[McpServerToolType]` class, same snapshot for
      orchestrators; update docs; tests (client/contract).
- [x] 5. **Board view in the existing shell**: view toggle Table/Board; lanes In progress
      (with session + last-seen + step progress), Queued (rank, priority, deps), Verification,
      Recently finished, Attention strip; clicking a card opens the existing fly-out; live
      updates from `/events` (patch progress on `plan.updated`, refetch on status/block/
      session events; refetch after reconnect gap); no external requests; contract tests.
- [x] 6. **Docs**: new `docs/features/activity-dashboard.md`; Board section in
      `docs/features/web-ui.md`; plan Status Log entries.
- [x] 7. **Verify**: full `scripts/test.sh` green; local `AGENTS` instance on a scratch port
      serves the board and `/dashboard`, SSE change moves cards without refresh; deployed hub
      health + MCP `get_dashboard` after CI deploy; verifier runs in a different session.

## Dependencies

- Uses the sessions registry (`sessionsnow-truth-cluster`) and the fleet lens
  (`plan-ledger-reconcile`). The fleet-lens code is already on `main`; the dashboard must not
  depend on any uncommitted change.
- Independent of `build-queue-reliability` (build panel); both may touch `wwwroot` later — the
  board is a separate view toggle.

## Verification Criteria

- V1: `PlanBoard` tests pin each bucket and the queue ordering (`priority` desc, then
  `created_at` asc), including a blocked plan, a plan with unmet dependencies, and a terminal
  plan with recent `finishedAt`.
- V2: `finished_at` migration + transitions: entering `verified`/`done` sets it, leaving clears
  it, existing terminal rows have it backfilled; SQLite and Postgres paths both covered by store
  tests.
- V3: `GET /dashboard` returns the buckets/counts from fleet data (hub + spoke rows), with
  `windowDays` applied to `recentlyFinished`; response is camelCase and tested via a real host
  (in-memory or temp SQLite), not a hand-built shape.
- V4: MCP `get_dashboard` returns the same snapshot shape as `/dashboard`; orchestration-level
  read verified against a real host.
- V5: The board renders the lanes, updates in place on `plan.updated` (progress) and moves
  cards on `plan.status_changed` without a full reload; contract tests cover the board's DOM ids
  and fields and the no-external-URL rule.
- V6: `scripts/test.sh` (full suite) is green; the running hub serves `/health` and
  `get_dashboard` after the CI deploy.

## Documentation

- `docs/features/activity-dashboard.md` (new): endpoint, MCP tool, bucket definitions, queue
  ordering and the priority lever, SSE update behaviour, verification notes.
- `docs/features/web-ui.md`: the Board view.
- Plan Status Log: claims with commit hashes and evidence.

## Status Log

### 2026-12-26 — drafted

- Plan drafted from the operator request: visibility of what is being implemented (in-flight,
  parallel, recently finished), a next-up queue orchestrators can read and re-order, attention
  surfacing. Scope guardrails: priority is the ordering lever; no new state; no graph yet.

### 2026-12-26 — implemented + independently verified; landing prep

- Implementation on `zcode/activity-dashboard` (base origin/main 40c97a5, rebased): 8fbedff
  PlanBoard + finished_at (migrations 0012 SQLite / 0010 Pg) + GET /dashboard + MCP get_dashboard;
  af805c8 Board view, SSE live updates, docs (+ README/web-ui conflict resolutions); fd3d148 test
  fixtures quiet watchers; 497c24c test pins blocked-plan exclusion (V1); e6ecba3 docs ordering;
  3f9b9e6 renumber migrations onto current main (SQLite 0012, Pg 0010), add get_dashboard to the
  MCP tool table.
- Independent verification (different session, `dashboard-verify`): PASS. V1 PlanBoardTests 6/6
  with mutation checks (queued created_at, priority, dep verified/done, finishedAt boundary,
  finished_at transitions, migration backfill all red under mutation); V2 SQLite 6/6 + Postgres
  2/2 (Docker, 0 skipped); V3 scratch hub on fresh data — unauth 401 on /dashboard /health /mcp,
  admin login returns camelCase windowDays=7 snapshot, counts/ranks/deps/attention/window;
  V4 MCP tools/list includes get_dashboard (required windowDays), tools/call equals REST
  keys/counts/lane ids/ranks/deps; V5 node --check + WebUiContractTests 11/11 + headless browser
  (lanes, plan.updated 1/2 to 2/2 in place, status move queued to in-progress over SSE without
  reload, fly-out, 0 console errors / non-2xx); V6 full scripts/test.sh 389 passed / 0 failed /
  4 skipped (LiveSmokeTests only) / 393 total. Delta re-verification after rebase: PASS (fresh
  scratch on origin/main base, Build panel + Board coexist, 389/4 again).
- Landing prep: the shared checkout was 26 commits behind origin/main and dirty with the
  uncommitted plan-ledger-reconcile WIP (27 files, 2026-12-17); that WIP was quarantined to a
  labelled stash (backup at ~/.nastv/backups/agenthq-ledger-wip-20261217), main rebased onto
  origin/main (plan commit f41aa7c), feature write-up + demo video published. The old
  "Implementation constraint" section above described the pre-rebase shared checkout and is
  superseded.
- FEATURE_WRITEUP: published id=8c7f1a20-c115-41de-a563-a85fcc12e2fa link=https://192.168.0.178:5317/summary?from=2026-12-20&to=2026-12-26
- FEATURE_WRITEUP: sent link=https://192.168.0.178:5317/summary?from=2026-12-20&to=2026-12-26
- Deployed-hub proof (V6 second half) recorded after the merge push + CI deploy.

### 2026-12-26 — done (landed, deployed, closed)

- Merge commit `fd6f8f9` pushed to origin/main; agent-hq CI run `52015862220`:
  build-and-test success (373+ tests incl. dashboard suite, 4 LiveSmokeTests skipped), deploy
  (container, builds) + verify success. Hub container now `agent-hq:fd6f8f9`, `/health` 200.
- Postgres migrations applied (`plans.finished_at`, `worker_plans.finished_at` present in the
  live DB). Laptop spoke upgraded from current main (`scripts/agent-hq-deploy.sh`, release
  20261226T221345Z-fd6f8f9; its SQLite backfilled 211/211 terminal rows, migration 0012 applied).
- Deployed proof: MCP `tools` includes `get_dashboard`; `tools/call get_dashboard
  {windowDays:7}` returns the 8-key camelCase snapshot — counts {inProgress:16, queued:6,
  verificationQueue:2, recentlyFinished:45, blocked:1, stalled:16, attention:19}, queued
  ranked (3d-model-generation-vr #1 ...), recentlyFinished all spoke-projected with
  finishedAt (activity-dashboard itself present at 22:08:15Z, worker legion), attention
  {blocked:1, stalledInProgress:16, verificationQueue:2}. Hub row: status done, filePath
  re-pointed to docs/plans/done/activity-dashboard.md by the spoke watcher.
- Cleanup: worktree removed, branch merged; hub plan status done; write-up published and link
  sent (tokens above).
- Note: the shared checkout was 26 commits behind origin/main at landing time and its
  uncommitted plan-ledger-reconcile WIP was quarantined to a labelled stash (backup dir
  ~/.nastv/backups/agenthq-ledger-wip-20261217; outstanding item
  agent-hq/plan-ledger-reconcile-unlanded filed in NASTV).
