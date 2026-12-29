Worktree: report-evidence · Branch: zcode/report-evidence · Started: 2026-12-29

# enforce report metadata at plan-done time

Summary: Refuse done with empty userImpact/origin, stamp actorHarness server-side, flag backfilled done facts, record write-up evidence gaps, and keep write-up refs in the digest.
User impact: Linda's morning report quotes userImpact and origin verbatim, attributes each transition to a real harness instead of "unknown", sees write-up links in the digest, and can list evidence gaps as data — no inference and no read_plan per plan.
Origin: Linda/Muse morning-report consumer; Andy request 2026-12-29
Depends on: plan-report-metadata

## Problem, with evidence

The metadata fields landed 2026-12-26/27 and summaries are being filled (6/6 plans in the
2026-12-28 digest window). But the fields the morning report actually quotes are not:

- `userImpact`: empty on 6/6 plans in the 2026-12-28 digest window.
- `origin`: empty on 6/6.
- `actorHarness`: "unknown" on 4/11 transitions in the same window.
- Write-ups were missing from `get_daily_digest`; at least one done plan
  (`epg-matcher-and-suggestions`, 2026-12-28) has no write-up because capture was unreachable.
- Done-state facts are sometimes backfilled after the fact (digest note:
  "backfill done facts from landing record") rather than recorded natively at the done
  transition.

Effect: the report infers user impact from summary instead of quoting it. Inference is the
confident-wrongness risk the report exists to avoid.

### Verified current state (2026-12-29, branch base `89491b1`)

