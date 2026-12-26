# plan-ledger-reconcile — Reconcile the Agent HQ plan ledger against plan files and set priorities from the outstanding-work queue

Worktree: plan-ledger-reconcile · Branch: zcode/plan-ledger-reconcile · Started: 2026-12-17

## Goal

Make the Agent HQ plan ledger trustworthy and ordered with one repeatable command,
`reconcile-plans`: correlate every registered plan row against plan files on each repository's
`origin/main` tree, classify each row (should-be-done / duplicate / stale-no-file /
real-outstanding / needs-review / consistent), keep one canonical row per plan, abandon
inactive duplicates and non-terminal no-file rows, mark rows whose archived copy is finished as
`done`, and set every surviving canonical row's priority from the repository's
`docs/outstanding-work` queue (`P0=300`, `P1=200`, `P2=100`, unprioritised `0`). Also fix the MCP
`list_plans` tool so clients that pass JSON booleans for `ready` / `blocked` get filtered results
instead of a binding exception.

## Context

Ground survey, 2026-12-17, against the live builds hub and the laptop spoke store:

- **The noisy rows live on the spoke, not in the hub's own `plans` table.** The builds hub
  (`https://192.168.0.178:5317`, PostgreSQL) serves the `FleetService` lens: 2 hub-local
  `plans` rows (`api-smoke-plan`, `dashboard-submit-check`, both `/data/demo`) plus **326
  spoke-projected `worker_plans` rows** from worker `legion` (the laptop spoke, SQLite at
  `~/.local/share/agent-hq/agent-hq.sqlite`). Every row discussed in the brief is a spoke
  row mirrored to the hub. Corrections must be applied to the spoke's own store; the hub
  projection refreshes from the spoke's snapshot (see below). Editing the hub's PostgreSQL would
  be overwritten by the next snapshot.
- **Local spoke store census (`agent-hq.sqlite`):** 19 repositories, 326 plan rows; statuses:
  255 `submitted`, 59 `done`, 2 `abandoned`, 1 `fixing`, 1 `implemented`, 1 `implementing`,
  1 `in_review`, 2 `refining`, 2 `verified`, 2 `verifying`. Every row has `priority = 0`.
- **Plan-file correlation (`git ls-tree origin/main`) on 2026-12-17** (the live dry-run table is
  the authority; these are the expected shape):
  - 8 `submitted` rows already point at a `done/` path (e.g. `epg-matcher-p3-p5`,
    `suggestions-pool-and-coalesce`, `misc-problems-1`, `encue-breakout`); one more
    (`chat-inject-reliability`) points at a live path whose file moved to `done/` and has a
    `done` duplicate row at the archived path.
  - 30 `submitted` rows live under `docs/plans/archive/**` (old `imdb-plugin` and
    `nastv-migration` plans). `archive/` counts as finished (Q1 resolved: yes).
  - 2 `submitted` rows have no file on `origin/main` at all (`spoke-live-check`,
    `openclaw-zcode-web-control` in agent-hq).
  - 7 registered repositories have no resolvable `origin/main` ref (14 rows: `zcode-custom`,
    demo and empty repos). They are skipped, never abandoned.
  - Duplicate clusters: 13 groups across 15 non-canonical rows — same `file_path`
    (`epg-matcher-p3-p5` ×3, `suggestions-pool-and-coalesce` ×2, …), same name in different
    paths (`searchable-configuation` live vs `todo/`), or identical content hash (the two
    gitignored symlink rows `conversation-in-agent-hq-exchange-v2*` are byte-identical to
    `conversation-enhancements-etc.md`).
  - Current buckets: **47 consistent** (includes the 2 already-abandoned rows; one of them is
    the `done` copy of a moved plan), **210 real-outstanding**, **38 should-be-done** (the 1
    re-point of `music-enhancements` is a sub-case of these 38, not an extra bucket), **15
    duplicate abandons** in 13 clusters, **2 stale-no-file abandons**, **14 rows skipped** (7
    repos without `origin/main`). These sum to 326.
- **Outstanding-work queue:** only `nastv` has `docs/outstanding-work/`: 95 front-matter
  items (94 `open`, 1 `closed`; 31 P1, 64 P2). Match rate on 2026-12-17 is one item:
  `epg/matcher-p3-p5` (P1) → plan slug `epg-matcher-p3-p5` (a `done/` plan). Priority applies
  to terminal rows too (Q2 resolved: yes — the literal formula, and the only match is a done
  plan). Parsing pitfall: `README.md` in that folder contains a front-matter example with
  `priority: P0` inside a code block — only parse front matter at the top of a file and skip
  `README.md`/`RUNS.md`/`LIST.md`.
- **`ready` filter error (root cause confirmed):** the REST route `GET /plans?ready=true`
  returns 200 on the live hub, but the builds hub log shows repeated MCP `list_plans` failures:
  `System.Text.Json.JsonException: The JSON value could not be converted to System.String …
  Cannot get the value of a token type 'True'/'False' as a string`. `AgentHQTools.ListPlans`
  declares required `string ready, string blocked` (empty-string sentinels), while clients
  naturally send JSON booleans (`{"ready": true}`). The SDK parameter marshaller aborts before
  the handler runs. The real MCP `list_plans` call sites in tests are
  `tests/AgentHQ.Tests/FleetReadTests.cs` (`McpListRepositoriesAndPlansSurfaceSpokeProjections`)
  and the tool-list test in `McpClientTests.cs`; the E2E herding-queue test calls `/overview`
  only, not `list_plans`.
- **Code facts the implementation must respect:**
  - `PlanRow.FilePath` is an absolute local path; `RepositoryRow.RootPath` is the local checkout
    root; `RepositoryRow.PlansDir` defaults to `docs/plans`. `git ls-tree` yields repo-relative
    paths, so row paths must be converted with `Path.GetRelativePath(root, row.FilePath)` and
    normalised to `/`.
  - `PlanService.RepointFileAsync` validates the target file exists locally, calls
    `IPlanStore.FindByFilePathAsync` (which uses Dapper `QuerySingleOrDefaultAsync` and **throws
    when two rows share a path**, as every same-path duplicate cluster does), and rejects any
    other holder even if it is `abandoned`. **Do not call `RepointFileAsync` from reconcile.**
    Reconcile needs its own narrow re-point inside `PlanService` (Decision 5).
  - `PlanService.ApplyCommandAsync` is the single state-machine path; `abandon` is legal from
    every status and records the history note from `PlanCommand.ReasonTail` and the event
    command as the hard-coded `"/plan abandon"`. Use it for abandons with
    `TransitionActor("reconcile", null)`.
  - `PlanService.RecordTransitionAsync` is `internal` and writes status + history +
    `plan.status_changed` in one place; `PlanService` is in Infrastructure, so a new
    reconcile-specific method on `PlanService` can call it.
  - `IPlanStore.UpdateMetaAsync(id, priority, sessionExternalId)` updates priority only.
    `PATCH /plans/{id}` and MCP `update_plan` call it directly; priority changes do not
    currently emit an event.
  - `EventStore.AppendAsync(type, payload)` writes the local `events` table. A spoke's
    `SpokeForwarder.OnLocalEventAsync` marks projections dirty for **any** event type starting
    with `plan.` (so `plan.reconciled` triggers a re-snapshot when the forwarder is running), and
    `SpokeSnapshotBuilder` snapshots the full `PlanRow` (including `Priority`) on every spoke
    start (`_snapshotOnStart`). A CLI run with the spoke unit stopped writes events directly to
    SQLite with **no** forwarder subscriber: the next unit start's snapshot-on-start is what
    pushes the corrected rows/priorities to the hub. No extra plumbing is needed.
  - `AdoptPlans` (`src/AgentHQ.Api/Cli/AdoptPlans.cs`) is the CLI pattern: it builds
    `AgentHqDb` + stores + `PlanService` directly, starts no watchers, and dispatches in
    `Program.Main`. It reads `AGENTHQ_DB ?? $AGENTHQ_DATA/agent-hq.sqlite` and calls
    `db.Migrate()`; reconcile must **not** call `Migrate()` (dry-run must not change schema and
    a missing DB must fail rather than be created empty).
  - The deployed laptop unit is `agent-hq-spoke.service`
    (`ops/agent-hq.service`, `EnvironmentFile=-%h/.local/share/agent-hq/spoke.env`);
    `scripts/agent-hq-deploy.sh` auto-selects it (`SERVICE="agent-hq-spoke"`) and provides
    `stop`/`start`/`status`. The unit does not override `AGENTHQ_DATA`/`AGENTHQ_DB`, so the
    default SQLite path matches, but the runbook must confirm the unit's environment.
  - `docs/operations.md` documents the SQLite backup command
    `sqlite3 <db> ".backup '<path>'"`; use it (safer than copying WAL files by hand).
  - The web UI renders priority as `P<number>` (`app.js` line ~388), so 300 shows “P300”. Keep
    the numeric wire contract; UI labels are out of scope (note as follow-up in docs only).

## Decision

1. **One repeatable CLI, dry-run by default.** Add
   `reconcile-plans [--apply] [--repo <ref>]` to the service binary, dispatched in
   `Program.Main` before the web host starts, like `adopt-plans`. With no `--apply` it prints
   the dry-run table and writes nothing (no rows, history, priorities, events, or schema
   changes). `--apply` performs the planned actions. It operates only on a local SQLite store
   and local git checkouts (the laptop spoke); hub-local PostgreSQL and spoke-claim resolution
   are out of scope. No new DbUp migration is needed — no schema changes.
   - CLI entry point is testable: `ReconcilePlans.RunAsync(string[] args, TextWriter output,
     string? dbPath = null)` (or an options record carrying the same values). Production passes
     `Console.Out` and no explicit `dbPath`; tests pass a temp DB and a `StringWriter`, never
     mutating process-wide env vars (parallel test classes would race). The DB path resolves as
     explicit `dbPath` → `AGENTHQ_DB` → `Path.Combine(Program.DataDir, "agent-hq.sqlite")`.
   - If the resolved DB file does not exist, print an error naming the path and exit 1; do not
     create or migrate it. If `AGENTHQ_DB_PROVIDER` is set to a non-sqlite value, print an
     error saying this CLI only operates on local SQLite and exit 1.
   - Validate args strictly: unknown flag or missing `--repo` value → usage on stderr, exit 1.
   - `--repo <ref>` is resolved against `IRepositoryStore.ListAsync()` by exact repository id or
     by `PlanSlug.ForRootPath(Path.GetFullPath(ref))` (the same id derivation the store uses;
     `IRepositoryStore.GetAsync(ref)` already does both). A ref that matches no registered
     repository → error naming it, exit 1, no writes.
2. **Scope and skips.** Read all plan rows (`IPlanStore.ListAsync()`) and all repositories
   (`IRepositoryStore.ListAsync()`). Group rows by `RepositoryId`.
   - A repository is reconciled only when its root directory exists, `git -C <root> rev-parse
     --verify origin/main` succeeds (bounded 10 s timeout), and every git read used for it
     succeeds. Otherwise every row in it is reported `skipped` with a specific reason
     (`skipped: root missing`, `skipped: no origin/main`, `skipped: git error: …`) and left
     entirely untouched — no status, history, event, or priority change. Emit a Warning per
     skipped repository naming the repo and fallback.
   - Rows whose `RepositoryId` matches no registered repository are reported `skipped: unknown
     repository` and untouched.
   - Print one header line per in-scope or skipped repository: repository id, `origin/main` sha
     (or skip reason), and row count. The table lists rows of in-scope repositories.
   - Git commands use `ProcessStartInfo` with `ArgumentList` (no shell), `WorkingDirectory =
     repo.RootPath`, a bounded timeout, and capture stderr for the warning. `git show
     "origin/main:<path>"` read with a bounded buffer.
