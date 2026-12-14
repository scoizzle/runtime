#!/usr/bin/env python3
"""The zero-cost microbenchmarks: stock, state A (product, scopes unset) and state B (product,
DOTNET_GCArenaScopes=1, no scope ever opened). Five interleaved rounds per bench and arm; medians are
taken by the table generator. Every process is one exclusive machine-lock acquisition.

Benches: ArenaStoreBench and ArenaBulkCopyBench (copied from the fixes worker's tree; compare within
one build pair), and ZeroCostBench's modes (GCHandle, Monitor on fresh objects, GetGeneration, 10 k
thread create/join, small-object allocation at 1/6/12 threads, Task.Delay(1) suspensions, idle RSS
after start and a full collection), plus the empty console app's startup (30 runs per arm, wall and
instructions).

Usage: LOCK=<lock script> python3 src/tests/GC/Arena/zero-microbench.py [--rounds 5] [--startup 30]
Outputs artifacts/arena/bench3/zero/microbench.jsonl.
"""
import hashlib
import json
import os
import re
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
W = os.path.abspath(os.path.join(HERE, "../../../.."))
sys.path.insert(0, os.path.join(HERE, "aspnet/measure"))
import bench3 as B  # the lock, the idle guard
import final as FN

OUT = os.path.join(W, "artifacts/arena/bench3/zero")
STOCK_CORE = os.path.join(W, "artifacts/arena/m4/roots/stock-6d574553e55")
FIX_CORE = "/home/scot/.t3/worktrees/dotnet-runtime/t3-02bf3502-0397f37166338c89/artifacts/arena/fixes/final/Core_Root_Release"
ENV = "env -i HOME=%s PATH=/usr/bin:/bin DOTNET_DbgEnableMiniDump=0 DOTNET_gcServer=0 DOTNET_gcConcurrent=1" % os.environ.get("HOME", "/tmp")
ARMS = (("stock", STOCK_CORE, ""),
        ("A", FIX_CORE, ""),
        ("B", FIX_CORE, "DOTNET_GCArenaScopes=1"))
BENCHES = (
    ("store", "ArenaStoreBench.dll", "", r"ns/store ([\d.]+)"),
    ("bulk", "ArenaBulkCopyBench.dll", "", r"ns/copy ([\d.]+)"),
    ("ghandle", "ZeroCostBench.dll", "ghandle", r"RESULT ghandle ([\d.]+) (ns/op)"),
    ("monitor", "ZeroCostBench.dll", "monitor", r"RESULT monitor ([\d.]+) (ns/op)"),
    ("getgen", "ZeroCostBench.dll", "getgen", r"RESULT getgen ([\d.]+) (ns/op)"),
    ("threads", "ZeroCostBench.dll", "threads", r"RESULT threads ([\d.]+) (us/thread)"),
    ("alloc1", "ZeroCostBench.dll", "alloc1", r"RESULT alloc1 ([\d.]+) (ns/alloc)"),
    ("alloc6", "ZeroCostBench.dll", "alloc6", r"RESULT alloc6 ([\d.]+) (ns/alloc)"),
    ("alloc12", "ZeroCostBench.dll", "alloc12", r"RESULT alloc12 ([\d.]+) (ns/alloc)"),
    ("suspend", "ZeroCostBench.dll", "suspend", r"RESULT suspend ([\d.]+) (ns/suspension)"),
)


def sha(path):
    return hashlib.sha256(open(path, "rb").read()).hexdigest()[:16]


def compile_all():
    """One csc invocation per bench, against the stock reference assemblies (the DLL loads on each arm)."""
    dotnet = os.path.join(W, ".dotnet/dotnet")
    csc = subprocess.run(f"ls {W}/.dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1", shell=True,
                         capture_output=True, text=True).stdout.strip()
    refs = " ".join(f"-r:{f}" for f in sorted(set(
        os.path.join(STOCK_CORE, f) for f in os.listdir(STOCK_CORE)
        if f.startswith("System.") and f.endswith(".dll"))))
    jobs = (("ZeroCostBench.cs", "ZeroCostBench.dll"), ("EmptyApp.cs", "EmptyApp.dll"),
            ("ArenaStoreBench.cs", "ArenaStoreBench.dll"), ("ArenaBulkCopyBench.cs", "ArenaBulkCopyBench.dll"))
    cmds = "\n".join(f"{dotnet} {csc} -nologo -nostdlib -noconfig -o+ -unsafe -out:{OUT}/{dll} {refs} {HERE}/{src}"
                     for src, dll in jobs)
    p = FN.locked(f"set -e\nmkdir -p {OUT}\n{cmds}")
    if p.returncode:
        sys.exit(f"microbench compile failed rc={p.returncode}: {p.stdout[-1000:]} {p.stderr[-1000:]}")
    print("compiled:", {dll: sha(os.path.join(OUT, dll)) for _, dll in jobs}, flush=True)


