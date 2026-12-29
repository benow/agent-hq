<!-- agent-hq v5 -->
---
description: Close out a verified plan
---
Close this verified plan out: $ARGUMENTS.

Refuse `/plan done` unless the Status Log has `FEATURE_WRITEUP: sent link=` or `FEATURE_WRITEUP: sent skip reason=`. Missing send and missing named skip → stop. If the log shows `FEATURE_WRITEUP: published` without send, send that already generated `/summary` link unsolicited, log `FEATURE_WRITEUP: sent link=`, then continue. If the log shows a named skip (`not-user-visible`, `tools-missing`, or `capture-unreachable`) without `FEATURE_WRITEUP: sent skip reason=`, send Andy one line that no write-up was published and why, log the sent-skip token, then continue. Done does not invent a new publisher. Done does not recapture unless the skip token is `capture-unreachable` and the surface is reachable again. A Project worker's coordinator message is not the send unless the coordinator puts the URL in the user-facing Project reply in the same turn.

Before close, refresh the plan header's `Summary:`, `User impact:` and `Origin:` lines. The done gate requires non-empty `User impact:` and `Origin:` in the plan header (or set via `set_plan_metadata`); for engineering-only work set `User impact: No user impact — engineering only` — origin is always required. If the hub refused `/plan done` naming missing metadata, fix the header and re-run.

Pass the done-state facts (`landedSha`, `deployedSha`, `deployRunId`, `verifiedBy`, `verifiedAt`, `doneAt`) in the same transition that enters done: close a still-`verified` plan with `update_plan_status` (`status: "done"` plus the facts) or `record_plan_outcome` (`status: "done"` plus the facts), or `close_archived_plan` with the facts for an already-archived file. The bare hook-fed `/plan done <file>` enters done with no facts, so a facts-only `record_plan_outcome` afterwards is recorded as a flagged backfill (`backfill: true`); use that only as the exception. Agent HQ never infers these facts. Do not print a hub token.