- Ask 3 (write-up refs in the digest) is **already implemented on main**: `9bed3c0`
  ("include writeup evidence in digest…") and `89491b1` ("only link published write-up URLs
  in the digest") make every `get_daily_digest` item carry
  `writeups [{id, title, howToView, videoUrl, summaryUrl, publishedAt, publishedDate}]`.
  This plan keeps and tests that contract; it does not rebuild it.
- `actorHarness` is currently an optional client-supplied `harness` on every write tool /
  REST request, defaulting to `unknown`. Live authenticated identities (`andy`, `linda`,
  workers, reader) have no harness attribute; the hub cannot stamp a harness from the
  authenticated session today. Server-side stamping therefore needs a real source of truth.
- Every lifecycle move funnels through `PlanService`: `ApplyCommandAsync` (`/plan` command),
  `ApplyManualTransitionAsync` (`update_plan_status` / PATCH), `CloseArchivedAsync`
  (`close_archived_plan`), and `ReconcileApplyAsync` (mark-done). `RecordOutcomeAsync`
  records facts-only on an already verified/done row. The done gate must cover all of them.
- `/plan:done` currently accepts done-state facts on the transition, but the ZCode hook
  `/plan done <file>` enters done with no facts and the template then tells the agent to call
  `record_plan_outcome` afterwards — i.e. the default path is a backfill.

## Ask

1. Require `userImpact` and `origin` at the done transition (refuse or warn loudly when
   empty; author can still close with an explicit "no user impact — engineering only" value).
2. Stamp `actorHarness` on every transition server-side from the authenticated session, not
   from client-supplied values; `unknown` only for genuinely unattributed legacy events.
3. Include write-up references (id, title, howToView) in `get_daily_digest` items, or a
   hasWriteup flag at minimum.
4. Record `landedSha`/`deployedSha`/`verifiedBy` natively at done; backfill becomes the
   exception path, flagged as such.
5. When write-up capture is unreachable at done time, record that as a first-class evidence
   gap on the plan (not just a note), so the report can list evidence gaps as a query.

## Acceptance

- A plan cannot reach done with empty userImpact/origin unless explicitly marked
  engineering-only.
- `get_daily_digest` for a fresh window shows actorHarness populated on 100% of new
  transitions.
- Digest items carry write-up refs; consumer needs no read_plan call for evidence links.
- Morning report quotes userImpact verbatim for every done plan.

## Design decisions

- **Done gate (ask 1):** one server-side check in `PlanService` for every transition into
  `done` (command, manual, close-archived, reconcile), evaluated after applying any
  metadata declared by the plan file so a freshly edited header counts. Both `userImpact`
  and `origin` must be non-empty. Engineering-only is expressed explicitly as the
  userImpact value `No user impact — engineering only` (documented constant and error
  hint); `origin` is still required (provenance is never "no origin"). Refusal is a clear
  `ok:false` / 422-style error naming the missing field(s); a plan already done is never
  re-gated by facts-only outcome calls. Reconcile gates the destination markdown **before**
  re-pointing/emitting `plan.file_changed`; when the registered live file is gone (the
  verified → archive → done race before the watcher re-points) the gate and gap detection
  resolve the archived copy under `done/`/`archive/`. A genuinely missing/unreadable file logs
  a warning and skips gap classification (no false `writeup-missing`); refusal writes no
  status/path but declared document metadata may be persisted.
- **Server-side harness (ask 2):** harness is a property of the authenticated caller, not
  a request field. Add `harness` to `identities` (SQLite + PG), admin-set at identity
  creation and adjustable with an admin endpoint; login/list expose it. Resolution
  server-side: cookie session → `human`; bearer token → identity harness, else the
  identity username (so new events are never `unknown`); `NormalizeOrDefault` maps an explicit
  `unknown` to `local` (legacy stored rows untouched); loopback hook-feed session →
  mirrored session provider (`zcode`); loopback with no session → `local`. Loopback requests
  presenting a valid bearer/cookie resolve that identity's harness too. The resolved value
  rides routed spoke commands as a server-generated payload; the spoke re-resolves locally
  when it applies a command. Client-supplied `harness` is removed from the documented
  MCP/REST contract (the MCP optional `harness` stays as a deprecated, ignored argument for
  SDK compatibility; REST request records dropped the property); stored legacy `unknown` rows
  are untouched. Cookie → `human` is transport-based (a valid token in the cookie resolves as
  human; trusted LAN perimeter; use distinct identities/harnesses for attribution); the
  login `grant=cookie` response reports `resolvedHarness: "human"` to match.
- **Write-up refs (ask 3):** already in the digest; add/pin tests and carry it through the
  new fields (evidence gaps, backfill) without regressing it.
- **Native done facts + backfill flag (ask 4):** keep facts on the transition that enters
  done; update `/plan:done` templates/docs to pass them in that same call and treat a
  later `record_plan_outcome` on an already-done plan as the flagged exception. Mark a
  post-done facts record as `backfill: true` on the event and expose it on the digest
  transition (and `factsBackfilled` on the plan) so the report can separate native from
  backfilled facts. The colon-form workflow prompt `/plan:done <file>` is ignored by the hook
  (`matched: false`, no state move): the workflow lands/archives/pushes while the hub stays
  `verified`, then closes done with the facts in the transition entering done (step 7.1 of the
  template). The space-form `/plan done <file>` remains the explicit no-facts state command (a
  later facts-only outcome is the flagged backfill). The post-done `doneAt` default is counted
  before setting `backfill`, so an empty outcome on a done plan with no `doneAt` is flagged.
- **Evidence gaps (ask 5):** a first-class `plan_evidence_gaps` table (both dialects) with
  `plan_id`, `kind`, `reason`, `detail`, `recorded_at`, `recorded_by`, `actor_harness`.
  Detection scans only the `## Status Log` section (falling back to the whole document when
  absent); the latest skip token wins; a `published` / `sent link=` evidence token or a linked
  write-up suppresses gaps; the evidence regexes are anchored to the token form so "not
  published"/"unpublished" prose in a skip line cannot suppress a capture-unreachable gap.
  At done time the hub deterministically detects: a Status Log `FEATURE_WRITEUP: sent skip
  reason=capture-unreachable` (or `skip reason=capture-unreachable`) → gap
  `writeup-capture-unreachable`; no linked write-up and no deliberate skip
  (`not-user-visible`, `tools-missing`) → gap `writeup-missing`. Detection is idempotent.
  Gaps are exposed on plan reads (`evidenceGaps`, `hasEvidenceGap`) and on
  `get_daily_digest` items plus a top-level flattened `evidenceGaps` query result. Leaving
  `done` clears those rows (reopened plans re-detect on their next done) and deleting a plan
  deletes its gaps. The watcher's adoption of a file under `done/` (`AdoptUnregisteredFileAsync`
  / `AdoptPlans`) is a projection bootstrap and is explicitly exempt from the gate and gap
  detection. Replication beyond the plan's explicit list: `worker_plans` gains
  `facts_backfilled` and `evidence_gaps` (JSON) so projected reads/overview show the same
  evidence as the hub; `SpokeSnapshotBuilder` and both worker stores carry them (snapshot
  direction: spoke → hub). `/overview`'s projected `hasEvidenceGap` is derived from the parsed
  gap list, not the raw JSON string (`"[]"`/malformed → false).

