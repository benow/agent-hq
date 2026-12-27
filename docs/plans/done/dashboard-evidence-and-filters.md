Worktree: dashboard-evidence-and-filters · Branch: zcode/dashboard-evidence-and-filters · Started: 2026-12-27

# dashboard-evidence-and-filters — terse plan descriptions, completion evidence, and a readable board

## Decision

**What we have now.** The dashboard shows that work exists but not what it *is* or what it *did*.
Clicking a task opens the full plan markdown behind a bare name, so a reader who is not the author
cannot tell in one line what the task is; finished plans show no record of what was built, where the
proof lives, or how to see it; the status filter is a single-select that cannot express "anything
active"; and "Recently finished" is a 7-day bucket (55 rows on 2026-12-27) that buries the last
half hour. Feature write-ups (`/summary`, `/feature-videos/{id}`) exist for 16 features but are not
linked to the plans they describe and are not reachable from the dashboard.

**What this changes.**
1. **Terse description, captured once.** Plans get a short `description` at creation/submission
   (REST `POST /plans`, MCP `submit_plan`, UI submit dialog) or a deterministic fallback taken from
   the plan's own first Summary/Decision/Goal sentence when none is given. It is shown in the
   drawer header, the table rows, and the board cards. No AI summary — the hub stays deterministic.
2. **Completion evidence for finished plans.** Feature write-ups can be linked to a plan and carry
   a `howToView` line. A decided/verified/done plan shows an **Evidence** block in the drawer:
   linked write-up title + body + video link, the plan's checked steps, the Status Log / history
   timeline (who, when, what commit), and a how-to-view line. Existing 16 write-ups are backfilled
   to their plans where the match is unambiguous. The top bar gets a "What's new" entry to
   `/summary`; the Recently finished lane says what it is and how to see the evidence.
3. **Status filter that can say "active".** Replace the single `<select>` with a multi-select
   checkbox menu (All toggle, active/all presets, persisted in localStorage) that composes with the
   existing Ready / Blocked / Now chips, repo, search, and views. Active = not
   done / abandoned / deferred / cancelled.
4. **Recently finished is the last 30 minutes.** The board lane, its count and header, and
   `get_dashboard` default to a rolling 30-minute window (`finishedMinutes`, default 30); the Table
   keeps the full history. `get_dashboard` may still ask for a 7-day finished count, but the board
   lane itself is the half hour.

**What it is worth.** A reader of the board can answer "what is this task?", "is it finished, and
how do I see the result?" and "show me everything active" without opening raw markdown or asking
the author. The dashboard stops mixing days-old closures with the current activity.

**Where it stands today.** Live: board, table, drawer, single status filter, 7-day Recently
finished, 16 write-ups under `/summary`. Built but switched off: plan↔write-up link (no column, no
API). Not built: all four items above.

**Decision asked:** none — Andy asked for these on 2026-12-26/27 ("clicking a task shows only the
name…", "recording of the implementation… how to view/demonstrate", "a filter for active statuses",
"recently finished… if older than half an hour then disappear"). Approved: "proceed with all".

## Requirements

### R1 — plan description
- `PlanRow` gains `Description` (nullable text). Migration adds the column for SQLite and
  PostgreSQL (`PlanStore`/`PgStores` migrations; follow existing migration numbering rules).
- Accept an optional `description` (≤ 240 chars, trimmed) on `POST /plans`, MCP `submit_plan`, and
  the submit dialog. Validate length (400/422 with a clear error, not silent truncation).
- If omitted/empty, derive deterministically at creation: first non-empty sentence (≤ 240 chars) of
  the plan's `## Summary`, `## Decision` ("What this changes" paragraph if present), or `## Goal`
  section; strip markdown emphasis/code ticks; if no section, first non-heading sentence of the body;
  if none, `""`. Recompute fallback only while description is empty; never overwrite an explicit
  description on re-index.
- Expose `description` in `GET /plans`, `GET /plans/{id}`, the board payload, `list_plans`, and
  `get_plan`; it must survive spoke projection (add to wire DTO both directions; projection
  round-trip must not drop it).
- UI: drawer header under the name; table row secondary line (CSS single-line ellipsis; full text
  in `title`); board card one-line clamp (max 2 lines). Must not break the phone layout.
- Do not put the description into `plan_status_history`; it is plan metadata.

