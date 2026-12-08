#!/usr/bin/env python3
"""Builds the Z3 and Z4 markdown tables from artifacts/arena/fuzz/*.json
(written by fuzz-campaign.py). Run from the repo root."""
import json
import os
import re

D = "artifacts/arena/fuzz"


def signature(f):
    for line in (f.get("tail") or "").splitlines():
        if "Expression:" in line or "ARENA SAFE RESET MISS" in line or line.startswith("System.") or "Segmentation fault" in line:
            return line.strip()[:140]
    if f.get("text"):
        first = f["text"].splitlines()[0]
        return re.sub(r"^FAIL seed \d+ thread \d+ ", "", first)[:140]
    return f["kind"]


def load(name):
    p = f"{D}/{name}.json"
    return json.load(open(p)) if os.path.exists(p) else None


kinds = ("all static threadstatic heap handle-normal handle-weak handle-weaktrack handle-pinned dependent cwt local out "
         "return exception exc-field closure mailbox threadlocal lock").split()
print("### Z3: unsafe reuse (U X), seeds to first failure\n")
print("| --only | seeds to first failure | first failure |")
print("|---|---|---|")
for k in kinds:
    j = load(f"z3-{k}")
    if j is None:
        print(f"| {k} | not run | |")
        continue
    if j["failures"]:
        f = j["failures"][0]
        bug = " (also fails without scopes: fuzzer bug)" if f.get("fails_without_scopes") else ""
        print(f"| {k} | {j['seeds_to_first_failure']} | {signature(f)}{bug} |")
    else:
        print(f"| {k} | none in {j['seeds_run']} | |")

camps = [
    ("z4-release-1t", "Release, U X S, 1 thread"),
    ("z4-release-8t", "Release, U X S, 8 threads"),
    ("z4-checked-1t", "Checked, U X S + VerifyClose=1, 1 thread"),
    ("z4-checked-8t", "Checked, U X S + VerifyClose=1, 8 threads"),
    ("z4-checked-1t-noloh", "Checked, U X S + VerifyClose=1, 1 thread, --no-loh"),
    ("z4-checked-8t-noloh", "Checked, U X S + VerifyClose=1, 8 threads, --no-loh"),
    ("z4-release-tc0", "Release, U X S, TieredCompilation=0"),
    ("z4-release-minopts", "Release, U X S, JitMinOpts=1"),
    ("z4-release-pgo0", "Release, U X S, TieredPGO=0"),
]
print("\n### Z4: safe reset campaign\n")
print("| configuration | seeds run | scopes opened | resets (32) | folds 42 / 46 / 47 | reset share | failures (seeds) | fuzzer bugs among them |")
print("|---|---|---|---|---|---|---|---|")
sigs = {}
for name, label in camps:
    j = load(name)
    if j is None:
        print(f"| {label} | not run | | | | | | |")
        continue
    c = j["counters"]
    opened = c.get("opened(1)", 0)
    resets = c.get("resets(32)", 0)
    share = f"{100.0 * resets / opened:.0f}%" if opened else "-"
    fb = sum(1 for f in j["failures"] if f.get("fails_without_scopes"))
    print(f"| {label} | {j['seeds_run']} | {opened} | {resets} | {c.get('escapedCloses(42)', 0)} / {c.get('gcFolds(46)', 0)} / "
          f"{c.get('checkFolds(47)', 0)} | {share} | {len(j['failures'])} | {fb} |")
    for f in j["failures"]:
        sigs.setdefault(signature(f), []).append(f"{name}:{f['seed']}")
print("\n### Failures by signature\n")
for s, where in sigs.items():
    print(f"- `{s}`: {len(where)} seeds ({', '.join(where[:12])}{' ...' if len(where) > 12 else ''})")
