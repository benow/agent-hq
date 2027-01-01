# Tests — feature knowledge

xUnit, one assembly. `dotnet test` is the gate for every change.

## The fast loop

- **`scripts/test.sh [filter]` is the iteration loop**: build once, then `--no-build` runs
  filtered to one class (or a raw `--filter` expression). The full suite is ~5 s and a single
  class ~5 s once built; a bare `dotnet test` pays a rebuild plus host startup on every call.
- **Never pipe test output** (`| tail`, `| tee`): a CLR-aborted testhost can orphan the pipe and
  wedge the pipeline for minutes while doing no work. Redirect to a file; `scripts/test.sh` does.
  Suite logs go to `<HQ repo>/.scratch/test-logs` on the tree that ran the script (override
  `AGENTHQ_TEST_LOG_DIR` only when that path is disk-backed and not on the RAM temp mount). The script
  prunes that directory at start (7 days, then cap 20) and logs `pruned=N kept=M dir=...`.
  It also bounds runs with `timeout --kill-after` and retries the documented `0x80131506`
  first-run abort once.
- **Always rebuild before a `--no-build` run** that follows a code edit — a stale DLL
  "reproduces" failures that are already fixed.

## The harness

- **`AgentHQApp` boots the full host in memory via `AgentHqHost.BuildAsync`** — the same composition
  root as production — on temporary directories: its own SQLite file, a synthetic ZCode database
  (`ZCodeFixture`), a real repository tree with `docs/plans/`, real `FileSystemWatcher`s, real SSE.
  It is an `IAsyncLifetime` fixture.
- **Each test class owns its own directory tree.** Classes run in parallel and repositories are
  matched by session directory, so sharing a tree between classes produces cross-talk that looks
  like a logic bug.
- **Isolation inside a class is per test via `NewRepoAsync()`, not via a second host**: a host per
  test exhausts inotify instances. Anything that routes by repository (the Exchange digest, the
  role inbox) is isolated by giving each test its own registered repository; rate windows are per
  sender, so no test may burn a sender's budget another test shares.
- Helpers on the fixture cover the common actors: `RegisterRepositoryAsync`, `NewRepoAsync`,
  `SubmitPlanAsync`, `HookAsync(sessionId, prompt)` (the hook feed), plan reads.
- `AgentHQApp.Log` captures into `XunitLogSink` (in memory — console output is invisible under the
  xUnit host). A failing test that needs log evidence calls `XunitLogSink.Drain()` in its
  assertion message.
- **Trigger watchers by writing files, then poll time-boxed** for the observable result (an event,
  a version bump). Never sleep a fixed time and assert once.
- **The `/overview` registry needs both sides to test its shape.** Seed a spoke session by
  creating a worker identity (`WorkerService.EnsureForIdentityAsync` / `RegisterAsync`) and writing
  its projections with `IWorkerStore.ApplySnapshotAsync` (repos, plans, sessions), then heartbeat so
  `WorkerService.IsOnline` is true — otherwise `/overview` skips the worker's sessions entirely.
  Give each worker a unique repo claim (`worker_repos.repo_name` is UNIQUE).
- Nothing may touch `$HOME` or the live ZCode database: the provider path is always explicit
  (`AGENTHQ_ZCODE_DB` is never defaulted in tests), and the installer tests run against a fake
  `HOME`.

## What lives where

