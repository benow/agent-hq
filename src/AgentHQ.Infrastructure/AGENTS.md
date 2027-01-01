# AgentHQ.Infrastructure — feature knowledge

Agent HQ's own database (Dapper for queries, DbUp for migrations), the stores, the plan
service, the event store, and the two file-system watchers.

Behaviour is documented in [docs/features/events.md](../../docs/features/events.md) and
[docs/features/plan-lifecycle.md](../../docs/features/plan-lifecycle.md). This file records the
traps.

## Build open-start pairing (FIFO, not NOT EXISTS)

`ListOpenStartsAsync` in both stores loads start/end/fail rows and walks them in
`BuildStartPairing.OpenStarts`. Pair key is step+session+resource; one close retires the
oldest unmatched start. Do not restore `NOT EXISTS` "any later close", even with resource
added — one end would retire every earlier start of that key. `BuildService.ListLiveOpenStartsAsync`
then age-orphans unmatched starts older than 5400 s, holder-closes leftover `lease-acquire`
when the snapshot has that session+resource (`pidAlive` is not required), and **snapshot-closes
leftover `lease-release`** when the snapshot shows that session does NOT hold the resource
(`!holders.Contains(session+resource)`; empty or held by another — a killed release script must
not ghost for 90 min). A live `lease-wait` younger than 5400 s stays listed with empty holders.
`ListLiveOpenStartsAsync` is the one helper both `StatusAsync` and slow evaluation read.

## Build monitor invariants (dashboard-reliability)

- **`StatusAsync` is read-only.** It must not call `EvaluateOpenStepsAsync` (or anything that
  opens problems / appends events / bumps `seen`). Evaluation runs only on ingest. A slow step
  open at status time does not produce a `build.problem`; only ingest evaluation does.
- **`OpenProblemAsync` emits only when `UpsertProblemAsync` returns true** — newly opened
  (no row), re-opened (row was resolved), or title changed. `seen`/`detail`/`last_seen` still
  update on every evaluation. Both stores implement the same contract (`SELECT CASE WHEN
  resolved_at IS NOT NULL OR title <> @title ...`; NULL row = newly opened).
- **`build.problem` events live in the main `events` table**, keyed inside the JSON payload
  (`fingerprint`) — NOT in `build_step_events` (the event row has no `step`). Their retention is
  a separate prune on `IEventStore.PruneBuildProblemsAsync(olderThanMs, keepPerFingerprint)`:
  SQLite uses `json_extract(payload,'$.fingerprint')`, Pg `payload::jsonb ->> 'fingerprint'`.
  `BuildService.PruneAsync` calls it with 48 h / 50 (`ProblemEventKeepHours` /
  `ProblemEventKeepPerFingerprint`) on every build ingest. Do not fold it into
  `PruneEventsAsync` — that one only bounds `build_step_events`.
- **Indexing is not editing.** `PlanFileWatcher` calls `IndexContentAsync` for an empty
  `content_hash` (records hash/progress, no `updated_at`/version bump, no `plan.updated`).
  `RefreshPlanDirectoryAsync` (PlanService) calls `ReindexContentAsync` when a sibling's hash
  changed but its progress is unchanged, and skips `abandoned` siblings. Only a non-empty hash
  change (watcher) or a progress change (sibling refresh) bumps version + emits `plan.updated`.
- **Dashboard liveness** reads `IBuildStore.ListSessionActivitySinceAsync` (newest `build.step`
  ts per session); `DashboardService` projects sessions with source `build`, and `PlanBoard`
  applies the 15-minute build window (vs 30-minute registry window). Adding a dashboard input
  means threading it through both `GET /dashboard` (`DashboardEndpoints`) and
  `get_dashboard` (`DashboardTools`) — same assembler, same signature.

## Two store layers (SQLite spoke / PostgreSQL hub), never shared SQL

Since part 1 of [docs/plans/distributed-agent-hq](../../docs/plans/distributed-agent-hq/00-OVERVIEW.md):

- **Row models live in `AgentHQ.Models`** (I/O-free, referenced by both layers; it references
  Core, not the other way). Both providers bind the same POCOs — booleans stay INTEGER/BIGINT
  on both sides so the `long` properties do not fork.
- **The interfaces** (`IEventStore`, `IRepositoryStore`, `ISessionStore`, `IPlanStore`,
  `IExchangeStore`) are what services consume; `AgentHqHost.BuildAsync` selects implementations
  by `AGENTHQ_DB_PROVIDER` (default `sqlite`; `postgres` + `AGENTHQ_PG_CONNSTR`). Tests pass
  `DbProvider`/`PgConnStr` through `AgentHqOptions` — never via process env, which would race
  across parallel test classes.
- **`IAgentHqConnectionFactory`** (`AgentHqDb` / `AgentHqPgDb`) is what `ExchangeService` gets;
  it opens connections and runs that provider's DbUp migration set.
- **SQLite: name time parameters with a unit (`@NowMs`), never `@now`/`@leaseUntil`.** These
  sit next to keyword-named columns (`lease_until`) and bound unpredictably: on 2026-11-23
  `ClaimAsync`'s anonymous `{ workerId, now, max }` — with `@NowMs` in the SQL — ran, wrote a
  lease of `now + 60 s` to the claimed row, but matched the wrong rows; with a later literal
  it matched correctly. Renaming every parameter in the claim to `@NowMs`/`@LeaseUntilMs`
  fixed it and both halves of the lease then behaved. The trigger is not fully pinned down
  (`@now` alone was not enough to reproduce it in isolation), so the rule is mechanical: in
  any store SQL that mentions `lease_until` or another keyword-named column, use
  unit-suffixed parameter names and assert the effect (rows touched, column written), not
  just the returned value.
