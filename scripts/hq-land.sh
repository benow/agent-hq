#!/usr/bin/env bash
# hq-land.sh — the one way a branch reaches agent-hq main (agent-hq-collision-guards R3).
#
# Same discipline as NASTV's land script, portable: plain shell + git, no harness API.
# Refuses everything that would quietly lose work, then pushes once and proves it.
#
#   hq-land.sh [--test "<cmd>"] [--dry-run]
#
# --dry-run runs the local preflight gates (workspace, clean tree, WIP subjects, foreign
# claims on origin/main..HEAD) without fetching, rebasing, running tests, or pushing.
# Gates (each logs a LAND: line; exit codes are stable):
#   10  not a workspace worktree (the shared checkout never lands)
#   11  dirty tree (tracked changes — untracked scratch does not block)
#   12  rebase onto origin/main conflicted (resolve, then re-run)
#   13  a git step failed (fetch/rebase/push plumbing)
#   14  a commit subject carries [WIP]/[partial]/unverified
#   15  the --test gate failed
#   16  push refused or failed
#   17  post-push verification failed (HEAD != origin/main)
#   20  a changed path carries an active FOREIGN claim (scripts/hq-claims.sh check)
#
# Override: HQ_LAND_IGNORE_CLAIMS=1 skips the claims check (LOGGED — a bypass is a decision,
# not an accident). HQ_LAND_ALLOW_NON_WORKTREE=1 lands from a plain checkout (LOGGED).
# Never pushed from the tests: tests point origin at a throwaway local bare remote.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CLAIMS="$SCRIPT_DIR/hq-claims.sh"

TEST_CMD=""
DRY_RUN=0
while [ $# -gt 0 ]; do
  case "$1" in
    --test) TEST_CMD="${2:-}"; shift 2 ;;
    --dry-run) DRY_RUN=1; shift ;;
    *) echo "usage: hq-land.sh [--test \"<cmd>\"] [--dry-run]" >&2; exit 1 ;;
  esac
done

land() { printf 'LAND: %s\n' "$*"; }
fail() { printf 'LAND: FAIL %s\n' "$*" >&2; exit "$2"; }

# 1. workspace worktree (a worktree's git dir differs from the clone's common dir)
GIT_DIR="$(git rev-parse --absolute-git-dir 2>/dev/null)" || fail "not a git repository" 13
COMMON_DIR="$(git rev-parse --path-format=absolute --git-common-dir 2>/dev/null)" || fail "not a git repository" 13
if [ "$GIT_DIR" = "$COMMON_DIR" ]; then
  if [ "${HQ_LAND_ALLOW_NON_WORKTREE:-0}" = "1" ]; then
    land "non-worktree override: HQ_LAND_ALLOW_NON_WORKTREE=1 (logged)"
  else
    fail "this is the shared checkout, not a workspace worktree — create one (git worktree add) or set HQ_LAND_ALLOW_NON_WORKTREE=1 deliberately" 10
  fi
fi
land "worktree=$GIT_DIR"

# 2. clean tree (tracked changes only — untracked scratch never blocks a fast-forward)
DIRTY="$(git status --porcelain --untracked-files=no)"
if [ -n "$DIRTY" ]; then
  fail "tree has tracked changes; commit or stash them first:
$DIRTY" 11
fi
land "tree clean"

# Claim check helper: shared by dry-run, the pre-push check and retry-rebase.
run_claims_check() {
  local when="$1"
  if [ "${HQ_LAND_IGNORE_CLAIMS:-0}" = "1" ]; then
    land "claims override: HQ_LAND_IGNORE_CLAIMS=1 (logged, when=$when)"
    return 0
  fi
  local out rc
  out="$("$CLAIMS" check --base "origin/main" --head "HEAD" 2>&1)"; rc=$?
  if [ "$rc" = "0" ]; then
    land "claims check: no foreign claims on the changed paths (when=$when)"
  elif [ "$rc" = "20" ]; then
    printf '%s\n' "$out" >&2
    fail "another session holds a live claim on a path this branch changes — release it (or HQ_LAND_IGNORE_CLAIMS=1 deliberately)" 20
  else
    printf '%s\n' "$out" >&2
    fail "claims check could not run (exit $rc)" 13
  fi
}

# 2b. WIP markers in the range that is about to land (checked before any mutation)
git rev-parse --verify -q origin/main >/dev/null 2>&1 \
  || fail "origin/main is not available — fetch origin or set the remote first" 13
WIP="$(git log --format=%s "origin/main..HEAD" | grep -iE '\[(wip|partial)\]|unverified' | head -5 || true)"
if [ -n "$WIP" ]; then
  fail "refusing to land unverified commits (deploy gates refuse these too):
$WIP" 14
fi
land "commit subjects clean ($(git rev-list --count origin/main..HEAD) commit(s))"

