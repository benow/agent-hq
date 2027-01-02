<!-- agent-hq v6 -->
---
name: plan:abandon
description: Abandon a plan — remove its worktree and branch, record `abandoned` (the engine archives and lands the receipt)
argument-hint: <plan path or name> [reason]
---

# /plan:abandon — abandon the plan, keep the record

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

This command does the abandonment work and records the terminal `abandoned` receipt. Typing
`/plan:abandon` records nothing; the receipt does.

The plan file on main is durable by design: abandon never deletes it. What abandons is the CODE
container — worktree and branch — with the plugin's snapshot as the safety net for anything
uncommitted. Read and execute the repository's `/plan:abandon` workflow (normally
`.zcode/commands/plan/abandon.md`) for the full steps.

## 1. Identify the plan and show what abandoning means

Resolve the plan path or name on main. The first word after the plan, if any, is the reason. Gather
and show the user before touching anything: worktree state (commits on `zcode/<name>`, dirty file
count, size), what will be removed (worktree, branch), the snapshot path if any, and the archive
result. Confirm with the user. Legacy plans are allowed: a legacy plan may have no `Worktree:`
header, and the cleanup fact may truthfully be "no namesake worktree".

## 2. Real cleanup

Do the real cleanup: remove the worktree and delete the branch `zcode/<name>`. Both facts must be
truthful. Do not run `git mv` or hand-write the archive, and never pre-write `Status:`. There is no
bypass for code: cleanup is real work.

## 3. Record `abandoned`

Only after the cleanup, run `next` and the printed `RECORD:`. The normal form is:

`record abandoned <plan> --reason "<why>" --cleanup "<worktree/branch cleanup fact>"`

`abandoned` is the terminal transition, legal from any non-terminal state, including legacy
unbaselined plans (printed as `ALT:`). The engine archives the active plan with `Status: Abandoned`
and lands the receipt. There is no hub-only abandoned transition.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.

## 4. Report

- what was removed · snapshot at <path> (if any)
- plan archived at `docs/plans/done/<Plan-Id>.md` with the abandonment record, engine-owned
- receipt state from `next` (abandoned/terminal); the legacy board shows abandoned after any
  labelled refresh
- leftovers check via the worktree tooling and `git branch --list "zcode/<name>"`: gone ✓
- `Next:` none — or, if the user signalled a retry intent, `/plan start <new-name>` noting the old
  plan as prior art.