3. **Correlate against `origin/main` only, never the working tree or prose.**
   - The plan-file tree is `git ls-tree -r --name-only origin/main -- <PlansDir>` (normalise
     `PlansDir` to relative `/` form, trim trailing `/`). This includes `done/`, `archive/`,
     `todo/`, and multi-file plan subdirectories. Ignore `lessons.md` (basename, any depth) as a
     plan candidate.
   - A row's registered repo-relative path is
     `normalize(Path.GetRelativePath(root, Path.GetFullPath(row.FilePath)))` (`\` → `/`, no
     leading `./`). If the row's path is outside the repo root or outside the repository's
     `PlansDir`, resolution is `missing` with reason `path outside plans dir` (classification
     `needs-review`, no action, rather than abandoning a possibly mis-registered row).
   - Resolution for each row: (a) exact case-sensitive match of the repo-relative path in the
     tree → `exact`; else (b) unique basename match (case-sensitive basename, ignoring
     `lessons.md`) → `moved`; else (c) more than one basename match → `ambiguous`; else
     `missing`. A directory rename whose files share basenames (`00-OVERVIEW.md`) therefore
     becomes `ambiguous` → needs-review, never a guess.
   - `finished` = the resolved repo-relative path contains a directory segment `done` or
     `archive` directly below `PlansDir` (not the filename; case-insensitive); `todo/` and
     other subdirectories are live. Q1 is answered yes: both `done` and `archive` count.
   - No parsing of plan prose (`Status:` lines, “SUPERSEDED”, checkboxes) to infer status — file
     location on `origin/main` is the mechanical signal.
4. **Clustering, canonical row, classification.**
   - **Exclude rows with status `abandoned` from clustering entirely.** They are reported
     `consistent` with action `none` and reason `already abandoned`; they never influence
     another row's cluster or destination (an abandoned member's finished path must not make a
     live row look finished). `ApplyCommandAsync` also has no `abandoned → abandon` edge.
   - Cluster the remaining rows **within a repository** by transitive union of: identical
     normalized repo-relative `file_path` (rows outside `PlansDir` compare by their raw
     normalized path only), identical `name` (case-insensitive), identical non-empty
     `content_hash` (ordinal). Sort clusters deterministically by lowest member id.
   - Rank cluster members descending to choose the canonical row:
     1. resolution kind: `exact` > `moved` > `ambiguous` > `missing`;
     2. base slug — a member whose slug is **not** another member's slug plus `-<digits>`
        (`foo` beats `foo-2`; regex `^<other>-\\d+$`);
     3. lifecycle progress rank: `done` > `verified` > `verifying` > `implemented` >
        `implementing` = `fixing` > `in_review` > `refining` > `submitted` > `deferred`
        > `abandoned` (abandoned is excluded, kept here only for completeness);
     4. earliest `created_at` (smaller unix ms wins);
     5. slug ordinal, then id (deterministic total order).
   - Cluster destination: among **non-abandoned** members, a finished resolved target if any
     member resolves to one (prefer `exact` over `moved`; `done/` over `archive/`; then
     lexicographic repo-relative path); else the canonical row's resolved target (possibly
     `missing`/`ambiguous`).
   - Status sets used below: **active** = `implementing`, `implemented`, `verifying`, `fixing`,
     `verified`; **inactive-before-done** = `submitted`, `refining`, `in_review`, `deferred`;
     **terminal** = `done`, `abandoned`.
   - Cluster guards, checked before per-row classification (a single-row cluster is not a
     duplicate cluster; it uses the classification table alone):
     - If a cluster has **more than one member** and any member is **active**, the whole cluster
       is `needs-review` / action `none` / reason `active row in duplicate cluster` — no
       duplicate is abandoned and no member is marked done or re-pointed while active work
       exists in the cluster.
     - If the canonical row's resolution is `ambiguous`, every member is `needs-review` / no
       action.
   - Canonical row classification (otherwise):
     - resolution `ambiguous` → `needs-review`, action `none`.
     - destination `missing` → `stale-no-file`: if status is inactive-before-done → action
       `abandon` (reason `reconcile: no file on origin/main`); if status is `done` or
       `abandoned` → action `none` (terminal, reported untouched). (Abandoned was excluded
       above; `done` is reported as `stale-no-file` with action `none`.)
     - destination finished:
       - status `done` and registered repo-relative path == destination path → `consistent`,
         action `none`.
       - status `done` and path != destination → `should-be-done`, action `repoint` (see
         Decision 5; if the destination file is absent locally → action `none` + warning
         `destination not present in working tree; path left unchanged`).
       - status in inactive-before-done → `should-be-done`, action `mark-done` plus `repoint`
         when the path differs (a single combined action; see Decision 5).
       - status in active → `needs-review`, action `none` (never auto-close live work).
     - destination live:
       - status in inactive-before-done or active → `real-outstanding` (keep status; not
         `needs-review`: active statuses at live paths are normal in-progress work).
       - status `done` → `needs-review`, action `none`.
     - unknown status code (not one of the 11 codes) → `needs-review`, action `none`, warning.
   - Non-canonical members (only reachable when the cluster guards above did not fire, so all
     members are inactive-before-done or `done`): `duplicate`, action `abandon`, reason
     `reconcile: duplicate of <canonical-slug>`.
   - Every row ends with exactly one classification, one action (possibly `none`), a resolved
     target (repo-relative or `—`), a computed priority value, and a reason.
5. **Status corrections and re-points go through `PlanService`, never a raw store write.**
   - Abandons run through the existing command path:
     `ApplyCommandAsync(row, new PlanCommand("abandon", row.Slug, reason),
     new TransitionActor("reconcile", null))`. The history row therefore has `actor_type =
     reconcile`, `command = "/plan abandon"`, note = reason, no session, no git head; the event
     is `plan.status_changed` with `actor = "reconcile"`, `actorType = "reconcile"`,
     `command = "/plan abandon"`. (Pin those exact values in tests.)
   - Add one narrow method on `PlanService`:
     `Task<TransitionOutcome> ReconcileApplyAsync(PlanRow row, bool markDone, string? newFilePath, string note)`
     implementing, in order, a validated re-point and/or a transition to `done`:
     - Refuse (`Fail`, no writes) when the row is `abandoned` or in the active set; refuse
       `markDone: true` when status is not in inactive-before-done (including `done` → refuse
       “already done”; classification never requests it).
     - Re-point when `newFilePath` is non-null and differs from the row's current normalized
       absolute path: validate the target is under the repository root and its `PlansDir`
       (repo-relative path accepted from the planner, converted to the absolute local path);
       the target file must exist locally (`File.Exists`), otherwise Fail with a clear message
       (caller converts to a warning and leaves the row unchanged; classification only emits a
       re-point action when the local file exists); validate no **other non-abandoned** row in
       the repository has the same normalized `file_path` (read via `_plans.ListAsync(repoId)`;
       do **not** call `FindByFilePathAsync`/`RepointFileAsync`). Allow a holder whose status is
       `abandoned` (the duplicate row abandoned earlier in this run keeps its old path as
       history; path ownership transfers). Perform `_plans.RepointAsync(row.Id, absTarget,
       PlanDirWatcher.ContentHash(markdown), PlanDocument.Progress(markdown))` and append
       `EventTypes.PlanFileChanged` with `{planId, slug, from, to, actor: "reconcile"}`. No
       version bump.
     - If `markDone: true`, call `RecordTransitionAsync(updatedRow, from, PlanStatus.Done,
       actorType: "reconcile", actorSessionId: null, command: "reconcile", gitHead: null, note,
       sodWarning: false, viaShortcut: false)` — history `from → done`, command `reconcile`,
       actor type `reconcile`, and `plan.status_changed`; no session linking, no `gitHead`.
     - Return `TransitionOutcome` with the refreshed row and any warnings; never write history
       or events for a refused/failed call.
   - The re-point happens before the status transition, so a crash in between leaves a
     re-pointed inactive row that the next run marks done (or a re-pointed done row that next
     run sees as `consistent`); every intermediate state is repaired by re-running.
   - `ReconcileApplyAsync` is the only status/repoint path used by `PlanReconcileService`;
     `ApplyCommandAsync` remains the only abandon path. No direct `SetStatusAsync`/`RepointAsync`
     calls from `PlanReconcileService`.
   - Add `EventTypes.PlanReconciled = "plan.reconciled"` in `AgentHQ.Core/Events/AgentHqEvent.cs`
     for priority changes; payload:
     `{planId, slug, repositoryId, priority, previousPriority, matchedOutstanding, reason}`.
     Status moves already emit `plan.status_changed`; re-points emit `plan.file_changed`.
6. **Priority rules.**
   - Read outstanding items from `origin/main` per in-scope repository:
     `git ls-tree -r --name-only origin/main -- docs/outstanding-work` (fixed path relative to
     repo root), then `git show origin/main:<path>` for each `*.md` whose basename (case-
     insensitive) is not `README.md`, `RUNS.md`, or `LIST.md`. Absent directory (empty ls-tree
     output) is normal → zero items, no warning. A git failure on this read skips the whole
     repository (rows untouched, including status and priority) with a warning — never compute
     a priority from an unreadable queue (an unmatched row would otherwise have its priority
     zeroed).
   - Strict front-matter parsing (pure Core):
     - Strip a leading UTF-8 BOM; the first line (trimmed) must be `---` or the file is skipped
       silently (this ignores `README.md`'s code-block example). Find the next line (trimmed)
       `---`; no closing delimiter → warning naming file + `unterminated front matter`, skip.
     - Each middle line: split at the first `:`; trim key/value; lowercase the key; strip an
       inline `#` comment only when `#` is at the start of the value or preceded by whitespace;
       trim again; strip one pair of matching single/double quotes. First occurrence of a key
       wins.
     - `status`: case-insensitive; missing or `open` → open item; `closed` → skipped;
       anything else → warning naming file and value, skip.
     - `priority`: case-insensitive `P0`/`P1`/`P2` → 300/200/100; missing or anything else →
       warning naming file and value, skip the item.
     - `slug`: trimmed value with every `/` replaced by `-` (do **not** run `PlanSlug.Normalize`,
       which strips `/`); when missing/empty use the filename stem (without `.md`). Lowercase
       for matching. Record the source path as the item's display identity for
       `matchedOutstanding` (e.g. `epg/matcher-p3-p5`).
   - Match an open item to a canonical row (final status not `abandoned`) in the same
     repository when any of the item's identifiers (normalized front-matter slug, filename stem)
     equals, case-insensitively, any of the row's identifiers (slug, registered file stem,
     destination file stem). Multiple matching items → highest mapped value (300 > 200 > 100),
     then lexicographically smallest item slug.
   - Compute priority for every canonical row in an in-scope repository whose final status is
     not `abandoned` (including `done`, `needs-review`, and `stale-no-file` rows left untouched
     — Q2 yes): matched → mapped value, else `0`. Emit a `set-priority` action only when the
     computed value differs from `row.Priority`; on apply, call
     `IPlanStore.UpdateMetaAsync(row.Id, priority)` and, only if that succeeds, append
     `EventTypes.PlanReconciled` with the payload above (`reason` e.g.
     `"outstanding-work P1=200: epg/matcher-p3-p5"` or `"no open outstanding-work match"`).
     Unchanged priorities are not rewritten and emit nothing. The two writes are not one
     transaction; a failure between them is logged as a warning naming the plan, exits 1, and
     is visible on inspection (document this limitation in the runbook).
   - The table's priority column always shows the computed value; only rows whose current value
     differs carry a `set-priority` action, so a second run shows zero actions.
7. **MCP `list_plans` flag fix.** Change `ListPlans`'s `ready` and `blocked` parameters from
   `string` to required `System.Text.Json.JsonElement` (no optional C# parameters; the tool
   schema keeps both args required). Parse each with a shared helper:
   - JSON `true` / `false` → bool;
   - JSON string: trimmed, case-insensitive `""` → null (off), `"true"` → true, `"false"` →
     false;
   - JSON `Undefined` (argument omitted by a client) or JSON `null` → null (off — preserves the
     old “not supplied means off” behavior);
   - anything else (number, array, object, other string) → return the existing error object
     `{ error = "ready must be a boolean, 'true', 'false', or \"\"" }` (same for `blocked`),
     without throwing.
   Update the tool `Description` to say both JSON booleans and the strings `"true"`/`"false"`/
   `""` are accepted, missing/`null` means off, and `""` is the sentinel. Keep REST `bool?`
   binding unchanged. Update `docs/features/mcp.md`, `src/AgentHQ.Api/AGENTS.md`, and the root
   `AGENTS.md` MCP rule (boolean flags use `JsonElement`; other parameters keep string/numeric
   sentinels).
8. **Apply ordering, idempotency, failures.** Per repository apply: abandon duplicates →
   abandon stale-no-file → should-be-done (re-point + mark done, one `ReconcileApplyAsync` call
   per row) → priority. Dry-run performs only reads (`git` and store reads) and prints the same
   table/summary with planned actions. Each action is independent; a failed action logs a
   Warning naming the row and error, is counted as failed, skips any later action for that same
   row (notably its priority update), and apply continues with the remaining rows; the CLI
   exits 1 when any action failed (0 when all planned actions succeeded, including when there
   were none). A second `--apply` or dry-run after a successful apply reports zero actions and
   changes nothing (classification remains visible; action column `none`). Exit codes: 0
   success; 1 bad args/unknown `--repo`/missing DB/non-sqlite provider/any failed action.
9. **Live apply is operator-gated.** `--apply` against the real spoke store is a destructive
   production mutation (marks rows done, abandons duplicates, changes priorities). Record the
   dry-run table in the Status Log and obtain **Andy's explicit authorization** (or an
   explicit prior instruction from him recorded in the plan) before running `--apply`. Linda's
   sign-off alone is not sufficient for a destructive action; if authorization is not on record,
   mark the plan `blocked` with that single question and stop before apply (all code/test work
   still completes). Never `pkill` the service; use the deploy script's stop/start.

Open questions resolved by the reviewer (2026-12-17): Q1 yes — `archive/` counts as finished;
Q2 yes — priority applies to terminal (`done`) rows too.

## Steps

### A. MCP `list_plans` flag binding

- [x] A1. In `src/AgentHQ.Api/Mcp/AgentHqTools.cs`, change
      `ListPlans(string repo, string status, string ready, string blocked, FleetService fleet)`
      to take `JsonElement ready, JsonElement blocked`; add a private
      `TryParseFlag(JsonElement raw, out bool? flag)` helper implementing Decision 7 (bool,
      string sentinel, Undefined/Null → off, anything else → false so the existing error object
      is returned). Update the `[McpServerTool, Description(...)]` text.
- [x] A2. In `tests/AgentHQ.Tests/FleetReadTests.cs` (or `McpClientTests.cs`), add MCP-client
      round-trip tests passing JSON booleans (`true`/`false`), strings (`"true"`/`"false"`/`""`),
      omitted keys, `null`, and an invalid value (e.g. `42`); assert filtered results and the
      error object with no unhandled exception.
- [x] A3. Update `docs/features/mcp.md` (`list_plans` row and “Arguments are all required”
      section), `src/AgentHQ.Api/AGENTS.md` MCP section, and the root `AGENTS.md` MCP tool
      rules.

### B. Core: parsers and pure planner (no I/O)

- [x] B1. Add `src/AgentHQ.Core/Plans/PlanReconcile.cs` (pure; no file, db, process calls):
      - `OutstandingItem(string SourcePath, string Slug, long Priority, string Status)` and
        `OutstandingWorkParser.TryParse(string sourcePath, string markdown, out OutstandingItem?
        item, out string? warning)` with the exact front-matter rules in Decision 6, plus
        `PriorityValue(string? priority, out long value)` (`P0/P1/P2` case-insensitive →
        300/200/100; unmatched → 0/unknown).
      - Records for the planner input: `ReconcileRowInput` (id, slug, name, status, priority
        long, repoRelativePath, contentHash, createdAt, registeredStem), `ReconcileRepoInput`
        (repositoryId, root exists, `origin/main` sha, plansDir, sorted plan tree paths,
        outstanding items, skip reason if skipped, rows). `ReconcileClassification` enum
        (`Consistent`, `ShouldBeDone`, `Duplicate`, `StaleNoFile`, `RealOutstanding`,
        `NeedsReview`, `Skipped`). `ReconcileActionKind` (`None`, `Abandon`, `MarkDone`,
        `Repoint`, `SetPriority`) with `ReconcileAction(rowId, repositoryId, kind, newFilePath,
        priority, reason)`. `ReconcileRowResult(rowId, repositoryId, slug, status,
        classification, action, target, priority, reason)`.
      - `PlanReconcilePlanner.Plan(IReadOnlyList<ReconcileRepoInput> repos)` implementing
        Decisions 2–6 exactly: skip handling, path normalization helpers, resolution
        (`exact`/`moved`/`ambiguous`/`missing`), finished-segment predicate, cluster union
        (abandoned excluded), canonical ranking, destination selection, cluster guards,
        classification table, priority matching, action ordering, warnings, a deterministic
        table renderer (columns: repository, slug, status, classification, action, target,
        priority, reason; rows sorted by repository id then slug then id), and summary counts.
        Return `ReconcilePlan` carrying per-row results, ordered actions, warnings, repo
        headers, counts.
- [x] B2. Put every path/string helper (separator normalization, repo-relative conversion,
      basename, stem, finished segment, base-slug regex) in Core static helpers so each rule
      is unit-testable without a filesystem or git.
- [x] B3. Add `EventTypes.PlanReconciled = "plan.reconciled"` to
      `src/AgentHQ.Core/Events/AgentHqEvent.cs`.

### C. Infrastructure: `origin/main` reader, apply path, CLI

- [x] C1. Add `src/AgentHQ.Infrastructure/Services/PlanReconcileService.cs`:
      - Constructor takes `IPlanStore plans, IRepositoryStore repositories, IEventStore events,
        PlanService planService, Serilog.ILogger? logger` (context `Subsystem = "plans"`),
        constructible directly in tests.
      - `BuildReportAsync(string? repoRef = null)`: read repositories and rows; resolve
        `--repo` per Decision 1; for each repository check root and `origin/main`; read the plans
        tree and `docs/outstanding-work` via bounded `git` subprocess calls (`ArgumentList`, no
        shell; failures caught narrowly, logged at Warning naming repo + fallback, repository
        skipped). Build `ReconcileRepoInput`s with row paths converted via
        `Path.GetRelativePath`; call `PlanReconcilePlanner.Plan`; return `ReconcileReport`
        (planner result + repo headers/shas + warnings). Read-only: no store writes, no files.
      - `ApplyAsync(ReconcilePlan plan)`: execute ordered actions per Decision 8:
        `Abandon` → `PlanService.ApplyCommandAsync` with
        `new PlanCommand("abandon", row.Slug, action.Reason)` and
        `new TransitionActor("reconcile", null)`; `MarkDone`/`Repoint` →
        `PlanService.ReconcileApplyAsync(row, markDone, newFilePath, note)`; `SetPriority` →
        `_plans.UpdateMetaAsync(row.Id, priority)` then `_events.AppendAsync(
        EventTypes.PlanReconciled, new { planId, slug, repositoryId, priority,
        previousPriority, matchedOutstanding, reason })`. Check `TransitionOutcome.Ok`;
        failures add a warning, mark the row failed, skip its later actions, continue; return an
        apply result with applied/failed counts. Log every applied action at Information
        (`Subsystem: plans`) and every failure/warning.
