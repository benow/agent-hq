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

- [x] 1. Read-only status: remove the `EvaluateOpenStepsAsync` call from `StatusAsync` (:153);
  slow evaluation stays on ingest paths only. Test: one open slow start + N `StatusAsync`
  calls → 0 new events, no `seen` increment, same problem rows.
- [x] 2. Problem event dedupe: `OpenProblemAsync` appends `build.problem` only when the problem
  is newly opened or its title changes; `UpsertProblemAsync` reports that (both stores).
  `seen`/`detail`/`last_seen` still update on every evaluation. Test both stores.
- [x] 3. Orphan close from snapshot: a `lease-release` start closes (logged once) when the
  snapshot shows that session no longer holds the resource (resource empty or held by another);
  age-out stays. `get_build_status.currentStep` = `idle` with empty leases even far below the
  90-min cap. Test.
- [x] 4. `build.problem` retention: prune to 48 h and at most 50 rows per fingerprint in both
  prune paths, so an existing storm self-cleans at the next prune and cannot rebuild. Unit
  test with seeded rows; verify the live hub Pg count falls after deploy.
- [x] 5. First-index bump: a row with empty `content_hash` gets hash/progress indexed without
  changing `updated_at`/version or emitting `plan.updated` (new narrow store method used by
  `PlanFileWatcher` for the empty-hash case; non-empty hash changes keep today's
  external-edit bump). Test. **Lead extension (2026-12-26):** the same no-bump re-index applies
  in `PlanService.RefreshPlanDirectoryAsync` when a sibling's recomputed hash differs but its
  progress (`checked`/`total`) is unchanged (stale alias hashes; no `plan.updated`), and
  `abandoned` siblings are skipped entirely. This is the only change to `PlanService.cs`
  (lead-authorised override of the earlier "don't touch PlanService" constraint). Tested in
  `SiblingReindexTests` (quiet host) + `WatcherAndEventIntegrationTests.First_Index_*`.
- [x] 6. Build panel UI: collapsed by default, choice persisted in `localStorage`; collapsed
  header sums up state · current step · open problem count · snapshot age; Problems capped at
  5 with "show all"; Recent steps capped at 10; the plan board is visible on load without a
  click. **Reachability (V4 D1 fix, branch commit `42ec34f`):** `main` is the page's vertical
  scroll container (`overflow-y: auto; overflow-x: hidden`) and `#board` fills the viewport
  (`height: 100%; flex: none`), so the collapsed Build summary below the board is reached by
  wheel/scroll at 1440×1000 and 1280×800; the topbar Build button still expands and scrolls
  the panel header into view; table scrolling still works. Keep `WebUiContractTests` green.
  Evidence: worktree `.scratch/ui-check/d1-{1440x1000,1280x800}-result.json`, screenshots
  `d1-*-01-initial.png`, `d1-*-02-scrolled-to-build-summary.png`, `d1-*-03-expanded.png`,
  and `d1-table-scroll-result.json`.
- [x] 7. Activity feed: hide `build.snapshot`, `build.step`, `build.problem` by default behind a
  "Show build activity" toggle; add all three to `KNOWN_EVENTS`; activity breakdown counts
  exclude build events unless toggled. Contract test.
- [x] 8. Liveness and stalled: excluded blocked plans from `stalled`; `DashboardService` treats
  a plan's linked session as live when the registry is fresh (existing 30 min) **or** a
  `build.step` for that session landed within the last 15 min; `activeSessions` includes those
  build-active sessions (source `build`). Tests in `PlanBoardTests` / dashboard tests.
- [x] 9. Demo exclusion: remove the `-tmp-agenthq-demo-repo` repository and its plans from the
  production hub (document the exact cleanup in `docs/operations.md`), and make
  `scripts/seed-demo.sh` refuse a non-loopback target unless an explicit `--allow-remote`.
  Verify dashboard counts drop and demo rows are gone. **Code + procedure done** (non-loopback
  guard + exact SQL/backup steps in `docs/operations.md`). **Lead-owned follow-up:** the
  production hub DB cleanup (repo rows `-tmp-agenthq-demo-repo`, `-data-demo`,
  `-tmp-hub-mirror-agent-hq` and their plans, hub Pg + laptop spoke SQLite with backups) and
  the live count verification are done by the lead — the implementation worker did not touch
  production data.
