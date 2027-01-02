# Operations

This page is for keeping a running Agent HQ healthy: the service, deploys, rollback, logs, data,
and the security posture it assumes. For a first install, start with [Installation](installation.md).

## Running as a service

Agent HQ runs as a systemd **user** unit, `agent-hq.service`. `install` enables lingering, so the
service survives logout and comes back after a reboot.

| Command | What it answers |
|---|---|
| `scripts/agent-hq-deploy.sh status` | Is it running? Enabled? Healthy? Which release and version? Where is the data? |
| `scripts/agent-hq-deploy.sh check` | Health JSON, version, and whether the running process is the release `current` points at |
| `scripts/agent-hq-deploy.sh logs` | Follow the journal (`Ctrl-C` to stop) |

`check` exits non-zero when health fails or when the running binary is not the current release —
use it in scripts and CI. That second clause matters: health can be answered by an older process
that systemd restarted, so "healthy" alone is not "the deploy took".

Lifecycle: `start`, `stop`, `restart` all wait for health (cold start is seconds, see below).
`stop` is respected by systemd despite `Restart=always`.

The unit is `ops/agent-hq.service`; `install` writes it to
`~/.config/systemd/user/agent-hq.service` with the base directory and port you used baked in.

## Deploys

One script is both the manual deploy and the CI deploy step:

```bash
scripts/agent-hq-deploy.sh              # build from this checkout, switch in, restart, verify
STAGE_DIR=/path/to/publish scripts/agent-hq-deploy.sh   # deploy a prebuilt pile instead
```

What a deploy does:

1. Publishes a single-file, self-contained binary into
   `~/.local/share/agent-hq/releases/<utc>-<sha>/`.
2. Stops the unit and waits for it to actually stop (otherwise the restart races the old
   process for the port).
3. Switches the `current` symlink with one atomic rename — a crash mid-deploy leaves either the
   old release or the new one live, never a half-copied one.
4. Starts the unit and polls `/health` for up to `HEALTH_DEADLINE` (60 s by default).
5. On success, prunes old releases to `KEEP_RELEASES` (default 3, the live one included).

**Rollback is automatic.** If the new release does not become healthy, the script switches
`current` back to the previous release, starts it, and prints the last 30 journal lines. If you
need an older release than the one kept, redeploy that commit.

Cold start takes roughly 13–20 seconds because the first ZCode session sync completes before
Kestrel opens the port; the deploy reports how long it took. A warm restart is fast.

The deploy refuses to start if the port is held by something other than the service — a stray
`dev-run.sh` instance, say — because health would otherwise answer for the wrong process.

## Container mode (the always-on hub)

The hub can run as a **container + PostgreSQL sidecar** instead of the systemd unit. It is
the same binary and the same deploy script; only storage and packaging change:

```bash
cd ~/apps/agent-hq            # a clone of the repository on the target machine
set -a; . ./.env; set +a      # .env holds AGENTHQ_PG_PASSWORD (compose + script read it)
scripts/agent-hq-deploy.sh container up     # build image (tag = git sha), compose up, health-wait, check
scripts/agent-hq-deploy.sh container check  # the same check gate as systemd mode
scripts/agent-hq-deploy.sh container logs   # docker compose logs
scripts/agent-hq-deploy.sh container down   # stop; volumes are kept
```

- **compose.yaml** defines two services: `hub` (the `agent-hq` image) and `db`
  (postgres:17-alpine, healthchecked). The hub starts only after the database is healthy.
- **Volumes, not directories**, carry the state: `agent-hq-pgdata` (the PostgreSQL data) and
  `agent-hq-data` (logs, exchange blobs, and feature demo videos under `/data/feature-videos`,
  mounted at `/data`). The "everything under `$AGENTHQ_DATA`" rule carries over as "everything
  in the named volumes". Feature videos are retained 180 days or until that directory exceeds
  20 GiB; a daily sweep prunes oldest published first. `/health.featureVideos.alarm` is set if
  the sweep has not succeeded in 7 days or the directory is over 80% of 20 GiB. See
  [Feature summary](features/feature-summary.md).
