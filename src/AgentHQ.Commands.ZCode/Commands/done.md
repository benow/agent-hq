<!-- agent-hq v4 -->
---
description: Close out a verified plan
---
Close this verified plan out: $ARGUMENTS.

Refuse `/plan done` unless the Status Log has `FEATURE_WRITEUP: sent link=` or `FEATURE_WRITEUP: sent skip reason=`. Missing send and missing named skip → stop. If the log shows `FEATURE_WRITEUP: published` without send, send that already generated `/summary` link unsolicited, log `FEATURE_WRITEUP: sent link=`, then continue. If the log shows a named skip (`not-user-visible`, `tools-missing`, or `capture-unreachable`) without `FEATURE_WRITEUP: sent skip reason=`, send Andy one line that no write-up was published and why, log the sent-skip token, then continue. Done does not invent a new publisher. Done does not recapture unless the skip token is `capture-unreachable` and the surface is reachable again. A Project worker's coordinator message is not the send unless the coordinator puts the URL in the user-facing Project reply in the same turn. Before close, refresh the plan header's `Summary:` and `User impact:` lines and pass the done-state facts (`landedSha`, `deployedSha`, `deployRunId`, `verifiedBy`, `verifiedAt`, `doneAt`) to Agent HQ where known (it never infers them). Do not print a hub token.
