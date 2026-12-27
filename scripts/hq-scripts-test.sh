#!/usr/bin/env bash
# hq-scripts-test.sh — offline acceptance tests for the agent-hq claim/land/hook scripts
# (agent-hq-collision-guards R3). Plain bash + git; every remote is a throwaway local bare
# repo under .scratch/ — nothing touches the real origin and no network is used.
#
# Run: scripts/hq-scripts-test.sh
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
CLAIMS="$ROOT/scripts/hq-claims.sh"
LAND="$ROOT/scripts/hq-land.sh"
PREPUSH="$ROOT/scripts/hq-prepush-hook.sh"
HOOKS="$ROOT/scripts/hq-install-hooks.sh"

SCRATCH="$ROOT/.scratch/hq-script-tests.$$"
cleanup() { rm -rf "$SCRATCH"; }
trap cleanup EXIT
mkdir -p "$SCRATCH"

# Isolated git config; block non-file transports so a test can never reach a real remote.
export GIT_CONFIG_GLOBAL="$SCRATCH/gitconfig"
export GIT_CONFIG_NOSYSTEM=1
export GIT_TERMINAL_PROMPT=0
export GIT_ALLOW_PROTOCOL=file
git config --file "$GIT_CONFIG_GLOBAL" user.email test@example.invalid
git config --file "$GIT_CONFIG_GLOBAL" user.name "HQ Script Test"
unset HQ_CLAIMS_FILE HQ_SESSION_ID HQ_LAND_IGNORE_CLAIMS HQ_LAND_ALLOW_NON_WORKTREE \
  HQ_CLAIM_TTL_MINUTES GIT_DIR GIT_WORK_TREE

PASS=0
FAIL=0
ok()   { PASS=$((PASS + 1)); printf 'PASS  %s\n' "$1"; }
bad()  { FAIL=$((FAIL + 1)); printf 'FAIL  %s\n' "$1"; [ -n "${2:-}" ] && printf '%s\n' "$2" | sed 's/^/      /'; }
assert_eq() { # assert_eq <name> <actual> <expected>
  if [ "$2" = "$3" ]; then ok "$1"; else bad "$1" "expected: $3
actual:   $2"; fi
}
assert_contains() { # assert_contains <name> <haystack> <needle>
  case "$2" in *"$3"*) ok "$1" ;; *) bad "$1" "missing: $3
in: $2" ;; esac
}

make_fixture() { # make_fixture <name> — sets <name>_BARE, <name>_REPO, <name>_WT
  local prefix="$1"
  local root="$SCRATCH/$prefix"
  local bare="$root/origin.git" repo="$root/repo" wt="$root/wt"
  mkdir -p "$root"
  git init --bare -b main -q "$bare"
  git init -b main -q "$repo"
  mkdir -p "$repo/src" "$repo/scripts"
  cp "$ROOT/scripts/hq-claims.sh" "$ROOT/scripts/hq-prepush-hook.sh" \
     "$ROOT/scripts/hq-land.sh" "$ROOT/scripts/hq-install-hooks.sh" "$repo/scripts/"
  chmod +x "$repo/scripts/"*.sh
  printf 'base\n' > "$repo/src/a.txt"
  printf 'base b\n' > "$repo/src/b.txt"
  git -C "$repo" add src/a.txt src/b.txt scripts
  git -C "$repo" commit -q -m "base"
  git -C "$repo" remote add origin "$bare"
  git -C "$repo" push -q -u origin main
  git -C "$repo" fetch -q origin
  git -C "$repo" worktree add -q -b "zcode/$prefix" "$wt" main
  eval "${prefix}_BARE=\"\$bare\" ${prefix}_REPO=\"\$repo\" ${prefix}_WT=\"\$wt\""
}

# ============================================================================
# hq-claims.sh
# ============================================================================
make_fixture CLAIMS
C_REPO="$CLAIMS_REPO"; C_WT="$CLAIMS_WT"
C_WT2="$SCRATCH/CLAIMS/wt2"
git -C "$C_REPO" worktree add -q -b zcode/CLAIMS2 "$C_WT2" main

