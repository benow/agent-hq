# The plan workflow commands

The `/plan` lifecycle has two receipt-led command surfaces. The **workflow commands** (colon
spelling: `/plan:start`, project scope) do a phase's full work — drafting/adopting on main, the
plan workspace, evidence, archiving. The **state prompts** (space spelling: `/plan start`,
installed user scope by [the ZCode integration](zcode-integration.md)) carry the same receipt
contract. Both surfaces tell the agent to run `scripts/nastv-plan-state.sh next <plan>` first and
record the printed receipt where the repository has the receipt engine; typing either spelling
records nothing (the legacy prompt hook feed is disabled in Phase 2b).

In a repository without `scripts/nastv-plan-state.sh`, the prompts' fallback applies: follow that
repository's AGENTS.md and plan command docs and its documented board path; never write hub state
directly.

## The mapping

| Workflow command | State prompt | Receipts | What the workflow command adds |
|---|---|---|---|
| `/plan:start <name>` | `/plan start <file>` | `started` | Drafts/adopts the plan on main through the docs lane, creates the namesake workspace on `zcode/<name>`, pushes the branch, records `started` after the facts exist |
| `/plan:review <file>` | `/plan review <file>` | `reviewed` | The adversarial plan review: gaps, inconsistencies, trip hazards, lessons; rewrites on main; records `reviewed --reviewer --note --verdict approved` (binds the reviewed contract) |
| `/plan:implement <file>` | `/plan implement <file>` | `implementation-started` (optional), `implemented` | The worktree work contract; ends at handoff with the pushed head, clean tree, tests, and implementer recorded via `record implemented` (no separate `/plan implemented` step) |
| `/plan:verify <file>` | `/plan verify <file>` | `verification-started`, `verify-failed`, `verified` | Per-criterion adversarial verification with in-pass repair of evident defects, criterion→test map, mutation check, write-up send/skip gate, `--sod`/`--implemented-by`/`--repair` evidence |
| `/plan:done <file>` | `/plan done <file>` | `landed` (auto by the land actor), `deployed`, `archived` | The completeness audit (deferrals acknowledged, never silent), the write-up send gate, land (`nastv-land.sh` auto-records `landed`), deploy/probe, `record deployed`, store-close, `record archived` (engine moves the plan), legacy HQ close, cleanup |
| `/plan:abandon <file>` | `/plan abandon <file>` | `abandoned` | Confirmation, the abandonment record, real worktree/branch cleanup, `record abandoned --reason --cleanup`; the engine archives the plan and lands the receipt |

Record-only aliases and no-receipt prompts:

- `/plan sendback` has **no receipt stage**: refine on main through the docs lane and re-review;
  do not record `reviewed`, and the next `reviewed` receipt moves the plan.
- `/plan implemented` is a record/recovery alias for the `implemented` gate owned by
  `/plan implement`; `/plan pass` and `/plan fail` are record aliases for `verified` and
  `verify-failed` owned by `/plan verify`.
- `/plan block`, `/plan unblock`, `/plan defer`, `/plan reactivate` carry typed waits
  (`blocked`/`unblocked`, `deferred`/`reactivated`) with required owners, links, expiries and
  recheck dates; while `WAIT:` is printed, do no stage work and use no override.

## Receipt evidence at verify and done

- **Verify evidence.** `record verification-started <plan> --verifier "<verifier>"` binds the
  implemented head and opens the repair window. A failure not repaired in pass is
  `record verify-failed <plan> --failed "<failing criterion/test>" --verifier "<verifier>"`
  (`--failed` repeatable, **not** `--criterion`; optional `--note`). Passing records
  `record verified <plan>` with repeatable `--criterion "<criterion → test>"`, `--mutation`,
  `--verifier`, `--verdict pass`, `--writeup "sent: <link>"` or `"skip: <reason>"`, `--sod
  "different-actor"` or `"same-actor"`, `--implemented-by`, plus `--repair` when the head was
  repaired. Bare `--repair`, missing write-up evidence, failing test text, a missing
  criterion→test map or mutation check, and a dishonest `--sod`/`--implemented-by` are refused. The
  write-up send gate (`FEATURE_WRITEUP: sent link=` / `sent skip reason=`) is a precondition of
  `verified`; the named skips are `not-user-visible`, `tools-missing` (only for a feature verified
  before the write-up tools existed) and `capture-unreachable` (after one logged retry). The
  `feature_writeup_record` instruction passes the plan's `planId` and a short `howToView` operator
  line, linking the write-up to the plan's Evidence tab and the daily report/digest.
  The log records `FEATURE_WRITEUP: skip reason=<reason>` before the `sent skip reason=` token.
- **Write-up gaps are legacy-board data.** On the legacy Agent HQ board, the Status Log's
  `FEATURE_WRITEUP:` tokens are still read at done time and exposed as `evidenceGaps`
  (`writeup-capture-unreachable` / `writeup-missing`). The receipt-led path keeps the same token
  rules as the gate; the tokens are evidence, never a substitute for the receipt.
