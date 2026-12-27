Worktree: agent-hq-collision-guards · Branch: zcode/agent-hq-collision-guards · Started: 2026-12-27

# agent-hq-collision-guards — make parallel agents on one repo visible and non-colliding

## Decision

**What we have now.** Several agents (DSH/DeepSeek, Cursor, GLM) work the same repositories.
Agent HQ shows the queue and the plans, so task-level collisions are visible, but nothing on the
hub records **who is implementing which plan**, **which files it will touch**, or **which agent
holds the repo's main line**. On 2026-12-26/27 two agents wrote agent-hq `main` concurrently; the
lead's push was rejected and had to be rebased. NASTV already has file claims and a single land
path (`nastv-owners.py`, `nastv-land.sh`); agent-hq has neither, and the scheduler's UAT ticket
booking is a different system from the UAT lease.

**What this changes.**
1. **Plan claim with a visible owner.** Moving a plan into `implementing` records the owning
   session/agent and the worktree/branch (first writer wins; explicit claim tool too). A claimed
   plan shows its owner and drops out of the "ready to pick up" queue unless asked for; release on
   done/abandoned or after a stale TTL.
2. **Write-scope declarations + clash flag.** Plans may declare `writeScope` (repo-relative file or
   directory prefixes). When an in-flight plan's scope overlaps another in-flight plan's scope, the
   board marks both with a **clash** (advisory, never blocking) and lists the overlapping paths.
3. **One claim + land discipline for agent-hq itself.** A shared claims store and a land script
   (rebase onto `origin/main`, check active foreign claims on changed paths, refuse or require the
   holder to release, push `main` once) with a pre-push guard and docs — NASTV's discipline,
   portable to Cursor/GLM/DSH (plain shell + git, no harness-only API).
4. **Ticket ↔ lease alignment.** Build/QA bookings (scheduler ticket slots) and UAT leases must
   agree: a slot booked to another agent must not read as free, and a lease taken by one agent
   must not be granted as a ticket to another. Add a read-only mismatch check that the build
   diagnosis / half-hour health check surfaces (implemented in NASTV, where both stores live).

**What it is worth.** Two agents about to touch the same files see it *before* they edit, the
same agent's branch cannot silently lose to a parallel `main` push, and a "free" UAT slot that is
booked or a "booked" slot that is free stops costing a canary run.

**Where it stands today.** Live: plans, status transitions, ready queue, attention. Built but not
linked to a plan: none. Not built: all four items above.

