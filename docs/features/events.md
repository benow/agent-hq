# Events and the activity feed

Everything that happens in Agent HQ — a plan submitted, a status moved, a plan blocked, a session
touched, a `/plan` prompt rejected — becomes a row in one durable, ordered event log. The log is
the hub's heartbeat: it is what the web UI's activity panel shows, what a project-manager agent
polls to stay current, and what an integration streams from when it wants live updates.

## Two ways to read the log

Both read the same rows from the same table; the difference is how you want them delivered.

| Mode | Request | Shape | Use it when |
|---|---|---|---|
| **Stream** | `GET /events` | `text/event-stream` (SSE) | You can hold a connection open and want pushes |
| **Poll** | `GET /events?sinceSeq=N` | JSON `{ events, lastSeq }` | You are an MCP-only or turn-based consumer |

```bash
# one cursor query per turn — the project-manager agent's rhythm
curl -s 'http://127.0.0.1:5317/events?sinceSeq=1042&types=plan.status_changed'

# live stream, resuming from where you left off
curl -N 'http://127.0.0.1:5317/events' -H 'Last-Event-ID: 1042'
```

Both accept `?types=a,b,c` to filter by event type.

### Streaming details

Each SSE message is named by its event type and carries the event's sequence number as its
`id:` line, so a browser's `EventSource` reconnects with `Last-Event-ID` automatically and gets
only what it missed:

```
id: 1043
event: plan.status_changed
data: {"planId":"…","slug":"…","from":"implementing","to":"implemented","actor":"ses_…"…}
```

- A `retry: 5000` hint is sent when the connection opens.
- A `: heartbeat` comment is sent every 15 seconds so idle connections stay alive.
- Replay reads **to the current position** in one pass. A client that reconnects with an old
  cursor cannot silently resume far behind live — there is no small replay window.
- Subscribers are registered *before* the replay query runs, so an event appended in between is
  not lost. Overlap between replay and live is de-duplicated by sequence number.

The connection carries no per-client state; if it drops, reconnect with the last `id` you saw.

## Event types

| Type | Emitted when | Payload highlights |
|---|---|---|
| `plan.created` | A plan is submitted | `planId`, `slug`, `name`, `title`, `summary`, `userImpact`, `origin`, `repositoryId`, `status`, `progress`, `slugWarning`, `warnings` |
| `plan.status_changed` | A genuine lifecycle transition (commands, PATCH, MCP; defer, abandon, reactivate) | `seq`, `at`, `type`, `planId`, `slug`, `fromStatus`, `toStatus` (+ `from`/`to`), `actor`, `actorType`, `actorSessionId`, `actorHarness`, `command`, `gitHead`, `note`, `separationOfDutiesWarning` |
| `plan.bulk_status_changed` | Bulk/reconcile/archive-sweep status corrections (ledger reconcile, `close_archived_plan`) — housekeeping, never a fake `plan.status_changed` | same shape as `plan.status_changed` plus `bulk: true` |
| `plan.metadata_changed` | An explicit metadata write (`set_plan_metadata`, `PATCH /plans/{id}/metadata`) | `planId`, `slug`, `changed`, `title`, `summary`, `userImpact`, `origin`, `waitingOn`, `actor`, `actorHarness`, `note`, `warnings` |
| `plan.superseded` | A supersession relation was recorded (`supersedes` / `supersededBy`) — housekeeping | `planId` (the superseded plan), `slug`, `supersededBy {id, slug}`, `actor`, `actorHarness`, `note`, `bulk: true` |
| `plan.outcome_recorded` | Done-state facts recorded without a status move | `planId`, `slug`, `status`, `landedSha`, `deployedSha`, `deployRunId`, `verifiedBy`, `verifiedAt`, `doneAt`, `actor`, `actorHarness`, `note`, `backfill` (true when recorded on an already-done plan), `factsBackfilled` |
| `plan.file_changed` | A registration was re-pointed at another plan file (manual re-point, archive move, or `reconcile-plans`) | `planId`, `slug`, `from`, `to`, `actor` (`"reconcile"` for reconcile re-points) |
| `plan.reconciled` | `reconcile-plans --apply` changed a plan's priority from `docs/outstanding-work` | `planId`, `slug`, `repositoryId`, `priority`, `previousPriority`, `matchedOutstanding`, `reason`, `actor`, `actorType`, `actorHarness` (`"reconcile"` / `"local"`) |
| `plan.blocked` | The blocked flag is set | `seq`, `at`, `type`, `planId`, `slug`, `fromStatus`, `toStatus`, `actor`, `actorType`, `actorSessionId`, `actorHarness`, `note`, `reason`, `status`, `blockedReason`, `waitingOn` |
| `plan.unblocked` | The blocked flag is cleared | same envelope; `note`/`reason` is the resolution; `blockedReason`/`waitingOn` cleared |
| `plan.updated` | The plan **file** changed outside Agent HQ (an agent edited it) | `version`, `progress`, `reason: "external-edit"` |
| `plan.session_linked` | A work command claimed a plan for a session | `planId`, `sessionId` |
| `session.created` | A session first appears in the mirror | `sessionId`, `title`, `repositoryId`, `status` |
| `session.updated` | Session metadata that consumers act on changed | `sessionId`, `title`, `lastOutcome`, `status` |
| `hook.rejected` | A `/plan` prompt could not be applied | `sessionId`, `reason`, `prompt` (truncated) |
| `build.snapshot` | Collector snapshot ingested | `collectedAt` |
| `build.step` | A named step started, ended or failed | `step`, `phase`, `durationMs`, `skipped`, `session`, `resource`, `sha`, `operationId`, `attempt`, `eventId`, `incomplete`, `startedAt`, `endedAt` |
| `build.problem` | A build-system problem opened or repeated | `fingerprint`, `title`, `detail` |