- [x] 10. Docs + gate: update `docs/operations.md`, affected `AGENTS.md` feature files, and
  `docs/features/mcp.md` if tool text changes; run `scripts/test.sh`; `node --check
  src/AgentHQ.Api/wwwroot/app.js`; deploy via `scripts/agent-hq-deploy.sh`; live-verify MCP and
  browser (DOM + screenshot); record evidence in the Status Log. **Done in the branch:**
  docs/AGENTS updates, full-suite verification (see Status Log), `node --check` clean, browser
  DOM + screenshot check against a scratch hub on :5399. **Not done by the implementation
  worker (by instruction):** merge to main, deploy, and post-deploy live MCP/browser verify —
  the lead lands and verifies.

## Verification Criteria

- V1 — With 3 open `lease-release` starts from a session whose leases are released (or a seeded
  equivalent), 10 consecutive `get_build_status` calls append 0 events (compare
  `get_events(sinceSeq).lastSeq` before/after) and `currentStep` reads `idle`.
- V2 — An open slow/failed problem evaluated N times produces exactly 1 `build.problem` event;
  `seen` still increments; the problem resolves on closure/age-out and can re-open once.
- V3 — After prune, no fingerprint has more than 50 `build.problem` rows and none is older than
  48 h; the live hub's existing backlog is gone (count before/after recorded).
- V4 — Browser (DOM + screenshot): landing shows the board with Table sorted Updated desc and
  the Build panel collapsed; the collapsed Build summary below the board is reachable by
  scrolling main at 1440×1000 and 1280×800 (state/step/problem count/age readable); reload
  keeps it collapsed; the collapsed header names current state/step/problem count; expanding
  shows at most 5 problems plus show-all and 10 recent steps; topbar Build expands and scrolls
  the panel into view; table scrolling still works and the drawer/Activity scrim are
  unaffected; Activity shows plan/session events with no `build.*` rows; the toggle reveals
  them. Evidence: worktree `.scratch/ui-check/d1-1440x1000-*`, `d1-1280x800-*`,
  `d1-table-scroll-result.json`.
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

