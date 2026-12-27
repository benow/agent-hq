Worktree: plan-report-metadata · Branch: zcode/plan-report-metadata · Started: 2026-12-27

# plan-report-metadata — a plan record that can be reported from, not just tracked

## Decision

**What we have now.** Agent HQ's overview carries slug, status, repository, progress, updated
and blocked. A daily user-perspective report ("what landed, what it means, what it unblocks,
what is waiting on Andy") can only be written by opening every plan's full markdown through
`read_plan` (one plan was 21.5k chars). `get_events` has the right rhythm but transition events
are thin: no actor harness, no one-line note guarantee, and bulk ledger/supersede operations
look like ordinary transitions by timestamp. `dependencies` is a real table and is exposed on
`read_plan`, but almost never populated (no way to set it from a plan doc or the MCP). Blocked
is a boolean in the overview without its reason or who it waits on. Done plans do not say
whether they are merged, deployed, or verified by whom.

**What this changes.** Six additive metadata groups, in Linda's priority order, plus actor
harness on transition events:
1. **Title** — the plan's H1, exposed separately from the slug (`title`, keeping `name`).
2. **Summary + userImpact** — author-written one-liners set at plan start and refreshed at
   done. No model writes them; empty when the author has not supplied them.
3. **Relationships** — structured `dependsOn` (existing table), `unblocks` (inverse),
   `supersedes` / `supersededBy`, and `origin` (QA finding id, feature request, Andy request,
   agent discovery, …).
4. **Blocked/waiting as data** — `blockedReason` and `waitingOn` (`andy|agent|external`) in
   `get_overview` and `list_plans`.
5. **Done-state facts** — `landedSha`, `deployedSha` / `deployRunId`, `verifiedBy`,
   `verifiedAt`, `doneAt` recorded on the plan.
6. **Report-shaped read + event shape** — `get_daily_digest(since, until)` read-only MCP tool
   (same reader role) returning the changed plans with the fields inline; transition events
   carry seq, at, planId, slug, type, fromStatus, toStatus, actor, actorHarness, note, with
   distinct event types for bulk/supersede housekeeping vs genuine transitions.

**What it is worth.** The morning report becomes one read instead of overview + N `read_plan`
calls; "waiting on you" and "what landed and is live" become queries rather than inference;
abandon sweeps read as housekeeping ("11 superseded player plans retired") instead of a burst
of status changes; credit and plan-quality comparison across harnesses (DSH, Cursor, GLM,
Grok) is possible from the event stream.

**Where it stands today.** Live: slug-based plans, `plan_dependencies` table, `plan.blocked`
event, status history with actors, `get_events`, `get_overview`/`list_plans`/`read_plan`.
Built but unused: `plan_dependencies` (no MCP or plan-doc path populates it). Not built:
everything in items 1-6.

**Decision asked:** none — Linda's spec relayed by Andy on 2026-12-27; priority is Linda's
(summary+userImpact first, daily digest last). Additive only: no lifecycle, write gate, or
reader-role change.

## Requirements

### R1 — title
- `PlanRow` gains `Title` (SQLite + PG migration). Parsed deterministically from the plan
  markdown's first `# ` (H1), trimmed (≤ 200 chars); fall back to the existing `Name` when the
  document has no H1. Backfill on next file index for existing plans (no re-index storm).
- Exposed as `title` in `get_overview`, `list_plans`, `get_plan`/`POST /plans` response and the
  board/dashboard payloads; `name` stays for compatibility. UI may show `title` in cards/drawer
  where `name` is shown today (keep the slug visible as secondary metadata).

### R2 — summary and userImpact (highest priority)
- `Summary` (one sentence, ≤ 240 chars) and `UserImpact` (1-2 sentences, ≤ 400 chars) on the
  plan record (migration, both providers). They are **author-written**; the hub never generates
  or rewrites them with a model. A deterministic `summary` fallback may reuse the R1 description
  extraction for old plans, clearly documented; `userImpact` has no derived fallback (empty
  means the author has not stated it).
- Author surfaces: (a) plan markdown convention documented in the plan-doc guide and added to
  the `/plan:start` template ("Summary:" / "User impact:" lines in the plan header block, set
  at start and refreshed at done); (b) MCP `set_plan_metadata` (or one metadata tool) and REST
  equivalent to update title/summary/userImpact/origin/relationships/waitingOn for a plan,
  including spoke-routed plans, with who/when recorded; (c) `submit_plan` and `POST /plans`
  accept them (or parse them from the markdown). File and DB stay consistent: a plan-doc parse
  updates fields the doc declares; an explicit metadata write is not silently reverted by a
  parse that does not carry that field.
- Exposed as `summary` and `userImpact` in `get_overview`, `list_plans`, `get_plan`, and
  `get_daily_digest`. Validation errors are clear (length; not silent truncation).

### R3 — relationships and origin
- `dependsOn`: populate the existing `plan_dependencies` table from the plan doc (a documented
  `Depends on:` header/`Dependencies` section naming slugs or ids) and from the metadata tool;
  unresolved slugs are a warning, never a silent drop. Expose ids + slug + status on
  `read_plan`/overview rows.
- `unblocks`: derived inverse of `dependsOn` (no separate storage), exposed as
  `unblocks: [{id, slug, status}]`.
- `supersedes` / `supersededBy`: a relation table (or columns) recording plan→plan
  supersession; an abandon sweep marks the superseded plan with the successor so reports and
  `list_plans` can say "superseded by X". Never delete history.
- `origin`: short free-text provenance (e.g. `QA finding F63.2`, `feature request #123`,
  `Andy request 2026-12-27`, `agent discovery`), ≤ 240 chars; exposed in all plan reads.
- `list_plans` accepts `superseded=true/false` only if it falls out cheaply; otherwise the field
  is enough for the report.

### R4 — blockedReason and waitingOn
- `waitingOn` (`andy|agent|external`, nullable; case-insensitive input; any other value is a
  clear error) on the plan (migration). `blockedReason` already exists — expose it in
  `get_overview` and `list_plans` rows (it is currently missing there).
- The blocked-set path (MCP tool and REST) accepts `blockedReason` and `waitingOn`; clearing
  blocked clears or keeps them as the tool documents. `get_overview`'s `blocked` array and a
  `waitingOn` summary (counts by who) make "waiting on Andy" a direct query. Existing blocked
  data is preserved.

### R5 — done-state facts
- On the plan record (migration): `landedSha`, `deployedSha`, `deployRunId`, `verifiedBy`,
  `verifiedAt`, `doneAt`. Populated when supplied on the transition/outcome call
  (`update_plan_status` / a `record_plan_outcome` tool, same state machine) or REST; optional
  and never inferred by the hub. `verified` records `verifiedBy`/`verifiedAt`; `done` records
  `doneAt` and the landed/deployed facts; leaving a terminal status clears the terminal-only
  facts. `doneAt` is distinct from `updated`.
- Document the caller contract: `/plan:done` and `nastv-hq-close.sh` pass landedSha/deployedSha/
  deployRunId where known; the report must distinguish "merged" (landedSha present) from
  "live" (deployedSha/deployRunId present). No automatic GitHub/deploy queries in the hub.

### R6 — event shape and actor harness
- Every status transition event (`plan.status_changed`, and the blocked/unblocked events)
  carries at least: `seq`, `at`, `planId`, `slug`, `type`, `fromStatus`, `toStatus`, `actor`
  (actor type/session), `actorHarness`, and `note` (one line when the actor supplied one).
- **Actor harness is explicit, not guessed from session UUIDs:** write tools (`update_plan_status`,
  `set_plan_blocked`/blocked path, metadata, claim/outcome tools) accept an optional
  `harness` (e.g. `dsh`, `cursor`, `glm`, `grok`, `unknown`); it persists on the history row
  and the event. When omitted, record a clearly-defined `unknown`/legacy value; no vendor API
  calls. Expose harness in `read_plan` history and `get_events`.
- Distinct event types (or a documented `bulk` flag) separate bulk ledger/supersede work from
  genuine transitions: reconciliation/archive sweeps emit `plan.reconciled`/`plan.bulk_*`
  (including supersession), never a fake `plan.status_changed` stamp at one shared second.
  Document the event-type vocabulary in `docs/features/events.md`; the UI `describe()` and
  report filter must treat them as housekeeping.

### R7 — get_daily_digest (last)
- Read-only MCP tool `get_daily_digest(since, until)` (timestamps; validate since < until,
  max range documented) returning the plans that changed status in the window, with title,
  slug, status, summary, userImpact, dependsOn/unblocks/supersedes/supersededBy, origin,
  blockedReason, waitingOn, and done-state facts inline, plus the transition (from→to, at,
  actor, actorHarness, note). Ordered deterministically (time, then slug). Bulk/supersede
  housekeeping is marked so a report can separate it from a real day's work; no full markdown.
  Add it to the reader MCP catalog so the external reader role can call it (no role change),
  and verify through the public door that `get_overview`/`list_plans`/`get_daily_digest` now
  carry the new fields. Docs in `docs/features/mcp.md` + `docs/features/api.md`.

## Backfill and authoring
- New plans: `/plan:start` template + `submit_plan` description + plan-doc guide tell the author
  to write Title (H1), Summary, User impact, Origin, and explicit relationships at start;
  `/plan:done` refreshes Summary/User impact and supplies done facts.
- Existing plans: title backfills from H1 on re-index; summary may use the deterministic R1
  fallback; userImpact/origin/relationships are authored. The lead may author these for the
  plans touched 2026-12-26/27 (dashboard-reliability, plan-ledger-reconcile,
  dashboard-evidence-and-filters, agent-hq-collision-guards, 02-auth,
  linda-agent-hq-access, live-video-pause) via the metadata tool — never invent user impact
  for historical plans.

## Acceptance / Verification
1. Unit tests: H1 title parse/fallback/backfill; summary/userImpact validation + no model
   fallback for userImpact; metadata merge rules (doc parse vs explicit write); dependency
   parse + unresolved warning + unblocks inverse; supersession both directions; origin
   round-trip; waitingOn validation + blockedReason in overview/list; done-state set/clear;
   event payload shape incl. actorHarness and note; bulk/supersede event typing; digest window
   boundaries, ordering, housekeeping marking.
2. API/MCP tests: `get_overview`/`list_plans` include the fields; `set_plan_metadata` +
   outcome tool round-trip incl. spoke projection; `get_daily_digest` reader-role allowlisted
   and returns the inline fields; no lifecycle/write-gate change (existing suite proves).
3. `scripts/test.sh` green + `node --check src/AgentHQ.Api/wwwroot/app.js`; docs updated
   (`docs/features/mcp.md`, `api.md`, `events.md`, `plan-lifecycle.md`, plan-doc guide).
4. Live proof after landing: MCP `get_overview`/`list_plans` show title/summary/userImpact/
   relationships/waitingOn/done facts for the plans touched that day; a live `get_daily_digest`
   for 2026-12-26..27 returns those plans with done facts and distinguishes bulk events;
   external reader door probe (with the external key) lists `get_daily_digest` and returns it
   read-only, writes still refused. Evidence in the plan Status Log.
5. Feature write-up + short recording (or named skip) and summary link.

## Sequence and collision note
- This plan touches the same files as `dashboard-evidence-and-filters` (description parsing,
  migrations, PlanRow, overview/tools) and `agent-hq-collision-guards` (PlanRow, migrations,
  plan tools/events, claims). It starts **after** those two have landed and their migrations
  are numbered, and rebases onto their commits. Do not implement concurrently with them.
- Do not modify the lifecycle states, the write gate, or the reader role. Everything is
  additive metadata and read-only reporting.
