<!-- agent-hq v6 -->
---
description: Record a failed verification with reproducible failures (record alias for `verify-failed`)
---
Record a failed verification: $ARGUMENTS.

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

## Record-only alias for `verify-failed`

This prompt is a record-only state alias for the `verify-failed` gate, never a separate
transition. Use it only when `next` names the repair path and a `verification-started` at the
implemented head exists; otherwise stop and follow `next`. Append precise, reproducible failures
to the Status Log, then run the printed `RECORD:` — normally
`record verify-failed <plan> --failed "<failing criterion/test>" --verifier "<verifier>"` (repeat
`--failed` for each failure; optional `--note "<punch list>"`; **not** `--criterion`). Classify
each failure: foreseeable oversight → draft a lesson entry in `docs/plans/lessons.md`; genuinely
novel → note only. Then follow `next`: a same-head repair re-verifies with `--repair`; a code
change at a new head needs a new `implemented`. No hub-only `fixing` transition.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