- 2026-12-26 — **implemented (worker `reliability`, session `reliability-20261226`)** on branch
  `zcode/dashboard-reliability` @ `46bcd23` (base local main `63b836e`; current shared main is
  ahead only in plan docs).
  - Steps 1–8, 10 (docs/gate) complete. Step 9: `scripts/seed-demo.sh` non-loopback guard
    (`--allow-remote` required; `SEED_API`/`AGENTHQ_API` target support) + exact cleanup
    procedure in `docs/operations.md`; production demo-row cleanup and live count verification
    left to the lead as instructed.
  - **Step 4 correction from the code:** `build.problem` rows are appended to the **main
    `events` table** (payload carries `fingerprint`), not `build_step_events` (that row has no
    `step`). Retention is therefore a new `IEventStore.PruneBuildProblemsAsync` in both event
    stores (SQLite `json_extract`, Pg `payload::jsonb ->>`) called from
    `BuildService.PruneAsync` with 48 h / 50 per fingerprint; other event types untouched.
    `BuildService` also prunes the build store as before.
  - **Step 5 lead extension** implemented in `PlanService.RefreshPlanDirectoryAsync` (reindex
    on equal progress, skip abandoned) + `IPlanStore.ReindexContentAsync` in both stores; the
    empty-hash first-index path uses `IndexContentAsync` from the watcher. A test registers a
    stale-hash sibling with equal progress: hash updated, `updated_at`/version unchanged, 0
    `plan.updated` events; an abandoned sibling with a stale hash is not touched.
  - **Step 8 lead scope addition:** `inProgress` lane AND count exclude blocked rows; blocked
    in-progress rows are only in `attention.blocked` and never `stalled`. PlanBoard docs,
    `docs/features/activity-dashboard.md`, MCP tool description/`docs/features/mcp.md` and
    tests updated. Build liveness: `build.step` per session within 15 min →
    `sessionLive=true`; `activeSessions[].source` is `build` when the build step is what makes
    the session live, `registry` when the registry row is fresh (30 min).
  - **Tests:** 12 new tests: `BuildReliabilityTests` (6: read-only status, problem dedupe,
    slow resolve/reopen, lease-release snapshot close, 48 h/50 retention, currentStep idle),
    `SiblingReindexTests` (1), first-index in `WatcherAndEventIntegrationTests` (1),
    `PlanBoardTests.Build_Liveness_And_Blocked_InProgress_On_The_Board`,
    `ActivityDashboardTests.Build_Step_Liveness_And_Blocked_InProgress_On_Dashboard`,
    `WebUiContractTests.BuildPanelIsCollapsedBelowTheBoardAndBuildActivityIsHiddenByDefault`,
    `PostgresHubTests.Build_Problem_Dedupe_Event_Prune_And_Session_Activity_On_Postgres`.
    Full suite: **401 passed, 4 skipped (LiveSmokeTests, `AGENTHQ_LIVE` off), 0 failed of 405**
    via `dotnet test tests/AgentHQ.Tests --no-build --settings .scratch/runsettings-lowparallel.xml`
    (`MaxParallelThreads=3`). The canonical parallel `scripts/test.sh` full run hit
    pre-existing timing flakes in watcher/SSE tests under the current laptop load (load avg
    ~20–30, 15 GiB swap; `SpokeE2eTests.Routed_command_claims_on_sse_even_when_heartbeat_is_long`
    at ~5.01 s, `RegistrationGapTests.WatcherAdoptsFileUnderDoneDirectoryAsDone` at 15 s,
    `MultiFilePlanTests.PartFileEditBumpsUmbrellaVersionAndProgress` at 8 s). A baseline
    worktree at `63b836e` reproduced `RegistrationGapTests.WatcherAdoptsFileUnderDoneDirectoryAsDone`
    under the same load, so this is environmental, not from this branch; the low-parallel full
    run above is 405/405 green.
  - **UI evidence (scratch hub :5399, hub mode, temp data under worktree `.scratch/hub-data`,
    seeded with `scripts/seed-demo.sh` + 9 build problems / 15 recent steps):** headless
    Chromium/Playwright DOM+JSON result saved at `.scratch/ui-check/result.json`, screenshots
    `01-initial-board-build-collapsed.png`, `02-build-expanded.png`,
    `03-activity-build-hidden.png`, `04-activity-build-shown.png`. Observed: board first
    (`boardTop=52` < `buildTop=1012`), Build collapsed on load, summary
    `stale · idle · 9 open problems · snapshot 3m ago`; expanded shows 5 problems + `Show
    all (9)`, 10 recent steps, show-all → 9; collapse persists (`localStorage=1`) and survives
    reload; Activity has 25 plan rows, 0 build rows, breakdown `in view: 25 plan`; toggle on
    shows build.problem/step/snapshot (25 build rows, breakdown `25 plan · 25 build`); toggle
    off removes them; 0 console errors, 0 non-2xx responses. `node --check app.js` clean.
  - **Handoff:** branch is committed, clean, and rebase-ready (only plan-doc commits on main
    since base). No push, no deploy. Lead to land after independent verification; live demo
    cleanup + V5/V6 live probes + deploy/verify remain lead-owned.

