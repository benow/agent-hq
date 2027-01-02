<!-- agent-hq v6 -->
---
name: plan:review
description: Review the plan — hunt gaps, inconsistencies and trip hazards, rewrite it with fixes, record `reviewed`
argument-hint: [plan path or name]
---

# /plan:review — harden the plan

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

This command does the review work and records the `reviewed` receipt. Typing `/plan:review`
records nothing; the receipt does.

## 1. Pick the target and load context

Resolve the plan name or path against main's `docs/plans/`. The plan's canonical copy lives ON
MAIN; review edits that copy through the repository's docs lane — never write the plan inside the
worktree and never leave plan edits as local-only commits. Read the plan from main, AGENTS.md,
`docs/plans/lessons.md`, and the relevant code. Run in a different session than the one that ran
`/plan start`.

## 2. Review and rewrite

Hunt gaps, inconsistencies, ambiguities, and trip hazards for a junior implementer who has no
context beyond the plan and the repository. List findings explicitly and append them to the plan's
Status Log so each is addressed; apply the fixes and rewrite the plan through the docs lane. Check
the plan against every relevant lesson. Keep the header and report metadata current and the
Verification Criteria concrete and testable.

## 3. Verdict

Conclude with a verdict: `approved` (ready for `/plan implement`), or `needs-author` (refine or
sendback, then re-review). A `needs-author` verdict records no `reviewed` receipt.

## 4. Record `reviewed`

After the review edits land on main, run `scripts/nastv-plan-state.sh next <plan>` and use the
printed `RECORD:`. The normal form is:

`record reviewed <plan> --reviewer "<reviewer>" --note "<review note>" --verdict approved`

The receipt binds the reviewed contract; if the contract changes, re-review and re-record it.
`next` keeps naming `reviewed` until a later approved review.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.

## 5. Report

findings grouped by class (gap / inconsistency / ambiguity / hazard / verification) · open
questions for the user, verbatim and blocking · code-side snapshot (commits so far, dirty state) ·
`Next: /plan implement docs/plans/<name>.md` in a different session.
