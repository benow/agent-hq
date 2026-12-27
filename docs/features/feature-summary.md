# Feature summary page

Agent HQ's digest for Andy: short user-perspective write-ups, embedded demo videos, a
date-range link, and per-account seen state. This page is **not** the developer plan board.

## What it is

After a user-visible feature is verified, the verifying session records a write-up in HQ,
stores a demo video on the data volume, publishes the write-up onto `/summary`, and notifies
by returning the generated link. Andy opens that link on his phone. Items stay marked **New**
until his HQ account opens the item. This Project chat can list unseen items on request.

House words match the NASTV plan `feature-summary-page`: **recorded**, **published**,
**notified**, **seen**, **unseen**, **summary page**, **generated link**.

## Surfaces

| Surface | Behaviour |
|---|---|
| `GET /summary?from=&to=` | Mobile-first HTML digest. Inclusive America/Regina dates. Opening the list does **not** mark items seen. |
| `GET /summary/{id}` | One item. Opening it marks the item seen for the signed-in username. |
| `GET /feature-videos/{id}` | Authenticated same-origin playback. `Range` is honoured (`206`). Cookie is sent; no token in the query string. |
| `POST /api/feature-writeups` | Record (`title`, `body`, optional `planId` + `howToView`). May exist without a video. `planId` must match a known plan (`422` otherwise); `howToView` ≤ 400 chars. |
| `POST /api/feature-writeups/{id}/video` | Stream the demo onto disk. Cap **512 MiB**. |
| `POST /api/feature-writeups/{id}/publish` | Requires title, body, and a stored video. Also notifies. |
| `POST /api/feature-writeups/{id}/notify` | Stamps `notified_at` and returns the generated link. Mail is optional and is not required. |
| `PATCH /api/feature-writeups/{id}/link` | Admin: link an existing write-up (`planId`, `howToView`; same auth as POST). Empty/omitted `planId` leaves an existing link untouched; unknown plan `422`; `howToView=""` clears; idempotent; logs the change; returns the updated row. |
| `GET /api/feature-writeups/unseen` | Unseen published items. Listing does **not** mark seen. Items include `planId` + `howToView`. |
| `GET /api/feature-writeups/plan/{planId}` | Write-ups linked to one plan — completion evidence for its drawer Evidence tab. |

MCP twins: `feature_writeup_record`, `feature_writeup_publish`, `feature_writeup_list_unseen`,
`feature_writeup_link`.
Pass `""` for unused string arguments; `feature_writeup_record` accepts optional `planId` and
`howToView` (omitted/`null` means not supplied) and `feature_writeup_list_unseen` returns both.
`feature_writeup_link` takes `id`, `planId`, `howToView`: `planId=""` keeps an existing link (never
clears it), `howToView=""` clears the line, and both are validated like record (unknown plan or
over-long howToView refused).

Completion evidence: a write-up linked to a plan (via `planId`) appears in that plan's
**Evidence** drawer tab (title, body, How to view, video/summary links, checked steps and status
timeline) and inline in `get_daily_digest` report items as `writeups` (`id`, `title`,
`howToView`, absolute `videoUrl`/`summaryUrl` on the configured public origin when published (null for unpublished step-by-step evidence), `publishedAt`,
`publishedDate`), so a daily report cites recorded evidence without a `read_plan` per plan. Existing write-ups are backfilled to a plan at hub startup only when the title/body
clearly names exactly one plan (exact slug/name, or a keyword unique among plans); ambiguous or
unmatched write-ups are logged and left unlinked. The `/summary` page also renders the
How-to-view line when present.

Anonymous HTML `/summary` redirects to `/login`. Anonymous non-HTML stays **401**. A `worker`
or `ci` identity cannot open the page. `admin` may open it. `agent` may call the unseen list
so Project chat can read it.

The generated link is `https://192.168.0.178:5317/summary?from=YYYY-MM-DD&to=YYYY-MM-DD`.
When the query is omitted, the page uses unseen published items if any exist, otherwise the
last 14 days, and redirects to a link that always includes the resolved `from` and `to`.

Write-up body: 2–6 sentences, max 800 characters. Audience is `andy`.

## Videos and retention

Files live under `/data/feature-videos/` on the named volume mounted at `/data`. They are
not in the image and not under `/data/blobs`. Exchange `BlobStore` and its 50 MiB cap are
not used. Kestrel `MaxRequestBodySize` is raised to the 512 MiB cap so an upload can stream.

Keep published videos **180 days** or until the feature-video directory exceeds **20 GiB**,
whichever comes first; prune oldest published first. Sweep at least daily. `/health` reports
`featureVideos` and sets `alarm` if the sweep has not succeeded in **7 days** or the
directory is over **80%** of 20 GiB.

## Capture timing

Write-up and demo are **post-processing after verification**, in the **same session** that
verified. For a NASTV user-visible feature, capture against the **UAT** stack that just
proved that build (`nastv-it`, `http://127.0.0.1:18080` on builds), **not** production /
live NASTV. Capture is **not deferred** to `/plan:done`, overnight, or a later session: the
next holder replaces candidate images.

`/plan pass` and `scripts/nastv-uat.sh down` wait until capture, record, publish, and notify
are done, or a named skip is logged. Allowed skips: not user-visible; HQ write-up tools do
not exist yet; the capture surface is unreachable after one logged retry. A skip is not "a
later session will capture." Holding UAT through capture **lengthens release**.

This HQ digest plan's own proof surface is the implement-hub. After live hub rebuild at
done, the same write-up and the same video bytes are published onto live HQ; that is not a
new capture.

Parallel UAT stacks are a **separate** NASTV plan (`docs/plans/parallel-uat-stacks.md`). This
page does not design those stacks.

## Auth note

Loopback is trusted with no credentials. Auth proofs use a **non-loopback** published hub.
A loopback 200 is not proof the page is gated. A 302 on live `/summary` is not proof the
page exists: unknown HTML routes already redirect to `/login`.
