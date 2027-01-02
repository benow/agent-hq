<!-- agent-hq v6 -->
---
name: plan:implement
description: Implement the plan — code in its worktree, self-verify, record `implementation-started` / `implemented`
argument-hint: <plan path or name>
---

# /plan:implement — build the plan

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

This command does the implementation work and records the optional `implementation-started`
overlay and the `implemented` receipt. Typing `/plan:implement` records nothing; the receipt does.

## 1. Identify and load the contract

Resolve the plan on main; read the full plan, AGENTS.md, and `docs/plans/lessons.md`. Account for
each relevant lesson in your work. Two trees, one rule each: CODE happens in the plan's workspace
on branch `zcode/<name>`; the PLAN reads/writes happen on main through the repository's docs lane
— never write the plan inside the worktree.

## 2. Build in the worktree

Implement step by step. Tick Steps checkboxes only for content actually built; record deviations in
the Status Log. Documentation is part of the deliverable: write/update it as the plan's
Documentation section specifies, alongside the code. Write and run the tests the plan calls for.
Stop before merge — verify is the next gate.

## 3. Markers and completion

After `reviewed` and the work branch exists and is pushed, you may record the overlay
`record implementation-started <plan>` (once per contract/branch; never a substitute for
`implemented`).

At handoff, after the branch is pushed and the tree is clean, run `next`; when it names
`implemented`, use the printed `RECORD:`. The normal form is:

`record implemented <plan> --test "<test command>: <result>" --clean-tree clean --implemented-by "<implementer>"`

`--test` is repeatable. The engine refuses failing test text or a dirty-tree claim and checks the
pushed branch head. There is no separate `/plan implemented` step — this workflow owns the
implemented receipt; the `implemented` prompt is only a record/recovery alias. On a verify-failed
return, follow `next`: a new `implemented` is recorded only when `next` names it at the new head.
If a gate is the only blocker, record a typed `blocked` wait through `next` and the printed
`RECORD:` (normally `record blocked <plan> --link-type decision|outstanding|dependsOn|external --link "<slug/path/plan>" --reason "<why waiting>" --owner "<who resolves>"`;
add `--expiry` or `--recheck` as required); never leave it silent or tick unbuilt work. Do not verify
your own work.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.

## 4. Report and stop

- what was built (files and commits on `zcode/<name>`)
- self-verification results (suites, outcomes)
- what a verifier should run, and anything the user must check by hand
- anything left open or deferred
- `Next: /plan verify docs/plans/<name>.md` — in a DIFFERENT session from this one; the verified
  receipt records separation of duties (`--sod`).
