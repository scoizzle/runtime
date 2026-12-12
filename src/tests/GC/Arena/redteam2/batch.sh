#!/usr/bin/env bash
# Runs the Rt2 attack program for the requested configurations. Invoked by
# run.sh under the machine lock; expects DOTNET (the dotnet host of the SDK),
# ROOT, OUT and CSC in the environment.
set -u

# The runtime roots: ARENA_CORE_ROOT_RELEASE and ARENA_CORE_ROOT_CHECKED, by
# default artifacts/arena/Core_Root_cRelease and Core_Root_cChecked under ROOT.
core_root_of() {
  case "$1" in
    cRelease) echo "${ARENA_CORE_ROOT_RELEASE:-$ROOT/artifacts/arena/Core_Root_cRelease}" ;;
    cChecked) echo "${ARENA_CORE_ROOT_CHECKED:-$ROOT/artifacts/arena/Core_Root_cChecked}" ;;
    *) echo "$ROOT/artifacts/arena/Core_Root_$1" ;;
  esac
}

compile() {
  local cfg=$1
  local crr; crr="$(core_root_of "$cfg")"
  "$DOTNET" "$CSC" -nologo -nostdlib -noconfig -o+ \
    $(for f in "$crr"/System.Private.CoreLib.dll "$crr"/System.Runtime.dll "$crr"/System.*.dll; do echo "-r:$f"; done | sort -u) \
    -out:"$OUT/Rt2.dll" \
    "$ROOT/src/tests/GC/Arena/redteam2/Rt2.cs" \
    "$ROOT/src/tests/GC/Arena/redteam2/Attacks.cs" || exit 1
}

run_cfg() {
  local name=$1 cfg=$2 extra_env=${3:-}
  local crr; crr="$(core_root_of "$cfg")"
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