- The host publish is **`${AGENTHQ_BIND:-127.0.0.1}:5317`**. The default host bind is loopback.
  Widening `AGENTHQ_BIND` past loopback is a recorded security decision and requires identities
  ([below](#identities-and-authentication)), never a config default. Authentication is live:
  a request that does not arrive as loopback needs a bearer or cookie. A Docker-published host
  port typically arrives from the bridge and is **not** loopback-trusted even when the host
  bind is `127.0.0.1`.
- No ZCode integration inside the container: the provider degrades to `missing` by design
  (repositories and sessions arrive via spokes).
- A failed health wait rolls the stack back (`compose down`, volumes untouched) and the
  script exits non-zero: a deploy that rolled back is not a deploy.
- SIGTERM gets a 10 s grace period (`stop_grace_period`); the host drains and exits 0.

### Backups

Everything Agent HQ owns is the single SQLite file plus the logs. For a consistent copy:

```bash
sqlite3 ~/.local/share/agent-hq/agent-hq.sqlite ".backup '/path/to/backup.sqlite'"
```

In container mode the database is PostgreSQL; the nightly `agent-hq-pg-backup.timer`
(user timer on the target machine, 04:30, 14 retained) writes a dated `pg_dump` to
`~/apps/agent-hq/backups/<date>/agent-hq-pg.sql.gz`. The dump covers **all** hub-owned data —
identities and exchange records included — and is the restore source for the
rebuildability criterion (overview criterion 8).

Plan markdown lives in your repositories and is already in git there; it is not Agent HQ data.

### Reconciling the plan ledger

`reconcile-plans` repairs drift between the local SQLite plan ledger and the plan files on each
repository's `origin/main` tree, and sets priorities from `docs/outstanding-work`. It is
dry-run by default and only touches local SQLite + local git checkouts (never the hub's
PostgreSQL, never a spoke claim read).

```bash
dotnet run --project src/AgentHQ.Api -- reconcile-plans
dotnet run --project src/AgentHQ.Api -- reconcile-plans --repo <repository id or root path>
dotnet run --project src/AgentHQ.Api -- reconcile-plans --apply
```

Runbook for a live apply:

1. **Confirm the unit and its data path.** `systemctl --user list-units 'agent-hq*'` and
   `systemctl --user show -p Environment -p EnvironmentFiles agent-hq-spoke`; the deployed
   spoke unit does not override `AGENTHQ_DATA`/`AGENTHQ_DB`, so the default
   `~/.local/share/agent-hq/agent-hq.sqlite` is used. If it does override them, export the same
   values for the CLI (or pass `AGENTHQ_DB`). `AGENTHQ_DB_PROVIDER` must be unset or `sqlite`.
2. **Refresh and record `origin/main`.** Run `timeout 60 git fetch origin` in each in-scope
   repository. A failed fetch leaves `origin/main` as-is; the dry-run header records the sha
   that was used.
3. **Back up.** Stop the service with `scripts/agent-hq-deploy.sh stop` (never `pkill`), then
   back up and verify:
   ```bash
   mkdir -p ~/.local/share/agent-hq/backups
   sqlite3 ~/.local/share/agent-hq/agent-hq.sqlite \
     ".backup '/home/andy/.local/share/agent-hq/backups/ledger-reconcile-$(date -u +%Y%m%dT%H%M%SZ).sqlite'"
   sqlite3 <backup.sqlite> "PRAGMA integrity_check;"   # must print ok
   ```
4. **Dry-run and review.** Run `reconcile-plans` from the implementation worktree; read the
   repo headers (origin/main shas), table, warnings and summary counts. The command never
   creates or migrates a database; a missing DB is an error.
5. **Authorization gate.** `--apply` is a destructive production mutation (marks rows done,
   abandons duplicates, changes priorities). It requires the operator's explicit authorization
   for that dry-run table — record it with the table before applying.
6. **Apply.** Run `reconcile-plans --apply`; it prints `applied`/`failed` and exits 1 if any
   action failed (a failed action skips that row's priority update and the rest continue).
   Run the dry-run again and confirm **zero actions**.
7. **Restart and wait for the snapshot.** `scripts/agent-hq-deploy.sh start` (cold start
   13–20 s; health-wait). With the spoke forwarder stopped during the CLI run, the next spoke
   start's snapshot-on-start pushes the corrected rows and priorities to the hub
   (`worker_plans`). The priority write and its `plan.reconciled` event are not one transaction:
   if the event failed, the priority is set but the event is missing and the apply exits 1 —
   restore that by hand if it happens.
8. **Verify.** Check the hub lens (`/plans`, `/overview` or `worker_plans` via psql): duplicate
   groups resolved, the `submitted` count matches the spoke's new count, the matched plan shows
   its priority, and an MCP `list_plans` call with a boolean `ready: true` succeeds.
9. **Confirm no working-tree changes** (`git status --porcelain` in each in-scope repo is
   unchanged) and that the backup still exists.

Follow-up note: the web UI still renders priority as `P<number>` (so 300 shows as `P300`);
presentation labels are out of scope for the reconcile change.

## Releases and data are separate

```
~/.local/share/agent-hq/
├── current -> releases/<utc>-<sha>/    # the live release (symlink)
├── releases/                            # kept releases; nothing here is edited in place
├── agent-hq.sqlite                      # Agent HQ's database
├── agent-hq.sqlite-wal / -shm           # SQLite WAL side files
└── logs/agent-hq-<date>.log             # rolling log files
```

A deploy never touches the database or the logs — they live beside the releases, not inside
them. Deleting old releases is safe; deleting `current` is not (the next deploy recreates it).

Backups: [above](#backups) — SQLite on the laptop, `pg_dump` in container mode. Plan markdown
lives in your repositories and is already in git there; it is not Agent HQ data.

## Logs

Two destinations, same records:

- the journal — `journalctl --user -u agent-hq` (or `scripts/agent-hq-deploy.sh logs`);
- files — `$AGENTHQ_DATA/logs/agent-hq-<date>.log`, daily rolling, at most 10 files of 10 MB.

Each record carries a `Subsystem` property so you can filter:

| Subsystem | What it covers |
|---|---|
| `watcher` | ZCode database watcher: start, `data_version` changes, backstop failures |
| `provider` | ZCode reader: schema guard outcome, degraded-mode warnings |
| `sessions` | Startup full sync count, incremental syncs |
| `plans` | Plan dir watcher, submissions, every transition (from → to, actor, command), lessons indexing |
| `hooks` | Hook-feed ingests and rejections (with truncated prompt and reason) |
| `events` | Every appended event with its sequence |
| `db` | Schema migration |

ASP.NET Core's per-request logging is muted to `Warning` by default because a bridge that talks
to itself all day produces noise, not information. Set `AGENTHQ_LOG_ASPNET=Information` when you
need to see requests.

## Health and degradation

`GET /health` answers two independent questions:

```json
{"status":"ok","provider":"zcode","providerSchema":"ok","providerDetail":"schema version 24"}
```

- `status: ok` — Agent HQ itself is fine.
- `providerSchema` — the optional worker-agent integration: `ok`, `schema-ahead` (ZCode newer
  than tested) or `missing` (no readable database). In both non-ok cases session features return
  empty results and plans keep working. See
  [Sessions](features/sessions.md#when-zcode-is-missing).

`providerSchema: "missing"` on a machine with no ZCode is normal, not an error.

## Build monitoring and retention

The build monitor (`BuildService`) reads the collector snapshot and step events into Agent HQ's
build store (`build_snapshot`, `build_step_events`, `build_problems`, `build_meta`) and publishes
`build.snapshot`, `build.step`, `build.problem` on the event log.

- **Reads are side-effect-free.** `GET /build/status` (and `get_build_status`) never evaluates
  slow steps, appends events, opens problems or bumps `seen`; slow/failure evaluation runs only
  on ingest (`POST /build/events`, `POST /build/snapshot`).
- **A problem event is emitted once per opening.** `UpsertProblemAsync` returns true only when
  the problem is newly opened/re-opened (no row, or the prior row was resolved) or its title
  changed; `seen`/`detail`/`last_seen` still update on every evaluation. A repeated open problem
  therefore adds no `build.problem` row.
- **Ghost `lease-release` closes from snapshot evidence.** A `lease-release` start is closed
  (logged once) when the latest snapshot shows that session no longer holds the resource
  (empty, or held by another). `lease-acquire` closes when the snapshot shows that session
  already holds it; both keep the 90-minute age-out as a backstop.
- **Retention.** `build_step_events`: 14 days and at most 500 rows per step id. Resolved
  `build_problems`: 30 days. `build.problem` rows in the **main event log**: 48 hours and at most
  50 rows per payload `fingerprint` (`BuildService.ProblemEventKeepHours` /
  `ProblemEventKeepPerFingerprint`, both SQLite and PostgreSQL event stores). Retention runs on
  every build ingest, so a legacy storm self-cleans at the next ingest after deploy; other event
  types are never touched by that prune.

## Demo rows and cleanup

`scripts/seed-demo.sh` seeds a demo repository and plans at every lifecycle stage. **It is for a
scratch hub only.** The script refuses a non-loopback target (`SEED_API`/`AGENTHQ_API` host not
`127.*`/`localhost`/`::1`) unless `--allow-remote` is passed; never pass it against production.
(`PORT` is still the scratch-hub convenience; the default target remains `127.0.0.1`.)

The demo rows written into the production hub on 2026-12-26 were
`-tmp-agenthq-demo-repo` (2 in-progress, 1 queued, 1 verification, 1 blocked), plus the related
`-data-demo` and `-tmp-hub-mirror-agent-hq` rows the lead removes in the same cleanup. There is
**no repository-delete API** (and `DELETE /plans/{id}` only removes hub-local plan rows), so a
full cleanup is SQL against the hub PostgreSQL database (in the compose stack on the builds host,
database `agent_hq`, user `agent_hq`) and any spoke SQLite that projected the demo repo. Take a
backup first.

Hub (builds host, from the hub compose directory, e.g. `~/apps/agent-hq`):

```bash
# 1. Backup (consistent dump before any delete).
docker compose exec -T db pg_dump -U agent_hq agent_hq | gzip > backups/demo-cleanup-$(date -u +%Y%m%dT%H%M%SZ).sql.gz

# 2. Inspect what will go.
docker compose exec -T db psql -U agent_hq -d agent_hq -c \
  "SELECT id, root_path FROM repositories WHERE root_path LIKE '%-tmp-agenthq-demo-repo%' OR root_path LIKE '%-data-demo%' OR root_path LIKE '%-tmp-hub-mirror-agent-hq%';"

# 3. Delete the demo repositories and every row keyed to them, in one transaction.
#    (Repeat the id list for whichever demo repositories were found; the plan rows cascade by
#    repository_id in the statements below.)
docker compose exec -T db psql -U agent_hq -d agent_hq -v ON_ERROR_STOP=1 <<'SQL'
BEGIN;
CREATE TEMP TABLE demo_repos AS
  SELECT id FROM repositories
  WHERE root_path LIKE '%-tmp-agenthq-demo-repo%'
     OR root_path LIKE '%-data-demo%'
     OR root_path LIKE '%-tmp-hub-mirror-agent-hq%';
DELETE FROM plan_status_history WHERE plan_id IN (SELECT id FROM plans WHERE repository_id IN (SELECT id FROM demo_repos));
DELETE FROM plan_blocks WHERE plan_id IN (SELECT id FROM plans WHERE repository_id IN (SELECT id FROM demo_repos));
DELETE FROM plan_dependencies WHERE plan_id IN (SELECT id FROM plans WHERE repository_id IN (SELECT id FROM demo_repos))
   OR requires_plan_id IN (SELECT id FROM plans WHERE repository_id IN (SELECT id FROM demo_repos));
DELETE FROM plan_messages WHERE plan_id IN (SELECT id FROM plans WHERE repository_id IN (SELECT id FROM demo_repos));
DELETE FROM plans WHERE repository_id IN (SELECT id FROM demo_repos);
DELETE FROM lessons WHERE repository_id IN (SELECT id FROM demo_repos);
DELETE FROM repositories WHERE id IN (SELECT id FROM demo_repos);
COMMIT;
SQL
```

Spoke SQLite (laptop: `~/.local/share/agent-hq/agent-hq.sqlite`; backup with
`sqlite3 <db> ".backup '<path>.bak'"` first): delete the projected demo rows
(`worker_plans`, `worker_history`, `worker_sessions`, `worker_lessons`, `worker_repos` where
`repo_name`/`repository_id` names the demo repo), using the same repository-name match. Then run
`GET /dashboard` and `list_repositories` to confirm the demo rows are gone and the counts dropped.

## Startup backfills (idempotent)

Two deterministic, idempotent backfills run on every hub/spoke start after migrations:

- **Plan descriptions** — every `plans` row whose `description` is null/empty is filled from its
  plan file (first Summary / Decision "What this changes" / Goal sentence, markdown stripped,
  ≤240 chars). Explicit descriptions are never overwritten; a missing file is logged and skipped.
- **Feature write-up plan links** — every `feature_writeups` row whose `plan_id` is empty is
  matched against the hub and spoke-projected plans: an exact plan slug/name phrase wins, else a
  plan keyword unique among plans. Two matching plans is ambiguous and is left unlinked. The
  startup log prints `write-up backfill complete scanned=… linked=… ambiguous=… unmatched=…`
  with each unresolved title/candidate list; re-running finds no empty links to change.

Migrations `0013_PlanDescription` / `0014_FeatureWriteupLinks` (SQLite) and
`0011_PlanDescription` / `0012_FeatureWriteupLinks` (PostgreSQL) add the columns both providers
use. The dashboard's rolling "Recently finished" window is `finishedMinutes` (default 30,
clamped 1..10080); `windowDays` remains a deprecated input for the `finishedInWindow` count.

## First-index and re-index semantics

Indexing a plan file is not an edit:

- A plan row with an **empty `content_hash`** (first index of a file that already existed) gets
  its hash and progress recorded via `IPlanStore.IndexContentAsync` with **no** `updated_at`
  change, **no** version bump and **no** `plan.updated` event. `plan.updated` fires only for a
  non-empty hash change (an external edit).
- When a registration changes a plan directory, `RefreshPlanDirectoryAsync` recomputes registered
  siblings. If a sibling's hash drifted but its progress (`checked`/`total`) is unchanged, the
  hash is re-indexed via `ReindexContentAsync` — again no `updated_at`/version bump and no
  `plan.updated`. Only a progress change bumps/emits. `abandoned` siblings are skipped entirely.

These rules stop first-index/re-registration from stamping old plans "updated now" in the
`Updated desc` order.

## CI

`.github/workflows/deploy.yml` runs build → test → publish → deploy → check on pushes to `main`
(docs-only changes are ignored) and on manual dispatch.

It is **gated**: every job is skipped unless the repository variable `RUNNER_ENABLED` is set to
`"true"`, with `RUNNER_LABELS` holding the self-hosted runner labels as JSON (for example
`["self-hosted","agent-hq"]`). Until a runner exists, nothing queues forever waiting for one.
The deploy job uses the same script as a manual deploy, with `STAGE_DIR` pointing at the
publish artifact, then runs `check`.

One test quirk is handled in CI: on some machines the .NET 10 test harness occasionally aborts
before running any test (CLR `0x80131506`, usually the first run after a build). CI retries
`dotnet test` once; a genuine failure fails both runs.

## Parallel agents: claims, land gate, and the pre-push guard

Several agents share one Agent HQ repository. The rules are plain shell + git (no harness API),
so DSH, Cursor, GLM and a human all follow the same path:

- **One plan = one worktree/branch.** Declare the plan's `writeScope` at submit/claim (repo-relative
  file or directory prefixes; absolute paths and `..` are refused) and keep it current if it grows.
  Overlapping scopes on live plans surface as advisory **clashes** on the board, `GET /plans`,
  `read_plan` and `list_plans` — they never block a transition.
- **Claim shared paths before editing.** `scripts/hq-claims.sh claim <path>...` takes/refreshes a
  30-minute lease (first writer wins; a foreign live claim is refused with exit 2 and names the
  holder). `release <path>...` drops it (foreign live claim exit 3), `who <path>` shows the holder,
  `list [--all]` lists claims, and `check --base <ref> --head <ref>` exits 20 on a changed path
  carrying an active foreign claim. Paths are file or directory prefixes (overlap = equal or one
  is a directory ancestor). Identity is `--session` > `$HQ_SESSION_ID` > git `user.email`; TTL is
  `$HQ_CLAIM_TTL_MINUTES` (default 30). The store is
  `<git-common-dir>/hq-claims.json`, shared across every worktree and never tracked; override
  with `$HQ_CLAIMS_FILE`. Expired claims are reported `expired` and may be claimed/released by
  anyone.
- **Land through `scripts/hq-land.sh` from a workspace worktree — never a raw push to `main`.**
  It refuses the shared checkout (exit 10), a dirty tracked tree (exit 11), a rebase conflict
  (12), `[WIP]`/`[partial]`/`unverified` subjects (14), a failed `--test` gate (15), a rejected
  push after 3 attempts (16), `HEAD != origin/main` after the push (17), and active foreign claims
  on the changed paths (20). It fetches/rebase onto `origin/main`, pushes `HEAD:main`, and verifies
  `HEAD == origin/main`. `--dry-run` runs the local preflight gates (workspace, clean tree, WIP,
  foreign claims on `origin/main..HEAD`) without fetching, rebasing, testing or pushing.
  `HQ_LAND_IGNORE_CLAIMS=1` bypasses the claims check and logs the override; a deliberate
  `HQ_LAND_ALLOW_NON_WORKTREE=1` logs that override too.
- **Install the pre-push guard once per clone (into the EFFECTIVE hooks directory)**:
  `scripts/hq-install-hooks.sh` writes an executable `pre-push` hook that runs
  `scripts/hq-prepush-hook.sh` for pushes to `refs/heads/main` (branch pushes are coordination,
  not landings). Where it writes is where git actually looks: when `core.hooksPath` is set (for
  example `.githooks`) the hook goes to that path — a relative path is resolved against the
  repo/worktree top level and the directory is created if missing; otherwise it goes to the git
  common dir's `hooks/`. The old behavior (always `<git-common-dir>/hooks`, while
  `core.hooksPath=.githooks` hid it) left the guard inert. Note git resolves a relative
  `core.hooksPath` per worktree top level: run the installer in each worktree that pushes, or
  set an absolute `core.hooksPath` (e.g. `/path/to/repo/.githooks`) so every worktree shares one
  hook. The installer is idempotent and refuses to overwrite an existing non-guard hook;
  `--uninstall` resolves the same effective directory, removes only a hook carrying the guard
  marker, and leaves an existing hook alone. `HQ_LAND_IGNORE_CLAIMS=1` is logged by the hook too.
- **Offline script tests**: `scripts/hq-scripts-test.sh` exercises claims (claim/release/list/who,
  TTL, `--session`, shared common-dir store across worktrees), the land gates and a real landing
  against a throwaway local bare remote, and the hook installer/guard — including a configured
  `core.hooksPath` (relative and absolute): install goes to the effective dir, a foreign claim
  blocks a real push there, uninstall removes it, and non-guard hooks are still left alone. It
  never touches the real `origin` and uses no network.

Collision-guard migrations are SQLite `0015_PlanClaimAndWriteScope.sql` and PostgreSQL
`0013_PlanClaimAndWriteScope.sql` (after Plan A's `0013`/`0014` and `0011`/`0012`).

## Development workflow

```bash
dotnet test                                   # the gate — unit, integration, E2E simulation
AGENTHQ_LIVE=1 dotnet test                    # adds read-only smoke tests against the real ZCode db
./scripts/dev-run.sh                          # run from source on the service's port (refuses if it is running)
AGENTHQ_PORT=5399 ./scripts/dev-run.sh        # scratch instance
scripts/agent-hq-deploy.sh                    # replace the running build
```

`dev-run.sh` refuses to take a port the installed service holds — deploy instead, or use a
scratch port. A scratch instance shares the real database unless `AGENTHQ_DATA` is also set.

Tests boot the full host in memory (`AgentHqHost.BuildAsync`, the same composition root the real
host uses) against temporary directories: a synthetic ZCode database, a temporary repository,
real file-system watchers, and real SSE streams. Nothing touches your live data. The E2E
simulation plays every actor: it writes to the synthetic ZCode database, drives `/plan` commands
through the hook feed, edits plan files through the real watchers, reconnects SSE with
`Last-Event-ID`, and runs the project-manager loop through an MCP client.

The test harness occasionally aborts before running any test immediately after a build (the CLR
`0x80131506` quirk above). Re-run before assuming a failure.

## Identities and authentication

Since the auth part of distributed-agent-hq (2026-11-16), the perimeter is: **loopback trusted,
everything else authenticated**. The dormant legacy ZCode hook endpoint keeps its no-token,
`|| true` contract because it arrives on loopback. Non-loopback requests (LAN bind, external MCP
point) need a bearer token or
session cookie on every route — REST, SSE, MCP and static UI alike. Endpoint reference:
[API → Authentication](features/api.md#authentication).

### Identity bootstrap

On first start with both set:

```bash
AGENTHQ_ADMIN_USER=<admin-user> AGENTHQ_ADMIN_PASSWORD=<admin-password>   # compose: put them in the stack env
```

the admin identity is created **before the port opens**. Later starts with the same variables
warn and ignore — bootstrap is first-start only; the env never overwrites an existing identity.
Further identities come from the admin-only endpoints (`POST /auth/identities` with role
`admin` / `agent` / `reader` / `worker` / `ci` — see the roles table in the API reference).
A `reader` identity is the Muse / Linda V1 grant: MCP reads only, minted on the LAN hub.

Passwords are PBKDF2 (210k iterations, per-user salt); bearer tokens are random 256-bit values
stored only as SHA-256 hashes. Tokens have **no expiry by default** — recorded as an accepted
risk for a LAN with named principals; revisit if exposure widens beyond the external MCP point.

### Token revocation runbook

- One token lost (a laptop, a leaked key): `POST /auth/tokens/{id}/revoke` (admin).
- A whole identity compromised or a machine retired:
  `POST /auth/identities/{username}/revoke-tokens` — kills every live token at once.
- The person revokes themselves: `POST /auth/logout` kills the presented credential.
- Deleted identities (`DELETE /auth/identities/{username}`) lose their tokens with them.

### The audit trail

`auth_audit` rows are append-only: `login_ok`, `login_failed` (username, route, source),
`denied` (route + source — the "why did nothing happen" answer), `rate_limited`,
`token_revoked`, `bootstrap_*`. Log lines carry `Subsystem: auth`. Five failed logins from one
source inside ten minutes arm a five-minute per-source login backoff (`429 rate_limited`); the
rate limit is in-process — a restart clears the backoff window, the audit rows persist.

### The external access point — a recorded security decision

An external MCP point is **deliberate and recorded, never a config default**. A reverse proxy
may forward TLS to the hub's `/auth/login` and `/mcp` only, presenting the shared
`X-AgentHQ-Edge` secret the hub demands before trusting the forwarding (`AGENTHQ_EDGE_TOKEN`).
The hub answers **404, not 401**, for every other path through the edge — a remote caller cannot
confirm which surfaces exist. After the bearer resolves, role policy still applies: `reader`
may use `/mcp`; `worker` or `ci` on edge `/mcp` are `403`. Prerequisites: identities exist,
widening the bind is an explicit operator decision, and the edge secret is set. The household
public door is `https://home.benow.ca/hq/mcp` and `/hq/auth/login` on the existing NASTV
edge — not a sibling `hq.benow.ca` host, and not WAN `:5317`. Standing up a public hub
hostname is outside this documentation's install path.

## Security and limits

Agent HQ is built for a **single-user machine**: by default it binds only to `127.0.0.1`, where
requests are trusted without credentials (local curl, and the dormant legacy hook endpoint).
Everything beyond loopback —
once the bind is widened (`AGENTHQ_URL`) — requires a token on every route; there is no
anonymous anything on non-loopback.

What that means, concretely:

- Any **local** process can read every session digest and plan, move any plan, and inject
  events. That is acceptable if the local user is the trust boundary; it is not acceptable if
  you share the machine with untrusted users.
- It stores hashed passwords and token hashes only, and mirrors no message content into its own
  database — session transcripts are read from ZCode's index on demand. Logs can still contain
  plan slugs, session titles and rejected prompts (truncated).
- The dormant legacy hook endpoint validates that `cwd` resolves under a registered repository,
  so it cannot be used to move plans belonging to unknown paths through attribution; it is
  loopback-trusted by the perimeter, and non-loopback hook calls need a `ci` credential.

**Do not widen the bind without the identities above.** `AGENTHQ_URL` beyond loopback is a
deliberate decision, not a configuration tweak — and the external MCP point additionally needs
the recorded edge decision.

## Data retention

| Artifact | Growth | Bound |
|---|---|---|
| Logs | One file per day | 10 files × 10 MB per sink, then rotated out |
| Releases | One directory per deploy | `KEEP_RELEASES` (default 3) |
| Events | One row per significant action | Unbounded by design — it is the audit trail; rows are small |
| Plans, history, sessions mirror | Proportional to work done | Unbounded by design; trivially small |
| Session transcripts | Not stored | Read from the worker agent's index |

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Deploy rolled back | New release failed its health check | `logs`; fix, redeploy. The previous release is running |
| `check` warns "running X but current → Y" | The running process is not the current release (crash restart of an older one, or a raced stop) | `restart`, then `check` again |
| Service not restarted after deploy | The unit is installed for a different base directory (`BASE_DIR`) | Install from the checkout that owns the unit, or remove the unit and reinstall |
| Health OK but no sessions | `providerSchema` not `ok` | See [Sessions](features/sessions.md#when-zcode-is-missing) |
| `/plan` command did nothing | By design, typing a prompt records nothing; the receipt engine (or the documented board path) records stage state, and the legacy hook feed is disabled | Run the repository's `next`/receipt command; see [The ZCode integration](features/zcode-integration.md#diagnosing-i-ran-plan-and-nothing-happened) |
| Activity panel stale | Stream down; polling should be running | Check the top-bar `events` indicator; if `offline`, the service is not reachable |
| Service dies at logout | Lingering is off | `loginctl enable-linger "$USER"` |
| `dotnet test` aborts with no output right after a build | Known .NET 10 harness quirk | Re-run |