| File | Covers |
|---|---|
| `UnitTests.cs` | State machine, parsers, slug, `/plan` parsing, digest projection and budget elision; `SseHub` cancelled-subscriber isolation; concurrent SQLite migrate serialization |
| `ProviderTests.cs` | ZCode provider against the checked-in schema fixture, including bumped-version guards |
| `RepositorySessionTests.cs` | Repository registration/discovery, session mirror, listing filters |
| `WatcherEventTests.cs` | Plan-file edits through the real watchers, self-write suppression, SSE replay |
| `PlanLifecycleTests.cs` | Transitions through the service: legal/illegal, short-cut, SoD, blocking, dependencies |
| `ExchangeTests.cs` | The Exchange end to end on the shared class host: posting and validation, the claim race and the D14 claimant rule, digest boundaries, blobs, expiry, cursors/watch, MCP round trip |
| `ExchangeDeputyTests.cs` | Pure-Core actor parsing and the digest's escaping/budget rules |
| `ExchangeStateMachineTests.cs` | The Exchange state machine's transitions in isolation |
| `McpClientTests.cs` | The MCP façade through a real SDK client |
| `CloseArchivedPlanTests.cs` | Archived-plan close: re-point + mark done, live-file refusal, active-work refusal, lifecycle jump still illegal, idempotent second close |
| `RestorePlanTests.cs` | Audited abandoned-plan restore: allowlisted targets, never done/submitted, actor+reason required, history/event audit, hub-local and spoke-routed restore, reader exclusion |
| `DuplicatePlanHolderTests.cs` | Watcher does not adopt an archive copy or a second live holder of a registered slug; path read returns the canonical row; retire_duplicate_holder unblocks close_archived_plan and retires a live-path `{slug}-N` holder |
| `E2eSimulationTests.cs` | The whole loop, every actor (see below) |
| `WebUiContractTests.cs` | UI assets, no external requests, fields the UI reads, the command route, build panel/activity contract, description/evidence/What's-new shell contracts, multi-select status filter (source + Node-run pure helper assertions) |
| `BuildReliabilityTests.cs` | dashboard-reliability steps 1–4: read-only status, problem event dedupe, ghost lease-release close from snapshot, 48 h/50-per-fingerprint build.problem prune |
| `PlanIndexingTests.cs` | Step 5: first-index empty hash and sibling stale-hash reindex do not bump updated_at/version or emit; abandoned siblings skipped (quiet host fixture `QuietPlanApp`) |
| `InstallerTests.cs` | Idempotent install into a fake HOME |
| `LiveSmokeTests.cs` | Read-only checks against the real ZCode db, `AGENTHQ_LIVE=1` only |
| `PlanReconcileTests.cs` | Ledger reconciliation: strict outstanding-work parser, pure planner classification/canonical/priority table, temp-git `origin/main` boundary (no host), SQLite apply/history/event assertions, CLI dry-run/apply/error paths, mutation-checked rules |
| `DashboardEvidenceAndFiltersTests.cs` | dashboard-evidence-and-filters R1–R4: description extraction/validation/fallback/backfill/projection round-trip, write-up link validation/list/evidence/backfill matcher, API+MCP round-trips |
| `ReportEvidenceTests.cs` | report-evidence: done gate on command/manual/close-archived/reconcile (header-edit counts, missing/unreadable file fallback), server-resolved harness (bearer harness/username, cookie human, hook zcode, loopback local/bearer, identity admin PATCH, client harness ignored, legacy unknown untouched, routed payload harness), native facts vs backfill lifecycle, evidence gaps (missing/capture/deliberate/linked/published, idempotence, read/list/overview/MCP, digest flattening + write-up refs, reopen/delete clearing, spoke snapshot round-trip) |
| `PlanReportMetadataTests.cs` | plan-report-metadata R1–R7 + fixes: H1 title/fallback, header metadata parser/merge/validation, relationships/unblocks/supersedes(+supersededBy), blockedReason/waitingOn (invalid on block and unblock), done facts set/clear/default doneAt, event envelope+harness+bulk typing, daily digest window/ordering/housekeeping (bulk + priority reconcile), REST outcome/close-archived facts, read_plan/GET projection dependsOn, spoke projection/route round-trip, reader allowlist |


## Adding to the E2E simulation

The simulation is the acceptance test: it plays the human, the worker agent and the project
manager. When you add cross-actor behaviour, extend it rather than writing a new harness:

- the **worker** is `HookAsync(sessionId, "/plan …")` plus file edits (Status Log, checkboxes);
- the **project manager** is MCP client calls against the TestServer;
- the **consumer** is an SSE reader held open across the action, asserting the events and the
  `Last-Event-ID` replay path.

Both verification outcomes are covered (`FullLoopPassPath`, `FailPathReworkLoop`) and the herding
queues are asserted (`OverviewShowsHerdingQueues`). A new command or a new event type belongs in
one of those flows.

### Ledger reconcile tests — no host required

`PlanReconcileTests.cs` follows the `AdoptPlans` pattern instead of `AgentHQApp`: pure planner
and parser tests need neither git nor SQLite; integration tests build a temp git repo
(`ReconcileGitRepo`: `git init`, commit with local user config, `git update-ref
refs/remotes/origin/main HEAD`, bounded subprocess helper) and a temp SQLite (`ReconcileTempStore`:
`AgentHqDb` + `Migrate()` + `EventStore`/`RepositoryStore`/`PlanStore`/`PlanService`/
`PlanReconcileService`) directly — no host, no watchers/inotify. The `origin/main` vs working
tree boundary is tested by deleting a working file after `SetOriginMain()` and committing a
HEAD-only file; an unreadable `docs/outstanding-work` is simulated by deleting the blob object
that `git show` needs. CLI tests pass a `StringWriter`, an explicit `dbPath` and an `environment`
delegate (never `Environment.SetEnvironmentVariable` — parallel classes would race). The
`reconcile-plans` unit tests mutation-check every load-bearing predicate; restore files
byte-identically (`sha256sum`) after each mutation.

## Fixtures and the live gate

- `Fixtures/zcode_schema.sql` is a checked-in snapshot of the real ZCode schema. It is the reason
  provider binding bugs are caught; do not hand-write a smaller fixture in its place.
- Live smoke tests are `[SkippableFact]` gated on `AGENTHQ_LIVE=1`, read-only, and must stay that
  way. They are the only place that asserts an assumption about real data (for example, that
  message writes bump `session.time_updated`).

## Flakes