- **Two migration sets**: `Migrations/*.sql` (SQLite, spoke) and `Migrations.Pg/*.sql` (hub,
  journaled in `AgentHqPgSchemaVersions`). Never share one file between dialects; never edit
  an applied one in either set. `AgentHqPgDb.Migrate` filters the assembly's embedded scripts
  to the `.Migrations.Pg.` prefix — the SQLite scripts are embedded in the same assembly.
  Feature write-ups landed as SQLite `0010_FeatureWriteups.sql` and PG `0008_FeatureWriteups.sql`
  together. Videos live on disk under `feature-videos/`, not in those tables.
  dashboard-evidence-and-filters added SQLite `0013_PlanDescription.sql` (plans + worker_plans
  `description`), `0014_FeatureWriteupLinks.sql` (feature_writeups `plan_id`, `how_to_view`) and
  PG twins `0011_PlanDescription.sql`, `0012_FeatureWriteupLinks.sql`. Plan description and the
  write-up link fields are in `Columns.Plan`/`Columns.WorkerPlan`/FeatureWriteup `Cols`/stores.
- **`AgentHQ.Client` is a PackageReference in `AgentHQ.Api` and `AgentHQ.Infrastructure`, not a
  ProjectReference.** The Dockerfile builds the hub from a trimmed source tree, so a project
  reference fails there even though it builds locally — and a package reference needs
  `nuget.config` copied into the image or only nuget.org is searched (`NU1101`). Both traps
  shipped to `main` on 2026-11-23 and only CI caught them: **build the image locally before
  merging a change to any csproj** (`docker build -t agent-hq:check -f Dockerfile .`). Bump the
  package version in both csprojs together with the contract.
- **Npgsql traps that differ from SQLite** (learned porting the stores):
  - Dapper's automatic `IN @list` expansion emits positional syntax Npgsql rejects
    (`42601`) — expand lists into named parameters explicitly in Pg stores.
  - `COUNT(1)` is BIGINT in PostgreSQL: cast (`::int`) when the interface promises `int`;
    use `EXISTS(...)` for booleans instead of `COUNT(1)`-as-bool.
  - Two-argument scalar `MAX(a,b)` does not exist; use `GREATEST`.
  - `RETURNING seq` replaces `last_insert_rowid()`; `BIGSERIAL` replaces `AUTOINCREMENT`.
  - `INSERT OR IGNORE` becomes `ON CONFLICT DO NOTHING` (the `ON CONFLICT … DO UPDATE`
    upserts were already native to both dialects).
- **Postgres-bound tests** (`PostgresHubTests`) use Testcontainers: one PostgreSQL container
  per class fixture, a fresh database per test, `SkippableFact` with a named skip when
  `/var/run/docker.sock` is absent. The SQLite suite must always run without Docker.

## SQLite + Dapper

- **Parameter names are case-sensitive.** `new { repoId }` binds `@repoId`, not `@RepoId`. Mixing
  casing inside one statement throws at runtime, not at compile time. Be consistent per query.
- **Alias every snake_case column explicitly** in `Stores/Columns.cs` and select from those
  constants (`"SELECT " + Columns.Plan + " FROM plans"`). Dapper matches column names to property
  names only; a raw `root_path` silently binds to nothing and the property keeps its default.
  When adding a column: migration → `Columns` → row model, in that order.
- **Materialize into classes with settable properties.** No positional records or value tuples for
  query results, and no `init`-only setters — Dapper's constructor binding is all-or-nothing and
  fails on nullable/non-matching parameters.
- **Connections come from `AgentHqDb.Open()`**, which opens them. Use `await using`.
- **Migrations are embedded and journaled by filename.** Add `0002_…sql`; never rename or edit an
  applied one. DbUp runs `Migrate()` at startup, before the first sync.
- Reference lists (`status IN @statuses`) and `IN` lists need Dapper's list handling; keep values
  typed.

## Self-write suppression (plan files)

The plan file is authoritative, and Agent HQ also writes it on submit and `PUT /content`. Both
sides use the content hash:

- Agent HQ's write path calls `PlanDirWatcher.NoteSelfWrite()` and updates `content_hash` in the
  same step (`UpdateContentAsync(..., externalEdit: false)`): no version bump, no `plan.updated`.
- The watcher hashes what it finds; an equal hash means "we wrote this" and is ignored.
- `UpdateContentAsync` is a compare-and-set (`WHERE id = @Id AND content_hash != @Hash`): a burst
  of watcher events for one edit hashes the same every time, so only the first bumps the version
  and the row returned is the one that statement produced — a concurrent writer cannot be read
  back in its place.

If you add another write path in Agent HQ, it must do both halves. Doing only one produces either
a duplicate event (missed NoteSelfWrite) or a lost external edit (skipped hash update).

## The two watchers

