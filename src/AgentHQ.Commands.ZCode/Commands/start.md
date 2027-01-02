<!-- agent-hq v6 -->
---
description: Start or adopt a plan — plan on main, namesake workspace, record `started`
---
Start or adopt this plan: $ARGUMENTS.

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

This prompt owns the `started` receipt. Read and execute the repository's `/plan:start`
workflow (normally `.zcode/commands/plan/start.md`; follow the repository's AGENTS.md when it
does not exist) before recording anything.

- **Plan on main.** Draft or adopt the plan on main through the repository's documented docs
  lane — never a local-only plan commit on a shared checkout, and never the plan inside the
  worktree. The header carries `Worktree:` and `Branch:` plus the report metadata `Summary:`
  (≤240 chars), `User impact:` (≤400 chars), `Origin:` (≤240 chars) and, where known,
  `Depends on:` / `Supersedes:` / `Waiting on:`. The title is the first `# ` H1; Steps are
  checkboxes; Verification Criteria are concrete and testable.
- **Workspace and branch.** Create or bind the namesake code workspace/worktree on branch
  `zcode/<name>` and push the branch. Plan edits land on main; code lives on the worktree.
- **Record after the facts exist.** Once the plan file exists on main and the workspace/branch
  exists and is pushed, run `scripts/nastv-plan-state.sh next <plan>` and then the printed
  `RECORD:` — normally `record started <plan>`. For a legacy or unbaselined plan, run a printed
  `record baseline` action when `next` prints one.
- **Never record `started` for a plan that is not on main.** A `next` lookup failure before the
  plan is landed is expected, not a gate failure. If the plan is already `started` and the ask is
  refinement, there is no new `started` receipt: refine the plan on main via the docs lane and
  follow `next` (usually `reviewed`).
- Hand off to `/plan review` in a different session than the one that started the plan.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
