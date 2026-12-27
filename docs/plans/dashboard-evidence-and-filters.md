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
