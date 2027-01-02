# The ZCode integration

The ZCode integration installs the `/plan` prompt pack into `~/.zcode/commands/plan/`, appends the
Agent HQ section to a repository's `AGENTS.md`, and removes the legacy prompt-feed hook entry from
`~/.zcode/settings.json`.

The installed prompts are **receipt-led**: they tell the agent to run the repository's receipt
engine (`scripts/nastv-plan-state.sh next <plan>`), do the work, and record the printed receipt.
Typing a `/plan` prompt records nothing. Agent HQ's legacy `UserPromptSubmit` hook feed was
**disabled in Phase 2b**, before the receipt-led prompt cutover, because it pre-wrote hub state at
prompt-submit time (for example `/plan pass` could set the hub `verified` with no receipt or
write-up). The `/hooks/zcode/prompts` endpoint and `HookFeedService` stay dormant until Phase 3
removes them.

Everything here is optional. Without the pack, Agent HQ still tracks plans and sessions, and the
UI, REST and MCP still work — you just lose the installed `/plan` prompts.

## Two halves

| Half | Where it lives | What it does |
|---|---|---|
| **Commands** | `~/.zcode/commands/plan/<name>.md` | Receipt-led prompt templates the agent expands: run `next`, do the phase's work, record the printed receipt |
| **Legacy hook feed** | `~/.zcode/settings.json` → `hooks.UserPromptSubmit` | **Disabled in Phase 2b.** Removed on install; the endpoint code remains dormant until Phase 3 |

The installer copies the templates and removes any managed Agent HQ hook entry. It never adds a
hook.

## Installing

```bash
./scripts/install-zcode-integration.sh --repo /path/to/project
```

Options:

| Option | Default | Meaning |
|---|---|---|
| `--repo DIR` | current directory | Repository whose `AGENTS.md` gets the Agent HQ section |
| `--home DIR` | `$HOME` | Where the commands and settings are written (used by the tests) |
| `--port N` | `AGENTHQ_PORT` or `5317` | Accepted for compatibility; the installer no longer writes a hook, so it has no effect |

The same installer is built into the binary as `AgentHQ.Api install-zcode`, so an installed
release can install it without a source checkout:

```bash
~/.local/share/agent-hq/current/AgentHQ.Api install-zcode --repo /path/to/project
```

Do not run `install-zcode --repo` against a repository whose `AGENTS.md` lacks the
`<!-- agent-hq -->` marker unless you want the section appended (for example, never against the
NASTV shared checkout).

### What it changes

1. **`~/.zcode/commands/plan/*.md`** — one file per command (14). A file Agent HQ installed carries
   a version marker on its first line (`<!-- agent-hq v6 -->`). On re-run, files bearing a marker
   are refreshed; a template you edited (no marker) is left alone with a warning (exit code `2`).
   Files installed under the product's previous name (`dev-bridge`) are recognised by their older
   marker and upgraded unless you edited them. The installed files keep the marker first line,
   `description:` frontmatter and `$ARGUMENTS`; they do **not** gain `name: plan:<verb>` (that would
   collide with the project-scope workflow commands).
2. **`~/.zcode/settings.json`** — **removes** an existing managed `hooks.UserPromptSubmit` entry
   whose command targets `/hooks/zcode/prompts`. Unrelated keys and hooks are preserved; the file is
   rewritten only when an entry was actually removed, and it is not created or rewritten when no
   managed entry exists. The installer never adds the hook, so re-running it cannot undo the
   disable.
3. **`<repo>/AGENTS.md`** — appends a short section pointing at `docs/plans/` and
   `docs/plans/lessons.md`, guarded by a `<!-- agent-hq -->` marker so it is added once.

The installer prints how many command files it copied, that the legacy hook feed is disabled, and
any warnings it raised.

## Why the hook was disabled

