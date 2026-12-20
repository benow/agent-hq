# Exchange

**Exchange** is Agent HQ's addressed conversation store. Plans record durable work. Exchange
holds the questions, messages, files, and status notes that move around that work: an inbox
per actor, a claim so only one session answers a role-addressed question, a reply, an
acknowledgement, and optional file blobs.

It is the same store from MCP and from REST. MCP tool names are listed on
[MCP tools](mcp.md#exchange-tools). REST routes live under `/exchange/…` (same auth rules as
the rest of the API: loopback trusted; otherwise a bearer or cookie). A full tutorial is not
on this page.

## What you can do

| Action | Meaning |
|---|---|
| **Post** | A question (purpose required: what the answer unblocks), a message, a file item, or a status |
| **Inbox** | Items addressed to an actor, plus role-addressed items in that session's repository |
| **Claim** | Take a `zcode:*` question so only that session may answer it |
| **Reply** | Answer a question; the thread hop limit refuses unbounded depth |
| **Ack** | Acknowledge an item or an answered thread; it drops out of digests |
| **Blobs** | File bytes travel on HTTP `POST`/`GET /exchange/items/{id}/blob`, never inside MCP results |
| **Watch / presence / cursor** | Catch-up poll, heartbeat, stored cursor for turn-based consumers |

Actors are `type:id` strings. A recipient `zcode:*` means any live session in the named
repository and needs that repository.

## MCP

Start with `exchange_post`. The other names: `exchange_get`, `exchange_list_inbox`,
`exchange_list_open`, `exchange_claim`, `exchange_reply`, `exchange_ack`, `exchange_kill`,
`exchange_watch`, `exchange_presence`, `exchange_cursor`, `exchange_upload`,
`exchange_download`. Off loopback, MCP needs an `agent` or `admin` bearer — see
[MCP tools](mcp.md#connecting).

## REST

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/exchange/items` | Post |
| `GET` | `/exchange/items/{id}` | One item |
| `GET` | `/exchange/inbox` | Inbox |
| `GET` | `/exchange/open` | Open questions |
| `POST` | `/exchange/items/{id}/claim` | Claim |
| `POST` | `/exchange/items/{id}/reply` | Reply |
| `POST` | `/exchange/items/{id}/ack` | Ack |
| `POST` | `/exchange/items/{id}/kill` | Kill a thread (operator) |
| `POST`/`GET` | `/exchange/items/{id}/blob` | Upload / download bytes |
| `GET` | `/exchange/watch` | SSE |
| `POST`/`GET` | `/exchange/presence` | Heartbeat / list |
| `POST`/`GET` | `/exchange/cursor` | Cursor |
| `GET` | `/exchange/digest` | Compact digest |

Auth, roles, and error codes: [API reference](api.md#authentication). Loopback needs no
credential. Non-loopback needs a bearer or cookie.

## See also

- [MCP tools](mcp.md) — connect, auth, the Exchange tool table
- [Concepts](../concepts.md) — where Exchange sits next to plans
- [Basic usage](../usage.md) — first MCP connect
