# AgentHQ.Commands.ZCode — feature knowledge

The `/plan` command packs (`Commands/*.md` 14 user-scope prompts, `WorkflowCommands/*.md` 6
project-scope workflow commands), the installer (`Installer.cs`, `Runner.cs`) that puts the prompt
pack into a ZCode installation, and `WorkflowSync.cs` that syncs the generic workflow pack into a
repository.

Behaviour is documented in [docs/features/zcode-integration.md](../../docs/features/zcode-integration.md)
and the command contract in [docs/features/plan-workflow.md](../../docs/features/plan-workflow.md).
This file records the format and ownership constraints.

## Receipt-led contract (v6)

Every template is **receipt-led**. It carries the shared receipt preamble (in this exact wording,
see any template): run `scripts/nastv-plan-state.sh next <plan>` first; `NEXT GATE` is
authoritative; follow its `WORK:` / `RECORD:` / `WAIT:` / `ALT:` / `ADMIN:` lines; do not do work
ahead of the gate or record a stage the gate did not name; work first, then record with the printed
`RECORD:` and real evidence; a missed receipt is recorded late and receipts are idempotent — never
hand-write `.state/<Plan-Id>.jsonl` or fabricate evidence; resolve `WAIT:` with the printed
`unblocked`/`reactivated` and never stage work or use an override while a wait is open; never write
a `Status:` line (the engine sets the mechanical field only when archiving); the receipt ledger on
main is the authority and Agent HQ remains the board until the Phase 3 projection; any hub section
is transitional and labelled "Legacy board refresh (Phase 2)"; typing the prompt records nothing.
Every template also carries the explicit fallback: when the repository has no
`scripts/nastv-plan-state.sh`, follow that repository's AGENTS.md and plan command docs and its
documented board path; never write hub state directly.

Ownership split (do not recreate the old split):

- `start` owns `started`; `review` owns `reviewed`; `implement` owns `implementation-started`
  (optional) and `implemented` — `/plan implemented` is a record/recovery **alias**, not a separate
  stage; `verify` owns `verification-started`, `verify-failed` and `verified` — `/plan pass` and
  `/plan fail` are record aliases; `sendback` has **no receipt**; `done` owns the done chain
  (`landed` auto-recorded by the land actor, `deployed`, `archived`); `abandon` owns `abandoned`;
  `block`/`unblock`/`defer`/`reactivate` own typed waits and resolvers.
- **Never present a hub MCP write (`update_plan_status`, `record_plan_outcome`,
  `set_plan_metadata`, `close_archived_plan`, `triage_plan`, `bulk_triage_plans`, `verifiedBy`/
  `verifiedAt` facts) as the transition or evidence.** The receipt is the transition; the legacy
  board refresh is optional, labelled, and subordinate.
- Preserve the write-up send/skip gate content rules (`FEATURE_WRITEUP: sent link=` /
  `sent skip reason=`, the intermediate `FEATURE_WRITEUP: skip reason=<reason>`, named skips,
  capture surface, no hub token, coordinator caveat) in `verify`, `pass`, and `done`. Keep the
  `done` metadata (`Summary:`, `User impact:`, `Origin:`), the land actor/exit-21/`--base`
  recovery, `content-identity-changed` re-verify, the derived deploy-fact rule (below), the
  normal `landed → deployed → archived` order with the quiet archive path open (after the write-up
  gate while `deployed` is unmet), store-close (NOT automated — `## Finishes` items stay pending
  until a session runs `scripts/nastv-store-close.sh done-gate --plan <name>`), `record archived`,
  cleanup on both paths before stopping (worktree/branch removed after land+archive, never gated
  on done), and the abandon `--reason --cleanup` engine-archive contract.
- The receipt-driven `verify` prompts carry the report-evidence link: the `feature_writeup_record`
  instruction passes this plan's `planId` and a short `howToView` operator line (how to see the
  delivered behavior), so the write-up links to the plan's Evidence tab and daily digest. The
  NASTV repo pack (v4, authoritative) carries the same instruction, and both surfaces keep the
  same sent/skip tokens.