| Watcher | Covers | Trigger | Then |
|---|---|---|---|
| `PlanDirWatcher` | `<repo>/docs/plans/**/*.md`, **recursive** (multi-file plans; 64 KB buffer) | changed / created / renamed / deleted | 500 ms debounce → hash → external edit bumps version + emits `plan.updated`; `lessons.md` re-indexes instead; an unregistered file goes to the adoption callback |
| `ZCodeDbWatcher` | `db.sqlite*` in the ZCode db directory | changed / created / renamed | 500 ms debounce → `PRAGMA data_version` → only if changed, run the session diff |

- **`data_version` is per-connection.** The probe connection is opened once and held for the
  watcher's lifetime — never take it from a pool, because a fresh connection resets the counter and
  the check silently stops firing. This was true in the design plan and is why the code holds
  `_probe` as a field.
- Both watchers debounce; the plan watcher also stretches a settle window on Agent HQ's own writes.
  The hash check is what actually suppresses self-writes; the window only limits churn.
- **A one-minute backstop timer** in `ZCodeDbWatcher` re-runs the `data_version` check, so a
  dropped inotify event costs at most a minute — not data.
- Watcher callbacks must never throw: log and return. A throwing callback on a `FileSystemWatcher`
  thread takes down the process or silently unsubscribes.
- Watcher file matching for plans is by full path, falling back to filename — a renamed plan file
  is still matched to its row. An edit inside a plan directory additionally bumps the
  directory's **aggregator** row (alphabetically-first registered file there — the
  `00-OVERVIEW.md` convention); other registered rows in that directory are single-file
  (see docs/features/plan-lifecycle.md, "Multi-file plans"). Recursive watching pairs a move
  into `done/` into one Renamed event (no Deleted for the source) — the archive re-point
  hangs off both the rename and the delete.

### Watcher adoption (registration-gap cluster)

- The watcher calls `onUnregisteredFile` (wired by `PlanService.StartWatcher`) for any
  markdown file whose **exact path** has no registered row — no filename fallback here, or a
  file coincidentally named like a registered row could never be adopted.
- Inside the self-write settle window (`NoteSelfWrite`) the handler **waits the window out
  and re-checks**, it does not stand down: standing down strands any file written while a
  submit's window was open. After the wait it re-checks `FindByFilePathAsync` — adoption is
  idempotent by path, so a lost race against a submit's insert is a no-op.
- `PlanService.AdoptUnregisteredFileAsync` holds the rules: outside the plans directory or
  `lessons.md` → Debug log, no adoption; a file in an **already-registered plan directory** →
  skip (the aggregator covers it — adopting it would tear it out of the aggregate); an
  **unregistered plan directory** → adopt its alphabetically-first markdown regardless of
  which file triggered (event order must not choose the umbrella); `done/` and deep paths →
  adopt the file itself, `done/` also `SetStatusAsync("done")` — no history row (adoption is
  a projection bootstrap, not a lifecycle actor). An archive copy whose canonical slug is
  already registered is **not** adopted: if the live file is gone the canonical row is
  re-pointed; if the live file remains the copy is left alone. Adopting it used to insert
  `{slug}-2` and then `close_archived_plan` refused because that duplicate held the path.
  A live file whose canonical slug already owns that path is not adopted again: a second
  insert used to register `{slug}-2` on the same live file.
- **`StampTimesAsync` on `IPlanStore`** (both dialects; `LEAST` in Pg) is the shared mtime
  backdate — the adopt CLI and the watcher path call the same SQL. Never copy the
  `MIN(created_at, @mtimeMs)` shape again.

### Watch out for recursive loops

A plan file that lives inside a *watched* ZCode database directory, or a repository registered at
`$HOME` (which contains `~/.zcode`), can make the two watchers observe each other's output. Register
specific project roots, not a home directory.

## Terse description and completion evidence stores

- `IPlanStore.SetDescriptionIfEmptyAsync` is compare-and-set on an empty description; creation,
  watcher/re-index fallback and `PlanService.BackfillDescriptionsAsync` (run at every startup
  after migrations) call it. Explicit descriptions are never overwritten.
- `FeatureWriteupStore`/`FeatureWriteupStorePg` carry `PlanId`/`HowToView`; `FeatureWriteupService`
  validates `planId` against hub plans AND spoke projections, checks `howToView` ≤400 chars, and
  `BackfillPlanLinksAsync` (hub startup, idempotent) links empty `plan_id` rows via
  `FeatureWriteupMatcher`; ambiguous/unmatched rows are logged and left unlinked.
- Projection: `worker_plans.description` is written by `ApplySnapshotAsync` in both stores and
  surfaced through `FleetService.PlanView.Description`; `SpokeForwarder.PlanCommandPayload`
  carries `description` on routed submits.

## PlanService

- **The only place a status moves.** `ApplyCommandAsync` (command path, incl. the web UI through
  `POST /plans/{id}/commands`), `ApplyManualTransitionAsync` (PATCH / MCP), and
  `CloseArchivedAsync` (MCP `close_archived_plan` / `POST /plans/{id}/close-archived`) all end
  in `RecordTransitionAsync`, which writes the history row and appends `plan.status_changed`.
  Close-archived re-points first, then records `from → done` with command `close_archived_plan`.
  It uses `ListAsync` for the holder check (not `FindByFilePathAsync`).
  `RetireDuplicateHolderAsync` (MCP `retire_duplicate_holder`) deletes a numeric-suffix
  duplicate on an archive path, or on a live path the canonical row still owns; it is a
  registration delete, not a lifecycle move. `FindByFilePathAsync` returns the canonical
  holder when two rows share a path and does not throw.
