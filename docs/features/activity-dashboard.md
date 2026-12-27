# Activity dashboard

The activity dashboard is Agent HQ's answer to "what is being worked on right now, what is
queued next, what was just finished, and what needs attention?" It is one server-computed
snapshot exposed over REST (`GET /dashboard`) and MCP (`get_dashboard`), rendered as the Board
view in the existing web shell, and kept live by the existing `/events` stream.

The buckets are **definitions, not UI state**. They live in `PlanBoard` in
`src/AgentHQ.Core/Plans/PlanBoard.cs`; the endpoint, the MCP tool and the browser read the same
result. The browser never re-derives a bucket, ordering or readiness rule.

## Where it comes from

- **Plans**: `FleetService.ListPlansAsync` — hub-local rows plus every paired spoke's
  projection (`worker_plans`). The dashboard is fleet-wide by construction; it is never a read of
  hub tables only.
- **Dependencies**: hub-local `plan_dependencies` edges. Spoke projections do not replicate
  dependency edges (same limitation as the Ready filter and `read_plan`), so a projected plan's
  dependency list is empty and its readiness is status + blocked only.
- **Sessions**: the hub's session mirror plus the session projections of **online** spokes
  (the same source `/overview`'s `recentSessions` pulse uses). A session is **live** when it was
  touched within the last 30 minutes — the same rule as `SessionStore.DeriveStatus` and the
  session pulse. An offline spoke's sessions are stale by definition and cannot make a plan
  "live".
- **Build activity**: `build_step_events` rows in `IBuildStore` (the last
  `PlanBoard.BuildLiveMinutes` = 15 minutes). A session with a `build.step` in that window is
  live even when the tool-session registry has never seen it (Cursor `bc-…`, DSH and other
  external agents emit build steps without a registry row). Those rows are projected as
  sessions with source `build`; liveness is by source (30 min registry, 15 min build), and a
  plan whose session is in either is live. `activeSessions` reports `source: "build"` when the
  build step is what makes it live, `"registry"` when the registry row is fresh (the stronger
  source, even if a build step is also present).
- **Finish time**: `plans.finished_at` (unix ms), set when a plan enters `verified` or `done`
  and cleared when it leaves. Spoke projections carry the same column through `worker_plans`
  (and the snapshot). Plans that were already terminal when the migration ran were backfilled
  from `updated_at`.
- **Terse description**: `plans.description` / `worker_plans.description`, explicit or derived
  deterministically at creation from Summary/Decision/Goal; cards carry it for the one-line
  heading context.

## `GET /dashboard`

| Parameter | Effect |
|---|---|
| `finishedMinutes` | Rolling recently-finished window in **minutes**. Default **30**; clamped **1..10080** (7 days); invalid values clamp rather than fail |
| `windowDays` | **Deprecated** legacy window in days for the finished-in-N-days compatibility count. Default **7**; valid **1..365** (out of range `400 {"ok":false,"error":"…"}`). It never changes `recentlyFinished` — that is always the `finishedMinutes` window |

Fleet-wide snapshot, camelCase JSON, null fields omitted (the host JSON policy). Auth is the
global perimeter — the same rules as every other read route (loopback trusted; agent/admin
bearer or cookie elsewhere; worker tokens are refused like `/plans`).

```json
{
  "windowDays": 7,
  "finishedMinutes": 30,
  "finishedInWindow": 54,
  "counts": {
    "inProgress": 2, "queued": 5, "verificationQueue": 1,
    "recentlyFinished": 4, "blocked": 1, "stalled": 1, "attention": 3
  },
  "inProgress": [ /* cards */ ],
  "queued": [ /* cards, rank 1 = next up */ ],
  "verificationQueue": [ /* cards */ ],
  "recentlyFinished": [ /* cards, newest finish first */ ],
  "attention": {
    "blocked": [ /* cards with blockedReason + unmetDependencies */ ],
    "stalledInProgress": [ /* cards */ ],
    "verificationQueue": [ /* the same rows as the lane */ ]
  },
  "activeSessions": [
    { "id": "ses_…", "title": "…", "worker": "legion", "updated": "…",
      "status": "active", "planId": "…", "planSlug": "…", "source": "registry" }
  ]
}
```

### Card shape

| Field | Meaning |
|---|---|
| `id`, `slug`, `name`, `description`, `repositoryId`, `worker` | Identity; `description` is the terse plan line; `worker` is present only on spoke-projected plans |
| `status`, `priority` | Lifecycle status code and queue priority |
| `blocked`, `blockedReason` | The orthogonal blocked flag and its reason |
| `progress` | `{checkedCount, total}` from the plan's `## Steps` checkboxes |
| `session` | Linked-session state, or omitted when the plan has no session of record: `{id, live, status, title?, worker?, updated?}`. `status` is `active` (live), `idle` (known but quiet), or `missing` (the plan names a session the registry cannot see) |
| `sessionLive`, `stalled` | Convenience booleans. `sessionLive` merges registry freshness (30 min) and build-step activity (15 min). `stalled` is true only on a non-blocked in-progress row with no live linked session **and** no live claim — a fresh claim (`claimLive`, same TTL) counts as active work even when the worker registers no session; a stale claim falls back to stalled |
| `implementedBy` | The session that claimed `implemented` (verification lane) |
| `version`, `createdAt`, `updatedAt`, `finishedAt` | Recency/bookkeeping; `finishedAt` is present only for terminal rows with a recorded finish time |
| `rank` | Present on queued rows only: 1 is the next plan to pick up |
| `dependencies`, `unmetDependencies` | Direct dependency states `{id, slug, status, met}`. Populated on queued and blocked rows; `met` means `status` is `verified` or `done`. `unmetDependencies` is the non-met subset |

### Buckets

| Bucket | Definition | Ordering |
|---|---|---|
| **inProgress** | Status `implementing`, `verifying` or `fixing`, **excluding blocked rows** (a parked lane is `attention.blocked`, not current activity) | priority desc, then `updatedAt` desc |
| **queued** | **Ready**: `in_review`, not blocked, and **every** direct dependency `verified` or `done` (a missing dependency is unmet) | priority desc, then `createdAt` asc; rank 1 = next up |
| **verificationQueue** | Status `implemented` (the verification queue) | priority desc, then `updatedAt` desc (most recently touched first) |
| **recentlyFinished** | `verified` or `done` with `finishedAt` inside the rolling `finishedMinutes` window (default 30; inclusive boundary at exactly 30:00, excluded at 30:01) | `finishedAt` desc |
| **attention.blocked** | The blocked flag set, on any status | priority desc, then `updatedAt` desc |
| **attention.stalledInProgress** | Non-blocked in-progress plans with no live linked session (registry stale and no build step in 15 min) **and** no live claim (claim older than the claim TTL) | same as `inProgress` |
| **attention.verificationQueue** | The verification queue repeated so it is flagged separately from the lane | same as `verificationQueue` |

`blocked` is a flag, not a status: a blocked `in_review` plan appears in `attention.blocked` and
is excluded from `queued`; a blocked `implementing`/`verifying`/`fixing` plan appears in
`attention.blocked` only — it is excluded from `inProgress` and is never `stalled` (a parked
lane is not expected to move). A plan can appear in more than one place (an `implemented` plan is
in the verification lane and in `attention.verificationQueue`; a blocked plan that is also
implemented appears in both attention groups). `counts.attention` is the number of **distinct**
plans across the three attention lists; the other counts are the true bucket totals.

### Ordering and the priority lever

The queue's only ordering lever is the existing `priority` integer (`PATCH /plans/{id}` or MCP
`update_plan`; higher = sooner) — the dashboard adds no new state, queue table or dependency
graph. Equal priorities are ordered by `created_at` ascending, so older ready work goes first
and a newly refined plan joins behind its peers until someone raises its priority. `rank`
shows the resulting position.

