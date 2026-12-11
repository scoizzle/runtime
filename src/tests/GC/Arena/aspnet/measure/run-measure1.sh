#!/bin/bash
# Measurement 1 (t3/arena-measure): where the escapes of a request's flow happen.
#   run-measure1.sh roots    lay out the roots: copies of the sweep2 roots, the arena one with this
#                            build's libcoreclr.so and System.Private.CoreLib.dll (diagnostic 4c32fc09239)
#   run-measure1.sh apps     rebuild the server (default and RUNTIME_ASYNC) and the client
#   run-measure1.sh trace    1 request in flight, escape trace on: one log per endpoint
#   run-measure1.sh agg      64 in flight, trace off: counters only (client JSON per endpoint)
#   run-measure1.sh slow     /heavy-work-flow at 1 in flight with the trace off (the trace's cost)
# Each server run takes the machine lock (--shared: counts, not timings).
set -u
W=$(cd "$(dirname "$0")/../../../../../.." && pwd)
LOCK=${LOCK:?set LOCK to with-build-lock.sh}
M=$W/src/tests/GC/Arena/aspnet
O=${OUTDIR:-$W/artifacts/arena/measure-escapes}
RO=$W/artifacts/arena/measure-escapes/roots
B=$W/artifacts/bin/coreclr/linux.x64.Release
N1=${N1:-2000}
N64=${N64:-10000}
EPS=${EPS:-"/heavy-work-flow /work-flow /delay-flow /http-flow /file-flow /tcs-flow /whenall-flow /body-flow /heavy-work-old-flow /fire-flow"}
URL=http://127.0.0.1:5077
WKS="DOTNET_gcServer=0 DOTNET_gcConcurrent=0"
SVR="DOTNET_gcServer=1 DOTNET_gcConcurrent=0"
FLOW="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaFlow=1 DOTNET_GCArenaFlowShared=0"

case "${1:-}" in
roots)
    . $M/root-guard.sh
    SDK=$(readlink -f $W/.dotnet)
    mkdir -p $RO
    for r in dotnet-stock dotnet-arena; do
        [ -e $RO/$r ] && { echo "$RO/$r exists"; exit 1; }
        cp -a $W/artifacts/arena/sweep2/roots/$r $RO/$r
        root_guard $RO/$r $SDK || exit 1
    done
    FW=$(echo $RO/dotnet-arena/shared/Microsoft.NETCore.App/*/)
    root_guard $FW $SDK || exit 1
    cp $B/libcoreclr.so $B/IL/System.Private.CoreLib.dll $FW
    sha256sum $FW/libcoreclr.so $FW/System.Private.CoreLib.dll $W/artifacts/arena/sweep2/roots/dotnet-arena/shared/Microsoft.NETCore.App/*/libcoreclr.so > $O/roots.sha256
    echo "roots made from $(git -C $W rev-parse --short HEAD)" | tee -a $O/roots.sha256
    ;;
apps)
    D=$W/.dotnet/dotnet
    cd $M
    $LOCK --shared-long $D build -c Release client/Client.csproj -nologo -v q | tail -2
    $LOCK --shared-long $D build -c Release server/Server.csproj -nologo -v q | tail -2
    $LOCK --shared-long $D build -c Release server/Server.csproj -nologo -v q -p:RUNTIME_ASYNC=1 -p:BaseIntermediateOutputPath=obj-ra/ -p:BaseOutputPath=bin-ra/ | tail -2
    ;;
trace|agg|slow)
    mode=$1
    mkdir -p $O/$mode
    one() { # one <label> <bin dir> <endpoint> <conc> <count> <env...>
        local label=$1 bin=$2 ep=$3 conc=$4 count=$5; shift 5
        local body=""; [ "$ep" = /body-flow ] && body="--body 2048"
        cat > $O/$mode/$label.sh <<EOS
#!/bin/bash
env -i HOME=\$HOME PATH=/usr/bin:/bin DOTNET_CLI_TELEMETRY_OPTOUT=1 ASPNETCORE_URLS=$URL $* taskset -c 0-7 $RO/dotnet-arena/dotnet $M/server/$bin/Release/net12.0/Server.dll > $O/$mode/$label.server.out 2> $O/$mode/$label.server.err &
P=\$!
for i in \$(seq 100); do curl -s -o /dev/null $URL/ctl/ping && break; sleep 0.2; done
env -i HOME=\$HOME PATH=/usr/bin:/bin taskset -c 8-11 $RO/dotnet-stock/dotnet $M/client/bin/Release/net12.0/Client.dll --url $URL --path $ep --conc $conc --warmup 2 --count $count $body --out $O/$mode/$label.json > $O/$mode/$label.client.log 2>&1
rc=\$?
kill -TERM \$P; wait \$P
echo "$label client=\$rc \$(tail -1 $O/$mode/$label.client.log)"
EOS
        chmod +x $O/$mode/$label.sh
        if [ "$mode" = slow ]; then $LOCK $O/$mode/$label.sh; else $LOCK --shared $O/$mode/$label.sh; fi
    }
    for ep in $EPS; do
        n=${ep#/}
        case $mode in
        trace) one "w-ra-$n" bin-ra $ep 1 $N1 $WKS $FLOW DOTNET_GCArenaEscapeTrace=2 MEASURE_TRACE=1 ;;
        agg)   one "w-ra-$n" bin-ra $ep 64 $N64 $WKS $FLOW ;;
        esac
    done
    case $mode in
    trace)
        for ep in /heavy-work-flow /work-flow; do one "s-ra-${ep#/}" bin-ra $ep 1 $N1 $SVR $FLOW DOTNET_GCArenaEscapeTrace=2 MEASURE_TRACE=1; done
        one "w-old-heavy-work-flow" bin /heavy-work-flow 1 $N1 $WKS $FLOW DOTNET_GCArenaEscapeTrace=2 MEASURE_TRACE=1 ;;
    agg)
        for ep in /heavy-work-flow /work-flow; do one "s-ra-${ep#/}" bin-ra $ep 64 $N64 $SVR $FLOW; done ;;
    slow)
        one "w-ra-heavy-work-flow-traceoff" bin-ra /heavy-work-flow 1 $N1 $WKS $FLOW
        one "w-ra-heavy-work-flow-traceon" bin-ra /heavy-work-flow 1 $N1 $WKS $FLOW DOTNET_GCArenaEscapeTrace=2 MEASURE_TRACE=1 ;;
    esac
    ;;
*) sed -n 2,9p $0; exit 2 ;;
esac
