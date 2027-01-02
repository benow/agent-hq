<!-- agent-hq v6 -->
---
description: Finish a verified plan — write-up gate, land, deploy, archive, cleanup
---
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

## What this command owns

This prompt owns the done chain: `landed` (auto-recorded by the land actor), `deployed`, and
`archived`. Read and execute the repository's `/plan:done` workflow (normally
`.zcode/commands/plan/done.md`) for the full steps. A plan may land as complete or complete with
acknowledged deferrals — never as a silent partial. Defects repaired by verify are finished
evidence, not debt to re-litigate.

### Feature write-up send gate

Refuse close unless the Status Log has `FEATURE_WRITEUP: sent link=` or
`FEATURE_WRITEUP: sent skip reason=`. Missing send and missing named skip → stop. If the log shows
`FEATURE_WRITEUP: published` without send, send that already generated `/summary` link
unsolicited, append `FEATURE_WRITEUP: sent link=`, then continue. If the log shows
`FEATURE_WRITEUP: skip reason=` (`not-user-visible`, `tools-missing`, or `capture-unreachable`)
without `FEATURE_WRITEUP: sent skip reason=`, send Andy one line that no write-up was published and
why, append `FEATURE_WRITEUP: sent skip reason=<same>`, then continue. Done does not invent a new publisher or recapture unless
the skip token is `capture-unreachable` and the surface is reachable again. A Project worker's
coordinator message is not the send unless the coordinator puts the URL in the user-facing
Project reply in the same turn. Do not print a hub token.

### Normal order

1. The write-up gate above is satisfied, and the plan header carries non-empty `Summary:`,
   `User impact:`, and `Origin:` (`User impact: No user impact — engineering only` when the work
   is engineering-only).
2. **Land** from the plan's workspace using the repository's land verb (NASTV:
   `scripts/nastv-land.sh`; otherwise the repository's documented land/push path). The land actor
   automatically records the `landed` receipt. Do not call `record landed` as the normal path.
   Keep the workspace until after land.
   - `LAND: plan-receipt=FAILED` / exit 21 means the code IS on main but the receipt was NOT
     recorded. Run the exact printed strict `record-landed ... --base ...` recovery (it carries
     `--branch`, `--head`, `--base`, and the real `--classification`), then the printed
     `bash scripts/nastv-land.sh` re-run to finish shared-checkout reconcile and archived-plan
     store-close (exit 18 names an open store item). Do not substitute `record landed`; do not
     re-land code already on main.
   - `plan-receipt=skipped`: follow the printed reason. `content-identity-changed` means the
     verified content changed — re-verify it; `no-receipts` means the plan is unbaselined (no
     landed receipt). Do not hand-record `landed` for a skip.
   - Manual fallback only: the separate `record landed <plan> --classification deployable` or
     `record landed <plan> --classification docs-only` forms are only for an actor-less/legacy
     land; `next` still prints them. They are not the strict content-identity gate and must not
     override an actor `FAILED`/skip result.
3. Await the deploy fact and probe. The committed `docs/plans/.state/_deploy-facts.jsonl` ledger
   is the source: while `next` names `deployed`, its `MISSING:`/`WORK:` lines explain the unmet or
   red fact. The deploy workflow actor records green/undeployable-by-design/red/partial, and the
   land actor records no-run for no-trigger pushes. The gate reads that derived fact — never
   hand-assert `--result undeployable-by-design` or `--result no-run`; the engine refuses both as
   manual results. Manual `record deployed` is a green fallback only: use the printed `RECORD:` —
   normally `record deployed <plan> --result green --run "<run id>" --probe "<live probe result>"` —
   with a real run and live probe. A missing run for deployable content means await it (or
   land/dispatch a component-bearing change); a red or partial fact is a visible wait/incident,
   never faked — fix and redeploy. A red or queued deploy gets no `deployed` receipt.
   **Quiet archive path:** a session that must stop after land before the deploy fact settles may,
   once the write-up gate above is satisfied, run `record archived <plan>` while `deployed` is
   unmet (the engine allows it). Recording `archived` while `next` names `deployed` is the single
   authorized exception to the "record only the printed RECORD" rule; every other receipt follows
   the printed `RECORD:`. `next` then shows `archived-incomplete (not done)` — archived awaiting
   deploy — with `NEXT GATE: deployed`; `next`/receipt state is authoritative — the archived file
   header does not make it done. A later green/undeployable-by-design fact derives `done` with no
   session. Never fake `deployed` or claim done before the fact; a red/partial fact leaves the
   quiet-archived plan a visible wait/incident to resolve.
4. On the normal path after deploy, run the repository's store-close done gate (NASTV:
   `scripts/nastv-store-close.sh done-gate --plan <name>`). Store-close is NOT automated — on the
   quiet archive path it does not wait for the deploy and is not run automatically: `## Finishes`
   findings, problems, and features stay pending until a session runs
   `scripts/nastv-store-close.sh done-gate --plan <name>`, even after the deploy fact derives
   `done`. Never claim zero leftovers while a `## Finishes` item is still open.
5. **Archive** with `record archived <plan>` via `next` and the printed `RECORD:` (normally after
   the deploy fact and store-close; on the quiet archive path directly after the write-up gate).
   This is the archive actor: the engine moves the plan to `docs/plans/done/<Plan-Id>.md`, sets the
   mechanical `Status:`, and lands the receipt. Do not hand-write the archive commit or run
   `git mv`; never pre-write `Status:`. The legacy file watcher's archive/done adoption is board
   bookkeeping, never a substitute for this receipt.
6. **Clean up the worktree and branch on both paths, after land and archive** — on the quiet
   archive path too, before stopping. The code is on main and the branch is merged; use the
   repository's cleanup verb (NASTV: `scripts/nastv-workspace.sh remove <name>`) and confirm the
   worktree and branch are gone. Never wait for `deployed`/`done` or the legacy HQ close to clean
   up.
7. **Legacy board refresh (Phase 2; removed when the projection lands):** only after the receipt
   chain is done (a quiet-archived plan is not done until the deploy fact derives `done`), close
   the legacy Agent HQ board as the repository's done workflow describes (NASTV:
   `scripts/nastv-hq-close.sh close`, re-read and fail loudly if the board is not `done`). It is
   transitional bookkeeping, never the transition; do not close it at a quiet stop or before
   land/deploy/archive. Only the legacy HQ close waits for `done`. On the quiet path the later
   green/undeployable-by-design fact derives `done` with no session; the half-hour build-health
   auto-repair closes archived+verified HQ rows once the deploy has settled (or a resumed
   `/plan:done` closes it). Store-close is NOT automated; `## Finishes` items stay pending as
   step 4 says.

The normal order stays `landed → deployed → archived`. Do not record a false `deployed` receipt,
and never claim done before the deploy fact (a quiet archive shows `archived-incomplete`).
Report leftovers precisely: worktree/branch gone ✓; legacy HQ close and `## Finishes` store-close
pending when the quiet path stopped before the deploy fact settled. Never claim zero leftovers
while a `## Finishes` item is still open.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
