# AgentHQ.Api — feature knowledge

The host: `Program.Main` (process entry, Serilog, port), `AgentHqHost.BuildAsync` (composition),
the REST endpoints, the SSE stream, the MCP tool façade, the hook ingest, and the static web UI.

Behaviour is documented in [docs/features/api.md](../../docs/features/api.md),
[docs/features/events.md](../../docs/features/events.md) and
[docs/features/mcp.md](../../docs/features/mcp.md). This file records the wiring rules.

## Composition

- **`AgentHqHost.BuildAsync` is the only composition root**, used by `Main` and by
  `tests/AgentHQ.Tests/AgentHqApp`. New services, hosted work, endpoints and event wiring go
  there. Wiring something in `Main` only means the tests do not exercise it.
- Startup order in `BuildAsync` is load-bearing: `Migrate()` → `FullSyncAsync()` → register/warm
  watchers and index lessons per repository → start the ZCode watcher → start the spoke forwarder.
  Because the sync runs before `RunAsync`, the port does not open until it finishes — that is the
  13–20 s cold start, and it is intentional: the health check then means "ready", not "listening".
  `Migrate()` must be the FIRST database access: starting the spoke forwarder before it opened
  and queried the SQLite file while DbUp was migrating it (2026-12-27 CI spoke failure).
- `plans.UseSessions(sessionStore.GetAsync)` wires attribution-aware file resolution. Without it a
  work command cannot fall back to the session's own repository.
- `events.Published += hub.PublishAsync` is the only bridge between the event store and SSE.
  `SseHub.PublishAsync` isolates each subscriber: an SSE client that disconnects mid-write
  throws `OperationCanceledException`; that subscriber is dropped at Debug and must never fail
  the event append or the other streams.
- **Content root is `AppContext.BaseDirectory`**, so `wwwroot/` and `Commands/` resolve identically
  under `dotnet run`, systemd and TestServer. Never resolve assets from `Directory.GetCurrentDirectory()`.
- `Main` handles the CLI verbs before starting the server: `--version`, `install-zcode`
  (delegates to `AgentHQ.Commands.ZCode.Runner`, passing the resolved ZCode db path),
  `adopt-plans`, `sync-workflow`, and `reconcile-plans`
  (`AgentHQ.Api.Cli.ReconcilePlans.RunAsync(args.Skip(1).ToArray(), Console.Out)`).
  `ReconcilePlans.RunAsync` takes an explicit `TextWriter`, optional `dbPath` and optional
  `environment` delegate so tests never mutate process-wide env vars; it never calls
  `Migrate()` and rejects non-`sqlite` `AGENTHQ_DB_PROVIDER`.

## Endpoints

- Registered in `ApiEndpoints.MapRepositories/MapSessions/MapPlans`, `AuthEndpoints.MapAuth`,
  `SseEndpoints.MapEvents`, and inline in `BuildAsync` (`/health`, `/overview`,
  `/hooks/zcode/prompts`, `/mcp`).
- **Auth is the first middleware** (`app.UseAuth(options.EdgeToken)` immediately after
  `builder.Build()`), so every route — REST, SSE, MCP, static — is behind it. It is registered
  as a factory (`Use(next => new AuthMiddleware(...))`), not `UseMiddleware<T>(args)`: the
  reflection binder cannot match the string edge-token argument. Loopback (or a null remote —
  the in-memory test server) is trusted with a synthetic admin principal; elsewhere a bearer
  token or the `agent_hq_token` cookie resolves an identity; `POST /auth/login` passes
  anonymously (the rate limit and audit live in `IdentityService`). Edge-forwarded requests
  (matching `X-AgentHQ-Edge` secret) are restricted to `/auth/login` + `/mcp`, everything else
  404 — never 401. After the edge bearer resolves, `AuthPolicy.IsAllowed` still runs
  (`reader` may `/mcp`; `worker`/`ci` on edge `/mcp` are 403). Role enforcement is one
  helper, `AuthPolicy.IsAllowed`, consulted by the middleware; endpoints never re-check
  roles (double-enforcement drifts). Reader MCP names are a second hard grant:
  `ReaderMcpFilters` omits writes from `tools/list` and refuses `tools/call`.
- **MCP tools read the caller via `IHttpContextAccessor`** for attribution (`UpdatePlanStatus`
  records the authenticated username as the actor; loopback keeps `openclaw`).
