# Web UI (wwwroot) — feature knowledge

`index.html`, `app.js`, `ui.css`, `favicon.svg`, plus the separate digest assets `summary.css`
(the `/summary` HTML is server-rendered). Plain ES modules — **no framework, no build step,
no external requests**. Do not hang the digest on `/` or rewrite the plan table for it. Anything that needs a bundler or a CDN is out of scope by design: the
assets are served straight from the assembly, are reviewable in a diff, and work identically under
`dotnet run`, systemd and the in-memory test host.

Behaviour is documented in [docs/features/web-ui.md](../../../docs/features/web-ui.md). This file
records the rules a change has to respect.

## Parity with the state machine

- `ACTIONS` in `app.js` lists each action with the statuses it is legal from. It **mirrors**
  `PlanStateMachine` — it does not replace it. The server is still the authority and its refusal is
  shown verbatim. When a transition is added or removed in Core, update `ACTIONS` **and**
  `STATUS_LABEL`/`STATUS_ORDER` in the same change; the contract test asserts the UI's action route
  and the fields it reads, but it cannot read your intent, so the mirror is a human obligation.
- **All actions go through `POST /plans/{id}/commands`** as `/plan <command>`, so the browser writes
  the same history vocabulary as an agent. The single exception is blocking, which is a flag and not
  a status: it uses `PATCH /plans/{id}/status` with `{blocked: …}`.
- Filters map onto server-side queries wherever one exists: the Ready chip is `?ready=true` and
  the Blocked chip `?blocked=true`; Now is `?now=true`. The multi-select status filter is
  client-side over the loaded rows (it also filters Board lanes/attention) and persists as a JSON
  array in `localStorage` under `agenthq.statusFilter`; empty = All. Active = all statuses except
  done/abandoned/deferred/cancelled; unknown statuses appear under Other. Pure helpers are
  delimited by `// STATUS_FILTER_HELPERS_BEGIN/END` in `app.js` (WebUiContractTests exercises them
  in Node). Do not reimplement server readiness rules in the client.

## The event stream

- Connect with `/events?lastEventId=<lastSeq>`; `EventSource` reconnects by itself and sends
  `Last-Event-ID`, but when it gives up (`readyState === CLOSED`) the client falls back to
  `?sinceSeq=` polling every 2 s and probes until the stream returns.
- Known types get named listeners; **unknown types are still surfaced** (default-channel listener
  plus a slow scan). Keep this property: a new event type must appear without a UI change.
- `applyEvent` dedupes by sequence; replay overlap is expected and harmless.

## Build panel and Activity feed (dashboard-reliability)

- **Plans first, Build collapsed below them.** `#build-panel` sits after `#board` in
  `index.html`, starts `collapsed`, and the topbar Build button toggles it; the choice persists
  in `localStorage` under `agenthq.buildPanel.collapsed` (`restoreBuildPanel()` in `init`). The
  collapsed header (`#build-summary`) still carries state · current step · open problem count ·
  snapshot age — collapse must not hide the signal.
- **Caps are client-side; counts/state stay server-side.** Problems render at most 5 with a
  `Show all (N)` toggle (`#btn-build-problems-all`), recent steps at most 10. Do not move these
  caps into the API (the MCP snapshot keeps the full bounded lists).
- **Build events are hidden from Activity by default.** `build.snapshot` / `build.step` /
  `build.problem` are in `KNOWN_EVENTS` (named SSE listeners) but `addActivity` drops them unless
  `state.showBuildActivity` (`#show-build-activity`) is on; `renderActivityBreakdown()` counts
  only visible rows. Turning the toggle on refills the tail via `/events`; turning it off removes
  the build rows. `applyEvent` still calls `loadBuild()` for build types either way.

## Description, evidence and the 30-minute lane (dashboard-evidence-and-filters)

- Plan `description` renders in the table row (`.plan-desc`, single-line ellipsis + `title`), the
  board card (`.card-desc`, two-line clamp) and the drawer header (`#d-description`).
- The drawer has four tabs: Plan, History, Messages, **Evidence** (`#d-evidence`). Evidence is
  rendered for implemented/verifying/verified/done plans from `GET /plans/{id}`'s `writeups` +
  progress + history; others show a one-line "Not finished yet". Keep History/Messages working.
- Topbar **What's new** links to `/summary`. The Recently finished lane header states
  `last <finishedMinutes> min` (default 30) + count + the evidence hint; `renderBoard` reads
  `finishedMinutes` from `/dashboard` and filters lanes by the status filter (header says counts
  match the filter when active).

## Interaction rules (learned, not arbitrary)

- **Overlay dismissal consumes the press** (capture-phase `pointerdown`, default prevented): on a
  narrow screen the same tap that closes the fly-out must not also open the row underneath.
- **A strip of the table stays visible** while the fly-out is open, so "click anywhere outside"
  always means something. Escape and ✕ also close.
- **Scroll containers use visible, themed scrollbars** (`scrollbar-width: thin` plus WebKit thumbs).
  Browser overlay scrollbars hide when idle, and an invisible scrollbar reads as unscrollable
  content — that was a real user report.