**Decision asked:** none — Andy asked on 2026-12-27 ("is there any risk of collision… less if
it's driven off of Agent HQ in both places?") and approved "proceed with all".

## Requirements

### R1 — plan claim / owner
- `PlanRow` gains nullable `claimedBy`, `claimedAt`, `claimWorktree`, `claimBranch` (migration,
  both providers; exposed in list/get/board JSON and `list_plans`/`get_plan`).
- The `in_review → implementing` transition (and the implement command path, whichever single
  `PlanService` entry it uses) sets the claim from the acting session/agent + the plan file's
  Worktree/Branch header (or explicit inputs). **First writer wins**: a transition or `claim_plan`
  from a different session while a live claim exists is refused with a clear error naming the
  holder, claim time, and how to release/take over; same session may proceed.
- Explicit MCP tools `claim_plan` / `release_plan` (planId, sessionId/agent, worktree, branch,
  note), routed to the owning spoke like other plan commands. `release_plan` is allowed for the
  holder, or for a stale claim (older than TTL, default 30 min, configurable) by anyone with a
  note.
- Ready queue (`ready=true`, `/plans?ready=true`, Now chip) excludes plans claimed by a *live*
  holder unless `includeClaimed=true`; a claimed plan that is not `implementing` is still visible
  as claimed/attention. Claim is cleared automatically on `done`/`abandoned`/archive.
- Events: `plan.claimed` / `plan.released` (existing event model). History row records who
  claimed with what worktree/branch.
- UI: owner chip on board card + drawer; ready list hint; release control for the holder.

### R2 — write-scope declarations + clash
- Plans may declare `writeScope`: list of repo-relative path prefixes (strings, trimmed, no
  absolute paths, no `..`). Accepted at creation/submit (optional `writeScope`), and updateable by
  the claimant before implementing (MCP `set_plan_write_scope` or part of `claim_plan`); persisted
  as JSON text (migration, both providers) and exposed in API/MCP/board payload.
- Overlap: one scope path is a prefix of the other (file or directory), or equal. Compute across
  plans in `implementing`/`implemented`/`verifying` (active work, not terminal) with a live claim.
  Expose `clashes: [{ planId, slug, paths }]` on the plan and a board summary/attention entry;
  never block a transition or a claim because of a clash (advisory).
- UI: clash badge (⚠ + overlapping plan names/path count) on card/drawer, and a filter/chip or
  attention entry that lists clashing pairs. Contract tests for prefix overlap (a/b vs a/b/c,
  a vs ab must NOT clash, case normalization, empty scope = no clash).
- Document the convention: one plan = one worktree/branch; declare scope at claim; keep it
  current if it grows.

### R3 — agent-hq claim + land gate
- `scripts/hq-claims.sh` (or `.py`; plain POSIX-friendly, no harness API): `claim <path>...`,
  `release <path>...`, `list [--all]`, `who <path>`, session id from `$HQ_SESSION_ID`/git user or
  `--session`. Store shared across worktrees via git common dir (`<git-common-dir>/hq-claims.json`
  or reuse the NASTV owners store shape/TTL 30 min), never tracked. TTL + stale reclamation; no
  secrets.
- `scripts/hq-land.sh`: refuse unless in a workspace worktree with a clean tree; fetch + rebase
  onto `origin/main`; refuse `[WIP]`/`[partial]`/`unverified`; run the test gate if given; check
  changed paths vs active foreign claims and refuse (exit naming holder + release command) unless
  the holder released; push `HEAD:main`; verify `HEAD == origin/main`. Testable without network
  (preflight/claims checks) and covered by small shell tests or an invocation test.
- Install a pre-push hook/guard (and docs in `docs/operations.md`, `AGENTS.md`, `src/AgentHQ.Api/
  wwwroot/AGENTS.md` as relevant) so an ordinary `git push` cannot quietly land while another
  holder owns a changed path; document the override (`HQ_LAND_IGNORE_CLAIMS=1`, logged).
- Repo-only: no dependency on ZCode/Cursor/DSH internals.

### R4 — scheduler ticket ↔ UAT lease alignment (NASTV)
- Read-only check in NASTV comparing `~/.nastv/scheduler/state.json` slot grants with
  `scripts/nastv-leases.sh` / lease JSON: report (a) slot booked to agent X but lease free,
  (b) lease held by Y but slot granted to X, (c) stale ticket vs live session (use the same
  local-evidence rules as the lease engine; no vendor API beyond what the engine already does).
- Surface in the half-hour throughput check and build diagnosis, and file/record it as the
  existing mismatch finding/observation; do **not** mutate QA tickets or leases. Include the
  canary slot-2 case (ticket 19 vs free `uat-it-2`) as a test/scenario.
- Land NASTV-side via the NASTV workspace + `scripts/nastv-land.sh` from a separate workspace
  (`~/.zcode/worktrees/nastv/`), not from agent-hq.

## Acceptance / Verification

1. Unit tests: first-writer-wins claim (concurrent attempts, one winner), same-session re-entry,
   refusal message names holder, TTL stale release, ready queue excludes live claims, claim
   cleared on done/abandoned; write-scope validation + prefix-overlap matrix; clash excludes
   terminal plans and never blocks.
2. Shell/script tests: `hq-claims.sh` claim/release/TTL/who; `hq-land.sh` refuses dirty tree,
   WIP marker, foreign claim; accepts after release. Test against a throwaway local bare remote
   (no touch to origin); script must not push from tests.
3. `scripts/test.sh` full suite green + `node --check app.js`; docs updated.
4. Live proof: claim a test plan as two sessions (second refused), see owner on board/drawer,
   ready list hides it; writeScope clash shown; hq-land gate refuses a foreign-claimed path and
   passes after release; ticket/lease mismatch check output on the current state.
5. Feature write-up + short recording linked to this plan; summary link sent to Andy.
6. Status Log records commits, suite counts, scripts, live probes.

## Out of scope / non-goals
- No hard blocking of transitions on scope overlap (advisory, like NASTV).
- No requirement that every plan declares a scope (empty = unknown).
- No changes to the plan lifecycle states; claims are metadata + orchestration.
- Not building a general cross-repo scheduler.

## Status Log

### 2026-12-26 — R1/R2/R3 implemented; R4 landed in NASTV; integration rebased on Plan A

**Status:** R1 (plan claim/owner), R2 (write-scope/clash), R3 (agent-hq claims + land gate + pre-push
hook), and R4 (NASTV ticket ↔ UAT lease check) are built. Branch is
`zcode/agent-hq-collision-guards` rebased onto `origin/main` @ `47044e3` (Plan A
`dashboard-evidence-and-filters`, archived as verified), keeping both features: A's description, feature write-up links,
multi-select filter and 30-minute finished window plus B's claim/writeScope/clash fields, tools and
UI. Claim/scope migrations were renumbered after A's: SQLite `0015_PlanClaimAndWriteScope.sql`,
PostgreSQL `0013_PlanClaimAndWriteScope.sql`. A's timing-flake robustness commits (`d3cbe80`) are kept.

**Commits (on `zcode/agent-hq-collision-guards` above `47044e3`):**
- `e0c9948` plans: claim fields, write scope, and first-writer-wins store paths (R1/R2 core)
- `67d7987` ui: owner chip, clash badge, release control, attention clash pairs
- `82a966e` tests: claim + write-scope coverage (R1/R2 acceptance)
- `33de719` integrate: merge Plan A+B; optional MCP submit writeScope; MCP claim/scope tests + archive claim clear
- `d99fcc6` scripts: claim/land/pre-push guards (R3) + offline shell acceptance tests
- docs/status-log commit (this commit): operations, MCP, web UI and AGENTS docs + Status Log

**Implementation notes:**
- **R1/R2:** `PlanRow`/`WorkerPlanRow` carry `claimed_by/claimed_at/claim_worktree/claim_branch/
  write_scope`; core `PlanClaim` (TTL/freshness/refusal) and `WriteScope` (validation, path-segment
  prefix overlap, clash matrix). Stores enforce first-writer-wins with a conditional UPDATE;
  `PlanService` claims on the implement path (command + manual) and exposes `ClaimPlanAsync`/
  `ReleasePlanAsync`/`SetWriteScopeAsync`; auto-clear on done/abandoned/archive. REST
  `/plans/{id}/claim`, `/release`, `/write-scope`; MCP `claim_plan`, `release_plan`,
  `set_plan_write_scope`; `list_plans` `includeClaimed`; rows/detail/board carry claim, scope and
  `clashes`; board queued excludes live claims and attention lists clash pairs; UI owner chip,
  clash badge, drawer Claim section + release control. Claims/scope/clash events and claim/release
  history rows are emitted. Tests: `ClaimTests`, `WriteScopeTests`, Postgres hub coverage,
  `WebUiContractTests`, including MCP claim/release/scope/submit round-trip and archive claim clear.
- **R3 scripts:** `scripts/hq-claims.sh` (claim/release/list/who/check; `--session` > `$HQ_SESSION_ID`
  > git `user.email`; 30-min TTL via `HQ_CLAIM_TTL_MINUTES`; path-prefix overlap; shared store
  `<git-common-dir>/hq-claims.json`, `HQ_CLAIMS_FILE` override; flock-serialised store).
  `scripts/hq-land.sh` (exit codes 10/11/12/13/14/15/16/17/20; `--dry-run` local preflight;
  `--test`; fetch/rebase origin/main; WIP refusal; foreign-claim refusal naming holder; push
  `HEAD:main` with up to 3 retries; verify `HEAD == origin/main`; `HQ_LAND_IGNORE_CLAIMS=1` logged).
  `scripts/hq-install-hooks.sh` (idempotent guard install/uninstall in common hooks dir; refuses to
  clobber an existing non-guard hook; `HQ_LAND_IGNORE_CLAIMS=1` logged by guard) and
  `scripts/hq-prepush-hook.sh` (guards pushes to `refs/heads/main` only). Fixed from the previous
  worker's untracked drafts: missing `--session`, staged-only dirty check, dry-run coverage of
  WIP/claims gates, hook script resolution at push time, and a `set -u` crash in `check`.
- **R4 (NASTV, not edited here):** DONE and landed on NASTV `main` as commit `3c37acc61`
  (`scheduler-lease-guard: read-only ticket vs UAT lease mismatch check`): adds
  `scripts/nastv-ticket-lease-check.sh` + `scripts/nastv_ticket_lease_check.py`, wires the check
  into `scripts/nastv_half_hour_throughput.py`, and documents it in `docs/app/build-contention.md`.
  Selftests pass: 10 shell + 17 Python. Live output: ticket 19 / slot 2 booked while `uat-it-2`
  lease is free (mismatch reported read-only). No NASTV files were modified by this worktree.

**Tests run (2026-12-26, worktree `agent-hq-collision-guards`):**
- `scripts/test.sh` full suite: **475 passed, 0 failed, 4 skipped (479 total)** (`LiveSmokeTests`
  skipped without `AGENTHQ_LIVE=1`). After rebasing onto docs-only `47044e3`, a full rerun while
  another test process was running in the same worktree hit 4 timing flakes
  (`SiblingReindexTests.Stale_Hash...`, `WatcherAndEventIntegrationTests.First_Index...`,
  `MultiFilePlanTests.PartFileEdit...`, `SpokeForwarderTests.First_pairing...`); each class passed
  isolated (1/1, 9/9, 6/6, 10/10 respectively). No code changed in that rebase.
- `node --check src/AgentHQ.Api/wwwroot/app.js`: OK.
- `bash scripts/hq-scripts-test.sh`: **63 passed, 0 failed** — offline, throwaway local bare remotes
  only (claims verbs/TTL/`--session`/shared common-dir store across worktrees; land not-workspace,
  dirty unstaged+staged, WIP, foreign-claim refusal naming holder, pass after release, dry-run no
  push, actual local landing HEAD==origin/main, logged override; hook install/idempotent/uninstall,
  no-clobber existing hook, real `git push` blocked by foreign claim, override logged, branch push
  not blocked).

**Not done / handoff:**
- Live proof #4 (running hub: claim as two sessions, board/drawer owner, ready list hiding,
  clash display, hq-land refusal live) was not run from this worktree; covered by API/MCP/UI
  contract tests and the offline script tests. Feature write-up material is in
  `.dsh-worktree-notes.md`; sending the summary link to Andy belongs to `/plan:verify`/`/plan:done`.
