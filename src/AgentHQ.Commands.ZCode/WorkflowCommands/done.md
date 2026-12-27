<!-- agent-hq v4 -->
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

Typing `/plan:done <file>` already recorded `verified → done` — Agent HQ
enforces that a plan can only be done from `verified`; if the hub rejected it,
the plan was not verified yet: stop and run /plan:verify first.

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
- Refresh the plan header's `Summary:` and `User impact:` lines to describe the
  finished work in one sentence / 1–2 sentences (≤240 / ≤400 chars); add
  `Origin:` and any relationship lines if still missing. Commit them on main.
- Record the done-state facts Agent HQ cannot infer: pass `verifiedBy` /
  `verifiedAt` / `doneAt` and, where known, `landedSha` (merged),
  `deployedSha` and `deployRunId` (live) through
  `record_plan_outcome` / `update_plan_status` (or
  `POST /plans/{id}/outcome`). The report distinguishes merged (landedSha)
  from live (deployedSha/deployRunId); never invent a value.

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
