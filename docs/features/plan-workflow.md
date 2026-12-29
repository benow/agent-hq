# The plan workflow commands

Agent HQ's `/plan` lifecycle and the worktree-based plan workflow are one mechanism with two
command surfaces. The **workflow commands** (colon spelling: `/plan:start`) do a phase's work —
drafting on main, the plan worktree, evidence, archiving. The **state commands** (space
spelling: `/plan start`) are the hub's state interface, installed everywhere by
[the ZCode integration](zcode-integration.md). Both spellings are one-to-one: typing either
moves the hub identically, because the prompt hook parses both and runs the same
[state machine](plan-lifecycle.md) — **except `/plan:done`**: the colon form is a workflow prompt
the hook ignores (`matched: false`, no state move). The plan stays `verified` while it is
audited, archived, merged and pushed, and the close is a facts-carrying `update_plan_status` /
`record_plan_outcome` transition entering done (or `close_archived_plan` with facts for an
already-archived inactive row).

## The mapping

Each workflow command maps to exactly one state command; the remaining state commands have no
workflow wrapper and are used directly.

| Workflow command | State command | Hub transition | What the workflow command adds |
|---|---|---|---|
| `/plan:start <name>` | `/plan start <file>` | `submitted → refining` | Drafts the plan on main, creates the namesake worktree (`zcode/<name>`), registers the plan |
| `/plan:review <file>` | `/plan review <file>` | `refining → in_review` | The adversarial plan review: gaps, inconsistencies, trip hazards, lessons; rewrites on main |
| `/plan:implement <file>` | `/plan implement <file>` | `in_review → implementing` | The worktree work contract; ends by claiming via `/plan implemented` with evidence |
| `/plan:verify <file>` | `/plan verify <file>` | `implemented → verifying` | Per-criterion adversarial verification; records `## Verification Evidence`; ends with `/plan pass` or `/plan fail` |
| `/plan:done <file>` | `/plan done <file>` | none at prompt time; the workflow closes `verified → done` with facts after landing | The completeness audit (deferrals acknowledged, never silent), archive to `docs/plans/done/`, worktree merge/remove, the one push, then a facts-carrying close (`update_plan_status` status done + facts, or `record_plan_outcome` status done + facts) |
| `/plan:abandon <file>` | `/plan abandon <file>` | any → `abandoned` | Confirmation with the user, the abandonment record, snapshot, worktree/branch removal, archive |

State-only commands: `sendback`, `block`, `unblock`, `defer`, `reactivate`, `implemented`,
`pass`, `fail`. They are orthogonal to the worktree mechanics and are used as-is in both flows
(the workflow templates name the moments that call for them).

## Report evidence at verify and done

- **Done gate.** Entering `done` requires non-empty `User impact:` and `Origin:` in the plan
  header; engineering-only work sets `User impact: No user impact — engineering only` (`Origin:`
  stays required). The `/plan:done` (and `/plan:verify`) templates tell the agent to refresh
  these header lines before closing; if the hub refuses, fix the header and re-run. The gate
  applies to the archived copy's header for `close_archived_plan` and to command / manual /
  reconcile transitions alike.
- **Native done facts.** Pass `landedSha` / `deployedSha` / `deployRunId` / `verifiedBy` /
  `verifiedAt` / `doneAt` on the transition that enters `done` (`update_plan_status`,
  `record_plan_outcome(status: "done")`; `close_archived_plan` with facts covers an
  already-archived inactive row). The colon-form `/plan:done` hook prompt does not enter done;
  the bare space-form `/plan done` carries no facts, so facts recorded afterwards with
  `record_plan_outcome` on the already-done plan are the flagged backfill exception
  (`backfill: true` on the event/digest, `factsBackfilled` on the plan). Pass `verifiedBy` /
  `verifiedAt` in the transition entering `verified` where known (`/plan:verify` and
  `/plan:pass` templates say so); the bare hook-fed `/plan pass` carries none.
- **Write-up evidence gaps.** The Status Log's `FEATURE_WRITEUP:` tokens are data at done time:
  `FEATURE_WRITEUP: skip reason=capture-unreachable` records a `writeup-capture-unreachable`
  gap; no linked write-up and no deliberate skip (`not-user-visible`, `tools-missing`) records
  `writeup-missing`. The gap rows are exposed on `read_plan`/`list_plans`/`get_overview` and in
  `get_daily_digest` items plus a top-level flattened `evidenceGaps` list. A deliberate skip, a
  linked write-up, or a `published`/`sent link=` token produces no gap. The template version
  marker is `<!-- agent-hq v5 -->` for both the state and workflow command packs.