- **Actor harness is server-side (`Auth/CallerHarness.cs`).** `AgentHqPrincipal` carries
  `CredentialKind` + `Harness`: cookie → `human`, bearer → identity harness else username,
  loopback with a named known session → mirrored session provider (`zcode`), loopback no session
  → `local`. Loopback requests that present a valid bearer/cookie resolve that identity (still
  full-trust `FromLoopback=true`); an invalid loopback token falls back to the admin principal.
  Every write endpoint/MCP tool resolves the harness via `CallerHarness` and ignores any
  client-supplied `harness` (the MCP tools keep a deprecated `JsonElement? harness = null` for
  SDK compatibility; REST request records dropped the property). Routed spoke payloads carry the
  hub-resolved harness; the spoke re-resolves locally when it applies. Identity admin:
  `POST /auth/identities` accepts `harness`, `PATCH /auth/identities/{username}` sets/clears it,
  login/list expose `harness` + `resolvedHarness`; the harness is read per request, not baked
  into tokens. `resolvedHarness` on the login response follows the grant: token → identity
  harness/username, cookie → `human` (cookie is transport-based). `/overview`'s projected
  `hasEvidenceGap` comes from the parsed gap list, not the raw column string.
- **`GET /dashboard` and MCP `get_dashboard` share `DashboardService.BuildAsync`** and must be
  passed the same inputs (including `IBuildStore` for build-step session liveness — the build
  rows are what make Cursor/DSH/external sessions live without a registry row). A new snapshot
  input is added to both registrations, never to one. `finishedMinutes` (default 30, REST clamps
  1..10080; MCP clamps) is the recently-finished window; legacy `windowDays` (default 7, 1..365)
  is accepted for the `finishedInWindow` compatibility count only. Snapshot fields:
  `finishedMinutes`, `windowDays`, `finishedInWindow` alongside the existing buckets.
- **POST /plans** accepts optional `description` (≤240; 422 otherwise) and returns it; GET
  /plans + /plans/{id} expose `description`; /plans/{id} also returns `writeups` (the plan's
  linked completion evidence). `/api/feature-writeups` accepts optional `planId`/`howToView` with
  validation; `GET /api/feature-writeups/plan/{planId}` lists a plan's write-ups. MCP
  `submit_plan`/`get_dashboard`/`feature_writeup_record` expose these as optional `JsonElement?`
  parameters parsed in the body (the boolean-filter binding pattern extended for
  backward-compatible optional inputs; see MCP section / docs/features/mcp.md).
- **The `/events` route is special-cased** (`MapEvents` streams SSE; `?sinceSeq=` switches to JSON)
  — do not add `MapGet("/events", …)` elsewhere; minimal APIs reject a duplicate route at startup.
- **JSON policy** is set once in `BuildAsync` (camelCase, nulls omitted). Event payloads use
  `AgentHqEvent.JsonOpts`, which matches it.
- **Ways to move a status**: `PATCH /plans/{id}/status` (manual, records the
  equivalent `PATCH:/<command>` in history), `POST /plans/{id}/commands` (a `/plan` command with
  attribution — what the UI uses), and `POST /plans/{id}/close-archived` (MCP
  `close_archived_plan`: archive gate, re-point, mark done). All call `PlanService` /
  `FleetService`; never update a store directly from an endpoint.
  `POST /plans/{id}/retire-duplicate` (MCP `retire_duplicate_holder`) deletes a watcher
  duplicate (`{slug}-N`) on an archive path, or on a live path the canonical row still
  owns; it does not move status.
- `PATCH /plans/{id}/status` with `blocked` toggles the orthogonal flag instead of moving the
  lifecycle. The two modes are mutually exclusive in one request.
- Inputs are nullable record parameters bound from the body; missing fields are legitimate. Validate
  the ones that are required and return the error shape `{ok:false, error:"…"}` with `422` for rule
  refusals and `400` for malformed input.

## SSE / SseHub

- `SseHub` is an in-process fan-out; replay comes from the `events` table. Subscribers are registered
  **before** the replay query in `HandleEventsAsync`, so an event appended in between is not lost.
  Overlap is suppressed by sequence comparison, and clients dedupe by `id:` anyway.
- Each message is formatted as `id: <seq>`, `event: <type>`, `data: <payload>`. The event name *is*
  the type — the web UI depends on that to route known events and to surface unknown ones.
- Heartbeat comment every 15 s keeps idle proxies and browsers from dropping the connection.
- `WriteAsync` must honour `ctx.RequestAborted`; a disconnected client otherwise leaks a subscriber.

## Hook ingest (`HookFeedService`)

The order is the contract:

1. `session_id` and `cwd` are required → `400`.
2. Resolve the repository from `cwd` (longest prefix) → `422` if none.
3. Resolve the session from the mirror, else directly from the provider (and mirror it) → `422` if
   unknown. This race-handling is why a fast `/plan` right after a session starts still attributes.
4. Parse `/plan <cmd> <file>`; non-matching prompts return `{ok:true, matched:false}` and are ignored.
   The colon-form workflow prompt `/plan:done <file>` is deliberately ignored here (matched=false,
   no state move): the workflow closes `verified → done` with facts via `update_plan_status` /
   `record_plan_outcome` after landing; the space-form `/plan done` still enters done with no
   facts (flagged-backfill fallback).
5. Apply the command; resolve errors and rule refusals return `422` **and** record `hook.rejected`.
   Step 5 is where the registration gap closes: the shared resolver
   (`PlanService.ApplyCommandByFileAsync`) adopts an argument that names a real markdown file
   (or a direct plans subdirectory's alphabetically-first file) before rejecting it — the
   rejection now covers only paths that do not exist, sit outside the plans directory, or are
   `lessons.md`. Adoption links the adopting session for non-work commands (work commands link
   in `ApplyCommandAsync` as before); a derived-slug collision registers under a suffix and
   the warning rides the response and `plan.created`.

**Every rejection path calls `RejectAsync`** — the event is how "I ran `/plan` and nothing happened"
is diagnosed. A new failure mode added here must record one too.

## MCP

- Tools live in `Mcp/AgentHqTools.cs`; `WithToolsFromAssembly()` discovers them.
- **Required parameters use sentinels; backward-compatible optional inputs use `JsonElement?`.**
  Required string/number parameters keep empty-string / `long.MinValue` sentinels converted in
  the body — the SDK's binding fails on a missing optional argument. Boolean filters (`ready`,
  `blocked`) and backward-compatible optional inputs — `get_dashboard`'s `windowDays` /
  `finishedMinutes`, `submit_plan`'s `description`, `feature_writeup_record`'s `planId` /
  `howToView` — are declared `JsonElement? ... = null` and parsed in the body: omitted/`null`
  means not supplied/default; wrong types return the tool's error object. Update
  docs/features/mcp.md when adding one. A `string` parameter fails in
  the SDK marshaller when clients send JSON booleans (the live `list_plans` failure), and a
  non-nullable `JsonElement` default breaks tool-schema generation.
- **Fleet reads go through `FleetService`** (`Infrastructure/Services/FleetService.cs`): it
  merges hub-local repositories/plans with spoke projections (`worker_repos`/`worker_plans`/
  `worker_history`/`worker_lessons`) and routes submits/status/metadata to spoke-owned repos.
  A new read or write path that touches repositories/plans must use it, not `IRepositoryStore`/
  `IPlanStore` directly, or the MCP/REST façade goes blind to paired spokes again.
  `close_archived_plan` goes through `FleetService.CloseArchivedAsync` so hub-local plans
  apply immediately and spoke-projected plans route downward.
  `retire_duplicate_holder` goes through `FleetService.RetireDuplicateHolderAsync` the same way.
- **Descriptions are the interface**: each carries the contract and the etiquette (use
  `updatedSince`, use `ready=true`, prefer `get_events(sinceSeq, types)` with `types=""` for every type over re-listing).
- **Claim/scope tools**: `claim_plan`, `release_plan`, `set_plan_write_scope` go through
  `FleetService` like the REST claim/release/write-scope routes. `list_plans` `includeClaimed` is
  an optional boolean `JsonElement?`; `submit_plan` keeps `description` and `writeScope` as
  optional `JsonElement?` (`writeScope` accepts a JSON array or comma/newline string) so existing
  clients that omit both keep working; rows carry `claimedBy`/`claimedAt`/`claimWorktree`/
  `claimBranch`/`writeScope`/`clashes` on list/read/dashboard payloads.
- **Done gate / evidence gaps / backfill** (report-evidence): write paths resolve the actor
  harness server-side and drop client authority; `read_plan`/`list_plans`/`/plans`/`/overview`
  expose `factsBackfilled`, `evidenceGaps`, `hasEvidenceGap`; `get_daily_digest` items add
  `factsBackfilled`, `evidenceGaps`/`hasEvidenceGap`, `transition.backfill`, and the result adds
  a top-level flattened `evidenceGaps`. `PlanDoneGate` refusals surface as `422` /
  `{ok:false,error}` naming missing `userImpact`/`origin`.
- **`JsonElement` payloads must be serialized to text** in tool results (see `GetEvents`), or the
  SDK renders `{"ValueKind": …}`.
