#!/usr/bin/env bash
# Runs ArenaFuzz once under a configuration and prints its real exit code.
# Usage: fuzz-run.sh <cfg: Release|Checked> <mode: none|UX|UXS|UXSV> [extra env assignments...] -- [fuzzer args...]
# Paths are under the repo root (found from this script's path). The runtime is
# artifacts/arena/Core_Root_<cfg> unless CORE_ROOT names one. Does not take the
# build lock: wrap it in with-build-lock.sh (fuzz-campaign.py does).
set -uo pipefail
cd "$(dirname "$(readlink -f "$0")")/../../../.."
cfg=$1; mode=$2; shift 2
envs=(DOTNET_gcServer=0 DOTNET_gcConcurrent=0)
case "$mode" in
  none) ;;
  UX) envs+=(DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1) ;;
  UXS) envs+=(DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1) ;;
  UXSV) envs+=(DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaVerifyClose=1) ;;
  *) echo "unknown mode $mode"; exit 2 ;;
esac
while [[ $# -gt 0 && "$1" != "--" ]]; do envs+=("$1"); shift; done
[[ "${1:-}" == "--" ]] && shift
env "${envs[@]}" "${CORE_ROOT:-artifacts/arena/Core_Root_$cfg}/corerun" artifacts/arena/out/ArenaFuzz.dll "$@"
rc=$?
echo "EXIT $rc"
exit $rc
