<!-- agent-hq v6 -->
---
description: Send a plan back to refinement with the reviewer's concerns (no receipt stage)
---
Send this plan back for refinement: $ARGUMENTS.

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

## No receipt stage

`sendback` records nothing. Append the reviewer's concerns to the plan's Status Log, refine the
plan on main through the repository's docs lane, then re-review in a fresh session. Do not record
`reviewed` (the verdict is not approved) and do not force another stage: `next` keeps naming
`reviewed` until a later approved review. There is no hub-only sendback transition.

## Legacy board refresh (Phase 2; removed when the projection lands)

There is no receipt to refresh from. Do not perform a hub-only sendback transition; the next
`reviewed` receipt moves the plan.