### Bounds

Lists are bounded so one snapshot stays small enough for an MCP context and a browser render:
`inProgress` 60, `queued` 100, `verificationQueue` 60, `recentlyFinished` 60,
`attention.blocked` 100, `attention.stalledInProgress` 60, `activeSessions` 15. Cards are
ordered before the cap, so only the tail of the priority order is trimmed; `counts` always
reports the true totals. `activeSessions` contains live sessions only (registry fresh or build
step in the last 15 min), newest activity first, each joined to the plan whose session of record
it is (an in-progress plan preferred, then the most recently updated plan) and carrying its
`source` (`registry` | `build`).

## MCP `get_dashboard`

`get_dashboard` is a thin wrapper over the same assembler as `GET /dashboard` and returns the
same snapshot shape (the MCP SDK applies camelCase to the result; null-valued properties may be
present where REST omits them).

| Parameter | Effect |
|---|---|
| `finishedMinutes` | Rolling recently-finished window in minutes. Default **30** (omit/`null`/`""` or `long.MinValue`); clamped **1..10080** |
| `windowDays` | **Deprecated** legacy days input for the `finishedInWindow` count. Default **7** (omit/`null`/`""` or `long.MinValue`); valid 1..365, out of range returns `{error: "…"}`. `recentlyFinished`/`counts.recentlyFinished` are always the `finishedMinutes` window |

The tool is self-describing for an orchestrator: read it to see in-flight work, the ordered
next-up queue (with the priority lever and unmet blockers), the verification queue, recently
finished work (last 30 minutes by default) and the attention strip in one call; use
`get_events(sinceSeq)` afterwards to stay current. Existing callers that passed `windowDays=7`
keep working: `recentlyFinished` is the half-hour lane and `finishedInWindow` carries the
finished-in-7-days count.

