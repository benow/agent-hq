<!-- agent-hq v6 -->
---
name: plan:done
description: Finish a verified plan — write-up gate, land, await deploy, record deployed, archive, clean up
argument-hint: <plan path or name>
---

# /plan:done — land the plan

Finish this verified plan: $ARGUMENTS.

## Receipt contract

Run `scripts/nastv-plan-state.sh next <plan>` first. `NEXT GATE` is authoritative;
follow its `WORK:` / `RECORD:` / `WAIT:` / `ALT:` / `ADMIN:` lines. Do not do work ahead
of the gate and do not record a stage the gate did not name. Work first, then record with
the printed `RECORD:` and real evidence. A missed receipt is recorded late from the printed
command; receipts are idempotent — never hand-write `.state/<Plan-Id>.jsonl` and never
fabricate evidence. When `WAIT:` is printed, resolve the linked record and run the printed
`unblocked` or `reactivated`; never stage work or use an override while a wait is open.
Never write a `Status:` line; the engine sets the mechanical `Status:` only when it archives
the plan. The receipt ledger on main is the authority; Agent HQ remains the board until the
Phase 3 projection. Any hub section is transitional and labelled “Legacy board refresh
(Phase 2)”; it is never the transition. Typing this prompt records nothing; the receipt does.

If this repository has no `scripts/nastv-plan-state.sh`, the receipt path is unavailable:
follow that repository's AGENTS.md and plan command docs and its documented board path; never
write hub state directly.

This command does the done work and records the done chain: `landed` (auto-recorded by the land
actor), `deployed`, and `archived`. Typing `/plan:done` records nothing; the receipt does.

The verify gate's far side: this runs only after verification passed. A plan may land as complete,
or complete with acknowledged deferrals — never as a silent partial. On both the normal and quiet
paths the worktree and branch are removed after land+archive, before the session stops: worktree
gone, branch gone, code on main and pushed, plan archived in `docs/plans/done/`. On the quiet path
the legacy HQ close and `## Finishes` store-close may still be pending; never claim zero leftovers
while a `## Finishes` item is still open. Two things this command must never do: re-litigate
defects verify repaired (those are finished evidence), or stop short of the merge and push. Read
and execute the repository's `/plan:done` workflow (normally `.zcode/commands/plan/done.md`) for
the full steps.

## 1. Feature write-up send gate

Refuse close unless the Status Log has `FEATURE_WRITEUP: sent link=` or
`FEATURE_WRITEUP: sent skip reason=`. Missing send and missing named skip → stop. If the log shows
`FEATURE_WRITEUP: published` without send, send that already generated `/summary` link unsolicited,
append `FEATURE_WRITEUP: sent link=`, then continue. If the log shows
`FEATURE_WRITEUP: skip reason=` (`not-user-visible`, `tools-missing`, or `capture-unreachable`)
without `FEATURE_WRITEUP: sent skip reason=`, send Andy one line that no write-up was published and
why, append `FEATURE_WRITEUP: sent skip reason=<same>`, then continue. Done does not invent a new publisher or recapture unless
the skip token is `capture-unreachable` and the surface is reachable again. A Project worker's
coordinator message is not the send unless the coordinator puts the URL in the user-facing Project
reply in the same turn. Do not print a hub token.

The plan header must also carry non-empty `Summary:`, `User impact:`, and `Origin:`
(`User impact: No user impact — engineering only` when the work is engineering-only). Refresh the
header on main through the docs lane before closing if it is missing them.

## 2. Completeness audit

Audit the plan's Steps, Verification Evidence, and Deferred section. Acknowledge every deferral
explicitly; a plan lands as complete or complete with acknowledged deferrals only. Do not reopen
what verification repaired.

## 3. Land the branch

