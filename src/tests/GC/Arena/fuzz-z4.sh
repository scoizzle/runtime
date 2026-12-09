#!/usr/bin/env bash
# Z4: the safe reset campaign (U X S), in chunks of at most ~3 minutes per lock
# acquisition (fuzz-campaign.py). Logs and JSON summaries go to
# artifacts/arena/fuzz/. Resumable: a campaign whose JSON summary exists is
# skipped (delete it, or set FRESH=1, to rerun). ONLY="name ..." picks campaigns.
set -uo pipefail
cd "$(dirname "$(readlink -f "$0")")/../../../.."
mkdir -p artifacts/arena/fuzz
C="python3 src/tests/GC/Arena/fuzz-campaign.py"
only=${ONLY:-}
run() {
  if [[ -n "$only" && " $only " != *" $1 "* ]]; then return; fi
  if [[ -z "${FRESH:-}" && -f artifacts/arena/fuzz/$1.json ]]; then echo "[$1] done already, skipped"; return; fi
  rm -f artifacts/arena/fuzz/$1.log artifacts/arena/fuzz/$1.json
  $C --name "$@"
}
run z4-release-1t      --cfg Release --mode UXS  --seeds 1-2000
run z4-release-8t      --cfg Release --mode UXS  --seeds 1-500 --threads 8
run z4-checked-1t      --cfg Checked --mode UXSV --seeds 1-300
run z4-checked-8t      --cfg Checked --mode UXSV --seeds 1-100 --threads 8
# The same with --no-loh (no 96 KB array inside scopes), so failure F1 does not
# end most Checked seeds before the oracle gets to run.
run z4-checked-1t-noloh --cfg Checked --mode UXSV --seeds 1-300 -- --no-loh
run z4-checked-8t-noloh --cfg Checked --mode UXSV --seeds 1-100 --threads 8 -- --no-loh
run z4-release-tc0     --cfg Release --mode UXS  --seeds 1-200 --env DOTNET_TieredCompilation=0
run z4-release-minopts --cfg Release --mode UXS  --seeds 1-200 --env DOTNET_JitMinOpts=1
run z4-release-pgo0    --cfg Release --mode UXS  --seeds 1-200 --env DOTNET_TieredPGO=0