- **`ApplyCommandByFileAsync` is the shared resolution path** for the hook feed and the UI: it
  resolves the file argument, and for work commands falls back to the calling session's repository
  before giving up. Ambiguity is an error with a count, never a guess.
- **Order inside `ApplyCommandAsync` matters**: short-cut entry first, then session linking, then
  dependency warnings (`implement`), then `SetImplementedBy` (`implemented`), then the
  separation-of-duties check (`pass`), then the transition. Moving the SoD check before
  `SetImplementedBy` would compare against a stale value on rework.
- **Git head** is captured with a 5-second `git rev-parse HEAD` in the repository root for
  `implementing`, `implemented` and `verified`; any failure is `null`, not an exception.
- **Blocking** is handled before the state-machine lookup, requires a non-empty reason to block, and
  records a `plan_blocks` row (resolved on unblock) plus `plan.blocked`/`plan.unblocked`.
- **Lesson indexing** is a delete-and-reinsert per repository on every `lessons.md` change and at
  startup for each registered repository.

## EventStore

- `AppendAsync` inserts, then fans out to `Published` subscribers **sequentially** (each handler
  awaited). A slow subscriber therefore delays the append's caller — subscribers are in-process and
  write to a stream body, so this is deliberate; do not add an unbounded queue here.
- `ReadSinceAsync` defaults to a 100,000-row limit on purpose: a replay must reach the current
  position in one call. Lowering it silently reintroduces "resumed behind live".
- Event payloads are serialized with `AgentHqEvent.JsonOpts` (camelCase, nulls omitted).

## SessionSyncService

- One gate (`SemaphoreSlim`) serialises full sync and diff; the ZCode watcher and startup both call
  in.
- **Full sync auto-registers repositories** from session directories, so a fresh install populates
  itself.
- **Diff uses a strict high-water mark** on mirrored `time_updated` (`>`): the boundary row was
  already mirrored. The same convention applies in the provider's `updatedSince` query.
- `MirrorAsync` emits `session.created`/`session.updated` only when metadata a consumer can act on
  changed (`Changed`). Extending what counts as "actionable" means extending both `Changed` and the
  event payload.

## RepositoryStore

`ResolveByCwdAsync` uses the **longest registered root path that is a prefix** of the cwd. Paths
are normalised before comparison; keep it that way or `/foo` will match `/foobar`.

## FleetService (the lens read switch)

`FleetService` merges hub-local stores with the spokes' projections for REST/MCP:
`ListRepositoriesAsync` unions `repositories` with `worker_repos` claims (id from
`PlanSlug.ForRootPath(rootPath)`, falling back to the claim name before the first snapshot),
`ListPlansAsync` applies the same filters (`repo` accepts hub id, root path, spoke claim name
or spoke repo id; `ready`/`blocked`/`now`) across both stores, `GetPlanAsync` reads content +
history from the hub or from `worker_plans`/`worker_history`, and `ListLessonsAsync` reads
`lessons` or attributed `worker_lessons`. Spoke-owned writes route downward through
`CommandQueueService`: `SubmitAsync` covers both the hub-local markdown/adopt path and the
spoke route (so REST `POST /plans` and MCP `submit_plan` are one path), `RoutePlanCommandAsync`
translates a target status to `PlanStateMachine.CommandFor`, `RouteMetaAsync` sends a
`meta: true` plan.command the spoke applies via `PlanService.UpdateMetaBySlugAsync`, and
`CloseArchivedAsync` / `RouteCloseArchivedAsync` send a `closeArchived: true` payload the
spoke applies via `PlanService.CloseArchivedBySlugAsync`.
`RetireDuplicateHolderAsync` / `RouteRetireDuplicateAsync` send a `retireDuplicate: true`
payload the spoke applies via `PlanService.RetireDuplicateHolderBySlugAsync`.
`worker_lessons.repository_id` is additive (SQLite 0008 / Pg 0006); `LessonRow` carries
`RepositoryId` so snapshots serialize the attribution.

## Plan ledger reconciliation (PlanReconcileService)

`PlanReconcileService` is the `reconcile-plans` engine: it reads `origin/main` through bounded
`git` subprocesses (`ArgumentList`, no shell, 10 s timeout, bounded stdout buffer) and applies
planner actions through `PlanService` — never raw `SetStatusAsync`/`RepointAsync` calls.

- **`origin/main` is the only source**, never the working tree or prose. Local working-tree
  existence only decides whether a needed re-point can run (`destination not present in working
  tree; path left unchanged` does not change the status).
- **Skip the whole repository, touch nothing**, when the root is missing, `origin/main` cannot
  be resolved, any git read fails, or `docs/outstanding-work` cannot be read (never zero
  priorities from an unreadable queue). Absent `docs/outstanding-work` is normal (zero items).
- **Apply order per repository**: duplicate abandons → stale-no-file abandons → should-be-done
  corrections → priority updates. A failed action warns, marks the row failed (skipping its
  later actions, notably priority) and continues; any failure makes the CLI exit 1. Priority
  update + `plan.reconciled` event are not one transaction — the event failure is visible (exit
  1) but not retried on the next run because the priority already matches.