- 2026-12-26 — **V4 D1 fix + D2/D3 follow-ups (worker `reliability`), rebased onto current
  main `bd0b7bb` (contains `838101f`; branch base `1c14feb`).** Branch commits: `d7345e9`
  (original implementation, rebased) + `42ec34f` (this fix). This shared-main plan commit adds
  this entry.
  - **D1 (V4 fail):** `main` now scrolls (`overflow-y: auto; overflow-x: hidden`) with
    `#board { height: 100%; flex: none; }`; `main` is in the thin-scrollbar selector lists.
    Verified headless Chromium/Playwright on a scratch hub (:5399, 10 plan rows): at
    1440×1000 and 1280×800 the board is first (`boardTop=52`, board height = viewport − 52),
    Build is collapsed, `main.scrollHeight` > `main.clientHeight` (1021>948 / 821>748), a wheel
    over the table brings the collapsed summary header into view (`summaryInViewport=true`;
    e.g. summary top 954 at 1440×1000; text `stale · idle · 9 open problems · snapshot 32m ago`),
    reload stays collapsed (explicit collapse stores `agenthq.buildPanel.collapsed=1` and
    survives reload); topbar Build expands and scrolls the panel header to the topbar edge
    (1440×1000 panel fully in view; at 1280×800 the expanded panel is taller than the viewport,
    header lands at top=52 and the bottom is reachable by further main scroll —
    `bottomInViewport=true` at max scroll); expanded shows 5 problems + `Show all (9)` → 9 and
    10 recent steps; drawer/scrim/Activity remain fixed and close cleanly; 0 console/page
    errors, 0 non-2xx. With 40 plan rows in the scratch repo, `#table-wrap` scrolls first at
    1280×800 (wrap scrollTop 500, main 0, board height stays 748) and after the table reaches
    its end the wheel chains to main, revealing the Build summary. Evidence:
    `/home/andy/.zcode/worktrees/agent-hq/dashboard-reliability/.scratch/ui-check/d1-1440x1000-result.json`,
    `d1-1280x800-result.json`, `d1-table-scroll-result.json`, and the screenshots beside them.
  - **D2:** `scripts/seed-demo.sh` strips the scheme, then takes a bracketed IPv6 literal whole
    before stripping `:port`/`/path`. `SEED_API=http://[::1]:1` now passes the loopback guard
    and reaches curl; `http://192.168.0.178:5317` still refuses; `--allow-remote` still warns
    then proceeds. `bash -n` clean.
  - **D3:** `docs/features/mcp.md` `get_build_status` row now states reads are side-effect-free
    (no slow-step evaluation, event append, problem open or `seen` bump — ingest only) and
    documents the `lease-release` snapshot close (empty or held by another), matching
    `docs/operations.md`.
  - **Tests:** `node --check src/AgentHQ.Api/wwwroot/app.js` clean. `scripts/test.sh` full run
    after rebase: **429 passed, 4 skipped (LiveSmokeTests, `AGENTHQ_LIVE` off), 0 failed of
    433** (local 17:58). One preceding full-parallel run hit the known pre-existing timing
    flake `SpokeE2eTests.Routed_command_claims_on_sse_even_when_heartbeat_is_long` (~5.0 s cap)
    and passed on retry; no test files were changed by this fix.
  - Steps 9 and 10 remain unchecked for their lead-owned live parts (production demo cleanup,
    deploy, post-deploy verify).

### 2026-12-26/27 — landed, deployed, live-verified, archived (lead)