- Previous worker (GLM) stopped mid-R3 after the R1/R2 core, UI and test commits, leaving the four
  shell scripts untracked and mid-debug; this worker reviewed/fixed them, added the offline test
  suite, completed docs, and rebased/integrated with Plan A. No blockers.

### 2026-12-27 — landing follow-up: event-wait default under loaded suite (lead)

- Independent lead run of the full suite on the rebased branch: 474 passed / 1 failed / 4 skipped —
  `MultiFilePlanTests.PartFileEditBumpsUmbrellaVersionAndProgress` timed out waiting for
  `plan.updated` after the default 8 s (`AgentHqApp.WaitForEventAsync`); the test passed isolated
  in 1 s and the worker's run was 475/0/4. Same pre-existing watcher/SSE timing-flake class as
  Plan A (the 479-test suite runs classes in parallel; the timing assertions are wall-clock).
  Widened the helper's default `WaitForEventAsync` timeout from 8 s to 20 s (test helper only;
  a genuine regression still fails, just after 20 s). Re-ran the full suite: see the run log
  under `~/.nastv/verify-dashboard-evidence/test-B2.log` and the landing evidence in this log.

### 2026-12-27 — verifier defect fixes: effective hooksPath + synchronous spoke claim refusals

**Verifier report:** `/home/andy/.nastv/verify-dashboard-evidence/B-verification.md` (independent B
verification found both defects below; all other criteria passed).

