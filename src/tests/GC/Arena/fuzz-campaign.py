#!/usr/bin/env python3
"""Runs an ArenaFuzz campaign in chunks, each under one acquisition of the
machine's build lock and at most --chunk seconds of fuzzing.

Usage (from the repo root):
  fuzz-campaign.py --name NAME --cfg Release --mode UXS --seeds 1-2000
                   [--threads N] [--only KIND] [--env K=V ...]
                   [--stop-on-fail] [--chunk 170] [--max-runs N] [-- extra fuzzer args]

Appends the raw output to artifacts/arena/fuzz/NAME.log and writes the summary
(seeds run, scopes, counters, failures with the seed each was found at) to
artifacts/arena/fuzz/NAME.json. A crash (exit code other than 1 or 100) is
attributed to the last 'RUN seed' line, and the campaign resumes after it.
"""
import argparse
import json
import os
import re
import subprocess
import sys

# The machine-wide lock, as in run-work.sh: ARENA_LOCK_SCRIPT names a wrapper
# that runs its arguments under the lock (default: artifacts/arena/with-build-lock.sh
# under the repo root, if it exists); the empty string runs without one.
REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.realpath(__file__)), "..", "..", "..", ".."))
os.chdir(REPO_ROOT)
_lock = os.environ.get("ARENA_LOCK_SCRIPT", os.path.join(REPO_ROOT, "artifacts", "arena", "with-build-lock.sh"))
if _lock and not os.access(_lock, os.X_OK):
    if "ARENA_LOCK_SCRIPT" in os.environ:
        sys.exit(f"lock script {_lock} not found")
    _lock = ""
LOCK = [_lock] if _lock else []

ap = argparse.ArgumentParser()
ap.add_argument("--name", required=True)
ap.add_argument("--cfg", default="Release")
ap.add_argument("--mode", default="UXS")
ap.add_argument("--seeds", required=True)
ap.add_argument("--threads", type=int, default=1)
ap.add_argument("--only")
ap.add_argument("--env", action="append", default=[])
ap.add_argument("--stop-on-fail", action="store_true")
ap.add_argument("--chunk", type=int, default=170)
ap.add_argument("--max-runs", type=int, default=1000)
ap.add_argument("extra", nargs="*")
a = ap.parse_args()

first, last = (int(x) for x in a.seeds.split("-"))
os.makedirs("artifacts/arena/fuzz", exist_ok=True)
log_path = f"artifacts/arena/fuzz/{a.name}.log"
json_path = f"artifacts/arena/fuzz/{a.name}.json"

summary = {
    "name": a.name, "cfg": a.cfg, "mode": a.mode, "env": a.env, "threads": a.threads, "only": a.only,
    "seeds_requested": [first, last], "seeds_run": 0, "counters": {}, "failures": [], "chunks": 0,
}
counter_keys = ["scopedPlans", "opened(1)", "closed(2)", "resets(32)", "escapedCloses(42)", "gcFolds(46)",
                "checkFolds(47)", "skipped(51)", "exitFoldedRegions(6)", "spilledRegions(7)"]

nxt = first
runs = 0
while nxt <= last and runs < a.max_runs:
    runs += 1
    args = ["--seeds", f"{nxt}-{last}", "--time-limit", str(a.chunk)]
    if a.threads > 1:
        args += ["--threads", str(a.threads)]
    if a.only:
        args += ["--only", a.only]
    args += a.extra
    cmd = LOCK + ["timeout", "-k", "10", str(a.chunk + 120), "src/tests/GC/Arena/fuzz-run.sh", a.cfg, a.mode] + a.env + ["--"] + args
    p = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    out = p.stdout
    with open(log_path, "a") as f:
        f.write(f"### {' '.join(cmd)}\n{out}\n### exit {p.returncode}\n")
    summary["chunks"] += 1

    m = re.search(r"^EXIT (\d+)$", out, re.M)
    rc = int(m.group(1)) if m else p.returncode
    started = [int(x) for x in re.findall(r"^RUN seed (\d+)$", out, re.M)]
    passed = [int(x) for x in re.findall(r"^SEED (\d+) ok", out, re.M)]
    summary["seeds_run"] += len(passed)
    cm = re.search(r"^COUNTERS (.*)$", out, re.M)
    if cm:
        for kv in cm.group(1).split():
            k, v = kv.split("=")
            if k in counter_keys:
                summary["counters"][k] = summary["counters"].get(k, 0) + int(v)
    else:
        summary["counters"]["chunks_without_counters"] = summary["counters"].get("chunks_without_counters", 0) + 1

    if rc == 100:
        sm = re.search(r"^STOPPED before seed (\d+)", out, re.M)
        nxt = int(sm.group(1)) if sm else last + 1
        continue

    seed = started[-1] if started else nxt
    summary["seeds_run"] += 1
    fail_text = ""
    fm = re.search(r"^(FAIL .*?)(?=^COUNTERS|^EXIT|\Z)", out, re.M | re.S)
    if fm:
        fail_text = fm.group(1)
    tail = "\n".join(out.splitlines()[-30:])
    kind = "check" if rc == 1 and fail_text else ("timeout" if rc in (124, 137) else f"crash (exit {rc})")
    # Differential: a failure that also happens with scopes disabled is a fuzzer bug.
    diff_args = ["--seed", str(seed), "--no-scopes", "--quiet"]
    if a.threads > 1:
        diff_args += ["--threads", str(a.threads)]
    if a.only:
        diff_args += ["--only", a.only]
    d = subprocess.run(LOCK + ["timeout", "-k", "10", "120", "src/tests/GC/Arena/fuzz-run.sh", a.cfg, "none"] + a.env + ["--"] + diff_args + a.extra,
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    no_scopes_fails = "EXIT 100" not in d.stdout
    with open(log_path, "a") as f:
        f.write(f"### differential --no-scopes for seed {seed}: {'FAILS (fuzzer bug)' if no_scopes_fails else 'passes'}\n{d.stdout[-3000:]}\n")
    summary["failures"].append({"seed": seed, "exit": rc, "kind": kind, "text": fail_text[:6000], "tail": tail,
                                "fails_without_scopes": no_scopes_fails})
    print(f"[{a.name}] seed {seed}: {kind}{' (also without scopes: fuzzer bug)' if no_scopes_fails else ''}", flush=True)
    if a.stop_on_fail:
        break
    nxt = seed + 1

summary["seeds_to_first_failure"] = (summary["failures"][0]["seed"] - first + 1) if summary["failures"] else None
with open(json_path, "w") as f:
    json.dump(summary, f, indent=1)
c = summary["counters"]
print(f"[{a.name}] seeds={summary['seeds_run']} plans={c.get('scopedPlans')} opened={c.get('opened(1)')} "
      f"resets={c.get('resets(32)')} folds42/46/47={c.get('escapedCloses(42)')}/{c.get('gcFolds(46)')}/{c.get('checkFolds(47)')} "
      f"failures={len(summary['failures'])} chunks={summary['chunks']}", flush=True)
