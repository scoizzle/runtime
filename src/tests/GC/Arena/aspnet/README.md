# Arena scopes under ASP.NET Core

A copy of the `flow-measure` server, client and matrix driver, retargeted to `net12.0`, to measure
arena scopes on real Kestrel requests.

- `server/`: minimal API with the original `/json`, `/sync`, `/work` and the instrumentation
  middleware, plus `/json-buf`, `/sync-buf` (the same work, serialised into a buffer rented from
  `ArrayPool<byte>.Shared` and written with `Response.Body.WriteAsync`) and `/json-scoped`,
  `/sync-scoped` (the same with the work and serialisation inside an arena scope that is closed
  before the write). `/ctl/dump` reports arena counters over the measured window and peak RSS.
  The startup line `ARENA API: ...` says whether `GC._EnterArenaScope` was found and whether a
  probe scope opened.
- `client/`: closed-loop HTTP/1.1 keep-alive load generator.
- `run_matrix.py`: configurations A–F, `--safety` (C with `GCArenaVerifyClose=2`), `--smoke`.
  It takes the machine lock (`/tmp/arena-build.lock`) per run; do not wrap it in
  `with-build-lock.sh`. Server on cores 0-7, client on 8-11, client always on `dotnet-stock`.
- `escape-probe/`: what the async building blocks leave referenced at scope close
  (`GCArenaVerifyClose=3`); results in `results/escape-probe.md`.

Setup (dotnet roots are git-ignored, under `artifacts/arena/aspnet/`):

```bash
MAIN=<checkout with .dotnet>   # SDK 12.0.100-alpha.1.26557.102
mkdir -p artifacts/arena/aspnet
cp -a $MAIN/.dotnet artifacts/arena/aspnet/dotnet-stock
cp -a $MAIN/.dotnet artifacts/arena/aspnet/dotnet-arena
FW=artifacts/arena/aspnet/dotnet-arena/shared/Microsoft.NETCore.App/12.0.0-alpha.1.26557.102
B=artifacts/bin/coreclr/linux.x64.Release
cp $B/libcoreclr.so $B/libclrjit.so $B/IL/System.Private.CoreLib.dll $FW/
cd src/tests/GC/Arena/aspnet
$MAIN/.dotnet/dotnet build -c Release server/Server.csproj
$MAIN/.dotnet/dotnet build -c Release client/Client.csproj
python3 run_matrix.py --smoke
python3 run_matrix.py              # about 75 minutes without lock contention
python3 run_matrix.py --safety
```

## Heavy requests

`results/heavy-matrix.md` asks whether the arena pays when a request holds a realistic amount of
in-flight data. The server's heavy endpoints build an order of 1,080 lines (an `OrderLine` and its
description string each, about 140 KB of small objects; 146 KB allocated per request in all) and
keep it reachable for the whole request:

- `/heavy-work`: build, `await Task.Delay(5)` with the order held, then touch every line and write
  a 144-byte JSON summary.
- `/heavy-sync`, `/heavy-sync-scoped`: the same without the await.
- `/heavy-json`, `/heavy-json-scoped`: build, touch, and serialise the whole order with
  `System.Text.Json` (about 88 KB).

All take the rent-serialise-write path; a `-scoped` twin differs only by the scope enter and exit,
and returns the same bytes (the output is deterministic). `HEAVY_LINES` changes the order size.
`/ctl/dump` also reports `peakCommittedBytes`, `promotedShareOfAlloc` (gen0 survivors over bytes
allocated) and `promotedAndDeadShareOfAlloc` (that times the M2 dead share).

```bash
R=artifacts/arena/aspnet-heavy          # dotnet-stock and dotnet-arena, set up as above
src/tests/GC/Arena/aspnet/check_heavy.sh $R/dotnet-arena/dotnet DOTNET_gcServer=0 DOTNET_gcConcurrent=0 \
    DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1   # under with-build-lock.sh
python3 run_matrix.py --heavy --smoke --out $R/smoke
python3 run_matrix.py --heavy --safety --out $R/safety
python3 run_matrix.py --heavy --configs S5u --reps 1 --out $R/unsafe   # records the unsafe-reuse crash
python3 run_matrix.py --heavy --out $R/matrix                           # S1-S6g, several hours
for n in 60 250 500; do                                                 # order-size sweep
  python3 run_matrix.py --heavy --configs S1,S3,S5 --endpoints /heavy-sync,/heavy-sync-scoped \
      --concs 64,256 --heavy-lines $n --out $R/sweep-$n
done
```

`results/heavy-matrix.md` has the answers and every cell; `heavy-matrix.json` the aggregated cells
(matrix, sweep, unsafe-reuse failures) and `heavy-safety.json` the safety counters.

The overlaid CoreLib is the IL build (no ReadyToRun code), so `dotnet-arena` starts slower than
`dotnet-stock`; configuration B against A measures that together with the runtime changes.
Setting `GCArenaUnsafeNoBarrier` forces `gcConcurrent=0` (`src/coreclr/gc/init.cpp`), so every
workstation configuration runs non-concurrent.
