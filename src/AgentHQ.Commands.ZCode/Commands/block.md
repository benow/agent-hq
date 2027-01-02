<!-- agent-hq v6 -->
---
description: Mark a plan blocked with a typed wait
---
Mark this plan blocked on a typed wait: $ARGUMENTS.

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

A `blocked` wait is the transition; a free-text Status Log note alone is not a wait (it may
accompany the receipt). State what is blocking you, what you need to proceed, and what you have
already tried, then run `next` and the printed `RECORD:`. The normal form is:

`record blocked <plan> --link-type decision|outstanding|dependsOn|external --link "<slug/path/plan>" --reason "<why waiting>" --owner "<who resolves>"`

Add `--expiry YYYY-MM-DD` for `external`; add `--recheck YYYY-MM-DD` for `outstanding` or
`dependsOn`. One active wait at a time. While `WAIT:` is printed, do not stage work and do not use
an override: resolve the linked record and run the printed `unblocked` (or `reactivated`) resolver;
never record a stage to bypass the wait. The hub blocked flag is legacy only.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
