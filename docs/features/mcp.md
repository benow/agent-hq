# MCP tools

Agent HQ exposes itself as a **Model Context Protocol** server at `POST /mcp` (streamable HTTP).
This is the façade a project-manager agent talks to: MCP gives it tool discovery, typed schemas
and descriptions, so no endpoint knowledge has to live in its prompts and drift.

The REST API remains available for humans, scripts and debugging; the MCP tools are thin
wrappers over the same service handlers, so the two cannot disagree about behaviour.

## The contract in one paragraph

The project-manager agent **manages the work and never does it**. It scopes and submits plans,
keeps them moving, surfaces what is blocked, and verifies finished work from recorded evidence.
It never touches code, and it never verifies something it implemented — a rule that holds by
construction because it never implements anything.

This paragraph is delivered twice: as the server's `instructions` during MCP initialisation, and
in full in the `get_guide` tool.

## Connecting

Add Agent HQ to your MCP client's server list. Any MCP client that supports streamable HTTP
works.

**Loopback** (laptop shape, request actually arrives as loopback) may omit credentials:

```json
{
  "mcp": {
    "servers": {
      "agent-hq": {
        "type": "http",
        "url": "http://127.0.0.1:5317/mcp"
      }
    }
  }
}
```

**Off loopback** — a widened bind, a LAN address, or a Docker-published host port — MCP needs
the `reader`, `agent`, or `admin` role. A `reader` bearer sees only the read catalog on
`tools/list`; writes such as `submit_plan` and `update_plan_status` are omitted and refused.
Send the header `Authorization: Bearer <token>`:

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

