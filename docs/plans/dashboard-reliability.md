Worktree: dashboard-reliability · Branch: zcode/dashboard-reliability · Started: 2026-12-26

# dashboard-reliability — make the activity board readable and the build monitor truthful

## Decision

**What we have now.** The activity board (`activity-dashboard`, landed 2026-12-26) has the right
buckets, but the live hub misleads on every question it answers:

- Its Build panel is expanded above the plan board, and its 14 "problems" are one
  read-triggered event storm. `BuildService.StatusAsync()` evaluates slow steps and calls
  `OpenProblemAsync`, which appends a `build.problem` event on every poll. Measured 2026-12-26
  22:45–23:05Z: event seq 319501–320085 = 585 events in one window (584 `build.problem`, 1
  snapshot) from **3 orphan `lease-release` starts** of one Cursor session; `seen` counters
  reached 74,160 / 88,216 / 67,057; the event table passed 320k rows.
- The Activity feed is the raw event stream, so 99.8% of it is `build.problem` payloads.
- "In progress" mixes real work with lanes parked on a human and with demo rows
  (`-tmp-agenthq-demo-repo`), while `stalled` marks Cursor-run work as stalled because its
  sessions are not in the single-tool session registry (the hub has never seen a Cursor
  session; `activeSessions` is 0 while Cursor is verifying).
- "Updated desc" is polluted by a one-time first-index stamp: at 22:04:38Z the spoke emitted
  `plan.updated` for 6 old plans whose files had not changed (their `content_hash` was first
  indexed, `PlanStore.UpdateContentAsync` always bumps `updated_at`).

**What this changes.** (1) Build monitoring stops writing events when read, emits each problem
once, closes orphan steps from snapshot evidence, and prunes the backlog. (2) The board shows
plans first, with a collapsed, persistent Build summary; Activity shows plans and sessions,
not the build firehose (toggle to include it). (3) `stalled` excludes blocked rows, and a
session with build activity counts as live, so Cursor/DSH/external-agent work reads as active.
(4) Demo rows leave production and the seed script cannot target it again. (5) A plan's first
content index no longer bumps `updated`.

**What it is worth.** Reads stop growing the event table (3 rows per poll per viewer, ≈12
events/min per open board); the build problem list returns to signal; the board answers "what
is running now" at a glance; parked lanes are separated from abandoned ones.

**Where it stands today.** Live: dashboard buckets, build monitor, plan watcher. Built but
switched off: none. Not built: all five fixes above.