# claim/list/who + store in the git common dir (not the worktree)
out=$(cd "$C_WT" && HQ_SESSION_ID=env-ses bash "$CLAIMS" claim src/a.txt 2>&1); rc=$?
assert_eq "claims: claim exits 0" "$rc" "0"
assert_contains "claims: claim confirms holder" "$out" "env-ses"
assert_eq "claims: store lives in git common dir" "$([ -f "$C_REPO/.git/hq-claims.json" ] && echo yes || echo no)" "yes"
assert_eq "claims: store not tracked in worktree" "$([ -e "$C_WT/hq-claims.json" ] && echo yes || echo no)" "no"

out=$(cd "$C_WT" && HQ_SESSION_ID=env-ses bash "$CLAIMS" who src/a.txt)
assert_contains "claims: who names holder" "$out" "env-ses"
out=$(cd "$C_WT" && HQ_SESSION_ID=env-ses bash "$CLAIMS" list)
assert_contains "claims: list shows own active claim" "$out" "src/a.txt"
out=$(cd "$C_WT" && HQ_SESSION_ID=someone-else bash "$CLAIMS" list)
assert_contains "claims: list hides other session's claims by default" "$out" "no active claims"
out=$(cd "$C_WT" && HQ_SESSION_ID=someone-else bash "$CLAIMS" list --all)
assert_contains "claims: list --all shows every claim" "$out" "env-ses"

# first writer wins: foreign live claim refused naming holder
out=$(cd "$C_WT" && HQ_SESSION_ID=other-ses bash "$CLAIMS" claim src/a.txt 2>&1); rc=$?
assert_eq "claims: foreign claim refused (exit 2)" "$rc" "2"
assert_contains "claims: refusal names holder" "$out" "env-ses"
assert_contains "claims: refusal names release command" "$out" "scripts/hq-claims.sh release"

# prefix overlap: a directory claim blocks a child path (and vice versa)
(cd "$C_WT" && HQ_SESSION_ID=dir-holder bash "$CLAIMS" claim src/sub >/dev/null 2>&1)
out=$(cd "$C_WT" && HQ_SESSION_ID=child-holder bash "$CLAIMS" claim src/sub/file.txt 2>&1); rc=$?
assert_eq "claims: directory prefix overlap refused (exit 2)" "$rc" "2"
assert_contains "claims: prefix refusal names path holder" "$out" "dir-holder"
(cd "$C_WT" && HQ_SESSION_ID=dir-holder bash "$CLAIMS" release src/sub >/dev/null 2>&1)

# session id from --session overrides env; git user fallback works too (checked via who)
out=$(cd "$C_WT" && HQ_SESSION_ID=env-ses bash "$CLAIMS" claim --session arg-ses src/b.txt 2>&1); rc=$?
assert_eq "claims: claim with --session exits 0" "$rc" "0"
out=$(cd "$C_WT" && bash "$CLAIMS" who src/b.txt)
assert_contains "claims: --session identity recorded" "$out" "arg-ses"
out=$(cd "$C_WT" && bash "$CLAIMS" claim src/gitid.txt 2>&1); rc=$?
assert_eq "claims: git-user fallback claim exits 0" "$rc" "0"
out=$(cd "$C_WT" && bash "$CLAIMS" who src/gitid.txt)
assert_contains "claims: git user email recorded" "$out" "test@example.invalid"

# release: foreign live refused, holder succeeds, then who says free
out=$(cd "$C_WT" && HQ_SESSION_ID=other-ses bash "$CLAIMS" release src/b.txt 2>&1); rc=$?
assert_eq "claims: foreign release refused (exit 3)" "$rc" "3"
assert_contains "claims: release refusal names holder" "$out" "arg-ses"
out=$(cd "$C_WT" && bash "$CLAIMS" release --session arg-ses src/b.txt 2>&1); rc=$?
assert_eq "claims: holder release exits 0" "$rc" "0"
out=$(cd "$C_WT" && bash "$CLAIMS" who src/b.txt)
assert_contains "claims: released path is free" "$out" "free"

