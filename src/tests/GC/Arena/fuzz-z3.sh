#!/usr/bin/env bash
# Z3: under unsafe reuse (U X) the fuzzer must fail, overall and with the
# operation menu restricted to each kind of outside place. Prints seeds to the
# first failure per kind (from artifacts/arena/fuzz/z3-<kind>.json).
set -uo pipefail
cd "$(dirname "$(readlink -f "$0")")/../../../.."
mkdir -p artifacts/arena/fuzz
seeds=${SEEDS:-1-300}
kinds="all static threadstatic heap handle-normal handle-weak handle-weaktrack handle-pinned dependent cwt local out return exception exc-field closure mailbox threadlocal lock"
for k in $kinds; do
  rm -f artifacts/arena/fuzz/z3-$k.log artifacts/arena/fuzz/z3-$k.json
  if [[ $k == all ]]; then
    python3 src/tests/GC/Arena/fuzz-campaign.py --name z3-$k --cfg Release --mode UX --seeds $seeds --stop-on-fail --chunk 120
  else
    python3 src/tests/GC/Arena/fuzz-campaign.py --name z3-$k --cfg Release --mode UX --seeds $seeds --only $k --stop-on-fail --chunk 120
  fi
done
python3 - <<'EOF'
import json
kinds = "all static threadstatic heap handle-normal handle-weak handle-weaktrack handle-pinned dependent cwt local out return exception exc-field closure mailbox threadlocal lock".split()
print("| kind | seeds to first failure | how it failed |")
print("|---|---|---|")
for k in kinds:
    j = json.load(open(f"artifacts/arena/fuzz/z3-{k}.json"))
    if j["failures"]:
        f = j["failures"][0]
        first = f["text"].splitlines()[0] if f["text"] else f["kind"]
        print(f"| {k} | {j['seeds_to_first_failure']} | {first[:160]} |")
    else:
        print(f"| {k} | none in {j['seeds_run']} | - |")
EOF