**Decision asked:** none — Andy asked for these fixes on 2026-12-26 ("make the dashboard easily
readable … current activity … stuck/inactive stuff triaged … get it reliable"); proceed.

## Goal

Make Agent HQ's activity page honest and readable: current activity visible, historical noise
hidden, build monitoring side-effect-free, and stalled/parked semantics trustworthy across
agent tools (Cursor, DSH, ZCode — no single-tool dependency).

## Context

- Build monitor (`src/AgentHQ.Infrastructure/Services/BuildService.cs`): `StatusAsync()` (:150)
  calls `EvaluateOpenStepsAsync()` (:153) → `MaybeSlowAsync(..., inProgress: true)` (:346) →
  `OpenProblemAsync()` (:470) which always appends `build.problem`. Evaluation also runs on
  every `IngestEventAsync`. `OpenStartMaxAgeSeconds` = 5400. `lease-release` starts have no
  holder-close rule (only `lease-acquire` does), so a killed script leaves a ghost for 90
  minutes. `build.problem` events carry no `step`, so `EventKeepPerStep` (500) cannot prune
  them; `EventKeepDays` = 14.
- Two build stores: hub = PostgreSQL (`src/AgentHQ.Infrastructure/PgStores/BuildStorePg.cs`),
  spoke = SQLite (`src/AgentHQ.Infrastructure/Stores/BuildStore.cs`); prune SQL must exist in
  both.
- Stalled (`src/AgentHQ.Core/Plans/PlanBoard.cs:233-238`): in-progress rows whose linked
  session is absent or not live; `IsSessionLive` = registry row ≤ 30 min (`PlanBoard.cs:146`).
  Sessions reach the dashboard from the hub mirror and online spokes' ZCode projections
  (`DashboardService.cs:36-57`). Cursor sessions (`bc-…`) never appear there, yet they emit
  `build.step` events with `session=bc-…` (ingest timestamped).
- Demo rows: `scripts/seed-demo.sh` seeded the production hub with
  `-tmp-agenthq-demo-repo` (2 in-progress, 1 queued, 1 verification, 1 blocked). The demo
  script's default port is local; it was run against the production API.
- `updated` bump: `PlanStore.UpdateContentAsync` (`PlanStore.cs:195-214`) sets
  `updated_at = @Now` whenever `content_hash != @Hash`; the watcher
  (`PlanFileWatcher.cs:128-133`) calls it when `plan.ContentHash` is empty on first index.
  The 22:04:38Z events (`plan.updated`, seq 4716–4720) came from the spoke (pre-upgrade
  process); git shows the files unchanged since the initial import.
- UI: `#build-panel` is above `#board`; default open; `app.js:1444` toggles `collapsed` with no
  persistence. `addActivity` adds every event (`app.js:812`); `KNOWN_EVENTS` (`app.js:932`)
  omits `build.*`, so `scanForUnknownTypes` polls `/events` every 5 s and re-applies them.
- Triage of parked lanes (blocked flags, resume/close decisions) is a separate data workstream
  (`plan-ledger-reconcile` + the triage report); this plan only supplies the truthful signals.
  Do **not** change plan statuses in this plan.

## Steps

- [ ] 1. Read-only status: remove the `EvaluateOpenStepsAsync` call from `StatusAsync` (:153);
  slow evaluation stays on ingest paths only. Test: one open slow start + N `StatusAsync`
  calls → 0 new events, no `seen` increment, same problem rows.
- [ ] 2. Problem event dedupe: `OpenProblemAsync` appends `build.problem` only when the problem
  is newly opened or its title changes; `UpsertProblemAsync` reports that (both stores).
  `seen`/`detail`/`last_seen` still update on every evaluation. Test both stores.
- [ ] 3. Orphan close from snapshot: a `lease-release` start closes (logged once) when the
  snapshot shows that session no longer holds the resource (resource empty or held by another);
  age-out stays. `get_build_status.currentStep` = `idle` with empty leases even far below the
  90-min cap. Test.
- [ ] 4. `build.problem` retention: prune to 48 h and at most 50 rows per fingerprint in both
  prune paths, so an existing storm self-cleans at the next prune and cannot rebuild. Unit
  test with seeded rows; verify the live hub Pg count falls after deploy.
- [ ] 5. First-index bump: a row with empty `content_hash` gets hash/progress indexed without
  changing `updated_at`/version or emitting `plan.updated` (new narrow store method used by
  `PlanFileWatcher` for the empty-hash case; non-empty hash changes keep today's
  external-edit bump). Test.
- [ ] 6. Build panel UI: collapsed by default, choice persisted in `localStorage`; collapsed
  header sums up state · current step · open problem count · snapshot age; Problems capped at
  5 with "show all"; Recent steps capped at 10; the plan board is visible on load without a
  click. Keep `WebUiContractTests` green.
- [ ] 7. Activity feed: hide `build.snapshot`, `build.step`, `build.problem` by default behind a
  "Show build activity" toggle; add all three to `KNOWN_EVENTS`; activity breakdown counts
  exclude build events unless toggled. Contract test.
- [ ] 8. Liveness and stalled: excluded blocked plans from `stalled`; `DashboardService` treats
  a plan's linked session as live when the registry is fresh (existing 30 min) **or** a
  `build.step` for that session landed within the last 15 min; `activeSessions` includes those
  build-active sessions (source `build`). Tests in `PlanBoardTests` / dashboard tests.
- [ ] 9. Demo exclusion: remove the `-tmp-agenthq-demo-repo` repository and its plans from the
  production hub (document the exact cleanup in `docs/operations.md`), and make
  `scripts/seed-demo.sh` refuse a non-loopback target unless an explicit `--allow-remote`.
  Verify dashboard counts drop and demo rows are gone.
- [ ] 10. Docs + gate: update `docs/operations.md`, affected `AGENTS.md` feature files, and
  `docs/features/mcp.md` if tool text changes; run `scripts/test.sh`; `node --check
  src/AgentHQ.Api/wwwroot/app.js`; deploy via `scripts/agent-hq-deploy.sh`; live-verify MCP and
  browser (DOM + screenshot); record evidence in the Status Log.

## Verification Criteria

- V1 — With 3 open `lease-release` starts from a session whose leases are released (or a seeded
  equivalent), 10 consecutive `get_build_status` calls append 0 events (compare
  `get_events(sinceSeq).lastSeq` before/after) and `currentStep` reads `idle`.
- V2 — An open slow/failed problem evaluated N times produces exactly 1 `build.problem` event;
  `seen` still increments; the problem resolves on closure/age-out and can re-open once.
- V3 — After prune, no fingerprint has more than 50 `build.problem` rows and none is older than
  48 h; the live hub's existing backlog is gone (count before/after recorded).
- V4 — Browser (DOM + screenshot): landing shows the board with Table sorted Updated desc and
  the Build panel collapsed; reload keeps it collapsed; the collapsed header names current
  state/step/problem count; expanding shows at most 5 problems plus show-all; Activity shows
  plan/session events with no `build.*` rows; the toggle reveals them.
- V5 — Live `get_dashboard`: demo repo rows absent; blocked plans absent from `stalled`; the
  Cursor qa-batch plans (`session bc-94791888…`, live build steps) report
  `sessionLive=true`, are not stalled, and appear in `activeSessions` with the build source;
  counts equal a manual recount.
- V6 — A row with empty `content_hash` whose unchanged file the watcher processes keeps
  `updated_at` and version unchanged and emits 0 `plan.updated` events.
- V7 — `scripts/test.sh` green (record passed/failed/skipped), `node --check` clean, deploy
  `check` green, live probes recorded, and the plan archived (`plan:done`) with its branch
  merged and worktree removed.

## Dependencies

- Data triage: `plan-ledger-reconcile` (ledger reconciliation) and the parked-lane triage run
  in parallel; they change plan rows, not hub code.
- Land order: `plan-ledger-reconcile` first if it lands in the same window; this branch rebases
  onto `origin/main` before its final commit.
- Shared files: step 5 stays out of `PlanService` (use the store + watcher) to avoid overlap
  with `plan-ledger-reconcile`.

## Documentation

- `docs/operations.md`: build event retention, demo cleanup, first-index semantics.
- `docs/features/mcp.md` / `docs/features/plan-lifecycle.md`: only if tool/description text
  changes.
- `AGENTS.md` feature files for Api (UI contract), Core/Plans (stalled/liveness rules),
  Infrastructure (build monitoring invariants).

## Status Log

- 2026-12-26 — plan drafted by lead from the live diagnosis (build event storm, ghost
  `lease-release`, single-tool liveness, demo rows, first-index update bump). Not yet started.