# shared store across worktrees via git common dir
(cd "$C_WT" && HQ_SESSION_ID=shared-ses bash "$CLAIMS" claim src/shared.txt >/dev/null 2>&1)
out=$(cd "$C_WT2" && bash "$CLAIMS" who src/shared.txt)
assert_contains "claims: second worktree sees the shared claim" "$out" "shared-ses"
out=$(cd "$C_WT2" && HQ_SESSION_ID=intruder bash "$CLAIMS" claim src/shared.txt 2>&1); rc=$?
assert_eq "claims: second worktree refused foreign live claim" "$rc" "2"

# TTL expiry: expired claim is reported expired, claimable and releasable by anyone
(cd "$C_WT" && HQ_SESSION_ID=ttl-holder HQ_CLAIM_TTL_MINUTES=0 bash "$CLAIMS" claim src/ttl.txt >/dev/null 2>&1)
sleep 1
out=$(cd "$C_WT" && bash "$CLAIMS" who src/ttl.txt)
assert_contains "claims: TTL-expired claim reported expired" "$out" "expired"
out=$(cd "$C_WT" && HQ_SESSION_ID=taker bash "$CLAIMS" claim src/ttl.txt 2>&1); rc=$?
assert_eq "claims: expired claim can be taken over" "$rc" "0"
assert_contains "claims: takeover names previous holder" "$out" "ttl-holder"
out=$(cd "$C_WT" && bash "$CLAIMS" who src/ttl.txt)
assert_contains "claims: new holder owns expired path" "$out" "taker"

# ============================================================================
# hq-land.sh — throwaway local bare remote, gates + actual local landing
# ============================================================================
make_fixture LAND
L_REPO="$LAND_REPO"; L_WT="$LAND_WT"; L_BARE="$LAND_BARE"
L_BASE=$(git -C "$L_REPO" rev-parse HEAD)

