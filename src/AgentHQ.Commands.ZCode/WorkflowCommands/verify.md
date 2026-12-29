<!-- agent-hq v5 -->
---
name: plan:verify
description: Adversarially verify the plan — re-run every automatable check, record per-criterion evidence, deliver a verdict
argument-hint: <plan path or name>
---

# /plan:verify — prove the plan is implemented

Adversarial verification, NOT re-implementation: you check that everything the
plan promised is actually there — by running things yourself and reading the
diffs — and you never fix what you find. A gap gets recorded, not repaired.
Fixing is /plan:implement's job.

Typing `/plan:verify <file>` already moved the plan to `verifying` (from
`implemented`; from `implementing`/`fixing` Agent HQ first records the
implementer's claim and warns). Run this in a DIFFERENT session from the one
that ran /plan:implement — if you are the same session, say so once and
compensate: treat the implementation report as a claim, not evidence.

## 1. Identify the plan
- Path-or-name: `/` or `.md` in `$ARGUMENTS` → path, name = basename minus
  `.md`; otherwise the name. Resolve on main; require the `Worktree:` header.
- Already `verified` → re-verify (append fresh evidence, dated). Any other
  hub state → confirm with the user before proceeding.

## 2. Load the contract
- The plan on main: Decision, every phase/deliverable, the **Verification
  Criteria** section, trip-hazard notes, any Deferred items.
- Code reality: the git-worktrees `worktrees_status` tool for the header's
  worktree, plus `git -C "<worktree-path>" diff main...HEAD --stat`, the
  commit list (`git log --oneline main...HEAD`), and the actual diffs of the
  recorded commits.
- The implementer's claim in the Status Log: read it, then re-derive it.

## 3. Work each criterion
For every Verification Criterion (and every plan commitment lacking one):
- **First: build the criterion → test map.** Before running anything, write
  a table in your working notes: every criterion → the named test(s) that
  prove it (`sqlite-xunit` filter), plus the Postgres/live equivalent where
  the criterion is store-level. Run the mapped tests by name. A criterion
  whose coverage you can only DESCRIBE is not covered — it is a gap, and this
  is the single most expensive lesson in this repository (part 3 failed
  verification three times because each pass checked one half of a behaviour
  and credited the other; a second failure of the same criterion is a
  method defect, not new evidence).
- **A failing expectation is not automatically a code failure.** When a test
  fails, establish what is wrong before recording a FAIL: read the contract
  line the criterion cites. If the expected value contradicts the contract,
  the test (or your reading of it) is wrong — say so, cite the line, and fix
  the test in the plan's fix cycle rather than reporting a defect that does
  not exist. Part 3's second verify accused the code of a bug the contract
  did not have.
- **A behaviour test must be mutation-checked when it is new or load-bearing.**
  Break the behaviour in the code (a one-line revert), confirm the test goes
  red, restore. A test that passes against a broken implementation is worse
  than no test: it is a false PASS.
- Automatable → RUN it yourself: the tests, builds, greps, API probes the
  criterion names. Never trust a green claim — re-run it and record the
  actual output (trimmed to the verdict lines).
- Inspectable → read the diff for that commitment; confirm the change exists,
  is wired (registered/routed/referenced, not dead code), and matches the
  plan's intent. Note anything implemented but diverging from the plan.
- User-required → surface it and work through it WITH the user: drive the
  browser pass, prep device-check or elevated-run steps, run what you can and
  hand over only what genuinely needs their hands or eyes. Record each as
  user-verified/pending with what was checked.
- Criterion references something absent → that is a FAILURE entry, evidence
  attached. Do not soften it, do not fix it.

## 4. Record the evidence
Append a **Verification Evidence** section to the plan on main — one entry per
criterion: criterion → evidence (command + outcome, or diff pointer, or user
sign-off) → PASS/FAIL/PENDING-user. Commit with an explicit pathspec.

## 5. Verdict
- **All PASS** (user items signed off) → do **not** record `/plan pass` yet.
  Criteria PASS without the write-up post-processing in §5.1 is not a pass.
  Complete §5.1 in this same session, then pass `verifiedBy` / `verifiedAt`
  in the transition entering `verified` where known (`update_plan_status`
  with `status: "verified"` plus the facts, or `record_plan_outcome` with
  `status: "verified"` and the facts), then `/plan pass docs/plans/<name>.md`
  records `verifying → verified`, then `/plan:done docs/plans/<name>.md` to
  land it — do NOT stop and ask "merge or not?" between the two. `/plan:done`
  is a workflow prompt: HQ stays `verified` while the plan lands and is closed
  done with facts in the transition entering done (see /plan:done §7.1). `done` is
  the operator's gate, and typing `verified` is not it: a verified plan that
  is left unmerged and unarchived is an unfinished job, and asking again
  after the operator already asked for it is a defect. `done` performs the
  merge, the push, the archive and the cleanup (its template, step 7).

### 5.1 Feature write-up, publish, and send — required before `/plan pass`
After every criterion PASSes, this same verify session records a user-perspective
write-up and demo, publishes through the existing Agent HQ tools, **sends Andy
the generated `/summary` link unsolicited**, writes the Status Log tokens, and
only then records `/plan pass`. A later session cannot do this: the proving
surface is gone once the next holder replaces images. Do not defer capture to
`/plan:done`, overnight, or another session. Do not capture on live NASTV,
production, or the TV. Do not print a hub token.

**Capture surface.** An HQ plan is captured on the implement-hub that proved
the HQ build; `/plan:done` later republishes those same write-up and video
bytes onto live HQ. A NASTV user-visible feature is captured on the proving
UAT slot (`nastv-it` / `uat-it`, or `nastv-it-2` / `uat-it-2`). Hold that
slot's lease until send or named skip. Do **not** run `scripts/nastv-uat.sh down`
before send or named skip. Current `down` does not itself wait for the
write-up; this command is the wait.

**User-visible path.** Write a title plus 2–6 user-perspective sentences, max
800 characters, and record a demo video of the proved surface. Then:
1. `feature_writeup_record` (pass this plan's `planId` and a `howToView` line)
2. `POST /api/feature-writeups/{id}/video`
3. `feature_writeup_publish` and use the `link` it returns
Publish stamps `notifiedAt` and returns the URL to this session. That stamp is
not the send. Mail is optional and is not the send. Do not invent a second
publisher.

Append exactly:
`FEATURE_WRITEUP: published id=<uuid> link=<url>`
then send Andy that generated `/summary` URL unsolicited, then append:
`FEATURE_WRITEUP: sent link=<url>`

**Send.** Unsolicited: the generated `/summary` URL appears in the message
Andy reads for this session, in this same session. A ZCode or other session
that talks to Andy puts the URL in that session's user-visible reply. A
Project worker puts the URL in the coordinator message and requires the
coordinator to put that URL in the user-facing Project reply in the same
turn. A worker report that only the coordinator can read is not the send.
"On request" is not the send. Prose without the sent token is not the send.

**Named skip.** Allowed only for one of these reasons, each logged with its
token:
- `not-user-visible`
- `tools-missing` — only for a feature verified before those HQ write-up
  tools existed. They exist now, so a current verify must not use this skip.
- `capture-unreachable` — after one logged retry of the capture surface
A skip is not "a later session will capture." Append:
`FEATURE_WRITEUP: skip reason=<not-user-visible|tools-missing|capture-unreachable>`
then send Andy one line that no write-up was published and why, then append:
`FEATURE_WRITEUP: sent skip reason=<same>`

`/plan pass` waits until Andy has been sent the generated `/summary` URL, or a
named skip was logged and Andy was told. Record `/plan pass` only after the
Status Log has `FEATURE_WRITEUP: sent link=` or
`FEATURE_WRITEUP: sent skip reason=`. User-scope `/plan pass` refuses the
transition without those sent tokens.
- **Any FAIL or declined user item** → `/plan fail docs/plans/<name>.md
  <reason>` records `verifying → fixing`; the reason is the failure summary.
  Classify each failure: a foreseeable oversight becomes a drafted lesson in
  `docs/plans/lessons.md`; a genuinely novel problem gets a note only.
  `Next: /plan implement docs/plans/<name>.md` (fix, then re-verify).
- **User items still pending** → leave the verdict unrecorded rather than
  guessing; work them through this session or report them as pending.

## 6. Report
- verdict line: N/N criteria pass | k FAIL | j pending-user
- failures verbatim (they ARE the punch list)
- worktree snapshot: commits, dirty state
- the filled-in `Next:` line from step 5.
