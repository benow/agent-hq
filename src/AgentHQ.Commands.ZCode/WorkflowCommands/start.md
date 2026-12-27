<!-- agent-hq v4 -->
---
name: plan:start
description: Start a plan — draft it on main, create its namesake worktree, keep Agent HQ tracking it
argument-hint: <name> [title words...]
---

# /plan:start — open a plan (worktree isolation)

One identifier everywhere: the plan name is the worktree name, the branch
`zcode/<name>`, and the plan file `docs/plans/<name>.md` (single file) or
`docs/plans/<name>/00-OVERVIEW.md` (multi-file plan: the overview is the plan of
record, parts are `01-…md`, `02-…md` beside it). THE PLAN LIVES ON
MAIN (committed locally, pushed only at /plan:done) — it is the source of
truth and the durable record even if the plan is later abandoned. CODE lives
in the worktree. Never write the plan file inside the worktree.

Agent HQ records the state; this command does the work. Typing
`/plan:start <name>` already recorded `submitted → refining` for a registered
plan. If Agent HQ did not record it (a brand-new plan is not registered yet —
the hub shows a `hook.rejected` event), register it first (the hub UI, or your
project manager via `submit_plan`), then run `/plan start docs/plans/<name>.md`
to record it. The hub database — not any header line — is the single status
authority: never write a `Status:` line into the plan file.

## 1. Parse `$ARGUMENTS`
- Name-shaped first word (kebab-case: letters/digits/`.`/`_`/`-`): that is the
  plan name; remaining words are the title. Otherwise slugify the whole input,
  show it, let the user correct it. No input: ask — do not auto-generate.

## 2. Pre-flight
- Confirm `.zcode/worktree.json` sets `"autoSession": false`. If not, warn:
  this flow edits and commits main's plan file, which an auto-session cannot
  do (main checkout is read-only there). Continue only if the user accepts.
- Call the git-worktrees `worktrees_list` tool. A worktree named `<name>` or
  branch `zcode/<name>` with a `plan:` task already exists → offer to resume
  it (/plan:review) instead.
- `docs/plans/<name>.md`, `docs/plans/<name>/`, or `docs/plans/done/<name>.md`
  exists on main → name collision; ask for a different name.

## 3. Draft the plan ON MAIN
Single file at `<main-checkout>/docs/plans/<name>.md`, or — for a plan big
enough to gate part-by-part — a directory `docs/plans/<name>/` whose
`00-OVERVIEW.md` carries the decision, architecture, part index with gates,
program criteria and Status Log, and whose part files (`01-…md` …) each carry
Goal/Context/Decisions/Steps/Verification Criteria/Documentation/Status Log of
their own. Either way, in the file(s):
- Header block first: `Worktree: <name> · Branch: zcode/<name> · Started:
  <date>` — mechanical facts only; status lives in Agent HQ.
- In the same header block (before the first `## ` section), write the author
  metadata Agent HQ parses deterministically into the plan record — no model
  writes these, and empty means unstated:
  - `Summary: <one sentence, ≤240 chars>`
  - `User impact: <1–2 sentences, ≤400 chars>`
  - `Origin: <provenance ≤240 chars>` (e.g. `QA finding F63.2`, `feature request #123`, `Andy request 2026-12-27`, `agent discovery`)
  - optional `Depends on: <slug-or-id>, <slug-or-id>` (or a bullet list under `## Dependencies`)
  - optional `Supersedes: <slug-or-id>` / `Superseded by: <slug-or-id>`
  - optional `Waiting on: andy|agent|external`
  The plan's Title is its first `# ` H1 (falling back to the plan name).
- Then the standard sections: `## Goal`, `## Context`, `## Decision` (what we
  have now, what this changes, what it is worth, the decision asked,
  recommendation), `## Steps` (markdown checkboxes — they drive Agent HQ's
  progress count), `## Dependencies`, `## Verification Criteria` (concrete
  checks /plan:verify will audit), `## Documentation`, `## Status Log`.
  Open questions listed explicitly. In a multi-file plan, checkboxes in every
  part file count toward the overview plan's progress; a part file may later be
  registered as its own plan when its gate opens, and then tracks itself.
- Commit locally with an explicit pathspec — never push, never a bare commit:
  `git -C <main> commit -m "plan: <name> — draft, <title>" -- docs/plans/<name>.md`
  (or `-- docs/plans/<name>/` for a directory plan)

## 4. Create the worktree
Call the git-worktrees `worktrees_create` tool with `{name: "<name>"}` —
nothing else: no `agentId`, no `sessionId`, no `task` on create (the plan is
worked by THIS conversation; an agentId would lock the worktree). Default base
unless the user asked otherwise. On `isError`: show the message, stop — never
fall back to raw `git worktree` commands.

## 5. Label it
Call `worktrees_set_task` with `{name, task: "plan: <title>"}` — task only,
no agentId. This label is the reverse-lookup registry for /plan:review,
/plan:implement, /plan:verify, /plan:done and /plan:abandon.

## 6. Keep Agent HQ in the loop
If the plan is not registered yet, register it now so progress and state are
tracked from the first draft. A drafted file (single or directory plan) is
REGISTERED, not rewritten: hub UI, or `POST /plans` with
`{"repo": "<repo>", "name": "<name>", "filePath": "docs/plans/<name>.md"}`
(for a directory plan, the overview file's path) — the hub adopts the file
as-is; `submit_plan` (markdown) is for plans that do not exist on disk yet.
Re-registering the same path is a no-op. Discoveries that change the plan
update MAIN's plan file with a local pathspec commit as they land.

## 7. Scope it with the user
Walk the draft; record every decision in the plan file as it lands, each
refinement its own local pathspec commit on main. If the worktree will need
gitignored env files, mention `copyFiles` in `.zcode/worktree.json` (never
copy secrets manually).

## 8. Report
One block, one line each: plan file (main, copyable path) · worktree path ·
branch · hub state · reminder: plan edits = local commits on main; code =
commits on `zcode/<name>` ·
`Next: /plan review docs/plans/<name>.md` ·
`/plan abandon docs/plans/<name>.md` to give up.
