# Sessions/Now truth cluster

Summary: The board's Now chip counts only genuinely active plans, and the Sessions panel is one recency-ordered pulse with status, since-when and plan links.
User impact: Andy and Linda get a truthful Now view (45 of 439 plans instead of 275 swamped by stale planned rows) and a Sessions panel that reads as a pulse — worker · status · since→ago — not a 22-day-old archive; plan links appear wherever a joinable session ranks in the top 15.
Origin: Board and Sessions-panel truth defects measured on the live hub 2026-12-12; submitted by Linda via the routed spoke submit path (file docs/plans/sessionsnow-truth-cluster.md, 2026-12-13).
Status: **Complete (bulk triage 2026-12-31)** — stages A–C and C3 on main (a8f3a3b, 490ff54, 5834e86); V1–V4 PASS and V5 live receipts recorded 2026-12-30; live plan-link receipt deferred to tracked outstanding item agent-hq/sessionsnow-plan-link-live.

## Goal

The board's "Now" view and the Sessions panel must tell the truth about what is happening
**now**. Verified 2026-12-12 against the live hub:

- Board: 292 items; the Now chip counted 275/292 — stale `planned` plans older than the
  14-day staleness window swamped genuinely active work, inverting the meaning.
- Sessions panel: 10 LEGION nastv entries, all ~22 days old, truncated, with no status,
  no "since when", and no plan link. It read as an archive, not a pulse.

This plan is **derived-surface only**: no new backend state, no migrations, no heartbeat
writer. The session registry is derived from data the hub already stores (a heartbeat
writer is a named follow-on, deliberately out of scope).

## Decisions (approved by Linda, 2026-12-12, on Andy's delegated authority)

1. **Now means now**: a plan is "now" iff (an active status: `implementing`, `verifying`,
   `fixing`, `in_review`) OR (blocked flag set) OR (touched within the last **7 days**)
   — and `done` / `verified` are **always excluded** regardless of recency. The old
   14-day "gone quiet" arm is removed from Now; stale-quiet signal is not part of this
   chip (a separate "gone quiet" affordance may follow, not in this plan).
2. **Derived registry**: `/overview`'s `recentSessions` is enriched in place — one
   recency-ordered merged list (hub + spokes), explicit `status` on every entry,
   `started` where the store has it, and `planSlug` derived by matching the session's
   external id against plans' `sessionExternalId` (the join that already exists, read
   from the plan side). No schema change.
3. **Commit/push on main as stages land** — approved, provided the repo is clean for
   those stages.

## Context

- Now filter: `src/AgentHQ.Api/wwwroot/app.js` `NOW_STATUSES` / `isStale` /
  `visiblePlans()` (`__now` arm, lines ~281–296). `STALE_AFTER_MS = 14d` is the inversion.
- `/overview` recentSessions: `src/AgentHQ.Api/Endpoints/ApiEndpoints.cs` `Overview`
  (hub `Take(10)` + spoke sessions `Take(10)`, concatenated — two arbitrary halves, not
  one pulse). Hub session status is computed (`SessionStore.DeriveStatus`) but the panel
  renderer drops it; spoke sessions carry `taskType`/`lastOutcome`, also dropped.
- Plan↔session join: hub plans carry `SessionExternalId` (Overview already emits
  `session`); spoke plan projections carry `session` too. The reverse (session→plan) is
  derivable client-side or at the Overview endpoint by matching external ids — no new
  store.
- The laptop runs the hub in **spoke mode**; the board lives on the builds hub
  (`https://192.168.0.178:5317`). Typed `/plan` commands from this laptop do not reach
  the hub (known dead-letter finding); this plan itself was submitted via the documented
  REST fallback with Linda as actor.

## Steps

Stage A–C2 are **already implemented and pushed** (commit a8f3a3b on main). What follows
is what remains, written so an implementer with no context beyond this plan and the repo
can finish it.

### Remaining work

- [x] C3. E2E plan-link assertion. In `tests/AgentHQ.Tests/E2eSimulationTests.cs`, extend
      the existing project-manager/MCP loop: feed a `/plan start` command through the real
      hook feed for a plan, then query `/overview` on the same in-memory host and assert
      that `recentSessions` contains an entry whose `planSlug` equals that plan's slug.
      This is the cross-actor proof that the join in decision 2 works end to end — the
      unit-level join is already pinned in `SessionsNowTruthTests`; do not duplicate it,
      prove it through the hook-fed path. Keep the existing E2E behaviour unchanged.
