#!/usr/bin/env bash
# hq-claims.sh — file claims for agent-hq contributors (agent-hq-collision-guards R3).
#
# Plain shell + git, no harness API: any agent (DSH, Cursor, GLM, a human) can claim the
# paths it is about to edit so a parallel agent sees it before they collide. The store is
# shared across every worktree of the repo clone via the git COMMON dir (never tracked,
# never in the worktree); override with HQ_CLAIMS_FILE. Paths are repo-relative; a claim
# on a file or directory prefix overlaps every path inside it (same rule as NASTV owners).
#
# Verbs:
#   hq-claims.sh claim <path>...     take/refresh a claim (first writer wins: refused while
#                                    another session holds a live overlapping claim, allowed
#                                    when the claim is yours or expired)
#   hq-claims.sh release <path>...   drop your claim (or an expired one); a foreign live
#                                    claim is refused — the holder releases it
#   hq-claims.sh list [--all]        your active claims, or every claim with --all
#   hq-claims.sh who <path>...       holder per path (free | expired | <session>)
#   hq-claims.sh check --base <ref> --head <ref>
#                                    refuse (exit 20) when a changed path carries an active
#                                    FOREIGN claim — used by hq-land.sh and the pre-push guard
#
# Identity: --session > $HQ_SESSION_ID > git user.email, so a default install still records
# who claimed. TTL: $HQ_CLAIM_TTL_MINUTES (default 30) at claim time; a claim past its
# expiresAt is expired — claimable and releasable by anyone.
# Exit codes: 0 ok · 1 usage · 2 claim refused (foreign live claim) · 3 release refused ·
# 4 store/git error · 20 check found foreign claims (payload on stdout).
set -uo pipefail

TTL_MINUTES_DEFAULT=30
SESSION_ARG=""

usage() {
  cat <<'EOF'
hq-claims.sh — file claims shared across every worktree of this repo clone.

Usage:
  hq-claims.sh [--session <id>] claim <path>...
  hq-claims.sh [--session <id>] release <path>...
  hq-claims.sh [--session <id>] list [--all]
  hq-claims.sh [--session <id>] who <path>...
  hq-claims.sh [--session <id>] check --base <ref> --head <ref>

Paths are repo-relative file or directory prefixes. Store: <git-common-dir>/hq-claims.json
(override HQ_CLAIMS_FILE). Claims expire after $HQ_CLAIM_TTL_MINUTES (default 30).
Identity: --session > $HQ_SESSION_ID > git user.email > git user.name.
Exit codes: 0 ok · 1 usage · 2 claim refused · 3 release refused · 4 store/git error ·
20 foreign claim(s) found by check.
EOF
  exit 1
}

die() { echo "ERROR: $*" >&2; exit 4; }

# ---- identity + store ----

session_id() {
  if [ -n "$SESSION_ARG" ]; then
    printf '%s' "$SESSION_ARG"
    return
  fi
  if [ -n "${HQ_SESSION_ID:-}" ]; then
    printf '%s' "$HQ_SESSION_ID"
    return
  fi
  local git_id
  git_id="$(git config user.email 2>/dev/null || true)"
  [ -z "$git_id" ] && git_id="$(git config user.name 2>/dev/null || true)"
  [ -z "$git_id" ] && git_id="unknown-session"
  printf '%s' "$git_id"
}

store_path() {
  if [ -n "${HQ_CLAIMS_FILE:-}" ]; then
    printf '%s' "$HQ_CLAIMS_FILE"
    return
  fi
  local common
  common="$(git rev-parse --git-common-dir 2>/dev/null)" || die "not inside a git repository"
  # A bare repo's common dir is the repo itself; a worktree's is absolute or relative.
  common="$(cd "$common" && pwd)" || die "cannot resolve git common dir"
  printf '%s/hq-claims.json' "$common"
}

