# AgentHQ.Commands.ZCode — feature knowledge

The `/plan` command pack (`Commands/*.md`) and the installer (`Installer.cs`, `Runner.cs`) that puts
it, and the hook, into a ZCode installation.

Behaviour is documented in [docs/features/zcode-integration.md](../../docs/features/zcode-integration.md)
and the command meanings in [docs/features/plan-lifecycle.md](../../docs/features/plan-lifecycle.md#the-plan-command-reference).
This file records the format constraints.

## Command templates

- One file per command, named `<subcommand>.md` — the filename is what ZCode turns into
  `/plan <subcommand>`. An orphan file (a template with no state-machine entry) installs fine and
  then always fails at ingest; a missing file means the command does not exist.
- **The first line must be the version marker** `<!-- agent-hq v<N> -->`. The installer uses it to
  decide what it may overwrite: a file whose first line lacks the marker is treated as user-edited
  and left alone. Do not put anything above it, and do not remove it.
- Body: a `---` front-matter block with `description:`, then the prompt text. `$ARGUMENTS` receives
  whatever the user typed after the command, which is how `<file>` (and the optional `<reason>`)
  reaches Agent HQ — the hook posts the *expanded* prompt, and `PlanCommand.TryParse` reads the
  first whitespace token as the file.
- **The reason request must match `PlanCommand.TakesReason`** (`sendback`, `fail`, `block`,
  `defer`, `abandon`). A template that asks for a reason under another command loses it silently.
- **A template must not claim a transition it cannot cause.** `/plan verify` only enters
  verification; `/plan pass` and `/plan fail` close it. `/plan implement` must explicitly tell the
  agent to run `/plan implemented` afterwards. This split is what keeps the claims auditable.
- Wording is behaviour here: the templates are where the evidence requirements (commits, test
  results, lessons consulted, no self-verification) actually get enforced.

## The workflow pack (WorkflowCommands/)

The `/plan:*` workflow commands (six files, `name: plan:<verb>` frontmatter — the colon
spelling comes from the project-scope `plan/` subdirectory) are mastered here in
`WorkflowCommands/` and synced into target repositories with
`AgentHQ.Api sync-workflow --repo <dir>` (`WorkflowSync.cs`). Same format constraints as the
state pack: version marker first line, `$ARGUMENTS` after the command, exit `2` for a visible
partial install. `--force` overwrites unmarked files — that is the documented cutover for a
repository whose pack predates the marker (nastv's original `plan:abort` pack was cut over this
way; `abort` became `abandon`).

Workflow templates additionally must:

- **Never write a `Status:` line into the plan file.** The hub is the single status authority;
  the header block carries `Worktree:` / `Branch:` / `Started:` only.
- **End with the state command that records the phase** (space form), and say which transition
  typing the colon command already recorded at prompt time — both spellings parse to the same
  transition (`PlanCommand` accepts `/plan:<verb>` and `/plan <verb>`), **except `/plan:done`**:
  the colon form is a workflow prompt the hook ignores (`matched:false`, applies
  `PlanCommand.Colon`), so HQ stays `verified` until the workflow closes done with a
  facts-carrying call (`update_plan_status`/`record_plan_outcome` status `done` + facts), after
  archive/merge/push. The space-form `/plan done` remains the explicit no-facts state command
  (a later outcome is the flagged backfill).
- **Register before state moves**: a brand-new plan must be registered (hub UI or
  `submit_plan`) before `/plan start` can record it; the hook rejects unregistered plans
  visibly (`hook.rejected`).

## Versioning a change

Bump `Installer.CommandVersion` **and** the markers in the changed templates together. Files that
still have to be left alone because the user edited them are reported as warnings and the installer
exits `2` (not an error — a deliberate, visible partial install).

## Report evidence in the templates (v5)

- Every `Commands/*.md` and `WorkflowCommands/*.md` marker is `<!-- agent-hq v5 -->`;
  `Installer.CommandVersion` and `WorkflowSync.CommandVersion` are `"5"`. Tests assert every
  marker starts with the configured version, so bump all files together.
- `done.md` and `WorkflowCommands/done.md` require non-empty `User impact:` and `Origin:` in the
  header before close (engineering-only uses `No user impact — engineering only`); the hub
  refuses otherwise and the template says to fix the header and retry. `WorkflowCommands/done.md`
  says `/plan:done` does not move the hub (step 7.1 closes verified→done with facts);
  `Commands/done.md` documents the space form as the explicit no-facts fallback.
- Native done facts (`landedSha`/`deployedSha`/`deployRunId`/`verifiedBy`/`verifiedAt`/`doneAt`)
  are passed on the transition that enters `done` (`update_plan_status`,
  `record_plan_outcome(status: "done")`, `close_archived_plan`). A later
  `record_plan_outcome` on an already-done plan is the flagged backfill exception.
- `verify.md`/`pass.md` pass `verifiedBy`/`verifiedAt` in the transition entering `verified`
  where known; the bare hook-fed `/plan pass` carries none. Write-up tokens stay as documented
  (`FEATURE_WRITEUP: published id=… link=…` / `sent link=…` / `skip reason=…`); the hub records
  `capture-unreachable` and missing write-ups as evidence gaps at done time.

## The installer

1. Copies `Commands/*.md` from `AppContext.BaseDirectory/Commands` to `~/.zcode/commands/plan/`
   (user scope, so the commands exist in every project). Writes only when the destination is absent,
   carries a marker, or is a legacy-name file whose body is unchanged.
2. Merges the hook into `~/.zcode/settings.json` under `hooks.UserPromptSubmit`. The entry is
   identified by its exact command string; re-running is a no-op. Unrelated keys and hooks are
   preserved — the merge must never rewrite the whole file from a partial parse. `|| true` at the
   end of the command guarantees a stopped Agent HQ never blocks prompting.
3. Appends the `<!-- agent-hq -->` section to the repository's `AGENTS.md`, once.

**That snippet is shipped in two places** — `Installer.cs` and this repository's root `AGENTS.md`
(added by running the installer on itself). If you change one, change the other, or the next
install on this repo will produce a second, different section. The test asserts marker-guarded
idempotency, not content parity.

## Legacy name

`dev-bridge` is the previous product name. The installer deliberately recognises the older marker
(`<!-- dev-bridge v<N> -->`): an unchanged legacy file is upgraded, an edited one is left alone.
This is the one place besides the deploy script where the old name is allowed to appear.

## Testing

`InstallerTests` runs the installer against a fake `HOME` twice: the second run must change nothing,
`settings.json` must keep unrelated keys, and edited templates must be preserved. Any new install
behaviour needs a case there.
