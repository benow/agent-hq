<!-- agent-hq v5 -->
---
description: Adversarially verify an implemented plan
---
Adversarial verification, not re-implementation: $ARGUMENTS.

Read the Verification Criteria, the Status Log evidence, and the lessons. Work through each criterion: run the tests and commands yourself; inspect the recorded commits' diffs. Run in a different session than the one that ran `/plan implemented`, or act as OpenClaw's judge.

**Gates before verdicts.** First enumerate every criterion that has no recorded evidence in the Status Log. If one is gated on a human action (a push, a credential, a decision the code cannot make), do not burn a fail cycle on it: ask the operator the one specific question that unblocks it, flag the plan blocked (`/plan block <file> <reason>`), and keep `verifying` until it is answered. Reserve `/plan fail` for what the implementation can actually fix — missing tests, false claims, unrecorded deviations.

This command only enters verification; it never moves the plan out of `verifying` itself. When every criterion PASSes, do **not** record `/plan pass` at the criterion verdict alone. After criteria pass, this same session records the feature write-up and demo on the proving UAT slot or implement-hub, uploads the video with `POST /api/feature-writeups/{id}/video`, calls `feature_writeup_record` (passing this plan's `planId` and a `howToView` line so the completion evidence links from the drawer) then `feature_writeup_publish`, and **sends Andy the generated `/summary` link unsolicited**. A Project worker puts the URL in the coordinator message and requires the coordinator to put that URL in the user-facing Project reply in the same turn. A coordinator-only worker report is not the send. "On request" is not the send. Hold the proving lease until send or named skip. Do not run `scripts/nastv-uat.sh down` before that. Do not print a hub token. Do not capture on live NASTV, production, or the TV.

Allowed named skips, each logged: `not-user-visible`; `tools-missing` (only for a feature verified before those tools existed — they exist now, so a current verify must not use this skip); `capture-unreachable` after one logged retry. A skip still sends Andy one line that no write-up was published and why.

Status Log tokens, exactly one path: `FEATURE_WRITEUP: published id=<uuid> link=<url>` then `FEATURE_WRITEUP: sent link=<url>`; or `FEATURE_WRITEUP: skip reason=<not-user-visible|tools-missing|capture-unreachable>` then `FEATURE_WRITEUP: sent skip reason=<same>`. `/plan pass` waits until Andy has been sent the generated `/summary` URL, or a named skip was logged and Andy was told. Pass `verifiedBy` / `verifiedAt` in the transition entering `verified` where known (`update_plan_status` with `status: "verified"` plus the facts, or `record_plan_outcome` with `status: "verified"` and the facts); the bare hook-fed `/plan pass` carries none. Then run `/plan pass <file>` or `/plan fail <file> <reason>`.
