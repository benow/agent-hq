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

- [ ] 1. **Core `PlanBoard`** (`src/AgentHQ.Core/Plans/PlanBoard.cs` + tests): bucket
      predicates — in-progress (`implementing`,`verifying`,`fixing`), queued (= ready: `in_review`,
      not blocked, dependencies verified/done; ordered `priority` desc then `created_at` asc),
      verification (`implemented`), recently finished (`verified`/`done` with `finishedAt` in
      window), attention (blocked; in-progress with no live linked session; verification queue
      flagged separately). Expose direct dependencies and unmet blockers on queued/blocked rows.
- [ ] 2. **`finished_at`**: new migration in `Migrations/` and `Migrations.Pg/` adding
      `finished_at` (unix ms) + backfill `updated_at` for `verified`/`done` rows; set on status
      transitions into `verified`/`done` and cleared when leaving (update `PlanStore` +
      `PlanStorePg` status update paths); `PlanRow.FinishedAt` (`RowModels.cs`); tests.
- [ ] 3. **`GET /dashboard`**: fleet-wide snapshot `{ windowDays, counts, inProgress,
      queued, verificationQueue, recentlyFinished, attention, activeSessions }`, camelCase
      wire JSON, bounded sizes, same auth as the rest of the API; mapped without editing
      `Program.cs`; tests for ordering, window, attention, spoke inclusion.
- [ ] 4. **MCP `get_dashboard`**: new `[McpServerToolType]` class, same snapshot for
      orchestrators; update docs; tests (client/contract).
- [ ] 5. **Board view in the existing shell**: view toggle Table/Board; lanes In progress
      (with session + last-seen + step progress), Queued (rank, priority, deps), Verification,
      Recently finished, Attention strip; clicking a card opens the existing fly-out; live
      updates from `/events` (patch progress on `plan.updated`, refetch on status/block/
      session events; refetch after reconnect gap); no external requests; contract tests.
- [ ] 6. **Docs**: new `docs/features/activity-dashboard.md`; Board section in
      `docs/features/web-ui.md`; plan Status Log entries.
- [ ] 7. **Verify**: full `scripts/test.sh` green; local `AGENTS` instance on a scratch port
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