### R2 — completion evidence
- `FeatureWriteupRow` gains `PlanId` (nullable) and `HowToView` (nullable text, ≤ 400 chars). API:
  `feature_writeup_record` accepts optional `planId` + `howToView`; validation rejects an unknown
  planId. `feature_writeup_list*` returns them. Store migration both providers.
- Backfill (idempotent migration or a one-shot script run by the deploy) links existing write-ups
  to plans where the title/body clearly names one plan: match by plan name/slug or by a plan
  keyword unique among plans; never guess when two plans match. Record the unresolved ones in the
  plan's Status Log rather than forcing a link.
- Drawer: for plans in verified/done (and optionally implemented), add an **Evidence** tab/section
  next to Plan/History/Messages showing: linked write-ups (title, body, "How to view", link to
  `/feature-videos/{id}` and `/summary`), checked steps summary, and the status-history timeline
  (existing History tab data). For non-terminal plans show nothing or a one-line "Not finished
  yet". Keep the existing Plan/History/Messages tabs working.
- Top bar: a "What's new" link to `/summary`. Recently-finished lane header includes a one-line
  hint that finished work has evidence under its plan.

### R3 — multi-select status filter
- Replace `#filter-status` with a checkbox menu (accessible button + popover; click-outside/Escape
  closes; keyboard usable). Options = every lifecycle status the API can return, in lifecycle
  order, plus **All** and **Active** shortcuts. Active preset = all statuses except
  done, abandoned, deferred, cancelled (case-insensitive). Selecting none behaves as All.
- Filter state is multi-select and persisted (`localStorage`), survives reload to the same view;
  composes (AND) with Ready/Blocked/Now chips, repo, search, and saved views. Counts on chips and
  the board header must reflect the filter (or state clearly what they count).
- The filter must cover board and table identically. No status code is silently dropped: any
  status in the data not in the list is still selectable/searchable — enumerate known statuses and
  keep an "Other" fallback if the server returns an unknown code.
- Add a small pure function (module-scope in `app.js` so tests can exercise it) for
  active/multi-select matching; UI contract tests for defaults + persistence.

### R4 — 30-minute recently finished
- `PlanBoard.Build` takes a finished window in minutes; `DefaultFinishedMinutes = 30`.
  `finishedCutoff = now.AddMinutes(-finishedMinutes)`. `recentlyFinished` and its cap apply to
  that window. In-progress/queued/verification/blocked/stalled are unchanged.
- `GET /dashboard` accepts `finishedMinutes` (default 30; clamp 1..10080). `get_dashboard` MCP
  gains `finishedMinutes` with default 30 (keep `windowDays` accepted as a deprecated input for
  a finished-in-7-days count, e.g. expose `recentlyFinished` for the half hour and
  `finishedInWindow`/metadata for the old window; do not silently change what existing callers
  read without documenting it). No callers should break: search the repo for `windowDays` and
  update tests, docs, and the board JS.
- Table/view = full history (no window); board lane = last 30 minutes. Header text states the
  window and count (e.g. "Recently finished · last 30 min · 2").
- Docs: `docs/features/web-ui.md`, `docs/features/mcp.md` (get_dashboard + submit_plan
  description), `docs/operations.md` if relevant.

## Acceptance / Verification

1. Unit tests: description extraction (each fallback path, markdown stripping, length, no
   overwrite on re-index); writeup plan link validation + howToView; active/multi-select matching
   (each preset, unknown status, empty = all); board cutoff exactly 30 min (29:59 in, 30:01 out),
   `finishedMinutes` override, 7-day compatibility.
2. API/MCP tests: `submit_plan` + `POST /plans` description round-trip; spoke projection preserves
   description and write-up link; `get_dashboard` default is 30 minutes; list/get include fields.
3. `scripts/test.sh` full suite green (report counts; no new skips) + `node --check
   src/AgentHQ.Api/wwwroot/app.js` + UI contract tests.
4. Live proof (after landing): on the hub dashboard, a task row/card shows its terse description;
   opening a done plan shows Evidence with its linked write-up and video; the filter menu can select
   Active and several statuses, persists after reload, and combines with a chip; Recently finished
   shows only ≤30-minute rows and a `finishedMinutes` MCP call matches. DOM snapshot + screenshot.
5. A feature write-up + short recording (Playwright frames→ffmpeg or similar) of these changes,
   linked to this plan's `planId` and published with a "How to view" line; the summary link is
   sent to Andy.
6. Status Log records commits, suite counts, live probes, and any backfill decisions.