## Steps

- [x] Add the Core done-readiness rule (userImpact + origin, engineering-only value) and the write-up evidence-gap parser for the Status Log tokens.
- [x] Add SQLite and PostgreSQL migrations for identity `harness`, `plans.facts_backfilled`, and `plan_evidence_gaps` (next numbers; never edit applied migrations).
- [x] Wire server-side harness resolution through auth (identity harness + admin setter, principal), REST/MCP boundaries, hook feed, and routed spoke commands; drop client-supplied harness authority.
- [x] Enforce the done gate on all transition-into-done paths, including reconcile, with document metadata applied first.
- [x] Record native done facts and flag post-done outcome facts as backfill on plan, event and digest.
- [x] Detect and store evidence gaps at done time; expose them on read_plan/list_plans/overview/digest.
- [x] Keep write-up refs in digest and extend digest items with evidenceGaps/backfill; update the MCP description.
- [x] Update `/plan:done` (and verify/pass) templates + docs so facts are passed natively and `capture-unreachable` is recorded as data.
- [x] Update feature docs and feature `AGENTS.md` files (api, mcp, events, plan-lifecycle, plan-workflow, auth surface).
- [x] Add unit/host tests for each gate, harness source, backfill flag, evidence gap and digest query; cover both dialects where store SQL differs; keep the E2E simulation green.
- [x] Full `scripts/test.sh` green, `node --check src/AgentHQ.Api/wwwroot/app.js`, and a clean rebuild check.

## Verification Criteria

1. **Done gate:** with `userImpact` and/or `origin` empty, every path into `done` (command, `update_plan_status`, `close_archived_plan`, reconcile mark-done) is refused with a clear error naming the missing field(s); with both set (including userImpact = `No user impact — engineering only`) the transition succeeds. Updating the plan header before done counts (document metadata applied first). A test fails if the gate is removed.
2. **Harness:** a fresh transition by a bearer identity with harness set stores that harness; a cookie/browser session stores `human`; a hook-feed ZCode session stores `zcode`; a loopback call with no session stores `local`; a supplied client `harness` value cannot change the stored value; new writes never store `unknown`. Legacy rows keep their stored `unknown`.
3. **Digest write-ups:** `get_daily_digest` items still carry `writeups` refs (id/title/howToView, published URLs only for published write-ups) with no `read_plan` call.
4. **Native facts + backfill:** facts supplied on the done transition are stored natively and not marked backfill; facts recorded after done are stored and flagged `backfill: true` on the event and digest transition (and `factsBackfilled` on the plan).
5. **Evidence gaps:** a done transition whose plan Status Log records `capture-unreachable` (and a plan with no linked write-up and no deliberate skip) yields a first-class gap row exposed on read_plan/list_plans and in `get_daily_digest` items + top-level `evidenceGaps`; idempotent; a deliberate skip or linked write-up does not create a gap. Mutation-check the detection.
6. Tests green for both SQLite and PostgreSQL store paths where they differ; the existing E2E simulation stays green.

## Documentation

