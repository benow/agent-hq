# Web UI

**First open.** On the laptop shape, open <http://127.0.0.1:5317/> — loopback is trusted, so
the board appears with no login. When the bind is **not** loopback, or the request arrives on
a Docker-published port (typically not loopback-trusted), an anonymous browser is redirected
to `/login?next=` plus the original path and query. Sign in with an identity; the session is a
cookie. After sign-in you return to that same-origin path, or to the board when `next` is empty
or not a same-origin path.

![Plans board from a scratch seed-demo instance](../images/board.png)

![Sign-in page](../images/login.png)

The UI is one page: a **Build** panel (named lease
holders including `uat-it` and `uat-it-2` with since-when and PID liveness, both UAT
slot SHAs, current step, recent durations with start/end when known, a diagnosis line
for stale/unknown, paused, quarantined, already pushed / deployment outstanding,
pending delivery, leftover testdb owners and retained demo age, open build-system
problems), a plans table (or the **Board** view), a plan fly-out, and an activity panel.
It is plain HTML, CSS and JavaScript served from
`src/AgentHQ.Api/wwwroot/` — no build step, no framework, no external requests, no fonts or
analytics loaded from anywhere.

**Phone scroll.** Every HQ page must touch-scroll on a phone viewport (390×844 and 360×740),
including the default board landing after the Build snapshot has loaded. The measured failure
was that landing: Build is about 1800 px tall, `main` clipped it, and the plan table started
below the viewport, so a swipe did nothing. On `max-width: 560px`, `main` is the vertical
touch scroller and Build stays in document flow. Desktop above 560 px keeps `body`
overflow-hidden; `main` already scrolls to the collapsed Build summary. `/summary` and `/summary/{id}` stay document-scrollable. Anonymous HTML navigation
returns through `/login?next=` to the original same-origin path and query.

## The plans table

One row per plan: name and slug, its terse **description** (one-line ellipsis, full text in the
row's `title`), status, blocked badge with reason, step progress, priority, the session of
record, and when it last changed. The description is explicit when the submitter supplied one,
otherwise derived deterministically from the plan's Summary / Decision / Goal section (never an
AI summary).

Every column header sorts (click again to reverse). Filters combine freely:

| Control | What it does |
|---|---|
| Status menu | Multi-select checkbox popover in lifecycle order (submitted … fixing) with **All** and **Active** shortcuts. Active = every status except `done`, `abandoned`, `deferred`, `cancelled`; selecting nothing behaves as All. State persists in `localStorage` (`agenthq.statusFilter`) and applies to both Table and Board. Any unknown status returned by the server appears under *Other* so no row is silently dropped |
| **Ready** chip | `in_review`, not blocked, every dependency `verified` or `done` — the same set `GET /plans?ready=true` returns |
| **Blocked** chip | The needs-attention queue (`?blocked=true`) |
| **Now** chip | Moving (`implementing`/`verifying`/`fixing`/`in_review`), blocked, or touched within the last 7 days — `done` and `verified` never count, however recently they changed. One rule, server-side (`GET /plans?now=true`, `PlanNow.IsNow` in Core); the chip asks the server rather than re-deriving |
| Repository | Narrow to one registered repository |
| Search | Text match over the loaded rows |

Chips toggle off when clicked again. All filters compose with AND (status AND Ready/Blocked/Now
AND repository AND search). Sorting is client-side on the loaded rows, because the list is small
and already complete. The status filter also applies on the Board view; Ready/Blocked/Now,
repository and search remain Table controls.

The table follows the event stream, so a plan that changes in another tab, by an agent, or by a
`/plan` command updates in place without a refresh.

## The board view

The **Table / Board** toggle in the filter bar switches the same page to the activity board
(`GET /dashboard`, the server's fleet-wide snapshot — see
[Activity dashboard](activity-dashboard.md)). Table-only controls (status, chips, repository,
search) hide in Board mode; the toggle is the only mode control.

The board renders the server's buckets directly; it never re-derives readiness or ordering:

- **In progress** — `implementing`/`verifying`/`fixing` cards with step progress, the linked
  session with its live/idle state and last-seen time, and a **stalled** badge when no live
  session is attached.
