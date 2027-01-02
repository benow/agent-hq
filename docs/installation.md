# Installation

Agent HQ installs as one of two shapes. Pick the one that matches the machine:

| Shape | Runtime | Storage | When to use it |
|---|---|---|---|
| **Laptop** | systemd user unit | SQLite under `~/.local/share/agent-hq` | Beside the worker agent, on a single-user machine |
| **Hub** | Docker + PostgreSQL 17 | Named volumes `agent-hq-pgdata` and `agent-hq-data` | Always-on hub that spokes and remote MCP clients talk to |

Both shapes are the same binary and the same deploy script,
[`scripts/agent-hq-deploy.sh`](../scripts/agent-hq-deploy.sh). This page assumes a first install
on a fresh checkout. Upgrades: [Operations](operations.md). After the service is healthy, the
first hour is [Basic usage](usage.md).

## What you need

| Requirement | Notes |
|---|---|
| Linux | Developed on Ubuntu |
| Laptop shape: systemd user services | Any distribution with `systemctl --user` works |
| Hub shape: Docker with Compose | `scripts/agent-hq-deploy.sh container up` |
| .NET SDK **10.0** | Only for building from source (`dotnet --version` should print `10.x`). The deployed binary is self-contained |
| `git`, `curl` | The deploy script uses both |
| `openssl` | Hub first start: generate `AGENTHQ_PG_PASSWORD` |
| A ZCode installation *(optional)* | Session tracking. Without it, everything except ZCode session features still works — see [degraded modes](features/sessions.md#when-zcode-is-missing) |

The web UI is plain HTML/CSS/JS. There is no Node or npm and no front-end build step.

## Clone

```bash
git clone https://github.com/benow/agent-hq.git ~/Projects/agent-hq
cd ~/Projects/agent-hq
```

## Path A — laptop (systemd + SQLite)

### A1. Check the port is free

Agent HQ binds **`127.0.0.1:5317`**. Nothing else should hold it:

```bash
ss -ltn | grep 5317 || echo "free"
```

To use a different port, export `AGENTHQ_PORT` **before every deploy and install** — the
installed unit bakes the port in, so changing it later means reinstalling. The ZCode integration
writes no hook URL, so its prompt pack needs no port (`install-zcode --port` is accepted for
compatibility and has no effect).

### A2. Deploy and install

```bash
scripts/agent-hq-deploy.sh          # builds a release, switches it in, health-checks it
scripts/agent-hq-deploy.sh install  # installs the unit, enables linger and boot start, starts it
```

The first run builds a self-contained single-file binary into
`~/.local/share/agent-hq/releases/<utc>-<sha>/` and points the `current` symlink at it. Because
no unit exists yet on a first install, it does not start anything — it prints a hint to run
`install`, which is the second command above.

`install` writes `~/.config/systemd/user/agent-hq.service`, enables lingering (so the service
survives logout), enables the unit at boot, starts it, and finishes by running `check`.

### A3. Confirm

```bash
scripts/agent-hq-deploy.sh check
curl -s http://127.0.0.1:5317/health
```

A healthy install prints something like:
`{"status":"ok","provider":"zcode","providerSchema":"ok","providerDetail":"schema version 24"}`.

Open <http://127.0.0.1:5317/> — loopback is trusted, so you should see the plans table with no
login (empty, or already populated if Agent HQ is dogfooding itself).

Cold start takes roughly 13–20 seconds because the first ZCode session sync completes before the
port opens; the deploy script waits for it and reports the elapsed time. `check` exits non-zero
when health fails or when the running process is not the release `current` points at, so it is
safe to use in scripts and CI.

## Path B — hub (Docker + PostgreSQL)

```bash
git clone https://github.com/benow/agent-hq.git ~/apps/agent-hq && cd ~/apps/agent-hq
umask 077
{
  echo "AGENTHQ_PG_PASSWORD=$(openssl rand -hex 16)"
  echo "AGENTHQ_ADMIN_USER=<admin-user>"
  echo "AGENTHQ_ADMIN_PASSWORD=<admin-password>"
} > .env
chmod 600 .env
# edit .env: replace the placeholders with the admin username and password you choose
scripts/agent-hq-deploy.sh container up
```

`container up` builds the image, starts Compose, waits for health, and checks. Volumes keep
state. Details, backup, and rollback: [Operations — Container mode](operations.md#container-mode-the-always-on-hub).

Bootstrap: on **first** start, both `AGENTHQ_ADMIN_USER` and `AGENTHQ_ADMIN_PASSWORD` must be
set or no admin identity is created. Later starts with the same variables warn and ignore.
Never commit `.env`. Never put a real password in documentation or a ticket.

The host publish is `${AGENTHQ_BIND:-127.0.0.1}:5317:5317`. The default host bind is loopback.
Widening `AGENTHQ_BIND` past loopback is a security decision and requires identities — see
[Operations — identities](operations.md#identities-and-authentication).

A request to the **published** port typically arrives from the Docker bridge, so it is **not**
loopback-trusted even when `AGENTHQ_BIND` is `127.0.0.1`. First open of the hub UI is therefore
`/login`. Health and MCP from the host need `Authorization: Bearer <token>` (or a session
cookie). The container healthcheck itself curls `127.0.0.1` **inside** the container and stays
loopback-trusted.

No ZCode integration runs inside the container: the provider degrades to `missing` by design.
Repositories and sessions arrive via spokes — [Hub and spokes](features/distributed.md).

## After either shape: first open and workers

| You are on… | Open | What you should see |
|---|---|---|
| Laptop, loopback | <http://127.0.0.1:5317/> | The board, no login |
| Hub, or any non-loopback bind | The hub URL | Redirect to `/login`; sign in, then the board |

Then [Basic usage](usage.md): register a repository, submit a plan, connect MCP.

### Optional: connect ZCode

```bash
./scripts/install-zcode-integration.sh --repo /path/to/your/project
```

This copies the receipt-led `/plan` prompt pack into `~/.zcode/commands/plan/`, removes any legacy
Agent HQ `UserPromptSubmit` hook entry from `~/.zcode/settings.json` (it never adds one), and
appends a short section to the repository's `AGENTS.md`. It is idempotent and never overwrites a
command template you have edited. The prompts tell the agent to run the repository's receipt
engine (`scripts/nastv-plan-state.sh next <plan>`) and record the printed receipt; typing a prompt
records nothing. See [the ZCode integration](features/zcode-integration.md) for the hook-feed
disable and the Phase 3 removal note.

ZCode is optional. Without it, plans, the UI, REST, and MCP still work — you just lose the installed
`/plan` prompt pack. Other harnesses use the UI, REST, and MCP; a second installable adapter is not
shipped.

### Optional: see it populated without agents

```bash
scripts/seed-demo.sh /path/to/a/scratch-repo
```

Registers a demo repository and creates plans in every interesting state. Re-running it adds
nothing new.

## Running from source (development)

```bash
./scripts/dev-run.sh                              # same port, same database as the service
AGENTHQ_PORT=5399 ./scripts/dev-run.sh            # scratch instance on another port
AGENTHQ_PORT=5399 AGENTHQ_DATA=/path/to/scratch-data ./scripts/dev-run.sh   # scratch data too
```

`dev-run.sh` refuses to start while the installed service holds the same port — deploy your
change instead (`scripts/agent-hq-deploy.sh`), or use a scratch port. A scratch instance shares
the service's database unless you also set `AGENTHQ_DATA`; be deliberate about which you want.

## Configuration

All configuration is environment variables. Defaults are correct for a single-user laptop.

| Variable | Default | Meaning |
|---|---|---|
| `AGENTHQ_PORT` | `5317` | Listen port on the laptop shape |
| `AGENTHQ_URL` | `http://127.0.0.1:$AGENTHQ_PORT` | Full bind URL; overrides `AGENTHQ_PORT`. The laptop default stays loopback |
| `AGENTHQ_BIND` | `127.0.0.1` | **Hub host bind** in `compose.yaml`. Widen only with identities live |
| `AGENTHQ_DATA` | `~/.local/share/agent-hq` | Data directory (database, logs) on the laptop shape |
| `AGENTHQ_DB` | `$AGENTHQ_DATA/agent-hq.sqlite` | Agent HQ's own SQLite database |
| `AGENTHQ_DB_PROVIDER` | `sqlite` | `postgres` switches the hub to the PostgreSQL stores |
| `AGENTHQ_PG_CONNSTR` | unset | PostgreSQL connection string; required when `AGENTHQ_DB_PROVIDER=postgres` |
| `AGENTHQ_PG_PASSWORD` | unset | Hub Compose credential; required for `container up` |
| `AGENTHQ_ADMIN_USER` | unset | First-start admin username (with the password below) |
| `AGENTHQ_ADMIN_PASSWORD` | unset | First-start admin password; never commit it |
| `AGENTHQ_ZCODE_DB` | `~/.zcode/cli/db/db.sqlite` | ZCode's session index, opened **read-only** |
| `AGENTHQ_HUB_URL` | unset | Set → this process is a **spoke**; UI and MCP are withheld |
| `AGENTHQ_LOG_ASPNET` | `Warning` | Framework log floor; `Information` restores per-request lines |
| `AGENTHQ_LIVE` | unset | `1` enables the read-only live smoke tests in the test suite |

Script-level knobs (deploy only, not read by the service): `BASE_DIR`, `SERVICE`, `KEEP_RELEASES`
(default 3), `STAGE_DIR` (deploy a prebuilt pile instead of building), `HEALTH_DEADLINE`.

The ZCode provider never falls back to your real `~/.zcode` database on a misconfigured host; it
degrades to "no sessions" rather than mirroring live work.

## Uninstall (laptop)

Nothing outside two directories is touched: the unit lives in `~/.config/systemd/user/` and all
data in `~/.local/share/agent-hq/`.

```bash
scripts/agent-hq-deploy.sh stop
systemctl --user disable agent-hq
rm ~/.config/systemd/user/agent-hq.service && systemctl --user daemon-reload
# optional, deletes releases, database and logs:
rm -rf ~/.local/share/agent-hq
# optional, if nothing else needs your session to survive logout:
loginctl disable-linger "$USER"
```

Hub stop (volumes kept): `scripts/agent-hq-deploy.sh container down`.

To undo the worker-agent side, remove `~/.zcode/commands/plan/` and, if present, the `agent-hq`-tagged
hook entry from `~/.zcode/settings.json`. A v6 install writes no hook; only a legacy install may
still have one — see [The ZCode integration](features/zcode-integration.md#undoing-the-installation).

## Troubleshooting a first install

| Symptom | Cause and fix |
|---|---|
| `deploy` prints "port 5317 is in use by something other than agent-hq" | Something else holds the port. Find it with `ss -ltnp \| grep 5317` and stop it, or choose another `AGENTHQ_PORT` |
| `deploy` prints "no agent-hq unit installed for …" | Expected on a first deploy: run `scripts/agent-hq-deploy.sh install` |
| `install` refuses: a `dev-bridge.service` unit exists | This project was previously named dev-bridge and both want the same port and data dir. Retire the old unit first: `systemctl --user disable --now dev-bridge && rm ~/.config/systemd/user/dev-bridge.service && systemctl --user daemon-reload`. Its data directory can stay |
| Health stays `providerSchema: "missing"` | Agent HQ could not read a ZCode database at `AGENTHQ_ZCODE_DB`. Plans and the UI still work. See [Sessions](features/sessions.md#when-zcode-is-missing) |
| `/health` reports `providerSchema: "schema-ahead"` | Your ZCode is newer than the version Agent HQ was tested against. Session features degrade gracefully; bump `TestedZCodeSchemaVersion` only after checking the schema |
| The service dies when you log out | Lingering is off: `loginctl enable-linger "$USER"` |
| New release is not healthy and the deploy rolled back | `scripts/agent-hq-deploy.sh logs` shows the journal; the previous release is running again |
| Browser opens `/login` on the hub | Expected: the published port is not loopback-trusted. Sign in with the bootstrap admin |
| `container up` refuses: set `AGENTHQ_PG_PASSWORD` | Put the PostgreSQL password in `.env` before deploying |