# Repo-relative, forward-slash path; rejects absolute paths and '..' segments.
normalize_path() {
  local raw="$1" p
  p="${raw//\\//}"
  while [ "${p#./}" != "$p" ]; do p="${p#./}"; done
  while [ "${p%/}" != "$p" ] && [ "$p" != "/" ]; do p="${p%/}"; done
  p="$(printf '%s' "$p" | sed 's#//*#/#g')"
  case "$p" in
    ""|".") echo "claim path is empty" >&2; return 1 ;;
    -*|,*|*\"*|*$'\n'*|*$'\r'*)
      echo "'$raw' is not a valid claim path (flags/quotes/newlines are refused)" >&2; return 1 ;;
    /*|*:*) echo "'$raw' must be repo-relative (no leading '/' or drive prefix)" >&2; return 1 ;;
  esac
  case "/$p/" in
    */../*) echo "'$raw' must not contain '..'" >&2; return 1 ;;
  esac
  printf '%s' "$p"
}

validate_session() {
  case "$1" in
    ""|*'"'*|*'\'*|*$'\n'*|*$'\r'*) echo "invalid session id '$1'" >&2; return 1 ;;
  esac
  return 0
}

now_epoch() { date +%s; }

# Reads the store file; missing/corrupt store is treated as empty (a corrupt store must not
# wedge every claim forever — write_store rewrites it cleanly on the next mutation).
load_store() {
  if [ -f "$STORE" ]; then
    cat "$STORE"
  else
    printf '{"version":1,"claims":[]}'
  fi
}

records_all() {
  load_store | grep -o '{"path":"[^"]*","session":"[^"]*"[^}]*}' || true
}

record_field() {
  printf '%s' "$1" | grep -o "\"$2\":\([^,}]*\)" | head -1 | sed "s/\"$2\"://; s/\"//g"
}

# One path prefix overlaps another when equal or one is a directory ancestor of the other.
overlaps() {
  [ "$1" = "$2" ] && return 0
  case "$1" in "$2"/*) return 0 ;; esac
  case "$2" in "$1"/*) return 0 ;; esac
  return 1
}

write_store() {
  local tmp="$STORE.tmp.$$"
  mkdir -p "$(dirname "$STORE")" || die "cannot create claims store directory"
  {
    printf '{"version":1,"claims":['
    local first=1 rec
    for rec in "$@"; do
      [ $first -eq 1 ] || printf ','
      first=0
      printf '%s' "$rec"
    done
    printf ']}\n'
  } > "$tmp" && mv "$tmp" "$STORE" || die "cannot write claims store $STORE"
}

expired() { [ "$2" -lt "$1" ]; } # expired <now> <expiresAt>

ttl_seconds() {
  local minutes="${HQ_CLAIM_TTL_MINUTES:-$TTL_MINUTES_DEFAULT}"
  case "$minutes" in
    ''|*[!0-9]*) echo "HQ_CLAIM_TTL_MINUTES must be a non-negative integer (got '$minutes')" >&2; exit 1 ;;
  esac
  echo $(( minutes * 60 ))
}

# ---- verbs ----

cmd_claim() {
  local paths=() arg
  while [ $# -gt 0 ]; do
    case "$1" in
      --session|-s) SESSION_ARG="${2:-}"; shift 2 ;;
      -*) usage ;;
      *) paths+=("$1"); shift ;;
    esac
  done
  [ ${#paths[@]} -ge 1 ] || usage
  local session now ttl path rec holder expires held
  session="$(session_id)"
  validate_session "$session" || exit 1
  now="$(now_epoch)"
  ttl="$(ttl_seconds)"
  for raw in "${paths[@]}"; do
    path="$(normalize_path "$raw")" || exit 1
    # First writer wins: any fresh claim overlapping this path blocks a different session.
    local blocker="" r oholder oexpires
    while IFS= read -r r; do
      [ -z "$r" ] && continue
      oholder="$(record_field "$r" session)"
      oexpires="$(record_field "$r" expiresAt)"
      [ "$oholder" = "$session" ] && continue
      if ! expired "$now" "$oexpires"; then
        blocker="$r"
        break
      fi
    done < <(records_all | while IFS= read -r r; do
      [ -z "$r" ] && continue
      local op; op="$(record_field "$r" path)"
      if overlaps "$op" "$path"; then printf '%s\n' "$r"; fi
    done)
    if [ -n "$blocker" ]; then
      holder="$(record_field "$blocker" session)"
      expires="$(record_field "$blocker" expiresAt)"
      local claimed_path; claimed_path="$(record_field "$blocker" path)"
      echo "REFUSED: '$path' overlaps '$claimed_path' claimed by '$holder' (expires epoch $expires; " \
           "release with: scripts/hq-claims.sh release '$claimed_path' --session '$holder')" >&2
      exit 2
    fi
    # Drop overlapping own/expired entries, then append the fresh claim.
    local kept=() rr op
    while IFS= read -r rr; do
      [ -z "$rr" ] && continue
      op="$(record_field "$rr" path)"
      if overlaps "$op" "$path"; then
        oholder="$(record_field "$rr" session)"
        oexpires="$(record_field "$rr" expiresAt)"
        if [ "$oholder" != "$session" ] && expired "$now" "$oexpires"; then
          echo "took over an expired claim on '$op' (was '$oholder')" >&2
        fi
        continue
      fi
      kept+=("$rr")
    done < <(records_all)
    held="$now"
    expires=$(( now + ttl ))
    kept+=("{\"path\":\"$path\",\"session\":\"$session\",\"heldAt\":$held,\"expiresAt\":$expires,\"host\":\"$(hostname)\",\"pid\":$$}")
    write_store "${kept[@]}"
    echo "CLAIMED: '$path' by '$session' until epoch $expires ($(( ttl / 60 )) min)"
  done
}

cmd_release() {
  local paths=() arg
  while [ $# -gt 0 ]; do
    case "$1" in
      --session|-s) SESSION_ARG="${2:-}"; shift 2 ;;
      -*) usage ;;
      *) paths+=("$1"); shift ;;
    esac
  done
  [ ${#paths[@]} -ge 1 ] || usage
  local session now raw path rec holder expires
  session="$(session_id)"
  validate_session "$session" || exit 1
  now="$(now_epoch)"
  for raw in "${paths[@]}"; do
    path="$(normalize_path "$raw")" || exit 1
    rec=""
    local rr op
    while IFS= read -r rr; do
      [ -z "$rr" ] && continue
      op="$(record_field "$rr" path)"
      if [ "$op" = "$path" ]; then rec="$rr"; break; fi
    done < <(records_all)
    if [ -z "$rec" ]; then
      echo "nothing to release: no claim on '$path'" >&2
      continue
    fi
    holder="$(record_field "$rec" session)"
    expires="$(record_field "$rec" expiresAt)"
    if [ "$holder" != "$session" ] && ! expired "$now" "$expires"; then
      echo "REFUSED: '$path' is claimed live by '$holder' — the holder releases it " \
           "(scripts/hq-claims.sh release '$path' --session '$holder')" >&2
      exit 3
    fi
    local kept=() r
    while IFS= read -r r; do
      [ -z "$r" ] && continue
      op="$(record_field "$r" path)"
      [ "$op" = "$path" ] && continue
      kept+=("$r")
    done < <(records_all)
    write_store "${kept[@]}"
    [ "$holder" = "$session" ] \
      && echo "RELEASED: '$path' (was '$session')" \
      || echo "RELEASED: '$path' (expired claim of '$holder')"
  done
}

cmd_list() {
  local all=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --all) all=1; shift ;;
      --session|-s) SESSION_ARG="${2:-}"; shift 2 ;;
      *) usage ;;
    esac
  done
  local session now rec holder held expires state path
  session="$(session_id)"
  now="$(now_epoch)"
  local printed=0
  while IFS= read -r rec; do
    [ -z "$rec" ] && continue
    holder="$(record_field "$rec" session)"
    held="$(record_field "$rec" heldAt)"
    expires="$(record_field "$rec" expiresAt)"
    path="$(record_field "$rec" path)"
    if expired "$now" "$expires"; then state="expired"; else state="active"; fi
    if [ $all -eq 0 ] && { [ "$holder" != "$session" ] || [ "$state" = "expired" ]; }; then
      continue
    fi
    printf '%s\t%s\t%s\theld %s\tpath %s\n' "$state" "$holder" "$expires" "$held" "$path"
    printed=$((printed + 1))
  done < <(records_all)
  [ $printed -eq 0 ] && echo "no $([ $all -eq 1 ] && echo claims || echo "active claims for '$session'")"
  return 0
}

cmd_who() {
  local paths=() arg
  while [ $# -gt 0 ]; do
    case "$1" in
      --session|-s) SESSION_ARG="${2:-}"; shift 2 ;;
      -*) usage ;;
      *) paths+=("$1"); shift ;;
    esac
  done
  [ ${#paths[@]} -ge 1 ] || usage
  local now raw path rec holder expires best path_len best_len best_expired
  now="$(now_epoch)"
  for raw in "${paths[@]}"; do
    path="$(normalize_path "$raw")" || exit 1
    best=""; best_len=-1; best_expired=""
    local r op
    while IFS= read -r r; do
      [ -z "$r" ] && continue
      op="$(record_field "$r" path)"
      overlaps "$op" "$path" || continue
      path_len=${#op}
      holder="$(record_field "$r" session)"
      expires="$(record_field "$r" expiresAt)"
      if expired "$now" "$expires"; then
        if [ -z "$best" ] && [ "$path_len" -gt "$best_len" ]; then
          best="$r"; best_len=$path_len; best_expired="yes"
        fi
      else
        if [ -z "$best" ] || [ "$best_expired" = "yes" ] || [ "$path_len" -gt "$best_len" ]; then
          best="$r"; best_len=$path_len; best_expired="no"
        fi
      fi
    done < <(records_all)
    if [ -z "$best" ]; then
      echo "$path free"
      continue
    fi
    holder="$(record_field "$best" session)"
    expires="$(record_field "$best" expiresAt)"
    op="$(record_field "$best" path)"
    if [ "$best_expired" = "yes" ]; then
      echo "$path expired ($holder on '$op', epoch $expires)"
    else
      echo "$path $holder (on '$op', until epoch $expires)"
    fi
  done
}

# check --base <ref> --head <ref>: every path changed between base and head that carries an
# ACTIVE FOREIGN claim is printed; exit 20 when any exist. Used by hq-land.sh and the
# pre-push guard, and standalone before pushing.
cmd_check() {
  local base="" head_ref=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --base) base="${2:-}"; shift 2 ;;
      --head) head_ref="${2:-}"; shift 2 ;;
      --session|-s) SESSION_ARG="${2:-}"; shift 2 ;;
      *) usage ;;
    esac
  done
  [ -n "$base" ] && [ -n "$head_ref" ] || usage
  local session now conflicts="" bad=0 key=""
  session="$(session_id)"
  validate_session "$session" || exit 1
  now="$(now_epoch)"
  local changed
  changed="$(git diff --name-only --diff-filter=ACMR "$base" "$head_ref" 2>/dev/null)" || die "git diff $base $head_ref failed"
  while IFS= read -r path; do
    [ -z "$path" ] && continue
    local r holder expires op reported=""
    while IFS= read -r r; do
      [ -z "$r" ] && continue
      op="$(record_field "$r" path)"
      overlaps "$op" "$path" || continue
      holder="$(record_field "$r" session)"
      expires="$(record_field "$r" expiresAt)"
      expired "$now" "$expires" && continue
      [ "$holder" = "$session" ] && continue
      key="$op"$'\t'"$holder"$'\t'"$expires"$'\t'"$path"
      case "$conflicts" in
        *"$key"$'\n'*) continue ;;
      esac
      conflicts+="$key"$'\n'
      bad=$((bad + 1))
    done < <(records_all)
  done <<< "$changed"
  if [ "$bad" -gt 0 ]; then
    printf 'FOREIGN CLAIMS on paths this push touches (release first; HQ_LAND_IGNORE_CLAIMS=1 overrides):\n'
    printf '%s' "$conflicts" | while IFS=$'\t' read -r op h e p; do
      [ -z "$op" ] && continue
      printf '  %s — claimed path %s held by %s until epoch %s (scripts/hq-claims.sh release "%s" --session "%s")\n' "$p" "$op" "$h" "$e" "$op" "$h"
    done
    exit 20
  fi
  echo "claims check: no foreign claims on the changed paths"
}

# Global --session may precede any verb.
if [ "${1:-}" = "--session" ] || [ "${1:-}" = "-s" ]; then
  SESSION_ARG="${2:-}"
  shift 2 || true
fi

STORE="$(store_path)" || exit 4
mkdir -p "$(dirname "$STORE")" || die "cannot create claims store directory"
if command -v flock >/dev/null 2>&1; then
  exec 9>"$STORE.lock" || die "cannot open claims lock"
  flock 9 || die "cannot lock claims store"
fi

cmd="${1:-}"
[ -n "$cmd" ] || usage
shift
case "$cmd" in
  claim)   cmd_claim "$@" ;;
  release) cmd_release "$@" ;;
  list)    cmd_list "$@" ;;
  who)     cmd_who "$@" ;;
  check)   cmd_check "$@" ;;
  -h|--help|help) usage ;;
  *) usage ;;
esac
