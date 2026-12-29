# AgentHQ.Core — feature knowledge

Domain logic only. **No I/O**: nothing here reads files, opens a database, or runs a process. If a
change needs any of those, it belongs in Infrastructure or a provider, and Core exposes a pure
function or a rule the caller applies.

The public behaviour is documented in
[docs/features/plan-lifecycle.md](../../docs/features/plan-lifecycle.md) and
[docs/features/sessions.md](../../docs/features/sessions.md); this file records what a developer
touching the code needs to know.

## PlanStateMachine

- The transition table is one dictionary of `(from, command) → to`. It is the single authority for
  which command is legal from which status. `Validate(from, to)` derives the same answer for the
  manual path, so a command path and a `PATCH` path cannot disagree — if you add a command, both
  paths get it.
- **`CommandFor(from, to)` returns the first matching command.** Two distinct commands can produce
  the same move only if you add one; the history row for the manual path records whichever is found
  first, so avoid duplicates unless the ordering is deliberate.
- **Short-cut entry** (`verify` from `implementing` or `fixing`) is not in the map. It is a special
  case in `PlanService` that records an intermediate `→ implemented` first. If you add another
  entry shortcut, extend `IsShortCutEntry` rather than adding map entries that skip `implemented`.
- **`IsWorkCommand`** (`start`, `implement`) is what makes a command claim the plan's session of
  record. Adding a work command means deciding that question explicitly.
- `defer` and `abandon` are legal from every status including `done`; `reactivate` only from
  `deferred`. `block`/`unblock` are **not** in this machine — they are the orthogonal flag handled
  before the lookup in `PlanService`.
- **Archived close is not a state-machine edge.** `ArchivedPlanPath` decides whether a
  plans-relative path is finished (`done/` or `archive/`) and whether a status may be marked
  done (`submitted`/`refining`/`in_review`/`deferred`/`done`). `PlanService.CloseArchivedAsync`
  is the only closer; do not add `submitted → done` to the map.
- **A watcher duplicate is a numeric-suffix slug.** `DuplicatePlanHolder` names
  `{canonical}-N` rows the adoption path used to create when an archive copy appeared
  before the original registration re-pointed. Retiring one is not a lifecycle move.

## Status wire form

`PlanStatusCodes.Code()` / `FromCode()` own the wire strings, and `AllCodes` is the canonical list.
Never serialize `PlanStatus` directly and never derive a code from `ToString()`. `fixing` is a real
status in the list even though it sorts after the main line in the UI's display order.

## Parsers (regex-based, deliberately literal)

- **Plan sections** (`PlanDocument`): a section starts at a `## <Name>` heading and ends at the next
  one or EOF. Name matching for `Section()` is case-insensitive. Sub-headings (`###`) do not split
  sections — which is why a Status Log can contain `### <date>` entries under `## Status Log`.
- **Checkbox progress**: only inside `## Steps`; lines matching `^[ \t]*[-*] \[[ xX]\]`. Indented
  sub-steps count. Both `-` and `*` bullets, both `x` and `X`. A plan with no Steps section reports
  `0/0`, not a warning.
- **Soft validation** (`MissingSections`) requires only `Steps`, `Verification Criteria` and
  `Documentation`. `Goal`, `Context`, `Dependencies`, `Status Log` are convention, not validated.
- **Lessons** (`LessonsParser`): entries are `### L-<n>: <title>` headings. The body runs to the
  next `### ` heading — so a lesson cannot contain its own third-level heading. `Category:` and
  `Source:` are the first matching lines in the body. Indexing is a full replace per repository
  (`UpsertLessonsAsync` deletes then inserts), so entry ids must be stable or the first-seen times
  churn.
- **`/plan` commands** (`PlanCommand.TryParse`): `/plan <sub> <arg>` or `/plan:<sub> <arg>`,
  subcommand lowercased, first whitespace-delimited token is the file, the rest is the reason —
  and only for `sendback`, `fail`, `block`, `defer`, `abandon` (`TakesReason`). `PlanCommand.Colon`
  preserves the spelling: the hook feed ignores colon-form `done` (workflow prompt; no state
  move), every other command is identical across spellings. The templates in
  `AgentHQ.Commands.ZCode` must stay consistent with `TakesReason`; a template that asks for a
  reason the parser discards loses it silently. Note the file token never contains whitespace, so
  paths with spaces cannot be addressed by a `/plan` command — use the slug instead.

## Slugs

