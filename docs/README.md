# Documentation

Agent HQ's documentation is split by audience. Start where you are:

| You are… | Read |
|---|---|
| **New here** — what is this, should I use it? | [Concepts](concepts.md): the problem, the actors, the lifecycle, laptop vs hub, Exchange |
| **Setting it up** — I want it running | [Installation](installation.md) |
| **Using it for the first hour** | [Basic usage](usage.md): health, UI, a plan, MCP |
| **Operating it** — it is deployed, keep it healthy | [Operations](operations.md): service, deploy, rollback, logs, identities |
| **Building on it** — MCP tools, REST, events, the web UI, Exchange | [Features](#features) below |
| **Contributing code** | [`AGENTS.md`](../AGENTS.md) — the directives for agents and humans working in this repo |

## Features

Each significant feature has one page. They are written to be read on their own; cross-links
point at the page that owns a topic.

| Feature | What it covers | Read when |
|---|---|---|
| [Plan lifecycle](features/plan-lifecycle.md) | The states, who moves what, the `/plan` commands, verification and separation of duties, lessons | You are defining, running or reviewing plans |
| [Plan workflow commands](features/plan-workflow.md) | The `/plan:*` worktree workflow, its one-to-one mapping onto the state commands, the plan file format, the sync verb | You are running or changing the worktree-based plan flow |
| [Sessions](features/sessions.md) | How agent sessions are discovered and tracked, digests, schema guard, degraded modes | You want to see what agents are doing, or session tracking looks empty |
| [Events and the activity feed](features/events.md) | The durable event log, SSE streaming with replay, event types, the activity panel | You are integrating with live updates, or investigating missing feed entries |
| [MCP tools](features/mcp.md) | The project-manager façade: every tool, auth off loopback, Exchange tool names, the orientation rhythm | You are wiring a project-manager agent to Agent HQ |
| [Fleet health](features/fleet-health.md) | `get_fleet_health` / `POST /fleet/health`: runner online, deploy-queue age and stuck runs, ticket/lease mismatch, report freshness and the bounded latest-report store | You are checking fleet health, wiring the half-hour reporter, or changing the report contract |
| [Activity dashboard](features/activity-dashboard.md) | `GET /dashboard` and MCP `get_dashboard`: buckets, queue ordering and priority, attention, SSE behaviour, verification | You want one live view of in-flight work, the next-up queue, recently finished work or attention items |
| [Exchange](features/exchange.md) | Addressed questions, messages, files; inbox, claim, reply, blobs | You need agents and people to leave each other work that is not a plan |
| [Web UI](features/web-ui.md) | Login when required, the Build panel, the table, Board view, filters, fly-out, activity panel | You are using or changing the browser interface |
| [Feature summary](features/feature-summary.md) | Andy's date-range digest: write-ups, demo videos, seen state, capture timing | You are recording a landed feature or opening `/summary` |
| [API reference](features/api.md) | Every REST endpoint with parameters, plus the data shapes they return | You are writing a client |
| [The ZCode integration](features/zcode-integration.md) | The receipt-led `/plan` command pack, legacy hook-feed removal, the installer, and what it writes into your home directory | You are setting up or debugging the shipped worker-agent adapter |
| [Hub and spokes](features/distributed.md) | The spoke host (mode switch, forwarder, outbox, SSE down-link, command routing, degradation) · the v1 wire contract and `AgentHQ.Client` package in [distributed-contract.md](features/distributed-contract.md) | You are building a spoke, integrating with the hub API, or changing the contract |

## Design record

The architecture plan and its decision log live in [`plans/`](plans/). They are the project's
history — the documents that were written *before* the code, with the reasons recorded as
decisions were made. They are useful when you need to know *why* something works the way it does;
the pages above describe *what* it does.

- [`plans/done/create.md`](plans/done/create.md) — the v1 architecture plan (v12 after the rename to Agent HQ)
- [`plans/done/web-ui.md`](plans/done/web-ui.md) — the web UI plan
- [`plans/conversation-enhancements-etc.md`](plans/conversation-enhancements-etc.md) — addressed
  conversation between actors (Exchange v2), and the retirement of the separate Fleet Room
- `plans/lessons.md` — accumulated lessons for repositories managed by Agent HQ
  *(created by the project's own dogfooding; it does not exist until the first lesson is captured)*
