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

**Where it stands today (2026-12-27).** Live on the hub and spoke (agent-hq main `5836d0b`,
CI run 52056675010; hub image `agent-hq:5836d0b` and spoke release
`20261227T043033Z-5836d0b`): all six metadata groups and the reader-callable daily digest
(R1–R7). First independent verification failed R2/R3/R6 on the spoke-routed write path; fixes
landed as `2e767b6` and live re-verification passed (see Landing below). Done-state facts are
recorded on A (`d3cbe80`, run 52037664806), B (`866a411`, run 52044450438) and C (`5836d0b`,
run 52056675010). Residual: the hub submit preflight can warn falsely when a dependency's
create is still queued (advisory; the spoke resolves authoritatively).

**Decision asked:** none — delivered. Linda's spec relayed by Andy on 2026-12-27; additive
only: no lifecycle, write gate, or reader-role change.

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

## Status Log

- 2026-12-27 — **implemented (worker `plan-report-metadata`)** on branch
  `zcode/plan-report-metadata`, based on `f361ac6` (main after Plans A and B), rebased onto
  `origin/main` `866a411` with clean integration commits `3a0a6e3` (implementation) and
  `d4f7696` (FleetService null pre-route guard after rebase) + this Status Log commit. Merge
  conflicts were only in the description text of `claim_plan`/`release_plan`
  (`AgentHqTools.cs`) and the three claim/release/write-scope methods in `FleetService.cs`
  where Plan B's verifier-fix landed: both sides kept — the pre-route live-foreign-claim
  refusals remain, with our optional `harness` threaded through. All R1–R7 implemented; no
  push/merge/archive/hub transition.

  **What landed**
  - **R1 title:** `PlanDocument.Title` first H1 outside fences (≤200 trim), fallback Name;
    `plans.title`/`worker_plans.title` (SQLite `0016_PlanReportMetadata`, PG
    `0014_PlanReportMetadata`); exposed in REST/MCP list/detail/overview/dashboard; UI cards,
    rows and drawer show `title || name` with slug still secondary; startup/re-index backfill.
  - **R2 summary/userImpact:** author-written `Summary:` (≤240) / `User impact:` (≤400) header
    lines parsed deterministically; summary fallback reuses the R1 description extraction
    (old rows backfilled, explicit never overwritten); userImpact has no fallback. Exposed in
    list/detail/overview/read_plan/digest. MCP `set_plan_metadata` + REST
    `PATCH /plans/{id}/metadata` (spoke-routed, history `metadata` + `plan.metadata_changed`,
    who/when/harness); over-length/invalid refused (never truncated). Merge rule: doc parse
    updates only declared fields; explicit undeclared writes survive. `/plan:start` and
    `/plan:done` templates (v4) + docs tell authors to write/refresh these.
  - **R3 relationships/origin:** `Depends on:` header or `## Dependencies` bullet list populates
    existing `plan_dependencies`; `unblocks` derived inverse; `plan_supersessions` table for
    `supersedes`/`supersededBy`; `origin`; unresolved slugs return warnings (never silently
    dropped) and are not stored. All exposed as `{id, slug, status}` on list/detail/overview/
    digest and projected through spoke snapshots (`worker_plans` JSON relation lists).
  - **R4 blocked/waiting:** `plans.waiting_on` (`andy|agent|external`, case-insensitive,
    invalid refused); `blockedReason` exposed in get_overview + list_plans + REST overview/list;
    MCP `set_plan_blocked` and REST `PATCH status {blocked, blockedReason, waitingOn}`; overview
    `waitingOn` counts by who; unblocking clears blockedReason + waitingOn (documented); block/
    unblock now record history rows too; existing blocked data preserved.
  - **R5 done facts:** `landedSha`, `deployedSha`, `deployRunId`, `verifiedBy`, `verifiedAt`,
    `doneAt` columns + projection; supplied on `update_plan_status` / `PATCH status`, MCP
    `record_plan_outcome`, REST `POST /plans/{id}/outcome` (same state machine when status given);
    never inferred; done-only fields require done; leaving terminal clears terminal-only facts.
  - **R6 event shape/harness/bulk:** event payloads enriched with `seq`/`at`/`type` at append
    (both stores + spoke merge); transition/blocked/unblocked events carry `fromStatus`,
    `toStatus`, `actor`, `actorType`, `actorSessionId`, `actorHarness`, one-line `note`;
    explicit optional `harness` on write tools (omitted = `unknown`, never guessed); history
    rows + worker_history carry `actor_harness`; reconcile abandons/mark-done and
    `close_archived_plan` emit `plan.bulk_status_changed` (`bulk:true`), supersession emits
    `plan.superseded` (`bulk:true`), metadata/outcome emit `plan.metadata_changed` /
    `plan.outcome_recorded`; UI event `describe()` labels housekeeping.
  - **R7 `get_daily_digest(since, until)`:** read-only MCP tool in `ReaderMcpCatalog.ReadTools`;
    half-open `[since, until)`, `since < until`, max 31 days; ordered `(at, slug, seq)`; inline
    title/slug/status/summary/userImpact/relationships/origin/blockedReason/waitingOn/done facts
    and transition (no markdown); `housekeeping: true` for bulk/supersede; reader-role call test.
  - **Docs/tests:** `docs/features/{mcp,api,events,plan-lifecycle,plan-workflow}.md` +
    feature `AGENTS.md` files updated; new `PlanReportMetadataTests` (11 pure/host tests) and
    updated block-history, reconcile bulk-event, reader tool-list, MCP tool-list tests.

  **Tests:** `scripts/test.sh` full suite **491 passed, 0 failed, 4 skipped of 495** (post-rebase
  final run; skipped are the env-gated LiveSmokeTests). Pre-rebase final run was 488 passed /
  0 failed / 4 skipped of 492. Two intermediate full runs hit known parallel timing flakes
  (`SiblingReindexTests.Stale_Hash...` twice, `RegistrationGapTests.SlugCollision...` /
  `WatcherAdoptsFileUnderDoneDirectoryAsDone`); each class passed isolated (9/9 together;
  registration gap 8/8) and the final full runs were green.
  `node --check src/AgentHQ.Api/wwwroot/app.js` clean.

  **Not done by implementation worker (lead-owned):** no push/merge/deploy, no hub status
  change; live proof after landing (MCP `get_overview`/`list_plans`/`get_daily_digest`, external
  reader door probe, browser DOM+screenshot) and feature write-up/recording send remain
  lead-owned. `nastv-hq-close.sh` lives in the NASTV repo (not touched from this worktree);
  its caller contract for done facts is documented in `docs/features/plan-lifecycle.md` and
  `/plan:done`. No lifecycle state, write-gate, or reader-role semantics changed.

