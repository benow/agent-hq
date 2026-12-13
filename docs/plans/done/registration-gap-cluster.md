# Registration-gap cluster

## Goal

A plan drafted in a ZCode session must reach the Agent HQ board **without a manual
registration step**, and its lifecycle status must stay in sync with the session that owns
it. Today the gap is real at every hop: a session writes `docs/plans/<slug>.md` and the
board never learns of it until a human runs the `adopt-plans` bootstrap or registers it in
the hub UI. `chat-inject-reliability` (nastv) is the live example — its plan exists on disk,
is worked in a session, and is invisible to the hub board.

## Context

- **Topology (verified 2026-12-12)**: the laptop (`legion`) runs the engine in spoke mode
  (`agent-hq-spoke.service`, AGENTHQ_HUB_URL=https://192.168.0.178:5317). The spoke keeps
  the engine, watchers, hook ingest and local SQLite; public surfaces (UI, MCP, REST
  reads/writes) are withheld and the `SpokeForwarder` replicates outcomes to the builds hub.
- **Registration has no spoke surface by design** (part 4): the spoke's REST writes are
  withheld, so bootstrapping goes through `src/AgentHQ.Api/Cli/AdoptPlans.cs`
  (`adopt-plans <rootPath>`) — a one-shot CLI, not an automatic path.
- **Hook-path rejection**: `HookFeedService.IngestAsync` applies `/plan <verb> <file>`
  through `PlanService.ApplyCommandByFileAsync`; an argument that resolves to no
  *registered* plan returns a `ResolveError`, and the hook feed emits a `hook.rejected`
  event ("only registered plans are acted on"). This is the natural auto-registration
  moment — the intent is expressed, the file exists, the hub refuses.
- **Watcher passes by**: `PlanDirWatcher.OnChangeAsync` only updates *registered* rows
  (`AffectedPlans` returns nothing for an unregistered file); a new `docs/plans/*.md` is
  never adopted, silently. Andy's note: collisions must be **visible** rather than
  silently blocking — a slug collision or an ambiguous adoption surfaces as a warning and
  an event, never a quiet skip.
- **Design decision (Linda, 2026-12-12)**: watcher-created plans carry `session: null`,
  visible on the board. Visible truth over invented attribution; ownership is claimed or
  linked later.
- **Auto-register-on-/plan was design-locked** earlier (2026-11-21/22 design day, into the
  part 06/08 shape); this plan implements the laptop-side half of it.
- **Precedent lesson**: registration is a projection bootstrap, not a lifecycle actor —
  the adopt CLI stamps mtimes directly and no history row is written (registration is not
  a status transition). Every adoption path below keeps that property: it emits
  `plan.created` and touches no `plan_status_history` row.
- **Facts you will need (verified against the code, 2026-12-12)**:
  - `PlanService.RegisterExistingAsync(repo, path, name, slug)` is idempotent by path
    (`FindByFilePathAsync` first), registers as `submitted`, emits `plan.created`, and
    enforces the plans-directory boundary itself. It does **not** exclude `lessons.md` and
    does **not** set a session.
  - `PlanService.ChooseSlugAsync` suffixes a *derived* slug (`-2`, `-3`…) on collision
    silently; an *explicit* slug is refused (`SlugTakenException`). There is no collision
    warning today — you will add one.
  - The adopt CLI enumerates `SearchOption.AllDirectories` — **any** depth, not one level.
    The aggregator rule (`PlanDirWatcher.AggregatorIn`) treats only *direct* subdirectories
    of the plans directory (except `done/`) as plan directories; deeper files register as
    single-file rows.
  - `PlanStore.ResolveFileArgAsync` matches slugs and file paths only — a directory
    argument resolves to nothing.
  - `ApplyCommandAsync` already links the session on every **work command** (`start`,
    `implement`) when `SessionExternalId` is null. Non-work commands do not.
  - `SpokeForwarder` has a reactive drain (the event store signals it after each commit)
    *and* a 300 s heartbeat — yet the hub board was observed stale after 8 s and 38 s
    (Status Log). That contradiction is step C2's target.
  - Watcher/infra conventions: `AgentHqDb.Open()` for connections, `Subsystem` log
    property, no silent catches, `scripts/test.sh` for the suite (never pipe test output).

## Steps

- [x] A1. **Hook-path adoption in the shared resolver.** In
      `PlanService.ApplyCommandByFileAsync` (the one path the hook feed and the web UI
      command box share — never add a second path), when the argument resolves to no plan,
      resolve it as a *file or directory on disk* under the repository's plans directory:
      - an existing `.md` file → adopt it via `RegisterExistingAsync(repo, path,
        fileNameWithoutExtension)`, then apply the command to the fresh row;
      - an existing direct subdirectory of the plans directory → adopt its
        alphabetically-first `.md` (the 00-OVERVIEW convention `AggregatorIn` encodes),
        then apply the command;
      - a path that does not exist, sits outside the plans directory, or is `lessons.md`
        → keep today's behaviour: `ResolveError` → `hook.rejected` (visible event, no
        state change).
      Adoptions carry the adopting session: if `actor.SessionId` is set and the command is
      a **non-work** command, set `sessionExternalId` via `UpdateMetaAsync` after
      registering (work commands already link it themselves in `ApplyCommandAsync` — do
      not duplicate that).
