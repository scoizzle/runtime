#!/usr/bin/env bash
# Second red team: build the attack program and run it against the verified
# safe-reset runtimes. One lock acquisition covers the whole batch.
#
# Usage, from the worktree root:
#   MAIN=/path/to/repo LOCK=/path/to/lock-wrapper.sh src/tests/GC/Arena/redteam2/run.sh [configs]
# configs: release checked nocache cap (default: all)
set -u

ROOT="$(cd "$(dirname "$0")/../../../../.." && pwd)"
export MAIN="${MAIN:-$ROOT}"
LOCK="${LOCK:-$ROOT/src/tests/GC/Arena/run-unlocked.sh}"
export OUT="$ROOT/artifacts/arena/redteam2"
mkdir -p "$OUT"
export ROOT
export CSC="$(ls "$MAIN"/.dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1)"

"$LOCK" bash "$ROOT/src/tests/GC/Arena/redteam2/batch.sh" ${*:-release checked nocache cap} 2>&1 | tee "$OUT/batch.log"
echo "batch exit=${PIPESTATUS[0]}"