### 2026-12-27 — independent-review fixes (worker `plan-report-metadata-fixes`)

Branch `zcode/plan-report-metadata-fixes` (base `origin/main` `753c3b3`). Fixes the CI failure
and the must/should-fix items from the independent static review; additive only (no lifecycle,
write-gate, or reader-role change).

- **CI failures.** (1) `WorkerTests.SseReconnectWithLastEventIdReplaysOnlyWhatWasMissed` exposed
  a real product race: `SseHub.PublishAsync` awaited every subscriber write, so a client that
  disconnected mid-write threw `OperationCanceledException` through `EventStore.AppendAsync`
  and failed the hub's enqueue. `SseHub` now isolates each subscriber (Debug log, subscription
  ends with its request) with a unit test; the reconnect test passes. (2) `SpokeE2eTests.
  Local_first_when_hub_down_then_exact_once_drain` compared the hub's global `LastSeq`, which
  can still advance from a pre-outage drain/snapshot already in flight when the link goes down
  (CI retry: expected 3, actual 6). The assertions are now actor-scoped (`sess1` status
  changes: none while down, exactly one after drain). (3) The missing `description` spoke DB:
  startup order violated the documented rule — `SpokeForwarder.Start` ran BEFORE `Migrate()`,
  so its background loop opened and queried the SQLite file while DbUp was migrating it; now
  `Migrate()` is the first DB access and the forwarder starts only after sync/watchers;
  `AgentHqDb.Migrate` also serializes per path in-process (`MigrationLocks`) and verifies the
  `SchemaVersions` journal contains every script after upgrade (a skipped migration now fails
  loudly naming the missing scripts instead of later as `no such column`). SpokeE2e
  `WaitForAsync` default widened 8→20 s and the wiped-hub re-registration waits to 30 s (known
  loaded-CI timing class).