- [x] A2. **Collisions are visible.** Detect the derived-slug suffix inside registration:
      when `ChooseSlugAsync` returns a suffixed slug, append a warning (the existing
      `Warnings` list on the register/transition result names the requested slug, the
      chosen slug, and the file) and include `slugWarning` in the `plan.created` event
      payload. The ambiguous-argument case (an argument resolving to several plans) keeps
      its rejection, and the response names all matches.
- [x] B1. **Watcher backstop.** Teach `PlanDirWatcher` (Infrastructure) to adopt newly
      written `docs/plans/**/*.md` files that are not registered — same rules as the CLI:
      skip `lessons.md`; a file under a `done/` directory registers then gets
      `SetStatusAsync("done")` (no history row); stamp `created_at`/`updated_at` from the
      file mtime exactly like `AdoptPlans.StampTimes` (extract that SQL into a shared
      helper rather than copying it); emit nothing extra — `RegisterExistingAsync` already
      emits `plan.created`. Wire the adoption as a callback in `PlanService.StartWatcher`
      (the host is the composition point). **Race rule**: adoption must sit behind the
      existing `_debounce` delay, must honour `NoteSelfWrite` (a submit's own file write
      must not be adopted), and must re-check `FindByFilePathAsync` immediately before
      registering — adoption is idempotent by path, so a lost race is a no-op, never a
      duplicate row.
- [x] B2. **Repository boundary on the watcher path.** Only files under the registered
      repository's plans directory are adopted; anything else is left alone with a Debug
      log line naming the path (high-frequency noise — Debug is the sanctioned level for
      watcher chatter, and the adopt CLI remains the visible escalation). No new exclusion
      lists: `.md` filter + plans-directory prefix + `lessons.md` skip are the whole rule.
- [x] C2. **Hub projection, reactive.** Diagnose why the builds hub board lagged the
      300 s heartbeat despite `SpokeForwarder`'s reactive drain signal. Hypotheses to
      check in order: (1) adopted-plan events don't fire the drain signal (signal wired
      only to some event types); (2) the drain runs but the hub applies plan rows only on
      snapshot, not on drained events; (3) the signal exists but the forwarder's loop
      gates the drain behind the heartbeat timer. Fix what you find; if the reactive path
      proves correct live, record the evidence and close. The acceptance bar: an adoption
      on the spoke is visible on the builds hub board within ~10 s, proven by a test on
      the drain/snapshot path and by live receipts (D3).
- [x] D1. **Regression tests** (xUnit, `tests/AgentHQ.Tests/`, booting the real
      composition via `AgentHqApp` on temp directories — one host per class, one
      repository per test; watcher tests time-box polls and assert on rows/events, never
      on sleeps). See the criterion→test table below; mutation-check the watcher-adoption
      test and the hook-adoption test (break the code, watch them go red, restore).
