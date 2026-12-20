#!/usr/bin/env bash
# Agent HQ fast test loop: one build, then test runs without rebuild.
#
# Usage:
#   scripts/test.sh                    build, then run the whole suite
#   scripts/test.sh ExchangeTests      build, then one class (shorthand for
#                                      --filter 'FullyQualifiedName~ExchangeTests')
#   scripts/test.sh 'name~Expiry'      any raw dotnet --filter expression
#   TEST_TIMEOUT=120 scripts/test.sh ExchangeTests   (seconds, default 600)
#
# Logs: build and test output land in <this HQ tree>/.scratch/test-logs
# (disk-backed). Override with AGENTHQ_TEST_LOG_DIR only when that path is
# not tmpfs and is not under the RAM temp mount. TMPDIR is not the log dir;
# a bare mktemp is never used because it follows TMPDIR. At start this
# script prunes that directory: files older than 7 days, then a cap of 20
# files (oldest first). It logs `pruned=N kept=M dir=...` even when N is 0.
#
# Why this shape (see docs/plans/lessons.md): a dotnet build costs ~15 s and a
# `dotnet test` host start ~10 s regardless of test count, so iterating with bare
# `dotnet test` rebuilds and re-hosts every time. Build once here, then every run
# is --no-build. Output goes to a log file, never through a pipe: a crashed
# testhost can orphan the pipe and wedge the terminal for minutes. The CLR
# 0x80131506 first-run-after-build abort documented in AGENTS.md is retried once.
set -uo pipefail
cd "$(dirname "$0")/.."
REPO_ROOT="$(pwd)"

FILTER="${1:-}"
TIMEOUT_SECS="${TEST_TIMEOUT:-600}"

# Resolve a path to an absolute directory path. The directory may not exist yet.
abs_dir() {
  local p="$1"
  if [[ "$p" != /* ]]; then
    p="$REPO_ROOT/$p"
  fi
  mkdir -p "$p" || {
    echo "ERROR: cannot create log dir $p" >&2
    return 1
  }
  (cd "$p" && pwd)
}

# Refuse tmpfs and anything under /tmp. Legion /tmp is RAM.
refuse_if_ram_backed() {
  local dir="$1" fstype
  case "$dir" in
    /tmp|/tmp/*)
      echo "ERROR: log dir $dir is under the RAM temp mount. Use <repo>/.scratch/test-logs or a disk-backed AGENTHQ_TEST_LOG_DIR." >&2
      return 1
      ;;
  esac
  fstype="$(findmnt -n -o FSTYPE -T "$dir" 2>/dev/null || true)"
  if [[ "$fstype" == "tmpfs" ]]; then
    echo "ERROR: log dir $dir is tmpfs (findmnt). Use <repo>/.scratch/test-logs or a disk-backed AGENTHQ_TEST_LOG_DIR." >&2
    return 1
  fi
  return 0
}

# Prune .scratch/test-logs: older than 7 days, then cap 20 files. Logs even when N=0.
prune_test_logs() {
  local dir="$1"
  local pruned=0 kept=0 f
  local -a remaining=()
  shopt -s nullglob
  # Age prune: last modified more than 7 days ago.
  for f in "$dir"/*; do
    [[ -f "$f" ]] || continue
    if [[ -n "$(find "$f" -mtime +7 -print 2>/dev/null)" ]]; then
      rm -f "$f"
      pruned=$((pruned + 1))
    fi
  done
  # Cap 20: delete oldest first.
  remaining=()
  while IFS= read -r f; do
    [[ -n "$f" ]] && remaining+=("$f")
  done < <(find "$dir" -maxdepth 1 -type f -printf '%T@ %p\n' 2>/dev/null | sort -n | awk '{ $1=""; sub(/^ /,""); print }')
  while (( ${#remaining[@]} > 20 )); do
    rm -f "${remaining[0]}"
    pruned=$((pruned + 1))
    remaining=("${remaining[@]:1}")
  done
  kept=${#remaining[@]}
  echo "pruned=$pruned kept=$kept dir=$dir"
}

if [[ -n "${AGENTHQ_TEST_LOG_DIR:-}" ]]; then
  LOG_DIR="$(abs_dir "$AGENTHQ_TEST_LOG_DIR")" || exit 1
  refuse_if_ram_backed "$LOG_DIR" || exit 1
else
  LOG_DIR="$(abs_dir "$REPO_ROOT/.scratch/test-logs")" || exit 1
  refuse_if_ram_backed "$LOG_DIR" || exit 1
fi

prune_test_logs "$LOG_DIR"

# Never bare mktemp (that follows $TMPDIR). Templates stay under LOG_DIR.
BUILD_LOG="$(mktemp "$LOG_DIR/agenthq-build-XXXXXX.log")"
build() {
  dotnet build -v q --nologo >"$BUILD_LOG" 2>&1
  local code=$?
  # The CLR 0x80131506 abort hits the first run after a build as often as the test host;
  # retry the build once for the same reason the test run below is retried.
  if (( code != 0 )) && grep -q "0x80131506" "$BUILD_LOG"; then
    echo "CLR 0x80131506 abort in build (known flake); retrying once" >&2
    dotnet build -v q --nologo >"$BUILD_LOG" 2>&1
    code=$?
  fi
  if (( code != 0 )); then
    echo "--- build failed (log: $BUILD_LOG):" >&2
    tail -40 "$BUILD_LOG" >&2
    return 1
  fi
}
build || exit 1
rm -f "$BUILD_LOG"

ARGS=(test tests/AgentHQ.Tests --no-build --nologo)
if [[ -n "$FILTER" ]]; then
  if [[ "$FILTER" == *"~"* || "$FILTER" == *'|'* ]]; then
    ARGS+=(--filter "$FILTER")
  else
    ARGS+=(--filter "FullyQualifiedName~${FILTER}")
  fi
fi

LOG="$(mktemp "$LOG_DIR/agenthq-test-XXXXXX.log")"
echo "output: $LOG"
run() {
  timeout --kill-after=15 "$TIMEOUT_SECS" dotnet "${ARGS[@]}" >"$LOG" 2>&1
  local code=$?
  if (( code == 124 || code == 137 )); then
    echo "ERROR: test run exceeded ${TIMEOUT_SECS}s and was killed; last output:" >&2
    tail -40 "$LOG" >&2
    return 124
  fi
  if grep -q "0x80131506" "$LOG"; then
    echo "CLR 0x80131506 abort (known first-run flake, AGENTS.md); retrying once" >&2
    timeout --kill-after=15 "$TIMEOUT_SECS" dotnet "${ARGS[@]}" >"$LOG" 2>&1
    return $?
  fi
  return "$code"
}

run
code=$?
if (( code != 0 )); then
  echo "--- failed; last 80 lines (full log: $LOG):" >&2
  tail -80 "$LOG" >&2
else
  grep -E "passed!|Failed|error" "$LOG" | tail -5 || true
  rm -f "$LOG"
fi
exit "$code"