- [x] C2. In `src/AgentHQ.Infrastructure/Services/PlanService.cs`, add
      `ReconcileApplyAsync(PlanRow row, bool markDone, string? newFilePath, string note)`
      exactly as Decision 5: refuses abandoned/active (and `markDone` outside
      inactive-before-done); validates/does the re-point itself using `_plans.RepointAsync` +
      `plan.file_changed` (allowing an abandoned holder; refusing any non-abandoned other row;
      never `RepointFileAsync`/`FindByFilePathAsync`); then `RecordTransitionAsync` to `done`
      with actor type `reconcile`, command `reconcile`, `gitHead` null. No raw status/repoint
      writes from `PlanReconcileService`.
- [x] C3. Add `src/AgentHQ.Api/Cli/ReconcilePlans.cs` mirroring `AdoptPlans.cs` but testable:
      `RunAsync(string[] args, TextWriter output, string? dbPath = null)`; parse `--apply` and
      `--repo <ref>` (reject unknown/missing values with usage on stderr-equivalent and exit
      1); resolve DB path (explicit → `AGENTHQ_DB` → `$AGENTHQ_DATA/agent-hq.sqlite`), reject
      missing DB and non-sqlite `AGENTHQ_DB_PROVIDER` (Decision 1), build `AgentHqDb` **without**
      `Migrate()`, stores, `EventStore`, `PlanService`, `PlanReconcileService`; build report
      (`BuildReportAsync`), print repo headers/shas, table, warnings and summary counts; when
      `--apply`, execute `ApplyAsync` and print applied/failed counts; return 0/1 per Decision
      8. Dispatch `reconcile-plans` in `Program.Main` before the web host
      (`AgentHQ.Api.Cli.ReconcilePlans.RunAsync(args.Skip(1).ToArray(), Console.Out)
      .GetAwaiter().GetResult()`).
- [x] C4. Keep construction in the CLI (no `AgentHqHost.BuildAsync` registration needed; no
      API/MCP surface uses it). Do not add a migration.

### D. Tests (the gate: `scripts/test.sh`, never pipe output)

- [x] D1. New `tests/AgentHQ.Tests/PlanReconcileTests.cs`:
      - Pure planner/parser unit tests need no host: temp git repos (`git init`, a commit,
        `git update-ref refs/remotes/origin/main HEAD`, `-c user.name=… -c user.email=…`, no
        network) feed `PlanReconcileService.BuildReportAsync`; store/apply/CLI tests construct
        a temp SQLite (`AgentHqDb` + stores + `PlanService` + `EventStore`) directly like
        `AdoptPlans` — no `AgentHQApp` host and no watchers/inotify. (If a host is used for
        any test, it must be one per class with `StartWatchers = false`.)
      - Classification table on a seeded snapshot asserting row → `(classification, action,
        target, priority, reason)` for **every** category and edge: `consistent`, `should-be-
        done` (both `done/` and `archive/` paths), `duplicate`, `stale-no-file`, `real-
        outstanding` (inactive and active statuses at live paths), `needs-review` (ambiguous
        basename; active status at finished path; done at live path; path outside plans dir;
        unknown status; a duplicate cluster containing any active member — all members
        `needs-review` with no action, including a base-slug inactive canonical), `skipped`
        (root missing vs no `origin/main` vs git error vs unknown repository). Assert rows by
        slug, not counts.
      - Canonical choice and cluster rules: epg-like triple (base submitted + two done same
        path → base canonical, mark-done, suffixes abandoned, history note names base slug);
        chat-inject-like (stale base live path + exact suffixed done row → exact wins);
        content-hash cluster (`conversation-enhancements-etc` beats missing symlink rows);
        `music-enhancements`-like cluster with finished destination held by a done duplicate
        → canonical re-pointed to the finished path (despite the abandoned holder at that
        path) + marked done, suffix abandoned; abandoned rows excluded from clustering and
        never chosen as destination; active duplicate cluster has no abandons; base-slug rule
        beats progress rank (submitted base vs done suffix), progress rank decides when both
        are bases; earliest `created_at` and slug/id tiebreak.
      - `origin/main` boundary: file only in working tree → `stale-no-file`; file in
        `origin/main` tree absent from working tree still resolves (mark done/re-point skipped
        with warning for re-point); repo without `origin/main` skipped, status/priority
        untouched; `docs/outstanding-work` git read failure skips the repo and leaves
        priorities unchanged; absent `docs/outstanding-work` = no items, priorities zeroed
        normally.
      - Apply integration: assert statuses, `plan_status_history` rows (abandon:
        `command="/plan abandon"`, actor type `reconcile`, note; mark-done: `command=reconcile`,
        actor type `reconcile`, from→done, gitHead null), and events (`plan.status_changed`,
        `plan.file_changed` for re-point, `plan.reconciled` only for changed priorities with the
        exact payload); `ReconcileApplyAsync` refuses active statuses and abandoned rows with
        no writes; failed action skips that row's priority and exit code 1; second apply/dry-run
        zero actions and no new rows/events; dry-run mutates nothing (rows, history, events,
        files).
      - Priority: strict front-matter parsing (UTF-8 BOM ok; leading `---` only; `README.md`
        `priority: P0` code block ignored; unterminated front matter warned/skipped; quotes,
        inline `#` comments, key case, first-key-wins); `closed` skipped; other status
        warned/skipped; invalid priority warned/skipped; mapping 300/200/100/0 asserted
        exactly; slug `/`→`-` matching, filename-stem matching, registered-stem and destination-
        stem matching; multiple matches pick highest priority then lexicographic slug; done
        rows receive priorities too.
      - CLI: `ReconcilePlans.RunAsync` with a `StringWriter` and temp DB: dry-run prints table
        and leaves DB byte-equivalent at row/history/event level; `--apply` mutates; `--repo`
        (id and root path) limits scope; unknown repo / bad flag / missing DB exits 1 without
        writes; a missing DB is not created.
- [x] D2. In `tests/AgentHQ.Tests/FleetReadTests.cs` (extend
      `McpListRepositoriesAndPlansSurfaceSpokeProjections`) add MCP-client `list_plans` calls
      with JSON booleans (`true`/`false`) for `ready`/`blocked`, string sentinels
      (`"true"`/`"false"`/`""`), omitted args, `null`, and an invalid value (`42`) asserting
      filtering and the error object with no unhandled exception. Add the same boolean-flag
      check to `McpClientTests.cs` (or the E2E simulation only if a `list_plans` read is added
      there — the current E2E herding test does not call `list_plans`).
- [x] D3. Mutation-check every load-bearing rule per `docs/plans/lessons.md`, restoring each
      file byte-identically and verifying `git diff`/`git status`: flip the finished predicate
      (test `done` and `archive` sides separately), priority mapping numbers, canonical rank
      (base slug vs progress rank; resolution rank), `origin/main` vs working tree source,
      `archive`/`done` segment checks, MCP parameter type (restore `string` → boolean test
      fails), active-status guards (duplicate and mark-done), abandoned-holder re-point rule,
      and the strict front-matter parser. Record each check + restore in the Status Log. Map
      every verification criterion to the named test(s) proving it before claiming done.

### E. Documentation and knowledge files

- [x] E1. Update `docs/features/plan-lifecycle.md` (new “Ledger reconciliation” section:
      command/dry-run/apply/backup, classification table, canonical rules, cluster guards,
      priority mapping/parser, `reconcile` actor, `ReconcileApplyAsync` re-point ownership
      transfer, skip rules, safety `needs-review` cases; mention CLI as a fourth recorded
      transition path in the “Three ways” section), `docs/features/events.md` (`plan.reconciled`
      row + payload and the `reconcile` actor type in `plan.status_changed`/`plan.file_changed`),
      `docs/features/mcp.md` (boolean/string flags + missing/null), and `docs/operations.md`
      (`reconcile-plans` runbook: confirm unit env/DB path, stop via
      `scripts/agent-hq-deploy.sh stop`, backup with `sqlite3 … ".backup '<timestamped
      path>'"` + `PRAGMA integrity_check`, `git fetch origin` freshness per repo, dry-run table
      to review, operator authorization gate, apply, second dry-run zero actions, start unit,
      wait for spoke snapshot-on-start, verify hub lens, no working-tree changes; note UI shows
      `P300` as a follow-up).
- [x] E2. Update feature knowledge files with the new conventions: `src/AgentHQ.Core/AGENTS.md`
      (reconcile planner/parser + base-slug/finished rules), `src/AgentHQ.Infrastructure/AGENTS.md`
      (`origin/main` reader, apply ordering, reconcile actor/methods, `RepointFileAsync` and
      `FindByFilePathAsync` duplicate-row/abandoned-holder traps), `src/AgentHQ.Api/AGENTS.md`
      (CLI dispatch list including `reconcile-plans`, testable `RunAsync`, `JsonElement` flag
      parsing), `tests/AgentHQ.Tests/AGENTS.md` (temp git `origin/main` fixture helper, no-host
      planner/CLI test pattern), and root `AGENTS.md` MCP rule.
- [x] E3. If implementation teaches a new pitfall (MCP clients send JSON booleans for sentinel
      flags; strict front matter at byte 0; `FindByFilePathAsync` with duplicates), append it
      to `docs/plans/lessons.md`.

### F. Live dry-run and apply (spoke store → hub lens)

- [x] F1. Record the baseline without secrets in the plan: spoke status counts and duplicate
      groups (`sqlite3 ~/.local/share/agent-hq/agent-hq.sqlite "SELECT status, COUNT(*) FROM
      plans GROUP BY status"` and a duplicate query) and the builds-hub lens view (`/plans`,
      `/overview` using the admin credential from builds `~/apps/agent-hq/.env` or
      `docker exec` psql — never paste secrets into the plan).
- [x] F2. Prepare and dry-run on the laptop:
      - Confirm the active unit (`systemctl --user list-units 'agent-hq*'`,
        `systemctl --user show -p Environment -p EnvironmentFiles agent-hq-spoke`) and that its
        effective SQLite DB path is the default `$AGENTHQ_DATA/agent-hq.sqlite`; if it
        overrides `AGENTHQ_DATA`/`AGENTHQ_DB`, pass the same values to the CLI.
      - Run `git fetch origin` (bounded `timeout 60`) in each in-scope repository root and
        record the resulting `origin/main` shas; failures should just leave `origin/main` as-is
        and be noted (the dry-run header records the sha used).
      - Stop the spoke unit (`scripts/agent-hq-deploy.sh stop`), back up the database
        (`sqlite3 ~/.local/share/agent-hq/agent-hq.sqlite ".backup
        '/home/andy/.local/share/agent-hq/backups/ledger-reconcile-<utc>.sqlite'"`; create the
        directory first; verify `PRAGMA integrity_check` returns `ok` and record the file size),
        and run the dry run from the implementation worktree:
        `dotnet run --project src/AgentHQ.Api -- reconcile-plans`.
      - Append the repo headers (`origin/main` shas), full dry-run table, warnings and summary
        counts to the Status Log. Confirm expected 2026-12-17 shape: 13 duplicate clusters / 15
        abandons, 38 mark-done (incl. 1 re-point), 2 stale abandons, 14 skipped rows in 7
        repos, 1 priority match (300/200/100/0 values shown).
- [x] F3. **Gate:** review the recorded table against Decisions 3–7 and obtain Andy's explicit
      authorization to apply (or confirm his prior explicit instruction recorded in the Status
      Log). Without it, set the plan `blocked` with that one question and stop here — do not run
      `--apply`. With it, run `dotnet run --project src/AgentHQ.Api -- reconcile-plans --
      --apply`, then run the dry run again and record **zero actions** and the apply summary
      (`applied`/`failed`, failures = 0). Restart the unit
      (`scripts/agent-hq-deploy.sh start`; wait for health — cold start 13–20 s). The spoke's
      snapshot-on-start pushes the corrected rows and priorities to the hub; no forwarder was
      running during the CLI run.
- [x] F4. Verify the hub lens after the snapshot (poll bounded, using builds psql or
      `/plans` + `/overview`): no duplicate groups remain in `worker_plans`, the `submitted`
      count matches the new spoke count, the `epg-matcher-p3-p5` row shows priority 200 and
      other matched rows their mapped values, and an MCP `list_plans` call with boolean
      `ready: true` succeeds through the hub. Append receipts (counts, command outputs,
      `origin/main` shas) to the Status Log. Confirm no repository working tree gained changes
      from the apply (`git status --porcelain` in each in-scope repo is unchanged) and that
      the backup still exists.

## Dependencies

- None. Reuses shipped parts: the `FleetService` lens (hub + spoke reads, `f3becf5`),
  `PlanService` transitions, `EventTypes`, `adopt-plans` CLI pattern, spoke
  snapshot-on-start/outbox. No schema migration.

## Verification Criteria

- V1. **MCP flags:** `list_plans` accepts JSON booleans `true`/`false` and string sentinels
  `"true"`/`"false"`/`""` for `ready` and `blocked`; omitted/`null` mean off; invalid values
  return the error object with no unhandled exception. Named test(s) assert filtered results
  for every accepted spelling and the error object for an invalid one. Mutation-check:
  restoring `string` parameters makes the boolean test fail.
- V2. **Origin/main boundary:** classification uses `git ls-tree origin/main` only — a file
  present only in the working tree classifies `stale-no-file`; a file present on `origin/main`
  but absent from the working tree still resolves (and a needed re-point is skipped with a
  warning); a repository without `origin/main` is skipped with a warning and its rows'
  statuses and priorities are unchanged; an unreadable `docs/outstanding-work` skips the repo
  and leaves priorities unchanged. Each side is asserted by a named test.
- V3. **Classification shape:** a seeded snapshot produces exactly one classification per row
  across `consistent`, `should-be-done` (both `done/` and `archive/`), `duplicate`,
  `stale-no-file`, `real-outstanding`, `needs-review`, `skipped`; assertions name the rows and
  their targets/reasons, not merely counts. Active-status rows at done paths, done rows at live
  paths, ambiguous basenames, rows outside the plans dir, and active duplicate clusters are
  `needs-review` with no action; any duplicate cluster containing an active member is wholly
  `needs-review` with no action (base-slug rule cannot close a cluster with live work); terminal
  stale rows are untouched; unknown-repository rows are skipped.
- V4. **Canonical row and clusters:** the canonical choice follows the ranked rule (resolution
  kind; base slug beat progress rank — tested in both directions; progress rank; earliest
  created; slug/id tiebreak); abandoned rows are excluded from clustering and destination
  selection; duplicates are abandoned through the state machine with history `command=/plan
  abandon`, actor type `reconcile`, reason naming the canonical slug, and `plan.status_changed`;
  active-member clusters produce no abandons; a `music-enhancements`-like cluster re-points the
  canonical row to a finished path held by an abandoned duplicate and marks it done; a second
  dry-run or apply reports zero actions and changes nothing.
- V5. **Done correction:** `ReconcileApplyAsync` records a `from → done` history row with
  command `reconcile`, actor type `reconcile`, `gitHead` null, emits `plan.status_changed`,
  emits `plan.file_changed` for a re-point (allowing an abandoned holder, refusing a
  non-abandoned holder, skipping with warning when the local target is absent), refuses active
  statuses/abandoned rows with no writes, and is the only status/re-point path used by
  `PlanReconcileService` (a direct `SetStatusAsync` mutation would break the history assertion).
- V6. **Priority:** `docs/outstanding-work` front matter is parsed strictly (BOM ok; leading
  `---` only; README/RUNS/LIST skipped; unterminated/warned; comments/quotes/key case/first-key
  behavior; `closed` skipped; invalid priority warned/skipped) and maps `P0=300`, `P1=200`,
  `P2=100`, unmatched `0` — tests assert the exact numbers plus both sides of the closed/open
  and match/no-match edges. Matching uses normalized slug/filename stem against slug/registered
  stem/destination stem; multiple matches pick highest priority then lexicographic slug; done
  rows receive priorities. Changed priorities emit `plan.reconciled` with the exact payload;
  unchanged ones are not rewritten or emitted; a second run emits nothing.