## Out of scope / non-goals
- No AI-generated summaries in the hub (deterministic only).
- No change to the plan state machine or separation of duties.
- No redesign of the plan markdown view or the activity feed.

## Status Log

- 2026-12-26 — **implemented (worker `dashboard-evidence-and-filters`)** on branch
  `zcode/dashboard-evidence-and-filters`: commits `78f68ac` (backend R1/R2/R4 + docs/tests) and
  `22439a7` (web UI R1–R4 + UI contract tests), rebased cleanly onto `origin/main` `cc9ea78`
  (no conflicts; originally `5646606`/`9eb849b` on base `e5fcefa`). Branch left local, not
  pushed, not merged; hub row untouched (lead owns transitions/landing).
  - **R1:** `PlanDescription` deterministic fallback (Summary → Decision "What this changes"
    paragraph → Goal → non-heading body; markdown stripped, ≤240 chars, explicit >240 refused
    422/MCP error, never truncated) + explicit-description validation on REST `POST /plans`,
    MCP `submit_plan`, UI submit dialog, and spoke-routed submits. `plans.description` +
    `worker_plans.description` (SQLite `0013_PlanDescription`, PG `0011_PlanDescription`),
    `SetDescriptionIfEmptyAsync` compare-and-set so re-index/backfill never overwrite explicit
    values; idempotent startup `PlanService.BackfillDescriptionsAsync` fills pre-existing empty
    rows from their files. Exposed in `GET /plans`, `GET /plans/{id}`, `/overview`, `/dashboard`
    cards, MCP `list_plans`/`get_overview`/`read_plan`/`submit_plan`, and through
    `SpokeSnapshotBuilder` → `WorkerPlanRow` → `worker_plans` → `FleetService` projection
    (round-trip tested).
  - **R2:** `feature_writeups.plan_id` + `how_to_view` (SQLite `0014_FeatureWriteupLinks`, PG
    `0012_FeatureWriteupLinks`), store/interface fields and list-by-plan/unlinked/link-if-empty
    methods. `POST /api/feature-writeups` and MCP `feature_writeup_record` accept optional
    `planId` (validated against hub plans AND spoke projections; unknown → 422/`ok:false`) and
    `howToView` (≤400 chars); `GET /api/feature-writeups/{id}`, `/unseen`, `/api/feature-writeups/plan/{planId}`
    and MCP `feature_writeup_list_unseen` return both; `GET /plans/{id}` returns `writeups`
    and MCP `read_plan` carries them. Drawer has an **Evidence** tab (for
    implemented/verifying/verified/done): linked write-ups with title/body/How-to-view +
    video/write-up/What's-new links, checked-steps summary, status-history timeline;
    non-terminal plans show a one-line "Not finished yet". Topbar **What's new** links
    `/summary`; Recently finished header carries the evidence hint.
  - **R2 backfill decisions (preview against live hub read-only on 2026-12-26; 18 existing
    write-ups, 404 plans):** 9 unambiguous matches (`plan-ledger-reconcile`,
    `agent-hq-phone-layout`, `qa-manage-users-flag`, `activity-dashboard`,
    `settings-keyword-search`, `qa-chat-attachment-upload`, `in-app-problem-guides`,
    `calendar-plugin`, `feature-summary-page`). **Unresolved, left unlinked (not guessed): 9** —
    ambiguous: "Agent HQ's board is readable and the Build panel tells the truth", "Recordings
    can be stopped or cancelled from the list", "Live and Music links stay on NASTV", "Metadata
    settings now shows every field on one page", "Finished recordings play from the Recordings
    page", "Music Play follows the current speaker", "Decode mode moves to Known Devices",
    "Recordings list only items that still have a file"; unmatched: "Search waits for three
    characters". `FeatureWriteupService.BackfillPlanLinksAsync` runs idempotently at hub
    startup after migrations and logs `scanned/linked/ambiguous/unmatched` plus each unresolved
    title/candidate list; re-running changes nothing. (Preview used the final matcher; live
    counts may shift if new write-ups/plans arrive before deploy.)
  - **R3:** `#filter-status` select replaced by an accessible button + checkbox popover
    (`#status-filter-btn`/`#status-filter-menu`), lifecycle order (all `PlanStatusCodes`
    codes + unknown statuses under Other), All/Active shortcuts, empty selection = All, Active
    = all except done/abandoned/deferred/cancelled (case-insensitive), persisted as a JSON
    array in `localStorage` under `agenthq.statusFilter`, click-outside/Escape close, focus
    preserved while toggling, composes AND with Ready/Blocked/Now/repo/search in the Table and
    filters Board lanes + Attention strip with counts/label matching the filter. Pure helper
    functions are marked `STATUS_FILTER_HELPERS_BEGIN/END` in `app.js` and asserted in Node by
    `WebUiContractTests` (plus source/defaults/persistence contract checks).
  - **R4:** `PlanBoard.DefaultFinishedMinutes = 30` (min 1, max 10080), `Build` takes
    `finishedMinutes` with inclusive cutoff `now.AddMinutes(-finishedMinutes)` (29:59 in, 30:00
    in, 30:01 out), legacy `windowDays` only feeds `FinishedInWindow` count; `GET /dashboard`
    takes `finishedMinutes` default 30 clamped 1..10080 plus deprecated `windowDays` (valid
    1..365 → 400 out of range) for `finishedInWindow`; MCP `get_dashboard` gains optional
    `finishedMinutes` default 30 and keeps `windowDays` deprecated, both optional to avoid
    breaking existing callers; Table stays full history; Board lane/header/summary use
    `last 30 min` and count.
  - **Tests:** new `DashboardEvidenceAndFiltersTests` (4 pure + 5 host) and PG coverage
    `ActivityDashboardPgTests.Description_And_Writeup_Links_Persist_On_Postgres`; updated
    `PlanBoardTests`, `ActivityDashboardTests`, `WebUiContractTests`,
    `ActivityDashboardPgTests`. `node --check src/AgentHQ.Api/wwwroot/app.js` clean.
    `scripts/test.sh` full suite: **444 passed, 1 failed, 4 skipped of 449** (all three runs);
    each run's sole failure was one of the known pre-existing timing flakes under parallel load
    — `SpokeE2eTests.Routed_command_claims_on_sse_even_when_heartbeat_is_long` (~5.0 s cap) on
    the pre-rebase runs and `RegistrationGapTests.WatcherAdoptsFileUnderDoneDirectoryAsDone`
    (15 s) on the post-rebase run — and isolated re-runs of both classes passed **16/16**. Web
    UI contract + phone scroll classes after the final focus tweak: 18/18 passed. No new
    skips (only the 4 env-gated LiveSmokeTests).
  - **Not done by implementation worker (by instruction):** no push/merge/deploy; live browser
    DOM+screenshot proof (R3 Active filter persistence/composition, drawer Evidence with live
    linked write-up/video, 30-minute lane, MCP `finishedMinutes` probe) and the post-landing
    feature write-up + short recording remain lead-owned after landing. Hub row status left
    unchanged. No known feature-specific open problems; live backfill unresolved titles are
    listed above for the lead's review.