- **MCP results are camelCase on the wire whatever you author** — the SDK serializer applies the
  naming policy. Author anonymous property names camelCase so the code reads like the wire
  (`Mcp/ExchangeTools.cs` is the example; tests assert camelCase).
- `GetGuide`'s `GuideText` and the server `ServerInstructions` are the layered guidance model: keep
  them consistent with the behaviour, and with `docs/features/mcp.md`.
- Feature write-up MCP tools live in `Mcp/FeatureWriteupTools.cs` and call `FeatureWriteupService`.
  Listing unseen must not mark items seen. Video bytes go to `/data/feature-videos`, never `BlobStore`.

## Logging

- Serilog is configured in `Main` (console + daily rolling file, 10 files × 10 MB) with a
  `Subsystem` property context. Bootstrap logging exists so failures before the host is built are
  visible.
- ASP.NET Core request logging is muted to `Warning` by `AGENTHQ_LOG_ASPNET`; the log is for
  Agent HQ's own events, not access logs.
- `UseSystemd()` adds journal integration and graceful SIGTERM; the unit sends SIGINT
  (`KillSignal=SIGINT`) with `TimeoutStopSec=10`.

## Spoke routes (part 3, distributed)

- `WorkerEndpoints.MapWorkers` registers the `/workers/` + `/ci/` routes; `ContractMiddleware`
  (`app.UseContractHeader`, right after `UseAuth`) gates the whole group on
  `X-AgentHQ-Contract` — missing/unknown major → 400 naming both versions. **Loopback is
  exempt** (trusted perimeter, same rule as auth): the local test host and local curl need no
  header, remote clients always do.
- **Own-id scoping is per-request, not a role**: `ResolveScopedAsync` resolves the caller's
  worker via identity → `WorkerService.GetByIdentityAsync` and 404s anything else — unknown
  and foreign ids are indistinguishable. Loopback/admin may address any id.
- Pairing create + poll are the **only anonymous contract routes** (exempted in
  `AuthMiddleware`, not in `AuthPolicy`); approve requires `IsAdmin` → 401. They are not on
  the edge allowlist, so through the edge they stay 404.
- Worker identity binding: wherever a `worker`-role identity is created (the
  `/auth/identities` endpoint, pairing approval) call `WorkerService.EnsureForIdentityAsync` —
  one worker record per identity, from the moment the identity exists.
- `release.available` fans out in `BuildAsync` at startup when `hub_state.release.version`
  differs from `WorkerService.HubVersion` (assembly version, not informational). The stored
  value is written on every start.
- The web UI's pairing approve sends `X-AgentHQ-Contract: 1` — contract tests pin it.

<!-- agent-hq -->
## Development is managed via Agent HQ

Plans live in `docs/plans/` and move through a managed lifecycle (`/plan` commands).
Before working: read `docs/plans/lessons.md` — the repository's accumulated lessons.
The Agent HQ MCP tools are self-describing; orient with `get_overview`.
## Report metadata MCP/REST surface (plan-report-metadata)

- New MCP tools: `set_plan_metadata` (optional JsonElement? per field; omitted = unchanged,
  `""`/`[]` = clear), `set_plan_blocked` (`blockedReason` preferred, `reason` accepted as an
  alias), `record_plan_outcome`, and read-only `get_daily_digest` (in
  `ReaderMcpCatalog.ReadTools`; `since < until`, max 31 days). New write tools are in
  `RefusedTools`. Optional `harness` (`JsonElement?`) on the write tools is deprecated and
  ignored — the harness is resolved server-side (see `CallerHarness`). `close_archived_plan`
  accepts optional outcome facts
  (`verifiedBy`/`verifiedAt`/`landedSha`/`deployedSha`/`deployRunId`/`doneAt`) + `harness`,
  persisted on the done transition; `doneAt` defaults to now on entering done. Entering done
  requires `userImpact` + `origin` (archived file header counts); gaps are recorded at done.
- REST: `PATCH /plans/{id}/metadata`, `POST /plans/{id}/outcome`, `POST /plans/{id}/close-archived`
  and `PATCH /plans/{id}/status` gained blockedReason/waitingOn/harness/outcome facts; all route
  spoke-projected plans to the owning spoke via FleetService (facts/harness ride the routed
  close/outcome commands). `GET /plans`, `/plans/{id}`, `/overview` and `/dashboard` expose
  title/summary/userImpact/origin/waitingOn/relationships/done facts; `/overview` adds a
  `waitingOn` count summary. `GET /plans/{id}`'s `dependsOn` and compatibility `dependencies`
  both carry the projected relation list for spoke plans; `read_plan` uses the same list.