- **`read_plan` / `GET /plans/{id}` projected deps:** `FleetService.GetPlanAsync` now fills
  `PlanDetailView.Dependencies` from the projection's `dependsOn`; `read_plan` uses
  `plan.DependsOn ?? detail.Dependencies`, and REST returns `dependsOn` plus the `dependencies`
  alias from the same list. Tested with a projected plan carrying all four relation lists.
- **Drawer completeness:** `app.js`/`index.html`/`ui.css` render `summary`, `userImpact`,
  `origin`, `waitingOn`, done-state facts (`landedSha`/`deployedSha`/`deployRunId`/`verifiedBy`/
  `verifiedAt`/`doneAt`), `unblocks`/`supersedes`/`supersededBy` (clickable like dependencies),
  and `actorHarness` + note in history rows, in the existing panel design tokens (`d-report`,
  `d-relations`; `node --check app.js` clean).
- **R4:** `set_plan_blocked` accepts `blockedReason` (preferred; `reason` kept as a compatible
  alias) and invalid `waitingOn` is a clear 422/`ok:false` on block AND unblock (validated in
  `FleetService.SetPlanBlockedAsync` + `PlanService.ApplyBlockAsync`); unblocking still clears
  both fields. Docs/tool description updated.
- **Authoring trigger:** `submit_plan` description, `POST /plans` comment/docs and
  `docs/features/mcp.md` now tell authors to write Title (H1), `Summary:`, `User impact:`,
  `Origin:` and relationship lines at start.
- **Done facts on the close path:** MCP `close_archived_plan` and `POST /plans/{id}/close-archived`
  accept optional `landedSha`/`deployedSha`/`deployRunId`/`verifiedBy`/`verifiedAt`/`doneAt` +
  `harness`; they ride the routed spoke close command, persist on the `done` transition (same
  semantics as `update_plan_status`), are never inferred when omitted, and `doneAt` defaults to
  now on entering done (also for normal done transitions and a done plan with none). Docs in
  `mcp.md`, `api.md`, `plan-lifecycle.md`.
- **R3 abandon-sweep supersession:** duplicate-cluster abandons now carry `SuccessorRowId` =
  the canonical row; `PlanReconcileService` records `supersededBy` = canonical and emits
  `plan.superseded` (bulk) after the abandon, with the edge tested in
  `ApplyCorrectsLedgerThroughPlanServiceAndIsIdempotent`. Stale-no-file abandons have no
  identifiable successor in reconcile and stay unlinked (explicitly, not silently guessed).
  While implementing this, fixed a store bug in both dialects: `ReplaceSupersededByAsync`
  inserted the edge reversed (`planId -> id`), so `supersededBy` read back empty.
- **Docs drift:** `mcp.md` relationship replication sentence corrected; `api.md` `dependsOn`
  vs `dependencies` alias and projected detail corrected; `ApiEndpoints.cs` metadata comment no
  longer claims `blockedReason`; feature `AGENTS.md` files updated; Status Log test count
  updated below.
- **Additional tests:** invalid waitingOn on unblock (REST + MCP), `blockedReason` MCP arg,
  digest marking `plan.bulk_status_changed` and priority-only `plan.reconciled` housekeeping
  (the digest now includes priority-only reconcile items marked housekeeping instead of
  dropping them), successful REST `POST /outcome` transition/facts plus default `doneAt`,
  close-archived facts/harness REST + MCP, projected `read_plan`/REST relations, SSE cancelled
  subscriber, concurrent migrate serialization, and PostgreSQL coverage for the new columns,
  relations, harness and digest (`PostgresHubTests.ReportMetadata_Relations_Harness_And_Digest_On_Postgres`).

**Tests:** final `scripts/test.sh` full suite **498 passed, 0 failed, 4 skipped of 502**
(skipped = env-gated LiveSmokeTests; PostgreSQL tests ran, Docker present). A concurrent run
while another agent's worktree ran its own full suite on the shared laptop (load ~27–40) failed
only the pre-existing parallel watcher timing flakes
(`RegistrationGapTests.WatcherAdoptsFileUnderDoneDirectoryAsDone`,
`MultiFilePlanTests.PartFileEditBumpsUmbrellaVersionAndProgress`); both classes passed
isolated (14/14). `node --check src/AgentHQ.Api/wwwroot/app.js`: OK.

