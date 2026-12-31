# 2 — auth: name/password identities, internal and external access points

Component of: [00-OVERVIEW.md](../distributed-agent-hq/00-OVERVIEW.md) · Started: 2026-11-15

## Goal

Real authentication before the first non-loopback bind, per the standing rule that widening
exposure is a security decision. Simple by Andy's explicit call: **name/password** —
per-identity credentials, login returns a bearer token (API/MCP clients, spokes, CI) or a
session cookie (browser). Loopback stays trusted so the ZCode hook keeps its no-token,
`|| true` contract. Linda V2 reaches the hub on the LAN; Linda V1 reaches MCP only, through
an explicit external access point at the existing edge.

## Context

- Verified 2026-11-15: **no auth of any kind exists in the codebase today**, and the bind is
  hard-coded loopback. The nastv #110 two-credential brief was never implemented; this part
  supersedes it with the simpler design Andy chose.
- Principals: Andy (browser), Linda V2 (MCP, LAN), Linda V1 (MCP, external), the laptop
  spoke (worker), the nastv CI step (`notify-agent-hq`), future spokes. Four roles cover
  them: `admin`, `agent`, `worker`, `ci`.
- Linda V1's network placement must be confirmed before the external point is built: the
  nastv builds-stack plan records V1 on a cloud VM with no LAN route, while the original
  distributed-hub draft called her NAS-hosted. Probe first; the access point's shape does
  not change, but the edge placement does.

## Decisions

- **One mechanism, two token shapes.** `POST /auth/login` `{username, password}` → for API
  clients a bearer token in the body; for browsers `Set-Cookie` (`SameSite=Lax`, `HttpOnly`)
  selected by a `grant=cookie|token` field. Tokens are random 256-bit values, stored
  **hashed** (like passwords), revocable individually and per-identity. No expiry by
  default — a LAN with a handful of named principals; recorded as an accepted risk to
  revisit if exposure widens beyond the V1 MCP point.
- **Password hashing**: PBKDF2 (`Rfc2898DeriveBytes`, 210k iterations, per-user salt) —
  framework-free, boring, adequate. No ASP.NET Identity.
