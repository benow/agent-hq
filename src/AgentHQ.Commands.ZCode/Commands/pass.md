<!-- agent-hq v5 -->
---
description: Record a passing verification verdict
---
Record a passing verdict: $ARGUMENTS.

Append a verification report to the Status Log: each criterion ✓/✗ and how it was checked. All criteria must pass to run this.

Refuse `/plan pass` when the Status Log has neither `FEATURE_WRITEUP: sent link=` nor `FEATURE_WRITEUP: sent skip reason=`. Criteria PASS without that post-processing is not a pass. `/plan pass` waits until Andy has been sent the generated `/summary` URL unsolicited, or a named skip (`not-user-visible`, `tools-missing`, or `capture-unreachable`) was logged and Andy was told. A Project worker's coordinator message is not the send unless the coordinator puts the URL in the user-facing Project reply in the same turn. Pass `verifiedBy` / `verifiedAt` in the transition entering `verified` where known (`update_plan_status` with `status: "verified"` plus the facts, or `record_plan_outcome` with `status: "verified"` and the facts) — the bare hook-fed `/plan pass` carries none, and facts supplied with the done transition belong there instead. Do not print a hub token.
