#!/usr/bin/env bash
# After the Z4 campaign: installs the final ArenaFuzz.dll, reruns Z2 (20-seed
# differential) and Z3 (unsafe reuse, per kind) with it, and replays every Z4
# failure three times (Z5). Outputs under artifacts/arena/fuzz/.
set -uo pipefail
cd "$(dirname "$(readlink -f "$0")")/../../../.."
# The SDK (.dotnet) is the repo's own unless MAIN names another checkout.
MAIN=${MAIN:-$PWD}
# The machine-wide lock, as in run-work.sh: ARENA_LOCK_SCRIPT (default
# artifacts/arena/with-build-lock.sh under the repo root, if it exists; the
# empty string runs without one).
L="${ARENA_LOCK_SCRIPT-$PWD/artifacts/arena/with-build-lock.sh}"
if [[ -n "$L" && ! -x "$L" ]]; then
    [[ -n "${ARENA_LOCK_SCRIPT-}" ]] && { echo "$(basename "$0"): lock script $L not found" >&2; exit 2; }
    L=""
fi
F=artifacts/arena/fuzz
mkdir -p $F
$L bash -c "MAIN=$MAIN src/tests/GC/Arena/fuzz-compile.sh 2>&1 | grep -E ' error ' ; \
  timeout 170 src/tests/GC/Arena/fuzz-run.sh Release none -- --seeds 1-20 --no-scopes > $F/z2-noscopes.log 2>&1; \
  timeout 170 src/tests/GC/Arena/fuzz-run.sh Release UXS -- --seeds 1-20 > $F/z2-uxs.log 2>&1"
if diff <(grep ^SEED $F/z2-noscopes.log | awk '{print $2,$4}') <(grep ^SEED $F/z2-uxs.log | awk '{print $2,$4}') > $F/z2-diff.txt \
   && [ "$(grep -c ^SEED $F/z2-uxs.log)" = 20 ]; then echo "Z2 digests identical for 20 seeds"; else echo "Z2 DIFFERS"; fi | tee $F/z2-result.txt
ONLY="z4-checked-1t-noloh z4-checked-8t-noloh" src/tests/GC/Arena/fuzz-z4.sh >> $F/z4-summary.txt 2>&1
SEEDS=1-300 src/tests/GC/Arena/fuzz-z3.sh > $F/z3-summary.txt 2>&1
python3 src/tests/GC/Arena/fuzz-replay3.py > $F/z5-table.md 2>&1
python3 src/tests/GC/Arena/fuzz-report.py > $F/report.md 2>&1
echo done