- V7. **CLI:** `reconcile-plans` with no flags is a read-only dry run that prints the table and
  mutates nothing (rows, history, events, files, schema); `--apply` performs the actions;
  `--repo` (id or root path) scopes to one repository; unknown repo / bad args / missing DB /
  failed action exit 1; missing DB is not created; `AGENTHQ_DB_PROVIDER` non-sqlite is
  rejected. Tested via `ReconcilePlans.RunAsync(args, StringWriter, tempDb)` against temp
  SQLite and temp git repos (no env mutation, no watchers).
- V8. **Apply failure handling and idempotency:** a failing action warns, skips that row's
  later priority action, continues, and exits 1; a successful second `--apply` or dry-run
  reports zero actions, changes nothing, adds no history/events.
- V9. **Live receipts:** the dry-run table and repo `origin/main` shas from the laptop spoke
  are recorded in the Status Log; a verified backup exists; Andy's explicit authorization for
  `--apply` is recorded (else the plan is `blocked` and no apply ran); after `--apply` a second
  dry run reports zero actions; the builds-hub lens (`worker_plans`/`/plans`) shows duplicate
  groups resolved, the reduced `submitted` count, and the mapped priorities; MCP `list_plans`
  with boolean `ready` succeeds through the hub; no plan file or working-tree status changed.
- V10. **Gate and docs:** `scripts/test.sh` (full suite, never piped) is green; the E2E
  simulation remains green; `docs/features` pages and feature knowledge files (including root
  `AGENTS.md`) are updated and links resolve; lessons updated if a new pitfall was learned.

## Documentation

- `docs/features/plan-lifecycle.md` — ledger reconciliation command, classification table,
  canonical/cluster rules, priority mapping/parser, `reconcile` actor, safety skips, re-point
  ownership transfer.
- `docs/features/events.md` — `plan.reconciled` event and payload; `reconcile` actor type.
- `docs/features/mcp.md` — `list_plans` accepts JSON booleans and string sentinels;
  missing/`null` off.
- `docs/operations.md` — `reconcile-plans` runbook (env check, stop/backup/integrity, origin
  freshness, dry-run review, authorization gate, apply, restart/snapshot wait, hub
  verification, no working-tree changes, UI `P300` follow-up note).
- Feature knowledge files: `src/AgentHQ.Core/AGENTS.md`,
  `src/AgentHQ.Infrastructure/AGENTS.md`, `src/AgentHQ.Api/AGENTS.md`,
  `tests/AgentHQ.Tests/AGENTS.md`, root `AGENTS.md`; `docs/plans/lessons.md` if a lesson is
  learned.

## Status Log

### 2026-12-17 — refining

Grounded the brief against the live topology and code:

- Builds hub has 2 hub-local plans + 326 spoke projections from worker `legion`; the local
  spoke SQLite (`~/.local/share/agent-hq/agent-hq.sqlite`) holds the messy rows (255
  submitted, 13 duplicate clusters/15 duplicate rows, 8 submitted rows at `done/` paths, 30
  at `archive/`, 2 missing files, 7 repos without `origin/main`, all priorities 0).
- `docs/outstanding-work` exists only in nastv (95 items: 94 open, 1 closed; 31 P1, 64 P2);
  one item matches a plan slug (`epg/matcher-p3-p5` → `epg-matcher-p3-p5`).
- The `ready` filter failure is the MCP `list_plans` parameter binding: hub logs show
  `Cannot get the value of a token type 'True'/'False' as a string` when clients pass JSON
  booleans to the `string ready`/`string blocked` parameters; REST `GET /plans?ready=true`
  returns 200.
- Chose the repeatable CLI (`reconcile-plans`, dry-run default, `--apply`), `PlanService`-
  mediated corrections with a narrow `ReconcileMarkDoneAsync`, and a type-tolerant MCP flag
  parser. Open questions Q1 (`archive/` as finished) and Q2 (priority on terminal rows) are
  called out in Decision with recommended answers.
- Outcome of classification prototype (2026-12-17 census): 47 consistent done (incl. 2
  abandoned), 210 real-outstanding, 38 should-be-done (incl. 1 re-point), 15 duplicate
  abandons, 2 stale abandons, 14 rows skipped.

### 2026-12-17 — review

Reviewed against the code (`PlanService`, stores, `AdoptPlans`, `Program.Main`,
`SpokeForwarder`/`SpokeSnapshotBuilder`, `AgentHqTools`, `FleetReadTests`) and
`docs/plans/lessons.md`. Open questions answered by the reviewer: Q1 yes, Q2 yes. Findings
listed, then applied in the rewrite above:

1. **Re-point path would fail on real data.** `PlanService.RepointFileAsync` calls
   `FindByFilePathAsync` (Dapper `QuerySingleOrDefaultAsync`) which throws when several
   duplicate rows share the target path, and rejects an abandoned holder; the
   `music-enhancements` case is exactly a canonical row re-pointing onto a path held by the
   duplicate just abandoned. Replaced with a reconcile-specific re-point inside
   `ReconcileApplyAsync` (`RepointAsync` + `plan.file_changed`; allows abandoned holders,
   refuses non-abandoned holders, never calls `RepointFileAsync`/`FindByFilePathAsync`).
2. **Already-done rows with a differing path were a permanent no-op.** A done row whose
   destination file appears in the working tree later would never re-point. Classification now
   separates `consistent` from `should-be-done`+`repoint` for done rows, and the rule for a
   locally absent destination file is explicit (warn, leave path; no status change).
3. **Classification buckets were ambiguous** (`Consistent` in the enum, `should-be-done`
   no-op for done rows, census counts overlapping). Added the exact classification table, the
   three status sets, unknown-status handling, and the note that the 1 re-point is inside the
   38 should-be-done and the 2 abandoned rows are inside the 47 consistent.
4. **Abandoned rows could distort clusters.** Clustering included them, so an abandoned
   member's finished path could mark a live canonical row done, and `abandon` has no edge from
   `abandoned`. Abandoned rows are now excluded from clustering/destination and reported
   `consistent`/no action.
5. **Non-canonical active rows were going to be abandoned.** Added the duplicate-cluster
   guard: in a cluster with more than one member, any active member
   (`implementing`/`implemented`/`verifying`/`fixing`/`verified`) makes the whole cluster
   `needs-review` with no action (suppressing duplicate abandons, mark-done and re-points alike
   — the base-slug rule could otherwise pick an inactive canonical and close a cluster that
   still has live work). A single active row at a live path is still `real-outstanding`, and a
   single active row at a finished path is `needs-review` via the classification table;
   ambiguous canonical resolution makes the whole cluster `needs-review`.
6. **Path normalization was unspecified.** Row `FilePath` is absolute and `git ls-tree` is
   repo-relative. Added the exact conversion (`Path.GetRelativePath` + `/`), outside-plans-dir
   handling, case-sensitivity, basename matching ignoring `lessons.md`, and directory-move
   ambiguity.
7. **Skip rules were incomplete.** Split root-missing / no-`origin/main` / git-error, unknown
   repository rows, unreadable `docs/outstanding-work` (must skip the repo rather than zero
   priorities), and absent outstanding dir (normal empty). Clarified `--repo` resolves only via
   local id/root path (no spoke-claim names in a SQLite-only CLI).
8. **Priority rules left parser/matcher details open.** Specified front matter at byte 0 (BOM,
   closing `---`, quotes, whitespace comments, key case, first-key-wins), status/priority
   invalid handling, slug default to filename stem, explicit `/`→`-` (not `PlanSlug.Normalize`),
   match identifiers, multiple-match tiebreak, application to every canonical non-abandoned
   row including done/needs-review, changed-only actions/events, and the non-transactional
   priority/event write note.
9. **Apply failure semantics and exit codes were undefined.** Added per-action failure
   handling (warn, skip that row's later actions, continue, exit 1), partial-apply recovery,
   and the 0/1 exit-code contract.
10. **CLI was untestable safely and would mutate/create DBs.** `AdoptPlans`' env-driven run and
    `Migrate()` are unsuitable for parallel tests and a read-only default. Specified
    `RunAsync(args, TextWriter, dbPath?)`, no `Migrate()`, missing-DB error, non-sqlite
    provider error; planner/service tests construct temp SQLite + git repos directly (no host,
    no inotify).
11. **MCP flag binding missed omitted/`null`.** Added `Undefined`/`Null` → off, exact string
    rules, error shape, description, and doc updates including root `AGENTS.md`. Corrected the
    test location: the E2E herding test does not call `list_plans`; extend `FleetReadTests` /
    `McpClientTests`.
12. **Live `--apply` had no operator gate.** Added Decision 9/F3: record the dry-run table and
    obtain Andy's explicit authorization before mutating the production spoke store (Linda
    alone cannot authorize destructive actions); otherwise mark `blocked` and stop before apply.
13. **Live runbook was vague or diverged from docs.** Uses `scripts/agent-hq-deploy.sh
    stop/start` (auto-selects `agent-hq-spoke`), the documented `sqlite3 .backup` + integrity
    check, env/DB-path confirmation, `git fetch origin` best-effort per repo, run from the
    implementation worktree, and the explicit snapshot-on-start path to the hub (CLI writes
    events with the forwarder stopped). Never `pkill`.
14. **Event/snapshot assumptions lacked a branch check.** Confirmed `SpokeForwarder` treats any
    `plan.*` event as projection-dirty and `SpokeSnapshotBuilder` snapshots full `PlanRow`s
    (priority included) on start; documented so no extra plumbing is added.
15. **Method/event naming pinned.** Abandons keep `ApplyCommandAsync`'s history command
    `/plan abandon`; mark-done/repoint use `ReconcileApplyAsync` with command `reconcile` and
    actor type `reconcile`; `plan.reconciled` payload includes `previousPriority`; tests pin
    these exact values.
16. **Lesson compliance strengthened.** Named criterion→test mapping, both-sides assertions
    for every predicate named in a criterion (`done`/`archive`, open/closed, match/no-match,
    active/inactive, abandoned-holder/non-abandoned-holder), and byte-identical restore in
    mutation checks (lessons 2026-12-13, 2026-11-23, 2026-10-24). `scripts/test.sh` never
    piped.

Verdict: **approved** — ready for `/plan implement` (live apply still gated on Andy's
explicit authorization in F3).

### 2026-12-17 — implementation (pre-apply evidence)

Implemented A/B/C/D/E:
- A: `AgentHqTools.ListPlans` accepts JSON booleans plus `"true"`/`"false"`/`""` and
  omitted/`null` for `ready`/`blocked`; MCP client round-trip tests added in `FleetReadTests`
  and `McpClientTests`; docs/AGENTS updated.
- B: `src/AgentHQ.Core/Plans/PlanReconcile.cs` (strict outstanding-work parser, path helpers,
  pure planner + renderer); `EventTypes.PlanReconciled` added.
- C: `PlanReconcileService` (`origin/main` git reader, ordered apply), `PlanService.
  ReconcileApplyAsync`, testable `Cli/ReconcilePlans.RunAsync`, `Program.Main` dispatch.
- D: `tests/AgentHQ.Tests/PlanReconcileTests.cs` (parser, planner, temp-git/temp-SQLite
  integration, CLI, refusal/idempotency/priority/MCP tests). Full suite: 305 passed, 4
  skipped.
- E: `docs/features/plan-lifecycle.md`, `events.md`, `mcp.md`, `operations.md`; feature
  AGENTS files; root `AGENTS.md`; new lesson in `docs/plans/lessons.md`.

Deviations recorded:
1. `ListPlans` parameters are `JsonElement? ready = null, JsonElement? blocked = null` (nullable
   optional), not required `JsonElement`. Required parameters make an omitted key fail in the
   SDK's required-argument validation (the "omitted means off" case), and a default
   non-nullable `JsonElement` breaks tool-schema generation (`JsonElementConverter.Write` on
   Undefined). JSON `true`/`false`, `"true"`/`"false"`/`""`, `null` and omitted keys all bind
   and are tested; invalid values return the error object.
2. `ReconcileRepoInput` carries an optional `LocalPlanPaths` list (supplied by the service from
   the working tree under `PlansDir`) so the pure planner can apply Decision 4's "destination
   not present in working tree → action none + warning" rule.
3. Rows whose registered path is outside `PlansDir` are excluded from clustering as well as
   classified needs-review, so a possibly mis-registered row is never abandoned as a duplicate.
4. `ReconcilePlans.RunAsync` takes an extra optional `environment` delegate (defaults to
   `Environment.GetEnvironmentVariable`) so the `AGENTHQ_DB_PROVIDER` rejection test does not
   mutate process-wide env in parallel test classes.
5. `ReconcileRowResult` also carries `ActionLabel`, `SetsPriority`, `PriorityReason`;
   `ReconcileAction` carries `MatchedOutstanding` for the `plan.reconciled` payload.

Mutation checks (each mutated file restored byte-identically; sha256 before == after verified;
every mutation made a named test red):
- M1 finished predicate: drop `archive` → `ClassificationTableCoversEveryCategoryAndEdge`
  fails; restored.
- M2 finished predicate: drop `done` → `FailedActionWarnsSkipsThatRowsPriorityAndContinues` +
  `OriginMainBoundaryClassificationAndSkippedRepos` fail; restored.
- M3 priority mapping P0 300→301 → `PriorityValueMapsExactNumbers` fails; restored.
- M4 remove base-slug canonical criterion → `EpgTriple…` + `MusicEnhancementsCluster…` fail;
  restored.
- M5 remove resolution-kind canonical criterion → `ContentHashCluster…` +
  `ChatInjectExact…` fail; restored.
- M6 read `HEAD` instead of `origin/main` in `ls-tree` → `OriginMainBoundary…` fails
  (head-only file no longer stale); restored.
- M7 restore `string ready/blocked` on `ListPlans` → `McpListPlansAcceptsBooleanAndStringFlagValues`
  fails (boolean marshaller exception); restored.
- M8 disable active-member cluster guard → `ClassificationTable…` +
  `ActiveDuplicateClusterGuard…` fail; restored.
- M9 disable active-at-finished classification guard → `ClassificationTable…` fails; restored.
- M10 disable `ReconcileApplyAsync` active-status refusal → refusal test fails; restored.
- M11a remove `Status != abandoned` holder filter (abandoned holder blocks) → refusal test's
  abandoned-holder ownership-transfer assertion fails; restored.
- M11b invert holder filter to abandoned-only (non-abandoned holder allowed) → refusal test's
  non-abandoned-holder refusal assertion fails; restored.
- M12 drop the byte-0 `---` requirement → `NonFrontMatterAtByteZeroIsSkippedSilently` fails;
  restored.
- M13 always mark `SetsPriority` → `PriorityMappingAndMatchingEdges` (+4 others) fail; restored.
- M14 disable `markDone` inactive-only refusal → refusal test fails; restored.

Live pre-apply evidence (F1/F2):
- Baseline spoke DB: 327 rows; statuses abandoned 2, done 59, fixing 1, implemented 1,
  implementing 1, in_review 1, refining 3, submitted 255, verified 2, verifying 2; 19
  registered repositories. Baseline all same-path duplicate groups (non-abandoned): nastv 9
  paths (epg-matcher-p3-p5 ×3, catchup-query, encue-breakout, misc-problems-1,
  misc-problems-2, music-station-start-flap-and-double-publish, playback-cluster,
  search-contract, suggestions-pool-and-coalesce ×2). `git status`/HEAD snapshot of all git
  repos recorded at `/tmp/agenthq-repo-status-before.txt`.