Update docs/features/{mcp,api,events,plan-lifecycle,plan-workflow}.md and the feature
`AGENTS.md` files under src/AgentHQ.Api, src/AgentHQ.Infrastructure, src/AgentHQ.Core and
src/AgentHQ.Commands.ZCode; bump the command template version if the templates change.

## Status Log

- 2026-12-29 — registered by lead (`report-evidence`), high priority, depends on
  plan-report-metadata (done). Worktree `report-evidence`, branch `zcode/report-evidence`,
  based on `89491b1` (rebased onto origin/main before implementation).
- 2026-12-29 — implemented on branch `zcode/report-evidence` (worktree
  `/home/andy/.zcode/worktrees/agent-hq/report-evidence`, based on `e025d53`):
  done gate on command/manual/close-archived/reconcile (archived file header applied,
  unreadable/missing file falls back to stored metadata with a warning; adoption exempt);
  server-resolved `actorHarness` (identities.harness migration, admin create/list/PATCH,
  `CallerHarness` at every REST/MCP write boundary, hook-feed provider, loopback bearer,
  routed payloads, client harness ignored; legacy `unknown` untouched); native done facts vs
  `backfill`/`factsBackfilled`; first-class `plan_evidence_gaps` on SQLite + PG with
  deterministic Status Log detection, idempotent upsert, delete/reopen clearing, hub/spoke
  projection, `read_plan`/`list_plans`/`get_overview`/`get_daily_digest` item + top-level
  `evidenceGaps`; digest write-up refs pinned; templates bumped to v5 (installer + workflow
  sync versions); feature docs + AGENTS updated. New tests: `ReportEvidenceTests.cs` (18)
  and `PostgresHubTests.ReportEvidence_RoundTrips_On_Postgres`; existing fixtures updated for
  the required metadata and server harness. Verification: full `scripts/test.sh` —
  543 passed, 4 skipped (live smoke), 0 failed; `dotnet build AgentHQ.slnx` clean;
  `node --check src/AgentHQ.Api/wwwroot/app.js` ok. No push/merge/deploy/status changes.
- 2026-12-29 — pass-2 review fixes (second commit on `zcode/report-evidence`): M1 PG test is
  `[SkippableFact]`; M2 reconcile mark-done with `newFilePath` gates the destination markdown
  before re-point/`plan.file_changed` (probe test asserts refusal leaves status/path unchanged
  and emits no file_changed); M3 colon `/plan:done` hook prompt is ignored (matched=false, no
  state move) so the workflow stays `verified` until the facts-carrying close (`update_plan_status`
  status done + facts, or `record_plan_outcome` status done + facts); space `/plan done` stays
  the no-facts fallback; templates (`WorkflowCommands/done.md` step 7.1, `Commands/done.md`,
  `Commands/verify.md`, `WorkflowCommands/verify.md`), `PlanCommand.Colon`, and the docs'
  spelling-equivalence wording updated; M4 gate + gap detection resolve `done/<basename>` then
  `archive/<basename>` when the live path is gone (verified→archive→done race tests) and skip
  gap classification (warning) when genuinely missing; M5 cookie→human documented as
  transport-based/trusted-perimeter and login `grant=cookie` `resolvedHarness` is `human`;
  lows: `NormalizeOrDefault("unknown") → local`, anchored gap-evidence tokens, post-done empty
  outcome default counts as backfill, `/overview` projected `hasEvidenceGap` from parsed gaps,
  stale docs (reconcile event fields, file_changed has no harness, projection direction,
  refusal/"nothing written" wording). Tests: ReportEvidence targeted 25 passed; related
  PlanCommand/Reconcile/Installer/WorkflowSync/PlanWorkflow/PG 34 passed; full `scripts/test.sh`
  runs hit only the known watcher timing flakes (RegistrationGapTests, MultiFilePlanTests) which
  pass alone (8 and 14 and 9 passed); the three full runs were 548 passed / 4 skipped / 1 watcher
  flake, 546 passed / 4 skipped / 3 watcher flakes, and 548 passed / 4 skipped / 1 watcher flake
  (total 553 each; all flaked classes pass alone). `dotnet build AgentHQ.slnx` 0 errors;
  `node --check src/AgentHQ.Api/wwwroot/app.js` ok. No push/merge/deploy/status changes.