- 2026-12-27 — **follow-up (worker `dashboard-evidence-and-filters`)** commit `5d5a927` on branch
  `zcode/dashboard-evidence-and-filters` (rebased check: `origin/main` still `cc9ea78`, no
  rebase needed): added an explicit admin link path without changing `feature_writeup_record`
  semantics — REST `PATCH /api/feature-writeups/{id}/link` (same auth as `POST
  /api/feature-writeups`) and MCP `feature_writeup_link` (required `id`, `planId`, `howToView`
  with `""` sentinels). `planId` validated against hub + spoke plans (unknown → 422/MCP error);
  empty/omitted `planId` leaves an existing link untouched (never clears it); `howToView` ≤ 400
  chars, `""` clears the line to null; logs the actor and old/new link, idempotent no-op when
  unchanged, returns the updated row. Store method `UpdateLinkAsync` added to both SQLite
  (`FeatureWriteupStore`) and PostgreSQL (`FeatureWriteupStorePg`). Tests:
  `DashboardEvidenceAndFiltersTests.Writeup_Link_Admin_Path_Validates_Updates_Idempotently_And_RoundTrips_Rest_Mcp`
  + `McpClientTests` tool list. Docs updated: `docs/features/mcp.md`,
  `docs/features/feature-summary.md`, `docs/features/api.md`. Full suite
  `scripts/test.sh`: **446 passed, 0 failed, 4 skipped of 450** (no flake, no new skips).
  `app.js` unchanged (no `node --check` needed).
  - **Verified-mapping backfill call sheet (lead runs after landing):**
    `~/.nastv/feature-captures/backfill-calls.json` — 18 `{id, planId, howToView}` objects from
    the human-verified `~/.nastv/feature-captures/mapping.json` (exact new-writeup `howToView`;
    proposed short lines for the 16 older write-ups grounded in their bodies/routes); note on
    source and uncertain entries at `~/.nastv/feature-captures/backfill-note.md`. No calls were
    run against the live hub.