- [x] D2. **`dotnet test` green** via `scripts/test.sh` (no piping; rebuild before
      `--no-build`; if an inotify `IOException` hits a watcher test, re-run that class
      alone before debugging — it is budget contention, not a regression). Extend the E2E
      simulation with a cross-actor step: a session drafts a plan file, then issues
      `/plan start` on it cold, and the `/overview` projection shows the plan.
- [x] D3. **Live proof on the real surfaces**: adopt a genuinely new plan through each
      path (hook command on an unregistered file; bare file write for the watcher) on the
      laptop spoke, show both on the builds hub board within ~10 s, and put the receipts
      (event seq + hub overview excerpt) into this Status Log.

## Dependencies

(none — parallel sessionsnow-truth-cluster and the nastv implement task touch different
surfaces; collisions are worked in worktrees and stay visible)

## Verification Criteria

Map each criterion to its named test before implementing (lesson 2026-11-23); run those
tests by name, and check the contract line the criterion cites before recording a FAIL.

- V1. A session that writes `docs/plans/new-thing.md` and immediately issues
  `/plan start new-thing` succeeds with no manual registration; the history row records
  `submitted → refining` attributed to the issuing session.
  → test: hook-adoption test (`/plan start` on an unregistered file registers then moves;
  `hook.rejected` does not fire for this case).
- V2. A `/plan` command naming an unregistered path that does **not** exist under the
  plans directory still rejects with `hook.rejected` (adoption is only for real files),
  and `lessons.md` is never adopted by any path.
  → test: hook-adoption rejection cases.
- V3. A new `docs/plans/x.md` written without any `/plan` command is registered by the
  watcher within one debounced cycle, with a `plan.created` event and file-mtime
  timestamps; a file moved into `done/` shows status `done`; the hub's own `SubmitAsync`
  write never produces a second row (self-write race covered).
  → test: watcher-adoption test (time-boxed poll; mutation-checked).
- V4. A slug collision renames with a numeric suffix and the command response (or
  `plan.created` payload) carries the warning naming requested and chosen slug.
  → test: collision-visibility test.
