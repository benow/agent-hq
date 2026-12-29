<!-- agent-hq v5 -->
---
name: plan:done
description: Finish a verified plan — audit completeness, archive it, merge the worktree branch, push once, clean up every trace
argument-hint: <plan path or name>
---

# /plan:done — land the plan

The verify gate's far side: this runs only after verification passed. A plan
may land as complete, or complete with acknowledged deferrals — never as a
silent partial. It leaves zero leftovers: worktree gone, branch gone, code on
main and pushed, plan archived in `docs/plans/done/`.

Typing `/plan:done <file>` does **not** move the hub: the colon form is a
workflow prompt and HQ stays `verified` until the facts-carrying close at
step 7.1. If the plan is not `verified`, stop and run /plan:verify first. The
close records the done facts in the same transition that enters done:
`update_plan_status` (`status: "done"` plus the facts) or `record_plan_outcome`
(`status: "done"` plus the facts); `close_archived_plan` with the facts is for
an already-archived file. A bare space-form `/plan done <file>` enters done
immediately with no facts, so facts added later are the flagged backfill
exception (`backfill: true`, plan `factsBackfilled: true`) — use the space
form only as an explicit fallback, and never as the normal workflow close.

## 1. Identify the plan
- Path-or-name: `/` or `.md` in `$ARGUMENTS` → path, name = basename minus
  `.md`; otherwise the name. Resolve on main; require the `Worktree:` header.
  Check the hub: status `verified` → proceed. Anything else → confirm with
  the user before proceeding (and expect the hub to have flagged it).

## 1.1 Feature write-up send gate
Re-read the plan Status Log on main before archive. `/plan:done` refuses close
unless the log has `FEATURE_WRITEUP: sent link=` or
`FEATURE_WRITEUP: sent skip reason=`. Prose without those tokens is not the
send. Do not print a hub token. Do not invent a new publisher. Mail is not
the send.

- Missing send and missing named skip → stop. Do not archive, land, or close HQ.
- The log shows `FEATURE_WRITEUP: published` without `FEATURE_WRITEUP: sent link=`
  → send that already generated `/summary` URL to Andy unsolicited, append
  `FEATURE_WRITEUP: sent link=<url>`, then continue. A Project worker puts the
  URL in the coordinator message and requires the coordinator to put that URL
  in the user-facing Project reply in the same turn. A coordinator-only worker
  report is not the send.
- The log shows `FEATURE_WRITEUP: skip reason=` (`not-user-visible`,
  `tools-missing`, or `capture-unreachable`) without
  `FEATURE_WRITEUP: sent skip reason=` → send Andy one line that no write-up
  was published and why, append `FEATURE_WRITEUP: sent skip reason=<same>`,
  then continue.
- Done does not recapture, except when the skip token is `capture-unreachable`
  and the capture surface is reachable again: then record, video-upload,
  publish, and send as `/plan:verify` §5.1 requires, logging the published and
  sent tokens, before archive.
- User-scope `/plan done` carries the same refuse.

## 2. Pre-flight on main
- `git status --porcelain` — staged files you did not stage are not yours to
  commit (shared checkout). Foreign staged content → stop and report.
