<!-- agent-hq v6 -->
---
description: Review a plan — hunt gaps, rewrite it with fixes, record `reviewed`
---
Review this plan: $ARGUMENTS.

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

This prompt owns the `reviewed` receipt. Read and execute the repository's `/plan:review`
workflow (normally `.zcode/commands/plan/review.md`). Review the plan against its Decision,
Steps, Verification Criteria, `docs/plans/lessons.md`, and the actual codebase: hunt gaps,
inconsistencies, ambiguities, and trip hazards for a junior implementer; append the findings to
the plan's Status Log; apply the fixes on main through the repository's docs lane (never leave
plan edits as local-only commits, and never write the plan inside the worktree).
Run in a different session than the one that ran `/plan start`.

After the review edits are on main, run `next` and use the printed `RECORD:`. The normal form is:

`record reviewed <plan> --reviewer "<reviewer>" --note "<review note>" --verdict approved`

The receipt binds the reviewed contract; if the contract changes, re-review and re-record it. A
`needs-author` verdict records no `reviewed` receipt: use sendback/refine and re-review; `next`
keeps naming `reviewed` until a later approved review. Approved is the handoff to implement in a
fresh session.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
