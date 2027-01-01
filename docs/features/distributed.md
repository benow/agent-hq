# Spokes (part 4): the spoke host, the forwarder, and the failure model

Extends [the wire contract](distributed-contract.md) (part 3). Where part 3 defined the protocol,
this page documents the shipped spoke: the same application in a different mode, the
outbox, and what breaks when.

## The mode switch

`AGENTHQ_HUB_URL` set → the process runs as a **spoke** beside an agent implementation:
engine, watchers, provider, hook ingest and `PlanService` stay live on loopback; public
surfaces (web UI, MCP, REST reads, SSE, auth, admin bootstrap) are withheld — they are the
hub's, one truth. Unset, the process is exactly today's hub: **the rollback plan is
unsetting one variable and restarting.**

In tests (and any embedded host), spoke mode can be chosen explicitly through
`AgentHqOptions.SpokeHubUrl`, which takes precedence over the environment — one fixture's
`AGENTHQ_HUB_URL` must never push another host into spoke mode.

## The forwarder (`SpokeForwarder`)

- **Pairing/registration**: persisted credentials (`<dataDir>/spoke/worker.json`) are
  adopted on boot; a fresh spoke registers (capabilities claim its repositories by name).
  A heartbeat that answers 404 means the hub no longer knows this worker (wipe/rebuild):
  the spoke re-registers **with the same token** and the mid-log cursor then triggers the
  snapshot rebuild. The token is never discarded on this path — discarding it would strand
  the spoke unpaired.