- V5. The adopted plan reaches the builds hub board with its file content (snapshot
  projection), within ~10 s of adoption (reactive drain), and shows `session` linked when
  adopted through the hook path with a work command; watcher-adopted plans show
  `session: null` on the board (Linda's decision).
  → tests: projection/drain test + live receipts (D3).
- V6. Full suite green via `scripts/test.sh`; no test asserts on internal timing.

## Documentation

- Update `docs/features/plan-lifecycle.md` (registration section: the auto-registration
  paths replace the "only registered plans are acted on" rejection story; document the
  `session: null` decision for watcher adoptions).
- Update `src/AgentHQ.Infrastructure/AGENTS.md` (watcher adoption rules, the shared
  mtime-stamp helper) and `src/AgentHQ.Api/AGENTS.md` (hook ingest order change) in the
  same effort.
- Docs index: pages already linked; only link new pages if the split demands one.

## Status Log

- 2026-12-12 — Drafted and started by session `sess_42db7337` (Linda's directive:
  "Registration-gap cluster — start"). Topology verified live: laptop spoke (legion) →
  builds hub; spoke DB queried read-only for orientation; registration bootstrap CLI
  (`adopt-plans`) identified as the current manual gap this plan closes.
- 2026-12-12 — Registration + start receipts: `adopt-plans /home/andy/Projects/agent-hq`
  (1 adopted, 0 skipped) then `/plan start registration-gap-cluster` through the spoke hook
  feed, session-attributed (`sess_42db7337`) — plan now `refining` with the session link set.
  **Gap evidence for C2**: the builds hub board showed the plan as `submitted` while the
  spoke held `refining` — the spoke projection lags behind the 300 s heartbeat rather than
  following the reactive event drain; re-polled after 8 s and 38 s, still stale. That
  staleness (≤5 min on the hub board) is exactly the status-sync half of this cluster.
- 2026-12-12 — **Reviewed** (fresh session, Linda driving, Andy resting). Sweep done against
  the code: `HookFeedService.IngestAsync`, `PlanService.ApplyCommandByFileAsync` /
  `RegisterExistingAsync` / `ChooseSlugAsync`, `PlanDirWatcher`, `AdoptPlans.cs`,
  `SpokeSnapshotBuilder`, `SpokeForwarder`, `PlanStore.ResolveFileArgAsync`. **Linda's
  design judgment recorded**: watcher-created plans carry `session: null`, visible on the
  board — visible truth over invented attribution; ownership is claimed/linked later.
  Findings (each resolved in the rewrite):
  - **F1 — Adoption placement ambiguous.** The plan said "in the `/plan` command path"
    without saying whether adoption lives in the hook feed only or the shared resolver.
    The one-state-machine invariant decides: adoption goes inside
    `PlanService.ApplyCommandByFileAsync`, so the hook feed and the web UI command path
    behave identically. Session attribution comes from `actor.SessionId` (null on the
    human/UI path → `session: null`, per Linda).
  - **F2 — Slug-collision warning does not exist yet.** `ChooseSlugAsync` suffixes a
    derived slug silently; `RegisterExistingAsync`'s warnings today carry only
    MissingSections text. A2 requires new warning plumbing (detection inside
    `ChooseSlugAsync`/register, surfaced on the command response and the `plan.created`
    payload). The rewrite spells the mechanism out.
  - **F3 — Adoption exclusions underspecified.** `RegisterExistingAsync` itself excludes
    nothing — the adopt CLI skips `lessons.md` in its enumerator. The rewrite pins the
    rule for both new paths: `lessons.md` never adopted; `done/` files adopt with status
    `done` (watcher path, per the CLI); a `/plan` command naming a `done/` file adopts
    then rejects on the illegal transition (visible, not silent).
  - **F4 — Directory arguments unresolved.** `ResolveFileArgAsync` matches slugs and file
    paths only; `/plan start my-plan-dir` on an unregistered directory resolves to
    nothing. The rewrite adds the rule: an argument naming an existing plans-directory
    subdirectory adopts its alphabetically-first markdown file (the 00-OVERVIEW
    convention, same rule `AggregatorIn` encodes).
  - **F5 — Watcher adoption vs the submit race.** `SubmitAsync` writes the file before
    inserting the row; the watcher's `Created` event fires in between. Naive adoption
    would register a `foo` row and then race `SubmitAsync`'s insert (or steal the slug).
    The rewrite requires adoption to sit behind the existing debounce, honour
    `NoteSelfWrite`, and re-check `FindByFilePathAsync` (adoption is idempotent by path).
  - **F6 — Factual correction.** The draft's context and B1 said the adopt CLI covers
    "top level and one directory deep"; the code enumerates `SearchOption.AllDirectories`
    (any depth). The rewrite states the real rule and scopes the watcher backstop to
    match it (deep files register as single-file rows — the aggregator rule only treats
    direct subdirectories as plan directories).
  - **F7 — C2 was a shrug, not a step.** "Verify … extend if a gap is found" is not
    implementable by a junior. The reactive drain already exists
    (`SpokeForwarder` is signalled by the event store after each commit), which
    *contradicts* the observed 300 s staleness — so the gap is a named bug hunt, not a
    build task. The rewrite makes it a concrete diagnostic step with a hypothesis list
    and a time-boxed test.
  - **F8 — Lessons not applied.** D1/D2 did not map criteria to named tests (lesson
    2026-11-23), did not mutation-check the load-bearing new tests, and omitted the
    inotify re-run rule (lesson 2026-11-16). The rewrite adds the criterion→test table
    and the flake rules.
  - **F9 — C1 is already half-built.** `ApplyCommandAsync` links the session on every
    work command when `SessionExternalId` is null — so hook-path adoption + `/plan start`
    needs no new linking code; the only new work is linking on *non-work* commands.
    The rewrite scopes C1 to exactly that, to keep the junior from re-implementing
    what exists.
  **Verdict: approved** — the plan is now written for an implementer with no context
  beyond this file and the repository. Next step: `/plan implement` in a fresh session.

- 2026-12-13 — **Implemented** (fresh session `sess_ce202639`, GLM, Linda driving). All steps
  done; suite green via `scripts/test.sh` (271 passed, 4 docker-gated skips, 0 failed);
  mutation checks: disabling hook-path adoption reds `HookStartOnColdDraftAdoptsThenTransitions`
  + `NonWorkCommandAdoptionCarriesTheSession`; disabling watcher adoption reds all three
  watcher tests; both mutations restored. Deviations, each deliberate:
  - **A1 addition — stem arguments adopt.** `/plan start cold-draft` (a bare slug naming an
    unregistered file) resolves `cold-draft.md`; without it the V1 story only worked with a
    path argument, which is not how sessions actually type the command.
  - **A1 addition — ambiguous arguments name their matches.** The rejection now lists slugs,
    per F4's "the response names all matches".
  - **B1 refinement — registered plan directories are skipped.** First implementation adopted
    every unregistered file, which tore part files out of an adopted directory plan's
    aggregate (3 MultiFilePlan tests went red). The rule is now: a file inside an
    already-registered plan directory is not adopted (its aggregator covers it); an
    unregistered plan directory adopts its alphabetically-first file — which becomes the
    umbrella — no matter which file triggered, so event order can never choose the umbrella.
    The multi-file tests stayed untouched and green.
  - **B1 addition — the settle window waits instead of standing down.** A file written while
    a submit's settle window was open was otherwise stranded forever (found live by
    `SlugCollisionCarriesTheWarningInPlanCreated`). It now waits out the window, re-lists,
    and adopts only if still unregistered (idempotent by path).
  - **C2 — root cause found and fixed, hypothesis (3).** The reactive drain signal was fine
    (all events wake the loop) and the drain itself lands in ~2 s — but the hub's board rows
    travel ONLY in snapshots, and the debounced projection refresh ran only inside loop
    iterations: after the last event the loop slept the full 300 s heartbeat, so a single
    status change sat dirty until the next event or heartbeat (the observed 8 s / 38 s
    staleness; a quiet repo never refreshed before 300 s). Fix: the loop's idle wait is
    bounded by the refresh deadline (`NextTickDelay`), and the projection quiet period is
    lowered 30 s → 5 s so the ~10 s acceptance bar holds (adoption → event → +5 s snapshot).
    Proven by `SpokeForwarderTests.LocalAdoptionRefreshesTheHubProjectionReactively` (a
    10-minute heartbeat, so the second snapshot can only be the reactive tick) and live (D3).
  - **Deliberate test supersession** (lesson 2026-11-23: changed contract = changed test):
    `PlanLifecycleIntegrationTests.UnregisteredPlanFileIsNeverActedOn` pinned the old
    rejection story; replaced by `StrayDraftIsAdoptedVisiblyAndTheFileIsNeverRewritten`
    (adoption visible, file never rewritten). The surviving rejection edges (nonexistent
    path, `lessons.md`) live in `RegistrationGapTests.NonexistentPathStillRejectsAndLessonsIsNeverAdopted`.
  - **AdoptPlans.cs cleanup**: its local mtime-stamp SQL moved to `IPlanStore.StampTimesAsync`
    (SQLite + Pg twin with `LEAST`) shared with the watcher path; the stale "one directory
    deep" doc comment corrected to AllDirectories (F6).
  - **V5 session-link receipt**: the hub projection shows `session` on hook-adopted work
    commands and `session: null` on watcher adoptions (Linda's decision), both live below.
- 2026-12-13 — **D3 live receipts** (laptop spoke `legion`, release
  `20261213T055732Z-954d9a4` deployed healthy after 28 s; throwaway plans in the registered
  demo repo `/tmp/agenthq-demo-repo`, both abandoned after the proof):
  - **Hook path**: wrote `docs/plans/regap-live-hook.md` cold, then
    `POST /hooks/zcode/prompts` `/plan start regap-live-hook` (session
    `sess_ce202639-dfb5-4931-86d6-63618c14a7fc`) → `{"ok":true, "slug":"regap-live-hook",
    "status":"refining"}`. Spoke events: seq 2470 `plan.created`, 2471 `plan.session_linked`,
    2472 `plan.status_changed`. No `hook.rejected`.
  - **Watcher path**: wrote `docs/plans/regap-live-watcher.md` with no command at all →
    adopted within one debounced cycle (spoke event seq 2473 `plan.created`), row
    `submitted`, `session_external_id` NULL.
  - **Hub board**: builds hub `/overview` spoke "legion" projection showed
    `regap-live-watcher | submitted | session null | updated 05:59:59.311Z` and
    `regap-live-hook | refining | session sess_ce202639… | updated 05:59:51.135Z`. First hub
    poll 22 s after the hook command already showed both; the projection refresh fires at
    last-plan-event + 5 s, so each appeared ≈5–6 s after its adoption — inside the ~10 s bar.
  - Cleanup: both plans `abandoned` via the hook path (which also exercised resolution of
    registered slugs end to end).
- 2026-12-13 — **Verified** (fresh session, GLM, Linda driving — different session from the
  implementer). Every criterion's named test run by name in this session:
  - V1 `HookStartOnColdDraftAdoptsThenTransitions` — green; spot mutation check re-done here:
    disabling `TryAdoptFromFileSystemAsync` reds it (watcher test correctly stays green —
    different path), restored, re-ran green.
  - V2 `NonexistentPathStillRejectsAndLessonsIsNeverAdopted` — green.
  - V3 `WatcherAdoptsNewPlanFileWithMtimeTimestamps`, `WatcherAdoptsFileUnderDoneDirectoryAsDone`,
    `WatcherNeverAdoptsLessonsAndNeverDuplicatesASubmit` — green (implementer's watcher-adoption
    mutation checks stand as recorded).
  - V4 `SlugCollisionCarriesTheWarningInPlanCreated` — green.
  - V5 `LocalAdoptionRefreshesTheHubProjectionReactively` — green (10-minute heartbeat, so the
    second snapshot can only be the reactive tick); D3 live receipts above stand.
  - V6 full suite via `scripts/test.sh`: first run 270/1 — `MultiFilePlanTests.
    PartFileEditBumpsUmbrellaVersionAndProgress` timed out on a watcher poll; re-ran the class
    alone: 6/6 green. Inotify contention, not a regression (lesson 2026-11-16). Final full run:
    **271 passed, 0 failed**, 4 docker-gated skips.
  - One flake + one gap, neither a criterion failure: (1) the first full-suite run hit the
    known inotify flake, resolved by the recorded re-run rule; (2) **the "unused param" cleanup
    could not be located** — the implementer's question was answered in chat but never written
    into this Status Log, and no parameter added or touched by this effort's diff is unused
    (all checked: `StampTimesAsync`, `IsRegisteredAt`, `AdoptUnregisteredFileAsync`,
    `NextTickDelay`, `HookAsync`'s `cwd`, watcher/forwarder ctor params). Needs Linda's pointer
    before it can be done; it does not affect any criterion.
  - **Commits pending-Andy**: Linda's directive asked to commit/push the effort's files before
    verification, but per AGENTS.md git commits need Andy's explicit word — Linda's signature
    alone does not authorize them. The tree still holds exactly the effort's files (14 modified
    + `docs/plans/registration-gap-cluster.md` + `tests/AgentHQ.Tests/RegistrationGapTests.cs`),
    plus the stray untracked `actionlint` binary, which is not this effort's and must be
    excluded from any commit.
  Verdict: **pass**. Next: Andy's word on the commit/push, the param-cleanup pointer, then
  `/plan done`.
- 2026-12-13 — **Closed out** (Andy's word relayed by Linda; this session `sess_8d9b3dc4`
  ran it). Committed the verified effort as `5bd278a` — the 16 files named above (14 modified
  + this plan + `RegistrationGapTests.cs`), explicit pathspecs, the stray untracked
  `actionlint` binary excluded — and pushed `954d9a4..5bd278a` to `origin/main`; suite re-run
  on the committed tree: **271 passed, 0 failed**, 4 docker-gated skips. Then
  `/plan done registration-gap-cluster` through the spoke hook feed returned
  `status: "done"` (plan id `4a050c08`, no warnings), and the file is archived to
  `docs/plans/done/` for the watcher to re-point. The param-cleanup pointer is recorded as
  not actionable: verification found no unused parameter added or touched by this diff.