## Landing, verification and re-verification (2026-12-27)

- **Landed:** `753c3b3` (plan implementation) + `48ae807` (review fixes) + `b30c06d` (claim
  liveness) deployed as CI run **52051623140** (hub + spoke `20261227T034615Z-b30c06d`).
- **First independent live verification (dashboard-verify, 03:51–04:10Z; evidence
  `~/.nastv/verify-plan-report-metadata-live/`, `VERDICT.md`): FAIL on the spoke-routed write
  path.** R1, R4, R5, R7 passed live. Must-fix defects: **D1** routed `set_plan_metadata`
  over-length returned `ok:true` and only failed on the spoke; **D2** routed
  `update_plan_status` notes were dropped for forward `/plan start|review|implement|implemented|verify`
  transitions; **D3** routed `submit_plan` silently dropped the unresolved doc-dependency
  warning. Minors: **D4** `plan.reconciled` lacked the UI `[housekeeping]` prefix; **D5** the
  digest description said "epoch milliseconds" while a JSON number failed (numeric strings
  work).
- **Routed-path fixes:** `2e767b6` (agent-hq main **`5836d0b`**, CI run **52056675010**
  success; hub image `agent-hq:5836d0b`; laptop spoke release `20261227T043033Z-5836d0b`).
  D1 validates scalar metadata at the hub before routing (synchronous refusal, no command
  queued); D2 carries an explicit `note` in the routed command payload into
  `RecordTransitionAsync` while reason-tail commands keep their semantics; D3 the hub preflights
  doc relationship warnings against fleet-known plans + spoke projections and the spoke's
  `plan.created` event now carries `warnings`; D4 adds the `[housekeeping]` branch + docs; D5
  makes description/errors/docs say ISO-8601 or numeric-string epoch milliseconds. Tests:
  full suite **504 passed, 0 failed, 4 skipped** (env-gated LiveSmokeTests); one parallel
  `SiblingReindexTests` timing flake in the land gate passed isolated and on re-run.
- **Re-verification (dashboard-verify, 04:33–04:40Z on `5836d0b`; evidence
  `~/.nastv/verify-plan-report-metadata-live-2/`, `VERDICT-2.md`): PASS.** D1–D5 all PASS;
  reader door confirmed (15 read tools incl. digest, writes refused); A/B done facts intact;
  R1/R4/R5 spot checks and drawer UI pass. Residual advisory: a routed submit for a dependent
  plan made before its target's create has projected can show a false "unresolved" warning in
  the immediate response (the spoke resolves authoritatively and `plan.created` carries no
  warning) — follow up if batched linked submits become common.
- **Hub close:** transitioned `verified` with verifiedBy `dashboard-verify`, verifiedAt
  `2026-12-27T04:40:00Z`, then closed `done` via `scripts/nastv-hq-close.sh close --harness dsh`
  with landedSha/deployedSha `5836d0b407cffea6e31d23fef2e2fbf40d1a62c1`, deployRunId
  `52056675010`, verifiedBy `dashboard-verify`, verifiedAt `2026-12-27T04:40:00Z`, doneAt
  `2026-12-27T04:45:00Z`. Archived to `docs/plans/done/plan-report-metadata.md`.
- **Evidence for the report:** `get_daily_digest` live (2026-12-26..29 = 144 items at first
  pass; B done facts exact); A/B/C each have a linked write-up + recording + how-to-view.
  This plan's write-up: id `9f2ba05a-5719-41a2-97c9-fc336aaf681d`, video
  `~/.nastv/feature-captures/plan-report-metadata-demo.mp4` (28.08 s, 3,931,296 bytes), summary
  link `https://192.168.0.178:5317/summary?from=2026-12-20&to=2026-12-26`.
- `FEATURE_WRITEUP: published id=9f2ba05a-5719-41a2-97c9-fc336aaf681d`
- `FEATURE_WRITEUP: sent link=https://192.168.0.178:5317/summary?from=2026-12-20&to=2026-12-26`

