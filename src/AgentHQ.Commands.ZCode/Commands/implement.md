<!-- agent-hq v6 -->
---
description: Implement the plan — code in its worktree, record `implementation-started` / `implemented`
---
Implement this plan: $ARGUMENTS.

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

This prompt owns the optional `implementation-started` overlay and the `implemented` receipt. Read
and execute the repository's `/plan:implement` workflow (normally
`.zcode/commands/plan/implement.md`): read the plan, AGENTS.md, and `docs/plans/lessons.md` and
account for each relevant lesson; do the code work in the plan's workspace on branch
`zcode/<name>`; keep plan edits on main through the docs lane; write/update the documentation the
plan requires; write and run the tests the plan calls for; tick Steps only for content actually
built and record deviations in the Status Log. Stop before merge — verify is the next gate.

After `reviewed` and the work branch exists and is pushed, you may record the overlay
`record implementation-started <plan>` (once per contract/branch; it is never a substitute for
`implemented`).

At handoff, after the branch is pushed and the tree is clean, run `next`; when it names
`implemented`, use the printed `RECORD:`. The normal form is:

`record implemented <plan> --test "<test command>: <result>" --clean-tree clean --implemented-by "<implementer>"`

`--test` is repeatable. The engine refuses failing test text or a dirty-tree claim and checks the
pushed branch head. There is no separate `/plan implemented` step — this prompt owns recording
`implemented`; the `implemented` prompt is only a record/recovery alias. On a verify-failed return,
follow `next`: a new `implemented` is recorded only when `next` names it at the new head. Do not
verify your own work.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