- **`PlanService.ReconcileApplyAsync` is the narrow reconcile correction path.** It refuses
  abandoned rows and active statuses, refuses `markDone` outside inactive-before-done (including
  already done), validates the target under root + `PlansDir` and locally present, and allows
  an **abandoned** holder at the target path (refuses any non-abandoned holder). It deliberately
  does **not** call `RepointFileAsync` / `FindByFilePathAsync`: `FindByFilePathAsync` uses Dapper
  `QuerySingleOrDefaultAsync` and throws when duplicate rows share a path (exactly the clusters
  reconcile repairs), and `RepointFileAsync` refuses an abandoned holder. Mark-done history is
  `command = "reconcile"`, actor type `reconcile`, `gitHead = null`; abandons still use
  `ApplyCommandAsync` (`command = "/plan abandon"`, actor type `reconcile`); re-points emit
  `plan.file_changed` with `actor = "reconcile"`. Re-point runs before the transition so any
  intermediate state is repaired by re-running.
- **CLI** — `reconcile-plans` is dispatched in `Program.Main` like `adopt-plans`
  but **never calls `Migrate()`** (dry-run must not change schema and a missing DB must error,
  not be created). `ReconcilePlans.RunAsync(args, output, dbPath?, environment?)` is testable
  without env mutation; `environment` is the seam for the `AGENTHQ_DB_PROVIDER` rejection test.

## Auth stores and the migration loader

- Identity/token/audit stores are provider-paired like the rest (`IdentityStore` /
  `IdentityStorePg` over `IIdentityStore`); tables from `Migrations/0004_Auth.sql` and
  `Migrations.Pg/0002_Auth.sql`. Tokens are stored only as SHA-256 hashes; passwords as PBKDF2
  (`Core.Auth.PasswordHasher`). `auth_audit` is append-only — no updates, no deletes, ever.
- **Each dialect's loader filters its own set.** `AgentHqDb.Migrate` excludes
  `.Migrations.Pg.` resources and `AgentHqPgDb.Migrate` includes only them. Before part 2 the
  two sets did not collide only because both 0001 scripts shared the filename — the journal
  swallowed one. The loader also **keeps full resource names as journal keys** (that is what
  deployed SQLite journals hold); do not "tidy" them into short names or every deployed db
  re-runs every script at next boot.

## Workers, queue, pairing (part 3, distributed)

- `IWorkerStore` (`WorkerStore` / `WorkerStorePg`) owns workers, per-worker projections
  (`worker_plans/worker_history/worker_sessions/worker_lessons/worker_repos`), the command
  queue, pairing nonces and `hub_state`. Row models + column aliases follow the same
  migration → Columns → model order as everything else.
- **The atomicity in the store IS contract rule 2**: `ApplyEventBatchAsync` and
  `ApplySnapshotAsync` insert event rows into the shared `events` table and move the
  worker's cursor (`next_expected_seq`) in one transaction. Doing the merge through
  `IEventStore.AppendAsync` would break that — a crashed ack would double-apply. The
  service fans the applied rows out to `Published` subscribers only after commit.
- **`worker_event_keys` is rule 2's uniqueness** (`Migrations/0006_WorkerEventKeys.sql`,
  `Migrations.Pg/0004_WorkerEventKeys.sql`): one `(worker_id, origin_seq)` row per applied
  event, inserted `ON CONFLICT DO NOTHING` in the same transaction. The cursor alone is not
  safe — two concurrent batches can read the same `next_expected_seq` (Postgres READ
  COMMITTED) and both apply; the key makes the loser skip. Cursor updates use `MAX` /
  `GREATEST` so a losing batch can never rewind the winner's cursor, and the response's
  `nextExpected` is re-read from the row after the update.
- **The command lease has two sides; the claim query must honour both.** `ClaimAsync` takes
  `now` and selects `lease_until IS NULL OR lease_until <= @NowMs` (both stores). Selecting only
  `IS NULL` strands a crashed spoke's command forever — the 60 s lease never redelivers. Any
  test of the claim must cover both: leased envelopes withheld before expiry, and redelivered
  after (backdate the column; never sleep 60 s). **Name those parameters `@NowMs` /
  `@LeaseUntilMs`, never `@now` / `@leaseUntil`** — see the SQLite binding trap above: the old
  names made the claim write the wrong rows.
- **`PendingCountAsync` counts queued (un-leased) envelopes, per the contract** — and therefore
  counts an *expired* lease as pending. A live lease is leased, not queued, so it is 0. Getting
  this backwards is easy (both halves of the lease are about the same column): the contract
  line is `03-contract.md`'s heartbeat route, "counts queued (un-leased) envelopes".
- `worker_repos.repo_name` is UNIQUE — ownership exclusivity is a database fact, not just a
  service check; `ApplySnapshotAsync` and `SetReposAsync` (registration) re-check inside
  their transaction and return the other worker's id so the route answers 409, never a 500.
- Registration also claims `worker_repos` from the `plan-engine` capability's repositories —
  routing works from first registration, snapshots refresh the same table. A conflicting
  claim refuses the registration (409) but keeps the refreshed declaration.
- Pg store notes: the claim's `IN` list is expanded into named parameters by hand (Dapper's
  automatic expansion emits positional syntax Npgsql rejects); `RETURNING seq` replaces
  `last_insert_rowid()`.
- Pairing tokens: the raw worker token is stored in `worker_pairing.token_raw` only until the
  single poll delivery (then cleared). Never log it; never copy it anywhere else. A duplicate
  spoke name on approve is `422 name_taken` (pre-checked, and a lost race on the UNIQUE
  username is caught and mapped to the same answer) — the nonce stays pending.

