# Basic usage

The first hour after a successful install. Setup itself is [Installation](installation.md).
This page assumes Agent HQ is already healthy on loopback (`http://127.0.0.1:5317`) unless you
widened the bind.

## 1. Health

```bash
curl -s http://127.0.0.1:5317/health
```

A healthy laptop install prints something like:
`{"status":"ok","provider":"zcode","providerSchema":"ok","providerDetail":"schema version 24"}`.
`providerSchema: "missing"` means ZCode's session index is not readable; plans and the UI still
work.

On a **hub**, a request to the published host port typically arrives from the Docker bridge, so
it is **not** loopback-trusted. Send credentials:

```bash
curl -s -H "Authorization: Bearer <token>" http://127.0.0.1:5317/health
```

Obtain `<token>` with `POST /auth/login` (`grant: "token"`) using the admin identity you
bootstrapped. Never put a real token in a committed file.

## 2. Open the UI

- **Loopback laptop:** open <http://127.0.0.1:5317/>. The board appears with no login.
- **Anything that is not loopback** (widened bind, Docker-published port, LAN address): the
  browser is redirected to `/login`. Sign in with the admin username and password from
  bootstrap (`AGENTHQ_ADMIN_USER` / the password you chose). After sign-in you get the same
  board: Build panel, plans table, fly-out, activity.

The board is documented in [Web UI](features/web-ui.md).

## 3. Register a repository or submit a plan

**In the UI.** **Repositories** registers a directory by absolute path. **Submit plan** picks a
repository, names the plan, and takes markdown. Soft-validation warnings (missing Steps,
Verification Criteria or Documentation) show in the dialog.

**From the API** (loopback laptop — no header; otherwise add `Authorization: Bearer <token>`):

```bash
curl -s -X POST http://127.0.0.1:5317/repositories \
  -H 'Content-Type: application/json' \
  -d '{"rootPath":"/path/to/your/project","isDefault":false}'

curl -s -X POST http://127.0.0.1:5317/plans \
  -H 'Content-Type: application/json' \
  -d '{"repo":"/path/to/your/project","name":"first-plan","markdown":"# First plan\n\n## Goal\nShow the board.\n"}'
```

Plans also move from MCP `submit_plan` and from spoke-routed `/plan` commands.

## 4. Optional: seed a demo board

```bash
scripts/seed-demo.sh /path/to/a/scratch-repo
```

Registers a repository and creates plans in several lifecycle states so the table is populated
without agents. Re-running it adds nothing new. Point it at a scratch directory of your own;
do not seed a live household hub from a public walkthrough.

If the instance is not on port 5317: `PORT=5399 scripts/seed-demo.sh /path/to/a/scratch-repo`.

## 5. Connect MCP

MCP is `POST /mcp` (streamable HTTP). Loopback may omit credentials. Off loopback, send
`Authorization: Bearer <token>` with an `agent` or `admin` identity.

```json
{
  "mcp": {
    "servers": {
      "agent-hq": {
        "type": "http",
        "url": "http://127.0.0.1:5317/mcp",
        "headers": {
          "Authorization": "Bearer <token>"
        }
      }
    }
  }
}
```

On loopback you may omit the `headers` block. Orient with `get_overview`. Tool list, Exchange
tools, and the orientation rhythm: [MCP tools](features/mcp.md). Addressed questions and files:
[Exchange](features/exchange.md).

## 6. Optional: the ZCode pack

ZCode is the shipped session adapter. Its integration installs the receipt-led `/plan` prompt pack
and removes the legacy prompt-feed hook entry; typing a prompt records nothing, if the repository
has the receipt engine the prompted agent records the receipt. Without the pack, plans, the UI,
REST, and MCP still work.

```bash
./scripts/install-zcode-integration.sh --repo /path/to/your/project
```

What it writes: [The ZCode integration](features/zcode-integration.md). Other coding harnesses
use the UI, REST, and MCP; they are not a second installable adapter today.

## Where next

| You want to… | Read |
|---|---|
| Keep it healthy | [Operations](operations.md) |
| Understand the lifecycle | [Plan lifecycle](features/plan-lifecycle.md) |
| Every REST route | [API reference](features/api.md) |