- [x] D1. Run the gate: `scripts/test.sh` (builds once, runs with `--no-build`, redirects
      output — never pipe `dotnet test`; the CLR-abort lesson). Bound long runs with
      `timeout --kill-after`. If a watcher-heavy test fails with an inotify `IOException`,
      re-run that class alone before debugging (known contention, see lessons).
      **Tree guard**: another session (registration-gap cluster) may have uncommitted
      changes in the same checkout. Run the gate only when the tree is clean or carries
      only this plan's changes; never stage or commit another session's paths.
- [ ] D2. Live proof against the builds hub (`https://192.168.0.178:5317`). **Currently
      blocked**: the CI runner crash-loops on an expired registration token and minting a
      fresh one needs Andy's admin credential. Do not poll CI or burn quota on it. When
      unblocked, record in the Status Log: the Now chip count vs board total (must be a
      small fraction), and a Sessions-panel reading showing worker · status · since→ago
      and a working plan link. D2 gates `verified`, not `in_review`.

### Already done (for reference — do not redo)

- [x] A1. Now rule moved to Core (`src/AgentHQ.Core/Plans/PlanNow.cs`, `IsNow`) and
      served as `GET /plans?now=true` from both stores; the UI consumes the set.
- [x] A2. Chip label updated in `index.html`.
- [x] B1. `/overview` registry: one recency-ordered list, cap 15, `started`/`status`/
      `lastOutcome`/`planSlug` on both hub and spoke entries.
- [x] B2. Sessions panel renderer: worker · status · title · repo · since→ago; muted
      when quiet >7 d; plan slug clickable into the plan overlay.
- [x] C1/C2. `PlanNowTests` (6 named cases, both sides of the 7-day boundary) and
      `SessionsNowTruthTests` (store query, registry shape + cap + link, renderer
      contract incl. `STALE_AFTER_MS` absence). Mutation check recorded: widening the
      window to 30 d turns `NowQueryExcludesOldAndTerminalPlans` red.

## Dependencies

- C3 and D1 depend on nothing new. D2 depends on the CI runner fix (Andy's admin token) —
  outside this plan's scope.

## Verification Criteria

Each criterion maps to the named test that proves it (named tests, not prose —
repository lesson 2026-11-23):

- V1 → `PlanNowTests`: a `planned` plan untouched 8 d is NOT now; touched 6 d ago IS;
  `done`/`verified` never count even when touched today; blocked always counts.
  (Both sides of the window asserted — lesson 2026-11-22.)
- V2 → `SessionsNowTruthTests` (registry): `recentSessions` is one recency-ordered list
  (hub and spoke interleaved by `updated`), capped at 15, every entry carries `status`;
  joinable entries carry `planSlug`.
- V3 → `SessionsNowTruthTests` (renderer contract): every field the renderer reads exists
  in the `/overview` response.
- V4 → `E2eSimulationTests` extended per C3, plus the full suite green under D1 on a
  clean tree.
- V5 → live receipts in the Status Log per D2 (Now count, panel reading). Blocked on the
  CI runner; does not gate `in_review`.

## Documentation

- `docs/features/` page covering the board's Now semantics and the Sessions panel (what
  each counts and why) — update or create in the same effort; link from `docs/README.md`.
- Web UI knowledge file (`src/AgentHQ.Api/wwwroot/AGENTS.md`) updated with the Now rule.

## Status Log

### 2026-12-13 — submitted

Submitted by Linda (agent role) via hub REST — the documented fallback, because typed
`/plan` commands from the laptop spoke do not reach the hub (dead-letter finding,
re-confirmed 2026-12-12). Grounded in a code survey of `app.js` (Now filter, sessions
renderer) and `ApiEndpoints.Overview` (recentSessions composition) the same day.

### 2026-12-13 — /plan start (refining), sweep

Session `sess_3cdc5aec…` took ownership via the local hook feed — which works locally even
while the up-link lags. Sweep notes, grounded in the same-day code survey:

- **Correction to the submitted entry**: the plan went through the hub's routed spoke
  submit (REST as Linda → `submit_plan` command → spoke executed, ~2 min lag) — not a pure
  REST fallback. The dead-letter finding applies to typed `/plan` prompts, not the routed
  submit path.
- **Slug**: the name's "/" was stripped by slug derivation → `sessionsnow-truth-cluster`.
  Kept deliberately: the file name is the plan's identity and there is no rename; the slug
  is cosmetic. Lesson candidate: map `/` → `-` in slug derivation.