The ledger reconciliation CLI is a fourth actor type: `reconcile` appears as `actorType` (and
as `actor` when there is no session); `actorHarness: "local"` rides the `plan.bulk_status_changed`
and `plan.reconciled` events it emits (the `plan.file_changed` event carries only the `actor`,
not a harness), with `command = "/plan abandon"` for duplicate and stale-row abandons and
`command = "reconcile"` for mark-done corrections; `plan.reconciled` carries the priority
change reason, for example `"outstanding-work P1=200: epg/matcher-p3-p5"` or
`"no open outstanding-work match"`. See [Ledger reconciliation](plan-lifecycle.md#ledger-reconciliation).

### Envelope, harness, notes and housekeeping

Every event payload is enriched at append with `seq`, `at` and `type` (the same values as the
event row / SSE frame), so an event extracted from the stream is self-describing. Status
transition, blocked/unblocked, metadata, outcome and claim/release events carry
`actorHarness`, resolved server-side from the authenticated caller: cookie session → `human`,
bearer token → the identity's harness else its username, loopback hook-feed session → the
mirrored session's provider (`zcode`), loopback with no session → `local`. A client-supplied
`harness` is ignored; new writes never store `unknown` (it survives only on legacy rows), and
the hub never guesses a harness from a session UUID. Notes are stored as one line (whitespace
collapsed). Bulk/reconcile/archive and supersession work uses the distinct
housekeeping event types above (`plan.bulk_status_changed`, `plan.superseded`, `plan.reconciled`);
`get_daily_digest` marks those items `housekeeping: true`. The digest item also carries
`factsBackfilled`, `evidenceGaps`/`hasEvidenceGap`, and `transition.backfill` (true only for
`plan.outcome_recorded` on an already-done plan); `plan_evidence_gaps` rows are recorded at the
done transition and read from the plan/digest queries, not appended as events. The activity feed's `describe()`
renders them with a `[housekeeping]` prefix.

Two distinctions are easy to miss:

- **`plan.status_changed` vs `plan.updated`.** The first is a decision by an actor; the second
  is the document changing. An agent ticking checkboxes or appending to the Status Log produces
  only `plan.updated`. Agent HQ's own writes (submit, `PUT /content`) produce neither — they
  update the indexed hash in the same step, which is how self-writes are suppressed and how a
  burst of file-system events for one edit becomes at most one version bump.
- **`session.updated` is signal-shaped.** ZCode bumps a session's `time_updated` on every
  internal step. Agent HQ emits an event only when title, task type, last outcome, archive state
  or repository actually changed, so the stream stays readable.

## How changes are noticed

Three mechanisms feed the log:

1. **Agent HQ's own actions.** Submitting, transitioning, blocking — every service method
   appends its event synchronously as part of the action.
2. **Plan files.** A file-system watcher covers each registered repository's plans directory.
   An edit that changes the content hash bumps the plan version and emits `plan.updated`. Edits
   to `lessons.md` re-index the lessons instead.
3. **The ZCode database.** A watcher covers the ZCode database directory (`db.sqlite` and its
   WAL side files). After a 500 ms debounce it compares SQLite's `data_version` on a dedicated
   long-lived connection, and only if it changed runs the session diff. A one-minute
   `data_version` check is the backstop for dropped watch events. `data_version` is
   per-connection, which is why the watcher holds its own connection open rather than borrowing
   one from a pool.

If you are debugging "the activity panel did not show X", ask which of the three should have
produced it — Agent HQ action, plan-file edit, or session change — and check the corresponding
subsystem in the logs.

## The activity panel

The web UI's **Activity** button opens a live tail built on the stream: it connects with
`/events?lastEventId=<last seen>`, shows new events as they arrive, and counts events that
arrived while the panel was closed on a badge.

When the service restarts, the panel does not lose events: it falls back to `?sinceSeq=` polling
every two seconds and probes the stream until it comes back. Event types it does not know about
still appear — the UI listens for the default SSE channel and scans for unknown types — so a
new event type added later (by a future version) is visible without changing the UI.

See [Web UI](web-ui.md#activity) for the interaction details.

## Retention

The event log grows without bound by design: it is the audit trail, and it is small (one row per
significant action, not per request). If it ever matters, the table can be trimmed to a
sequence floor — but anything that trims it must keep `lastSeq` monotonic, because clients
reconnect by cursor.

## See also

- [Plan lifecycle](plan-lifecycle.md) — which transitions produce which events
- [MCP tools](mcp.md#the-orientation-rhythm) — `get_events` and the catch-up rhythm
- [API reference](api.md#events) — exact parameters
