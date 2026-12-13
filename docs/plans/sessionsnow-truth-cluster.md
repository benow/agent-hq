# Sessions/Now truth cluster

## Goal

The board's "Now" view and the Sessions panel must tell the truth about what is happening
**now**. Verified 2026-12-12 against the live hub:

- Board: 292 items; the Now chip counted 275/292 — stale `planned` plans older than the
  14-day staleness window swamped genuinely active work, inverting the meaning.
- Sessions panel: 10 LEGION nastv entries, all ~22 days old, truncated, with no status,
  no "since when", and no plan link. It read as an archive, not a pulse.

This plan is **derived-surface only**: no new backend state, no migrations, no heartbeat
writer. The session registry is derived from data the hub already stores (a heartbeat
writer is a named follow-on, deliberately out of scope).

## Decisions (approved by Linda, 2026-12-12, on Andy's delegated authority)

1. **Now means now**: a plan is "now" iff (an active status: `implementing`, `verifying`,
   `fixing`, `in_review`) OR (blocked flag set) OR (touched within the last **7 days**)
   — and `done` / `verified` are **always excluded** regardless of recency. The old
   14-day "gone quiet" arm is removed from Now; stale-quiet signal is not part of this
   chip (a separate "gone quiet" affordance may follow, not in this plan).
2. **Derived registry**: `/overview`'s `recentSessions` is enriched in place — one
   recency-ordered merged list (hub + spokes), explicit `status` on every entry,
   `started` where the store has it, and `planSlug` derived by matching the session's
   external id against plans' `sessionExternalId` (the join that already exists, read
   from the plan side). No schema change.
3. **Commit/push on main as stages land** — approved, provided the repo is clean for
   those stages.

## Context

- Now filter: `src/AgentHQ.Api/wwwroot/app.js` `NOW_STATUSES` / `isStale` /
  `visiblePlans()` (`__now` arm, lines ~281–296). `STALE_AFTER_MS = 14d` is the inversion.
- `/overview` recentSessions: `src/AgentHQ.Api/Endpoints/ApiEndpoints.cs` `Overview`
  (hub `Take(10)` + spoke sessions `Take(10)`, concatenated — two arbitrary halves, not
  one pulse). Hub session status is computed (`SessionStore.DeriveStatus`) but the panel
  renderer drops it; spoke sessions carry `taskType`/`lastOutcome`, also dropped.
- Plan↔session join: hub plans carry `SessionExternalId` (Overview already emits
  `session`); spoke plan projections carry `session` too. The reverse (session→plan) is
  derivable client-side or at the Overview endpoint by matching external ids — no new
  store.
- The laptop runs the hub in **spoke mode**; the board lives on the builds hub
  (`https://192.168.0.178:5317`). Typed `/plan` commands from this laptop do not reach
  the hub (known dead-letter finding); this plan itself was submitted via the documented
  REST fallback with Linda as actor.

## Steps

- [x] A1. Now rule: rewrite the `__now` arm in `app.js` — active statuses OR blocked OR
      `updated` within 7d, minus `done`/`verified` always; delete the 14d `STALE_AFTER_MS`
      arm from Now.
- [x] A2. Chip label says what it counts (active/recent/blocked; done and verified excluded).
- [x] B1. `/overview`: merge hub + spoke sessions into one list sorted by recency, take 15;
      emit explicit `status` (hub: `DeriveStatus`; spoke: existing derived outcome/idle
      rule), `started` (hub `TimeCreated`; spoke: absent → omit, field must still exist
      for hub entries), `planSlug` where a plan's `sessionExternalId` matches.
- [x] B2. Sessions panel renderer: show `worker · status · title · repo · since→ago`,
      plan link clickable into the existing plan detail overlay when `planSlug` present;
      stale entries (>7d quiet) render muted so the pulse reads as a pulse.
- [x] C1. Contract tests: every field the new renderer reads exists in `/overview`'s
      `recentSessions` response (extend `WebUiContractTests`).