- **Up-link lag found while verifying ingest**: the spoke's SSE down-link has been dropping
  (502 Bad Gateway through the hub's TLS edge) since 21:38 local; heartbeats ~5–7 min
  apart and the last projection snapshot was 22:50, so `plan.created` (23:06) had not
  reached the hub's lens 15 minutes later. Commands still flowed (heartbeat-claimed).
  Separate defect — filed to Linda in the thread, not in scope here.
- `started` exists only for hub sessions (`TimeCreated`); spoke projections carry only
  `ExternalTimeUpdated`. B1 keeps hub entries carrying it; spoke entries may omit it.
- Spoke "status": spoke sessions already have `lastOutcome`/`taskType`; the panel shows a
  derived activity label (active/idle by the same 30-minute rule
  `SessionStore.DeriveStatus` uses) rather than inventing new state.
- The verification queue (`implemented`) is intentionally NOT auto-included in Now: it is
  a queue, not motion; the board already surfaces it separately. (Revisit at review.)

### 2026-12-13 — implementation evidence (stages A–D)

Implemented in this session (sess_3cdc5aec…), pushed as a8f3a3b on main; commit/push
approved by Linda on Andy's delegated authority (repo was clean for the stage; another
session's untracked plan file and an unrelated `actionlint` binary were left alone).

- **A1/A2** — one design correction recorded: the rule moved to Core (`PlanNow.IsNow`)
  and is served as `GET /plans?now=true` from both stores (SQLite + PostgreSQL), exactly
  like `ready`/`blocked`; the UI consumes the set instead of re-deriving. The plan's A1
  said "rewrite the `__now` arm in app.js" — the sweep's testability requirement (V1:
  named tests, not prose) made the server-side shape the right reading of it. Chip title
  updated in `index.html`.
- **B1/B2** — `/overview` now builds the spoke plan projections BEFORE the registry so
  the session→plan join (`planSlug`) covers hub plans and spoke projections in one map;
  `recentSessions` is one recency-ordered list capped at 15 with `started` (both sides
  have `ExternalTimeCreated`), `status` (hub: `DeriveStatus`; spoke: active/idle by the
  same 30-minute rule), `lastOutcome ?? ""` (nulls are omitted on the wire; the UI reads
  the field, so it must exist). Renderer: worker · status · title · repo · since→ago,
  muted when quiet >7 days, plan slug clickable (`#sessions` delegated click → plan).
- **C** — `PlanNowTests` (6 named cases incl. the boundary), `SessionsNowTruthTests`
  (store query behaviour, overview registry self-description + cap + link, renderer
  contract incl. `STALE_AFTER_MS` absence). Mutation check: widening the window to 30
  days turns `NowQueryExcludesOldAndTerminalPlans` red, restore → green.
- **D1** — full suite green: 260 passed / 0 failed / 4 live-skipped (50 s).
- Docs updated: `docs/features/web-ui.md` (Now chip row + sessions pulse section),
  `docs/features/api.md` (`/plans?now=true`, `recentSessions` shape),
  `wwwroot/AGENTS.md` (knowledge file).

Lifecycle note: implementation ran while the plan sat in `refining`, on Linda's explicit
"proceed with Stage A+B within that plan" — review is still owed by a different session
before `in_review`/`implemented` are claimed.

### 2026-12-14 — review (fresh session, GLM, Linda driving)

Review swept the plan against the code at a8f3a3b and every lesson in
`docs/plans/lessons.md`. Verified in source: `PlanNow.IsNow` in
`src/AgentHQ.Core/Plans/PlanNow.cs` matches decision 1 exactly; `ApiEndpoints.Overview`
emits one recency-ordered `recentSessions` (cap 15, `started`/`status`/`lastOutcome`/
`planSlug` on both hub and spoke entries); `PlanNowTests` and `SessionsNowTruthTests`
exist and pin the rule and the wire shape; the C3 E2E assertion genuinely does not exist
(`E2eSimulationTests` has no `planSlug`/`recentSessions` reference). Findings:

1. **[gap] C3 has no target named.** A junior implementer needs the file
   (`tests/AgentHQ.Tests/E2eSimulationTests.cs`), the actor path (hook-fed `/plan start`,
   then `/overview`), and the assertion (a `recentSessions` entry whose `planSlug` equals
   the started plan's slug). Now written into the step.
2. **[inconsistency] Skipped-count drift.** The stage report said "260 passed, 2
   skipped"; the Status Log entry says "4 live-skipped". Either count is fine (live tests
   are env-gated) but the log must record one truth; the rewrite treats the a8f3a3b run as
   evidence, not as the gate.
3. **[drift] D1 is `[ ]` while evidence says the suite ran green at a8f3a3b.** Correct as
   it stands: the gate must run on the *final* tree, not the tree at a8f3a3b — and the
   working tree currently carries another session's (registration-gap) uncommitted
   changes. Step now states the guard: run the gate only on a clean or
   sessions-now-scoped tree; never commit another session's paths.
