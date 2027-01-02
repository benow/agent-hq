<!-- agent-hq v6 -->
---
name: plan:start
description: Start a plan — draft it on main, create its namesake worktree, record `started`
argument-hint: <name> [title words...]
---

# /plan:start — open a plan (worktree isolation)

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

This command does the start work and records the `started` receipt. Typing `/plan:start <name>`
records nothing; the receipt does.

## 1. Identify the plan

One identifier everywhere: the plan name is the worktree name, the branch `zcode/<name>`, and the
plan file `docs/plans/<name>.md` (single-file; for a multi-file/directory plan follow the
repository's documented plan shape). `$ARGUMENTS` begins with the name or path; the rest are title
words.

## 2. The plan lives on main

Draft or adopt the plan ON MAIN through the repository's documented docs lane (NASTV: a docs-mode
workspace, landed with `scripts/nastv-land.sh`; the shared checkout never commits). Never write the
plan only inside the worktree or leave it unlanded. The header carries `Worktree:`, `Branch:`,
`Started:`, and the report metadata `Summary:` (≤240 chars), `User impact:` (≤400 chars), `Origin:`
(≤240 chars), plus `Depends on:` / `Supersedes:` / `Waiting on:` where known. The title is the
first `# ` H1; Steps are checkboxes; Verification Criteria are concrete and testable. Adoption: a
plan drafted elsewhere with no live labeled worktree is a handoff, not a name collision — adopt the
file, stamp the header, and bind/reuse the foreign branch if it carries the plan.

## 3. Workspace and branch

Create or bind the namesake workspace/worktree on branch `zcode/<name>` and push the branch. Label
the worktree task `plan: <title>` where the repository's worktree tooling supports it; do not lock
it to another agent/task. Plan edits land on main; code lives on the worktree.

## 4. Record `started`

For a brand-new plan: land the plan doc first, then run `scripts/nastv-plan-state.sh next <plan>`
and the printed `RECORD:` — normally `record started <plan>`. For an adoption or existing plan, run
`next` first and follow it. A `next` lookup failure before a brand-new plan is landed is expected,
not a gate failure. For a legacy or unbaselined plan, follow a printed `record baseline` action.
Never record `started` for a plan that is not on main. If the plan is already `started` and the ask
is refinement, no new receipt: refine the plan on main via the docs lane and follow `next` (usually
`reviewed`).

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.

## 5. Scope with the user, then hand off

Walk the draft; record every decision in the plan file as it lands through the docs lane. You are
drafting and scoping, not implementing code. Hand off to `/plan review` in a different session.

## 6. Report

One block, one line each: plan file on main (copyable path) · workspace path · branch · receipt
state from `next` (and the legacy board state if refreshed) · reminder: plan edits are landed on
main through the docs lane, code commits live on `zcode/<name>` · `Next: /plan review
docs/plans/<name>.md` · `/plan abandon docs/plans/<name>.md` to give up.
