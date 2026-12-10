#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# verify-flow.sh <Release core root> <output dir>
#
# Re-runs the flow arena cells the stage B record relies on, on any build, from a clean checkout.
# Needs only:
#   MAIN  a checkout whose .dotnet holds the SDK this repo pins (global.json): $MAIN/.dotnet/dotnet
#   LOCK  the machine lock script (with-build-lock.sh); every timed run takes it, plain (exclusive)
#   the core root of a Release build of this branch (libcoreclr.so, libclrjit.so and the IL
#   System.Private.CoreLib.dll, as the core root under artifacts/tests/... has them)
# Everything it creates goes under <output dir>: two dotnet roots (stock, and stock with the core
# root's runtime overlaid), the runs (one run_matrix.py call per run), and table.md. The server and
# client are built (or reused, incremental) next to this script, as run_matrix.py expects.
#
# Cells (10 s warm-up, 20 s measured, 3 repetitions interleaved; medians):
#   workstation GC /heavy-work at 64 and 256: switches off (FW3), flows (FW4), flows with
#     GCArenaFlowPendingBudget=0x8000000 GCArenaFlowPendingRegions=0x2000 (FW4b128)
#   server GC /heavy-work at 64: switches off (FW6), flows (FW5)
#   workstation GC /work at 64: switches off (FW3), flows (FW4)
set -euo pipefail