- 2026-12-29 — independent verification PASS on `b2a31ac` (verifier session, task-3):
  VC1–VC6 PASS; pass-2 fixes M1–M5 + lows confirmed by code inspection and targeted tests;
  mutations reverted byte-identically (gate, harness resolver, gap detector, backfill flag,
  reconcile pre-repoint gate, colon `/plan:done` ignore, archived-copy fallback) and each
  turned its targeted tests red. Targeted `ReportEvidence` filter 25 passed; full
  `scripts/test.sh` 549 passed, 4 skipped (live smoke), 0 failed, 553 total in 44s. Branch
  landed to `main` via `scripts/hq-land.sh` as `b2a31ac` (rebased on `e025d53`, no foreign
  claims). Post-merge on `main`: targeted filter 25/25 passed; full runs 548 passed / 4 skipped
  / 1 failed, the failure being the known pre-existing `RegistrationGapTests.WatcherAdoptsFileUnderDoneDirectoryAsDone`
  watcher timing flake, which passes alone (8/8). Deploy run `52611917465` (push to main)
  started for the hub; laptop spoke deploy, identity harness configuration and fresh-window
  live acceptance (digest actorHarness 100% of new transitions, userImpact quotes) are the
  remaining rollout checks.
- 2026-12-29 — done, complete. Verification PASS on `b2a31ac` (independent verifier,
  task-3): VC1–VC6; targeted `ReportEvidence` 25/25; full suite 549 passed / 4 skipped
  (live smoke) / 0 failed; CI `build-and-test` green on main; mutation checks red then
  restored byte-identically. Landed on main via `scripts/hq-land.sh`: `b2a31ac` (code:
  `1dec016`, `f94c23b`, `b2a31ac`) and `f84e2ff` (verification/landing evidence); plan
  archived to `docs/plans/done/report-evidence.md` in this close commit. Deployed live:
  hub CI deploy run `52611917465` from `b2a31ac` (build-and-test + deploy success);
  laptop spoke deployed release `20261229T211727Z-f84e2ff`, healthy after 15s, with the
  SQLite migration applied (`plan_evidence_gaps`, `identities.harness`,
  `plans.facts_backfilled`). Identity harnesses configured via loopback admin
  `PATCH /auth/identities/{username}`: `andy` → `dsh`, `linda` → `openclaw` (browser
  cookie sessions still resolve `human`; worker and reader identities left unset, so any
  bearer write resolves to the username). Fresh-window live checks: the deployed hub's
  `get_daily_digest` returns `factsBackfilled`, `evidenceGaps`, `hasEvidenceGap` and
  `transition.backfill`, and post-deploy transitions carry a server-resolved
  `actorHarness` (the 21:14 UTC lead transitions show `andy` before the identity
  config; this close records `dsh` after it). Done facts recorded natively:
  `verifiedBy` = verifier (task-3 independent verification), `verifiedAt` =
  `2026-12-29T20:59:00Z`, `doneAt` = `2026-12-29T21:22:45Z`, `landedSha` = `b2a31ac`, `deployedSha` =
  `b2a31ac`, `deployRunId` = `52611917465`. Feature write-up: recorded text
  `id=ccaa31ab-22f0-455b-933a-debeb5bb4c65` linked to this plan (unpublished; the video
  capture surface was not reachable in this session — no capture tooling, empty
  feature-video store), so no write-up video was published.
- FEATURE_WRITEUP: skip reason=capture-unreachable
- FEATURE_WRITEUP: sent skip reason=capture-unreachable (to Andy in the closing reply).
  Expected done-time evidence gap:
  `writeup-capture-unreachable` (first-class, queryable via `read_plan`/`list_plans` and
  the digest) — the designed outcome when capture is unreachable; the recorded write-up
  remains linked as evidence. Worktree and branch cleaned up after the close.
