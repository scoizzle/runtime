#!/bin/bash
# The async plan's first experiment (docs/async-plan.md on t3/arena-async): variant F (a higher
# promotion threshold, no hint) against flows, stock with a larger gen0 budget, and the D proxy, at
# equal memory, workstation and server GC. Run only when the machine is ours. Steps, in order:
#   run-F.sh build    build the F runtime (t3/arena-async at FSHA) in this worktree, then return the
#                     worktree to t3/arena-measure (the app and run_matrix.py live there)
#   run-F.sh roots    lay out artifacts/arena/async-F/roots: the sweep2 stock root with the F build's
#                     libcoreclr.so, libclrjit.so and System.Private.CoreLib.dll (t3/arena-min changes
#                     no library and no JIT file against upstream, so nothing else is overlaid)
#   run-F.sh smoke    one short run each of FFw and FTw64 on the F root: stops unless the knob is seen
#                     to work (promoted bytes per ephemeral GC under a tenth of the baseline's)
#   run-F.sh timed    three repetitions, interleaved: each repetition runs the c819140e8e5 rows (sweep2
#                     roots: stock, stock with a larger budget, flows, D proxy) then the F rows (F root)
#   run-F.sh table    the curves (measure/curve-table.py), one table per root and GC mode
# Every run takes the machine lock (run_matrix.py takes it per run; builds through LOCK).
set -euo pipefail
W=$(cd "$(dirname "$0")/../../../../../.." && pwd)
LOCK=${LOCK:?set LOCK to with-build-lock.sh}
FSHA=${FSHA:-0a8acdbbd0d}                 # t3/arena-async: async-plan.md plus the GCPromotionThreshold knob
MSHA=${MSHA:-t3/arena-measure}
M=$W/src/tests/GC/Arena/aspnet
O=$W/artifacts/arena/async-F
C8=$W/artifacts/arena/sweep2/roots          # Core_Root_ReleaseC8 (c819140e8e5) and the stock root
FR=$O/roots
B=$W/artifacts/bin/coreclr/linux.x64.Release
SERVER_SHA=383e5dd456991e0a                 # the server binary of measurements 2 and 3

# Rows. c819140e8e5 (C8 roots): stock and stock with a larger gen0 budget (measurement 3's points),
# flows at measurement 3's points, and the D proxy (pending budget swept).
C8_ROWS=FW3,FGw192,FGw256,FGw384,FPw40,FPw64,FW4,FDw16,FDw32,FDw40,FDw64,FDw,FW6,FGs64,FGs128,FGs256,FPs16,FPs32,FPs64,FW5,FDs8,FDs16,FDs32,FDs64,FDs
# F root: its switches-off baseline and the threshold x gen0 budget grid.
F_ROWS=FFw,FFs
for t in 16 32 64; do
    for g in "" g192 g256 g384; do F_ROWS=$F_ROWS,FTw$t$g; done
    for g in "" g64 g128 g256; do F_ROWS=$F_ROWS,FTs$t$g; done
done

case "${1:-}" in
build)
    test -z "$(git -C $W status --porcelain --untracked-files=no)" || { echo "tree not clean"; exit 1; }
    git -C $W checkout -q --detach $FSHA
    echo "building $(git -C $W rev-parse HEAD)"
    mkdir -p $O/logs
    (cd $W && $LOCK --shared-long ./build.sh clr.runtime+clr.corelib -c Release -arch x64 -ninja > $O/logs/build-Release.log 2>&1) || { tail -20 $O/logs/build-Release.log; exit 1; }
    git -C $W rev-parse HEAD > $O/built-from.txt
    git -C $W checkout -q $MSHA
    ;;
roots)
    . $M/root-guard.sh
    SDK=$(readlink -f $W/.dotnet)
    mkdir -p $FR
    for r in dotnet-stock dotnet-arena; do
        [ -e $FR/$r ] && { echo "$FR/$r exists"; exit 1; }
        cp -a $C8/dotnet-stock $FR/$r
        root_guard $FR/$r $SDK
    done
    FW=$(echo $FR/dotnet-arena/shared/Microsoft.NETCore.App/*/)
    root_guard $FW $SDK
    cp $B/libcoreclr.so $B/libclrjit.so $B/IL/System.Private.CoreLib.dll $FW
    sha256sum $FW/libcoreclr.so $FW/libclrjit.so $FW/System.Private.CoreLib.dll > $O/roots.sha256
    echo "F root from $(cat $O/built-from.txt)" >> $O/roots.sha256
    ;;
smoke)
    sha256sum $M/server/bin/Release/net12.0/Server.dll | grep -q "^$SERVER_SHA" || { echo "server binary is not the measured one"; exit 1; }
    cd $M
    python3 run_matrix.py --flow --roots $FR --out $O/smoke --reps 1 --warmup 5 --duration 10 --concs 64 --configs FFw,FTw64 > $O/smoke.log 2>&1
    python3 - $O/smoke <<'EOF'
import json, glob, sys
r = {p.split("/")[-1].split("_")[0]: json.load(open(p))["server"] for p in glob.glob(sys.argv[1] + "/runs/*.json")}
base, f = r["FFw"]["promotedPerEphemeralMean"], r["FTw64"]["promotedPerEphemeralMean"]
print(f"promoted per ephemeral GC: baseline {base:,.0f} B, threshold 64 MB {f:,.0f} B; gen1 GCs {r['FFw']['gen1Count']} -> {r['FTw64']['gen1Count']}")
sys.exit(0 if base > 0 and f < base / 10 else 1)
EOF
    ;;
timed)
    sha256sum $M/server/bin/Release/net12.0/Server.dll | grep -q "^$SERVER_SHA" || { echo "server binary is not the measured one"; exit 1; }
    cd $M
    mkdir -p $O/timed
    for r in 1 2 3; do
        python3 run_matrix.py --flow --roots $C8 --out $O/timed/c8-r$r --reps 1 --concs 64 --endpoints /heavy-work,/heavy-work-flow --configs $C8_ROWS > $O/timed/c8-r$r.log 2>&1
        python3 run_matrix.py --flow --roots $FR --out $O/timed/f-r$r --reps 1 --concs 64 --endpoints /heavy-work --configs $F_ROWS > $O/timed/f-r$r.log 2>&1
    done
    sha256sum $M/server/bin/Release/net12.0/Server.dll | grep -q "^$SERVER_SHA"
    ;;
table)
    echo "## c819140e8e5 rows (stock, stock with a larger gen0 budget, flows, D proxy)"
    python3 $M/measure/curve-table.py $O/timed/c8-r1 $O/timed/c8-r2 $O/timed/c8-r3
    echo; echo "## F rows (GCPromotionThreshold; FFw/FFs = the F build with switches off)"
    python3 $M/measure/curve-table.py $O/timed/f-r1 $O/timed/f-r2 $O/timed/f-r3
    ;;
*) sed -n 2,16p $0; exit 2 ;;
esac