- **The outbox is the local `events` table** — append-only, seq-ordered, committed
  transactionally with the change each row describes. A persisted drain cursor (worker
  state kv `spoke.drain.cursor`) walks it; there is no second table and no enqueue hook,
  so there is no crash window. **The cursor is gap-free by construction**: the hub's
  `nextExpected` only advances over applied deltas, so no row may ever be skipped —
  hub-machinery event types are prevented at their append sites in spoke mode
  (`release.available` is hub-only; the spoke learns releases from the hub's stream).
- **Drain**: batches of 200, in `originSeq` order, reactive (the event store's `Published`
  wakes the loop) and swept each heartbeat. A 422 rewind-to-`expected` recovers both
  ack-lost resends and replays; the origin key makes them no-ops at the hub.
- **Reconcile**: never assume the hub holds this spoke's history. Heartbeat
  `lastAcceptedSeq == 0` + a non-empty local log + a non-zero cursor → bulk snapshot
  (repos, plans **with markdown**, history, sessions, lessons, event tail). A zero cursor
  (fresh spoke) just drains from seq 1.
- **Projection refresh**: the hub's board and lens (worker projections) travel only in
  snapshots, so plan/session events also mark the projections dirty and the loop re-snapshots
  after a 5 s quiet period. The loop's idle wait is bounded by that refresh deadline — not by
  the heartbeat alone — so an adoption on the spoke is on the hub board within ~10 s without
  waiting for the next event or the 300 s heartbeat
  (`SpokeForwarderTests.LocalAdoptionRefreshesTheHubProjectionReactively`).
- **SSE-first down-link** (contract rule 0): one `GET /events` stream with the worker
  token; `commands.pending` triggers an immediate claim even when the last heartbeat reported
  `commandsPending = 0` (that count is stale until the next 300 s beat); `Last-Event-ID`
  replays on reconnect; backoff 1→30 s. The heartbeat long-poll claim loop is the fallback
  and never depends on the stream.
- **Commands**: claimed through the leased route, executed through `PlanService` — the same
  one path the hook feed uses — with the envelope's actor as attribution. `plan.command`
  payloads: a `prompt` (typed `/plan` command), `submit: true` (markdown submit — the
  spoke writes the plan file and registers it, because the tree lives here), `meta: true`
  (priority / implementing-session update applied to the spoke's own row), or
  `closeArchived: true` (archived-plan close: re-point + mark done on the spoke's own
  row), or `retireDuplicate: true` (delete a watcher-created duplicate holder; the file
  stays). Results post back with the contract's result hash; outcome events replicate
  upward like any others.

## Command routing (hub side)

A UI action (`POST /plans/{id}/commands`) or a submit (`POST /plans`) whose repository is
claimed by a spoke queues downward (`202 { routed: true, workerId, commandId }`) instead of
applying at the hub — the spoke's engine owns the files. Repositories no spoke claims apply
locally exactly as before. Adoption (`filePath`) of a spoke-owned repository is refused:
the file lives on the spoke.

**The read switch (`FleetService`)**: REST reads and the MCP tools merge hub-local rows with
the spoke projections. `GET /repositories`, `GET /plans`, `GET /plans/{id}`,
`GET /plans/{id}/content`, `GET /repositories/{id}/lessons`, the MCP read tools and
`get_overview` all see spoke-owned repositories and projected plans (marked with `worker`),
so a lens consumer does not have to know which store holds a plan. Submits, manual status
changes and metadata updates for spoke-owned repositories/plans route downward from both
REST and MCP — status changes are translated to the equivalent `/plan` command via the state
machine, metadata updates ride a `meta: true` plan.command payload the spoke applies to its
own row, `close_archived_plan` rides a `closeArchived: true` payload the spoke applies
where the archived file lives, and `retire_duplicate_holder` rides a `retireDuplicate: true`
payload. Spoke lessons are attributed per repository: the snapshot carries `repositoryId`
(`worker_lessons.repository_id`, migrations SQLite 0008 / Pg 0006), and pre-attribution rows
fall back to the owning worker's lesson set.

## Degradation (each row backed by named tests)

- Hub down → `/plan` applies locally; events queue; nothing errors into the hook path.
- Hub returns → ordered drain, exactly once; a further quiet cycle is a no-op
  (`SpokeE2eTests.Local_first_when_hub_down_then_exact_once_drain`).
- Hub wiped → operator re-pairs (same token at the fresh hub) → re-registration + snapshot
  rebuild + resumed drain (`SpokeE2eTests.Wiped_hub_is_rebuilt_from_the_spoke_snapshot`).
- SSE drops → long-poll keeps commands flowing; reconnect replays from `Last-Event-ID`.
- Routed command → executes on the spoke with the ORIGINAL actor in history, result posted,
  outcome event on the hub stream
  (`SpokeE2eTests.Routed_command_round_trip_through_sse`,
  `SpokeForwarderTests.Routed_command_executes_locally_and_the_actor_passes_through_to_history`).
- **Routed refusal is loud, never silent** (hq-close-stall): a routed plan mutation no longer
  returns `202 routed=true` blind. The hub bounded-waits (90 s) on the command row: a spoke-side
  refusal — the state machine or the done gate rejecting a routed `verified → done` — comes back
  through the same REST/MCP call as `422` carrying the spoke's own message, and every failed
  command result also appends a durable `command.failed` event to the hub stream so `get_events`
  and the digest see it even when the caller is long gone. Past the wait window (spoke offline or
  on the heartbeat fallback) the caller gets the legacy `202` with the `commandId`.
  (`FleetReadTests.RoutedDoneRefusedBySpokeSurfacesLoudly`,
  `FleetReadTests.RoutedCommandSuccessResolvesAsRoutedOk`.)

## Operations

- `ops/spoke.env.example` → copy to `~/.local/share/agent-hq/spoke.env` (the unit reads it
  via `EnvironmentFile=-`, absent file = hub mode). Deploy the unit as
  `SERVICE=agent-hq-spoke scripts/agent-hq-deploy.sh install`.
- Diagnostics: the forwarder logs under `Subsystem=provider` — pairing, heartbeats, drain
  batches, rewind, recovery are all logged; a hub outage degrades the up-link and never
  blocks prompting.
- **Plan projection (Phase 2b transport, contract v1):** off by default and SQLite-spoke only.
  Set `AGENTHQ_PLAN_PROJECTION_ENABLED=true` plus `AGENTHQ_PLAN_PROJECTION_REPOSITORY` (a
  registered repo id or repo name with a `docs/plans` directory) in `spoke.env`; the remaining
  `AGENTHQ_PLAN_PROJECTION_*` keys are documented in `ops/spoke.env.example`. The spoke runs
  `scripts/nastv-plan-state.sh --repo <root> [--fetch-branches|--no-fetch] shadow --json` at
  startup and on receipt/plan-file/archive/reconnect triggers (no periodic refresh, no skip-cache),
  caches the last-good envelopes in `plan_projection`/`plan_projection_run`, advertises the
  `plan-projection` capability (`schemaVersion:"1"`, resolved repo name) alongside `plan-engine`,
  and attaches `derivedProjection` to snapshot plan rows for the configured repo only. Snapshot
  rows keep stored status/history unchanged. The **hub read overlay (G.3)** is implemented:
  REST `GET /plans` / `GET /plans/{id}` and MCP `list_plans` / `read_plan` / `get_overview` carry
  the exact §D.4 `derived` object (hub rows overlay the spoke projection even when ids collide;
  capability/scope gates, path/plan-id/slug matching with no guessing, v1 envelope validation,
  hub aging at 10 min / 15 min offline / 24 h, comparison categories and F.3 reasons), and MCP
  `get_overview` adds `derivedComparisonCounts` (fresh-only, partitions the set). Stored
  status/history and the ready/now/status predicates are unchanged; write responses that reuse the
  list serializer never fabricate `derived`; REST `/overview`, REST `/dashboard`, MCP
  `get_dashboard` and Board wire shapes stay derived-free (Phase 2 exclusion). Engine runs are
  hard-timeout bounded, validate v1 strictly, preserve last-good rows on
  failure, and log start/finish/exit/fetch/state/error under `Subsystem=projection`.
  **Known v1 residual:** the capability is computed only when the spoke registers. A repository
  registered after pairing triggers engine runs and snapshot data, but does not re-advertise
  `plan-projection` on an ordinary restart while pairing state persists: recovery requires fresh
  pairing state (or a hub-404 re-registration); a restart re-advertises only when pairing state
  was not persisted. Until then hub reads may report `capability-missing` for that process.
