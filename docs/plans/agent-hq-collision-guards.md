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