**Defect 1 — live pre-push guard inert under `core.hooksPath`.** The live agent-hq checkout set
`core.hooksPath=.githooks` but had no `.githooks/` directory; `hq-install-hooks.sh` wrote the guard
into `<git-common-dir>/hooks/pre-push`, which git never runs, so a raw push to `main` with a
foreign claim succeeded in the verifier's scratch repro. Fixed `scripts/hq-install-hooks.sh` (and
`--uninstall`) to resolve the EFFECTIVE hooks directory: when `core.hooksPath` is set it is used
verbatim if absolute and resolved against the checkout top level if relative, creating the
directory when missing; otherwise the common-dir hooks dir as before. Note git resolves a relative
`core.hooksPath` per worktree top level, so the installer must be run in each worktree that pushes
(or set an absolute `core.hooksPath` to share one hook). `scripts/hq-scripts-test.sh` gained
relative-hooksPath, absolute-hooksPath and worktree-resolution cases (install target, real push
blocked by a foreign claim there, uninstall removes it, non-guard hook left alone).
`docs/operations.md` updated. The shared checkout `/home/andy/Projects/agent-hq` was not modified;
the lead runs the installer after landing.

**Defect 2 — routed spoke claim/release/scope refusals were async.** `claim_plan`/`release_plan`/
`set_plan_write_scope` on a spoke-projected plan returned `{ok:true, routed:true}` immediately and
the foreign-live-claim refusal only appeared later on the spoke. Fixed at the hub: before routing,
`FleetService` inspects the projected `WorkerPlanRow` claim fields (`ClaimedBy`/`ClaimedAt` with
`PlanClaim.IsLive(..., ClaimTtl)`) and refuses synchronously (`ok=false`, HTTP 422, same error shape
as hub-local) naming the holder, claim time and release path — for claim (same-session re-claim
still routes; stale claim still routes/takeover), release (holder release routes; stale release
routes; outsider with no session id is foreign), and write scope (holder routes; foreign live
refused). Refusal wording is centralized in `PlanClaim.Refusal`/`ReleaseRefusal`/`WriteScopeRefusal`
so hub-local and routed refusal match. The spoke still enforces first-writer-wins on its own row:
an unavoidable stale-projection race still resolves there and is recorded on the failed worker
command. MCP descriptions and `docs/features/mcp.md`/`docs/features/api.md` updated; REST routes
(`/plans/{id}/claim`, `/release`, `/write-scope`) surface the 422 `{ok:false, error}` consistently.
Added host/MCP/REST tests in `FleetReadTests` (`SpokeProjectedClaim_*`, `SpokeProjectedRelease_*`,
`SpokeProjectedClaimReleaseScope_RefusalsSurfaceConsistentlyOnRest`) covering live foreign refusal
naming holder/time, same-holder/stale/free routing, and confirming no worker command is enqueued on
refusal.