### 2026-12-27 — landing follow-up: CI timing-flake bound (lead)

- Push `59f26c3` triggered agent-hq deploy run **52036348479**; both attempts failed only
  `SpokeE2eTests.Routed_command_claims_on_sse_even_when_heartbeat_is_long` (claim executed in
  7096 ms then 5242 ms vs the test's 5000 ms cap; 445 passed / 1 failed / 4 skipped; the same
  test passed isolated locally in 4 s). The builds host was at load ~17 (QA holding three UAT
  stacks); the regression this test guards is waiting for the **10-minute** heartbeat, so a 20 s
  bound still proves SSE reactivity. Widened the cap to 20 s (wait 30 s) and the done-directory
  watcher adoption wait from 15 s to 30 s (it flaked once locally under parallel load). This is
  the known timing-flake class (SpokeE2e / RegistrationGap), not a product regression; recorded
  here so the landing evidence is honest. Hub deploy did not run on the red run; the laptop
  spoke had already switched to `59f26c3` and is healthy (new code).

### 2026-12-27 — independent live verification (verifier session `verify-dashboard-evidence-20261227`): PASS

- **Deployed:** hub agent-hq main `d3cbe80` (CI run **52037664806** success; first push `59f26c3` was red only on the pre-existing SSE timing-flake test, fixed in `d3cbe80` — test-only, no product change); laptop spoke release `20261227T011201Z-59f26c3` healthy. Hub `list_plans`/`get_overview` now carry descriptions on all 407 spoke-projected rows; 18/18 feature write-ups linked to plans with `howToView` (9 startup matcher + 9 explicit via `feature_writeup_link` from the verified mapping; the two new write-ups restored evidence for `dashboard-reliability` and `plan-ledger-reconcile`). A spoke restart was needed to push the backfilled descriptions in the snapshot to the hub (the backfill happened after the last snapshot rebuild); recorded as a deployment note — restart the spoke after a hub upgrade that adds projected columns.
- **R1 PASS:** table row/drawer/card show the terse description (`dashboard-evidence-and-filters` "Terse description, captured once."; `dashboard-reliability` "(1) Build monitoring stops writing events when read, emits each problem"; `plan-ledger-reconcile` "One repeatable CLI, dry-run by default."); `.plan-desc` ellipsis + title, 0 overflow; 6 empty-description rows render nothing. MCP `list_plans`/`get_overview` carry it.
- **R2 PASS:** `dashboard-reliability` drawer Evidence shows the linked write-up title/body, `How to view:` line, Watch video (`/feature-videos/d4b12883…`, 206 video/mp4 2.39 MB), Open write-up (`/summary/d4b…`, 200), `/summary` link, Steps 10/10, 7 timeline rows; plan without write-up shows fallback; active plan shows not-finished line; What's new → `/summary`; `read_plan` returns `writeups`.
- **R3 PASS:** filter menu has All + Active + 11 statuses; Active = 165/407 rows, zero terminal statuses, label "Active", localStorage 8-status array; OR(implemented+done)=211; AND with Ready chip = 2/407 (matches `/plans?ready=true`); reload preserves; Escape/click-outside/keyboard/focus work; All=407; Board Active counts match REST.
- **R4 PASS:** board header `Recently finished · last 30 min · 0` (latest finish ~60 min old); `get_dashboard` default `finishedMinutes=30`, `finishedInWindow=56`, `recentlyFinished=0`; `finishedMinutes` 1→0, 60→2, 0→clamped 1, 100000→10080; `windowDays=7` back-compat works; Table 407 rows keeps full history (210 done).
- **R5 PASS:** no console errors except pre-existing favicon; API 200s; Build summary readable; phone 390×844 no overflow; `node --check` OK.
- **No defects found.** Test gaps noted for the future: R3 DOM interactions covered by live probe rather than an automated browser test; `get_overview` description and "description not in history" not explicitly asserted; CSS clamp asserted as source string. Residual risk: the 30-min lane was empty at capture, so non-empty lane rendering was verified via API/MCP + Table, not on-screen cards.
- **Evidence:** `~/.nastv/verify-dashboard-evidence/A-verification.md`, `A-live-probe-result.json`, `A-live-writeup-links.json`, 13 `A-*.png` screenshots and MCP JSONs.

