<!-- agent-hq v6 -->
---
name: plan:verify
description: Verify the plan — re-run every check, repair evident defects, record per-criterion evidence, deliver a verdict
argument-hint: <plan path or name>
---

# /plan:verify — prove the plan is implemented, and repair what you find

Verify this implemented plan: $ARGUMENTS.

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

This command does the verification work and records the verification chain
(`verification-started`, `verify-failed`, `verified`). Typing `/plan:verify` records nothing; the
receipt does.

Verification is adversarial **and** corrective. Check that everything the plan promised is actually
there by running it yourself, reading the diffs, and probing the live system; when something is
wrong and the fix is evident, repair it in this pass (with a guardrail) and re-prove it. Never bend
the contract to the code: change code to match a recorded decision, never amend a decision to match
the code. Run in a different session than the one that ran `/plan implement`, and record the honest
separation-of-duties fact (`--sod "different-actor"` or `--sod "same-actor"`; same-actor is
flagged).

## 1. Start verification

Run `scripts/nastv-plan-state.sh next <plan>` and record the start marker:
`record verification-started <plan> --verifier "<verifier>"`. It binds the implemented head, opens
the repair window, and is required before `verify-failed`.

## 2. Prove the criteria

Read the Verification Criteria, the Status Log evidence, the lessons, and the recorded commits'
diffs. Build a criterion→test map and work through every criterion yourself. Mutation-check new
load-bearing tests: break the guarded behavior and confirm the test fails. Check a failing
expectation against the contract before changing anything.

## 3. Repair evident defects in this pass

When something is wrong and the fix is evident, capture the broken state, repair it on the plan's
branch with a guardrail, re-run the checks, and re-prove the criterion. A repaired head is verified
with the printed `--repair "<what was repaired>"` evidence. **Gates before verdicts:** if a
criterion is gated on a human action (a push, a credential, a decision the code cannot make), ask
the operator the one specific question that unblocks it and record a typed `blocked` wait rather
than burning a fail cycle.

## 4. Failures that are not repaired in pass

For a §3.2 failure that you cannot or must not repair, run `next` and the printed `RECORD:`:

`record verify-failed <plan> --failed "<failing criterion/test>" --verifier "<verifier>"`

`--failed` is repeatable, **not** `--criterion`; optional `--note "<punch list>"`. Classify each
failure: foreseeable oversight → draft a lesson entry in `docs/plans/lessons.md`; genuinely novel →
note only. Follow `next`: a same-head repair re-verifies in the repair window with `--repair`; a
code change at a new head needs a new `implemented` first. No hub-only `fixing` transition.

## 5. Feature write-up send gate (required before `verified`)

Capture/record the feature write-up on the proving UAT/implement-hub surface — never capture on
live NASTV, production, or the TV. Hold the lease until the send or named skip; do not run
`nastv-uat.sh down` before the send. Write a title plus 2–6 user-perspective sentences (max 800
characters) and a demo video of the proved surface. Record it via `feature_writeup_record` with
this plan's `planId` and a short `howToView` operator line — how to see the delivered behavior,
≤ 400 chars — so it links to the plan's Evidence tab and daily report. Both fields are optional at
the tool, but a plan verify supplies them. Upload the video per the repository's documented
write-up tools, then publish and use the `link` it returns. Mail is optional and is not the send;
do not invent a new publisher.

Append exactly `FEATURE_WRITEUP: published id=<uuid> link=<url>`, then send Andy that generated
`/summary` URL unsolicited, then append `FEATURE_WRITEUP: sent link=<url>`. The sent token means
the URL appears in the message Andy reads for this session, in this same session; a Project worker
puts the URL in the coordinator message and the coordinator must put it in the user-facing Project
reply in the same turn. "On request" and prose without the sent token are not the send.

A named skip is allowed only for one of: `not-user-visible`; `tools-missing` — only for a feature
verified before the HQ write-up tools existed, so a current verify must not use it; or
`capture-unreachable` — after one logged retry of the capture surface. Log the named skip by
appending `FEATURE_WRITEUP: skip reason=<same>`, tell Andy, then append
`FEATURE_WRITEUP: sent skip reason=<same>`.

Refuse `verified` while the Status Log has neither `FEATURE_WRITEUP: sent link=` nor
`FEATURE_WRITEUP: sent skip reason=`. Capture or publication alone is not the pass. Do not print
a hub token.

## 6. Passing

Only after every criterion PASSes, the criterion→test map exists, the mutation check has run, any
repair is re-proven, and the write-up gate is satisfied, run `next` and the printed `RECORD:`. The
normal form is:

`record verified <plan> --criterion "<criterion → test>" --mutation "<mutation-check result>" --verifier "<verifier>" --verdict pass --writeup "sent: <write-up link>" --sod "different-actor" --implemented-by "<implementer>"`

Repeat `--criterion` for each criterion; use `--writeup "skip: <reason>"` for a named skip; use the
real `--sod` (`different-actor` or `same-actor`); add `--repair "<what was repaired>"` when the head
was repaired. A bare `--repair` is refused, and failing verdict evidence or a missing criterion map,
mutation check, write-up, or honest `--sod`/`--implemented-by` refuses. `/plan pass` and `/plan
fail` are record-only aliases for these gates, never separate transitions.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.

## 7. Report

- verdict line: N/N criteria pass (m repaired in this pass) | k FAIL | j pending-user
- repairs: one line each — criterion → what was wrong → the commit
- failures verbatim (they ARE the punch list), each tagged with its class
- worktree snapshot: commits, dirty state
- the filled-in `Next:` line from `next`.
