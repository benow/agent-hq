<!-- agent-hq v6 -->
---
description: Record or recover `implemented` completion evidence (record/recovery alias)
---
Claim or recover completion evidence for this plan: $ARGUMENTS.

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

## Record/recovery alias for `implemented`

This prompt is a legacy claim surface and a record/recovery alias for the `implemented` gate;
there is no separate stage beyond `implemented`. It records only after the work exists.

- If the work is done, `next` names `implemented`, the branch is pushed, and the tree is clean,
  run the printed `RECORD:` — normally `record implemented <plan> --test "<test command>: <result>"
  --clean-tree clean --implemented-by "<implementer>"` (`--test` is repeatable).
- If the work is not done, do not record: follow `next` / `WORK:` and do the work in its own
  command. Never tick a step whose named content was not built.
- **Gates first.** Read the Verification Criteria and state, as a visible `Gates:` list, any
  criterion that cannot be evidenced yet — with exactly what unblocks it and who must act. A gate
  is not a deviation. If a gate is the only thing outstanding, record a typed `blocked` wait using
  the printed `RECORD:` (normally
  `record blocked <plan> --link-type decision|outstanding|dependsOn|external --link "<slug/path/plan>" --reason "<why waiting>" --owner "<who resolves>"`;
  add `--expiry` or `--recheck` as required) instead of leaving it silent.
- Be precise: a different session checks every claim against the Verification Criteria;
  overclaiming is the failure mode this evidence exists to catch. Do not verify your own work.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
