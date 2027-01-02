<!-- agent-hq v6 -->
---
description: Abandon a plan — clean up worktree/branch, record `abandoned` (engine archives the plan)
---
Abandon this plan: $ARGUMENTS.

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

Abandoning keeps the plan file and its history; what abandons is the code container (worktree and
branch), with the plugin's snapshot as the safety net for anything uncommitted. Read and execute
the repository's `/plan:abandon` workflow (normally `.zcode/commands/plan/abandon.md`): show the
user what will be removed and confirm, then do the real cleanup — remove the worktree and delete
the branch. The cleanup is real work and must be truthful. Only after the cleanup, run `next` and
the printed `RECORD:`. The normal form is:

`record abandoned <plan> --reason "<why>" --cleanup "<worktree/branch cleanup fact>"`

The `abandoned` receipt is the terminal transition, legal from any non-terminal state, including
legacy unbaselined plans; the engine archives the active plan with `Status: Abandoned` and lands
the receipt. Do not run `git mv` or hand-write the archive; never pre-write `Status:`. There is no
hub-only abandoned transition. Report the receipt state and leftovers.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