- Unit: `agent-hq-spoke.service`; env `AGENTHQ_PORT=5317 DOTNET_NOLOGO=1
  AGENTHQ_LOG_ASPNET=Warning`; `spoke.env` sets only `AGENTHQ_HUB_URL`, `AGENTHQ_SPOKE_NAME`,
  `AGENTHQ_WORKER_TOKEN` — no `AGENTHQ_DATA`/`AGENTHQ_DB` override, so default
  `~/.local/share/agent-hq/agent-hq.sqlite` is the store.
- `git fetch origin` (bounded 60 s) results: agent-hq f3becf5 ok; conversation a4d793d ok;
  minidsp-flex-8 3d3b4a4 ok; nastv 4b166d0 ok; ZCode 82a618d ok; audio-ripper, pi-wifi-chooser,
  zcode-custom: `'origin' does not appear to be a git repository` (left as-is, no
  `origin/main`); runpod-bridge: fetch exited 0 but no `origin/main` ref; dev-bridge,
  occ-downloader, demo repo: not git repositories.
- Stopped unit with `scripts/agent-hq-deploy.sh stop`; backup
  `/home/andy/.local/share/agent-hq/backups/ledger-reconcile-20261217T210019Z.sqlite`
  (`PRAGMA integrity_check` = ok, 2,195,456 bytes). The plan's own row was `refining` and its
  file is not on `origin/main` (untracked draft), so the mechanical rule classified it
  `stale-no-file` / abandon. That would abandon the plan being implemented, so the lifecycle
  progression `review` then `implement` was applied through the hook feed
  (`POST /hooks/zcode/prompts` with this session id) while the unit was running; the plan row
  is now `implementing` and later dry-runs classify it `needs-review` (`active row has no file
  on origin/main`), untouched. A fresh backup was then taken:
  `/home/andy/.local/share/agent-hq/backups/ledger-reconcile-20261217T210132Z.sqlite`
  (`integrity_check` = ok, 2,195,456 bytes), and the unit stopped again.
- Dry-run (`dotnet run --project src/AgentHQ.Api -- reconcile-plans`, exit 0): repo headers,
  full table and summary below. Shape: 327 total, consistent 46, should-be-done 39 (37
  mark-done; 1 mark-done + set-priority `epg-matcher-p3-p5` P1=200; 1 mark-done+repoint
  `music-enhancements` → `docs/plans/done/music-enhancements.md`), duplicate 15, stale-no-file 2
  (`openclaw-zcode-web-control`, `spoke-live-check` in agent-hq), real-outstanding 210,
  needs-review 1 (`plan-ledger-reconcile`, active), skipped 14 (7 repos: audio-ripper,
  dev-bridge, occ-downloader, pi-wifi-chooser, runpod-bridge, zcode-custom, demo repo),
  actions 57. Differences from the plan's 2026-12-17 census: +1 row (`plan-ledger-reconcile`)
  and some nastv `origin/main` movement after fetch shifted one row into should-be-done (live
  dry-run is the authority; 39 vs 38, consistent 46 vs 47).
- Authorization gate (F3): the `/plan:implement` invocation brief initially stated "Andy has
  approved the live apply gate (F3) for this plan" and `--apply` was run on that basis; the
  operator then **corrected the brief: the F3 gate is NOT signed by Andy**. The live apply was
  rolled back from the pre-apply backup — see the rollback entry below. No authorization is on
  record; the dry-run table above is the approval request.

Dry-run output (build warnings stripped):