## Report metadata, relations and digest (plan-report-metadata)

- Migrations: SQLite `0016_PlanReportMetadata.sql` / PG `0014_PlanReportMetadata.sql` add
  `plans` columns (`title`, `summary`, `user_impact`, `origin`, `waiting_on`, `landed_sha`,
  `deployed_sha`, `deploy_run_id`, `verified_by`, `verified_at`, `done_at`), the same on
  `worker_plans` plus JSON relation lists (`depends_on`, `unblocks`, `supersedes`,
  `superseded_by`), `actor_harness` on `plan_status_history`/`worker_history`, and the
  `plan_supersessions` table. `Columns.*` alias every new column; add migration → Columns →
  row model.
- `PlanDocumentMetadataService` is the one document-metadata applier (submit/adopt, watcher,
  content writes, sibling refresh, backfill); `PlanService.BackfillMetadataAsync` fills empty
  title/summary at startup without events/version bumps. Explicit writes go through
  `PlanService.SetMetadataAsync` (history `metadata` + `plan.metadata_changed` + `plan.superseded`
  for new supersession edges). `SetStatusAsync` clears terminal-only facts when leaving
  `verified`/`done` and clears done-only facts outside `done`; `SetOutcomeAsync` COALESCEs
  supplied facts (never inferred).
- `EventStore`/`EventStorePg` enrich every appended payload with envelope `seq`/`at`/`type`
  (`AgentHqEvent.EnrichPayloadJson`); `WorkerStore`/`WorkerStorePg` do the same when merging
  spoke events and serialize `WorkerService.SerializeEnriched` without duplicate keys.
  Bulk/reconcile/archive transitions emit `plan.bulk_status_changed` (never `plan.status_changed`);
  supersession emits `plan.superseded`.
- `FleetService.PlanView` carries the new fields plus `DependsOn`/`Unblocks`/`Supersedes`/
  `SupersededBy` (`AttachRelationsAsync` from hub stores; spoke projections carry JSON lists
  built by `SpokeSnapshotBuilder`). `SpokeForwarder` executes routed metadata/outcome/blocked
  commands through the same `PlanService` methods.
- `DailyDigestService` is read-only over `IEventStore.ReadRangeAsync([from,to))` + FleetService
  views + linked write-ups (`FeatureWriteupService.ListByPlanAsync`, cached per unique plan id);
  order `(at, slug, seq)`; housekeeping marks `plan.bulk_status_changed`,
  `plan.superseded`, priority-only `plan.reconciled` (included and marked, not dropped); order
  `(at, slug, seq)`. Digest write-ups carry absolute `videoUrl`/`summaryUrl` from
  `FeatureWriteupOptions.PublicOrigin`; existing `FeatureWriteupView` fields stay relative.
- `plan_supersessions` edge direction is `(plan_id = superseder, supersedes_plan_id = the
  superseded)`. `ReplaceSupersededByAsync(planId, supersederIds)` inserts `id -> planId` (the
  old code inserted `planId -> id`, so `supersededBy` read back empty); fixed in both stores.
- `AgentHqDb.Migrate` serializes per database path in-process (`MigrationLocks`) and verifies
  the `SchemaVersions` journal contains every embedded script after upgrade — a silently
  skipped/half-applied migration fails at startup naming the missing scripts. `Program.cs`
  starts the spoke forwarder only after `Migrate()` (it used to open/query the SQLite file
  concurrently with schema startup).
- Routed validation and warnings (plan-report-metadata live-verification fixes):
  `FleetService.SetPlanMetadataAsync` validates `PlanMetadataValidation` scalars and
  `PlanWaitingOn.Normalize` BEFORE routing (422/`ok:false` synchronously; relationship
  resolution stays spoke-side). `RoutePlanCommandAsync` puts the supplied note in an explicit
  payload `note`; `SpokeForwarder` passes it to `PlanService.ApplyCommandByFileAsync(..., note)`
  → `ApplyCommandAsync(..., note:)`, where `command.ReasonTail ?? note` feeds
  `RecordTransitionAsync` (reason-taking commands keep their tail; hook-fed prompts unchanged).
  Routed submits preflight `PlanDocumentMetadataService.PreflightDocumentWarnings` against
  fleet-known plan ids/slugs (hub rows + spoke projections + `worker_commands` submits for the
  same worker/repository that are **queued OR successfully finished (`result_ok = 1`) but not yet
  projected** — `IWorkerStore.ListPreflightCommandsAsync`, most recent first, bounded; failed
  commands do NOT count — parsed for the explicit slug or `PlanSlug.Derive(name)` with the
  collision suffix) and return `warnings`; the spoke's `plan.created` event now carries
  `warnings` (metadata/soft-validation/relationship) alongside `slugWarning`.

## Report evidence (report-evidence)

- Migrations: SQLite `0018_ReportEvidence.sql` / PG `0016_ReportEvidence.sql` (the next free
  numbers after `0017_FleetHealth` / `0015_FleetHealth`) add `identities.harness`,
  `plans.facts_backfilled`, `worker_plans.facts_backfilled`, `worker_plans.evidence_gaps` (JSON
  text) and `plan_evidence_gaps (plan_id, kind, reason, detail, recorded_at, recorded_by,
  actor_harness, PRIMARY KEY (plan_id, kind))` + `plan_evidence_gaps_plan_idx`. `Columns` adds
  `Plan.facts_backfilled`, `Identity.harness`, `WorkerPlan.facts_backfilled/evidence_gaps` and
  `Columns.EvidenceGap`; rows are `PlanRow.FactsBackfilled(Bool)`, `IdentityRow.Harness`,
  `WorkerPlanRow.FactsBackfilled/EvidenceGaps`, `PlanEvidenceGapRow` (computed `Recorded` ms).
