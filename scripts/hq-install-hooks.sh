#!/usr/bin/env bash
# hq-install-hooks.sh — install (or remove) the agent-hq pre-push guard (R3).
#
#   scripts/hq-install-hooks.sh              install into this clone's common hooks dir
#   scripts/hq-install-hooks.sh --uninstall  remove the guard, keep everything else
#   scripts/hq-install-hooks.sh --help       show this message
#
# The hook lives in the git COMMON dir's hooks/ (shared by every worktree of this clone) and
# only ever calls scripts/hq-prepush-hook.sh from the repo it was installed from. Idempotent:
# re-running replaces the guard hook in place. An existing NON-guard hook is never touched —
# the installer refuses and says so.
set -uo pipefail

MARKER="# agent-hq pre-push guard"

if [ "${1:-}" = "--help" ] || [ "${1:-}" = "-h" ]; then
  sed -n '2,14p' "$0" | sed 's/^# \{0,1\}//'
  exit 0
fi

# --uninstall is honoured before the repository check so it can explain itself anywhere.
if [ "${1:-}" = "--uninstall" ]; then
  common="$(git rev-parse --path-format=absolute --git-common-dir 2>/dev/null)" || {
    echo "not inside a git repository — nothing to uninstall" >&2; exit 4; }
  hook="$common/hooks/pre-push"
  if [ -f "$hook" ] && grep -qF "$MARKER" "$hook"; then
    rm -f "$hook"
    echo "hq-hooks: removed $hook"
  elif [ -f "$hook" ]; then
    echo "hq-hooks: existing pre-push hook at $hook is not the agent-hq guard — left alone"
  else
    echo "hq-hooks: no agent-hq pre-push guard at $hook"
  fi
  exit 0
fi

root="$(git rev-parse --show-toplevel 2>/dev/null)" || {
  echo "not inside a git repository" >&2; exit 4; }
common="$(git rev-parse --path-format=absolute --git-common-dir 2>/dev/null)" || {
  echo "not inside a git repository" >&2; exit 4; }
hook_dir="$common/hooks"
hook="$hook_dir/pre-push"
mkdir -p "$hook_dir"

if [ -f "$hook" ] && ! grep -qF "$MARKER" "$hook"; then
  echo "hq-hooks: refusing to overwrite an existing pre-push hook at $hook" >&2
  echo "  (review it, merge the guard call in manually, or remove it first)" >&2
  exit 1
fi

# Resolve the guard script at PUSH time from the pushing worktree, with the installing
# checkout's root as a fallback (a worktree whose branch predates the script still uses it).
cat > "$hook" <<EOF
$MARKER (installed by scripts/hq-install-hooks.sh)
_repo_root="\$(git rev-parse --show-toplevel 2>/dev/null || true)"
if [ -z "\$_repo_root" ] || [ ! -x "\$_repo_root/scripts/hq-prepush-hook.sh" ]; then
  _repo_root="$root"
fi
exec "\$_repo_root/scripts/hq-prepush-hook.sh" "\$@"
EOF
chmod +x "$hook"
echo "hq-hooks: installed the pre-push guard at $hook"
echo "hq-hooks: override with HQ_LAND_IGNORE_CLAIMS=1 (logged); remove with --uninstall"