Obtain `<token>` from `POST /auth/login`. Anonymous MCP off loopback is `401`. See
[Authentication](api.md#authentication) and
[Security and limits](../operations.md#security-and-limits).

## The tools

| Tool | Purpose |
|---|---|
| `get_overview` | One-call operational picture: repositories and plans across the hub and its spokes (with `title`/`summary`/`userImpact`/`origin`/`waitingOn`/relationships/done facts/`factsBackfilled` and `evidenceGaps`/`hasEvidenceGap`), blocked plans with `blockedReason`/`waitingOn` and a `waitingOn` count summary (`andy`/`agent`/`external`), the verification queue, last event sequence, and `build` |
| `pause_build` / `resume_build` / `cancel_build` | Authenticated pause, resume, or cancel of a job, plan, or fleet. Required: `requestId`, `scope`, `actor`, `reason`, `expectedEpoch`. HQ records a receipt (`routed=true`, `applied=false`) and **never grants a slot**. A queued response is not completion; re-read coordinator/HQ state. Readers are refused. |
| `get_fleet_health` | Read-only latest fleet-health report: runner online/offline, deploy queue age/stuck runs, scheduler ticket vs UAT lease, overall `healthy`/`degraded`/`stale`/`unknown`, problems, and report age. No report or a stale/corrupt report never reads healthy; reader-allowed (contract in [Fleet health](fleet-health.md)) |
| `get_build_status` | Live build-system picture: named lease resource ids including both UAT slots (empty holders allowed), each slot's up/down and `buildSha`, waiters from live `lease-wait` starts, current step or `idle`, recent step durations vs norm, open build-system problems, and `diagnosis` (stale/unknown, paused, quarantined, already pushed / deployment outstanding, pending delivery, leftover testdb owners, retained demo age, heartbeat X/Y and ETA or unknown). **Reads are side-effect-free**: status/polling never evaluates slow steps, appends events, opens problems or bumps `seen` — evaluation runs on ingest (`POST /build/events`, `POST /build/snapshot`) only. A repeated evaluation of an open problem emits one `build.problem` event (newly opened/re-opened or title change) while `seen` still increments. Pairing uses `operationId` when present; otherwise FIFO on step+session+resource. Legacy events stay `incomplete`. A wait younger than 5400 s stays listed even with no holder. Unmatched starts older than 5400 s drop. A holder closes a leftover `lease-acquire` for that session and resource without requiring `pidAlive`; the latest snapshot closes a leftover `lease-release` when it shows that session no longer holds the resource (empty or held by another). `lease-refresh` is an ordinary step id; `lease-release` is ordinary except for the snapshot close above. `currentStep` is the newest live open start. Each `recentSteps` row includes `resource` (empty string when the event has none) and start/end when known. `get_events` `build.step` includes start as well as end/fail. In-progress slow rows resolve when that open start is gone. `build.problem` event rows are retained 48 h and at most 50 per fingerprint. |
| `list_build_problems` | Open build-system problems (`build/<step>/slow`, `/failed`, `build/<resource>/stale-holder`, `build/nastv-it/stack-down`, `build/nastv-it-2/stack-down`, `build/compose-down/reuse-skipped`). Pass `""` when unused |
| `get_dashboard` | Activity dashboard snapshot — the same one `GET /dashboard` serves: `inProgress`, `queued` (ranked ready queue, priority desc then created_at asc, with direct dependencies/unmet), `verificationQueue`, `recentlyFinished` (finishedAt inside the rolling `finishedMinutes` window, default **30 minutes**; pass `-9223372036854775808` or omit for the default; clamped 1..10080), `attention` (blocked, stalled in-progress, verification queue, plus advisory write-scope `clashes` pairs); claim fields on cards (`claimedBy`/`claimedAt`/`claimWorktree`/`claimBranch`/`claimLive`/`writeScope`/`clashes`), `counts`, `activeSessions` (source `registry` or `build`), `finishedMinutes`, `windowDays` and `finishedInWindow`. `windowDays` is accepted as a deprecated legacy input (default 7, valid 1..365) only for the finished-in-N-days compatibility count `finishedInWindow`; `recentlyFinished`/`counts.recentlyFinished` are always the `finishedMinutes` window. `inProgress` excludes blocked rows; a session with a `build.step` in the last 15 minutes counts as live even without a registry row (Cursor/DSH/external agents). Read this to see what is in flight, what is next, and what needs attention in one call |
| `get_events` | Catch-up poll: events after a sequence number. Required `sinceSeq` and `types`; `types=""` means every type. Returns `lastSeq` for the next call |
| `submit_plan` | Submit a plan (repository, name, markdown, optional `description` — terse one-line summary ≤ 240 chars; omitted/`""` derives it deterministically from the plan's Summary/Decision/Goal, and an over-long value is refused; optional `writeScope` — repo-relative path prefixes/array or comma-separated string, entries must be relative with no `..`, invalid entries refused). **Authors write the metadata complete at the start**: Title as the first H1 (`# <title>`), then `Summary:`, `User impact:`, `Origin:` and relationship lines (`Depends on:` / `Supersedes:` / `Superseded by:` — or a `## Dependencies` bullet list); the hub parses them deterministically at creation (unresolved slugs return warnings). Hub-local writes the file; a spoke-owned repository is queued to its spoke (`routed=true`, `workerId`, `commandId`). A routed submit also preflights the document's metadata/relationship warnings against fleet-known plans — hub rows, spoke projections, and queued OR successfully finished-but-not-yet-projected routed submit targets for the same worker/repository (failed commands excluded; unknown slugs still warn) — and returns `warnings` (the spoke re-applies and records them on `plan.created`). Returns the slug, description, status and soft-validation warnings |
| `list_plans` | Plans from the hub and spokes, filtered by repository (id, root path, or spoke repo name), status, `ready`, `blocked`; `includeClaimed` keeps ready-queue rows held by a live claim (default they drop out — a claim means somebody is on it). Rows include `title` (H1 fallback name), `summary`, `userImpact`, `origin`, `waitingOn`, done facts (`landedSha`/`deployedSha`/`deployRunId`/`verifiedBy`/`verifiedAt`/`doneAt`, `factsBackfilled`), `evidenceGaps`/`hasEvidenceGap`, relationships (`dependsOn`/`unblocks`/`supersedes`/`supersededBy` as `{id, slug, status}`), the terse `description`, claim fields, `writeScope`, and advisory `clashes`. Flag filters accept JSON booleans (`true`/`false`) or the strings `"true"`/`"false"`/`""`; omitted/`null` means off; invalid values return an error object |
| `read_plan` | One plan (hub-local or spoke-projected): metadata including `title`, `summary`, `userImpact`, `origin`, `waitingOn`, done-state facts (`…`/`factsBackfilled`), `evidenceGaps`/`hasEvidenceGap`, relationships, `description`, claim fields, `writeScope` and `clashes`, progress, content, transition history (with `actorHarness`), dependencies, and linked completion write-ups (`writeups`: id, title, body, howToView, videoUrl) |
| `update_plan_status` | Manual/fallback transition (the same lifecycle rules as `/plan` commands); spoke-projected plans route the owning spoke. The actor harness is resolved server-side (cookie → `human`, bearer → identity harness else username, loopback session → provider, loopback no session → `local`); a client-supplied `harness` argument is ignored (accepted for backward compatibility). Entering `done` requires non-empty `userImpact` and `origin` (plan header or `set_plan_metadata`; engineering-only uses `userImpact` `"No user impact — engineering only"`). Outcome facts `verifiedBy`/`verifiedAt` (verified transition) or `doneAt`/`landedSha`/`deployedSha`/`deployRunId` (done transition) are recorded natively on that transition — omitted = not inferred; `doneAt` defaults to now when the plan enters `done`. Facts recorded by `record_plan_outcome` on an already-done plan are flagged as a backfill |
| `set_plan_blocked` | Set/clear the blocked flag with `blockedReason` (required to block; the older `reason` argument is accepted as an alias, `blockedReason` wins when both are non-empty; stored as `blockedReason`) and `waitingOn` (`andy|agent|external`; invalid is a clear error on **both** block and unblock). The actor harness is resolved server-side; a client-supplied `harness` is ignored. Unblocking clears `blockedReason` and `waitingOn`. Spoke-projected plans route to the owning spoke |
| `set_plan_metadata` | Update author metadata: `title`, `summary` (≤240), `userImpact` (≤400), `origin` (≤240), `waitingOn`, and structured relationships `dependsOn`/`supersedes`/`supersededBy` (slug/id lists, JSON array or comma string). Omitted leaves a field; `""`/`[]` clears. Over-long/invalid values refused; unresolved relationship slugs returned as warnings, never stored silently. Records history (`metadata`) + `plan.metadata_changed`, and `plan.superseded` housekeeping. Spoke-projected plans route to the owning spoke |
| `record_plan_outcome` | Record done-state facts (`verifiedBy`/`verifiedAt`, `doneAt`, `landedSha`, `deployedSha`, `deployRunId`), optionally with a `status` applied through the same state machine. Facts-only requires a verified/done plan; done facts apply only to done; never inferred (`doneAt` defaults to now on entering done / when a done plan has none). Facts recorded on an already-done plan are marked `backfill: true` on the `plan.outcome_recorded` event, the digest `transition.backfill`, and the plan's `factsBackfilled`. The actor harness is resolved server-side (a client `harness` is ignored); spoke-projected plans route to the owning spoke |
| `get_daily_digest` | Read-only report feed for `[since, until)` (ISO-8601 or numeric string epoch milliseconds — both arguments are string parameters, so pass the epoch number as a string; `since < until`; max 31 days): plans that changed status in the window with `title`, `slug`, `status`, `summary`, `userImpact`, `origin`, `blockedReason`, `waitingOn`, `dependsOn`/`unblocks`/`supersedes`/`supersededBy`, done-state facts inline (no full markdown), plus `factsBackfilled`, `evidenceGaps`/`hasEvidenceGap`, and `transition` (`fromStatus`→`toStatus`, `at`, `actor`, `actorHarness`, `note`, `backfill`), plus `housekeeping` marking. Each item also carries its linked completion write-ups inline as `writeups`: `[{id, title, howToView, videoUrl, summaryUrl, publishedAt, publishedDate}]` (empty array when none; for **published** write-ups `videoUrl`/`summaryUrl` are absolute URLs built from the configured public origin — `FeatureWriteupOptions.PublicOrigin`, default `https://192.168.0.178:5317` — so a report can cite the recorded evidence without a `read_plan` per plan; an unpublished step-by-step write-up has both URLs `null` and carries only id/title/howToView; write-up views on `/api/feature-writeups` keep their relative `videoUrl`). Ordered by time then slug. The result also carries a top-level flattened `evidenceGaps` list — `[{planId, slug, kind, reason, detail, recordedAt, recordedBy, actorHarness}]`, deduped and ordered by slug then kind — so a report can query evidence gaps without iterating items. Reader-role allowlisted. Returns `{since, until, items, evidenceGaps}` |
| `restore_plan` | Audited repair for an accidentally abandoned row: only a row currently in `abandoned`, and only to one of `refining`, `in_review`, `implementing`, `implemented`, `verifying`, `fixing`, `verified`, `deferred` — **never `done`** (close a verified plan through the normal done/close path) and never `submitted`. Requires an actor (`by`, else authenticated identity/`openclaw`) and a non-empty reason (`note`); records a `plan.status_changed` history/event row with command `restore_plan` (actor, harness, reason), not a `/plan` transition edge. `verified` is for work whose code already landed and whose proof already passed. Spoke-projected plans route to the owning spoke |
| `close_archived_plan` | Close a plan whose file is already in `docs/plans/done/` or `docs/plans/archive/`: re-point the registration and mark `done`. For rows that are inactive before done (`submitted`, `refining`, `in_review`, `deferred`) or already `done` (re-point). Refuses a live file, abandoned rows, and active work — `implementing`, `implemented`, `verifying`, `fixing`, **and `verified`**. A `verified` plan closes through the normal lifecycle instead: `update_plan_status` with status `done` (or `record_plan_outcome` with status `done`) after the file is archived. Optional outcome facts recorded on the `done` transition (same semantics as `update_plan_status`): `landedSha` (merged), `deployedSha`/`deployRunId` (live), `verifiedBy`/`verifiedAt`, `doneAt` — omitted = not inferred; `doneAt` defaults to now on entering done. Entering done requires non-empty `userImpact`/`origin` in the archived file's header (or via `set_plan_metadata`); the actor harness is resolved server-side (a client `harness` is ignored). `update_plan_status` cannot jump `submitted → done`. Spoke-projected plans route to the owning spoke |
| `retire_duplicate_holder` | Delete a watcher-created duplicate row (`{slug}-N`), keeping the file. An archive-path holder unblocks `close_archived_plan`. A live-path holder is retired only when the canonical row still owns that same path; the canonical status is left unchanged. Refuses a genuine plan. Spoke-projected plans route to the owning spoke |
| `update_plan` | Set priority, or manually link the implementing session (the fallback for missed hooks); spoke-projected plans route to the owning spoke. Records `plan.metadata_changed` (the spoke's projection refresh is event-driven, so a priority write is visible on the next snapshot without waiting for another plan event) |
| `triage_plan` | **Bulk-triage reconciliation (one plan):** walk a row to a target lifecycle state through the legal edges in ONE call, optionally applying `priority`, `blocked`/`blockedReason`/`waitingOn`, and `summary`/`userImpact`/`origin` metadata in the same operation. Built because status reconciliation one hop per call cost 3–5 round trips per plan, each waiting for the spoke's next command claim. Every hop is still a real transition (history command `triage`, `plan.bulk_status_changed` event); the whole path is computed before the first write, an unreachable target refuses with nothing changed, and only legal edges are used (never `submitted`; an abandoned row needs `restore_plan`). A `done` target on an inactive-before-done row takes the `close_archived_plan` path (the file must already be under `docs/plans/done/` or `archive/`); entering done needs `userImpact` and `origin` exactly as in `update_plan_status`). A `note` (reason) is required; `sessionId`/`by` identify the actor; `awaitResult=true` surfaces the spoke's refusal. Spoke-projected plans validate the path here and route as ONE command. A row already at the target accepts the meta/priority/blocked writes without a status transition |
| `bulk_triage_plans` | **Bulk-triage reconciliation (many plans) in one MCP call:** `plansJson` is a JSON array of `{planId, targetStatus, note?, priority?, blocked?, blockedReason?, waitingOn?, summary?, userImpact?, origin?, sessionId?, by?}`; each row behaves like `triage_plan`. Hub-local rows walk their chain immediately; spoke-projected rows are validated here and enqueued ONE triage command each (enqueue-only, no per-plan wait) — the spoke applies each chain on its next claim. Per-row failures are reported in `results[]` without aborting the rest; `ok` is true only when every row was accepted. Returns `total`, `accepted`, `failed`, `results`. Triage hops emit `plan.bulk_status_changed` (housekeeping), so a daily report separates reconciliation from real day-to-day transitions |
| `claim_plan` | Claim a plan for implementing: first writer wins. Refused while another session holds a live claim (the error names holder, claim time and release path); same-session re-claim refreshes; a claim older than the 30-minute TTL (`AGENTHQ_CLAIM_TTL_MINUTES`) can be taken over. `worktree`/`branch` default to the plan file's Worktree/Branch header; `sessionId=""` uses your identity, `note=""` for none. Spoke-projected plans are checked against the projection first: a live foreign claim is refused immediately (`ok=false`, naming holder, claim time and release path); otherwise (same holder, stale claim, unclaimed) the claim routes to the owning spoke. The spoke still enforces first-writer-wins on its row, so a stale-projection race resolves there (noted on the failed worker command). Claims also clear automatically on `done`/`abandoned`/archive |
| `release_plan` | Release a plan claim: the holder always may; anyone may release a stale claim (older than TTL) with a note; a live foreign claim is refused naming the holder. Spoke-projected plans refuse a live foreign claim immediately (`ok=false`, same holder/claim-time/release-path error); the holder's release and a stale release route to the owning spoke, which remains the first-writer-wins authority (an unavoidable stale-projection race still resolves on the spoke) |
| `set_plan_write_scope` | Declare or replace a plan's write scope (JSON array string or comma/newline-separated; `""` clears). Entries must be repository-relative with no `..`; a live claim reserves scope edits to its claimant. Overlaps are advisory only. Spoke-projected plans are refused immediately (`ok=false`, naming holder, claim time and release path) when the projection shows a live foreign claim; otherwise they route to the owning spoke |
| `list_lessons` | Parsed `docs/plans/lessons.md` entries for a repository (hub-local or spoke-projected) — consult when drafting verification criteria |
| `list_repositories` | Registered repositories, hub-local and spoke-owned claims in one list (`worker` names the owning spoke) |
| `list_sessions` | Worker sessions, with `updatedSince` for cheap catch-up |
| `get_session_digest` | Deterministic markdown digest of one session |
| `get_session_messages` | Filtered message delta for one session |
| `get_guide` | The full playbook as text |
| `feature_writeup_record` | Record a short user-perspective write-up. Does not publish. Pass `""` for unused `createdBy`; optional `planId` links the write-up to its completion-evidence plan (an unknown planId is refused) and optional `howToView` is the operator's how-to-view line (≤ 400 chars). Omitted/`null` means not supplied |
| `feature_writeup_publish` | Publish a recorded write-up (video required). Notifies and returns the generated `/summary` link |
| `feature_writeup_list_unseen` | Unseen published write-ups for an HQ username. Pass `""` for the signed-in account. Listing does not mark seen. Items include `planId` and `howToView` |
| `feature_writeup_link` | Admin: link an existing write-up to its completion-evidence plan and/or set its how-to-view line (`id`, `planId`, `howToView`; pass `""` for unused). Non-empty `planId` must match a known hub or spoke plan; `""` leaves an existing link untouched (never clears it). `howToView` ≤ 400 chars; `""` clears the line. Idempotent, logs the change, returns the updated row |

`list_plans` and `list_lessons` are on the tool list; prefer `get_overview` plus `read_plan` when
you need a reliable picture.

### Exchange tools

Exchange is the addressed conversation store. These 13 tools wrap the same service as REST
`/exchange/…`. Details: [Exchange](exchange.md).

| Tool | Purpose |
|---|---|
| `exchange_post` | Post a question, message, file, or status to a recipient |
| `exchange_get` | Fetch one item in full, body included |
| `exchange_list_inbox` | A consumer's inbox |
| `exchange_list_open` | Operator view of open questions |
| `exchange_claim` | Claim a role-addressed question so only that session answers it |
| `exchange_reply` | Answer a question (or reply again in its thread) |
| `exchange_ack` | Acknowledge an item or an answered thread |
| `exchange_kill` | Kill a live thread (operator only) |
| `exchange_watch` | Catch-up poll of Exchange events after a sequence number |
| `exchange_presence` | Heartbeat for a push/pull consumer |
| `exchange_cursor` | Advance or clear a consumer's stored Exchange cursor |
| `exchange_upload` | How to upload blob bytes on the HTTP route |
| `exchange_download` | Blob download URL, content type, and hash |

Every tool's description carries its own contract, so a client that shows only the tool surface
still has a usable interface.

### Fleet-wide reads (the lens)

The read tools go through `FleetService`, which merges hub-local rows with the spokes'
replicated projections (`worker_repos`, `worker_plans`, `worker_history`, `worker_lessons`).
A repository or plan that lives on a paired spoke is therefore visible in `list_repositories`,
`list_plans`, `read_plan`, `list_lessons` and `get_overview` without being copied into the
hub's own tables. Spoke-owned plans carry `worker`; `submit_plan`, `update_plan_status`,
`restore_plan`, `close_archived_plan`, `retire_duplicate_holder` and `update_plan` for a spoke-owned repository/plan are queued to the
owning spoke over the command contract; `claim_plan`, `release_plan` and `set_plan_write_scope` for a
spoke-projected plan are refused immediately at the hub when the projection shows a live foreign claim
(holder, claim time and release path in the error), and otherwise queue to the owning spoke — the spoke's
row stays the first-writer-wins authority, so an unavoidable stale-projection race still resolves there.
Structured relationships (`dependsOn`, `unblocks`, `supersedes`, `supersededBy`) **are**
replicated for spoke projections in the snapshot's JSON relation lists, so `read_plan` and
`GET /plans/{id}` return the projected `dependsOn` (and its `dependencies` compatibility
alias) consistently with hub-local plans. The projection's `ready` filter still applies
status + blocked only — dependency readiness is enforced on hub-local rows.

### Arguments are all required

The tools take required parameters with empty-string sentinels rather than optional ones —
pass `""` to mean "no filter" / "not supplied", and `-9223372036854775808` (`long.MinValue`)
for numeric sentinels. Boolean filters (`ready`, `blocked`) are passed as `"true"`, `"false"`
or `""`. The C# MCP SDK's argument binding fails on missing optional arguments, so this is a
deliberate constraint of the implementation, not an API preference. It is documented in each
tool's description. A missing required caller key returns the tool result text
`missing required argument '<name>'` with `IsError` true, not the generic invoke-error.

**Optional arguments use `JsonElement?` (the boolean-filter exception, extended).**
Backward-compatible optional inputs are declared `JsonElement? ... = null` and parsed in the
tool body, because a missing non-sentinel optional parameter fails in the SDK marshaller before
the handler runs: `list_plans` `ready`/`blocked`/`includeClaimed` (JSON booleans or `"true"`/`"false"`/`""`),
`get_dashboard` `windowDays`/`finishedMinutes` (integer number or numeric string; omitted/`null`/`""`
means the default; `long.MinValue` is also the documented default sentinel), `submit_plan`
`description` (string; omitted/`null`/`""` derives the fallback) and `writeScope` (string or JSON
array; omitted/`null`/`""` means no scope), and `feature_writeup_record`
`planId`/`howToView` (string; omitted/`null`/`""` means not supplied). Invalid types/values return
the tool's error object without throwing. New report-metadata optional arguments use the same
`JsonElement?` pattern: the deprecated, ignored optional `harness` on
`update_plan_status`/`set_plan_blocked`/`record_plan_outcome`/`close_archived_plan`/
`restore_plan`/`claim_plan`/`release_plan`/`set_plan_write_scope` (accepted for backward
compatibility; the harness is resolved from the authenticated caller and the supplied value
never reaches history, events or routed payloads);
`set_plan_metadata`'s per-field optional strings (omitted = leave unchanged,
`""` = clear) and relationship lists (JSON array or comma-separated). `claim_plan`/`release_plan`/`set_plan_write_scope` take
their strings required with `""` sentinels (`sessionId=""` uses your identity for claim; for
release, `""` is the outsider releasing a stale claim). `feature_writeup_link` takes all three
strings required with `""` sentinels: `planId=""` keeps the existing link; `howToView=""` clears
the line. All other arguments stay required with empty-string / `long.MinValue` sentinels.

## The orientation rhythm

A project-manager agent that re-reads everything each turn burns its context on state. The tools
are designed around the opposite discipline:

1. **Orient once, at the start of a conversation** — `get_overview`. It answers "what is the
   state of everything" in one call.
2. **Stay current with a cursor, each turn** — `get_events(sinceSeq, types)` returns only what happened
   since. Pass `types=""` for every type. Never re-list to find out what changed.
3. **Use `updatedSince` on list calls** when you need a list rather than a picture.

The rule behind it: **never remember what you can re-derive in one cheap call.** A fresh context
re-orients rather than recalling what it believed last time.

## A worked conversation

```
agent: get_overview()
  → repositories: [workspace]
    plans: { submitted: 2, refining: 1, in_review: 1, implementing: 1, implemented: 2 }
    blocked: [ { slug: billing-schema, reason: "waiting on API credentials" } ]
    verificationQueue: [ { slug: demo-verification-queue, implementedBy: ses_01… } ]
    lastEventSeq: 1042

agent: get_events(sinceSeq: 1042, types: "")
  → 3 events: plan.updated (progress 2/3 on report-draft), plan.status_changed
    (implementing → implemented on export-csv, actor ses_02…), session.created
    lastSeq: 1045
```

Two things are now known without reading anything else: one plan needs attention (blocked, with
its reason), and the verification queue grew by one.

```
agent: list_lessons(repositoryId: "workspace")
agent: read_plan(planId: "…export-csv")
  → verification criteria, Status Log evidence, history with commit heads

agent: update_plan_status(planId: "…export-csv", status: "verifying", sessionId: "", by: "", note: "")
  → ok, status: verifying

agent: get_session_digest(sessionId: "ses_02…")
  → deterministic digest of the implementing session — what it ran, which files it touched

… the agent checks each criterion against the evidence, then:

agent: update_plan_status(planId: "…export-csv", status: "verified", …)
  → ok, status: verified
```

If a criterion cannot be checked from evidence — "the export works against the real warehouse" —
the agent leaves the plan in `implementing`/`implemented` and lets a worker session verify it,
rather than passing a claim it could not test.

## What the project manager may do

All of these are recorded with actor `openclaw`:

- submit plans, drafted against `list_lessons`;
- send a plan back to refining after a needs-author review;
- set priority and dependencies (herding);
- judge verification for criteria checkable from evidence and session digests;
- close `verified → done`;
- close a plan whose file is already archived (`close_archived_plan`);
- surface blocked plans with their recorded reasons.

What it never does: touch code, or verify a plan it implemented.

## Scheduling the loop

Agent HQ is passive — it has no scheduler. A typical loop rides the project manager's own
scheduling (a heartbeat, a cron-like wake, a morning routine):

1. `get_overview`
2. Judge the verification queue where criteria permit
3. Check blocked plans and their reasons
4. Report a short state-of-work summary to the human

Each wake starts a fresh context, so orientation is recomputed, never remembered.

## Delivering the guidance

The instructions arrive in four layers, so no single prompt has to carry everything:

1. **Server instructions** at MCP initialisation — mission and workflow, a paragraph.
2. **Per-tool descriptions** — the contract and etiquette for that tool.
3. **`get_guide`** — the full playbook: plan convention, lifecycle semantics and who moves
   what, digest usage, catch-up rhythm, separation of duties, lesson consultation.
4. **Self-describing event payloads** — what changed, naming the plan and the transition.

The workspace side needs only three small artifacts: the server entry above, a short section in
the workspace `AGENTS.md` saying the tools are self-describing and to orient with
`get_overview`, and the schedule entry that runs the loop.

## See also

- [API reference](api.md) — the REST equivalents of every tool
- [Exchange](exchange.md) — inbox, claim, reply, blobs
- [Sessions](sessions.md#digests-the-reading-model-for-a-project-manager) — what a digest contains
- [Plan lifecycle](plan-lifecycle.md) — the rules `update_plan_status` enforces