## Rules of the unified flow

- **One identifier everywhere.** The plan name is the worktree name, the branch `zcode/<name>`,
  and the plan file `docs/plans/<name>.md`. The hub slug is derived from the same name, so the
  plan file, the slug and the worktree all address identically.
- **The plan lives on main; code lives in the worktree.** Plan files are committed locally on
  main (pathspec commits, pushed only at `/plan:done`) and never written inside the worktree.
  For this to work, the repository's `.zcode/worktree.json` must set `"autoSession": false` —
  an auto-session worktree cannot edit main's plan file.
- **The hub is the single status authority.** No `Status:` header line is written into the plan
  file — that was a second state machine. The header block carries mechanical facts
  (`Worktree:` / `Branch:` / `Started:`) and the author-written **report metadata** lines
  Agent HQ parses deterministically: `Summary:` (≤240 chars), `User impact:` (≤400),
  `Origin:` (≤240), optional `Depends on:` / `Supersedes:` / `Superseded by:` (slug or id
  lists), and `Waiting on: andy|agent|external`. The plan's **title** is its first `# ` H1
  (falling back to the plan name). No model writes these; empty means the author has not
  stated them (summary falls back to the terse description extraction; userImpact never does).
  A document parse updates only fields the document declares, so an explicit metadata write
  to a field the document does not declare is never reverted. Status is read from Agent HQ
  (web UI, MCP, or a command's response). Evidence and narrative live in the plan file
  (Status Log, Verification Evidence, Deferred), exactly as in
  [the lifecycle](plan-lifecycle.md#how-a-transition-is-recorded).
- **New plans are registered, not auto-ingested.** `/plan:start` on a brand-new plan does the
  file and worktree work; Agent HQ records the state once the plan is registered (hub UI or
  `submit_plan`), then `/plan start docs/plans/<name>.md` records the ownership. A command for
  an unregistered plan is rejected with a `hook.rejected` event, never silently dropped.
- **Worktree prompts resolve back to the repository.** Sessions run inside
  `~/.zcode/worktrees/<repo-directory-name>/<worktree>`; the hook maps that cwd back to the
  registered repository (override the tree root with `AGENTHQ_WORKTREES_ROOT`).
- **Archiving is recorded, not lossy.** `/plan:done` and `/plan:abandon` move the plan file to
  `docs/plans/done/<name>.md`; the plans watcher re-points the registration at the archived
  copy, so the plan stays addressable by slug and by `done/<name>.md`.

## One plan file format

Header block (worktree facts + `Summary:` / `User impact:` / `Origin:` / relationship lines) · `## Goal` · `## Context` · `## Decision` · `## Steps`
(checkboxes — these drive hub progress) · `## Dependencies` · `## Verification Criteria` ·
`## Documentation` · `## Status Log`, with `## Verification Evidence` appended by verification
and `## Deferred` written at done when gaps were acknowledged. See
[the lifecycle page](plan-lifecycle.md#anatomy-of-a-plan) for what each section means to the hub.

## Master location and sync

The workflow pack is **mastered in this repository** at
`src/AgentHQ.Commands.ZCode/WorkflowCommands/`. Target repositories — including the ones the
flow originated in — sync from here:

```
dotnet run --project src/AgentHQ.Api -- sync-workflow --repo <target-repo>
```

The verb writes `<target-repo>/.zcode/commands/plan/<verb>.md` (project scope, which is what
makes the colon spelling). Overwrite rules mirror [the installer](zcode-integration.md): a file
carrying the `<!-- agent-hq v<N> -->` marker is upgraded; a file without the marker is treated
as user-authored and left alone (exit code 2, a visible partial install); `--force` overwrites
regardless — the documented one-time cutover for repositories whose pack predates the marker.
Re-running is a no-op.

## See also

- [Plan lifecycle](plan-lifecycle.md) — the states, transitions and separation of duties
- [ZCode integration](zcode-integration.md) — the installer, the state command pack, the hook