**Commits (on `zcode/collision-guards-fixes`):**
- `d6f08eb` fix: effective-hooksPath pre-push install + sync spoke claim/release/scope refusals
- plan Status Log commit (this commit, rebased onto `origin/main` @ `4d03b8e`)

**Tests run (2026-12-27, worktree `collision-guards-fixes`):**
- `bash scripts/hq-scripts-test.sh` (offline): **88 passed, 0 failed** (was 63; +25 hooksPath cases).
- `bash -n` on `hq-install-hooks.sh`, `hq-scripts-test.sh`, `hq-claims.sh`, `hq-land.sh`,
  `hq-prepush-hook.sh`: all clean.
- `dotnet test` filter `FullyQualifiedName~ClaimTests|~WriteScopeTests|~FleetReadTests`:
  **35 passed, 0 failed**; new tests alone: **3 passed, 0 failed**.
- Full suite (`dotnet test tests/AgentHQ.Tests --no-build`): run 1 **475 passed, 3 failed, 4 skipped**;
  run 2 **477 passed, 1 failed, 4 skipped** (482 total). Failures are the previously documented
  wall-clock watcher/timing flake class: `WatcherAndEventIntegrationTests.First_Index_*`,
  `MultiFilePlanTests.PartFileEditBumpsUmbrellaVersionAndProgress`,
  `RegistrationGapTests.WatcherAdoptsFileUnderDoneDirectoryAsDone`; each passed when re-run
  isolated (combined flake classes retry 22/23 with only RegistrationGap failing;
  `RegistrationGapTests` alone 8/8). No code changed between runs.

**Handoff:** branch `zcode/collision-guards-fixes` @ `d6f08eb` (+ this plan commit), rebased
onto `origin/main` @ `4d03b8e` (base `f361ac6`). Post-land: run `scripts/hq-install-hooks.sh` in `/home/andy/Projects/agent-hq` (and in
each pushing worktree, or set an absolute `core.hooksPath`) so the live guard becomes effective.


## Landing + re-verification (2026-12-27)

- Verifier-defect fixes landed on `main` as `866a411` (`d6f08eb` code, `22a1dd6` plan log);
  CI run **52044450438 success**, hub deployed. Shared checkout hook installed with
  `scripts/hq-install-hooks.sh`; `core.hooksPath` set to the absolute
  `/home/andy/Projects/agent-hq/.githooks` so every worktree resolves the live guard (the legacy
  inert `.git/hooks/pre-push` was removed).
- Independent re-verification (`dashboard-verify`): **Defect 1 PASS** (hook resolution from
  shared checkout + worktrees; `hq-scripts-test.sh` 88/0; scratch repo/worktree and real-worktree
  pushes to a scratch bare remote refused by a foreign claim then allowed after release;
  `HQ_LAND_IGNORE_CLAIMS=1` bypass remains by design) and **Defect 2 PASS** (live hub: foreign
  `claim_plan`, `set_plan_write_scope`, `release_plan` and outsider release all return a single
  synchronous `{ok:false,error}` naming holder, claim time and release path; same-holder operations
  succeed; no command queued on refusal). Evidence: `~/.nastv/verify-collision-guards-fixes/VERDICT.md`.
- Residual risks recorded: the guard is local/advisory (`--no-verify`, `HQ_LAND_IGNORE_CLAIMS=1`);
  claims live in the clone's `hq-claims.json`, not the hub store; a fresh clone/reset needs
  `hq-install-hooks.sh` re-run; a stale-projection race still resolves at the spoke
  (first-writer-wins).
- Archived to `docs/plans/done/agent-hq-collision-guards.md`; hub row verified → done with
  landed/deployed facts via the close path.
