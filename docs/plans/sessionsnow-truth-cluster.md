# Sessions/Now truth cluster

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
- [ ] D1. Run the gate: `scripts/test.sh` (builds once, runs with `--no-build`, redirects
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