ZCode's agent environment does not expose the session id to the agent, but a hook receives it as
`${CLAUDE_SESSION_ID}`. That made prompt-time attribution possible, but the hook feed applied
`/plan <verb>` and `/plan:<verb>` through the hub state machine **before the agent acted** — a live
second writer that could contradict the receipt ledger and bypass the write-up and evidence gates.
The recorded Phase 2b decision is: disable the installed hook feed before installing receipt-led
prompts, keep the endpoint/`HookFeedService` code dormant, and remove that code (plus this
installer's hook-removal path) in Phase 3.

## What happens to a `/plan` prompt

1. The command expands its prompt. Typing it records nothing — no hook writes.
2. The prompt tells the agent to run `scripts/nastv-plan-state.sh next <plan>` first. `NEXT GATE`
   is authoritative; `WORK:` / `RECORD:` / `WAIT:` / `ALT:` / `ADMIN:` say what to do.
3. The agent does the work, then records the printed `RECORD:` with real evidence. Receipts are
   idempotent and live in `docs/plans/.state/<Plan-Id>.jsonl` on main; a missed receipt is
   recorded late from the printed command.
4. Where a repository has no `scripts/nastv-plan-state.sh`, the prompt's fallback says to follow
   that repository's AGENTS.md and plan command docs and its documented board path; never write hub
   state directly.
5. Where the repository's plan workflow includes a labelled **"Legacy board refresh (Phase 2)"**
   section, the agent may perform that board bookkeeping after the receipt. It is never the
   transition and never evidence.

The legacy hub state machine described in [the plan lifecycle](plan-lifecycle.md) remains the
Agent HQ board path for repositories without the receipt engine and for legacy rows until the
Phase 3 projection.

### Legacy hook feed (dormant, Phase 3 removal)

For reference while the code remains: `POST /hooks/zcode/prompts` accepted
`{session_id, prompt, cwd}` from the `UserPromptSubmit` hook, resolved the repository from `cwd`,
parsed `/plan <command> <file>` or `/plan:<command> <file>` (the colon `/plan:done` was ignored),
and applied the command through the hub state machine. Non-`/plan` prompts were acknowledged and
ignored; illegal/unresolvable commands recorded `hook.rejected`. With the installed entry removed
and the installer no longer adding it, there is no caller in the normal path.

## Diagnosing "I ran /plan and nothing happened"

Work through these in order:

| Check | How |
|---|---|
| Is the command installed? | `ls ~/.zcode/commands/plan/` — 14 files, first line `<!-- agent-hq v6 -->` |
| Did you run `next` first? | `scripts/nastv-plan-state.sh next <plan>` in the repository (requires the plan to be on main; a brand-new plan must be landed first) |
| Did the work actually happen? | `next` names `NEXT GATE`; follow its `WORK:` / `WAIT:` / `RECORD:` — a receipt records work, it does not produce it |
| Was the receipt recorded? | `next` shows the derived stage; the ledger is `docs/plans/.state/<Plan-Id>.jsonl` on main (never hand-write it) |
| Is the board lagging? | Agent HQ remains the legacy board until Phase 3; a labelled legacy board refresh is bookkeeping, never the transition |
| Does the repo have the receipt engine? | If `scripts/nastv-plan-state.sh` is absent, follow the repository's AGENTS.md and plan command docs and its documented board path |
| Is an old hook entry still present? | `grep -n /hooks/zcode/prompts ~/.zcode/settings.json` — re-run the installer to remove it; the installer never re-adds it |

## Updating the commands

Command templates ship in `src/AgentHQ.Commands.ZCode/Commands/` (14) and carry a version marker.
When they change, bump `Installer.CommandVersion` and the marker together, then re-run the
installer — untouched templates are refreshed, edited ones are reported and kept.

The [workflow pack](plan-workflow.md) (`/plan:*` — project scope, mastered in
`src/AgentHQ.Commands.ZCode/WorkflowCommands/`) is synced per repository, not installed globally:

```bash
AgentHQ.Api sync-workflow --repo /path/to/project   # add --force for a pre-marker generic pack
```

Marker rules for the generic pack: a marked file is upgraded, an unmarked file is preserved and
reported (exit 2), and `--force` overwrites an unmarked generic file. **A repository-specific fork
pack is refused entirely**: if any destination file carries the fork marker
`<!-- agent-hq-fork <repo> v<N> -->` (the NASTV receipt-led pack does), `sync-workflow` exits 1 and
writes nothing, even with `--force`. Never sync the generic templates over a fork-marked pack.

## Undoing the installation

```bash
rm -rf ~/.zcode/commands/plan
# if an old managed entry is still present, remove the UserPromptSubmit entry whose command
# contains /hooks/zcode/prompts from ~/.zcode/settings.json (or re-run the installer)
```

The `AGENTS.md` section can stay — it is harmless without the rest, and points agents at plans that
may still be useful. Remove it by deleting the block under the `<!-- agent-hq -->` marker.

## See also

- [Plan workflow](plan-workflow.md) — the colon workflow commands and the receipt contract
- [Plan lifecycle](plan-lifecycle.md) — legacy hub states, transitions and separation of duties
- [Events](events.md) — `hook.rejected`, `plan.status_changed`, `plan.session_linked`
- [Installation](../installation.md) — where this step sits in a fresh setup