- **Queued** — ready work (`in_review`, not blocked, dependencies verified/done) in server rank
  order: `#rank`, priority badge, step progress, direct dependencies and the unmet blockers it
  is waiting on. A plan held by a live implement claim drops out of the ready queue (the server
  rule; `includeClaimed` on the API/MCP opts back in, and a claimed row that is still shown notes
  who holds it). Priority (`PATCH /plans/{id}` or the fly-out's Priority control) is the
  ordering lever; `created_at` ascending breaks ties.
- **Verification** — `implemented` cards with the claiming session (`implemented by …`) and
  how long they have been waiting.
- **Recently finished** — `verified`/`done` cards with their `finishedAt` inside the rolling
  **last 30 minutes** (`finishedMinutes`, default 30; `GET /dashboard?finishedMinutes=`). The lane
  header states the window and count, and the hint says finished work has evidence under its
  plan. The Table keeps the full history.
- **Attention strip** above the lanes — blocked plans with their reason and unmet blockers,
  stalled in-progress plans, the verification queue repeated so it is flagged separately, and
  **Scope clashes** pairs (two live plans with overlapping write scopes, listing the shared paths
  — advisory only, never a block).

Each card carries the plan's terse description (clamped to at most two lines), a **✋ owner
chip** when a live claim holds it (holder, since-when and worktree/branch in the tooltip) and a
**⚠ clash badge** when its declared write scope overlaps another live plan (partner and
overlapping paths in the tooltip), and is a button (click or Enter/Space) that opens the existing
plan fly-out, so every action still goes through the same state machine. The table rows carry
the same owner/clash chips. `plan.claimed`, `plan.released` and `plan.write_scope_changed` join
the known event types, refresh the board, and are described in the Activity feed. A short summary line above the strip shows the bucket totals and the
finished window; with a status filter active it says the counts match the filter. The status
filter applies to the Board lanes and Attention strip as well as the Table.

Live updates ride the existing `/events` stream: `plan.updated` patches the card's progress and
version in place from the payload, while structural events (`plan.created`,
`plan.status_changed`, `plan.blocked`/`plan.unblocked`, `plan.session_linked`,
`session.created`/`session.updated`) coalesce into a `GET /dashboard` refetch. After a stream
reconnect the board refetches the whole snapshot, so a gap cannot leave stale cards. On narrow
screens the four lanes stack; the board region and lanes keep visible scrollbars like the
table.

## The plan fly-out

Clicking a row opens a fly-out. Its header shows the plan name with the terse description
underneath. The main area has four tabs — **Plan**, the rendered markdown with its Steps
checkboxes and Status Log; **History**, every transition with actor, command, git head, note,
and a visible separation-of-duties warning where one applies; **Messages**, the plan-anchored
thread; and **Evidence**, completion evidence for implemented/verifying/verified/done plans:
linked feature write-ups (title, body, the **How to view** line, and links to
`/feature-videos/{id}`, the write-up, and `/summary`), the checked-steps summary, and the
status-history timeline. Non-terminal plans show a one-line "Not finished yet". The side panel holds the actions legal from the
current state, the blocked state and its reason, the priority control, the dependencies, a
**Claim** section (holder, since, worktree/branch, declared write scope, clash warning, and a
**Release claim** control that calls `POST /plans/{id}/release` and shows refusals verbatim), and
any warnings the last action returned.

The actions, and the states they are offered in:

| Action | Legal from |
|---|---|
| Send back to refining | `in_review` |
| Mark implemented | `implementing`, `fixing` |
| Enter verification | `implemented` |
| Pass verification | `verifying` |
| Fail → fixing | `verifying` |
| Close out (done) | `verified` |
| Defer / Reactivate / Abandon | as the lifecycle allows |
| Block / Unblock | anywhere (the orthogonal flag) |
| Set priority | anywhere |

Every action goes through `POST /plans/{id}/commands` as the equivalent `/plan <command>` with
actor `andy`. The browser therefore writes exactly the same history vocabulary as an agent, and
obeys exactly the same state machine — refusals are shown verbatim instead of being second-guessed
by the UI. Blocking is the one exception, because it is a flag and not a status: it uses
`PATCH /plans/{id}/status` with `{blocked: true|false}`.

Close the fly-out with its ✕, with Escape, or by clicking anywhere outside it. A strip of the
table stays visible while it is open, so that "anywhere outside" always exists. The press that
dismisses an overlay is consumed, so on a narrow screen it cannot also open the row it landed on.

## Activity

The **Activity** button in the top bar opens a panel with:

- a live tail of the event stream — sessions, plan changes, blocks, hook rejections;
- the most recently active sessions, so "what is running right now" is one click away;
- a badge counting events that arrived while the panel was closed.

The sessions list is a **pulse, not an archive**: `/overview`'s `recentSessions` is one
recency-ordered list (hub and spoke sessions interleaved, capped at 15), and each entry
says who (worker, for spokes), what (title), since when (`started`), activity status
(active/idle — active means touched in the last 30 minutes), and — when the session is a
plan's session of record — the plan slug, clickable through to the plan. Entries quiet for
over a week render muted. Entries older than the cap are gone by design: the board's Now
chip, not this list, is where "what should I look at" lives.

It closes the same three ways as the fly-out, and has a *clear* action for the visible list.

Under the hood the panel reconnects with `Last-Event-ID`, falls back to `?sinceSeq=` polling for
two seconds at a time while the service is restarting, and displays event types it does not
recognise — so a new event type from a future version shows up without a UI change. The details
are in [Events](events.md#the-activity-panel).

## Submitting and registering

**Submit plan** opens a dialog: pick a repository, give the plan a name, paste or write the
markdown. The dialog names the convention sections, and the response's soft-validation warnings
(missing Steps, Verification Criteria or Documentation) are shown in place.

**Repositories** lists what is registered and registers a new directory by absolute path.
Registering a directory starts its plans watcher immediately, so plans written there by hand are
found as well as ones submitted through the API.

## What's new

The top bar links **What's new** to `/summary`, the published feature write-up digest (see
[Feature summary](feature-summary.md)). A finished plan's **Evidence** tab carries the same
write-up title/body/how-to-view and the video link directly beside its history and steps.

## Health and connection indicators

The top bar shows two indicators:

- **health** — the service's own health, including whether the worker-agent integration is
  reading its session index (`providerSchema: ok | missing | schema-ahead`);
- **events** — `live` (stream connected), `polling` (stream down, catching up by cursor),
  `reconnecting`, or `offline`, with the last sequence number seen.

When the activity panel looks stale, read those two before anything else.

## Design constraints

These are deliberate and should survive future changes:

- **No build step, no dependencies.** Every asset is served from the assembly. This keeps the
  UI reviewable, testable in-process, and identical between `dotnet run`, a systemd deploy and
  the test host.
- **The server is the authority.** The UI never computes whether an action is legal on its own
  initiative; it offers the actions the lifecycle allows and displays refusals as they come.
- **No external requests.** A page load makes no request beyond `127.0.0.1`; a contract test
  enforces this.
- **Scrollable regions show their scrollbars.** Table, fly-out body and activity list use
  themed, always-visible scrollbars: an invisible scrollbar reads as unscrollable content.
- **A phone viewport must touch-scroll every page**, default board landing included, after
  the Build snapshot has loaded. At `max-width: 560px`, `main` is the page scroller. Desktop
  above 560 px keeps `body` overflow-hidden; `main` already scrolls to Build.
- **The top bar's height is measured, not assumed.** Overlays anchor beneath a CSS variable set
  by a `ResizeObserver`, so they keep working when the bar wraps on a narrow screen.

## Seed data

To exercise the table without agents:

```bash
scripts/seed-demo.sh /path/to/a/scratch-repo
```

Registers a repository and creates plans in several states, driving the transitions through the
hook feed when a real session exists (so attribution is realistic) and through the status API
otherwise. Steps are ticked directly in the files, so the watcher emits real progress changes.
Re-running is idempotent.

## See also

- [API reference](api.md) — every endpoint the UI calls
- [Activity dashboard](activity-dashboard.md) — the snapshot behind the Board view
- [Events](events.md) — the stream the table, board and activity panel follow
- [Plan lifecycle](plan-lifecycle.md) — the states the action menu mirrors
- [Basic usage](../usage.md) — the first hour after install