- **Deploy facts are derived, not agent-asserted.** Green/undeployable-by-design/red/partial are
  written by the deploy workflow actor and no-run by the land no-run actor into
  `docs/plans/.state/_deploy-facts.jsonl`; the `deployed` gate reads that derived fact. Manual
  `record deployed` is a **green fallback only** with a real `--run` and live `--probe`; never pass
  `--result undeployable-by-design` or `--result no-run` manually (the engine refuses both). A
  red/partial fact is a visible wait/incident, never faked.

## Command template format

- One file per command, named `<subcommand>.md` — the filename is what ZCode turns into
  `/plan <subcommand>`.
- **The first line must be the version marker** `<!-- agent-hq v<N> -->`. The installer uses it to
  decide what it may overwrite: a file whose first line lacks the marker is treated as user-edited
  and left alone. Do not put anything above it, and do not remove it.
- Body: a `---` front-matter block with `description:`, then the prompt text. `$ARGUMENTS` receives
  whatever the user typed after the command. For `Commands/*.md` (user scope) do **not** add
  `name: plan:<verb>` — the file name is the subcommand and a colon name would create duplicates;
  the `WorkflowCommands/*.md` pack carries `name: plan:<verb>` because it is project scope.
- The reason request must match `PlanCommand.TakesReason` (legacy hub path: `sendback`, `fail`,
  `block`, `defer`, `abandon`). In the receipt contract, reasons are the typed wait/abandon flags
  documented in the prompt and in `docs/app/plan-stage-commands.md` (NASTV repo).
- Wording is behaviour here: the templates are where the receipt contract, evidence requirements,
  write-up send gate, separation of duties and no-self-verification rules actually get enforced.
  Do not reintroduce "typing already recorded", "hub is the single status authority", "Status lives
  in Agent HQ", local-only main commits, a false `deployed` receipt or a done claim before the
  deploy fact, the old "`next` names `deployed` and reports whether the ledger already has the
  fact" wording, the watcher-records-archive claim, `/plan implemented` as a separate transition,
  or hook instructions. The quiet archive path is legitimate: `record archived` while `next` names
  `deployed` is the single authorized exception to the "record only the printed RECORD" rule; the
  plan shows `archived-incomplete (not done)` until the later deploy fact derives `done`, and
  `next`/receipt state is authoritative over the archived file header. Worktree/branch cleanup
  runs on both paths after land+archive before the session stops; only the legacy HQ close waits
  for done (half-hour build-health auto-repair or a resumed session once the deploy fact
  settles). Store-close is NOT automated: `## Finishes` items stay pending until a session runs
  `scripts/nastv-store-close.sh done-gate --plan <name>`; never claim zero leftovers while a
  `## Finishes` item is still open.

## The workflow pack (WorkflowCommands/)

The six `/plan:*` workflow commands (project scope, `name: plan:<verb>` frontmatter) are mastered
here in `WorkflowCommands/` and are generic receipt-aware guidance (not the full NASTV contract).
They mirror the repo workflow at the receipt level: `next` first, work, printed `RECORD:`; they
remove the old prompt-time hook claims and local-only main commit rules. Target repositories sync
them with `AgentHQ.Api sync-workflow --repo <dir>` (`WorkflowSync.cs`). Same format constraints as
the state pack: version marker first line, `$ARGUMENTS`, exit `2` for a visible partial install,
`--force` overwrites an unmarked generic file.

**Repository-specific fork packs are authoritative and never overwritten.** A repo-specific pack
marks its files on line one with `<!-- agent-hq-fork <repo> v<N> -->` (NASTV:
`<!-- agent-hq-fork nastv v4 -->`). If any destination `.md` carries a fork marker,
`WorkflowSync.Run` refuses the whole sync with exit `1`, writes nothing, and not even `--force`
bypasses it. Never sync the generic Agent HQ templates over the NASTV pack. Do not treat the fork
marker as a managed `<!-- agent-hq vN -->` marker; the fork guard is the structural protection.

## Versioning a change

Bump `Installer.CommandVersion` **and** the markers in all 20 templates together (currently `6`).
Files that are left alone because the user edited them (or because they are a fork pack) are
reported as warnings and the run exits `2` (installer/sync partial), or `1` for the fork refusal.

## Report evidence in the templates (v6)