- **Landing:** D1 fix (`42ec34f`) independently re-verified PASS (dashboard-verify: `.scratch/verify-reliability/ui/reverify.json`, `r2-1440-*`, `r2-1280-*`, `full-suite-2.out`; 429 passed / 0 failed / 4 skipped). Merged to main as `bab7fe8` (CI run **52028914918**: build-and-test + deploy success). Hub image `agent-hq:bab7fe8` started 2026-12-27T00:10:06Z. Laptop spoke rebuilt/deployed from the same main (`scripts/agent-hq-deploy.sh`): release `20261227T001157Z-bab7fe8`, healthy after 16 s, current switched.
- **V1 live PASS** — 10 consecutive `get_build_status` calls on the deployed hub: `lastEventSeq` 332436 → 332436 (0 events), `currentStep: idle`.
- **V3 live PASS** — before: `events` total 40,835 with build.problem backlog; hub prune at 00:10:22Z logged `events.prune build.problem removed=291601`. After: build.problem events **444** (was **292,041**); `over50 = 0` (max 50 per fingerprint), `older48h = 0`; 11 fingerprints within bounds. `build_problems` table: 25 rows (13 open, 12 resolved); `get_build_status` shows 13 open problems. The 292k storm is gone.
- **V4 live PASS (with a board-length nuance)** — production hub, 1440×1000, real `/login`: on load board first (`boardTop=52`, height 948), Build collapsed, `main` overflow-y auto; summary text after the fetch settles: `fresh · idle · 13 open problems · snapshot 48s ago` (the first paint briefly reads `collapsed · no snapshot yet` before `/build/status` returns); topbar Build expands and scrolls (`buildTop=52`, `mainScrollTop=960`); 5 problems → `Show all (13)` → 13; 10 recent steps; three states persist across reload; Activity 9 plan rows / 0 build → toggle 50 rows / 41 build → off 9 / 0; Now chip 31 of 402 once the filter applies (~1 s). **Nuance:** on the full 402-row board a wheel over the table scrolls the table first (internal scroll), so the collapsed summary below the fold is reached by the topbar Build button (one click) — or after the table reaches its end; the scroll-reachability verified in scratch at 28/40 rows holds when the table is short. Console errors: only the pre-existing `/favicon.ico` 401; 0 failed responses/requests. Evidence: `~/.nastv/verify-reliability-live/live-ui-result.json`, `live-01..05-*.png`, `now-probe.cjs`, `live-06-now.png`.
- **V5 live PASS** — `get_dashboard {windowDays:7}`: counts `{inProgress:5, queued:4, verificationQueue:5, recentlyFinished:54, blocked:0, stalled:4, attention:9}`, activeSessions 3. Manual recount (list_plans): inProgress 5 = implementing 2 + verifying 2 + fixing 1; 402 plans / 18 repos, no demo slug or demo repo; blocked 0 so absent from stalled; Cursor qa-batch `epg-matcher-and-suggestions` (`session bc-94791888…`) is `sessionLive=true`, `stalled=false`, in activeSessions with `source:"build"`; `canary-01` and `soak-wipe` also active (`source:"build"`). `build-queue-reliability` reads stalled because the canary harness posts build activity under its own session ids, not the plan's recorded `bc-2ff42d03…` — filed as finding `agenthq/plan-stalled-despite-harness-build-activity`.
- **V6 live PASS** — after the laptop spoke restart (00:12:35Z, `bab7fe8`), 0 `plan.updated` / `sibling-registered` events from re-indexing; the only recent plan.updated is the canary plan-doc commit at 00:11:45Z before the upgrade; watcher re-point moves (QA landings) are intended.
- **V7 PASS** — full suite green (worker + verifier: 429 passed / 0 failed / 4 skipped; CI build-and-test success), `node --check` clean, deploy check green, live probes recorded, worktree removed, branch merged, plan archived.
- **Step 9 (lead-owned)** — production demo cleanup was completed earlier on 2026-12-26 (spoke SQLite `-tmp-agenthq-demo-repo` 10 plans + dependents + repo; hub PG `-data-demo` 2 plans and `-tmp-hub-mirror-agent-hq` repos; backups in `~/.nastv/backups/agent-hq-demo-cleanup-20261226T231540Z/` and `~/agent-hq-backups/hub-20261226T231540Z.sql.gz`); live verification above confirms no demo rows/repos; `seed-demo.sh` non-loopback guard verified (D2).
- **Also filed:** `deploy/frontend-recreate-brief-api-outage` (from E1's live run; frontend-only restart briefly refused :8500 while backend was up).

### 2026-12-27 — archived; row closed done (lead)

All criteria pass with live evidence (entry above). The lead archived this file to
`docs/plans/done/dashboard-reliability.md`, removed the merged worktree/branch, and closed the
hub row `verified → done`.