if [ "$DRY_RUN" = "1" ]; then
  run_claims_check dry-run
  land "dry-run: fetch/rebase/test/push skipped (preflight gates passed)"
  exit 0
fi

# 3. fetch + rebase onto origin/main
if ! timeout 120 git fetch origin; then
  fail "git fetch origin failed — check the remote or the network, then re-run" 13
fi
land "fetched origin"
if ! git rebase origin/main > /dev/null 2>&1; then
  git rebase --abort > /dev/null 2>&1
  fail "rebase onto origin/main conflicted — resolve the conflicts, re-run the test gate, then re-run hq-land.sh" 12
fi
land "rebased onto origin/main ($(git rev-parse --short origin/main))"

# 4. optional test gate
if [ -n "$TEST_CMD" ]; then
  land "test gate: $TEST_CMD"
  if ! bash -c "$TEST_CMD"; then
    fail "test gate failed — the branch does not land" 15
  fi
  land "test gate green"
fi

# 5. claims check on the changed paths (own + expired claims never block)
run_claims_check before-push

# 6. push once (a rejected non-fast-forward is retried after one more rebase)
attempt=1
while :; do
  if git push origin HEAD:main; then
    break
  fi
  attempt=$((attempt + 1))
  if [ $attempt -gt 3 ]; then
    fail "git push origin HEAD:main failed after 3 attempts — check origin/main moved again and re-run" 16
  fi
  land "push attempt $((attempt - 1)) rejected — fetching and rebasing once more"
  git fetch origin || fail "git fetch failed during the push retry" 13
  git rebase origin/main > /dev/null 2>&1 || fail "rebase during the push retry conflicted" 12
  run_claims_check after-retry-rebase
done
land "pushed HEAD:main"

# 7. prove it: HEAD == origin/main after a fetch
timeout 120 git fetch origin || fail "post-push fetch failed" 13
HEAD_SHA="$(git rev-parse HEAD)"
ORIGIN_SHA="$(git rev-parse origin/main)"
if [ "$HEAD_SHA" != "$ORIGIN_SHA" ]; then
  fail "post-push verification failed: HEAD ($HEAD_SHA) != origin/main ($ORIGIN_SHA)" 17
fi
land "verified HEAD == origin/main ($HEAD_SHA)"

# 8. keep the shared checkout current — it is the tree the spoke/harness and builds read
# from, and it was left behind by every hq-land until 2026-12-31 (the 2026-12-31 bulk triage
# landed plan-doc moves and then close_archived_plan refused with "no archived file under
# done/" because the shared checkout still had the old paths). A fast-forward never
# overwrites tracked work: tracked dirt or an untracked collision skips with a loud line.
SHARED_DIR="$(cd "$COMMON_DIR/.." 2>/dev/null && pwd || true)"
THIS_DIR="$(git rev-parse --show-toplevel)"
if [ -n "$SHARED_DIR" ] && [ "$SHARED_DIR" != "$THIS_DIR" ] && [ -e "$SHARED_DIR/.git" ]; then
  SHARED_HEAD="$(git -C "$SHARED_DIR" rev-parse HEAD 2>/dev/null || true)"
  SHARED_DIRTY="$(git -C "$SHARED_DIR" status --porcelain --untracked-files=no 2>/dev/null || true)"
  ORIGIN_NOW="$(git rev-parse origin/main)"
  if [ "$SHARED_HEAD" = "$ORIGIN_NOW" ]; then
    land "shared-checkout=current ($SHARED_DIR)"
  elif [ -n "$SHARED_DIRTY" ]; then
    land "shared-checkout=skipped reason=dirty-tracked ($SHARED_DIR)"
  elif [ -n "$SHARED_HEAD" ] && git -C "$SHARED_DIR" merge-base --is-ancestor "$SHARED_HEAD" origin/main 2>/dev/null; then
    BEHIND="$(git -C "$SHARED_DIR" rev-list --count HEAD..origin/main 2>/dev/null || echo '?')"
    FF_ERR="$(git -C "$SHARED_DIR" merge --ff-only origin/main 2>&1 || true)"
    if [ "$(git -C "$SHARED_DIR" rev-parse HEAD 2>/dev/null)" = "$ORIGIN_NOW" ]; then
      land "shared-checkout=ff $SHARED_DIR (was $BEHIND behind)"
    else
      land "shared-checkout=skipped reason=not-fast-forward behind=$BEHIND ($SHARED_DIR)"
      [ -n "$FF_ERR" ] && printf '%s\n' "$FF_ERR" | tail -3 | sed 's/^/LAND:   /' >&2
    fi
  else
    land "shared-checkout=skipped reason=not-fast-forward ($SHARED_DIR not an ancestor of origin/main)"
  fi
else
  land "shared-checkout=skipped reason=single-worktree"
fi
land "done"
