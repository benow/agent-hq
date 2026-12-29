# Fleet health

`get_fleet_health` is the one-call fleet picture for the half-hour host checks: is the
self-hosted runner online, is the deploy queue moving, are there stuck runs, and do the
scheduler tickets agree with the UAT leases? It is a **read of the latest reported check**,
not a second monitor — the checking stays with the host timer that already owns it, and the
hub never invents a healthy answer it did not receive.

- MCP tool: `get_fleet_health` (no arguments; reader-allowed)
- REST read: `GET /fleet/health` (same service call; operator/debug parity)
- Report ingest: `POST /fleet/health` (agent/admin role or loopback; see [Auth](#auth))

Source: the NASTV half-hour build-health check (`nastv_build_health.py`) posts a
`fleet-health-report/v1` after its throughput and ticket/lease steps. The hub side is
self-contained: nothing is healthy until a fresh, valid report arrives.

## Read shape — `fleet-health/v1`

```json
{
  "schema": "fleet-health/v1",
  "state": "degraded",
  "stale": false,
  "source": "nastv-build-health",
  "reportedAt": "2026-12-28T20:46:19.0000000Z",
  "receivedAt": "2026-12-28T20:46:21.0000000Z",
  "ageSeconds": 2,
  "staleAfterSeconds": 5400,
  "unknownChecks": [],
  "runner": {
    "status": "problem",
    "online": false,
    "selfHostedCount": 2,
    "onlineCount": 1,
    "offline": ["nastv-builds"],
    "detail": "runner=nastv-builds status=offline"
  },
  "deployQueue": {
    "status": "stuck",
    "activeRuns": 2,
    "oldestQueuedAgeSeconds": 1900,
    "stuck": true,
    "stuckRuns": [
      { "id": "52449999999", "sha": "abc123", "ageSeconds": 1900, "status": "queued" }
    ]
  },
  "ticketLease": {
    "status": "mismatch",
    "ok": false,
    "mismatches": [
      { "kind": "lease-holder-mismatch", "detail": "resource=uat-it holder=Y ticket=X" }
    ]
  },
  "problems": [
    { "kind": "runner-offline", "detail": "runner=nastv-builds status=offline" }
  ],
  "problemCount": 1
}
```

Per-check status:

| Check | `status` values | Derived from |
|---|---|---|
| `runner` | `ok`, `problem`, `unknown` | `runner.online` and any `runner-*` problem |
| `deployQueue` | `ok`, `stuck`, `unknown` | `deployQueue.stuck` and any `deploy-*` problem |
| `ticketLease` | `ok`, `mismatch`, `unknown` | `ticketLease.ok` and any `ticket-lease-*` problem |

Overall `state`:

| State | Meaning |
|---|---|
| `healthy` | A non-stale report says all three checks are `ok` and lists no problems. |
| `degraded` | A non-stale report has a failing check, a mismatch/stuck flag, or at least one problem. |
| `stale` | The latest report is older than `staleAfterSeconds` (default **90 min** — three missed half-hour fires). Old check values remain visible for diagnosis but are labelled stale. |
| `unknown` | No report has been received, the stored report is unreadable, or at least one check was not reported and none failed. `unknownChecks` names the unreported checks. |

`healthy` is deliberately strict: a report that only covers the runner (deploy queue and
ticket/lease omitted) reads `unknown`, never `healthy`. A stale report reads `stale` even if
its old values were healthy. A malformed or corrupt report never reads `healthy`; the read
path logs the failure and returns `unknown`.

`reportedAt`/`receivedAt`/`ageSeconds` are null/absent when no report exists. `stale` is
`false` for "no report" and for the corrupt-report case unless the stored row is old.

The stale window is resolved once in the composition root from
`AGENTHQ_FLEET_HEALTH_STALE_MINUTES` (positive integer, default 90). Services never read
environment variables directly.

## Report shape — `fleet-health-report/v1`

The reporter POSTs a JSON object. Unknown fields are ignored (additive evolution); declared
fields are strictly typed and a malformed payload is rejected with HTTP 400 and a specific
`error` naming the field.

```json
{
  "schema": "fleet-health-report/v1",
  "source": "nastv-build-health",
  "reportedAt": "2026-12-28T20:46:19.0000000Z",
  "runner": {
    "online": true,
    "selfHostedCount": 2,
    "onlineCount": 2,
    "offline": [],
    "detail": "all self-hosted runners online"
  },
  "deployQueue": {
    "activeRuns": 1,
    "oldestQueuedAgeSeconds": 45,
    "stuck": false,
    "stuckRuns": []
  },
  "ticketLease": { "ok": true, "mismatches": [] },
  "problems": [{ "kind": "runner-offline", "detail": "…" }]
}
```

| Field | Required | Rules |
|---|---|---|
| `schema` | yes | Must be exactly `fleet-health-report/v1`. |
| `source` | no | Defaults to `nastv-build-health`; matches `^[A-Za-z0-9._-]{1,64}$`. |
| `reportedAt` | no | Epoch milliseconds or ISO-8601; defaults to server receipt. More than 5 minutes in the future is rejected. |
| `runner` | one of the four sections | Object; `online` boolean, `selfHostedCount`/`onlineCount` non-negative integers, `offline` string array, `detail` string. |
| `deployQueue` | one of the four sections | Object; `activeRuns`/`oldestQueuedAgeSeconds` non-negative integers, `stuck` boolean, `stuckRuns` entries `{id, sha, ageSeconds, status}` (`id` string or integer, required). |
| `ticketLease` | one of the four sections | Object; `ok` boolean, `mismatches` entries `{kind, detail}` (`kind` required). |
| `problems` | one of the four sections | Array of `{kind, detail}` (`kind` required); counts toward `problemCount` and degrades overall state. |

At least one of `runner`, `deployQueue`, `ticketLease` or `problems` must be present; an
empty report is rejected. Caps keep a bad reporter bounded: 100 entries each for `problems`,
`runner.offline`, `deployQueue.stuckRuns`, `ticketLease.mismatches`.

### What the half-hour check sends

The reporter maps the existing half-hour checks onto the report; it does not change what they
check or how they alert:

- `runner` ← `evaluate_runner_health` (GitHub self-hosted runner status); `online` is the
  combined all-self-hosted-online result, with per-runner names in `offline` and `detail`.
- `deployQueue` ← active deploy runs and queued job age; `stuck` is true when a run past the
  `DEPLOY_STUCK_SEC` grace has only queued jobs and no in-progress job, with the run id/sha/age
  in `stuckRuns`.
- `ticketLease` ← `nastv-ticket-lease-check.sh --json` (`ticket-lease-check/v1`); `ok` is its
  `ok` and `mismatches` are its rows.
- `problems` ← the `PROBLEM:` rows the half-hour check already emits.

Unreadable inputs stay unreported (or `ok:false` where the check says so), so the hub reads
them as `unknown`/`degraded` rather than healthy. A failing POST to the hub is logged by the
reporter and does not fail the half-hour check; the next tick retries.

## Auth

`POST /fleet/health` uses the same ingest gate as `/build/snapshot`: loopback is the
synthetic admin, and off-loopback requires an `agent` or `admin` bearer token. `reader`,
`worker` and `ci` roles are refused with `403 forbidden` before validation. Reading is
available to any authenticated caller on `GET /fleet/health` and to the `reader` role on MCP
through the read catalog (`get_fleet_health`). The report contains no secrets — ids, names,
ages and problem kinds only.

## Storage and retention

One row per reporter `source` in `fleet_health_reports` (SQLite migration
`0017_FleetHealth.sql`, PostgreSQL `0015_FleetHealth.sql`): `source` primary key,
`reported_at`, `received_at`, `payload` (the validated report JSON). A newer report from the
same source updates that row, so the table is bounded by the number of distinct reporters.
`Upsert` also prunes to the 50 most recent sources, so even a stream of new source names
cannot grow the table without limit. There is no append-only history.

SQLite runs the same service on the laptop/spoke; PostgreSQL runs it behind the hub on
builds. The service is registered once in the composition root and both the REST endpoint and
the MCP tool call it — no second read path.

## Operator flows

Post a report from the hub host (loopback is trusted):

```bash
curl -sf -X POST http://127.0.0.1:5317/fleet/health \
  -H 'Content-Type: application/json' \
  --data @- <<'JSON'
{"schema":"fleet-health-report/v1","reportedAt":1766...,"runner":{"online":true,"selfHostedCount":2,"onlineCount":2},"deployQueue":{"activeRuns":0,"oldestQueuedAgeSeconds":0,"stuck":false},"ticketLease":{"ok":true}}
JSON
```

Read it back:

```bash
curl -sf http://127.0.0.1:5317/fleet/health
scripts/agenthq-hub-read call get_fleet_health
```

The half-hour reporter authenticates off-loopback through the same hub path the existing
`nastv-build-collect.sh` / hub token flow uses; no token is printed by this feature.

## Tests

`tests/AgentHQ.Tests/FleetHealthTests.cs` (real in-memory host, SQLite) covers: no report is
`unknown`; healthy round-trip through REST and the real MCP client; degraded report exposes
runner/deploy/ticket problems and stuck-run fields; stale report is `stale` with age; partial
report leaves unreported checks `unknown`; default source/server time; 400 validation cases;
bounded store (55 sources → 50, newest wins). `PostgresHubTests.FleetHealth_Report_RoundTrips_On_Postgres`
proves the migration, upsert (one row per source), and read shape on the hub dialect.
`ReaderMcpTests` proves `get_fleet_health` is on the reader catalog and callable by a reader.