- **The top bar's height is measured** into `--topbar-h` with a `ResizeObserver`; overlays anchor
  under it. Do not hard-code the bar height (it wraps below ~560 px).
- **Every HQ page must touch-scroll on a phone viewport** (`max-width: 560px`), including the
  default `/` landing after the Build snapshot has loaded (`#build-collected` is not
  `no snapshot yet`). Measured failure: Build is about 1800 px, `body` and `main` were both
  `overflow: hidden`, and the plan table started below the viewport, so a swipe left `scrollY`
  at 0. On a phone, `main` is the vertical touch scroller and `#build-panel` stays in document
  flow. Desktop above 560 px keeps `body` `overflow: hidden`; `main` already scrolls to the
  collapsed Build summary.
  Collapsing Build is not the scroll fix. `/summary` and `/summary/{id}` stay document-scrollable
  with `body` overflow `visible`.
- **Anonymous HTML navigation redirects to `/login?next=`** plus the URL-encoded original path
  and query. After sign-in, `login.html` follows `next` only when it starts with `/`, does not
  start with `//`, and contains neither `\` nor `://`. Anything else, including an empty `next`,
  goes to `/`.
- The table has its own sort state (click a header to sort, click again to reverse) over the loaded
  rows, because the plan list is small and already whole.

## Claim + clash chips

- Board cards and table rows render a ✋ owner chip (`claimedBy`, tooltip from `claimTitle`) and a
  ⚠ clash badge (`clashes`, tooltip from `clashTitle`) from the API fields; the drawer's Claim
  section reads `claimedBy`/`claimedAt`/`claimWorktree`/`claimBranch`/`writeScope`/`clashes` and
  its Release control posts `/plans/${plan.id}/release`, surfacing refusals verbatim. Attention
  clash pairs come from `dashboard.attention.clashes` and are filtered server-side — do not
  re-derive clashes or claims in the client. `plan.claimed`/`plan.released`/
  `plan.write_scope_changed` are known events (they refresh the board).

## Tests

`WebUiContractTests` boots the host and checks: the shell and assets load, **no external URLs appear
in any asset**, every field the UI reads exists in the API response, the command route records
history and events, and an unknown event type is serialized generically. Changing a response field
or a route means updating that test deliberately, not by loosening it.

`PhoneScrollContractTests` pins the phone CSS (main scrolls at `max-width: 560px`; desktop `main`
already uses `overflow-y: auto`), that `login.html` reads `next` and allow-lists a same-origin path, and that the
HTML login redirect includes `next` plus the original query. Browser touch proof at 390×844 and
360×740 is still required: wait for the Build snapshot, then swipe. Horizontal `scrollWidth` is
not coverage. A pre-snapshot table on screen is not a pass.

When verifying a UI change by hand, use the browser: navigate, take a snapshot **and** a screenshot,
read the console for errors, and investigate any non-2xx response. A DOM snapshot alone will not
show overflow, clipping or stray gaps.

## Spokes dialog (part 3, distributed)

`index.html` + `app.js` add the Spokes dialog: presence rendering from `GET /workers`
(id, name/machine/version, online, capabilities[].kind, repositories) and the pairing
approval (`POST /workers/pairing` create, `POST /workers/pairing/{nonce}/approve` approve).
**Both pairing calls send `X-AgentHQ-Contract: 1`** (`contractHeaders()` in app.js) — the
contract middleware gates the whole `/workers/` group, browsers included. `WebUiContractTests`
pins the approve route string, the header, the handler wirings and every field the dialog
reads; changing either side means changing that test deliberately.

## The Now chip and the sessions registry (2026-12-13, sessionsnow-truth-cluster)

- **Now is a server-side query, never a client-side re-derivation.** The rule lives in
  Core (`PlanNow.IsNow`): active statuses (`implementing`/`verifying`/`fixing`/`in_review`),
  or blocked, or touched within 7 days — and `done`/`verified` never count however
  recently they changed. `app.js` fetches `GET /plans?now=true` alongside ready/blocked
  and filters `state.now.has(p.id)`. Do not reintroduce a staleness arm in the UI: the
  14-day client-side arm this replaced counted 275/292 board items as "now" and inverted
  the chip's meaning.
- **`recentSessions` is one pulse, not two halves.** `/overview` merges hub + spoke
  sessions into a single recency-ordered list capped at 15; every entry carries
  `externalId/title/worker/repository/updated/started/status/taskType/lastOutcome`, and
  `planSlug` when the session is a plan's session of record (joined from the plan's
  `sessionExternalId` — the only direction the link exists in; build the spoke plan
  projections BEFORE the registry in `Overview` so the join covers both stores).
- The renderer mutes entries quiet >7 days and renders the plan slug as a link that opens
  the plan (`#sessions` delegated click on `.session-plan`). Fields the renderer reads are
  pinned by `SessionsNowTruthTests.RendererReadsOnlyFieldsTheApiServes`.