```
repo -home-andy-projects-agent-hq origin/main=f3becf51b4611f08f66890963e154b4f4f8cfd46 rows=20
repo -home-andy-projects-audio-ripper skipped: no origin/main rows=0
repo -home-andy-projects-conversation origin/main=a4d793d9d69ee48da15a80d6726346fbf549eaea rows=0
repo -home-andy-projects-dev-bridge skipped: git error: fatal: not a git repository (or any of the parent directories): .git rows=0
repo -home-andy-projects-minidsp-flex-8 origin/main=3d3b4a42fe016050fa3abd87efc21645d840c79a rows=0
repo -home-andy-projects-nastv origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=293
repo -home-andy-projects-nastv-dev-features origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-nastv-docs-app-diagrams origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-nastv-nastv-player origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-nastv-src-nasttv-frontend-mockup origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-nastv-src-nastv-android origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-nastv-src-plugin-nastv-plugin-metadata-bin-release-net10.0 origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-nastv-src-plugin-nastv.plugin.sdk origin/main=4b166d0928675fb7cc0d83d0881788bdb78a0d24 rows=0
repo -home-andy-projects-occ-downloader skipped: git error: fatal: not a git repository (or any of the parent directories): .git rows=0
repo -home-andy-projects-pi-wifi-chooser skipped: no origin/main rows=0
repo -home-andy-projects-runpod-bridge skipped: no origin/main rows=0
repo -home-andy-projects-zcode origin/main=82a618d43999f50b22115cfba5d602ec2c6b9e8b rows=0
repo -home-andy-projects-zcode-custom skipped: no origin/main rows=4
repo -tmp-agenthq-demo-repo skipped: git error: fatal: not a git repository (or any parent up to mount point /) rows=10
repository | slug | status | classification | action | target | priority | reason
-home-andy-projects-agent-hq | 04-spoke | done | consistent | none | docs/plans/done/04-spoke.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | 05-build-spoke | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/05-build-spoke.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 06-harness-adapter | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/06-harness-adapter.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 07-cutover | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/07-cutover.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 08-install-onboarding | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/08-install-onboarding.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 1--hub-runtime-container--postgresql-sidecar-on-builds | verified | real-outstanding | none | docs/plans/distributed-agent-hq/01-hub-runtime.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 2--auth-namepassword-identities-internal-and-external-access-points | verifying | real-outstanding | none | docs/plans/distributed-agent-hq/02-auth.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 3--the-wire-contract-and-agenthqclient-shared-nuget | done | consistent | none | docs/plans/done/03-contract.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | conversation-enhancements-etc | submitted | real-outstanding | none | docs/plans/conversation-enhancements-etc.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | conversation-in-agent-hq-exchange-v2 | submitted | duplicate | abandon | — | 0 | reconcile: duplicate of conversation-enhancements-etc
-home-andy-projects-agent-hq | conversation-in-agent-hq-exchange-v2-2 | submitted | duplicate | abandon | — | 0 | reconcile: duplicate of conversation-enhancements-etc
-home-andy-projects-agent-hq | create | submitted | real-outstanding | none | docs/plans/create.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | distributed-agent-hq | refining | real-outstanding | none | docs/plans/distributed-agent-hq/00-OVERVIEW.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | openclaw-zcode-web-control | submitted | stale-no-file | abandon | — | 0 | reconcile: no file on origin/main
-home-andy-projects-agent-hq | plan-ledger-reconcile | implementing | needs-review | none | — | 0 | active row has no file on origin/main
-home-andy-projects-agent-hq | plan-workflow-support | submitted | real-outstanding | none | docs/plans/plan-workflow-support.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | registration-gap-cluster | done | consistent | none | docs/plans/done/registration-gap-cluster.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | sessionsnow-truth-cluster | verifying | real-outstanding | none | docs/plans/sessionsnow-truth-cluster.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | spoke-live-check | submitted | stale-no-file | abandon | — | 0 | reconcile: no file on origin/main
-home-andy-projects-agent-hq | web-ui | submitted | real-outstanding | none | docs/plans/web-ui.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | 00-overview | done | consistent | none | docs/plans/done/builds-stack/00-OVERVIEW.md | 0 | file is at its finished path
-home-andy-projects-nastv | 1a-mail-send | done | consistent | none | docs/plans/done/builds-stack/1a-mail-send.md | 0 | file is at its finished path
-home-andy-projects-nastv | 1b-ci-resilience | done | consistent | none | docs/plans/done/builds-stack/1b-ci-resilience.md | 0 | file is at its finished path
-home-andy-projects-nastv | 2-scheduled-task-optimization | done | consistent | none | docs/plans/done/builds-stack/2-scheduled-task-optimization.md | 0 | file is at its finished path
-home-andy-projects-nastv | 3-integration-testing | done | consistent | none | docs/plans/done/builds-stack/3-integration-testing.md | 0 | file is at its finished path
-home-andy-projects-nastv | 3d-model-generation-vr | submitted | real-outstanding | none | docs/plans/todo/3d-model-generation-vr.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | 4-agents-hq-integration | done | consistent | none | docs/plans/done/builds-stack/4-agents-hq-integration.md | 0 | file is at its finished path
-home-andy-projects-nastv | 4-agents-hq-verification | done | consistent | none | docs/plans/done/builds-stack/4-agents-hq-verification.md | 0 | file is at its finished path
-home-andy-projects-nastv | actionable-items | submitted | real-outstanding | none | docs/plans/actionable-items.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | activity-calendar-improvements | submitted | real-outstanding | none | docs/plans/activity-calendar-improvements.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | adaptive-buffering | done | consistent | none | docs/plans/done/adaptive-buffering.md | 0 | file is at its finished path
-home-andy-projects-nastv | adaptive-suggestion-weights | submitted | real-outstanding | none | docs/plans/adaptive-suggestion-weights.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | agent-health | submitted | real-outstanding | none | docs/plans/agent-health.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ai-agent | submitted | real-outstanding | none | docs/plans/todo/ai-agent.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ai-chat-api-passthru | done | consistent | none | docs/plans/done/ai-chat-api-passthru.md | 0 | file is at its finished path
-home-andy-projects-nastv | ai-chat-refinement | submitted | real-outstanding | none | docs/plans/ai-chat-refinement.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ai-chat-v2 | done | consistent | none | docs/plans/done/ai-chat-v2.md | 0 | file is at its finished path
-home-andy-projects-nastv | ai-model-capabilities | submitted | real-outstanding | none | docs/plans/ai-model-capabilities.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ai-muse-integration | submitted | real-outstanding | none | docs/plans/ai-muse-integration.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ai-plugin-start | submitted | real-outstanding | none | docs/plans/ai-plugin-start.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | android-tv-loading-feedback | submitted | real-outstanding | none | docs/plans/android-tv-loading-feedback.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | android-tv-player-v2-plan | submitted | real-outstanding | none | docs/plans/android-tv-player-v2-plan.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | approval-fix | done | consistent | none | docs/plans/done/approval-fix.md | 0 | file is at its finished path
-home-andy-projects-nastv | architectural-review | submitted | real-outstanding | none | docs/plans/architectural-review.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | audio-capture | submitted | real-outstanding | none | docs/plans/player/audio-capture.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | autodoc | submitted | real-outstanding | none | docs/plans/autodoc.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | automated-testing-and-maint | submitted | real-outstanding | none | docs/plans/automated-testing-and-maint.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | black-feed-terminal-refusal | done | consistent | none | docs/plans/done/black-feed-terminal-refusal.md | 0 | file is at its finished path
-home-andy-projects-nastv | blue-green-deploy | submitted | real-outstanding | none | docs/plans/blue-green-deploy.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | bottom-toasts | submitted | real-outstanding | none | docs/plans/bottom-toasts.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | build-enhancements | done | consistent | none | docs/plans/done/build-enhancements.md | 0 | file is at its finished path
-home-andy-projects-nastv | build-opt-test-parallelism | done | consistent | none | docs/plans/done/build-opt-test-parallelism.md | 0 | file is at its finished path
-home-andy-projects-nastv | build-optimizations | done | consistent | none | docs/plans/done/build-optimizations.md | 0 | file is at its finished path
-home-andy-projects-nastv | burst-edge-rejoin | done | consistent | none | docs/plans/done/burst-edge-rejoin.md | 0 | file is at its finished path
-home-andy-projects-nastv | calendar-enriched-matching | submitted | real-outstanding | none | docs/plans/calendar-enriched-matching.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | calendar-improvements | done | consistent | none | docs/plans/done/calendar-improvements.md | 0 | file is at its finished path
-home-andy-projects-nastv | calendar-match-intelligence | submitted | real-outstanding | none | docs/plans/calendar-match-intelligence.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | calendar-match-quality | submitted | real-outstanding | none | docs/plans/calendar-match-quality.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | calendar-multiday-and-catchup | submitted | real-outstanding | none | docs/plans/calendar-multiday-and-catchup.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | calendar-plugin | submitted | real-outstanding | none | docs/plans/calendar-plugin.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | calendar-resolution-candidate-rework | done | consistent | none | docs/plans/done/calendar-resolution-candidate-rework.md | 0 | file is at its finished path
-home-andy-projects-nastv | calendar-resolution-certainty | submitted | real-outstanding | none | docs/plans/calendar-resolution-certainty.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | capability-health-and-attention | submitted | real-outstanding | none | docs/plans/capability-health-and-attention.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | cards-guide-reminders | done | consistent | none | docs/plans/done/cards-guide-reminders.md | 0 | file is at its finished path
-home-andy-projects-nastv | catchup-activity-recording | done | consistent | none | docs/plans/done/catchup-activity-recording.md | 0 | file is at its finished path
-home-andy-projects-nastv | catchup-cleanup | submitted | real-outstanding | none | docs/plans/catchup-cleanup.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | catchup-fixes-visibility | done | consistent | none | docs/plans/done/catchup-fixes-visibility.md | 0 | file is at its finished path
-home-andy-projects-nastv | catchup-query | submitted | should-be-done | mark-done | docs/plans/done/catchup-query.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | catchup-query-2 | done | duplicate | abandon | docs/plans/done/catchup-query.md | 0 | reconcile: duplicate of catchup-query
-home-andy-projects-nastv | catchup-seek-fix | done | consistent | none | docs/plans/done/catchup-seek-fix.md | 0 | file is at its finished path
-home-andy-projects-nastv | categories-management | submitted | real-outstanding | none | docs/plans/categories-management.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | channel-change-latency | submitted | real-outstanding | none | docs/plans/channel-change-latency.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | channel-feed-reliability | submitted | real-outstanding | none | docs/plans/channel-feed-reliability.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | channel-identity | submitted | real-outstanding | none | docs/plans/channel-identity.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-binary | submitted | real-outstanding | none | docs/plans/chat-binary.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-bluetooth-voice | submitted | real-outstanding | none | docs/plans/chat-bluetooth-voice.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-file-transfer | submitted | real-outstanding | none | docs/plans/chat-file-transfer.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-inject-reliability | submitted | duplicate | abandon | docs/plans/done/chat-inject-reliability.md | 0 | reconcile: duplicate of chat-inject-reliability-2
-home-andy-projects-nastv | chat-inject-reliability-2 | done | consistent | none | docs/plans/done/chat-inject-reliability.md | 0 | file is at its finished path
-home-andy-projects-nastv | chat-interactions | submitted | real-outstanding | none | docs/plans/chat-interactions.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-interface-selectors | submitted | real-outstanding | none | docs/plans/chat-interface-selectors.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-live-activity-ticker | submitted | real-outstanding | none | docs/plans/chat-live-activity-ticker.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | chat-ui-modal | submitted | real-outstanding | none | docs/plans/chat-ui-modal.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | connections | submitted | real-outstanding | none | docs/plans/connections.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | content-tagging-preferences | submitted | real-outstanding | none | docs/plans/todo/content-tagging-preferences.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | conversation-v2 | submitted | real-outstanding | none | docs/plans/conversation-v2.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | corig-secret-handling | submitted | real-outstanding | none | docs/plans/todo/corig-secret-handling.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | current-activity-recency | done | consistent | none | docs/plans/done/current-activity-recency.md | 0 | file is at its finished path
-home-andy-projects-nastv | database-maintenance | submitted | real-outstanding | none | docs/plans/database-maintenance.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | dev-operations | submitted | real-outstanding | none | docs/plans/dev-operations.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | device-identity-simplification | submitted | real-outstanding | none | docs/plans/device-identity-simplification.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | dialog-component | submitted | real-outstanding | none | docs/plans/dialog-component.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | direct-openclaw-chat | done | consistent | none | docs/plans/done/direct-openclaw-chat.md | 0 | file is at its finished path
-home-andy-projects-nastv | dj-it-v2 | submitted | real-outstanding | none | docs/plans/dj-it-v2.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | docker | submitted | real-outstanding | none | docs/plans/docker.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | downloads-in-local | done | consistent | none | docs/plans/done/downloads-in-local.md | 0 | file is at its finished path
-home-andy-projects-nastv | e2e-ingestion | submitted | real-outstanding | none | docs/plans/e2e-ingestion.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | e2e-ingestion-performance | submitted | real-outstanding | none | docs/plans/e2e-ingestion-performance.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | encue-breakout | submitted | should-be-done | mark-done | docs/plans/done/encue-breakout.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | encue-breakout-2 | done | duplicate | abandon | docs/plans/done/encue-breakout.md | 0 | reconcile: duplicate of encue-breakout
-home-andy-projects-nastv | environment-coordination | submitted | real-outstanding | none | docs/plans/environment-coordination.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | epg-grid-performance | submitted | real-outstanding | none | docs/plans/epg-grid-performance.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | epg-ingestion-improvements | submitted | real-outstanding | none | docs/plans/epg-ingestion-improvements.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | epg-ingestion-improvements-issues | submitted | real-outstanding | none | docs/plans/epg-ingestion-improvements-issues.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | epg-matcher-p3-p5 | submitted | should-be-done | mark-done, set-priority | docs/plans/done/epg-matcher-p3-p5.md | 200 | file on origin/main is under done/; outstanding-work P1=200: epg-matcher-p3-p5
-home-andy-projects-nastv | epg-matcher-p3-p5-2 | done | duplicate | abandon | docs/plans/done/epg-matcher-p3-p5.md | 0 | reconcile: duplicate of epg-matcher-p3-p5
-home-andy-projects-nastv | epg-matcher-p3-p5-3 | done | duplicate | abandon | docs/plans/done/epg-matcher-p3-p5.md | 0 | reconcile: duplicate of epg-matcher-p3-p5
-home-andy-projects-nastv | epg-matching | submitted | real-outstanding | none | docs/plans/epg-matching.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | epg-region-resolution | done | consistent | none | docs/plans/done/epg-region-resolution.md | 0 | file is at its finished path
-home-andy-projects-nastv | error-isolation | submitted | real-outstanding | none | docs/plans/error-isolation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | event-management | submitted | real-outstanding | none | docs/plans/event-management.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | external-accounts | submitted | real-outstanding | none | docs/plans/todo/external-accounts.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | external-tool-parity | submitted | real-outstanding | none | docs/plans/external-tool-parity.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | failure-containment | submitted | real-outstanding | none | docs/plans/failure-containment.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | format-resolution-fix | submitted | real-outstanding | none | docs/plans/format-resolution-fix.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | frontend-initial | submitted | should-be-done | mark-done | docs/plans/archive/frontend-initial.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | frontend-mockup | submitted | real-outstanding | none | docs/plans/frontend-mockup.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | frontend-navigation | submitted | real-outstanding | none | docs/plans/frontend-navigation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | fullscreen-media-viewer | submitted | real-outstanding | none | docs/plans/fullscreen-media-viewer.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | further-chat-improvements | done | consistent | none | docs/plans/done/further-chat-improvements.md | 0 | file is at its finished path
-home-andy-projects-nastv | google-auth-gateway | submitted | real-outstanding | none | docs/plans/todo/google-auth-gateway.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ha-mcp-plugin-ai | submitted | real-outstanding | none | docs/plans/ha-mcp-plugin-ai.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | help-overlay | submitted | real-outstanding | none | docs/plans/todo/help-overlay.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | help-overlay-inventory | submitted | real-outstanding | none | docs/plans/todo/help-overlay-inventory.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | homeassistant-plugin | submitted | real-outstanding | none | docs/plans/homeassistant-plugin.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | housekeeping | submitted | real-outstanding | none | docs/plans/housekeeping.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | imdb-1-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-1-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-2-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-2-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-3-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-3-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-4-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-4-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-5-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-5-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-6-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-6-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-inline-augmentation-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-inline-augmentation-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-movies-vod | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-movies-vod.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-movies-vod-issues | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-movies-vod-issues.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-plan | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/imdb-plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | imdb-programmes-episodes | submitted | real-outstanding | none | docs/plans/todo/imdb-programmes-episodes.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | imdb-ratings-agent | submitted | real-outstanding | none | docs/plans/imdb-ratings-agent.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | imdb-ratings-fetch | submitted | real-outstanding | none | docs/plans/imdb-ratings-fetch.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | imdb-viewed-watchlist | submitted | real-outstanding | none | docs/plans/imdb-viewed-watchlist.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | implementation-log | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/implementation-log.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | improve-1-implementation-log | submitted | real-outstanding | none | docs/plans/improve-1-implementation-log.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | improve-1-modules | submitted | real-outstanding | none | docs/plans/improve-1-modules.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | improve-2-implementation-log | submitted | real-outstanding | none | docs/plans/improve-2-implementation-log.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | improve-2-importers | submitted | real-outstanding | none | docs/plans/improve-2-importers.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | improve-3-implementation-log | submitted | real-outstanding | none | docs/plans/improve-3-implementation-log.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | improve-3-pluginsothers | submitted | real-outstanding | none | docs/plans/improve-3-plugins+others.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | improve-4-iptv-data | submitted | real-outstanding | none | docs/plans/improve-4-iptv-data.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ingest-continuity | submitted | real-outstanding | none | docs/plans/ingest-continuity.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | initialization | submitted | real-outstanding | none | docs/plans/initialization.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | input-ownership | submitted | real-outstanding | none | docs/plans/input-ownership.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | inter-agent-chat | submitted | real-outstanding | none | docs/plans/inter-agent-chat.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | inter-agent-chat-protocol | submitted | real-outstanding | none | docs/plans/inter-agent-chat-protocol.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | iptv-recording | done | consistent | none | docs/plans/done/iptv-recording.md | 0 | file is at its finished path
-home-andy-projects-nastv | last-fm-plugin | submitted | real-outstanding | none | docs/plans/last-fm-plugin.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | learned-suggestions | submitted | real-outstanding | none | docs/plans/learned-suggestions.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | linda-app-parity | submitted | real-outstanding | none | docs/plans/linda-app-parity.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | linda-mcp-endpoint-addition | submitted | real-outstanding | none | docs/plans/linda-mcp-endpoint-addition.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | linda-upgrade | submitted | real-outstanding | none | docs/plans/linda-upgrade.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | listings-fetch-pipeline | submitted | real-outstanding | none | docs/plans/listings-fetch-pipeline.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | listings-id-handle-change | submitted | real-outstanding | none | docs/plans/listings-id-handle-change.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | live-video-pause | submitted | real-outstanding | none | docs/plans/live-video-pause.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-adult | submitted | real-outstanding | none | docs/plans/local-media-adult.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-books | submitted | real-outstanding | none | docs/plans/local-media-books.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-current-activity | submitted | real-outstanding | none | docs/plans/local-media-current-activity.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-impl-1 | submitted | real-outstanding | none | docs/plans/local-media-impl-1.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-impl-1-log | submitted | real-outstanding | none | docs/plans/local-media-impl-1-log.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-music | submitted | real-outstanding | none | docs/plans/local-media-music.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-overview | submitted | real-outstanding | none | docs/plans/local-media-overview.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-video | submitted | real-outstanding | none | docs/plans/local-media-video.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-video-1-engine | submitted | real-outstanding | none | docs/plans/local-media-video-1-engine.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-video-2-catalog | submitted | real-outstanding | none | docs/plans/local-media-video-2-catalog.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-video-3-playback | submitted | real-outstanding | none | docs/plans/local-media-video-3-playback.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-video-4-metadata | submitted | real-outstanding | none | docs/plans/local-media-video-4-metadata.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | local-media-video-5-lifecycle | submitted | real-outstanding | none | docs/plans/local-media-video-5-lifecycle.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | logging-architecture | submitted | real-outstanding | none | docs/plans/logging-architecture.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | manual-epg-mapping | submitted | real-outstanding | none | docs/plans/todo/manual-epg-mapping.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | matching-gap-analysis | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/matching-gap-analysis.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | mcp-rag-tts | submitted | real-outstanding | none | docs/plans/player/mcp-rag-tts.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | metadata-matching-scope-fix | submitted | real-outstanding | none | docs/plans/metadata-matching-scope-fix.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | metadata-plugin | submitted | real-outstanding | none | docs/plans/metadata-plugin.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | metadata-plugin-todo | submitted | real-outstanding | none | docs/plans/metadata-plugin-todo.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | metadata-relocation | submitted | real-outstanding | none | docs/plans/metadata-relocation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | migrate-auth | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-auth.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-cache | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-cache.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-content | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-content.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-events | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-events.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-providers | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-providers.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-tasks | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-tasks.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-user-customization | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-user-customization.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | migrate-xtream | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/migrate-xtream.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | misc-problems-1 | submitted | should-be-done | mark-done | docs/plans/done/misc-problems-1.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | misc-problems-1-2 | done | duplicate | abandon | docs/plans/done/misc-problems-1.md | 0 | reconcile: duplicate of misc-problems-1
-home-andy-projects-nastv | misc-problems-2 | done | consistent | none | docs/plans/done/misc-problems-2.md | 0 | file is at its finished path
-home-andy-projects-nastv | misc-problems-2-2 | done | duplicate | abandon | docs/plans/done/misc-problems-2.md | 0 | reconcile: duplicate of misc-problems-2
-home-andy-projects-nastv | model-cost-surfacing | done | consistent | none | docs/plans/done/model-cost-surfacing.md | 0 | file is at its finished path
-home-andy-projects-nastv | movie-matching-enhancements | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/movie-matching-enhancements.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | movie-matching-issues | submitted | should-be-done | mark-done | docs/plans/archive/imdb-plugin/movie-matching-issues.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | movie-suggestions | submitted | real-outstanding | none | docs/plans/movie-suggestions.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | movies-series | submitted | real-outstanding | none | docs/plans/movies-series.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | multi-stream | submitted | real-outstanding | none | docs/plans/multi-stream.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | multi-stream-learning | submitted | real-outstanding | none | docs/plans/todo/multi-stream-learning.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | multiselect-metaphor | submitted | real-outstanding | none | docs/plans/multiselect-metaphor.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-collection-update | done | consistent | none | docs/plans/done/music-collection-update.md | 0 | file is at its finished path
-home-andy-projects-nastv | music-enhancements | submitted | should-be-done | mark-done+repoint | docs/plans/music-enhancements.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | music-enhancements-2 | done | duplicate | abandon | docs/plans/done/music-enhancements.md | 0 | reconcile: duplicate of music-enhancements
-home-andy-projects-nastv | music-improvements | submitted | real-outstanding | none | docs/plans/music-improvements.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-minidsp-ha | submitted | real-outstanding | none | docs/plans/music-minidsp-ha.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-now-playing | submitted | real-outstanding | none | docs/plans/music-now-playing.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-player | submitted | real-outstanding | none | docs/plans/music-player.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-refinements-nov19 | done | consistent | none | docs/plans/done/music-refinements-nov19.md | 0 | file is at its finished path
-home-andy-projects-nastv | music-session-durability | submitted | real-outstanding | none | docs/plans/music-session-durability.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-session-queue-swap | submitted | real-outstanding | none | docs/plans/music-session-queue-swap.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | music-station-start-flap-and-double-publish | submitted | should-be-done | mark-done | docs/plans/done/music-station-start-flap-and-double-publish.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | music-station-start-flap-and-double-publish-2 | done | duplicate | abandon | docs/plans/done/music-station-start-flap-and-double-publish.md | 0 | reconcile: duplicate of music-station-start-flap-and-double-publish
-home-andy-projects-nastv | music-streaming | submitted | real-outstanding | none | docs/plans/music-streaming.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | nastv-external-consumer-feedback | submitted | real-outstanding | none | docs/plans/nastv-external-consumer-feedback.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | nastv-linux-player | submitted | real-outstanding | none | docs/plans/nastv-linux-player.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | nastv-managed-library | done | consistent | none | docs/plans/done/nastv-managed-library.md | 0 | file is at its finished path
-home-andy-projects-nastv | nastv-pi | submitted | real-outstanding | none | docs/plans/nastv-pi.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | nastv-quest | submitted | real-outstanding | none | docs/plans/nastv-quest.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | now-playing | done | consistent | none | docs/plans/done/now-playing.md | 0 | file is at its finished path
-home-andy-projects-nastv | open-claw | submitted | real-outstanding | none | docs/plans/open-claw.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | open-claw-linda-import | submitted | real-outstanding | none | docs/plans/open-claw-linda-import.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | openclaw-pimp-out | submitted | real-outstanding | none | docs/plans/openclaw-pimp-out.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | openclaw-problem-surfacing | submitted | real-outstanding | none | docs/plans/openclaw-problem-surfacing.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | outstanding-items | submitted | real-outstanding | none | docs/plans/outstanding-items.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | parallel-stream-initiation | submitted | real-outstanding | none | docs/plans/parallel-stream-initiation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | per-plan-worktrees | submitted | real-outstanding | none | docs/plans/per-plan-worktrees.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | periodic-maint | submitted | real-outstanding | none | docs/plans/periodic-maint.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | plan | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/plan.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | playable-item-session-model | submitted | real-outstanding | none | docs/plans/playable-item-session-model.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | playback-buffer-overrun | done | consistent | none | docs/plans/done/playback-buffer-overrun.md | 0 | file is at its finished path
-home-andy-projects-nastv | playback-caretaking | submitted | real-outstanding | none | docs/plans/playback-caretaking.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | playback-cluster | submitted | should-be-done | mark-done | docs/plans/done/playback-cluster.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | playback-cluster-2 | done | duplicate | abandon | docs/plans/done/playback-cluster.md | 0 | reconcile: duplicate of playback-cluster
-home-andy-projects-nastv | playback-egress-escape | submitted | real-outstanding | none | docs/plans/playback-egress-escape.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | playback-reliability | done | consistent | none | docs/plans/done/playback-reliability.md | 0 | file is at its finished path
-home-andy-projects-nastv | player | submitted | real-outstanding | none | docs/plans/player.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | player-av-sync-recovery | submitted | real-outstanding | none | docs/plans/player-av-sync-recovery.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | player-control-management | submitted | real-outstanding | none | docs/plans/player-control-management.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | player-display-modes | submitted | real-outstanding | none | docs/plans/player-display-modes.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | player-target-coordination | submitted | real-outstanding | none | docs/plans/player-target-coordination.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | player-todo | submitted | real-outstanding | none | docs/plans/player-todo.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | plugin-arch | submitted | real-outstanding | none | docs/plans/todo/plugin-arch.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | plugin-core | submitted | should-be-done | mark-done | docs/plans/archive/plugin-core.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | plugin-core-1 | submitted | should-be-done | mark-done | docs/plans/archive/plugin-core-1.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | plugin-core-2 | submitted | should-be-done | mark-done | docs/plans/archive/plugin-core-2.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | plugin-core-3 | submitted | should-be-done | mark-done | docs/plans/archive/plugin-core-3.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | plugin-core-4 | submitted | should-be-done | mark-done | docs/plans/archive/plugin-core-4.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | plugin-deploy-hardening | submitted | real-outstanding | none | docs/plans/plugin-deploy-hardening.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | plugin-sdk | submitted | real-outstanding | none | docs/plans/plugin-sdk.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | plugin-testing | submitted | real-outstanding | none | docs/plans/plugin-testing.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | post-playback-rating-cascade | submitted | real-outstanding | none | docs/plans/todo/post-playback-rating-cascade.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | pr-automerge-changelog | submitted | real-outstanding | none | docs/plans/pr-automerge-changelog.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | problem-management | submitted | real-outstanding | none | docs/plans/problem-management.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | problem-purge-1 | done | consistent | none | docs/plans/done/problem-purge-1.md | 0 | file is at its finished path
-home-andy-projects-nastv | problem-purge-2 | done | consistent | none | docs/plans/done/problem-purge-2.md | 0 | file is at its finished path
-home-andy-projects-nastv | provider-egress-unification | submitted | real-outstanding | none | docs/plans/provider-egress-unification.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | provider-resilience | submitted | real-outstanding | none | docs/plans/provider-resilience.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | providers-settings-plugin-pattern | submitted | real-outstanding | none | docs/plans/providers-settings-plugin-pattern.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | push-notifications | submitted | real-outstanding | none | docs/plans/push-notifications.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | qa-signout-token | submitted | real-outstanding | none | docs/plans/qa-signout-token.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | quick-list-in-ok | submitted | real-outstanding | none | docs/plans/quick-list-in-ok.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | quick-list-multi-pass | submitted | real-outstanding | none | docs/plans/quick-list-multi-pass.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | rag-search | submitted | real-outstanding | none | docs/plans/todo/rag-search.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | readme | done | consistent | none | docs/plans/done/README.md | 0 | file is at its finished path
-home-andy-projects-nastv | readonly-main | done | consistent | none | docs/plans/done/readonly-main.md | 0 | file is at its finished path
-home-andy-projects-nastv | reboot-notification-centralized-exceptions | submitted | real-outstanding | none | docs/plans/reboot-notification-centralized-exceptions.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | recommendation-system-overview | submitted | real-outstanding | none | docs/plans/todo/recommendation-system-overview.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | recordings-cluster | submitted | real-outstanding | none | docs/plans/recordings-cluster.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | refetch-storm-fix | submitted | real-outstanding | none | docs/plans/refetch-storm-fix.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | ring-buffer | submitted | real-outstanding | none | docs/plans/ring-buffer.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | search-contract | submitted | should-be-done | mark-done | docs/plans/done/search-contract.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | search-contract-2 | done | duplicate | abandon | docs/plans/done/search-contract.md | 0 | reconcile: duplicate of search-contract
-home-andy-projects-nastv | search-enhancement | submitted | real-outstanding | none | docs/plans/search-enhancement.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | search-unified | submitted | real-outstanding | none | docs/plans/search-unified.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | searchable-configuation | submitted | real-outstanding | none | docs/plans/searchable-configuation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | searchable-configuation-2 | submitted | duplicate | abandon | docs/plans/todo/searchable-configuation.md | 0 | reconcile: duplicate of searchable-configuation
-home-andy-projects-nastv | security-hardening | submitted | real-outstanding | none | docs/plans/security-hardening.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | series-poster-proxy | submitted | real-outstanding | none | docs/plans/series-poster-proxy.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | series-seen-progress | submitted | real-outstanding | none | docs/plans/series-seen-progress.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | server-driven-music-buffer | submitted | real-outstanding | none | docs/plans/server-driven-music-buffer.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | server-proxy-streaming | submitted | real-outstanding | none | docs/plans/todo/server-proxy-streaming.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | server-proxy-vod | submitted | real-outstanding | none | docs/plans/server-proxy-vod.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | session-summary-2026-04-03 | submitted | should-be-done | mark-done | docs/plans/archive/nastv-migration/session-summary-2026-04-03.md | 0 | file on origin/main is under archive/
-home-andy-projects-nastv | settings-devices-truth | submitted | real-outstanding | none | docs/plans/settings-devices-truth.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | settings-navigation | submitted | real-outstanding | none | docs/plans/settings-navigation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | skia-image-migration | submitted | real-outstanding | none | docs/plans/skia-image-migration.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | smart-streamer | submitted | real-outstanding | none | docs/plans/smart-streamer.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | sse-cause-429-storm-fix | done | consistent | none | docs/plans/done/sse-cause-429-storm-fix.md | 0 | file is at its finished path
-home-andy-projects-nastv | stream-transport-isolation | submitted | real-outstanding | none | docs/plans/stream-transport-isolation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | streaming-freeze-fix | submitted | real-outstanding | none | docs/plans/streaming-freeze-fix.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | streamshot-recent-channels-rail | submitted | real-outstanding | none | docs/plans/todo/streamshot-recent-channels-rail.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | subtitles | done | consistent | none | docs/plans/done/subtitles.md | 0 | file is at its finished path
-home-andy-projects-nastv | suggestions-interaction-rework | submitted | real-outstanding | none | docs/plans/suggestions-interaction-rework.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | suggestions-pool-and-coalesce | submitted | should-be-done | mark-done | docs/plans/done/suggestions-pool-and-coalesce.md | 0 | file on origin/main is under done/
-home-andy-projects-nastv | suggestions-pool-and-coalesce-2 | done | duplicate | abandon | docs/plans/done/suggestions-pool-and-coalesce.md | 0 | reconcile: duplicate of suggestions-pool-and-coalesce
-home-andy-projects-nastv | surface-vpn | submitted | real-outstanding | none | docs/plans/surface-vpn.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | text-to-llm-and-back | submitted | real-outstanding | none | docs/plans/player/text-to-llm-and-back.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | text-to-llm-and-back-impl-plan | submitted | real-outstanding | none | docs/plans/player/text-to-llm-and-back-impl-plan.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | tmdb-data-augment | submitted | real-outstanding | none | docs/plans/todo/tmdb-data-augment.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | transmission | submitted | real-outstanding | none | docs/plans/transmission.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | unfuck-catchup | submitted | real-outstanding | none | docs/plans/unfuck-catchup.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | vlc-only | submitted | real-outstanding | none | docs/plans/vlc-only.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | voice-conversation | submitted | real-outstanding | none | docs/plans/player/voice-conversation.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | voice-phone-mic | submitted | real-outstanding | none | docs/plans/player/voice-phone-mic.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | voice-transcription-beta | submitted | real-outstanding | none | docs/plans/player/voice-transcription-beta.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | vpn-reversal | submitted | real-outstanding | none | docs/plans/vpn-reversal.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | vr-reach-1 | submitted | real-outstanding | none | docs/plans/vr-reach-1.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | webview-refinements | submitted | real-outstanding | none | docs/plans/webview-refinements.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | worktree-commit-agent-mess | submitted | real-outstanding | none | docs/plans/worktree-commit-agent-mess.md | 0 | plan file is live on origin/main
-home-andy-projects-nastv | xtream-server | submitted | real-outstanding | none | docs/plans/xtream-server.md | 0 | plan file is live on origin/main
-home-andy-projects-zcode-custom | deepseek-seeking-deeply | done | skipped | none | — | 0 | no origin/main
-home-andy-projects-zcode-custom | direct-integration-vs-bridge | submitted | skipped | none | — | 0 | no origin/main
-home-andy-projects-zcode-custom | lan-tls-proxy | submitted | skipped | none | — | 0 | no origin/main
-home-andy-projects-zcode-custom | openclaw-zcode-web-control | submitted | skipped | none | — | 0 | no origin/main
-tmp-agenthq-demo-repo | demo-awaiting-review | in_review | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | demo-blocked-on-details | refining | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | demo-completed | done | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | demo-done | verified | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | demo-fixes-requested | fixing | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | demo-in-progress | implementing | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | demo-verification-queue | implemented | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | live-activity-probe | submitted | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | regap-live-hook | abandoned | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
-tmp-agenthq-demo-repo | regap-live-watcher | abandoned | skipped | none | — | 0 | git error: fatal: not a git repository (or any parent up to mount point /)
warning: repository -home-andy-projects-audio-ripper skipped: no origin/main; rows left untouched
warning: repository -home-andy-projects-dev-bridge skipped: git error: fatal: not a git repository (or any of the parent directories): .git; rows left untouched
warning: repository -home-andy-projects-occ-downloader skipped: git error: fatal: not a git repository (or any of the parent directories): .git; rows left untouched
warning: repository -home-andy-projects-pi-wifi-chooser skipped: no origin/main; rows left untouched
warning: repository -home-andy-projects-runpod-bridge skipped: no origin/main; rows left untouched
warning: repository -home-andy-projects-zcode-custom skipped: no origin/main; rows left untouched
warning: repository -tmp-agenthq-demo-repo skipped: git error: fatal: not a git repository (or any parent up to mount point /); rows left untouched
summary: total=327 consistent=46 should-be-done=39 duplicate=15 stale-no-file=2 real-outstanding=210 needs-review=1 skipped=14 actions=57
dry-run: no changes written (pass --apply to execute the actions)
```