- `git fetch origin`, then `git log --oneline origin/main..HEAD`: every local
  commit must be a `plan: <name> —` commit of THIS plan or explicitly
  intended. Anything else (another agent's local work) → stop, show the list,
  coordinate — never sweep silently.

## 3. Final commit in the worktree
Using `git -C "<worktree-path>"` (its index is private to this plan):
- `git status --porcelain` → review what is uncommitted; eyeball the diff
  (`git diff --stat`, untracked list) for junk: build outputs, caches,
  anything secret. Remove/exclude junk, then stage the reviewed remainder
  (`git add -A` is acceptable INSIDE the worktree, only after this review).
- Commit with a real message. Nothing left → skip.
- `git log --oneline main...HEAD` — capture the branch's commit list for the
  report.

## 4. Audit completeness — the deferral gate
Build the completion ledger from the plan itself: every commitment (each
phase, deliverable, Verification Criterion) → implemented / partial / not
implemented, evidenced against the branch. If a **Verification Evidence**
section exists (from /plan:verify), cite it per criterion instead of
re-deriving; spot-check FAIL-adjacent and Deferred items yourself.
- Everything implemented → done.
- Gaps exist → write them into the plan as an explicit **Deferred** section,
  one entry per gap: what was not implemented, why, and what finishing it
  takes. Present the gap list to the user verbatim and require explicit
  acknowledgement that each may remain unimplemented.
- User declines or is unavailable → STOP: report what remains and point back
  to `/plan implement docs/plans/<name>.md`.
- Never mark gaps complete without evidence; never bury a gap in prose.

## 4.1 Refresh report metadata and record done facts
- Refresh the plan header's `Summary:`, `User impact:` and `Origin:` lines to
  describe the finished work in one sentence / 1–2 sentences (≤240 / ≤400
  chars); add any relationship lines if still missing. Commit them on main.
  The done gate refuses a done transition with an empty `User impact:` or
  `Origin:` — engineering-only work sets `User impact: No user impact —
  engineering only`; origin is always required.
- Record the done-state facts Agent HQ cannot infer (`verifiedBy` /
  `verifiedAt` / `doneAt` and, where known, `landedSha` (merged),
  `deployedSha` and `deployRunId` (live)) in the transition that enters done
  at step 7.1, after the merge and push. The report distinguishes merged
  (landedSha) from live (deployedSha/deployRunId); never invent a value. Do
  not use the space-form `/plan done` now: it enters done with no facts, and
  a facts-only `record_plan_outcome` afterwards is recorded as a flagged
  backfill (`backfill: true`, plan `factsBackfilled: true`) — the exception,
  not the default.

## 5. Archive the plan on main
- `git mv docs/plans/<name>.md docs/plans/done/<name>.md` (create `done/`
  first if absent); commit once with explicit pathspecs covering both paths:
  `plan: <name> — done, complete` (or `complete with N deferrals`).
  Agent HQ watches the plans directory and records the archive move itself —
  the registration re-points to `done/`; nothing else to do.
- If anything after this step aborts the finish, update the Status Log
  honestly (commit `plan: <name> — merge pending, conflicts`) before stopping.

## 6. Remove the worktree
Call the git-worktrees `worktrees_remove` tool with `{name: "<name>"}` —
after step 3 it is clean, so no force; the branch `zcode/<name>` is kept
deliberately until the merge lands.

## 7. Merge and push — in main
- `git pull --rebase` (local `plan: <name> —` docs commits rebase cleanly over
  an advanced origin; if the rebase itself conflicts, stop and report).
- `git merge zcode/<name>` with message `merge plan: <name> — <title>`.
  - Clean → continue.
  - Conflicts → attempt resolution first, using the plan and the branch
    history as ground truth (the plan file cannot conflict — it never lived
    in the branch). Test after resolving. If you cannot resolve cleanly:
    stop, list the conflicted files with each side's intent, and work through
    them with the user interactively.
- `git push origin main` — the ONE push: plan commits + merge together.

## 7.1 Close the plan in Agent HQ with facts
The plan is still `verified`: the colon prompt did not move it. Close it now in
the transition that enters done, with the facts the hub cannot infer:
`update_plan_status` with `status: "done"` plus `verifiedBy` / `verifiedAt` /
`doneAt` and `landedSha` (the merge commit on main) and, where known,
`deployedSha` / `deployRunId`; or `record_plan_outcome` with a `status` of
`done` plus the same facts. The archived file's `User impact:` / `Origin:`
header satisfies the done gate (refresh them in step 4.1 if missing, then edit
the archived copy if it was already moved), and the hub records evidence gaps
from the archived Status Log. If the hub refuses naming missing metadata, fix
the header and retry. Do not fall back to the facts-less space form.

## 8. Clean up and verify zero leftovers
- `git branch -d zcode/<name>` — must succeed as merged; if it refuses,
  investigate, never force-delete blindly.
- Confirm with `worktrees_list`: no worktree `<name>`. Confirm
  `git branch --list "zcode/<name>"` is empty.

## 9. Report
One block: completion outcome (complete / with N acknowledged deferrals, one
line each mirroring the Deferred section) · commits landed (branch list +
merge sha) · push sha · plan archived at `docs/plans/done/<name>.md` ·
leftovers check: worktree gone ✓ branch gone ✓ · hub shows the plan `done`.
