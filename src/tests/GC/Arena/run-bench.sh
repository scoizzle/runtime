#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# Runs the arena-scope benchmark matrix (configurations x shapes x repetitions)
# with ArenaBench.dll and summarises it.
#
# Usage: run-bench.sh <CORE_ROOT> <ArenaBench.dll> <out-dir> [--quick]
#
# Writes <out-dir>/results.jsonl (one JSON line per run, with "config",
# "shape" and "rep" added), <out-dir>/runs.log (stderr of every run) and
# <out-dir>/table.md (also printed to stdout). Runs are sequential and the
# whole script holds the machine-wide build/measurement lock.

set -euo pipefail

LOCK_SCRIPT="${ARENA_LOCK_SCRIPT:-/home/scot/.t3/worktrees/dotnet-runtime/arena-spike-5a9538b0e66c0b56/artifacts/arena/with-build-lock.sh}"
if [[ "${ARENA_LOCK_HELD:-}" != 1 ]]; then
    export ARENA_LOCK_HELD=1
    echo "run-bench: waiting for the machine lock ($LOCK_SCRIPT)..." >&2
    exec "$LOCK_SCRIPT" bash "$(readlink -f "${BASH_SOURCE[0]}")" "$@"
fi

if [[ $# -lt 3 || $# -gt 4 || ( $# -eq 4 && "$4" != --quick ) ]]; then
    echo "usage: $0 <CORE_ROOT> <ArenaBench.dll> <out-dir> [--quick]" >&2
    exit 2
fi

core_root=$(readlink -f "$1")
bench_dll=$(readlink -f "$2")
out_dir=$3
quick=0
[[ $# -eq 4 ]] && quick=1

[[ -x "$core_root/corerun" ]] || { echo "run-bench: no corerun in $core_root" >&2; exit 2; }
[[ -f "$bench_dll" ]] || { echo "run-bench: $bench_dll not found" >&2; exit 2; }
command -v python3 > /dev/null || { echo "run-bench: python3 is required for the summary" >&2; exit 2; }

mkdir -p "$out_dir"
results="$out_dir/results.jsonl"
log="$out_dir/runs.log"
table="$out_dir/table.md"
: > "$results"
: > "$log"

# Shapes. Identical parameters for every configuration. Iteration counts are
# per thread and sized for roughly 10-20 s per run on a 12-logical-core,
# 23 GB machine in off-plain.
# S3 think time: with 256 threads, off-plain kept ~7-8 logical cores busy at
# 1-8 ms (allocation and GC-wait spinning, throughput flat at ~10K iter/s)
# and ~4.5 of 12 at 10 ms, so 10 ms is the shortest calibrated value that
# leaves the machine unsaturated. In flight: 256 x 100000 = 25.6 MB.
bytes=100000
warmup=100
reps=5
s1_iter=800000
s2_iter=70000
s3_iter=700
s3_think=10
if [[ $quick == 1 ]]; then
    reps=1
    s1_iter=$((s1_iter / 10))
    s2_iter=$((s2_iter / 10))
    s3_iter=$((s3_iter / 10))
fi

shapes=(S1 S2 S3)
declare -A shape_args=(
    [S1]="--threads 1 --think-ms 0 --iterations $s1_iter"
    [S2]="--threads 12 --think-ms 0 --iterations $s2_iter"
    [S3]="--threads 256 --think-ms $s3_think --iterations $s3_iter"
)

configs=(off-plain off-scope on-scope forcegen0-scope biggen0-plain)
declare -A config_env=(
    [off-plain]=""
    [off-scope]=""
    [on-scope]="DOTNET_GCArenaUnsafeNoBarrier=1"
    [forcegen0-scope]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaForceGen0=1"
    [biggen0-plain]="DOTNET_GCgen0size=0x10000000"
)
declare -A config_mode=(
    [off-plain]=plain
    [off-scope]=scope
    [on-scope]=scope
    [forcegen0-scope]=scope
    [biggen0-plain]=plain
)

failures=0
for shape in "${shapes[@]}"; do
    for config in "${configs[@]}"; do
        for ((rep = 1; rep <= reps; rep++)); do
            label="$config/$shape/$rep"
            # A clean environment, so nothing inherited (other DOTNET_* settings) leaks into a run.
            # shellcheck disable=SC2086
            cmd=(env -i PATH="$PATH" HOME="$HOME" LANG=C
                 DOTNET_gcServer=0 DOTNET_gcConcurrent=0 ${config_env[$config]}
                 "$core_root/corerun" "$bench_dll"
                 --mode "${config_mode[$config]}" --bytes "$bytes" --warmup "$warmup" --label "$label"
                 ${shape_args[$shape]})
            echo "run-bench: $label: ${cmd[*]:4}" >&2
            echo "== $label: ${cmd[*]:4}" >> "$log"
            set +e
            line=$(timeout 900 "${cmd[@]}" 2>> "$log")
            rc=$?
            set -e
            if [[ $rc -ne 100 || "$line" != "{"*"}" ]]; then
                echo "run-bench: $label FAILED (exit $rc), see $log" >&2
                echo "== $label exit $rc" >> "$log"
                printf '{"config":"%s","shape":"%s","rep":%d,"failed":true,"exitCode":%d}\n' "$config" "$shape" "$rep" "$rc" >> "$results"
                failures=$((failures + 1))
                continue
            fi
            printf '{"config":"%s","shape":"%s","rep":%d,%s\n' "$config" "$shape" "$rep" "${line#\{}" >> "$results"
        done
    done
done

python3 -I - "$results" "$s3_think" "$bytes" "$reps" > "$table" <<'PY'
import json, statistics, sys

path, s3_think, bytes_per_iter, reps = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4])
rows = [json.loads(l) for l in open(path) if l.strip()]
configs = ["off-plain", "off-scope", "on-scope", "forcegen0-scope", "biggen0-plain"]
shapes = ["S1", "S2", "S3"]

def med(rs, k):
    return statistics.median(r[k] for r in rs)

def fmt(v, digits=0):
    return f"{v:,.{digits}f}"

hdr = ["config", "shape", "active", "elapsed ms median (min-max)", "iter/s", "gen0-only GCs", "gen1 GCs",
       "gen2 GCs", "promoted bytes total", "total pause ms", "pause p50/p99/max ms", "peak RSS MB",
       "max heap MB", "CPU cores"]
out = ["| " + " | ".join(hdr) + " |", "|" + "|".join("---" for _ in hdr) + "|"]
mismatch_runs = []
failed = []
for shape in shapes:
    for config in configs:
        cell = [r for r in rows if r["config"] == config and r["shape"] == shape]
        ok = [r for r in cell if not r.get("failed")]
        failed += [f'{r["config"]}/{r["shape"]}/{r["rep"]}' for r in cell if r.get("failed")]
        if not ok:
            out.append(f"| {config} | {shape} | FAILED | " + " | ".join("-" for _ in hdr[3:]) + " |")
            continue
        mismatch_runs += [f'{r["config"]}/{r["shape"]}/{r["rep"]}: {r["gcCountMismatch"]}' for r in ok if r["gcCountMismatch"] != 0]
        act = [r["active"] for r in ok]
        active = "true" if all(act) else ("false" if not any(act) else "mixed")
        el = [r["elapsedMs"] for r in ok]
        n = f" (n={len(ok)})" if len(ok) != reps else ""
        out.append("| " + " | ".join([
            config, shape, active + n,
            f"{fmt(statistics.median(el))} ({fmt(min(el))}-{fmt(max(el))})",
            fmt(med(ok, "iterPerSec")),
            fmt(med(ok, "gen0OnlyGCs")), fmt(med(ok, "gen1OnlyGCs")), fmt(med(ok, "gen2Count")),
            fmt(med(ok, "promotedBytesTotal")),
            fmt(med(ok, "totalPauseMs"), 1),
            f'{med(ok, "pauseP50Ms"):.2f} / {med(ok, "pauseP99Ms"):.2f} / {med(ok, "pauseMaxMs"):.2f}',
            fmt(med(ok, "peakRssBytes") / 2**20, 1),
            fmt(med(ok, "maxHeapAfterGcBytes") / 2**20, 1),
            fmt(med(ok, "avgCoresBusy"), 2),
        ]) + " |")

out.append("")
out.append(f"Medians over {reps} repetition(s) per cell. All runs: DOTNET_gcServer=0 DOTNET_gcConcurrent=0, "
           f"{bytes_per_iter} bytes per iteration. S1 = 1 thread, S2 = 12 threads, S3 = 256 threads with "
           f"{s3_think} ms think time ({256 * bytes_per_iter:,} bytes in flight).")
out.append("GC counts are by condemned generation: gen0-only = count(0)-count(1), gen1 = count(1)-count(2), "
           "gen2 = count(2). Promoted bytes and pause percentiles come from the in-process GC event listener; "
           "max heap is the largest post-GC heap size (GCHeapStats generation sizes) over all GCs; "
           "CPU cores = process CPU time / elapsed.")
out.append("gcCountMismatch (CollectionCount(0) delta minus listener GC records): " +
           ("0 in every run." if not mismatch_runs else "; ".join(mismatch_runs)))
if failed:
    out.append("FAILED runs: " + ", ".join(failed))
print("\n".join(out))
PY

cat "$table"
if [[ $failures -ne 0 ]]; then
    echo "run-bench: $failures run(s) failed" >&2
    exit 1
fi
