#!/usr/bin/env bash
# Runs the Rt2 attack program for the requested configurations. Invoked by
# run.sh under the machine lock; expects MAIN, ROOT, OUT and CSC in the
# environment.
set -u

compile() {
  local cfg=$1
  local crr="$ROOT/artifacts/arena/Core_Root_$cfg"
  "$MAIN/.dotnet/dotnet" "$CSC" -nologo -nostdlib -noconfig -o+ \
    $(for f in "$crr"/System.Private.CoreLib.dll "$crr"/System.Runtime.dll "$crr"/System.*.dll; do echo "-r:$f"; done | sort -u) \
    -out:"$OUT/Rt2.dll" \
    "$ROOT/src/tests/GC/Arena/redteam2/Rt2.cs" \
    "$ROOT/src/tests/GC/Arena/redteam2/Attacks.cs" || exit 1
}

run_cfg() {
  local name=$1 cfg=$2 extra_env=${3:-}
  local crr="$ROOT/artifacts/arena/Core_Root_$cfg"
  echo "== $name ($cfg) $extra_env"
  env DOTNET_gcServer=0 DOTNET_gcConcurrent=0 \
      DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 \
      $extra_env "$crr/corerun" "$OUT/Rt2.dll"
  echo "exit=$?"
}

for c in ${*:-release checked nocache cap}; do
  case "$c" in
    release) compile cRelease; run_cfg release cRelease "" ;;
    checked) compile cChecked; run_cfg checked cChecked "" ;;
    nocache) compile cRelease; run_cfg nocache cRelease "DOTNET_GCArenaCheckSiteCache=0" ;;
    cap)     compile cRelease; run_cfg cap cRelease "DOTNET_GCArenaMaxSize=4096" ;;
    hv)      compile cChecked; run_cfg hv cChecked "DOTNET_HeapVerify=1" ;;
    *) echo "unknown config $c"; exit 2 ;;
  esac
done