if [ $# -ne 2 ]; then
    echo "usage: MAIN=<checkout with .dotnet> LOCK=<with-build-lock.sh> $0 <Release core root> <output dir>" >&2
    exit 2
fi
: "${MAIN:?set MAIN to a checkout with .dotnet}"
: "${LOCK:?set LOCK to the machine lock script}"
CORE_ROOT=$(readlink -f "$1")
mkdir -p "$2"
OUT=$(readlink -f "$2")
HERE=$(cd "$(dirname "$0")" && pwd)
DOTNET="$MAIN/.dotnet/dotnet"
for f in libcoreclr.so libclrjit.so System.Private.CoreLib.dll; do
    [ -f "$CORE_ROOT/$f" ] || { echo "missing $CORE_ROOT/$f" >&2; exit 2; }
done
[ -x "$DOTNET" ] || { echo "missing $DOTNET" >&2; exit 2; }
[ -x "$LOCK" ] || { echo "LOCK is not executable: $LOCK" >&2; exit 2; }

# Dotnet roots: stock (the client always runs on it) and stock with this build's runtime.
# Each root is a real directory this script creates: a copy of the SDK's
# contents (resolved: $MAIN/.dotnet may be a link to a shared SDK), never a link.
# The runtime is overlaid only into dotnet-arena. Nothing may resolve into the SDK.
ROOTS="$OUT/roots"
SDK=$(readlink -f "$MAIN/.dotnet")
mkdir -p "$ROOTS"
. "$HERE/root-guard.sh"
for r in dotnet-stock dotnet-arena; do
    if [ ! -e "$ROOTS/$r" ] && [ ! -L "$ROOTS/$r" ]; then
        mkdir "$ROOTS/$r" && cp -a "$SDK/." "$ROOTS/$r/"
    fi
    root_guard "$ROOTS/$r" "$SDK" || exit 1
done
FW=$(ls -d "$ROOTS"/dotnet-arena/shared/Microsoft.NETCore.App/*/ | head -n 1)
root_guard "$FW" "$SDK" || exit 1
cp "$CORE_ROOT/libcoreclr.so" "$CORE_ROOT/libclrjit.so" "$CORE_ROOT/System.Private.CoreLib.dll" "$FW"
sdk_guard "$SDK" || exit 1

# Server and client, as the matrix builds them.
(cd "$HERE" && "$DOTNET" build -c Release server/Server.csproj -nologo -v q && "$DOTNET" build -c Release client/Client.csproj -nologo -v q) \
    > "$OUT/build.log" 2>&1 || { echo "server/client build failed, see $OUT/build.log" >&2; exit 1; }

CELLS=(
    "FW3 /heavy-work 64" "FW4 /heavy-work-flow 64" "FW4b128 /heavy-work-flow 64"
    "FW3 /heavy-work 256" "FW4 /heavy-work-flow 256" "FW4b128 /heavy-work-flow 256"
    "FW6 /heavy-work 64" "FW5 /heavy-work-flow 64"
    "FW3 /work 64" "FW4 /work-flow 64"
)

# VERIFY_SMOKE=1: the first cell once, 2 s + 5 s (checks the script, not the numbers).
REPS="1 2 3"; WARMUP=10; DURATION=20
if [ "${VERIFY_SMOKE:-0}" = "1" ]; then
    REPS="1"; WARMUP=2; DURATION=5; CELLS=("${CELLS[0]}")
fi

for rep in $REPS; do
    for cell in "${CELLS[@]}"; do
        read -r cfg ep conc <<< "$cell"
        dir="$OUT/runs/rep$rep/${cfg}_${ep#/}_$conc"
        if ls "$dir"/runs/*.json > /dev/null 2>&1; then
            continue
        fi
        mkdir -p "$dir"
        # One timed run under the plain (exclusive) lock; run_matrix.py does not take it again.
        "$LOCK" env ARENA_LOCK_HELD=1 python3 "$HERE/run_matrix.py" --flow --configs "$cfg" --endpoints "$ep" \
            --concs "$conc" --reps 1 --warmup "$WARMUP" --duration "$DURATION" --roots "$ROOTS" --out "$dir" > "$dir/run.log" 2>&1 \
            || echo "run failed: rep $rep $cell (see $dir/run.log)" >&2
    done
done

python3 - "$OUT" "$WARMUP" "$DURATION" <<'EOF'
import glob, json, os, statistics, sys
out = sys.argv[1]
cells = {}
for f in sorted(glob.glob(os.path.join(out, "runs", "rep*", "*", "runs", "*.json"))):
    cell = os.path.basename(os.path.dirname(os.path.dirname(f)))
    cells.setdefault(cell, []).append(json.load(open(f)))
def get(d, key):
    for p in key.split("."):
        d = None if d is None else d.get(p)
    return d
cols = [("req/s", "client.rps", lambda v: f"{v:,.0f}"),
        ("p99 ms", "client.latP99Us", lambda v: f"{v / 1000:.2f}"),
        ("pause %", "server.pauseShareWall", lambda v: f"{100 * v:.1f}"),
        ("gen0", "server.gen0Count", lambda v: f"{v:,.0f}"),
        ("gen1", "server.gen1Count", lambda v: f"{v:,.0f}"),
        ("gen2", "server.gen2Count", lambda v: f"{v:,.0f}"),
        ("peak RSS MB", "server.peakRssBytes", lambda v: f"{v / 1048576:,.0f}"),
        ("CPU us/req", "server.cpuPerRequestUs", lambda v: f"{v:.1f}")]
order = ["FW3_heavy-work_64", "FW4_heavy-work-flow_64", "FW4b128_heavy-work-flow_64",
         "FW3_heavy-work_256", "FW4_heavy-work-flow_256", "FW4b128_heavy-work-flow_256",
         "FW6_heavy-work_64", "FW5_heavy-work-flow_64", "FW3_work_64", "FW4_work-flow_64"]
names = {"FW3": "W switches off", "FW4": "W flows", "FW4b128": "W flows, budget 128 MB",
         "FW6": "S switches off", "FW5": "S flows"}
lines = ["| cell | config | n | " + " | ".join(c[0] for c in cols) + " |",
         "|---|---|--:|" + "--:|" * len(cols)]
for cell in order:
    runs = cells.get(cell, [])
    cfg = cell.split("_")[0]
    vals = []
    for _, key, f in cols:
        xs = [get(r, key) for r in runs]
        xs = [x for x in xs if x is not None]
        vals.append(f(statistics.median(xs)) if xs else "n/a")
    lines.append(f"| {cell[len(cfg) + 1:].replace('_', ' @')} | {names[cfg]} | {len(runs)} | " + " | ".join(vals) + " |")
text = f"Medians of the repetitions ({sys.argv[2]} s warm-up, {sys.argv[3]} s measured).\n\n" + "\n".join(lines) + "\n"
open(os.path.join(out, "table.md"), "w").write(text)
print(text)
EOF