def run_bench(arm, dll, args, rx, timeout=300):
    _, core, extra = arm
    p = FN.locked(f"timeout {timeout} {ENV} {extra} taskset -c 0-11 {core}/corerun {OUT}/{dll} {args}")
    m = re.search(rx, p.stdout + p.stderr)
    if not m:
        return (None, None)
    return (float(m.group(1)), m.group(2) if (m.lastindex or 0) >= 2 else "")


def startup(arm, kind):
    _, core, extra = arm
    if kind == "wall":
        cmd = (f"S=$(date +%s%N); {ENV} {extra} taskset -c 0-11 {core}/corerun {OUT}/EmptyApp.dll; "
               f"E=$(date +%s%N); echo wall_ns=$((E-S))")
    else:
        pf = os.path.join(OUT, "startup.perf")
        cmd = (f"perf stat -x, -o {pf} -e instructions -- {ENV} {extra} taskset -c 0-11 {core}/corerun "
               f"{OUT}/EmptyApp.dll; cat {pf}")
    p = FN.locked(cmd)
    if kind == "wall":
        m = re.search(r"wall_ns=(\d+)", p.stdout)
        return float(m.group(1)) / 1e6 if m else None
    m = re.search(r"^(\d+(?:\.\d+)?),.*instructions", p.stdout, re.M)
    return float(m.group(1)) if m else None


def main():
    rounds = int(sys.argv[sys.argv.index("--rounds") + 1]) if "--rounds" in sys.argv else 5
    nstart = int(sys.argv[sys.argv.index("--startup") + 1]) if "--startup" in sys.argv else 30
    os.makedirs(OUT, exist_ok=True)
    compile_all()
    path = os.path.join(OUT, "microbench.jsonl")
    with open(path, "w") as f:
        def emit(o):
            f.write(json.dumps(o) + "\n"); f.flush()

        emit({"kind": "meta", "when": time.strftime("%Y-%m-%d %H:%M:%S"),
              "stock_core": STOCK_CORE, "fix_core": FIX_CORE,
              "zero_bench_sha": sha(os.path.join(OUT, "ZeroCostBench.dll")),
              "store_sha": sha(os.path.join(OUT, "ArenaStoreBench.dll")),
              "bulk_sha": sha(os.path.join(OUT, "ArenaBulkCopyBench.dll"))})
        for r in range(1, rounds + 1):
            g = B.guard_idle()
            emit({"kind": "guard", "round": r, **g})
            print(f"round {r}: {g['loadavg']} idle {g.get('cpu_idle_pct')}", flush=True)
            for arm in ARMS:
                for bench, dll, args, rx in BENCHES:
                    if bench in ("alloc12",) and r > 3:
                        continue
                    v, unit = run_bench(arm, dll, args, rx)
                    emit({"kind": "bench", "round": r, "arm": arm[0], "bench": bench,
                          "value": v, "unit": unit})
            for arm in ARMS:
                _, core, extra = arm
                p = FN.locked(f"timeout 300 {ENV} {extra} taskset -c 0-11 {core}/corerun {OUT}/ZeroCostBench.dll idlerss")
                for key, rx in (("idlerss.rss", r"RESULT idlerss\.rss ([\d.]+) (bytes)"),
                                ("idlerss.managed", r"RESULT idlerss\.managed ([\d.]+) (bytes)")):
                    m = re.search(rx, p.stdout + p.stderr)
                    emit({"kind": "bench", "round": r, "arm": arm[0], "bench": key,
                          "value": float(m.group(1)) if m else None, "unit": "bytes"})
        for i in range(1, nstart + 1):
            for arm in ARMS:
                emit({"kind": "startup", "round": i, "arm": arm[0], "kind2": "wall",
                      "value": startup(arm, "wall"), "unit": "ms"})
        for i in range(1, nstart + 1):
            for arm in ARMS:
                emit({"kind": "startup", "round": i, "arm": arm[0], "kind2": "instructions",
                      "value": startup(arm, "instructions"), "unit": "instructions"})
    print(f"{path}")


if __name__ == "__main__":
    main()