- [x] C2. Behaviour tests: the Now rule (active in, done/verified out, 8-day-old planned
      out, 6-day-old planned in, blocked always in); the registry merge (hub+spoke one
      recency order, cap 15, status and planSlug populated when joinable).
- [ ] C3. E2E simulation keeps green; add a cross-actor assertion: a session linked to a
      plan via `/plan start` shows the plan link in `recentSessions`.
- [ ] D1. `dotnet test` green (the gate). Full suite, no piping; `scripts/test.sh`.
- [ ] D2. Live proof against the builds hub: Now count sane (small fraction of the board),
      panel shows current sessions with status and links. Receipts into the Status Log.

## Dependencies

(none)

## Verification Criteria

- V1. A plan in `planned` untouched for 8 days is NOT counted by the Now chip; the same
  plan touched 6 days ago IS. `done`/`verified` plans are never counted even when touched
  today. Blocked is always counted. (Proved by a named test, not prose.)
- V2. `/overview` `recentSessions` is a single recency-ordered list (hub and spoke entries
  interleaved by `updated`), capped at 15, and every entry carries `status`; entries whose
  session id matches a plan's `sessionExternalId` carry `planSlug`.
- V3. The Sessions panel renders `status` and, where present, a clickable plan link;
  contract tests pin every field the renderer reads.
- V4. Full suite green; E2E simulation (cross-actor, hook-fed) unchanged in behaviour and
  extended with the plan-link assertion.
- V5. Live: against the builds hub board, the Now chip counts a sane active subset and the
  Sessions panel shows recent sessions with status; screenshots/values recorded in the
  Status Log.

## Documentation

- `docs/features/` page covering the board's Now semantics and the Sessions panel (what
  each counts and why) — update or create in the same effort; link from `docs/README.md`.
- Web UI knowledge file (`src/AgentHQ.Api/wwwroot/AGENTS.md`) updated with the Now rule.

## Status Log

### 2026-12-13 — submitted

Submitted by Linda (agent role) via hub REST — the documented fallback, because typed
`/plan` commands from the laptop spoke do not reach the hub (dead-letter finding,
re-confirmed 2026-12-12). Grounded in a code survey of `app.js` (Now filter, sessions
renderer) and `ApiEndpoints.Overview` (recentSessions composition) the same day.

### 2026-12-13 — /plan start (refining), sweep

Session `sess_3cdc5aec…` took ownership via the local hook feed — which works locally even
while the up-link lags. Sweep notes, grounded in the same-day code survey:

- **Correction to the submitted entry**: the plan went through the hub's routed spoke
  submit (REST as Linda → `submit_plan` command → spoke executed, ~2 min lag) — not a pure
  REST fallback. The dead-letter finding applies to typed `/plan` prompts, not the routed
  submit path.
- **Slug**: the name's "/" was stripped by slug derivation → `sessionsnow-truth-cluster`.
  Kept deliberately: the file name is the plan's identity and there is no rename; the slug
  is cosmetic. Lesson candidate: map `/` → `-` in slug derivation.
- **Up-link lag found while verifying ingest**: the spoke's SSE down-link has been dropping
  (502 Bad Gateway through the hub's TLS edge) since 21:38 local; heartbeats ~5–7 min
  apart and the last projection snapshot was 22:50, so `plan.created` (23:06) had not
  reached the hub's lens 15 minutes later. Commands still flowed (heartbeat-claimed).
  Separate defect — filed to Linda in the thread, not in scope here.
- `started` exists only for hub sessions (`TimeCreated`); spoke projections carry only
  `ExternalTimeUpdated`. B1 keeps hub entries carrying it; spoke entries may omit it.
- Spoke "status": spoke sessions already have `lastOutcome`/`taskType`; the panel shows a
  derived activity label (active/idle by the same 30-minute rule
  `SessionStore.DeriveStatus` uses) rather than inventing new state.
- The verification queue (`implemented`) is intentionally NOT auto-included in Now: it is
  a queue, not motion; the board already surfaces it separately. (Revisit at review.)
