#!/usr/bin/env bash
# hq-prepush-hook.sh — the pre-push guard (agent-hq-collision-guards R3). Installed by
# scripts/hq-install-hooks.sh; an ordinary `git push` to main cannot quietly land while
# another session holds a live claim on a changed path.
#
# stdin (git pre-push contract): "<local_ref> <local_sha> <remote_ref> <remote_sha>" lines.
# Only pushes TO refs/heads/main are guarded — branch pushes are coordination, not landing.
# Override: HQ_LAND_IGNORE_CLAIMS=1 (logged on the hook output). Deleting the hook (or
# scripts/hq-install-hooks.sh --uninstall) removes the guard entirely.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CLAIMS="$SCRIPT_DIR/hq-claims.sh"

blocked=0
while read -r local_ref local_sha remote_ref remote_sha; do
  [ -n "${local_ref:-}" ] || continue
  [ "$remote_ref" = "refs/heads/main" ] || continue
  # A deleted ref (zeros) or a new branch has no range to check.
  case "$remote_sha" in
    0000000000000000000000000000000000000000) continue ;;
  esac
  if [ "${HQ_LAND_IGNORE_CLAIMS:-0}" = "1" ]; then
    echo "hq-prepush: claims override HQ_LAND_IGNORE_CLAIMS=1 (logged)" >&2
    continue
  fi
  if ! "$CLAIMS" check --base "$remote_sha" --head "$local_sha"; then
    echo "hq-prepush: REFUSED — foreign claims hold paths in $remote_sha..$local_sha" \
         "(release them, push the branch instead of main, or override deliberately)" >&2
    blocked=1
  fi
done

exit $blocked