- **CLR `0x80131506` with no test output**, usually the first run after a build: the .NET 10 harness
  aborting before any test runs. Re-run; never treat it as a failure. CI retries once for this
  reason.
- A test that is green alone but red in the suite is almost always shared state (a directory tree, a
  port, a database path) or a timing assumption. Fix the isolation; do not add sleeps.

## Auth tests and non-loopback requests

- The in-memory host always sees loopback (or null) remote addresses, so the trusted path is
  the default. **Non-loopback requests use `TestServer.CreateHandler(ctx =>
  ctx.Connection.RemoteIpAddress = …)`** wrapped in an HttpClient (`AsRemote`/`AsLan`/`AsEdge`
  in AuthTests.cs) — `RequestBuilder.And` only reaches `HttpRequestMessage`, not
  `HttpContext`. Read response bodies eagerly inside the helper: the in-memory response stream
  closes when the request scope ends, and a later `ReadFromJsonAsync` races it
  (`ObjectDisposedException`).
- The auth fixtures (`AuthFixture`, `AuthExternalFixture`) run with `StartWatchers = false` and
  never register repositories or hook a real `cwd` — watcher-heavy hosts pushed the full-suite
  parallel run over the 128-instance inotify budget (lessons.md). Keep new auth-surface tests
  on that pattern; the durable budget fix is still open.
- A full-suite run needs the live hub stopped (`systemctl --user stop agent-hq`) or its ~15
  inotify instances push watcher-heavy classes (Exchange, MultiFilePlan) into contention
  failures — re-run failed classes alone per lessons.md, and restart the hub after.

| `WorkerTests.cs` | The spoke contract (part 3): registration/idempotence, own-id 404, three-case ordering, snapshot + 409 ownership, leased queue + result dedupe, pairing flow + rate limit, contract header gate, role scoping, SSE signal timing, and the conformance kit against the real hub |
| `HubProjectionReadTests.cs` | G.3 hub-read projection: exact `derived` shape on REST list/detail and MCP list_plans/read_plan/get_overview, hub-row overlay despite id dedupe, path/plan-id/slug matching, ambiguity, capability/scope/version gates, v1 envelope classification, host aging (600/601/86400 s, offline, future skew), F.3 reason tokens, categories/counts partition, unchanged stored status/history/filters/predicates, non-fabricating write responses, excluded surfaces |

- `WorkerFixture` (StartWatchers = false) hosts the spoke-contract tests: the fake spoke is an
  HttpClient loop and adds no watchers. In a shared fixture, **every worker claims a unique
  repository name** (`worker_repos.repo_name` is UNIQUE — ownership is exclusive), and
  rate-limit-sensitive tests each use their own source IP (the pairing limit is per source,
  like the login limit).

## Plan projection tests (Phase 2b)

- `PlanProjectionServiceTests.cs` + `SpokeProjectionTransportTests.cs` use `ProjectionTestEnv`
  (`ProjectionTestSupport.cs`): repo-local `.scratch/projection-tests` root, an executable fake
  `scripts/nastv-plan-state.sh`, and no `/tmp`, network, live hub or real NASTV engine. Keep new
  projection fixtures on that pattern; `ProjectionTestJson.Run` builds byte-shape v1 payloads.
- `AgentHqApp.PlanProjection` always passes explicit options (default disabled), so process
  `AGENTHQ_PLAN_PROJECTION_*` env never enables an engine inside another test.
- Background-loop min-interval assertions measure service-side `PlanProjectionService.RunStartTimes`
  (recorded before the child is spawned), not child `runs.log` timestamps: under CI load the first
  child can write its marker ~1s late and make a correct 1s interval look like an ~11ms breach.
  Child-marker comparisons remain valid for single-flight overlap proofs (start/end ordering and
  atomic lock), which do not depend on marker skew.
- The projection-enabled E2E test pre-registers its repository before the spoke host starts
  (`DeferStart` then `StartAppAsync`) so the runner resolves the repo and the forwarder
  advertises `plan-projection` at registration time.
- G.3 hub-read coverage lives in `HubProjectionReadTests.cs` (`HubProjectionReadTests` +
  `HubProjectionReadAgingTests` + `HubProjectionCountsTests`; separate `FleetFixture` instances,
  unique repo names, `FleetService.ProjectionNow` pinned only for aging/clock cases and restored in
  `finally`/`using`). `HubProjectionReadSeed` seeds a worker with `plan-projection` v1, hub plan rows,
  snapshot projections and (optionally) hub-repo registration; it is shared with `PostgresHubTests`.
  `FleetReadTests` covers a spoke row with no capability (`not-projected`/`capability-missing`),
  `WorkerTests.SnapshotDerivedProjection_RoundTrips_ToHubReadSurfaces` covers snapshot→read, and
  `SpokeE2eTests.Wiped_hub_rebuild_carries_derived_projection_from_spoke_snapshot` covers the
  rebuilt hub's fresh read overlay.