From the plan's workspace, use the repository's land verb (NASTV: `scripts/nastv-land.sh`; otherwise
the repository's documented land/push path). Do not remove the workspace before land. The land
actor automatically records the `landed` receipt; do not call `record landed` as the normal path.
Keep the workspace until after land.

- `LAND: plan-receipt=FAILED` / exit 21 means the code IS on main but the receipt was NOT recorded.
  Run the exact printed strict `record-landed ... --base ...` recovery (it carries `--branch`,
  `--head`, `--base`, and the real `--classification`), then the printed
  `bash scripts/nastv-land.sh` re-run to finish shared-checkout reconcile and archived-plan
  store-close (exit 18 names an open store item). Do not substitute `record landed`; do not re-land
  code already on main.
- `plan-receipt=skipped`: follow the printed reason. `content-identity-changed` means the verified
  content changed — re-verify it; `no-receipts` means the plan is unbaselined (no landed receipt).
  Do not hand-record `landed` for a skip.
- Manual fallback only: the separate `record landed <plan> --classification deployable` or
  `record landed <plan> --classification docs-only` forms are only for an actor-less/legacy land;
  `next` still prints them. They are not the strict content-identity gate and must not override an
  actor `FAILED`/skip result.

## 4. Deploy and probe

Await the deploy fact and probe the live surface. The committed
`docs/plans/.state/_deploy-facts.jsonl` ledger is the source: while `next` names `deployed`, its
`MISSING:`/`WORK:` lines explain the unmet or red fact. The deploy workflow actor records
green/undeployable-by-design/red/partial, and the land actor records no-run for no-trigger pushes.
The gate reads that derived fact — never hand-assert `--result undeployable-by-design` or
`--result no-run`; the engine refuses both as manual results. Manual `record deployed` is a green
fallback only: use the printed `RECORD:` — normally `record deployed <plan> --result green --run
"<run id>" --probe "<live probe result>"` — with a real run and live probe. A missing run for
deployable content means await it (or land/dispatch a component-bearing change); a red or partial
fact is a visible wait/incident, never faked — fix and redeploy. A red or queued deploy gets no
`deployed` receipt.

**Quiet archive path.** A session that must stop after land before the deploy fact settles may,
once the write-up gate is satisfied, run `record archived <plan>` while `deployed` is unmet (the
engine allows it). Recording `archived` while `next` names `deployed` is the single authorized
exception to the "record only the printed RECORD" rule; every other receipt follows the printed
`RECORD:`. `next` then shows `archived-incomplete (not done)` — archived awaiting deploy — with
`NEXT GATE: deployed`; `next`/receipt state is authoritative — the archived file header does not
make it done. A later green/undeployable-by-design fact derives `done` with no session. Before
stopping, clean up the worktree and branch (§6) — never wait for `deployed`/`done`. Never fake
`deployed` or claim done before the fact; a red/partial fact leaves the quiet-archived plan a
visible wait/incident to resolve.

## 5. Store-close and archive

On the normal path, run the repository's store-close done gate (NASTV:
`scripts/nastv-store-close.sh done-gate --plan <name>`), then record the archive via `next` and the
printed `RECORD:` — normally `record archived <plan>`. On the quiet archive path, archive after the
write-up gate and stop without waiting for store-close. Store-close is NOT automated: `## Finishes`
findings, problems, and features stay pending until a session runs
`scripts/nastv-store-close.sh done-gate --plan <name>`, even after the deploy fact derives `done`.
Never claim zero leftovers while a `## Finishes` item is still open. This is the archive actor: the
engine moves the plan to `docs/plans/done/<Plan-Id>.md`, sets the mechanical `Status:`, and lands
the receipt. Do not hand-write the archive commit or run `git mv`; never pre-write `Status:`. The
legacy file watcher's archive/done adoption is board bookkeeping, never a substitute for this
receipt. The normal order stays `landed → deployed → archived`. Do not record a false `deployed`
receipt, and never claim done before the deploy fact.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.

## 6. Cleanup

**Clean up the worktree and branch on both paths, after land and archive** — on the quiet archive
path too, before stopping. The code is on main and the branch is merged; use the repository's
cleanup verb (NASTV: `scripts/nastv-workspace.sh remove <name>`) and confirm the worktree and
branch are gone. Never wait for `deployed`/`done` or the legacy HQ close to clean up.

## 7. Legacy HQ close

Only after the receipt chain is done (and the deploy fact has settled — a quiet-archived plan is
not done until then), close the legacy Agent HQ board as the repository's done workflow describes
(NASTV: `scripts/nastv-hq-close.sh close`, re-read and fail loudly if the board is not `done`). It
is transitional bookkeeping, never the transition; do not close it at a quiet stop or before
land/deploy/archive. Only the legacy HQ close waits for `done`. On the quiet path the later
green/undeployable-by-design fact derives `done` with no session; the half-hour build-health
auto-repair closes archived+verified HQ rows once the deploy has settled (or a resumed
`/plan:done` closes it).

## 8. Report

Report leftovers precisely: worktree/branch gone ✓; legacy HQ close and `## Finishes` store-close
pending when the quiet path stopped before the deploy fact settled. Never claim zero leftovers
while a `## Finishes` item is still open. One block: completion outcome (complete / with N
acknowledged deferrals, one line each) · commits landed and push sha · deploy run and probe ·
receipt chain from `next` (landed, deployed, archived, or the real next state) · plan archived at
`docs/plans/done/<Plan-Id>.md` · leftover check: worktree gone ✓ branch gone ✓ · legacy HQ close:
done ✓ or pending at a quiet stop (half-hour build-health auto-repair or a resumed session once
the deploy fact settles) · store-close done gate: passed ✓ or pending for `## Finishes` items (not
automated — run `scripts/nastv-store-close.sh done-gate --plan <name>`).
