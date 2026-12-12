#!/usr/bin/env bash
# Persistent inotify budget raise for the Agent HQ dev machine (run with sudo).
#
# Why: every Agent HQ host opens watchers per repository plus the ZCode DB watcher, and the
# test suite boots the real composition per fixture class — a session with scratch servers
# and the deployed hub can hold 150+ instances against the kernel's default budget of 128
# (measured 2026-12-12: 164 in use). When the budget is exhausted, watcher setup fails and
# test hosts wedge (docs/plans/lessons.md, 2026-11-16 entry).
#
# What it does: drops a sysctl.d file (survives reboot, applies on every boot) and applies
# the values to the running kernel immediately. Idempotent — safe to run repeatedly.
#
# Usage: sudo scripts/dev-inotify-budget.sh
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
  echo "run with sudo: sudo scripts/dev-inotify-budget.sh" >&2
  exit 1
fi

INSTANCES=1024
WATCHES=1048576   # 2x the default 524288: one worktree tree can hold thousands of dirs
CONF=/etc/sysctl.d/90-agenthq-inotify.conf

cat > "$CONF" <<EOF
# Agent HQ dev machine (scripts/dev-inotify-budget.sh): the test suite boots real
# watcher-heavy hosts per fixture class and shares the per-UID budget with every
# other session and server on this machine. Defaults (128 / 524288) are desktop-scale.
fs.inotify.max_user_instances=$INSTANCES
fs.inotify.max_user_watches=$WATCHES
EOF

sysctl -p "$CONF"

echo "applied and persistent via $CONF:"
sysctl fs.inotify.max_user_instances fs.inotify.max_user_watches