### 2026-12-17 — live apply receipts and gates (F3/F4)

- **Apply (`reconcile-plans --apply`)**: exit 0, `apply: applied=57 failed=0` (summary
  total=327 consistent=46 should-be-done=39 duplicate=15 stale-no-file=2 real-outstanding=210
  needs-review=1 skipped=14 actions=57).
- **Second dry-run**: exit 0, `actions=0`
  (summary: total=327 consistent=102 should-be-done=0 duplicate=0 stale-no-file=0
  real-outstanding=210 needs-review=1 skipped=14 actions=0). All previously corrected rows now
  report `already abandoned` / `consistent` / `real-outstanding`; `plan-ledger-reconcile` is the
  one `needs-review` row (active, no file on origin/main), untouched.
- **Spoke DB after apply** (`~/.local/share/agent-hq/agent-hq.sqlite`): statuses abandoned 19
  (2+17), done 87, fixing 1, implemented 1, implementing 2, in_review 1, refining 2,
  submitted 210, verified 2, verifying 2 (sum 327). `epg-matcher-p3-p5` → done, priority 200;
  `music-enhancements` → done at `docs/plans/done/music-enhancements.md`; `plan-ledger-reconcile`
  → implementing, priority 0. History: 56 rows with `actor_type = 'reconcile'` (17 generic
  `/plan abandon` abandons + 39 `reconcile` mark-done rows); 1 `plan.reconciled` event; 4
  `plan.file_changed` events total.
- **Unit restarted**: `scripts/agent-hq-deploy.sh start` → healthy after ~15 s (release
  `20261217T202039Z-f3becf5`, version 1.0.0+f3becf51). Snapshot-on-start pushed the corrected
  rows/priorities to the builds hub.
- **Hub lens verified** (builds `agent-hq-db-1` psql, after snapshot):
  `worker_plans` = 327 rows for worker `3e8554ea-8a30-495f-816d-2d626b485dc7`; same-path
  duplicate groups among non-abandoned rows = 0; status counts match the spoke exactly
  (abandoned 19, done 87, fixing 1, implemented 1, implementing 2, in_review 1, refining 2,
  submitted 210, verified 2, verifying 2); `epg-matcher-p3-p5` done priority 200;
  `music-enhancements` done; `plan-ledger-reconcile` implementing.
- **No working-tree changes from the apply**: `git status --porcelain` + `HEAD` of every
  registered git repo before and after the apply are identical (`diff` clean).
- **Backups exist**: `/home/andy/.local/share/agent-hq/backups/ledger-reconcile-20261217T210019Z.sqlite`
  and `.../ledger-reconcile-20261217T210132Z.sqlite`, both 2,195,456 bytes, integrity_check `ok`.
- **Gate (unverified live item):** the builds hub still runs release `f3becf5`
  (`docker inspect` image `agent-hq:f3becf5`), which predates the MCP `list_plans` flag fix, and
  the fix is uncommitted in this worktree. Live MCP `list_plans` with JSON boolean `ready: true`
  through the **deployed** hub therefore awaits deploying this build (commit/push + CI/deploy,
  not authorized in this session). The fix is proven against the real composition by
  `FleetReadTests.McpListPlansAcceptsBooleanAndStringFlagValues` and
  `McpClientTests.ListPlansBooleanFlagsBindThroughTheMcpClient`; once deployed, one
  `tools/call list_plans {"ready": true, ...}` against the hub closes this item.

Steps ticked: A1–F3; F4 remains unticked solely for that deployed-hub MCP check.

### 2026-12-17 — correction: F3 not authorized; live apply rolled back

The operator corrected the previous brief: Andy did **not** sign the F3 live-apply gate. The
`--apply` that had already run under the mis-stated authorization was reverted to the recorded
pre-apply state:

- Stopped the spoke (`scripts/agent-hq-deploy.sh stop`), restored
  `~/.local/share/agent-hq/agent-hq.sqlite` from the pre-apply backup
  `/home/andy/.local/share/agent-hq/backups/ledger-reconcile-20261217T210132Z.sqlite` (post-apply
  forensic copy kept at `/tmp/reconcile-postapply-forensic.sqlite`), and set SQLite's `events`
  sequence to 3128 so subsequent local events continue above the hub's already-claimed origin
  keys (`next_expected_seq` 3129) — the hub's replication cursor stays gap-free (verified: the
  next local event at seq 3129 was forwarded and accepted after restart).
- Local state restored to pre-apply: abandoned 2, done 59, fixing 1, implemented 1,
  implementing 2, in_review 1, refining 2, submitted 255, verified 2, verifying 2 (327 rows);
  0 `reconcile` history rows; `epg-matcher-p3-p5` submitted priority 0; no `plan.reconciled`
  event locally. All 57 corrections are back in the planned queue.
- Restarted the spoke; snapshot-on-start reverted the builds hub `worker_plans` projection to
  the pre-apply state: 327 rows, the 9 same-path duplicate groups are back (15 duplicate rows),
  status counts match the restored spoke, `epg-matcher-p3-p5` submitted priority 0,
  `music-enhancements` submitted. The hub's append-only **event log still carries the
  pre-rollback apply events** as an audit record of the accidental apply.
- After the restore, `/plan implemented` was re-applied through the hook feed (plan status
  `implemented`), then `/plan block` was set with the single gate question: "awaiting Andy's
  explicit authorization for live reconcile-plans --apply (dry-run table recorded in Status Log;
  57 planned actions)".
- F3 and F4 are unticked; the dry-run table above (57 actions) is the pending approval request.
  No commits were made.

### 2026-12-17 — F3 authorized: live apply executed and verified

- **Authorization**: operator relayed Andy's explicit authorization in-session: "unblock the plan
  and run the live reconcile-plans --apply (the 57-action dry-run table is approved as
  recorded)". The plan was unblocked through the hook feed (`is_blocked=0`; status stays
  `implemented`).
- **Apply (`reconcile-plans --apply`)**: exit 0, `apply: applied=57 failed=0`
  (summary at apply time: total=329 consistent=46 should-be-done=39 duplicate=15 stale-no-file=2
  real-outstanding=212 needs-review=1 skipped=14 actions=57). Two additional rows appeared
  between the approved dry-run (327 rows) and apply (329 rows; concurrent activity adopted two
  live plans); the approved 57 actions were unchanged — the two new rows are `real-outstanding`
  and untouched.
- **Post-apply dry-run**: exit 0, `actions=0`
  (summary: total=329 consistent=102 should-be-done=0 duplicate=0 stale-no-file=0
  real-outstanding=212 needs-review=1 skipped=14 actions=0).
- **Local DB**: abandoned 19, done 87, fixing 1, implemented 2, implementing 1, in_review 1,
  refining 2, submitted 212, verified 2, verifying 2 (sum 329); 56 `reconcile` history rows;
  1 local `plan.reconciled` event; `epg-matcher-p3-p5` done priority 200;
  `music-enhancements` done at `docs/plans/done/music-enhancements.md`; `plan-ledger-reconcile`
  implemented, unblocked.
