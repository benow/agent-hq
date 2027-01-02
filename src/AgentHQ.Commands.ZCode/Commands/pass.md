<!-- agent-hq v6 -->
---
description: Record a passing verification verdict (record alias for `verified`)
---
Record a passing verification verdict: $ARGUMENTS.

## Receipt contract

Run `scripts/nastv-plan-state.sh next <plan>` first. `NEXT GATE` is authoritative;
follow its `WORK:` / `RECORD:` / `WAIT:` / `ALT:` / `ADMIN:` lines. Do not do work ahead
of the gate and do not record a stage the gate did not name. Work first, then record with
the printed `RECORD:` and real evidence. A missed receipt is recorded late from the printed
command; receipts are idempotent — never hand-write `.state/<Plan-Id>.jsonl` and never
fabricate evidence. When `WAIT:` is printed, resolve the linked record and run the printed
`unblocked` or `reactivated`; never stage work or use an override while a wait is open.
Never write a `Status:` line; the engine sets the mechanical `Status:` only when it archives
the plan. The receipt ledger on main is the authority; Agent HQ remains the board until the
Phase 3 projection. Any hub section is transitional and labelled “Legacy board refresh
(Phase 2)”; it is never the transition. Typing this prompt records nothing; the receipt does.

If this repository has no `scripts/nastv-plan-state.sh`, the receipt path is unavailable:
follow that repository's AGENTS.md and plan command docs and its documented board path; never
write hub state directly.

## Record-only alias for `verified`

This prompt is a record-only state alias for the `verified` gate, never a separate transition. Use
it only when `next` names `verified` and the write-up evidence below is complete; otherwise stop
and follow `next`. Prefer the repository's `/plan:verify` workflow; if `verified` is already
recorded, stop and follow `next`.

Use the printed `RECORD:` and its real evidence — normally `record verified <plan>` with repeatable
`--criterion "<criterion → test>"`, `--mutation "<mutation-check result>"`, `--verifier
"<verifier>"`, `--verdict pass`, `--writeup "sent: <write-up link>"` or `"skip: <reason>"`,
`--sod "different-actor"` or `"same-actor"`, `--implemented-by "<implementer>"`, and
`--repair "<what was repaired>"` when the head was repaired. `--writeup` and `--sod` are required; a
bare `--repair` is refused.

## Feature write-up send gate

Capture/record the feature write-up on the proving UAT/implement-hub surface — never capture on
live NASTV, production, or the TV. Hold the lease until the send or named skip; do not run
`nastv-uat.sh down` before the send. Write a title plus 2–6 user-perspective sentences (max 800
characters) and a demo video of the proved surface. Record the write-up and upload the video per
the repository's documented write-up tools, then publish and use the `link` it returns. Mail is
optional and is not the send; do not invent a new publisher.

Append exactly `FEATURE_WRITEUP: published id=<uuid> link=<url>`, then send Andy that generated
`/summary` URL unsolicited, then append `FEATURE_WRITEUP: sent link=<url>`. The sent token means
the URL appears in the message Andy reads for this session, in this same session; a Project worker
puts the URL in the coordinator message and the coordinator must put it in the user-facing Project
reply in the same turn. "On request" and prose without the sent token are not the send.

A named skip is allowed only for one of: `not-user-visible`; `tools-missing` — only for a feature
verified before the HQ write-up tools existed, so a current verify must not use it; or
`capture-unreachable` — after one logged retry of the capture surface. Log the named skip, tell
Andy, then append `FEATURE_WRITEUP: sent skip reason=<same>`.

Refuse `verified` while the Status Log has neither `FEATURE_WRITEUP: sent link=` nor
`FEATURE_WRITEUP: sent skip reason=`. Capture or publication alone is not the pass. Do not print
a hub token.

Refuse the receipt when the Status Log has neither `FEATURE_WRITEUP: sent link=` nor
`FEATURE_WRITEUP: sent skip reason=`. Wait until Andy has been sent the generated `/summary` URL
unsolicited, or a named skip (`not-user-visible`, `tools-missing`, or `capture-unreachable`) was
logged and Andy was told. A Project worker's coordinator message is not the send unless the
coordinator puts the URL in the user-facing Project reply in the same turn. There is no
`verifiedBy`/`verifiedAt` hub-MCP path — the receipt is the evidence.

## Legacy board refresh (Phase 2; removed when the projection lands)

If the repository's plan workflow includes a labelled legacy board refresh, perform it after the
receipt exactly as that workflow describes. It is board bookkeeping for the Agent HQ UI only —
never the transition and never evidence; a hub error does not undo the receipt. Do not add
hub-only transitions.
