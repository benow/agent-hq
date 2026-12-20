# Agent HQ

**A web service that gives your AI agents somewhere to agree on work.**

Coding agents are excellent at the task in front of them and blind to everything else. Each
session starts fresh, the context of what was agreed last week evaporates, and nobody can say
which plans are waiting, which are stuck, or whether the work that was just declared "done" was
ever checked.

Agent HQ is the missing middle. It keeps a durable record of **what was planned, who did it, in
which session, and with what evidence** — and makes that state cheap for humans and agents to
read. It manages the work; it never does it.

It runs in two shapes:

| Shape | What it is | First open |
|---|---|---|
| **Laptop** | systemd user service, SQLite, bind `127.0.0.1` | Open <http://127.0.0.1:5317/> — loopback is trusted, so the board appears with no login |
| **Hub** | Docker + PostgreSQL 17, always-on | Default host bind is loopback (`AGENTHQ_BIND`, default `127.0.0.1`). A request that does **not** arrive as loopback needs a sign-in. A Docker-published port is typically **not** loopback-trusted — see [Installation](docs/installation.md) |

```bash
git clone https://github.com/benow/agent-hq.git ~/Projects/agent-hq
cd ~/Projects/agent-hq
# laptop: systemd + SQLite
scripts/agent-hq-deploy.sh && scripts/agent-hq-deploy.sh install
```

The hub path is numbered in [Installation](docs/installation.md). After either shape is healthy,
follow [Basic usage](docs/usage.md) for the first hour: health, the board, a plan, MCP.

![Plans board from a scratch seed-demo instance](docs/images/board.png)

> New here? [Start with the concepts](docs/concepts.md) — five minutes, no prerequisites.

## The problem it solves

| Without Agent HQ | With Agent HQ |
|---|---|
| Plans live in someone's chat history | Plans are markdown in your repository, committed with the code |
| "Done" is whatever the agent says | Claims carry evidence, and a **different session** verifies them |
| Nobody knows which session did what | Every transition names the session, the command and the commit |
| Blocked work silently stalls | Blocking is a flag with a reason; blocked plans are a live queue |
| The project manager can't read every transcript | Deterministic digests and a one-call operational picture |
| Lessons get relearned every session | `docs/plans/lessons.md` is consulted, extended and distilled into `AGENTS.md` |
| Agents have no addressed inbox | **Exchange** holds questions, messages, files, claims and replies |

## How it fits together

```
        you (browser)                     project-manager agent
              │  REST + SSE                      │  MCP  /mcp
              ▼                                  ▼
      ┌────────────────────── Agent HQ ──────────────────────┐
      │  plans · lifecycle · events · sessions · Exchange    │
      │  laptop SQLite  or  hub Docker + PostgreSQL          │
      └───────────────▲───────────────────────┬──────────────┘
                      │                        │
        worker agents (ZCode adapter,          │ spokes: same binary
        UI, REST, MCP)                         │ beside a worker machine
```

- **Plans** are markdown at `docs/plans/<slug>.md`, moving through
  `submitted → refining → in_review → implementing → implemented → verifying → verified → done`,
  with a rework loop through `fixing`, and `deferred` / `abandoned` from anywhere.
- **Transitions** are recorded when a `/plan <command> <file>` prompt arrives on the hook feed —
  attributed to the agent session that sent it — or when a human acts in the browser or through
  the API or MCP. All paths obey the same state machine.
- **Evidence** lives in the plan's own Status Log: commits, test output, review findings. Agent
  HQ versions and watches that file, and never parses prose into decisions.
- **Sessions** are read through from the worker agent's own index, never mirrored beyond
  metadata, and condensed deterministically — no AI summarisation in the hub.
- **Events** are durable rows: SSE with `Last-Event-ID` replay, or `?sinceSeq=` JSON polling for
  turn-based agents.
- **Exchange** is the addressed conversation store: inbox, claim, reply, acknowledgement, and
  file blobs. MCP and REST both speak it.
- **Hub and spokes.** The hub holds the UI and MCP. A spoke is the same binary beside a worker
  machine; it withholds UI and MCP and forwards to the hub.
- **Authentication.** Loopback stays trusted. Non-loopback REST, SSE, MCP, and the UI need a
  bearer token or session cookie. Anonymous HTML `/` on a non-loopback request is redirected to
  `/login`. Anonymous API/MCP is `401`.

None of this is specific to software: a plan can be research, operations or writing, and the
lifecycle is identical.

ZCode is the shipped session adapter (`/plan` commands and the prompt hook). Other harnesses can
drive Agent HQ through the UI, REST, and MCP; a second installable adapter is not shipped.

## Documentation

| | |
|---|---|
| [Concepts](docs/concepts.md) | The problem, the actors, the lifecycle — start here |
| [Installation](docs/installation.md) | Laptop vs hub, first deploy, configuration, uninstall |
| [Basic usage](docs/usage.md) | The first hour: health, UI, a plan, MCP, optional demo seed |
| [Operations](docs/operations.md) | Service, deploys and rollback, logs, health, identities |
| [Plan lifecycle](docs/features/plan-lifecycle.md) | States, commands, verification, separation of duties, lessons |
| [Sessions](docs/features/sessions.md) | Session tracking, digests, the schema guard |
| [Events](docs/features/events.md) | The event log, SSE replay, the activity feed |
| [MCP tools](docs/features/mcp.md) | Wiring a project-manager agent; auth off loopback |
| [Exchange](docs/features/exchange.md) | Inbox, claim, reply, blobs |
| [Web UI](docs/features/web-ui.md) | The board, login when required, the Build panel |
| [Hub and spokes](docs/features/distributed.md) | Spoke mode, forwarder, degradation |
| [API reference](docs/features/api.md) | Every REST endpoint |
| [ZCode integration](docs/features/zcode-integration.md) | `/plan` commands, the hook, the installer |

The full index, including the design record, is in [docs/](docs/README.md).

## Requirements

Linux. The laptop shape needs systemd user services and stores data in SQLite. The hub shape
needs Docker and PostgreSQL 17 (the compose file ships with the repo). Building from source
needs the .NET SDK 10; the deployed binary is self-contained. A ZCode installation is optional
session tracking. Details in [Installation](docs/installation.md).

## Status

Version 1, and **dogfooding**: Agent HQ's own development runs through Agent HQ, under the plans
in [`docs/plans/`](docs/plans/). The architecture plan and the decisions made while building it
are recorded there.

## Contributing

Read [`AGENTS.md`](AGENTS.md) first — it is written for both human and agent contributors, and it
is the hub for the per-feature knowledge files. Run `dotnet test` before claiming anything is done;
the suite is the gate.

## License

Not yet licensed. The repository is public for reading; no permission to reuse is granted until a
`LICENSE` file is added.