- Store methods: `IPlanStore.SetFactsBackfilledAsync`, `RecordEvidenceGapsAsync` (SQLite
  `ON CONFLICT(plan_id, kind) DO NOTHING`, PG `ON CONFLICT (plan_id, kind) DO NOTHING`),
  `ClearEvidenceGapsAsync`, `EvidenceGapsAsync(planId?)`; `PlanStore.DeleteAsync` deletes the
  plan's gaps; `SetStatusAsync` adds
  `facts_backfilled = CASE WHEN @status = 'done' THEN facts_backfilled ELSE 0 END`.
  `IIdentityStore.CreateAsync(..., harness)` / `SetHarnessAsync` on both stores.
- `PlanService.PrepareDoneAsync(plan, markdownPath?)` applies document metadata from the file
  (warning + stored metadata when unreadable/missing) and runs `PlanDoneGate.Validate`; it is
  wired into `ApplyCommandAsync`, `ApplyManualTransitionAsync`, `CloseArchivedAsync` (against the
  resolved archived copy before re-point) and `ReconcileApplyAsync`; `RecordTransitionAsync`
  throws on a done transition whose metadata fails the gate (defense in depth). Adoption paths
  (`AdoptUnregisteredFileAsync`/`AdoptPlans`) are explicitly exempt. `RecordTransitionAsync`
  resets `facts_backfilled=false` on entering done, clears/records evidence gaps on done (from
  the plan file's Status Log + `FeatureWriteupService.ListByPlanAsync` lookup via
  `UseWriteupLinkLookup`, wired in Program), and clears gaps when leaving done.
  `RecordOutcomeAsync` flags `backfill` (and sets `facts_backfilled`) when facts are recorded on
  an already-done plan; the `plan.outcome_recorded` payload carries `backfill`/`factsBackfilled`.
- Spoke projection: `SpokeSnapshotBuilder` serializes `facts_backfilled` and `evidence_gaps`
  (JSON list of `PlanEvidenceGapView`, keyed to `worker_plans`); `WorkerStore`/`WorkerStorePg`
  `ApplySnapshotAsync` write them. `FleetService.PlanView` carries `FactsBackfilled`,
  `EvidenceGaps`, computed `HasEvidenceGap`; hub plans attach from the gap store, projections
  parse the JSON (`ParseEvidenceGaps`, warning on unreadable JSON). `DailyDigestService` parses
  `backfill` from `plan.outcome_recorded` events and adds `EvidenceGaps` (flattened, deduped,
  ordered slug then kind) to `DailyDigestResult`.
- `PlanReconcileService`'s `plan.reconciled` event stamps `actor="reconcile"`,
  `actorType="reconcile"`, `actorHarness="local"`; reconcile mark-done inherits `local` via
  `TransitionActor("reconcile", null)`.

## Plan projection transport/store (Phase 2b, contract v1)

- Frozen contract: NASTV `dev/scratch/plan-state/projection-contract.md`. Phase 2b is
  read-only derivation/exposure; it never changes a gate, writer, status/history or predicate.
- Migrations: SQLite `0019_WorkerPlanProjection.sql` (adds nullable `worker_plans.derived_projection`
  plus the spoke-local `plan_projection` cache and `plan_projection_run` tables/index) and PG
  `0017_WorkerPlanProjection.sql` (hub column only). `Columns.WorkerPlan` selects
  `derived_projection AS DerivedProjection`; both `WorkerStore` and `WorkerStorePg` snapshot inserts
  include it. `derived_projection` is a JSON **string** — the envelope
  `{"contractVersion":1,"projection":<engine block>}` — nullable for no derived data.
- `ProjectionModels.cs` (I/O-free, AgentHQ.Models): typed engine projection/wait/overlays/deploy-fact
  DTOs (snake_case `[JsonPropertyName]`), `ProjectionEnvelope`/`ProjectionJson` (null-inclusive;
  parse tolerates additive keys), `PlanDerivedView`, and pure `PlanProjectionComparison`/counts.
  Engine per-plan JSON is stored **raw** inside the envelope — never re-serialize it through a
  camelCase model; runtime downgrades change only `freshness`/`error` on a `JsonNode` copy.
- `PlanProjectionService` (SQLite spoke only): resolves one repo (id or root basename; must have
  `docs/plans`), runs `engine --repo <root> [--fetch-branches|--no-fetch] shadow --json` single-flight
  with a hard timeout + process-tree kill, bounded stdout/stderr, validates v1 strictly (version 1,
  required fields/types, stage/state, at/main identity, duplicate cache plan_ids, 64 KiB envelope /
  4 MiB cache caps), atomically replaces rows on success and preserves last-good rows on whole-run
  failure. No skip-cache, no periodic engine run; triggers are startup, `.state`/plan-file/archive
  changes, repo registration, reconnect, and explicit `MarkDirty`. `GetEffectiveAsync` applies the
  startup (`startup-refresh-pending`) and last-run-failed (`last-run-failed: …`) downgrades to a
  copy; unknown is never upgraded. The cache-of-record tables exist only on SQLite; a PG spoke needs
  its own twin migration. `RunStartTimes` is a bounded (last 64) diagnostic/test seam recorded at
  the actual run start in `ExecuteRunAsync` before spawning the engine child; scheduling tests use
  it instead of child `runs.log` timestamps, which can lag under CI load.