- Every `Commands/*.md` and `WorkflowCommands/*.md` marker is `<!-- agent-hq v6 -->`;
  `Installer.CommandVersion` and `WorkflowSync.CommandVersion` are `"6"`.
- `done` templates require the write-up send/skip token; the header must carry non-empty `Summary:`,
  `User impact:` and `Origin:` (engineering-only uses `No user impact — engineering only`).
- Verify evidence is the receipt flags (`--criterion`, `--mutation`, `--verifier`, `--verdict pass`,
  `--writeup "sent: <link>"|"skip: <reason>"`, `--sod`, `--implemented-by`, optional `--repair`);
  `verify-failed` uses `--failed` repeatable, not `--criterion`.
- Done evidence is the receipt chain: land auto-records `landed` (exit 21 prints the strict
  `record-landed ... --base ...` recovery + land re-run; `content-identity-changed` re-verifies;
  `no-receipts` is unbaselined; manual `record landed --classification` only for actor-less/legacy
  land), the derived deploy fact from the committed `docs/plans/.state/_deploy-facts.jsonl` ledger
  (green/undeployable-by-design/red/partial from the deploy workflow actor; no-run from the land
  no-run actor; manual `record deployed` is a green fallback only with `--result green`, real
  `--run` and live `--probe`; never pass a manual `--result` for derived no-run or
  undeployable-by-design; a red/partial fact is an incident, never faked), store-close, and
  `record archived` (engine moves the plan; no manual `git mv`, never a pre-written `Status:`).
  The normal order stays `landed → deployed → archived`; the quiet archive path is open — a
  session stopping after land before the deploy fact settles may `record archived` after the
  write-up gate while `deployed` is unmet (the single authorized exception to the printed-RECORD
  rule). `next` then shows `archived-incomplete (not done)` with `NEXT GATE: deployed` and is
  authoritative over the archived file header; a later green/undeployable-by-design fact derives
  `done` with no session. The session removes the worktree and branch after land+archive before
  stopping on both paths; only the legacy HQ close waits for done (half-hour build-health
  auto-repair or a resumed session once the deploy fact settles). Store-close is NOT automated:
  `## Finishes` items stay pending until a session runs
  `scripts/nastv-store-close.sh done-gate --plan <name>`; never claim zero leftovers while a
  `## Finishes` item is still open. Never fake `deployed` or claim done before the fact; a
  red/partial fact is a visible wait/incident.
- Legacy hub MCP calls are never the transition or evidence; where a repo's plan workflow includes
  a labelled legacy board refresh, the prompt points to it after the receipt.

## The installer

1. Removes Agent HQ's managed `hooks.UserPromptSubmit` entry from `~/.zcode/settings.json` **before**
   copying the command pack, matching a command whose URL targets `/hooks/zcode/prompts` as a whole
   path segment (so an unrelated similar URL is preserved). It never adds a hook, never creates
   `settings.json` just to hold one, and writes the file only when an entry was removed. Unrelated
   keys, hooks, and user hook entries are preserved. The `/hooks/zcode/prompts` endpoint and
   `HookFeedService` stay dormant until Phase 3 removes them.
2. Copies `Commands/*.md` from `AppContext.BaseDirectory/Commands` to `~/.zcode/commands/plan/`
   (user scope, so the commands exist in every project). Writes only when the destination is absent,
   carries a marker, or is a legacy-name file whose body is unchanged.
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

- `InstallerTests`: command pack installed with v6 markers; no hook added and no `settings.json`
  created when absent; an existing managed hook entry removed while unrelated keys/hooks/user hook
  entries survive (including a merely similar URL); unrelated settings are not rewritten; second
  run is a no-op; edited templates preserved; legacy marker upgrade.
- `WorkflowSyncTests`: generic install/upgrade/idempotence; fork-marked packs refused with exit 1
  and no writes, even with `--force` (the sync-guard mutation check: remove the guard and the
  force-refusal test fails because the generic pack overwrites the fork).
- `PlanPromptContractTests`: pins the 20 templates' marker/frontmatter/$ARGUMENTS conventions,
  shared receipt preamble + fallback, per-stage flags/evidence, `next`-before-receipt ordering, and
  forbidden stale hub-authority/hook/watcher/typing claims.
Any new install, sync, or prompt-contract behaviour needs a case there.