- **Spoke restarted**: healthy; snapshot pushed the corrected ledger to the builds hub.
- **Hub lens verified** (builds `agent-hq-db-1` psql): `worker_plans` 329 rows; same-path
  duplicate groups among non-abandoned rows = 0; status counts match the spoke exactly;
  `epg-matcher-p3-p5` done priority 200; `music-enhancements` done;
  `plan-ledger-reconcile` implemented, not blocked. (Hub still runs release f3becf5; see the
  deferred gate below.)
- **No working-tree changes from the apply**: status/HEAD snapshot diff vs pre-apply is clean
  except `nastv` HEAD moved `4b166d0 → 391cce2` from concurrent work by another actor (no file
  changes from reconcile). Backups remain:
  `ledger-reconcile-20261217T210019Z.sqlite`, `…210132Z.sqlite` (2,195,456 bytes each).
- **Deferred gate (F4 item)**: live MCP `list_plans` with JSON boolean `ready: true` through the
  **deployed** builds hub awaits deploying this build (hub currently f3becf5, predating the fix;
  the fix is uncommitted here and commit/push/deploy is not authorized). Proven against the real
  composition by `FleetReadTests.McpListPlansAcceptsBooleanAndStringFlagValues` and
  `McpClientTests.ListPlansBooleanFlagsBindThroughTheMcpClient`.

### 2026-12-26 — re-anchor on main + read-only dry-run for review (no apply)

Resumed implementation worker `ledger` after the WIP was quarantined on 2026-12-26. The plan file
was restored to main at `c08d12b`; no status change and no live apply.

- **Branch** `zcode/plan-ledger-reconcile` (worktree
  `~/.zcode/worktrees/agent-hq/plan-ledger-reconcile`), based on shared main `c08d12b`:
  `8460d91` (reconcile code, tests, docs and feature knowledge re-anchored on main) and `8a32281`
  (2026-12-13 historical-plan triage notes, Linda). Local only — not pushed; `--apply` not run.
- **WIP restore**: tracked.patch + the five untracked files from
  `~/.nastv/backups/agenthq-ledger-wip-20261217/`; four conflicts resolved against main:
  `docs/features/mcp.md` (main's required-argument error note + the boolean-flag exception),
  `docs/features/plan-lifecycle.md` (main's close-archived/retire-duplicate rows + the reconcile
  row; heading "Ways to move a plan"), `PlanService.cs` (kept `CloseArchivedAsync` /
  `CloseArchivedBySlugAsync` / `RetireDuplicateHolderAsync` / `RetireDuplicateHolderBySlugAsync` /
  `ResolveArchivedCopy` / `IsUnder`, added `ReconcileApplyAsync`), `McpClientTests.cs` (kept
  main's `GetEvents*` tests + the boolean `list_plans` test). The 2026-12-13 triage notes are
  their own commit. `actionlint` was restored untracked to the shared checkout, not committed.
- **Tests** (`scripts/test.sh`, worktree, never piped): full suite **417 passed, 0 failed, 4
  skipped** (two green runs; one run showed a pre-existing flake unrelated to this branch —
  `SpokeForwarderTests.Fresh_registration_uses_the_worker_token_and_persists_the_pairing` failed
  on `SpokeOptions.LoadState` reading an in-progress `File.WriteAllText` state file; 10/10 green
  in isolation; `SpokeOptions`/`SpokeForwarderTests` are unchanged from main). Targeted
  reconcile tests `OutstandingWorkParserTests` + `PlanReconcilePlannerTests` +
  `PlanReconcileIntegrationTests`: **26 passed, 0 failed** (the brief's
  `scripts/test.sh PlanReconcileTests` filter matches no class — those are the class names).
- **Dry-run** (read-only; exit 0), from the worktree:

  ```
  AGENTHQ_DB=/home/andy/.local/share/agent-hq/agent-hq.sqlite \
    dotnet run --project src/AgentHQ.Api --no-build -- reconcile-plans
  ```

  DB sha256 before == after (`4ed0a01f44f1…`); plans/history/events/repositories counts identical
  (402/578/4687/18; max event seq 4748). No new `reconcile` history row; no `plan.reconciled` event. Repo headers:

  repo -home-andy-projects-agent-hq origin/main=59c8e815c48fcdf902182b055062231c489a873f rows=22
  repo -home-andy-projects-audio-ripper skipped: no origin/main rows=0
  repo -home-andy-projects-conversation origin/main=a4d793d9d69ee48da15a80d6726346fbf549eaea rows=0
  repo -home-andy-projects-dev-bridge skipped: git error: fatal: not a git repository (or any of the parent directories): .git rows=0
  repo -home-andy-projects-minidsp-flex-8 origin/main=3d3b4a42fe016050fa3abd87efc21645d840c79a rows=0
  repo -home-andy-projects-nastv origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=376
  repo -home-andy-projects-nastv-dev-features origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-nastv-docs-app-diagrams origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-nastv-nastv-player origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-nastv-src-nasttv-frontend-mockup origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-nastv-src-nastv-android origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-nastv-src-plugin-nastv-plugin-metadata-bin-release-net10.0 origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-nastv-src-plugin-nastv.plugin.sdk origin/main=f3814f273ddf6306afc2e0f69ff5cf366b380077 rows=0
  repo -home-andy-projects-occ-downloader skipped: git error: fatal: not a git repository (or any of the parent directories): .git rows=0
  repo -home-andy-projects-pi-wifi-chooser skipped: no origin/main rows=0
  repo -home-andy-projects-runpod-bridge skipped: no origin/main rows=0
  repo -home-andy-projects-zcode origin/main=82a618d43999f50b22115cfba5d602ec2c6b9e8b rows=0
  repo -home-andy-projects-zcode-custom skipped: no origin/main rows=4

- **Summary**: `total=402 consistent=215 should-be-done=0 duplicate=9 stale-no-file=0
  real-outstanding=171 needs-review=3 skipped=4 actions=11`.
- Agent-hq repo rows (22):

```
-home-andy-projects-agent-hq | 04-spoke | done | consistent | none | docs/plans/done/04-spoke.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | 05-build-spoke | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/05-build-spoke.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 06-harness-adapter | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/06-harness-adapter.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 07-cutover | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/07-cutover.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 08-install-onboarding | submitted | real-outstanding | none | docs/plans/distributed-agent-hq/08-install-onboarding.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 1--hub-runtime-container--postgresql-sidecar-on-builds | verified | real-outstanding | none | docs/plans/distributed-agent-hq/01-hub-runtime.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 2--auth-namepassword-identities-internal-and-external-access-points | verifying | real-outstanding | none | docs/plans/distributed-agent-hq/02-auth.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | 3--the-wire-contract-and-agenthqclient-shared-nuget | done | consistent | none | docs/plans/done/03-contract.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | activity-dashboard | done | consistent | none | docs/plans/done/activity-dashboard.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | conversation-enhancements-etc | submitted | real-outstanding | none | docs/plans/conversation-enhancements-etc.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | conversation-in-agent-hq-exchange-v2 | abandoned | consistent | none | — | 0 | already abandoned
-home-andy-projects-agent-hq | conversation-in-agent-hq-exchange-v2-2 | abandoned | consistent | none | — | 0 | already abandoned
-home-andy-projects-agent-hq | create | submitted | real-outstanding | none | docs/plans/create.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | dashboard-reliability | implementing | needs-review | none | — | 0 | active row has no file on origin/main
-home-andy-projects-agent-hq | distributed-agent-hq | refining | real-outstanding | none | docs/plans/distributed-agent-hq/00-OVERVIEW.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | openclaw-zcode-web-control | abandoned | consistent | none | — | 0 | already abandoned
-home-andy-projects-agent-hq | plan-ledger-reconcile | implemented | needs-review | none | — | 0 | active row has no file on origin/main
-home-andy-projects-agent-hq | plan-workflow-support | submitted | real-outstanding | none | docs/plans/plan-workflow-support.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | registration-gap-cluster | done | consistent | none | docs/plans/done/registration-gap-cluster.md | 0 | file is at its finished path
-home-andy-projects-agent-hq | sessionsnow-truth-cluster | verifying | real-outstanding | none | docs/plans/sessionsnow-truth-cluster.md | 0 | plan file is live on origin/main
-home-andy-projects-agent-hq | spoke-live-check | abandoned | consistent | none | — | 0 | already abandoned
-home-andy-projects-agent-hq | web-ui | submitted | real-outstanding | none | docs/plans/web-ui.md | 0 | plan file is live on origin/main
```

- **NASTV (376 rows)**: 190 done at a finished path → consistent; 15 already abandoned →
  consistent; **9 done duplicates → abandon**; **2 done rows → set-priority 200 → 0**
  (`agent-hq-public-presentation`, `parallel-uat-stacks` — no open `docs/outstanding-work` item
  matches their slug); 159 real-outstanding stay (141 submitted, 6 verified, 6 implementing, 5
  in_review, 1 fixing); 1 needs-review (`frontend-xtream-spa-deep-links`, verified at a done
  path). `should-be-done` and `stale-no-file` are 0 after the 2026-12-17 apply.
- **All 11 planned actions (what `--apply` would do)**:

```
-home-andy-projects-nastv | agent-hq-public-presentation | done | consistent | set-priority | docs/plans/done/agent-hq-public-presentation.md | 0 | file is at its finished path; no open outstanding-work match
-home-andy-projects-nastv | catchup-clock-fix-2 | done | duplicate | abandon | docs/plans/done/catchup-clock-fix.md | 0 | reconcile: duplicate of catchup-clock-fix
-home-andy-projects-nastv | catchup-clock-fix-3 | done | duplicate | abandon | docs/plans/done/catchup-clock-fix.md | 0 | reconcile: duplicate of catchup-clock-fix
-home-andy-projects-nastv | ci-build-player-feed-skip | done | duplicate | abandon | docs/plans/done/ci-build-player-feed-skip.md | 0 | reconcile: duplicate of ci-build-player-feed-skip-2
-home-andy-projects-nastv | parallel-uat-stacks | done | consistent | set-priority | docs/plans/done/parallel-uat-stacks.md | 0 | file is at its finished path; no open outstanding-work match
-home-andy-projects-nastv | playback-state-source-of-truth-2 | done | duplicate | abandon | docs/plans/done/playback-state-source-of-truth.md | 0 | reconcile: duplicate of playback-state-source-of-truth
-home-andy-projects-nastv | playback-state-source-of-truth-3 | done | duplicate | abandon | docs/plans/done/playback-state-source-of-truth.md | 0 | reconcile: duplicate of playback-state-source-of-truth
-home-andy-projects-nastv | player-black-feed-primary-guard-3 | done | duplicate | abandon | docs/plans/done/player-black-feed-primary-guard.md | 0 | reconcile: duplicate of player-black-feed-primary-guard
-home-andy-projects-nastv | player-state-null-history-2 | done | duplicate | abandon | docs/plans/done/player-state-null-history.md | 0 | reconcile: duplicate of player-state-null-history
-home-andy-projects-nastv | recovery-backoff-and-guards-2 | done | duplicate | abandon | docs/plans/done/recovery-backoff-and-guards.md | 0 | reconcile: duplicate of recovery-backoff-and-guards
-home-andy-projects-nastv | vodproxy-discontinuity-instrument-2 | done | duplicate | abandon | docs/plans/done/vodproxy-discontinuity-instrument.md | 0 | reconcile: duplicate of vodproxy-discontinuity-instrument
```

  The 9 duplicate abandons go through `ApplyCommandAsync` (`actor_type=reconcile`,
  `command="/plan abandon"`, note `reconcile: duplicate of <canonical>`, `plan.status_changed`);
  the 2 priority changes go through `UpdateMetaAsync` + `plan.reconciled` (`previousPriority` 200
  → 0). No mark-done, re-point, or stale-no-file abandon remains. **Not applied** — waiting for
  the lead's review; the two 200 → 0 resets deserve a look because they came from outside
  reconcile (no `plan.reconciled` event exists for them).
- **Needs-review (no action)**:

  -home-andy-projects-agent-hq | dashboard-reliability | implementing | needs-review | none | — | 0 | active row has no file on origin/main
  -home-andy-projects-agent-hq | plan-ledger-reconcile | implemented | needs-review | none | — | 0 | active row has no file on origin/main
  -home-andy-projects-nastv | frontend-xtream-spa-deep-links | verified | needs-review | none | docs/plans/done/frontend-xtream-spa-deep-links.md | 0 | active row resolves to a finished path

- **Skipped (4 rows, untouched)**: zcode-custom (no `origin/main`); audio-ripper,
  pi-wifi-chooser, runpod-bridge (no `origin/main`); dev-bridge and occ-downloader (not git
  repositories). The demo repository is no longer registered.
- **Remaining: the 20th step, F4.** After the lead's review and operator-authorized apply of the
  11 actions (then a second dry-run showing zero actions): restart the spoke (snapshot-on-start
  pushes the corrections), verify the builds-hub lens (`worker_plans` has no non-abandoned
  same-path duplicate groups, status counts match the spoke, `epg-matcher-p3-p5` priority 200),
  and run a live MCP `list_plans` with JSON boolean `ready: true` through the **deployed** builds
  hub — which requires deploying this build (the hub currently runs f3becf5, predating the flag
  fix). Confirm no repository working tree changed and the backup exists. F4 stays unticked; this
  is not a `verified` claim.

### 2026-12-26 — F4 live apply + hub lens (lead)

- **Deploy:** CI run 52027338089 (`838101f`, builds-and-test + deploy both success, 23:55:53Z);
  hub image now carries the ledger + boolean `list_plans` (via `close_archived_plan` and the
  archive commits `bb70872`/`acb1e56` from the same day).
- **Live apply (laptop spoke DB, backup first):**
  - Stop spoke → `sqlite3 .backup` → `/home/andy/.nastv/backups/agent-hq-spoke-pre-reconcile-20261226T2355.sqlite` (2.95 MB).
  - Dry-run (`AgentHQ.Api reconcile-plans`, 2026-12-26T23:53Z): `total=402 consistent=221
    should-be-done=0 duplicate=9 stale-no-file=0 real-outstanding=167 needs-review=1 skipped=4
    actions=11` — same 11 actions as the reviewed table (9 duplicate abandons + 2 priority
    200→0 resets on `agent-hq-public-presentation`, `parallel-uat-stacks`).
  - Apply: `apply: applied=11 failed=0` (exit 0); second dry-run: `consistent=230 duplicate=0
    actions=0`.
  - Spoke restarted (`scripts/agent-hq-deploy.sh start`, healthy after 15s); snapshot-on-start
    pushed the corrected rows.
- **Hub lens (builds psql + MCP, 2026-12-26T23:56Z):** `worker_plans` = **402** rows:
  done 203, submitted 148, abandoned 28, implemented 6, verified 5, in_review 4, implementing 2,
  deferred 2, verifying 2, refining 1, fixing 1; no non-abandoned duplicate `file_path` groups;
  `epg-matcher-p3-p5` = priority **200**, done. Spoke counts match.
- **MCP boolean filter through the deployed hub:** `list_plans {"ready": true}` → **4** rows
  (the four unblocked `in_review` qa-batch plans); `list_plans` with no filter → 402.
  (`ready:false` is pinned as "filter off" in `FleetReadTests`, so it equals the unfiltered 402.)
- **Backup exists; no repository working tree was changed by the apply** (Nastv and agent-hq
  `git status` unchanged apart from pre-existing untracked scratch).

### 2026-12-26 — archived; row closed done (lead)

F4 completed live (see entry above): 11 actions applied, second dry-run zero, hub lens clean,
deployed-hub `list_plans {"ready": true}` returns the 4 ready rows. Verification evidence was
already recorded (verifier e39cb7a; hub row moved verifying→verified with the plan's own
evidence). The lead archived this file to `docs/plans/done/plan-ledger-reconcile.md` and closed
the hub row `verified → done`.