`PlanSlug.Derive` lowercases, maps spaces to `-`, strips everything that is not an ASCII letter,
digit or `-`, collapses runs, trims, falls back to `plan`, then suffixes `-2`, `-3`… on collision
**within a repository**. Repository ids come from `ForRootPath` (absolute path, lowercased, `/` →
`-`), so ids are stable as long as the path is.

## Digest

`DigestBuilder.Render` is the L1 session model. Rules that must hold (they are the contract
documented in [docs/features/sessions.md](../../docs/features/sessions.md#digests-the-reading-model-for-a-project-manager)):

- user text verbatim → assistant text tail-weighted (last 20%) → tool one-liners;
- reasoning, step markers, timeline, compaction and file parts never appear;
- the budget is a hard upper bound with a fixed elision order: oldest assistant text → oldest tool
  calls → head/tail truncation of oversized user messages → hard cut;
- every elision is marked, so a reader knows something was dropped.

Keep the elision markers accurate. A silent drop is the one failure mode this design exists to
avoid.

## Ledger reconciliation (PlanReconcile)

`PlanReconcile.cs` is pure: `OutstandingWorkParser` parses strict `docs/outstanding-work` front
matter, `ReconcilePaths` holds the path helpers, and `PlanReconcilePlanner.Plan` implements the
classification/canonical/priority rules and the deterministic table renderer. Rules that must
hold (documented in [docs/features/plan-lifecycle.md](../../docs/features/plan-lifecycle.md#ledger-reconciliation)):

- **`finished` is `done` or `archive` directly below `PlansDir`** (not the filename, not deeper
  directories like `todo/`); case-insensitive. Both sides are tested and mutation-checked.
- **Canonical ranking order**: resolution kind (`exact` > `moved` > `ambiguous` > `missing`),
  base slug (a slug that is not another member's `-<digits>` suffix), progress rank, earliest
  `created_at`, then slug/id. Abandoned rows are excluded from clustering and destination
  selection; rows outside `PlansDir` are never clustered (needs-review, untouched).
- **Active statuses** (`implementing`, `implemented`, `verifying`, `fixing`, `verified`) are
  never auto-closed: a row at a finished path is needs-review, and any multi-member cluster with
  an active member is wholly needs-review with no action.
- **Priorities** map `P0`=300, `P1`=200, `P2`=100, unmatched 0; a `set-priority` action is only
  emitted when the computed value differs from the row's current priority. Priority applies to
  every canonical non-abandoned row (including `done` and needs-review rows).
- **Duplicate abandons carry `SuccessorRowId`** = the canonical row; `PlanReconcileService`
  records the R3 supersession edge (`supersededBy` = canonical, `plan.superseded` bulk) after
  the abandon. Stale-no-file abandons have no identifiable successor (`SuccessorRowId` null).
- Front matter is strict: BOM ok, first trimmed line must be `---`, first key wins, inline `#`
  only after whitespace, one quote pair stripped, `closed` skipped, invalid status/priority
  warned and skipped. `slug` replaces `/` with `-` — do **not** use `PlanSlug.Normalize` there.
## Terse plan description (PlanDescription)

- `PlanDescription.ValidateExplicit` trims and refuses >240 chars (never truncates);
  `Describe`/`Derive` deterministically takes the first sentence of `## Summary`, the
  `What this changes` paragraph of `## Decision` (else the section), or `## Goal`, with a
  non-heading body fallback; markdown emphasis/code ticks are stripped; result ≤240 chars.
- Fallback is filled only while the stored description is empty (`SetDescriptionIfEmptyAsync`);
  an explicit description is never overwritten on re-index. Startup backfill and watcher/
  re-index paths share this rule. No AI summarisation.

## Completion-evidence matcher (FeatureWriteupMatcher)

- Backfill links a write-up to a plan only on unambiguous evidence: normalized exact plan
  slug/name phrase first (more than one phrase match = ambiguous), else a plan token (≥4 chars,
  not a stopword) that occurs in the text and belongs to exactly one candidate plan; two
  candidate plans = ambiguous, never guessed. Pure Core so both providers share it.

## Activity dashboard rules (PlanBoard)

- **Buckets are pure rules here**, not UI state: `GET /dashboard`, MCP `get_dashboard` and the
  browser all read one `DashboardSnapshot`.
- **Recently finished is a minutes window**: `PlanBoard.Build(..., finishedMinutes, now,
  legacyWindowDays)` uses `cutoff = now.AddMinutes(-finishedMinutes)` (default 30, clamp 1..10080).
  `windowDays` is legacy-only and only feeds `DashboardSnapshot.FinishedInWindow` (count of
  terminal plans inside the old days window); `counts.recentlyFinished`/`recentlyFinished` are
  always the minutes window. `BoardItem.Description` carries the terse plan line.
- `inProgress` = `implementing`/`verifying`/`fixing` **and not blocked**; a blocked row is parked
  in `attention.blocked` with its reason, not "current activity". `stalled` = in-progress (so
  already non-blocked) with no live linked session **and** no live claim (`PlanClaim.IsLive`
  against the same TTL as `ClaimLive`); a fresh claim is active work even for workers that
  register no session (DSH/GLM), and a stale claim falls back to stalled. Card `Stalled`,
  `attention.stalledInProgress` and `counts.stalled` share one predicate (`IsPlanStalled`).
  Blocked rows are never stalled.
- **Session liveness is by source**: registry rows live 30 min (`SessionLiveWindow`), build rows
  live 15 min (`BuildLiveWindow` / `BuildLiveMinutes`). A group of rows for one external id is
  live if ANY row is live by its source; registry metadata (title/worker) wins over the
  placeholder build row. `activeSessions.source` is `registry` when the registry row is fresh,
  else `build` (the stronger source wins). The dashboard assembler supplies build rows from
  `IBuildStore.ListSessionActivitySinceAsync`.
- A plan with no linked session at all stays `stalled` when in progress unless it holds a live
  claim.

## Models

`SessionInfo.Status(now)` derives `deleted`/`archived`/`active`/`idle` (30-minute window) and is
used by both the provider and `SessionStore.DeriveStatus`. If one changes, change both — or better,
have the store call the model.

## Report metadata parser (PlanDocument / PlanMetadata)

- `PlanDocument.Title` is the first H1 (`# `) outside a fenced code block, trimmed to
  `PlanMetadataLimits.TitleMax` (200); no H1 → caller falls back to the plan name.
- `PlanDocument.Metadata` reads the header block **before the first `## ` section**:
  `Summary:` (≤240), `User impact:` (≤400), `Origin:` (≤240), `Depends on:`, `Supersedes:`,
  `Superseded by:`, `Waiting on:` lines; when no `Depends on:` header line exists, a
  `## Dependencies` bullet list declares the dependency set (first token per bullet, or a
  comma list). A `Declares*` flag distinguishes "document did not declare" (leave stored value)
  from "declared and cleared". Explicit metadata writes use `PlanMetadataValidation` (length
  refusal, never truncation); `waitingOn` is `andy|agent|external`.

## Report evidence rules (report-evidence)

- **`PlanDoneGate.Validate(userImpact, origin)`** is the pure done-gate rule: both non-empty,
  else a refusal naming the missing field(s); engineering-only is the explicit userImpact
  `No user impact — engineering only` (`PlanDoneGate.EngineeringOnlyUserImpact`), origin is
  always required. `PlanService` applies it on every transition into `done` (command, manual,
  close-archived, reconcile) after applying document-declared metadata.
- **`PlanHarness`**: `Normalize(null)` still returns `unknown` (pinned unit test; legacy wire
  compatibility), but write paths use `NormalizeOrDefault` (omitted **or explicit `unknown`** → `local`), identities use
  `NormalizeIdentity` (empty/`unknown` → null), and `FromIdentity(harness, username)` resolves
  bearer/cookie harness (harness else lowercased username, never `unknown`). The server resolves
  the harness at every boundary — Core never reads auth.
- **`PlanEvidenceGapDetector.Detect(markdown, hasLinkedWriteup)`** is deterministic and literal:
  scans the `## Status Log` section (falls back to the whole document when absent) for lines
  containing `FEATURE_WRITEUP:`; `skip reason=capture-unreachable` → gap
  `writeup-capture-unreachable`; no linked write-up and no deliberate skip
  (`not-user-visible`, `tools-missing`) → gap `writeup-missing`; latest skip wins; a
  token-form `published` / `sent link=` evidence token or a linked write-up suppresses gaps
  (anchored after `FEATURE_WRITEUP:` so "not published"/"unpublished" prose does not). Kinds and
  details are constants in `PlanEvidenceGapKinds`/detector.
- Merge contract: a document parse updates only declared fields, so an explicit metadata write
  to an undeclared field is never reverted. `userImpact` has no derived fallback; `summary` may
  fall back to the terse description extraction.
