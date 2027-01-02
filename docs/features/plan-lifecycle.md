# Plan lifecycle

A plan is the unit of work in Agent HQ: a markdown file in a repository that moves through a
fixed set of states, with every move recorded. This page covers what a plan is, who moves it,
what each state means, and the rules that keep claims honest.

**Receipt-led repositories (NASTV Phase 2).** Stage state and gates are derived from machine-written
receipts in `docs/plans/.state/<Plan-Id>.jsonl` on main, recorded through
`scripts/nastv-plan-state.sh next <plan>` → work → the printed `RECORD:`. The receipt ledger is the
authority; Agent HQ remains the board until the Phase 3 projection, and the hub state machine and
writers described on this page are the board path for repositories without the receipt engine and
for legacy rows. The installed `/plan` prompts are receipt-led (v6), and the legacy prompt hook feed
is disabled in Phase 2b — see [plan workflow](plan-workflow.md).

## Anatomy of a plan

Plans live at `docs/plans/<slug>.md` inside the repository they belong to. The file is the
source of truth for the work itself; Agent HQ's database holds the mechanical record
(identity, status, progress counts, history) plus additive report metadata: `title` (the
first `# ` H1, falling back to the plan name), author-written `summary` (≤240) and
`userImpact` (≤400), `origin` (≤240), structured relationships (`dependsOn` / derived inverse
`unblocks`, `supersedes` / `supersededBy`), `blockedReason` / `waitingOn`
(`andy|agent|external`), done-state facts (`landedSha`, `deployedSha`, `deployRunId`,
`verifiedBy`, `verifiedAt`, `doneAt`, plus `factsBackfilled` when facts arrived after done), and
first-class evidence gaps (`evidenceGaps` / `hasEvidenceGap`; see [Evidence gaps](#evidence-gaps)).

The header block above the first `## ` section may declare `Summary:`, `User impact:`,
`Origin:`, `Depends on:`, `Supersedes:`, `Superseded by:`, and `Waiting on:` lines (a
bullet list under `## Dependencies` also declares `dependsOn`). Parsing is deterministic and
literal; only declared fields update, unresolved relationship slugs are warnings (never a
silent drop), and over-long explicit values are refused rather than truncated. On a routed
submit, the hub preflights relationships against fleet-known plans — hub rows, spoke
projections, and routed submits for the same worker/repository that are queued **or
successfully finished but not yet projected** (failed commands do not count); unknown slugs
still warn, and the spoke remains the authoritative resolver. `summary`
falls back to the terse description extraction; `userImpact` has no derived fallback. The
metadata setter (`set_plan_metadata` / `PATCH /plans/{id}/metadata`) updates the same fields
and records who/when plus `plan.metadata_changed`; a metadata write to an undeclared field is
not reverted by a later document parse.

The slug is derived from the plan name when it is submitted — lowercase, spaces become `-`,
everything else is stripped, and a numeric suffix (`-2`, `-3`) is added on collision within the
repository. The slug is also the file name, so `/plan implement demo-awaiting-review` and
`/plan implement docs/plans/demo-awaiting-review.md` address the same plan.

Agent HQ recommends a section layout and warns (but never rejects) when parts are missing:

| Section | Purpose |
|---|---|
| `## Goal` | What this plan achieves, in a sentence or two |
| `## Context` | Why it is needed; what the implementer cannot infer |
| `## Steps` | Markdown checkboxes. **These drive progress** |
| `## Dependencies` | Other plans that must land first |
| `## Verification Criteria` | Concrete, testable statements a verifier works through |
| `## Documentation` | What documentation the work must produce |
| `## Status Log` | Append-only narrative: claims, evidence, review findings, verdicts |

Only `Steps`, `Verification Criteria` and `Documentation` are soft-validated on submit.

### Progress comes from checkboxes

Progress is parsed from the `## Steps` section only. Each line matching `^[ \t]*[-*] \[[ xX]\]`
counts, so nested sub-steps count too. Plans with no Steps section, or no checkboxes in it,
report `0 / 0`. Editing the file updates the count automatically — including edits made by the
agent with a text editor, not through the API.

### Lessons

Each repository can accumulate a lessons file at `docs/plans/lessons.md`: entries headed
`### L-<n>: <title>`, with `Category:` and `Source:` lines in the body. Agent HQ indexes these
and exposes them to the project-manager agent when it drafts verification criteria. The
capture-and-consult loop is described in [the bottom of this page](#lessons-the-memory-that-lives-in-the-repository).

## Multi-file plans

A plan is normally one file, `docs/plans/<slug>.md`. A plan big enough to gate part-by-part
may be a **directory**: `docs/plans/<name>/00-OVERVIEW.md` is the plan of record and part
files (`01-…md`, `02-…md`) sit beside it.

- **Registration adopts, never rewrites**: `POST /plans` with `filePath` (repo- or
  plans-relative) registers an existing drafted file as-is; the hub writes nothing.
  Registering the same path again is a no-op (the file is the identity). `submit_plan`
  (markdown) remains the path for plans that do not exist on disk yet.
- **The aggregator**: within a plan directory, exactly one registered row aggregates the
  whole directory — the alphabetically-first file path (the `00-OVERVIEW.md` convention).
  Its progress counts the `## Steps` checkboxes of every markdown file beside it that is not
  itself registered; its content hash covers those files' names and hashes, so any edit
  anywhere in the directory bumps its version. Every other registered row in that directory
  is single-file and tracks only its own checkboxes — a part registered as its own plan when
  its gate opens leaves the umbrella's count.
- **The `done/` archive is not a plan directory**: archived plans keep single-file semantics.
  A move into `done/` re-points the registration whether it arrives as a paired rename or a
  deletion. An archive copy of an already-registered slug is never adopted as a new
  `{slug}-2` row: that duplicate used to occupy the path and block the close.
- `/plan` commands resolve a directory path the same as a flat one:
  `/plan:start docs/plans/<name>/00-OVERVIEW.md`.
- The watcher adoption backstop adopts an unregistered plan directory at its
  alphabetically-first file — which becomes the umbrella — no matter which file was written
  last. A file added to an already-adopted directory stays an unregistered sibling, tracked
  by the umbrella's aggregate; register it explicitly (`POST /plans` with `filePath`) when it
  should track itself.

## States

On the receipt-led path the stage chain is `started → reviewed → implemented → verified → landed →
deployed → archived` (plus side receipts and typed waits); the states below are the legacy Agent HQ
board states, still used where no receipt engine exists.

| State | Meaning | Who usually moves it out |
|---|---|---|
| `submitted` | A plan exists and is waiting for an owner | A worker session: `/plan start` |
| `refining` | Someone is taking it to implementable quality — no code yet | A **different** session: `/plan review`; or the reviewer sends it back |
| `in_review` | Refined and under review. This is the "ready" queue | `/plan implement` or `/plan sendback` |
| `implementing` | Work is in progress | `/plan implemented` with evidence |
| `implemented` | Work is claimed done. This is the **verification queue** | `/plan verify` |
| `verifying` | A verifier is checking the claims | `/plan pass` or `/plan fail` |
| `fixing` | Verification failed; rework is in progress | `/plan implemented` again |
| `verified` | Criteria passed | `/plan done` — a human or the project manager |
| `done` | Closed out | — |
| `deferred` | Postponed with a reason | `/plan reactivate` returns to `refining` |
| `abandoned` | Superseded or no longer needed; the file stays | — |

```
submitted ─start→ refining ─review→ in_review ─implement→ implementing
                  ▲      ▲                  │                        │
                  │      │                  │ sendback               │ /plan implemented
                  │      └──────────────────┘                        ▼
                  │                                              implemented ◄──────────┐
                  │                                                  │ /plan verify      │ /plan implemented
                  │                                                  ▼                   │ (fixes are done)
                  │                                              verifying ──/plan fail──► fixing
                  │                                                  │ /plan pass        ▲
                  │                                                  ▼                   │
                  │                                              verified                │ /plan verify
                  │                                                  │ /plan done        │ (short-cut: records
                  │                                                  ▼                   │  → implemented first)
                  │                                              done                    └──────────────────┘
                  │
                  ├── deferred ──/plan reactivate──┘
                  └── (defer and abandon are legal from every state)
```

Two design points are worth knowing:

- **`implementing` only ever exits to `implemented`.** `verified` is reachable only from
  `verifying`. There is never a question of whether "implementing → verified" skips something.
- **Failed work loops through `fixing`** and re-enters the verification queue through
  `implemented`, so rework is legible from the status alone.

`defer` and `abandon` are legal from any state (including `done`). `reactivate` is legal only
from `deferred`. Any other move is rejected with a message naming the illegal transition — the
same rules apply whether the move comes from a `/plan` command, the browser, REST or MCP.

## Blocked is a flag, not a state

When an agent cannot proceed — missing credentials, an unanswered question, an upstream outage —
it marks the plan **blocked** with a reason:

```
/plan block demo-awaiting-review waiting on API credentials from the platform team
```

The lifecycle status does not move. After `/plan unblock <file>`, work resumes exactly where it
stopped, because it never left. Every block is also recorded as its own history row (command
`block`/`unblock`, actor harness, one-line note) and emits a `plan.blocked` / `plan.unblocked`
event carrying `fromStatus`, `toStatus`, `actor`, `actorHarness`, `note`, `blockedReason` and
`waitingOn`. The blocked-set paths (MCP `set_plan_blocked`, `PATCH /plans/{id}/status` with
`blocked`) accept `blockedReason` and `waitingOn` (`andy|agent|external`, case-insensitive,
invalid values refused). Unblocking clears `blockedReason` and `waitingOn`; `get_overview`
summarises blocked counts by `waitingOn`.

Blocked plans are the project-manager agent's primary herding trigger: the blocked list is the
needs-attention queue, and each entry carries the reason the agent recorded.

## How a transition is recorded

Every transition produces two things: a history row and an event.

The **history row** holds `from_status`, `to_status`, the actor (`session`, `openclaw`, `andy`
via the browser, or `reconcile` for ledger corrections), the actor's session id when there is
one, the **actor harness**, resolved server-side from the authenticated caller: cookie → `human`,
bearer → the identity's configured harness else its username, loopback hook-feed session → the
mirrored session's provider (`zcode`), loopback with no session → `local`. A client-supplied
`harness` is ignored (accepted only for backward compatibility), new writes never store
`unknown`, and `unknown` survives only on legacy stored rows. The command that caused it,
the git `HEAD` at the time (for `implementing`, `implemented` and `verified` transitions, when
the repository is a git checkout), a one-line note (the reason tail of `/plan fail`,
`sendback`, `block`, `defer`, `abandon`) and a separation-of-duties flag.

The **event** carries the same data in its payload: `seq`, `at`, `type`, `planId`, `slug`,
`fromStatus`, `toStatus` (plus compatibility `from`/`to`), `actor`, `actorType`,
`actorSessionId`, `actorHarness`, `command`, `gitHead`, `note`, `separationOfDutiesWarning`.
Genuine transitions emit `plan.status_changed`; reconciliation corrections and archive closes
emit `plan.bulk_status_changed` with `bulk: true` (housekeeping), and supersession records
emit `plan.superseded` — never a fake `plan.status_changed` stamp at one shared second.

### The done gate

A plan may enter `done` only when both report fields are non-empty: `userImpact` and `origin`.
The gate runs in `PlanService` on **every** transition into `done` — `/plan done` (and
`close_archived_plan`), `update_plan_status` / `PATCH /plans/{id}/status`,
`close_archived_plan` / `POST /plans/{id}/close-archived`, and reconcile mark-done — after
applying any metadata the plan document declares, so a freshly edited `User impact:` / `Origin:`
header counts even before the watcher runs. Refusal is a `422`-style `ok:false` error naming the
missing field(s); no status move is recorded (declared header metadata may be persisted).
Engineering-only work is explicit:
`User impact: No user impact — engineering only` (`PlanDoneGate.EngineeringOnlyUserImpact`);
`origin` is always required. `close_archived_plan` evaluates the **archived** file's header; when
the plan file is missing the archived copy under `done/`/`archive/` is resolved (the documented
verified → archive → done race before the watcher re-points), and when no copy is readable the
stored metadata is used and a warning is logged. A
plan already `done` is never re-gated by facts-only calls. The watcher's adoption of a file under
`done/` (`AdoptUnregisteredFileAsync` / `AdoptPlans`) is a projection bootstrap, not a lifecycle
transition, and is explicitly exempt from the gate and gap detection.

### Done-state facts

`verified` transitions accept `verifiedBy` / `verifiedAt`; `done` transitions accept `doneAt`
plus `landedSha` (merged), `deployedSha` and `deployRunId` (live). Facts are supplied by the
caller on `update_plan_status` / `record_plan_outcome` / `PATCH /plans/{id}/status` /
`POST /plans/{id}/outcome` **and** `close_archived_plan` / `POST /plans/{id}/close-archived`
(the NASTV `/plan:done` close script passes them) and are **never inferred** by the hub (no
GitHub or deploy queries) — except `doneAt`, which defaults to now when a plan enters `done`
or a done plan has none. Leaving a terminal status clears the terminal-only facts. `doneAt` is
distinct from `updated`.

Facts passed **on the transition entering `done`** (or a `verified` transition, or an outcome
call on a verified plan) are **native**. Calling `record_plan_outcome` on an already-`done` plan
is the exception path: the record is marked `backfill: true` on the `plan.outcome_recorded`
event, the digest `transition.backfill` is true, and the plan's `factsBackfilled` becomes true.
Entering `done` resets `factsBackfilled` to false; leaving `done` clears it (and the
terminal-only facts); repeated outcome calls on a done plan keep it true. Digests read the
current plan flag, so a plan with a native done transition and a later backfill shows
`factsBackfilled: true` with only the outcome item's `transition.backfill` true.

### Evidence gaps

At done time `PlanService` deterministically detects write-up evidence gaps from the plan
file's `## Status Log` tokens and the linked-write-up table, and stores one row per
`(plan_id, kind)` in `plan_evidence_gaps` (`plan_id`, `kind`, `reason`, `detail`, `recorded_at`,
`recorded_by`, `actor_harness`):

- `FEATURE_WRITEUP: skip reason=capture-unreachable` → `writeup-capture-unreachable`;
- no linked write-up and no deliberate skip token → `writeup-missing`;
- a deliberate skip (`not-user-visible`, `tools-missing`), a linked write-up, or a
  `published` / `sent link=` evidence token → no gap;
- the latest skip token wins; tokens outside the Status Log section do not count.

Detection is idempotent (`ON CONFLICT (plan_id, kind) DO NOTHING`), runs on every fresh done
transition (replacing prior rows), is cleared when a plan leaves `done` (reopened) and when the
plan is deleted, and is exposed as `evidenceGaps` + `hasEvidenceGap` on `read_plan` / `GET
/plans/{id}`, `list_plans`, and `get_overview`/`/overview`, and as per-item `evidenceGaps` +
top-level flattened `evidenceGaps` in `get_daily_digest`. A spoke's gaps and `facts_backfilled`
travel with its snapshot to the hub (`worker_plans.evidence_gaps` JSON and
`worker_plans.facts_backfilled`), so hub projected reads and the overview show the same evidence.

The narrative — what was actually done, which commits, which test output — is deliberately
**not** in the database. It goes into the plan file's Status Log, which travels with the code in
the same commits. Agent HQ versions that file and emits `plan.updated` when it changes, but it
never parses prose into decisions.

### Ways to move a plan

**Receipt-led path.** Stage transitions are receipts in the repository's ledger
(`scripts/nastv-plan-state.sh record ...`). The table below lists Agent HQ's legacy hub writers,
which remain until the Phase 3 projection. The ZCode `UserPromptSubmit` hook feed is **disabled in
Phase 2b**: its installed entry is removed and the installer no longer adds it; the endpoint and
`HookFeedService` code stay dormant until Phase 3 removes them.

| Path | Used by | Attribution |
|---|---|---|
| `POST /hooks/zcode/prompts` — legacy `/plan` prompt hook feed (**disabled in Phase 2b**; endpoint dormant until Phase 3) | Worker agents, via the old hook | The agent's session id |
| `POST /plans/{id}/commands` | The browser | `andy` |
| `PATCH /plans/{id}/status`, MCP `update_plan_status` | The project-manager agent, or recovery | `openclaw` (or the session you name) |
| `POST /plans/{id}/close-archived`, MCP `close_archived_plan` | Closing a plan whose file is already archived | `openclaw` (or the session you name) |
| `POST /plans/{id}/retire-duplicate`, MCP `retire_duplicate_holder` | Deleting a watcher duplicate (`{slug}-N`) on an archive path, or on a live path the canonical row still owns | `openclaw` (or the session you name) |
| `POST /plans/{id}/restore`, MCP `restore_plan` | The audited repair path for an accidentally abandoned row (only to the allowlisted lifecycle targets; actor + reason recorded) | `openclaw` (or the session you name) |
| `reconcile-plans --apply` — the ledger reconciliation CLI | An operator repairing drift between the ledger and `origin/main` | `reconcile` (no session) |

The first three run through the same service and enforce the same state machine. A browser
action is even recorded under its equivalent command name (`PATCH:/verify`), so reading the
history does not depend on where the action came from.

`close_archived_plan` is the lasting close for a file that already sits in `done/` or
`archive/`, for rows that are inactive before done (`submitted` / `refining` / `in_review` /
`deferred`) or already `done` (re-point). It does **not** add a `submitted → done` edge to the
state machine: `update_plan_status` still refuses that jump. Closing runs the done gate against
the **archived** file's header and records the plan's evidence gaps; a refused close performs no
re-point and writes no status (declared header metadata may be persisted). The close refuses a live
(unarchived) file, abandoned rows, and active work — `implementing` / `implemented` /
`verifying` / `fixing` **and `verified`**. A `verified` plan instead closes through the normal
lifecycle after its file is archived: `update_plan_status` with status `done` (or
`record_plan_outcome` with status `done`). On success the close re-points the registration at
the archived copy and records history `command = close_archived_plan`. Spoke-owned plans are
routed to the owning spoke.

If a watcher-created duplicate (`{slug}-2`) already holds the archive path, close refuses.
`retire_duplicate_holder` deletes that extra registration and keeps the file; then the
close can finish the canonical row. The same tool retires a live-path `{slug}-N` holder
when the canonical row still owns that path; the canonical status is left unchanged.
Retire is not a lifecycle move.

`restore_plan` is the only way back from an accidental abandon. It is not a state-machine
edge (`/plan` commands, `update_plan_status` and the browser action table still cannot leave
`abandoned`) and it refuses `done` and `submitted`; the target must be one of `refining`,
`in_review`, `implementing`, `implemented`, `verifying`, `fixing`, `verified` or `deferred`.
The caller must supply an actor and a non-empty reason, and the row records history/event
command `restore_plan` with the from/to status, actor, harness and reason. `verified` is the
truthful restore for a plan whose code already landed and whose proof already passed; closure
still runs through the normal done path. Spoke-owned plans are routed to the owning spoke.

`reconcile-plans --apply` records abandons through the normal command route
(`command = "/plan abandon"`) and its own mark-done/re-point corrections with
`command = "reconcile"`, `actorType = "reconcile"`, `actorHarness = "local"`,
`gitHead = null`; both are emitted as
`plan.bulk_status_changed` (`bulk: true`), not `plan.status_changed` (see
[Ledger reconciliation](#ledger-reconciliation)). Reconcile mark-done runs the same done gate
against the destination markdown before re-pointing (the destination/archived file's header
counts) and records evidence gaps; a refusal leaves the status and registered file path
unchanged (declared document metadata may be applied), emits no `plan.file_changed`, and writes
no done transition. A duplicate-cluster abandon records the
canonical row as the superseded successor (`supersededBy`, `plan.superseded` housekeeping);
stale-no-file abandons have no identifiable successor and stay unlinked.

### The short-cut entry

On the legacy Agent HQ board path (and where the repository has no receipt engine), `/plan verify`
accepts a plan in `implementing` or `fixing` as well as `implemented`. If the
plan was not already `implemented`, Agent HQ first records `→ implemented` **attributed to the
verifying session**, then `→ verifying`. The response includes a warning saying so.

This exists because a verifier who starts early should not have to pretend the implementer made
a claim it never made. The history shows exactly who recorded what.

## Separation of duties

The cardinal rule: **the session that claims `implemented` cannot verify that plan**. On the
receipt-led path the `verified` receipt records the honest `--sod` fact (`different-actor` or
`same-actor`, same-actor flagged) and `--implemented-by`; the Agent HQ session-linked checks below
are the legacy board behavior.

`/plan implemented` (legacy board) records the claiming session in `implemented_by_session_id`. When a later
`pass` comes from that same session, the transition still happens but:

- the API response carries a warning,
- the history row is flagged `separationOfDutiesWarning`,
- the event payload carries `separationOfDutiesWarning: true`.

This is soft enforcement by design: Agent HQ cannot prevent one session from doing both, but it
makes it permanently visible. The `/plan verify` template instructs the verifier to run in a
different session; a project-manager agent verifies from evidence and never implements, so the
rule holds by construction on that side.

### Dependencies are soft too

`POST /plans/{id}/dependencies` adds "this plan requires that plan" edges, with self-references
and cycles rejected. Moving a plan to `implementing` with unmet dependencies produces a warning
naming them — not a refusal. The `ready` filter (`GET /plans?ready=true`, and the **Ready**
chip in the UI) is the strict version: `in_review`, not blocked, and every dependency already
`verified` or `done`.

## The verification loop

The verification queue is simply `GET /plans?status=implemented`. Agent HQ never schedules
anything itself; someone drains the queue:

- the project-manager agent can judge criteria that are checkable from recorded evidence and
  session digests, as a scheduled task;
- heavier verification runs as a worker session executing `/plan verify`, then `/plan pass` or
  `/plan fail <reason>`.

```
implementing ──/plan implemented──▶ implemented ──/plan verify──▶ verifying
                                        ▲                             │
                                        │                     ┌───────┴────────┐
                                        │                  /plan pass      /plan fail <reason>
                                        │                     │                │
                                  /plan implemented ◀── fixing ◀────────────────┘
```

## Review: written for a junior implementer

The `/plan review` template asks the reviewer to rewrite the plan for an implementer who has
**no context beyond the plan and the repository**: list gaps and ambiguities, apply the fixes,
check the plan against every relevant lesson, and end with a verdict — approved, or needs-author
(the human or the project manager then runs `/plan sendback <reason>`).

Review runs in a different session from the one that ran `/plan start`. That separation is what
makes "refining" and "reviewing" two real phases rather than one self-approved pass.

## The `/plan` command reference

Every command is a prompt template installed by [the ZCode integration](zcode-integration.md); the
six colon twins are project-scope workflow commands. The prompts are receipt-led (v6): run
`scripts/nastv-plan-state.sh next <plan>` first and record the printed receipt where the repository
has the receipt engine. Typing a prompt records nothing (the legacy hook feed is disabled). The
receipt commands and evidence flags are the contract; the table below maps each prompt to the
receipts it owns.

| Command | Receipts (owned / alias) | Takes a reason | Run it when |
|---|---|---|---|
| `/plan start <file>` | `started` | — | A new/adopted plan: plan doc on main via the docs lane, workspace/branch pushed, then record `started`; an already-started refinement needs no new receipt |
| `/plan review <file>` | `reviewed` (`--reviewer --note --verdict approved`) | — | After review edits land on main; different session from start; binds the reviewed contract |
| `/plan sendback <file> <reason>` | **none** | yes | Reviewer's concerns: refine on main via the docs lane and re-review; do not record `reviewed` |
| `/plan implement <file>` | `implementation-started` (optional), `implemented` (`--test --clean-tree clean --implemented-by`) | — | Code in the plan workspace; at handoff after push and clean tree; no separate `/plan implemented` transition |
| `/plan implemented <file>` | record/recovery alias for `implemented` | — | Only when the work is done and `next` names `implemented`; never record unbuilt work |
| `/plan verify <file>` | `verification-started`, `verify-failed`, `verified` (`--criterion --mutation --verifier --verdict pass --writeup --sod --implemented-by [--repair]`) | — | Adversarial verification and in-pass repair; different session; write-up send/skip gate before `verified` |
| `/plan pass <file>` | record alias for `verified` | — | Only when `next` names `verified` and the write-up send/skip token exists |
| `/plan fail <file> <reason>` | record alias for `verify-failed` | yes | After `verification-started` at the head; `--failed --verifier` (optional `--note`), classify lesson vs novel |
| `/plan block <file> <reason>` | `blocked` typed wait (`--link-type --link --reason --owner`, `--expiry`/`--recheck`) | yes | Something outside your control stops the work; no stage work while `WAIT:` is open |
| `/plan unblock <file>` | `unblocked --reason` | — | After the linked record actually resolves; `--repair` only for a false hold/invalid link |
| `/plan defer <file> <reason>` | `deferred --reason --owner --recheck [--until]` | yes | Postponing, with the revival condition and reactivation owner recorded |
| `/plan reactivate <file>` | `reactivated --reason` | — | The revival condition holds; follow `next` |
| `/plan done <file>` | `landed` (auto by the land actor), `deployed`, `archived` | — | Write-up gate; land (`nastv-land.sh` auto-records `landed`; exit-21 `record-landed ... --base ...` recovery or re-verify on `content-identity-changed`); await deploy/probe and `record deployed` (derived from `_deploy-facts.jsonl`; manual is a green run+probe fallback); store-close; `record archived` (engine moves the plan); cleanup (worktree/branch removed after land+archive on both paths, before stopping); legacy HQ close. Normal order is `landed → deployed → archived`; the quiet archive path may `record archived` after the write-up gate while `deployed` is unmet, showing `archived-incomplete (not done)` until a later deploy fact derives `done` (`next`/receipt state is authoritative over the archived file header); store-close is NOT automated (`## Finishes` pending until a session runs `scripts/nastv-store-close.sh done-gate --plan <name>`), and the legacy HQ close is done by the half-hour build-health auto-repair or a resumed session once the deploy fact settles; never claim zero leftovers while a `## Finishes` item is still open; no false `deployed` receipt, no manual `git mv` or pre-written `Status:` |
| `/plan abandon <file> <reason>` | `abandoned --reason --cleanup` | yes | Real worktree/branch cleanup; legal from any non-terminal state, including legacy unbaselined plans; the engine archives (`Status: Abandoned`) and lands the receipt |

The colon spelling (`/plan:start`, `/plan:review`, `/plan:implement`, `/plan:verify`,
`/plan:done`, `/plan:abandon`) is the [workflow twin](plan-workflow.md): it does the phase's work
and records the same receipts. Neither spelling is hook-driven; the legacy hook feed is disabled,
so the agent runs `next` and records the receipt. `/plan sendback` has no receipt;
`/plan implemented`, `/plan pass` and `/plan fail` are record/recovery aliases for gates owned by
`implement`/`verify`. `record archived` and `record abandoned` are the archive actors: the engine
moves the plan to `docs/plans/done/<Plan-Id>.md` and sets the mechanical `Status:`. On the legacy
board, the plans watcher re-points the registration at the archived copy.

On the legacy Agent HQ hook path (disabled in Phase 2b), the `<file>` argument may be a slug, a
path relative to the repository root, or an absolute path. It is resolved against the repository
derived from the hook's working directory, then — for `start` and `implement` — against the calling
session's own repository. The working directory also resolves when the prompt is typed inside a
ZCode worktree (`~/.zcode/worktrees/<repo-directory-name>/<worktree>`), which is how the
[worktree plan workflow](plan-workflow.md) addresses its repository.

On the legacy Agent HQ board path, two behaviours are worth knowing because they are easy to trip over:

- **A real file is adopted, not rejected (registration-gap close).** On the legacy hook path, a `/plan` command naming a
  markdown file that exists under the repository's plans directory but was never registered
  adopts it first (a `plan.created` event, no history row), then applies the command. A direct
  subdirectory of the plans directory adopts its alphabetically-first markdown (the
  `00-OVERVIEW.md` convention). A file adopted through the hook path carries the adopting
  session: a work command links it as always, and a non-work command links it at adoption
  time. What is still rejected with a `hook.rejected` event: a path that does not exist, sits
  outside the plans directory, or is `lessons.md` — never adopted by any path.
- **The watcher adopts what nobody registered.** On the legacy board, a markdown file freshly
  written under `docs/plans/` with no registered row is adopted by the plan watcher (this is board
  bookkeeping, never a substitute for the `record archived` receipt): `lessons.md` never, a
  file under a `done/` directory registers with status `done` **only when no canonical row
  already owns that slug** — an archive copy of a registered plan is re-pointed (live file
  gone) or left alone (live file still present), never adopted as `{slug}-2`. Timestamps are
  backdated to the file's mtime, and the row carries `session: null` — visible truth over
  invented attribution; ownership is claimed or linked later. This adoption (and the
  `AdoptPlans` CLI path) is a projection bootstrap: it is exempt from the done gate and evidence
  gap detection, so a file under `done/` registers as `done` even without report metadata. A file inside an
  already-registered plan directory is not adopted: the directory's aggregator already tracks
  it. A derived-slug collision registers under a `-2` suffix and the warning (requested slug,
  chosen slug, file) rides the command response and the `plan.created` payload.
- **An ambiguous argument is rejected.** If `<file>` resolves to more than one plan, nothing
  moves and the rejection names every match.

## Ledger reconciliation

`reconcile-plans [--apply] [--repo <id-or-root>]` is a service-binary CLI that correlates the
SQLite plan ledger against each registered repository's **`origin/main`** plan tree and
outstanding-work queue. It is dry-run by default: with no `--apply` it reads only (git + store)
and prints a table with planned actions; `--apply` executes them. It operates only on a local
SQLite store (never PostgreSQL) and only on local git checkouts; it never creates or migrates a
database.

- **Source of truth is `origin/main`, never the working tree or prose.** The tree comes from
  `git ls-tree -r --name-only origin/main -- <plansDir>`; `lessons.md` is ignored. A row's
  registered path is compared repo-relative, case-sensitively: exact match → `exact`, a unique
  basename match → `moved`, several basename matches → `ambiguous`, none → `missing`. A path
  outside the repository's plans directory is `needs-review` (`path outside plans dir`) and is
  never clustered or abandoned. `finished` means the resolved path sits in a directory segment
  `done` **or** `archive` directly below the plans directory (`todo/` and other subdirectories
  are live).
- **Repositories are skipped, never guessed at.** A missing root (`root missing`), a repository
  without `origin/main` (`no origin/main`), any git read error, or an unreadable
  `docs/outstanding-work` queue (`git error: …`) leaves every row in that repository untouched
  (status, history, events, priority). Rows whose repository is not registered at all are
  reported `skipped: unknown repository`.
- **Clustering and canonical rows.** Abandoned rows are excluded from clustering (reported
  `consistent` / `already abandoned`). Remaining rows in a repository cluster transitively by
  identical repo-relative path, identical case-insensitive name, or identical non-empty content
  hash. The canonical row ranks by: resolution (`exact` > `moved` > `ambiguous` > `missing`),
  then base slug (a slug that is not another member's slug plus `-<digits>` beats the suffixed
  one), then lifecycle progress (`done` > `verified` > `verifying` > `implemented` >
  `implementing`/`fixing` > `in_review` > `refining` > `submitted` > `deferred`), then earliest
  `created_at`, then slug and id. The cluster destination is a finished resolved target from
  any non-abandoned member (`exact` over `moved`, `done/` over `archive/`, then path order),
  else the canonical row's resolved target.
- **Classification table.** Every row ends with one classification, one action (possibly
  `none`), a target, a computed priority and a reason:

  | Situation | Classification | Action |
  |---|---|---|
  | `done` row at its finished path | `consistent` | `none` |
  | `done` row resolved to another finished path (locally present) | `should-be-done` | `repoint` |
  | Inactive-before-done row (`submitted`, `refining`, `in_review`, `deferred`) at a finished path | `should-be-done` | `mark-done` (+ re-point when the path differs) |
  | Inactive row whose destination is `missing` | `stale-no-file` | `abandon` |
  | Terminal `done` row whose destination is `missing` | `stale-no-file` | `none` |
  | Inactive or active row at a live path | `real-outstanding` | `none` |
  | Non-canonical member of a duplicate cluster | `duplicate` | `abandon` (`reconcile: duplicate of <canonical>`) |
  | Ambiguous resolution; active row at a finished path; `done` row at a live path; unknown status; duplicate cluster with any active member | `needs-review` | `none` |

  Active statuses are `implementing`, `implemented`, `verifying`, `fixing`, `verified` — a
  reconcile never auto-closes live work. A duplicate cluster containing any active member is
  wholly `needs-review` with no action, and a cluster whose canonical resolution is ambiguous is
  wholly `needs-review`. A destination file absent from the working tree skips a needed
  re-point with a warning (`destination not present in working tree; path left unchanged`).
- **Corrections go through `PlanService`.** Abandons use the command path
  (`ApplyCommandAsync`, `command = "/plan abandon"`); mark-done/re-point corrections use
  `PlanService.ReconcileApplyAsync`, which refuses abandoned rows, active statuses and
  `markDone` outside inactive-before-done, validates the target is under the repository root and
  plans directory, requires the file locally, and refuses any **non-abandoned** other row
  holding the target path (an abandoned holder is allowed — path ownership transfers from the
  duplicate abandoned earlier in the run). It does not use `RepointFileAsync` /
  `FindByFilePathAsync` (which throw on duplicate-path clusters). A mark-done writes history
  `from → done`, `actorType = "reconcile"`, `command = "reconcile"`, `gitHead = null`, and
  emits `plan.bulk_status_changed` (`bulk: true`; abandons likewise); a re-point emits
  `plan.file_changed` with `actor = "reconcile"`.
  The re-point runs before the transition so every intermediate state is repaired by re-running.
- **Priorities come from `docs/outstanding-work` on `origin/main`.** Files under that directory
  except `README.md`/`RUNS.md`/`LIST.md` are parsed for strict front matter (byte 0 must be
  `---`, first key wins, inline `#` comments when preceded by whitespace, one quote pair
  stripped): `status` missing/`open` = open, `closed` = skipped, anything else warns and skips;
  `priority` maps `P0`=300, `P1`=200, `P2`=100, anything else warns and skips; `slug` has every
  `/` replaced by `-` (default: filename stem). An open item matches a canonical non-abandoned
  row by normalized slug or filename stem against the row's slug, registered file stem or
  destination file stem; several matches pick the highest mapped value, then the
  lexicographically smallest item slug. Every canonical non-abandoned row (including `done`,
  `needs-review` and untouched `stale-no-file`) gets the matched value or `0`; a `set-priority`
  action is emitted only when it differs from the current priority and, on apply, writes
  `UpdateMetaAsync` then `plan.reconciled` (`planId`, `slug`, `repositoryId`, `priority`,
  `previousPriority`, `matchedOutstanding`, `reason`). The two writes are not one transaction:
  a failure between them is logged, fails the action (exit 1) and is not retried.
- **Apply order and idempotency.** Per repository: abandon duplicates → abandon stale-no-file
  rows → should-be-done corrections → priority updates. A failed action warns, skips later
  actions for that same row (notably its priority update), continues with the rest and makes
  the CLI exit 1. A second dry-run or `--apply` after a successful run reports zero actions and
  changes nothing. See [the operations runbook](../operations.md#reconciling-the-plan-ledger).

## What makes a claim credible

`/plan implemented` is a self-report — the single trust gap in the system. The design narrows it
from both sides:

1. **The template forces evidence.** Summary, commit hashes and subjects, tests run with
   results, documentation updated, lessons consulted, and deviations from the plan. In the
   `fixing` phase it also requires the root cause and the refined lesson.
2. **Gates are declared, not buried.** A criterion that cannot be evidenced yet (a tag push
   awaiting the operator, a credential, a decision the code cannot make) must appear in a
   visible `Gates:` list at claim time — what unblocks it and who must act — together with the
   one specific question that unblocks it. A gate is not a deviation: deviations are the
   implementer's choices, gates are things waiting on someone else. If a gate is the only
   thing outstanding, the plan is flagged `blocked` rather than left silent.
3. **The verifier separates gates from defects.** `/plan verify` enumerates unevidenced
   criteria first: a human-gated one gets the operator question and a `blocked` flag, not a
   fail cycle; `/plan fail` is reserved for what the implementation can actually fix — missing
   tests, false claims, unrecorded deviations.
4. **A different session checks it.** The verifier reads the criteria, reads the evidence, runs
   the tests itself, and inspects the recorded commits' diffs. The verifier's own report goes
   into the Status Log, criterion by criterion.
5. **The history makes the actors legible.** Actor, session id, command, git head, and the
   separation-of-duties flag are all recorded next to each other.

If an agent never reports, the plan sits in `implementing` with an idle session. That stuck
state is itself the signal the project-manager agent herds on.

## Lessons: the memory that lives in the repository

Worker sessions are ephemeral; the accumulated knowledge must not be. Each repository keeps
`docs/plans/lessons.md`:

```markdown
### L-3: Migrations must be idempotent under re-run

Category: data
Source: docs/plans/billing-schema.md

Every migration script must be guarded (`IF NOT EXISTS`) because the loader re-runs the folder
on every start. A plain CREATE TABLE works exactly once.
```

The loop has three moments:

- **Capture** — on a failed verification, `/plan fail` requires the verifier to classify each
  failure. A foreseeable oversight becomes a drafted lesson entry; a genuinely novel problem
  gets a note only. The fixing session root-causes it and refines the draft as part of
  `/plan implemented`.
- **Consult** — every work command (`start`, `review`, `implement`, `verify`) instructs the
  agent to read the lessons first, and `/plan implemented` evidence lists which lessons
  applied and how. The project-manager agent reads them when drafting verification criteria,
  so past classes of oversight are caught at authoring time.
- **Distil** — periodically, recurring lessons are promoted out of the lessons file and into
  the repository's `AGENTS.md`, where they apply to every session without being asked for.

Agent HQ indexes the lessons file (re-indexed whenever it changes) and serves them at
`GET /repositories/{id}/lessons` and the MCP tool `list_lessons`.

## Planning non-development work

Nothing in the lifecycle is specific to code. A research plan verifies against "the dossier
cites primary sources and every open question in the brief is answered"; an operations plan
verifies against "the runbook was rehearsed on a staging box". The mechanics — Steps,
Verification Criteria, Documentation, Status Log, separation of duties — stay identical. The git
head recorded on transitions is simply `null` in a directory that is not a git checkout.

## See also

- [Sessions](sessions.md) — how the agent sessions behind those claims are tracked
- [Web UI](web-ui.md) — the table and fly-out that drive these transitions by hand
- [MCP tools](mcp.md) — how a project-manager agent submits, herds and verifies
- [API reference](api.md) — exact request shapes for every endpoint named here
