#!/usr/bin/env python3
"""Z5: replays every failure recorded in artifacts/arena/fuzz/z4-*.json three
times (same configuration, '--seed N', plus '--threads' when the campaign was
threaded), in lock chunks of at most ~150 s, and writes
artifacts/arena/fuzz/z5-replays.json and a markdown table on stdout."""
import glob
import json
import os
import subprocess
import time

LOCK = os.environ.get(
    "LOCK", "/home/scot/.t3/worktrees/dotnet-runtime/arena-spike-5a9538b0e66c0b56/artifacts/arena/with-build-lock.sh")

jobs = []
for p in sorted(glob.glob("artifacts/arena/fuzz/z4-*.json")):
    j = json.load(open(p))
    for f in j["failures"]:
        args = ["--seed", str(f["seed"]), "--quiet"]
        if j["threads"] > 1:
            args += ["--threads", str(j["threads"])]
        jobs.append({"campaign": j["name"], "cfg": j["cfg"], "mode": j["mode"], "env": j["env"], "args": args,
                     "seed": f["seed"], "exits": []})

for jb in jobs:
    # One lock acquisition per failure: three runs of at most 55 s each.
    cmd = " ".join(["timeout", "-k", "5", "55", "src/tests/GC/Arena/fuzz-run.sh", jb["cfg"], jb["mode"]] + jb["env"] + ["--"] + jb["args"])
    script = f'for r in 1 2 3; do {cmd} > /dev/null 2>&1; echo "R $?"; done'
    out = subprocess.run([LOCK, "bash", "-c", script], stdout=subprocess.PIPE, text=True).stdout
    jb["exits"] = [int(line.split()[1]) for line in out.splitlines() if line.startswith("R ")]

json.dump(jobs, open("artifacts/arena/fuzz/z5-replays.json", "w"), indent=1)
print("| campaign | replay | exits of 3 runs | reproduced |")
print("|---|---|---|---|")
for jb in jobs:
    rep = sum(1 for e in jb["exits"] if e != 100)
    print(f"| {jb['campaign']} | `{jb['cfg']} {jb['mode']} {' '.join(jb['env'])} {' '.join(jb['args'])}` | {jb['exits']} | {rep}/3 |")