- `PlanStateWatcher` (non-recursive, `*.jsonl`, debounced/coalesced, tolerates a missing `.state`
  directory and retries attach) is owned by `PlanService`; `PlanService.Watchers` now yields both
  `PlanDirWatcher` and `PlanStateWatcher` for disposal. Plan-file external changes and archive moves
  call `PlanProjectionService.MarkDirty`; no second plan watcher and no synthetic event.
- `SpokeSnapshotBuilder` asks the service for effective envelopes (never the raw cache) and attaches
  `DerivedProjection` only on a unique match for the configured repo: normalized repo-relative path
  first, then plan_id/slug identity, then slug/stem; ambiguous matches stay NULL and cache rows with
  no spoke plan row are never attached. Snapshot rows/markdown travel unchanged.
- `SpokeForwarder` advertises `plan-projection` (`schemaVersion:"1"`, repositories [resolved name])
  only when enabled and resolved; pairing/reconnect calls `MarkDirtyForScope("reconnect")`; the
  public `MarkProjectionSnapshotDirty()` marks the existing debounced snapshot loop dirty (no outbox
  event). Program wires `PlanProjectionService.ProjectionChanged` to it and starts the service before
  the forwarder. Options come from `PlanProjectionOptions.FromEnvironment` (`AGENTHQ_PLAN_PROJECTION_*`)
  or explicit `AgentHqOptions.PlanProjection`; tests must pass options explicitly.
  **Known v1 residual:** the capability is computed only when the spoke registers. A repository
  registered after pairing starts resolving and produces engine/snapshot data, but the forwarder
  does not re-advertise `plan-projection` on an ordinary restart while pairing state persists:
  recovery requires fresh pairing state (or a hub-404 re-registration); a restart re-advertises
  only when pairing state was not persisted. Until then hub reads may classify rows
  `capability-missing`.
- **Hub read overlay (G.3)**: `HubProjectionRead` (internal, Infrastructure; `FleetService` calls it
  for every list/detail row) is pure read evaluation over one `HubProjectionContext` snapshot of
  repos/workers/claims/projections. `PlanView.Derived` is always populated by FleetService; hub rows
  overlay the matching spoke projection (never hidden by id dedupe) and spoke rows use their own
  worker projection. Gates: capability present (`plan-projection`) → `schemaVersion:"1"` → row repo
  in the capability `repositories` (owner-claim workers first, global capability fallback; hub-only
  row with no derived → `no-derived-row`). Matching is unique-only: normalized repo-relative path
  first (absolute hub path resolved via repo root; engine `plan_file` for v1), then plan-id
  (engine plan_id/fallback row keys vs hub Id/Slug), then slug/stem; >1 hit at any step is
  `ambiguous-match`, never a guess. Envelope handling: contractVersion != 1 →
  `contract-mismatch`; malformed/v1 shape violation → `unknown`/`projection-error` with
  `projection:null`; a v1 envelope with unparseable `at` or >300 s future skew →
  `unknown`/`projection-unknown`; then E.5 step 5 unknown triggers (`UnknownTrigger`) before
  aging; `age > 86400` → `aged-out`; worker offline (`AgentHqContract.OfflineAfter`, no heartbeat
  counts offline) → `stale/worker-offline`; `age > 600` → `stale/fresh-ttl-expired`; spoke-stale
  reason tokens mapped in F.3 order; else fresh comparison. `FleetService.ProjectionNow` is the
  aging clock seam (default `UtcNow`; tests pin it for exact boundaries). Stored status/history,
  ready/now/status predicates and clash behavior are untouched.
- `ProjectionV1Validator` (AgentHQ.Models) is the hub-side v1 envelope classifier
  (`Missing`/`ContractMismatch`/`Malformed`/`Valid`) validating the same required §A.3 shape as the
  spoke runner and cloning the raw snake_case block (explicit nulls preserved) for the wire.
  `PlanDerivedView.Projection` is a `JsonElement?`; `PlanProjectionComparison.Compare` also
  classifies a supplied-projection-null unknown row by its supplied reason.
- Tests: `PlanProjectionServiceTests` (repo-local fake engine fixture under `.scratch/projection-tests`,
  no `/tmp`), `SpokeProjectionTransportTests` (comparison, envelope, WorkerStore/WorkerService,
  SQLite upgrade, snapshot matching, watchers), `SpokeForwarderTests` capability cases,
  `HubProjectionReadTests` (+ `HubProjectionReadAgingTests`, `HubProjectionCountsTests`: wire shape,
  matching, gates, aging, reason order, unchanged state/filters/writes/excluded surfaces, MCP
  counts), `FleetReadTests` not-projected read coverage, `WorkerTests` snapshot→read round-trip,
  `SpokeE2eTests` wiped-hub rebuild read overlay, and
  `PostgresHubTests.Projection_DerivedColumn_Migrates_AndRoundTrips_On_Postgres` +
  `HubRead_DerivedOverlay_RoundTrips_On_Postgres` (Skippable without Docker).