- **Bootstrap**: first start with `AGENTHQ_ADMIN_USER`/`AGENTHQ_ADMIN_PASSWORD` set creates
  the admin identity (idempotent; warns and ignores on later starts). Further identities
  via an admin-only endpoint. Credentials live in Postgres (part 1's store).
  **2026-11-22 amendment (Andy's call): for interactive installs the env-var bootstrap is
  superseded by a setup-code wizard** — a fresh start with no identities generates a
  one-time setup code (logged, and printed by `agent-hq init`), the first web visit shows
  an initialize wizard demanding that code, and the admin identity is created *in the
  browser* with a password the human chose. The initial password then never lives in an
  env file, a shell history, or a chat transcript (the builds deploy of 2026-11-21 parked
  a generated cleartext password in two env files — exactly the wart this removes; the
  env path remains only for headless/CI installs). Single-use code, burned on completion,
  invalid once any identity exists.
- **Perimeter rule**: requests arriving on loopback are trusted and skip auth — the hook,
  local curl, the in-memory test host. Everything else (LAN bind, external point) requires
  a valid token/cookie on **every** route: REST, SSE, MCP, static UI. No anonymous
  anything on non-loopback.
- **Roles, not scopes** (simplification Andy asked for): `admin` everything; `agent`
  reads + plan commands + exchange; `worker` the spoke endpoints only (part 3);
  `ci` the ingest endpoint only. Enforcement is one authorization helper on the endpoint
  groups; a future scope split can subdivide without wire changes.
- **External access point (Linda V1), MCP-only**: a vhost at the existing benow.ca edge
  (exact host/placement verified against nastv `AGENTS.infrastructure.md` — candidate
  `hq.benow.ca`) proxying to `builds:5317`, TLS at the edge. The hub recognises
  edge-forwarded requests (trusted proxy header) and **restricts them to `/auth/login` and
  `/mcp`** — every other path returns **404, not 401** (do not confirm surfaces to a remote
  caller). Login is rate-limited (per-source backoff); failed attempts and denials write
  audit rows. UI and everything else stay LAN-only, permanently.
- **MCP identity is an actor.** A tool call by Linda carries her identity as the actor in
  whatever the tool records (command history, exchange rows) — attribution parity with
  sessions. The `actor` passthrough convention in part 3 is the same rule on the spoke side.
- SSE: browsers authenticate with the cookie; the EventSource reconnect keeps working
  (cookie rides along; no query-string tokens — they leak into logs).

## Steps

- [x] Identities + tokens tables (Postgres migrations), PBKDF2 + token hashing, bootstrap
      env handling; admin identity-management endpoint.
      (SQLite `0004_Auth.sql` + Pg `0002_Auth.sql`; `IIdentityStore` paired stores;
      bootstrap in `BuildAsync` via options, idempotent by username.)
- [x] `POST /auth/login` (both grants), `POST /auth/logout`, token revocation; loopback
      trust middleware + non-loopback require-auth on all routes; the `{ok:false,error}`
      error shape per the repo's endpoint conventions.
      (Bad credentials answer `401` per criterion 3, not the `422` rule-refusal shape.)
- [x] Roles: the authorization helper wired to endpoint groups; MCP tool surface gets
      `agent`-role enforcement; spoke/CI groups stub-registered now, enforced from part 3.
      (One helper, `AuthPolicy.IsAllowed`, consulted by the middleware per route group;
      endpoints never re-check. `worker` passes nothing until part 3 registers its routes.)
- [x] Login rate limit + audit rows (login ok/fail, denial with route + source); audit visible
      in logs with the `Subsystem` convention (new `auth` subsystem).
      (Rate limit is in-process per source: 5 failures/10 min → 5 min backoff; documented.)
- [x] External point: trusted-proxy detection, route restriction (404 posture), edge vhost
      config (in nastv's edge config, cross-referenced not duplicated here).
      (Hub side complete and tested: `X-AgentHQ-Edge` secret header → login+/mcp only, 404
      otherwise. The vhost itself is PLANNED in nastv `AGENTS.infrastructure.md` — stand-up
      gated on the probe below and Andy's approval.)
- [ ] Linda V1 placement probe (before the edge work): confirm where she actually runs and
      that she can reach the edge host; record in Status Log.
      (PENDING — external action, needs Linda. A doc-level finding is recorded: the plan's
      candidate `hq.benow.ca` on the VPS cannot reach the builds LAN address; the
      nastv-external NAS edge is the viable host.)
- [x] Tests: auth middleware unit tests (loopback trusted, LAN anonymous → 401, wrong
      password → 401 + audit, revoked token → 401); contract tests for both grants; a
      headless MCP round trip with a bearer token against the in-memory host; external-mode
      tests (forwarded header → /mcp allowed, /plans → 404).
      (AuthTests 16, AuthExternalTests 3, AuthMcpTests 2, AuthPgTests 1 — all green; full
      suite 203 passed / 4 skipped / 0 failed.)
- [x] Docs: `docs/features/api.md` (auth section), `docs/operations.md` (identities,
      bootstrap, the external point as a recorded security decision), nastv
      `AGENTS.infrastructure.md` cross-link.

## Verification Criteria

1. Loopback: the existing hook flow works with no credentials (no regression — the E2E
   simulation passes unchanged).
2. Non-loopback anonymous request (any route, incl. `/overview` and static assets) → 401;
   with a valid token → 200. Cookie grant serves the web UI end-to-end incl. SSE reconnect.
3. Wrong password → 401 + audit row; login rate limit kicks in after repeated failures and
   says so; a revoked token stops working on the next call.
4. Headless MCP: a bearer-authenticated MCP client (the shape Linda V2 will use) completes
   `get_overview` + `get_events` — transcript captured as evidence (the B1 pattern).
5. External posture: through the edge, `/mcp` answers with V1's credentials; `/plans`,
   `/overview`, `/` and unknown paths all return 404 (not 401); login rate limit applies.
6. Linda V1 probe recorded: where she runs, which transport she used, and her captured
   request/response — criterion 4 repeated from her side before part 6 declares victory.

## Documentation

- `docs/features/api.md`: auth endpoints, token/cookie grants, roles table.
- `docs/operations.md`: identity bootstrap, token revocation runbook, the external point
  (host, TLS owner, restriction rule) as a deliberate security decision.
- nastv: edge vhost entry + link from `AGENTS.infrastructure.md`.

## Status Log

- 2026-11-15 — drafted. Supersedes the #110 two-credential brief (never implemented;
  recorded in the overview's deltas) with the simpler name/password design from the
  architecture session; keeps that brief's headless-bearer and 404-posture requirements.

- 2026-11-16 — IMPLEMENTED (branch zcode/distributed-hub-part1, this session). Evidence
  against the Verification Criteria:
  1. **Loopback regression**: the E2E simulation and WebUiContractTests pass unchanged (full
     suite 203 passed / 4 skipped / 0 failed, live hub stopped for the run per the inotify
     lesson and restarted after). Loopback tests assert the hook/UI/API work with no
     credentials.
  2. **Non-loopback**: anonymous → 401 on `/overview`, `/plans`, `/repositories`, `/events`,
     `/`, `/index.html`, an unknown path, and the hook. Valid token → 200. Cookie grant:
     `HttpOnly; SameSite=Lax`, no token in the body, authenticates `/events?sinceSeq=0`
     (the SSE catch-up route).
  3. **Wrong password** → 401 + `login_failed` audit row with route+source; 5 failures in
     10 min → `429 rate_limited` (even for correct credentials), different source unaffected;
     revoked token → 401 on the next call + `denied` audit row. Logout revokes the presented
     credential.
  4. **Headless MCP**: JSON-RPC over streamable HTTP from a spoofed LAN remote with a bearer
     token completes initialize → notifications/initialized → `get_overview` →
     `get_events(sinceSeq=0)` (AuthMcpTests.Headless_Mcp_Round_Trip_With_Bearer_Token is the
     captured transcript; anonymous initialize on the same route → 401).
  5. **External posture** (hub side): edge-header requests → `/auth/login` and `/mcp` only,
     everything else 404 even with valid credentials; wrong edge secret → normal 401 LAN
     perimeter; `/mcp` through the edge requires the token. The vhost stand-up is gated
     (see 6) — criterion 5's live-over-the-edge clause is not yet claimable.
  6. **Linda V1 probe: PENDING** — external action. Recorded finding: the VPS Apache
     (`hq.benow.ca`) cannot reach builds' LAN address; the nastv-external NAS edge
     (LAN-adjacent, existing DNS-01 TLS door) is the viable host, PLANNED in nastv
     `AGENTS.infrastructure.md`. Probe + Andy's approval gate the edge stand-up; criterion 6
     stays open until then.
  - Deviations/notes: (a) the SQLite migration loader now filters out the `Migrations.Pg` set
    — before part 2 the two script sets avoided colliding only because both 0001 scripts
    shared a filename, and the new Pg `0002_Auth.sql` executed against SQLite; journal keys
    stay full resource names (that is what deployed journals hold). (b) Role enforcement is
    one `AuthPolicy.IsAllowed` helper consulted by the middleware per route group rather than
    per-endpoint checks — endpoints never re-check roles. (c) The login rate limit is
    in-process (single hub process; restart clears the backoff, audit rows persist). (d) MCP
    actor attribution is wired in `update_plan_status` (the only tool that records an actor);
    exchange actor keys are unchanged until part 3. (e) Auth test fixtures run with
    `StartWatchers = false` — three extra host-per-class fixtures pushed the full parallel
    suite over the 128-instance inotify budget; recorded in the Tests AGENTS.md, durable fix
    still open. (f) `AGENTHQ_ADMIN_USER/PASSWORD` and `AGENTHQ_EDGE_TOKEN` reach the host
    through `AgentHqOptions` (Program reads env once) — tests pass them via options, never
    process env.

- 2026-11-21 — DEPLOYED AND EXPOSED (main cbfa281, image agent-hq:cbfa281 lineage via CI).
  The exposure decision Andy approved this session: the dashboard goes LAN-only, permanently
  (the recorded posture — UI never goes through the external point).
  - Auth commit 8432e90 + compose AGENTHQ_BIND/AGENTHQ_URL (c957a17) shipped through CI; the
    runner container on builds was recreated (its dead ACCESS_TOKEN PAT removed from
    runner.env; registration now via RUNNER_TOKEN) — that recreation is why the first two
    CI runs deployed with loopback still published.
  - Verified against the live hub at http://192.168.0.178:5317: anonymous `/` and
    `/overview` → 401; `POST /auth/login` (token grant) → admin bearer; wrong password → 401;
    `POST /plans` with the bearer → plan created; the dashboard loaded in a real browser via
    the cookie grant and received the new plan over SSE (seq advanced, activity badge, row
    appeared) — criterion 2 end-to-end on the deployed hub, not just the test host.
  - Bootstrap: `AGENTHQ_ADMIN_USER=andy` / password generated per-start env (in
    builds `runner.env` + `~/apps/agent-hq/.env`), `AGENTHQ_EDGE_TOKEN` set for the later
    external point; `AGENTHQ_BIND=192.168.0.178` (the LAN address, never 0.0.0.0).
  - Found while verifying: the web UI's submit-plan and register-repo handlers were never
    wired (defined, unused) — dialogs silently did nothing. Fixed cbfa281 and pinned by
    `AppJsWiresEverySubmitHandler`.
  - Outstanding: criterion 4 headless-MCP transcript from the deployed hub (test-host one
    exists), criterion 5/6 external point + Linda V1 probe (edge token now provisioned).

- 2026-11-22 — DESIGN AMENDMENT (Andy's call, NASTV integration day): the setup-code
  wizard supersedes the env-var bootstrap for interactive installs — fresh start with no
  identities → one-time setup code in the log → wizard sets the admin identity in the
  browser. Motivating evidence: the 2026-11-21 deploy parked a generated cleartext admin
  password in builds env files (and it crossed the LAN over plain HTTP once). The env
  bootstrap stays for headless/CI hosts only. Implementation belongs with part 8's
  onboarding work (wizard page + `POST /setup/complete` + one-time code generation).

- 2026-12-13 — /plan:verify (fresh session `sess_f5bbe0fe…`, Linda driving). The row had
  sat `implemented` since 2026-11-21 while auth was already live; this pass re-verifies
  against the code, the suite and the deployed hub. Entry friction re-confirmed the
  dead-letter finding (typed `/plan:verify` from the laptop reaches the agent, not the
  hook feed); `implemented → verifying` is recorded through
  `POST /hooks/zcode/prompts` on the local spoke.

  | Criterion | Evidence | Verdict |
  |---|---|---|
  | 1 | Full suite via `scripts/test.sh` on the working tree: **272 passed / 0 failed / 4 live-skipped**; `E2eSimulationTests` and `WebUiContractTests` unchanged and green (loopback hook/UI/API need no credentials). | **PASS** |
  | 2 | Live on `https://192.168.0.178:5317`: anonymous `/overview` → 401, `/plans` → 401, `/app.js` → 401; `GET /` with `Accept: text/html` → 302 `/login`; `POST /auth/login` (token grant) → bearer; `GET /overview` with the bearer → 200; cookie grant → `agent_hq_token; path=/; samesite=lax; httponly`; `/events?sinceSeq=0` and live `/events` authenticate with the cookie (`text/event-stream`, `retry: 5000`, event frames). | **PASS** |
  | 3 | Tests green: wrong password 401 + audit, unknown identity 401, rate limit "kicks in and says so", revoked token 401 on next call, logout revokes. Live: wrong password → 401 and an `auth_audit` row `login_failed … bad credentials`; `POST /auth/logout` on both grants → 200, then 401 with `denied … unknown or revoked token` / `no valid token` rows alongside `token_revoked`. Rate-limit backoff itself was **not** driven live (5 failures/10 min is per-source on the shared hub); the named test pins it. | **PASS** |
  | 4 | `AuthMcpTests` green, and the **deployed-hub** transcript the 2026-11-21 entry left outstanding is now captured: bearer → `initialize` 200 (`serverInfo agent-hq 1.0.0`), `tools/list` → 12 tools, `tools/call get_overview` → 200 with repositories/plans payload. | **PASS** |
  | 5 | Hub side pinned by `AuthExternalTests` (in the 22-test run): edge header → `/auth/login` and `/mcp` only, every other path 404 even with credentials, wrong edge secret = ordinary LAN perimeter. The live-over-the-edge clause is **not claimable**: the V1 vhost is not stood up (gated on criterion 6 and Andy's approval). | **PASS (hub side) / PENDING (live edge)** |
  | 6 | No probe recorded. Needs Linda (where V1 runs, transport, captured request/response). Raised to her this session; she is the actor who can answer it. | **PENDING-Linda** |

  **Mutation check** (adversarial pass): forcing the loopback-trust branch
  (`IPAddress.IsLoopback(remote)` → `true` in `AuthMiddleware`) turns **15/22** auth tests
  red, including `AuthPgTests`; restore is byte-identical (`git status` clean for the file)
  → 22/22 green. The perimeter tests bite.

  Tree: HEAD `5834e86` + the pre-existing docs-only triage edits to four plan files (not
  this plan's, not staged) + the untracked `actionlint` binary.

  **Verdict: 4 PASS, 1 PASS-hub-side/PENDING-live-edge, 1 PENDING-Linda.** Nothing here is
  implementation-fixable, so no `/plan fail`. The plan stays in `verifying`: `verified`
  waits on the V1 probe (criterion 6) and the live edge clause (criterion 5), both
  external. The 2026-11-22 setup-code wizard amendment remains part 8 work, not a gap
  here.

  **Premise check on the two pending items.** Criterion 6 and the live-edge clause of
  criterion 5 both rest on "Linda V1 = Meta Muse on an external VM, MCP-only through the
  edge". The 2026-12-12 correction records Linda as a **Chrome extension on the laptop**
  (not Muse), reaching the dashboard directly and the spoke by commands. If that is still
  the topology, there may be no external MCP principal to probe, and the edge stand-up
  should be re-scoped before anyone builds it. Raised to Linda — a decision, not a gap in
  the implementation.

### 2026-12-27 — external access confirmed; verified and closed (lead)

- **Operator confirmation:** Andy reports "Muse can access" (2026-12-27). Muse is the external MCP principal this plan's criteria 5/6 waited on.
- **External door live and externally proven:** the public door is `https://home.benow.ca/hq/mcp` (edge key header + reader bearer; no-key `POST /hq/mcp` → **403** re-probed 2026-12-26/27). The captured external probe lives in `linda-agent-hq-access`'s Status Log (2026-12-21): from the VPS, reader bearer through the public door — `initialize` 200, `tools/list` 14 read-only names (no `submit_plan`), `get_overview` returned 411 plans, `update_plan_status` refused. Edge hub-side behaviour is pinned by `AuthExternalTests` (5/5) and the live edge proves the reader path.
- **Criteria:** 1–4 PASS (unchanged), **5 PASS** (live edge, externally proven), **6 PASS** (external probe recorded; Muse access confirmed by the operator). 6/6.
- **Closure:** the plan file is archived to `docs/plans/done/02-auth.md`; the hub row moves `verifying → verified → done`. The Muse token-delivery item is tracked in `agent-hq/sessionsnow-plan-link-live`'s sibling `linda-agent-hq-access/muse-hq-token` (now done per the operator confirmation) and the `linda-agent-hq-access` plan is archived separately.