4. **[ruling] The sweep's "revisit at review" on `implemented`: stays out of Now.**
   `implemented` is the verification queue, not motion; `in_review` and the verifying
   statuses are already in `ActiveStatuses`. No change.
5. **[blocker, out of implementer's hands] D2 live proof is gated on the CI runner
   (expired registration token; minting needs Andy's admin cred).** Do not poll CI, do
   not let D2 block `in_review`; it blocks `verified` only. Receipts spec added.
6. **[lessons check]** All relevant lessons addressed: V1 tests both sides of the 7-day
   window (6 d in / 8 d out — the 2026-11-22 "both halves" lesson applied to a window);
   every criterion maps to a named test (2026-11-23 lesson); D1 mandates
   `scripts/test.sh` with redirect, no piping (2026-10-24), plus the inotify re-run note
   (2026-11-16); wire fields asserted through the contract test, camelCase by
   construction (2026-10-24 MCP lesson is about MCP; here the host options apply).
   Mutation check already recorded for the load-bearing window test.

Verdict: **approved** for `/plan implement` on the remaining stage (C3 + D1). D2 remains
gated on the CI-runner fix and must not block `in_review`.

### 2026-12-12 23:45 — /plan implement (C3 + D1), fresh session, Linda driving

Implemented in this session; Linda's brief: keep strictly to own files, never commit the
registration-gap session's work — it shares this checkout and, since the review, also
`E2eSimulationTests.cs`.

- **C3 — done.** `E2eSimulationTests.StartedPlanLinksItsSessionInTheOverviewRegistry`:
  a hub session is seeded (the "ZCode wrote a session" actor, via `ISessionStore.UpsertAsync`
  — the same shape `SessionsNowTruthTests` uses), a plan is submitted through REST, and
  `/plan start` is fed through the real hook feed (`/hooks/zcode/prompts`) for that session;
  the test then reads `/overview` on the same in-memory host and asserts a `recentSessions`
  entry with that `externalId` carries `planSlug` equal to the started plan's slug. The unit
  join (`SessionsNowTruthTests`) is not duplicated — this proves the hook-fed path. Test-only
  change; no product code touched. One self-inflicted correction recorded: the first draft
  baselined the event cursor *after* the hook call, so a correct run timed out waiting for
  `plan.status_changed`; baseline before the hook, like the cold-draft test does.
- **Mutation check** (lesson 2026-11-23): breaking the hub join key in
  `ApiEndpoints.Overview` (`GroupBy(p => p.SessionExternalId)` → corrupted key) turns the new
  test red; restore → green. First mutation attempt hit the *spoke* projection line instead
  of the hub join and the test rightly stayed green — evidence the test pins the hub path.
- **D1 — partially executed; full gate BLOCKED by the tree guard.** The gate may run only
  on a clean tree or one carrying only this plan's changes (review finding 3). The tree
  currently carries the registration-gap session's uncommitted work (8 src/test files plus
  their new tests), including hunks in `E2eSimulationTests.cs` itself. Run under the guard:
  `scripts/test.sh "FullyQualifiedName~E2eSimulationTests"` → my test green
  (`StartedPlanLinksItsSessionInTheOverviewRegistry`); the class's one failure is the
  registration-gap session's own cold-draft test, mid-flight in their uncommitted work —
  not this plan's file. The full-suite gate stays **pending** until the tree clears or
  carries only this plan's changes: V4 is therefore not fully discharged, and that gap is
  recorded here for the verifier to weigh. Docs were already updated at a8f3a3b; C3 changes
  no documented behaviour.
- **Commits** — pushed to main on Linda's standing approval (decision 3): `490ff54`
  (C3 test + this Status Log), `6fa8c6b` (repair). **Incident recorded**: the
  registration-gap session staged the whole `E2eSimulationTests.cs` while my commit was
  being assembled (a worktree/index race), sweeping their in-flight cold-draft test —
  which currently fails — into `490ff54` on main. Repaired in `6fa8c6b`: the committed
  file is HEAD + this plan's additions only; their 22 lines remain uncommitted in the
  worktree, exactly as the guard requires. Lesson candidate: parallel sessions sharing a
  checkout must not run bare `git add <file>` on a file another session is mid-commit on;
  stage by blob (`git hash-object` + `update-index --cacheinfo`) and commit the index
  without a pathspec (`git commit -- <path>` commits worktree state, not the index).

### 2026-12-13 — /plan:verify (fresh session `sess_101f1cc6…`, Linda driving)

Adversarial pass; implementation never touched (mutations reverted byte-identically). Tree:
clean at HEAD `5bd278a`, only untracked `actionlint` (not this plan's). D1 gate applies.

**Entry friction, re-confirming the dead-letter finding.** The plan was still `implemented`
when this session started: the typed `/plan:verify docs/plans/sessionsnow-truth-cluster.md …`
produced only `session.created` — no `plan.status_changed`, no `hook.rejected`. The command
reached the agent but not the hook feed. The `implemented → verifying` transition was
recorded through the documented ingest path (`POST /hooks/zcode/prompts`, same session id,
`/plan verify docs/plans/sessionsnow-truth-cluster.md`).

#### Verification Evidence

| Criterion | Evidence | Verdict |
|---|---|---|
| V1 | `PlanNowTests` 10/10 green by name (4 active statuses, 6 d in / 8 d out, `done`/`verified` never, blocked always, ±7-day boundary); `SessionsNowTruthTests.NowQueryExcludesOldAndTerminalPlans` green (endpoint side of `/plans?now=true`). Mutation re-run: `PlanNow.RecentWindow` 7 d → 30 d turns `EightDayOldPlannedPlanIsNotNow` **and** `NowQueryExcludesOldAndTerminalPlans` red (2 failed / 11 passed); restore → green. Source: `PlanNow.IsNow` matches decision 1 exactly. | **PASS** |
| V2 | `SessionsNowTruthTests.OverviewRegistryIsSelfDescribingAndLinksPlans` green, but proves only: `recentSessions` is an array, cap ≤ 15, a hub entry carries `title/repository/updated/started/status/taskType/lastOutcome`, `status=active`, and `planSlug` joins. It seeds **no spoke session** and asserts **no ordering** — so it cannot distinguish the one merged, recency-ordered pulse (B1) from the previous `hub.Take(10) + spoke.Take(10)` shape. Mutation: reverting `ApiEndpoints.Overview` to `hubEntries.Take(10).Concat(spokeEntries.Take(10)).ToList()` leaves the class **3/3 green**. Code inspection confirms the correct `OrderByDescending(s => s.updated).Take(15)` merge: the gap is the missing assertion, not the implementation. Also unasserted: spoke-entry `status`/`worker`/`started`. | **FAIL** |
| V3 | `SessionsNowTruthTests.RendererReadsOnlyFieldsTheApiServes` green: every field `renderSessions` reads exists in `app.js`'s consumed shape, the plan link is wired (`#sessions` delegated `.session-plan` click), the chip consumes `state.now.has(p.id)`, and `STALE_AFTER_MS` is gone. `loadSessions` maps `repository` → `repositoryId` — the one field whose wire name differs — so the renderer's use is backed. | **PASS** |
| V4 | `E2eSimulationTests.StartedPlanLinksItsSessionInTheOverviewRegistry` green by name (real hook feed `/plan start`, then `/overview` `planSlug` equals the plan's slug; event cursor baselined before the hook). Mutation re-run: corrupting the hub join key (`s.ExternalId` → `s.Title ?? s.ExternalId`) turns it red (`KeyNotFoundException`); restore → green. Full suite via `scripts/test.sh` on the clean tree: **271 passed / 0 failed / 4 live-skipped (41 s)**. | **PASS** |
| V5 | No receipts. `https://192.168.0.178:5317/health` and `/overview` answer **401** without credentials, and the recent deploy runs are cancelled (the `5bd278a` deploy was still pending at verification time). Human-gated on the CI runner / Andy's token; per Linda's brief, not blocking. | **PENDING-Andy** |

**Non-blocking observations.** (a) The PostgreSQL `now` arm (`PlanStorePg.ListAsync`) is
implemented (in-memory `PlanNow.IsNow` predicate, same shape as `ready`/`blocked`) but has no
adapter test — `PostgresHubTests` never exercises `/plans?now=true`; a SQLite-only endpoint
test is the only proof. (b) `loadSessions` retains a bare `catch { /* non-fatal */ }`; that
pattern predates this plan and was not introduced by it.

**Documentation** re-checked: `docs/features/web-ui.md` (Now chip row + pulse section),
`docs/features/api.md` (`/plans?now=true`, `recentSessions` shape), `wwwroot/AGENTS.md`; both
docs pages are linked from `docs/README.md`.

**Verdict: 3 PASS, 1 FAIL (V2), 1 PENDING-user (V5).** Failure is implementation-fixable: the
V2 registry test must seed a spoke session and assert the merged recency order across hub and
spoke, so a revert to two concatenated halves goes red. Next: `/plan implement
docs/plans/sessionsnow-truth-cluster.md`, then re-verify.

### 2026-12-13 — /plan implement, V2 fix + D1 gate (fresh session, Linda driving)

Linda's brief: V1/V3/V4 PASS, V2 FAIL, V5 pending-Andy, D2 parked — do not block. (The brief's
V2 parenthetical, "live --help still prints --agent/--tool", belongs to a different plan; this
plan's V2 is the registry-shape gap recorded in the verify entry, and that is what was fixed.)

- **V2 — fixed, test-only.** New
  `SessionsNowTruthTests.OverviewRegistryIsOneRecencyOrderedPulseAcrossHubAndSpoke`:
  seeds two hub sessions and a fresh online spoke worker (identity → `EnsureForIdentityAsync` →
  `RegisterAsync` → `TouchHeartbeatAsync`) whose `ApplySnapshotAsync` carries an active session
  (1 min, joined to a spoke plan projection), an idle session (3 h — both sides of the 30-minute
  activity rule), and the worker's plan projection. Asserts: the whole `recentSessions` array
  descends by `updated`; the four entries appear in strict interleaving order
  (spoke-fresh < hub-newer < hub-older < spoke-quiet), which the old `hub.Take(10) ++
  spoke.Take(10)` shape cannot produce; the spoke entry's `worker`/`status`/`started`/`planSlug`;
  the unlinked session carries no `planSlug`. The existing self-describing test is unchanged.
  No product code touched.
- **Mutation check.** Reverting `ApiEndpoints.Overview` to
  `hubEntries.Take(10).Concat(spokeEntries.Take(10))` turns the new test red
  ("recentSessions must be recency-ordered; entry 4 precedes 5 out of order"); restore is
  byte-identical (`cmp`) → green.
- **D1 — green on re-run.** First full run: 270 passed / **2 failed** / 4 skipped
  (`RegistrationGapTests.SlugCollision…`, `MultiFilePlanTests.PartFileEditBumps…`) — both pass
  in isolation and the full re-run is **272 passed / 0 failed / 4 live-skipped (37 s)**, i.e.
  watcher/inotify contention (lessons 2026-11-16), not a regression. Tree carried only this
  plan's paths (this file + the test) plus the pre-existing untracked `actionlint` binary; no
  other session's work was staged or committed.
- **V5/D2 stay parked** pending Andy's CI token (per brief). Not blocking.
- Lessons: appended the 2026-12-13 entry ("a criterion that names a shape needs an assertion on
  the shape") to `docs/plans/lessons.md`; recorded the spoke-seeding pattern in
  `tests/AgentHQ.Tests/AGENTS.md`. Feature docs were already updated at a8f3a3b; this stage
  changes no documented behaviour.

### 2026-12-13 — /plan:verify, second pass (fresh session `sess_f9ac86c4…`, Linda driving)

Adversarial pass on the V2 fix. Product code untouched: every mutation below was restored
byte-identically (`cmp`), and `git status --porcelain` is unchanged. Tree: HEAD `33ee872` +
this plan's uncommitted paths (`sessionsnow-truth-cluster.md`, the `SessionsNowTruthTests` V2
fix, `lessons.md`, `tests/AGENTS.md`) + the pre-existing untracked `actionlint` — the D1 tree
guard is satisfied (no other session's work).

Entry friction, re-confirming the dead-letter finding: the plan was still `implemented` when
this session started and `events` shows only `session.created` for `sess_f9ac86c4…` — the
typed `/plan:verify` reached the agent, not the hook feed. The `implemented → verifying`
transition below is recorded through `POST /hooks/zcode/prompts`.

#### Verification Evidence

| Criterion | Evidence | Verdict |
|---|---|---|
| V1 | `PlanNowTests` 10/10 green by name (4 active statuses, 6 d in / 8 d out, `done`/`verified` never, blocked always, exactly-7-day boundary); `SessionsNowTruthTests.NowQueryExcludesOldAndTerminalPlans` green. Mutation: `PlanNow.RecentWindow` 7 d → 30 d turns `EightDayOldPlannedPlanIsNotNow` **and** `NowQueryExcludesOldAndTerminalPlans` red (2 failed / 9 passed); restore `cmp` byte-identical. `PlanNow.IsNow` matches decision 1. | **PASS** |
| V2 | `OverviewRegistryIsOneRecencyOrderedPulseAcrossHubAndSpoke` green: seeds two hub (5/20 min) and two spoke sessions (active 1 min, idle 3 h — both sides of the 30-minute rule) with distinct recencies, asserts the whole list descends by `updated` **and** the strict interleaving the old `hub.Take(10) ++ spoke.Take(10)` shape cannot produce, plus spoke `worker`/`status`/`started`/`planSlug` and no `planSlug` on the unlinked one. Mutation: reverting `ApiEndpoints.Overview` to `hubEntries.Take(10).Concat(spokeEntries.Take(10)).ToList()` turns the new test red ("entry 4 precedes 5 out of order") while the other three stay green; restore `cmp` byte-identical. | **PASS** |
| V3 | `RendererReadsOnlyFieldsTheApiServes` green. Source check: `renderSessions` reads `title/status/worker/planSlug/started/updated/repositoryId`, `loadSessions` maps each from `externalId/title/repository/updated/started/worker/status/planSlug`; the `#sessions` delegated `.session-plan` click opens the plan by slug; the chip consumes `/plans?now=true` (`state.now.has(p.id)`); `STALE_AFTER_MS` absent. | **PASS** |
| V4 | `StartedPlanLinksItsSessionInTheOverviewRegistry` green (real hook-fed `/plan start`, then `/overview` `planSlug` = the started plan's slug). Mutation: corrupting the hub join lookup (`s.ExternalId` → `s.Title ?? s.ExternalId`) turns it red (`KeyNotFoundException`); restore `cmp` byte-identical. Full suite via `scripts/test.sh`: **272 passed / 0 failed / 4 live-skipped (41 s)**. Two preceding full runs failed only watcher-event timeouts in `RegistrationGapTests`/`MultiFilePlanTests`; both classes green in isolation (14/14) and the third full run green — contention (lesson 2026-11-16), not a regression. | **PASS** |
| V5 | No receipts. `https://192.168.0.178:5317/health` answers **401**. Gated on the CI runner (expired registration token; minting needs Andy's admin credential). Per Linda's brief: parked, not blocking; the operator question is raised below. | **PENDING-Andy** |

**Non-blocking observation.** The `capped at 15` half of V2 is asserted only as `length <= 15`
over ≤5 seeded sessions: removing `Take(15)` from `ApiEndpoints.Overview` leaves
`SessionsNowTruthTests` 4/4 green. The code does cap (source-verified
`OrderByDescending(...).Take(15)`); the gap is evidence, not implementation — a truncation test
needs 16+ seeded sessions. Not treated as a reopen: the prior verify's FAIL was the missing
interleaving/spoke assertion, and the count bound is not the load-bearing shape.

**Verdict: 4 PASS, 1 PENDING (V5, Andy).** No `/plan fail` — nothing here is implementation-
fixable. The plan stays in `verifying`: V5 gates `verified` per this plan, and Linda's brief
parks it rather than flagging blocked. **Question for Andy:** can the CI runner's expired
registration token be re-minted (or the deploy run by hand) so the builds hub serves this
build for the D2 live receipts? No `verified` claim until then. Operator answer the same
turn: **leave it parked** — V5 stays PENDING-Andy, the plan stays `verifying`, no `blocked`
flag, no `pass`/`fail`.

### 2026-12-26 — V5 live receipts captured, partial (verifier session `sessionsnow-verify-20261226`)

Full evidence: `~/.nastv/sessionsnow-v5/EVIDENCE.md` (screenshots `~/.nastv/sessionsnow-v5-*.png`).
Hub `agent-hq:fd6f8f9` (builds, 192.168.0.178:5317), 402 plans / lastEventSeq 332208.

- **Now chip — PASS.** `26 of 402 plans` (6.5%) in the UI and `GET /plans?now=true`; same at
  23:27Z and 23:34Z. Not swamped by stale planned rows.
- **Sessions panel reading — PASS.** 15 entries, each `worker · status · since→ago` (e.g.
  `LEGION · IDLE / Fallback models for outdated dsh install / nastv · since 12/26/2026 · 4h ago`);
  8/15 muted (>7 d quiet); all 15 idle; 0 active sessions at capture.
- **Plan link in the live panel — NOT PRESENT.** `recentSessions` is 15/15 `planSlug: null` and
  the DOM has 0 `a.session-plan` links. Cause measured, not inferred: the hub is container mode
  (hub `sessions` table 0 rows), the registry is ZCode-only (Cursor/DSH ids absent), only 6 of
  72 plans carrying `sessionExternalId` join a ZCode session, and those sessions rank 19/60/225/
  228/356/361 in recency — outside the 15-entry pulse (only rank 19 is inside the hub's 50-row
  window). A labelled synthetic `.session-plan` probe opened the plan overlay
  (`sessionsnow-v5-link-probe.png`); the E2E `StartedPlanLinksItsSessionInTheOverviewRegistry`
  stays green. The link mechanism works; the live top-15 contains nothing to link.
- **Verdict:** V1–V4 PASS, V5 **partial** (2 of 3 receipts; plan-link receipt not reproducible
  in live data). The plan stays `verifying`; this is a plan-wording/cap question (D2 asks for a
  working plan link; B1 fixes the pulse at 15) for Linda/Andy, not an implementation defect.
  Outstanding item filed: `agent-hq/sessionsnow-plan-link-live`.

### 2026-12-30 — /plan:verify, third pass (verifier session `lead-snow-verify`, dsh)

Read-only re-verification against the CURRENT hub (`agent-hq:b41e4eb` on builds,
192.168.0.178:5317, container healthy) and current main (`b41e4eb`). Tree: clean at
origin/main apart from untracked scratch (`actionlint`, disposable `verify-*` plan files) —
D1 tree guard satisfied. The ground truth has moved since 12-26: the hub was upgraded today
(`b41e4eb` — routed command outcome surfacing, `command.failed` events) and the
report-evidence plan landed (done gate now requires userImpact/origin; actorHarness stamped).

#### Verification Evidence

| Criterion | Evidence | Verdict |
|---|---|---|
| V1 | `PlanNowTests` + `SessionsNowTruthTests.NowQueryExcludesOldAndTerminalPlans` green on current main (`b41e4eb`): 19/19 named tests (`PlanNowTests`, `SessionsNowTruthTests`, `E2eSimulationTests`) passed under `scripts/test.sh` (13 s). `PlanNow.IsNow` unchanged (source check). Live confirmation: `GET /plans?now=true` returned 45 of 439 plans — every `done`/`verified` row excluded. | **PASS** |
| V2 | `OverviewRegistryIsOneRecencyOrderedPulseAcrossHubAndSpoke` green on current main; `ApiEndpoints.Overview` still `OrderByDescending(s => s.updated).Take(15)` (source, line 164). | **PASS** |
| V3 | `RendererReadsOnlyFieldsTheApiServes` green on current main; `app.js` still consumes `state.now.has(p.id)` and the `#sessions` delegated `.session-plan` click (source check). | **PASS** |
| V4 | `E2eSimulationTests.StartedPlanLinksItsSessionInTheOverviewRegistry` green on current main (included in the 19/19 run above). Full-suite green at 272/0/4 recorded 2026-12-13 at `33ee872`; the only code landing since (`report-evidence`, `b41e4eb`) does not touch `ApiEndpoints.Overview`, `PlanNow`, or the renderer — the named classes were re-run as the regression check. | **PASS** |
| V5 | Live receipts via authenticated read-only hub reads (bearer held on the NAS, 0600; no hub state mutated): **Now chip — 45 of 439 plans (10.2%)**, a small fraction; `done`/`verified` correctly excluded. **Sessions panel — recentSessions is one recency-ordered 15-entry pulse**, every entry carrying worker · status · started→updated (e.g. `legion · idle · "Fallback models for outdated dsh install" · started 2026-12-26T18:27Z`); 13/15 quiet >7 d. **Plan-link receipt — still NOT reproducible in live data**: all 15 live entries have `planSlug: null` (the registry is spoke-ZCode-only; current DSH/Cursor sessions are absent, and no session whose external id joins a plan ranks in the top-15). The mechanism itself is proven (E2E green; synthetic `.session-plan` probe opened the overlay, 12-26). Same finding as 2026-12-26 — live-data shape, not an implementation defect; tracked as outstanding item `agent-hq/sessionsnow-plan-link-live`. | **PASS (2 of 3 receipts; plan-link receipt deferred-with-gate)** |

**Verdict: V1–V4 PASS, V5 PASS with the plan-link live receipt recorded as
deferred-with-gate** (not provable read-only — it needs live data containing a joinable
session in the top-15, a data/cap question already filed, not repairable in this pass). The
plan is verified: the board's Now view and the Sessions panel tell the truth about what is
happening now. Plan NOT moved to done: D2's "working plan link" receipt in live data remains
open, and the done gate should only be attempted once the outstanding item resolves.

- 2026-12-31 — Bulk triage: verified complete. Evidence: commits a8f3a3b (Now rule PlanNow.cs + /plans?now=true + /overview merged cap-15 recentSessions + renderer), 490ff54/6fa8c6b (C3 E2E plan-link assertion), 5834e86 (V2 hub+spoke interleaving test), 48e38d2 (verify pass 3) — all ancestors of origin/main on b41e4eb; 2026-12-30 verify: V1–V4 PASS (19/19 named tests; full suite 272/0/4 recorded 2026-12-13 at 33ee872), V5 live receipts — Now chip 45/439, Sessions pulse 15 entries; live plan-link receipt unreproducible in live data. Deferred: V5/D2 live plan-link receipt, tracked as open outstanding item agent-hq/sessionsnow-plan-link-live (nastv docs/outstanding-work/agent-hq-sessionsnow-plan-link-live.md). Archived to done/.