- Invalid `waitingOn` is a synchronous 422/`ok:false` on block AND unblock (validated in
  `FleetService.SetPlanBlockedAsync` and `PlanService.ApplyBlockAsync`); unblocking clears it.
- `set_plan_metadata` scalars validate the same way before routing (422/`ok:false` synchronously).
  `get_daily_digest` `since`/`until` are MCP string parameters: ISO-8601 or a NUMERIC STRING of
  epoch milliseconds (a JSON number fails the SDK binding; docs/description say so explicitly).
  The activity feed's `describe()` marks `plan.reconciled` with `[housekeeping]` like
  bulk/superseded.

## Plan projection wiring (Phase 2b transport)

- `AgentHqOptions.PlanProjection` (explicit) wins over `PlanProjectionOptions.FromEnvironment`; the
  service is registered only in spoke mode on SQLite (the cache-of-record tables are SQLite-only).
  Invalid options or a PG spoke log an error/warning and register no service, so no capability is
  advertised. `SpokeOptions.FromEnvironment` also parses the projection options.
- Startup order: migrations/backfills → start watchers (which mark the configured repo dirty and
  create the `.state` watcher) → wire `ProjectionChanged` to `SpokeForwarder.MarkProjectionSnapshotDirty`
  → start `PlanProjectionService` → start the forwarder. The service's first engine run is async and
  does not block startup; the first snapshot therefore sees startup-downgraded cached rows.
- `SpokeSnapshotBuilder` and `SpokeForwarder` receive the service optionally; the forwarder adds the
  `plan-projection` capability only when the configured repo resolves (missing/ambiguous/non-docs
  plans dir withholds it and logs). `MarkProjectionSnapshotDirty` pokes the existing debounced loop;
  do not append a synthetic `plan.projection_changed` event. Known v1 residual: capability is
  computed only when the spoke registers; a repository registered after pairing refreshes
  engine/snapshot data but is not re-advertised on an ordinary restart with persisted pairing state.
  Recovery requires fresh pairing state (or hub-404 re-registration); a restart re-advertises only
  when pairing state was not persisted.
- Disposal: `PlanService.Watchers` includes both watcher kinds; Program disposes them on
  ApplicationStopping. Tests construct `PlanProjectionOptions` explicitly (`AgentHqApp.PlanProjection`
  defaults to disabled) so process env never starts an engine in an unrelated test.

## Plan projection hub-read wiring (G.3)

- `ProjectionWire` (new, `src/AgentHQ.Api/ProjectionWire.cs`) is the single wire mapper for the
  §D.4 outer `derived` object and the MCP `get_overview` `derivedComparisonCounts`. Outer keys are
  explicit camelCase; nullable outer members stay nullable (REST `WhenWritingNull` and the MCP SDK
  omit them; tests normalize absent→null). `PlanDerivedView.Projection` is a `JsonElement?`, so the
  inner engine block is emitted verbatim (snake_case, explicit nulls preserved) — never re-cased or
  null-stripped.
- Required read surfaces carry `derived`: REST `GET /plans` (`PlanListItemJson`), REST
  `GET /plans/{id}` (detail object), MCP `list_plans` (`PlanRowJson`), MCP `read_plan`, and MCP
  `get_overview` (its `plans`/`blocked`/`verificationQueue` rows via `PlanRowJson` plus the
  top-level counts). `FleetService` always populates `PlanView.Derived` for those list/detail rows.
- `PlanListItemJson` is reused by write responses (`PATCH /plans/{id}`, metadata patch, outcome,
  close-archived, etc. via `PlanViewOf`); those views have no `Derived`, so the helper omits
  `derived` and write responses never fabricate `not-projected`. Do not invent derived in writers.
- Explicitly excluded in Phase 2: REST `/overview`, REST `/dashboard`, MCP `get_dashboard`, and
  Board wire shapes. Tests assert those surfaces contain no `derived`/`derivedComparisonCounts`.
- Hub aging/comparison is computed in Infrastructure (`FleetService.ProjectionNow` is the clock
  seam); the API only serializes. No filter/status/history/write behavior changes.
- Tests: `HubProjectionReadTests.cs` (REST/MCP exact shape, hub-row overlay, matching, gates,
  aging, reasons, counts, unchanged state/writes/excluded surfaces), `FleetReadTests` spoke
  not-projected read, `WorkerTests` snapshot→read round-trip, `SpokeE2eTests` wiped-hub rebuild,
  `PostgresHubTests.HubRead_DerivedOverlay_RoundTrips_On_Postgres`.
