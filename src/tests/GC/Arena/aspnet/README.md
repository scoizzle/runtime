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

The overlaid CoreLib is the IL build (no ReadyToRun code), so `dotnet-arena` starts slower than
`dotnet-stock`; configuration B against A measures that together with the runtime changes.
Setting `GCArenaUnsafeNoBarrier` forces `gcConcurrent=0` (`src/coreclr/gc/init.cpp`), so every
workstation configuration runs non-concurrent.