## Board view and live updates

The web shell has a **Table / Board** toggle in the filter bar. Board mode switches to four
lanes — In progress, Queued, Verification, Recently finished — with the Attention strip above
them. The Recently finished lane header names the rolling 30-minute window and count and hints
that finished work has evidence under its plan. Each card shows the plan's terse description.
The multi-select status filter applies to both Board and Table. Clicking a card opens the
existing plan fly-out (content, history, messages, evidence, actions, priority, dependencies).
The Board is described in [Web UI](web-ui.md#the-board-view).

The board follows the same `/events` stream the table does, with two update paths:

- **`plan.updated`** carries the new `progress` and `version`, so the matching card(s) patch in
  place — no snapshot refetch, no page reload.
- **Structural events** — `plan.created`, `plan.status_changed`, `plan.blocked`,
  `plan.unblocked`, `plan.session_linked`, `session.created`, `session.updated` — coalesce into
  one `GET /dashboard` refetch (short debounce). Bucket membership and queue ranks are
  server rules; the browser does not guess them from an event payload.
- **After a reconnect gap** the board refetches the whole snapshot when the stream comes back
  (`onopen` after `offline`/`polling`), so events missed or raced during downtime cannot leave
  stale lanes. The table's existing `Last-Event-ID` / `sinceSeq` catch-up is unchanged.

No external requests are made: the board uses only relative `/dashboard` and the existing
`/events` stream; the no-external-URL contract test covers `index.html`, `app.js` and `ui.css`.

## Verification notes

- **V1** — `PlanBoardTests` pins every bucket, the queued ordering (priority desc, then
  `created_at` asc), blocked exclusion (including blocked in-progress rows out of `inProgress`
  and `stalled`, still in `attention.blocked`), unmet dependencies, terminal plans with/without a
  recent `finishedAt`, the 30-minute registry liveness boundary (both sides), the 15-minute
  build-step liveness boundary (both sides; `Build_Liveness_And_Blocked_InProgress_On_The_Board`),
  the finished-window boundary (both sides) and list bounds vs. totals.
  `ActivityDashboardTests.Build_Step_Liveness_And_Blocked_InProgress_On_Dashboard` proves the
  build-step → `sessionLive` / `activeSessions.source = build` path over the real host.
- **V2** — `ActivityDashboardTests.FinishedAt_Is_Set_On_Terminal_Transitions_And_Cleared_When_Leaving`
  drives a real host through `verified` (set), `deferred` (clear), `done` (set) and `abandon`
  (clear). `Migration_Backfills_FinishedAt_For_Existing_Terminal_Rows_On_Sqlite` builds a
  pre-`0012` database, seeds terminal rows, runs the real `AgentHqDb.Migrate()`, and asserts
  the backfill. `ActivityDashboardPgTests` repeats both the backfill and the transition path
  on PostgreSQL (skipped with a named reason when Docker is unavailable).
- **V3** — `ActivityDashboardTests` and `WebUiContractTests` query `/dashboard` over the real
  in-memory host: hub plans in every bucket, a blocked plan with an unmet dependency, a
  verified plan inside the window vs. a backdated done plan outside it (`windowDays` 7 vs. 30),
  spoke plans and spoke sessions through a real `IWorkerStore.ApplySnapshotAsync`, finished-at
  propagation, out-of-range `windowDays` refusal and the non-loopback `401` perimeter.
- **V4** — `ActivityDashboardTests.McpGetDashboard_Returns_The_Same_Snapshot_Shape_As_Rest`
  calls the tool through the real MCP client and compares top-level/counts/attention property
  names and the queued card's fields against `GET /dashboard`; it also checks the default
  sentinel, a custom window and the invalid-window error object.
- **V5** — `WebUiContractTests` pins the toggle/lane/attention DOM ids, the `/dashboard` call,
  the in-place progress patch, the structural refetch, the reconnect refetch and card → fly-out
  wiring, plus every field the board reads from the real `/dashboard` response; the existing
  `AssetsMakeNoExternalRequests` test covers the new markup and script.
- **V6** — full `scripts/test.sh` and a local scratch instance serving `/dashboard` + the board
  (see the plan's Status Log for the run evidence).

## See also

- [Web UI](web-ui.md#the-board-view) — the Board view and its interaction rules
- [API reference](api.md#activity-dashboard) — the exact request/response contract
- [Plan lifecycle](plan-lifecycle.md) — the statuses the buckets are built from
- [Events](events.md) — the stream that keeps the board current
- [MCP tools](mcp.md) — the orchestrator façade `get_dashboard` belongs to
