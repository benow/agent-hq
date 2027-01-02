#!/usr/bin/env bash
# Idempotent ZCode-side installation: receipt-led /plan command pack, legacy
# UserPromptSubmit hook removal, AGENTS.md section.
# Usage: scripts/install-zcode-integration.sh [--repo DIR] [--port N]
# (--port is accepted for compatibility; the installer no longer writes a hook.)
set -euo pipefail
cd "$(dirname "$0")/.."
exec dotnet run --project src/AgentHQ.Api -c Release -- install-zcode "$@"
