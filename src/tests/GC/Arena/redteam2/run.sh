#!/usr/bin/env bash
# Second red team: build the attack program and run it against the verified
# safe-reset runtimes. One lock acquisition covers the whole batch.
#
# Usage, from the worktree root:
#   [ARENA_SDK=<dotnet root with the SDK>] [LOCK=<lock wrapper>] src/tests/GC/Arena/redteam2/run.sh [configs]
# configs: release checked nocache cap (default: all)
# ARENA_SDK defaults to $MAIN/.dotnet when MAIN is set, else to .dotnet under the
# repo root. LOCK defaults to artifacts/arena/with-build-lock.sh under the repo root
# if it exists; set it to the empty string to run without a lock.
set -u

ROOT="$(cd "$(dirname "$0")/../../../../.." && pwd)"
SDK="${ARENA_SDK:-${MAIN:+$MAIN/.dotnet}}"
SDK="${SDK:-$ROOT/.dotnet}"
LOCK="${LOCK-$ROOT/artifacts/arena/with-build-lock.sh}"
[[ -n "$LOCK" && ! -x "$LOCK" ]] && LOCK=""
LOCK_CMD=()
[[ -n "$LOCK" ]] && LOCK_CMD=("$LOCK")
export OUT="$ROOT/artifacts/arena/redteam2"
mkdir -p "$OUT"
export ROOT
export DOTNET="$SDK/dotnet"
export CSC="$(ls "$SDK"/sdk/*/Roslyn/bincore/csc.dll | head -1)"

"${LOCK_CMD[@]}" bash "$ROOT/src/tests/GC/Arena/redteam2/batch.sh" ${*:-release checked nocache cap} 2>&1 | tee "$OUT/batch.log"
echo "batch exit=${PIPESTATUS[0]}"