- **Done evidence.** The plan header must carry non-empty `Summary:`, `User impact:` and `Origin:`
  (`User impact: No user impact — engineering only` for engineering-only work). The land actor
  automatically records `landed`; an exit-21/`plan-receipt=FAILED` result prints the strict
  `record-landed ... --base ...` recovery and the land re-run, while `content-identity-changed`
  requires re-verification and `no-receipts` is an unbaselined plan. **Deploy facts are derived,
  not agent-asserted:** green/undeployable-by-design/red/partial are written by the deploy workflow
  actor and no-run by the land no-run actor into `docs/plans/.state/_deploy-facts.jsonl`; the
  `deployed` gate reads that derived fact (never pass `--result undeployable-by-design` or
  `--result no-run` manually). Manual `record deployed` is a green fallback only, with a real
  `--run` and live `--probe`; a red/partial fact is a visible wait/incident, never faked.
  `record archived` is the archive actor (the engine moves the plan and sets the mechanical
  `Status:`; no manual `git mv`, no watcher substitute). The normal order stays `landed → deployed
  → archived`; the quiet archive path is open — a session stopping after land before the deploy
  fact settles may `record archived` after the write-up gate while `deployed` is unmet. `next`
  then shows `archived-incomplete (not done)` (archived awaiting deploy), and `next`/receipt state
  is authoritative — the archived file header does not make it done; a later
  green/undeployable-by-design fact derives `done` with no session. On the quiet path the session
  removes the worktree and branch after land+archive before stopping (never wait for done). The
  legacy HQ close is then performed by the half-hour build-health auto-repair (or a resumed
  session) once the deploy fact has settled. `## Finishes` store-close is NOT automated:
  findings/problems/features stay pending until a session runs
  `scripts/nastv-store-close.sh done-gate --plan <name>`, and no one may claim zero leftovers
  while a `## Finishes` item is still open. Never fake `deployed` or claim done before the
  fact; a red/partial fact is a visible wait/incident. On the legacy Agent HQ
  board, the done
  gate still needs `User impact:`/`Origin:`, and facts recorded after a done transition are the
  flagged backfill exception — but that hub transition is never the receipt.
- The template version marker is `<!-- agent-hq v6 -->` for both the state and workflow packs.

## Rules of the unified flow

- **One identifier everywhere.** The plan name is the worktree name, the branch `zcode/<name>`,
  and the plan file `docs/plans/<name>.md` (single-file; multi-file/directory shapes follow the
  repository's documented plan shape). Commands accept a plan path or name interchangeably.
- **The plan lives on main; code lives in the worktree.** Plan edits land on main through the
  repository's docs lane (NASTV: docs-mode workspace + `nastv-land.sh`) — never local-only commits
  on a shared checkout and never inside the worktree. Code commits live on `zcode/<name>`.
- **The receipt ledger is the authority; Agent HQ remains the board until the Phase 3 projection.**
  Never write a `Status:` line into the plan file — the engine sets the mechanical field only when
  it archives the plan. The header block carries mechanical facts (`Worktree:` / `Branch:` /
  `Started:`) and the report metadata `Summary:`, `User impact:`, `Origin:`, optional relationship
  lines, and `Waiting on:`. Any hub section is transitional and labelled **"Legacy board refresh
  (Phase 2)"**; it is never the transition or evidence, and a hub error never undoes a receipt.
- **New plans are written first, then recorded.** `/plan:start` lands the plan doc on main and
  creates/pushes the workspace branch; only then does `next` resolve the plan and `record started`
  run. A `next` lookup failure before a brand-new plan is landed is expected, not a gate failure.
  Legacy/unbaselined plans follow a printed `record baseline` action when `next` offers one.
- **Waits block stage progress.** Create waits through `next`/`record blocked` or `record deferred`
  with typed links, owner, expiry/recheck dates; resolve the linked record and run the printed
  `unblocked`/`reactivated`. Nothing stages work or overrides its way past an open wait.
- **Archiving is recorded, not lossy.** `record archived` and `record abandoned` move the plan to
  `docs/plans/done/<Plan-Id>.md` through the engine and land the receipt. On the legacy board the
  plans watcher re-points the registration at the archived copy.

## Master location and sync

The generic workflow pack is **mastered in this repository** at
`src/AgentHQ.Commands.ZCode/WorkflowCommands/` (6 files, v6). It is receipt-aware generic guidance,
not the full NASTV contract. Sync it into a repository that wants the generic colon commands:

```
dotnet run --project src/AgentHQ.Api -- sync-workflow --repo <target-repo>
```

The verb writes `<target-repo>/.zcode/commands/plan/<verb>.md` (project scope, which is what makes
the colon spelling). Overwrite rules: a file carrying the `<!-- agent-hq v<N> -->` marker is
upgraded; a file without the marker is treated as user-authored and left alone (exit code 2, a
visible partial install); `--force` overwrites an unmarked generic file (not a fork pack).
Re-running is a no-op.

**A repository-specific fork pack is authoritative and never overwritten.** Mark its files with
the fork marker on line one, `<!-- agent-hq-fork <repo> v<N> -->` (the NASTV repo pack is
`<!-- agent-hq-fork nastv v4 -->`). If any destination `.md` carries a fork marker, `sync-workflow`
refuses the whole sync (exit 1), writes nothing, and **not even `--force` bypasses it**. Never sync
the generic Agent HQ templates over the NASTV receipt-led pack; the NASTV repo pack is the
authoritative contract there and has its own repo-specific work (docs lane, `nastv-land.sh`,
guides, store-close, single-file plans).

## See also

- [Plan lifecycle](plan-lifecycle.md) — the legacy hub states, transitions and separation of duties
- [ZCode integration](zcode-integration.md) — the installer, the state prompt pack, hook removal