# not-workspace refusal
out=$(cd "$L_REPO" && bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: shared checkout refused (exit 10)" "$rc" "10"
assert_contains "land: refusal explains worktree requirement" "$out" "not a workspace worktree"

# dirty tree — unstaged and staged-only both refused
printf 'changed\n' > "$L_WT/src/a.txt"
out=$(cd "$L_WT" && bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: unstaged dirty tree refused (exit 11)" "$rc" "11"
git -C "$L_WT" add src/a.txt
out=$(cd "$L_WT" && bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: staged-only dirty tree refused (exit 11)" "$rc" "11"
git -C "$L_WT" reset -q --hard HEAD

# WIP marker refusal
printf 'wip\n' > "$L_WT/src/a.txt"
git -C "$L_WT" add src/a.txt
git -C "$L_WT" commit -q -m "[WIP] half done"
out=$(cd "$L_WT" && bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: WIP subject refused (exit 14)" "$rc" "14"
assert_contains "land: WIP refusal names subject" "$out" "[WIP] half done"
git -C "$L_WT" reset -q --hard HEAD^

# foreign claim refusal naming holder; pass after release; dry-run does not push
printf 'ready\n' > "$L_WT/src/a.txt"
git -C "$L_WT" add src/a.txt
git -C "$L_WT" commit -q -m "prepare landing"
(cd "$L_REPO" && HQ_SESSION_ID=holder-x bash "$CLAIMS" claim src/a.txt >/dev/null 2>&1)
out=$(cd "$L_WT" && HQ_SESSION_ID=lander bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: foreign claim refused (exit 20)" "$rc" "20"
assert_contains "land: foreign-claim refusal names holder" "$out" "holder-x"
assert_contains "land: foreign-claim refusal gives release command" "$out" "scripts/hq-claims.sh release"
assert_eq "land: dry-run did not push" "$(git -C "$L_BARE" rev-parse main)" "$L_BASE"

(cd "$L_REPO" && HQ_SESSION_ID=holder-x bash "$CLAIMS" release src/a.txt >/dev/null 2>&1)
out=$(cd "$L_WT" && HQ_SESSION_ID=lander bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: dry-run passes after release" "$rc" "0"
assert_contains "land: dry-run reports gates passed" "$out" "preflight gates passed"
assert_eq "land: dry-run still did not push" "$(git -C "$L_BARE" rev-parse main)" "$L_BASE"

# actual landing to the local bare remote, proving HEAD == origin/main
out=$(cd "$L_WT" && HQ_SESSION_ID=lander bash "$LAND" 2>&1); rc=$?
assert_eq "land: lands to local bare remote (exit 0)" "$rc" "0"
assert_contains "land: logs verified HEAD == origin/main" "$out" "verified HEAD == origin/main"
assert_eq "land: bare main advanced to HEAD" "$(git -C "$L_BARE" rev-parse main)" "$(git -C "$L_WT" rev-parse HEAD)"

# override is logged (dry-run), never silently swallowed
printf 'override change\n' > "$L_WT/src/a.txt"
git -C "$L_WT" add src/a.txt
git -C "$L_WT" commit -q -m "another change"
git -C "$L_WT" fetch -q origin
(cd "$L_REPO" && HQ_SESSION_ID=holder-y bash "$CLAIMS" claim src/a.txt >/dev/null 2>&1)
out=$(cd "$L_WT" && HQ_SESSION_ID=lander HQ_LAND_IGNORE_CLAIMS=1 bash "$LAND" --dry-run 2>&1); rc=$?
assert_eq "land: HQ_LAND_IGNORE_CLAIMS=1 overrides foreign claim" "$rc" "0"
assert_contains "land: override is logged" "$out" "HQ_LAND_IGNORE_CLAIMS=1 (logged"
(cd "$L_REPO" && HQ_SESSION_ID=holder-y bash "$CLAIMS" release src/a.txt >/dev/null 2>&1)

# ============================================================================
# hook installer + pre-push guard
# ============================================================================
make_fixture HOOKS
H_REPO="$HOOKS_REPO"; H_WT="$HOOKS_WT"; H_BARE="$HOOKS_BARE"
H_HOOK="$H_REPO/.git/hooks/pre-push"

# install / idempotent re-install / uninstall
out=$(cd "$H_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooks: install exits 0" "$rc" "0"
assert_eq "hooks: guard installed executable" "$([ -x "$H_HOOK" ] && echo yes || echo no)" "yes"
assert_contains "hooks: guard carries marker" "$(cat "$H_HOOK")" "agent-hq pre-push guard"
out=$(cd "$H_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooks: re-install is idempotent" "$rc" "0"
out=$(cd "$H_REPO" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooks: uninstall exits 0" "$rc" "0"
assert_eq "hooks: uninstall removes guard" "$([ -e "$H_HOOK" ] && echo yes || echo no)" "no"
out=$(cd "$H_REPO" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooks: uninstall when absent is graceful" "$rc" "0"

# existing non-guard hook is never clobbered
mkdir -p "$H_REPO/.git/hooks"
printf '#!/bin/sh\necho custom-hook\n' > "$H_HOOK"
chmod +x "$H_HOOK"
out=$(cd "$H_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooks: refuses to overwrite existing hook" "$rc" "1"
assert_contains "hooks: refusal explains why" "$out" "refusing to overwrite"
assert_contains "hooks: existing hook content untouched" "$(cat "$H_HOOK")" "custom-hook"
out=$(cd "$H_REPO" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooks: uninstall leaves existing hook alone" "$rc" "0"
assert_contains "hooks: existing hook survives uninstall" "$(cat "$H_HOOK")" "custom-hook"
rm -f "$H_HOOK"

# installed guard end-to-end: ordinary git push to main blocked by a foreign claim
(cd "$H_REPO" && bash "$HOOKS" >/dev/null 2>&1)
printf 'blocked change\n' > "$H_WT/src/a.txt"
git -C "$H_WT" add src/a.txt
git -C "$H_WT" commit -q -m "change main path"
git -C "$H_WT" fetch -q origin
(cd "$H_REPO" && HQ_SESSION_ID=guard-holder bash "$CLAIMS" claim src/a.txt >/dev/null 2>&1)
H_BASE=$(git -C "$H_BARE" rev-parse main)
out=$(cd "$H_WT" && git push origin HEAD:main 2>&1); rc=$?
assert_eq "hooks: git push to main blocked (nonzero)" "$([ "$rc" -ne 0 ] && echo blocked || echo allowed)" "blocked"
assert_contains "hooks: push refusal names holder" "$out" "guard-holder"
assert_eq "hooks: blocked push did not advance main" "$(git -C "$H_BARE" rev-parse main)" "$H_BASE"
(cd "$H_REPO" && HQ_SESSION_ID=guard-holder bash "$CLAIMS" release src/a.txt >/dev/null 2>&1)

# override is logged by the pre-push guard (no push attempted in this direct invocation)
H_BASE=$(git -C "$H_WT" rev-parse origin/main)
H_HEAD=$(git -C "$H_WT" rev-parse HEAD)
out=$(printf 'refs/heads/x %s refs/heads/main %s\n' "$H_HEAD" "$H_BASE" | \
  (cd "$H_WT" && HQ_LAND_IGNORE_CLAIMS=1 bash "$PREPUSH") 2>&1); rc=$?
assert_eq "prepush: HQ_LAND_IGNORE_CLAIMS=1 allows with exit 0" "$rc" "0"
assert_contains "prepush: override is logged" "$out" "HQ_LAND_IGNORE_CLAIMS=1 (logged"

# branch pushes are not guarded as landings
out=$(printf 'refs/heads/feature %s refs/heads/feature %s\n' "$H_HEAD" "$H_BASE" | \
  (cd "$H_WT" && bash "$PREPUSH") 2>&1); rc=$?
assert_eq "prepush: non-main branch push is not blocked" "$rc" "0"

# ============================================================================
# hook installer with core.hooksPath set — the EFFECTIVE hooks directory
# ============================================================================
make_fixture HPATH
HP_REPO="$HPATH_REPO"; HP_WT="$HPATH_WT"; HP_BARE="$HPATH_BARE"
git -C "$HP_REPO" config core.hooksPath .githooks

# install lands in the configured hooks dir (created if missing), not the inert common dir
out=$(cd "$HP_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooksPath: install exits 0" "$rc" "0"
assert_eq "hooksPath: guard installed in configured dir" \
  "$([ -x "$HP_REPO/.githooks/pre-push" ] && echo yes || echo no)" "yes"
assert_eq "hooksPath: common hooks dir left untouched" \
  "$([ -e "$HP_REPO/.git/hooks/pre-push" ] && echo yes || echo no)" "no"
assert_contains "hooksPath: install reports the configured path" "$out" "$HP_REPO/.githooks/pre-push"
out=$(cd "$HP_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooksPath: re-install is idempotent" "$rc" "0"

# ordinary git push from that checkout is blocked by a foreign claim (the guard is now live)
printf 'hooksPath change\n' > "$HP_REPO/src/a.txt"
git -C "$HP_REPO" add src/a.txt
git -C "$HP_REPO" commit -q -m "change main path under hooksPath"
git -C "$HP_REPO" fetch -q origin
(cd "$HP_REPO" && HQ_SESSION_ID=hpath-holder bash "$CLAIMS" claim src/a.txt >/dev/null 2>&1)
HP_BASE=$(git -C "$HP_BARE" rev-parse main)
out=$(cd "$HP_REPO" && git push origin HEAD:main 2>&1); rc=$?
assert_eq "hooksPath: git push to main blocked by configured-dir guard" \
  "$([ "$rc" -ne 0 ] && echo blocked || echo allowed)" "blocked"
assert_contains "hooksPath: push refusal names holder" "$out" "hpath-holder"
assert_eq "hooksPath: blocked push did not advance main" "$(git -C "$HP_BARE" rev-parse main)" "$HP_BASE"
(cd "$HP_REPO" && HQ_SESSION_ID=hpath-holder bash "$CLAIMS" release src/a.txt >/dev/null 2>&1)

# uninstall resolves the same configured dir and removes only the guard
out=$(cd "$HP_REPO" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooksPath: uninstall exits 0" "$rc" "0"
assert_contains "hooksPath: uninstall reports the configured path" "$out" "$HP_REPO/.githooks/pre-push"
assert_eq "hooksPath: uninstall removes configured guard" \
  "$([ -e "$HP_REPO/.githooks/pre-push" ] && echo yes || echo no)" "no"

# non-guard hook handling unchanged in the configured dir
mkdir -p "$HP_REPO/.githooks"
printf '#!/bin/sh\necho custom-hook\n' > "$HP_REPO/.githooks/pre-push"
chmod +x "$HP_REPO/.githooks/pre-push"
out=$(cd "$HP_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooksPath: refuses to overwrite existing configured hook" "$rc" "1"
assert_contains "hooksPath: refusal explains why" "$out" "refusing to overwrite"
assert_contains "hooksPath: existing configured hook untouched" \
  "$(cat "$HP_REPO/.githooks/pre-push")" "custom-hook"
out=$(cd "$HP_REPO" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooksPath: uninstall leaves existing configured hook alone" "$rc" "0"
assert_contains "hooksPath: existing configured hook survives uninstall" \
  "$(cat "$HP_REPO/.githooks/pre-push")" "custom-hook"
rm -f "$HP_REPO/.githooks/pre-push"

# relative hooksPath resolves per worktree top level (git's own rule): installing from the
# worktree targets that worktree's .githooks
out=$(cd "$HP_WT" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooksPath: worktree install exits 0" "$rc" "0"
assert_eq "hooksPath: worktree install targets worktree-relative dir" \
  "$([ -x "$HP_WT/.githooks/pre-push" ] && echo yes || echo no)" "yes"
assert_eq "hooksPath: worktree install does not create repo-root hook" \
  "$([ -e "$HP_REPO/.githooks/pre-push" ] && echo yes || echo no)" "no"
out=$(cd "$HP_WT" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooksPath: worktree uninstall removes its guard" \
  "$([ -e "$HP_WT/.githooks/pre-push" ] && echo yes || echo no)" "no"

# absolute hooksPath: used verbatim, directory created when missing, shared by worktrees
make_fixture HPATHABS
HPA_REPO="$HPATHABS_REPO"; HPA_WT="$HPATHABS_WT"
HPA_DIR="$SCRATCH/hooks-abs"
git -C "$HPA_REPO" config core.hooksPath "$HPA_DIR"
out=$(cd "$HPA_REPO" && bash "$HOOKS" 2>&1); rc=$?
assert_eq "hooksPath: absolute install exits 0" "$rc" "0"
assert_eq "hooksPath: absolute dir created with guard" \
  "$([ -x "$HPA_DIR/pre-push" ] && echo yes || echo no)" "yes"
printf 'abs change\n' > "$HPA_WT/src/a.txt"
git -C "$HPA_WT" add src/a.txt
git -C "$HPA_WT" commit -q -m "abs hooksPath change"
git -C "$HPA_WT" fetch -q origin
(cd "$HPA_REPO" && HQ_SESSION_ID=abs-holder bash "$CLAIMS" claim src/a.txt >/dev/null 2>&1)
HPA_BASE=$(git -C "$HPATHABS_BARE" rev-parse main)
out=$(cd "$HPA_WT" && git push origin HEAD:main 2>&1); rc=$?
assert_eq "hooksPath: absolute configured hook blocks worktree push" \
  "$([ "$rc" -ne 0 ] && echo blocked || echo allowed)" "blocked"
assert_eq "hooksPath: absolute blocked push did not advance main" \
  "$(git -C "$HPATHABS_BARE" rev-parse main)" "$HPA_BASE"
out=$(cd "$HPA_WT" && bash "$HOOKS" --uninstall 2>&1); rc=$?
assert_eq "hooksPath: absolute uninstall removes shared guard" \
  "$([ -e "$HPA_DIR/pre-push" ] && echo yes || echo no)" "no"

printf '\n%d passed, %d failed\n' "$PASS" "$FAIL"
[ "$FAIL" -eq 0 ]
