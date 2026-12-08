#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# Runs the arena-scope benchmark matrix (configurations x shapes x repetitions)
# with ArenaBench.dll and summarises it.
#
# Usage: run-bench.sh <CORE_ROOT> <ArenaBench.dll> <out-dir> [options]
#
# Options (any order):
#   --quick            1 repetition and a tenth of the iterations
#   --configs a,b,c    run only these configurations (default: all)
#   --shapes S1,S3     run only these shapes (default: all)
#   --reps N           repetitions per cell (default 5, or 1 with --quick)
#   --verify           contract check instead of the matrix: each selected
#                      shape once, a twentieth of the iterations, scope mode
#                      with DOTNET_GCArenaUnsafeNoBarrier=1 and
#                      DOTNET_GCArenaVerifyClose=1; prints VERIFY <shape>
#                      PASS|FAIL; then the same for the reuse configuration
#                      (reuse-scope plus DOTNET_GCArenaVerifyClose=1, the
#                      stricter reuse oracle) as VERIFY reuse-scope/<shape>
#                      PASS|FAIL; exits non-zero if any run fails
#
# Writes <out-dir>/results.jsonl (one JSON line per run, with "config",
# "shape" and "rep" added), <out-dir>/runs.log (stderr of every run) and
# <out-dir>/table.md (also printed to stdout). Runs are sequential and the
# whole script holds the machine-wide build/measurement lock, if there is one.

set -euo pipefail

# The machine-wide lock: ARENA_LOCK_SCRIPT names a wrapper that runs its arguments
# under the lock (default: artifacts/arena/with-build-lock.sh under the repo root,
# if it exists); set it to the empty string, or leave the default absent, to run
# without one.
REPO_ROOT=$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../../../.." && pwd)
LOCK_SCRIPT="${ARENA_LOCK_SCRIPT-$REPO_ROOT/artifacts/arena/with-build-lock.sh}"
if [[ -n "$LOCK_SCRIPT" && ! -x "$LOCK_SCRIPT" ]]; then
    [[ -n "${ARENA_LOCK_SCRIPT-}" ]] && { echo "$(basename "$0"): lock script $LOCK_SCRIPT not found" >&2; exit 2; }
    LOCK_SCRIPT=""
fi
LOCK_CMD=()
[[ -n "$LOCK_SCRIPT" ]] && LOCK_CMD=("$LOCK_SCRIPT")
if [[ "${ARENA_LOCK_HELD:-}" != 1 && -n "$LOCK_SCRIPT" ]]; then
    export ARENA_LOCK_HELD=1
    echo "run-bench: waiting for the machine lock ($LOCK_SCRIPT)..." >&2
    exec "$LOCK_SCRIPT" bash "$(readlink -f "${BASH_SOURCE[0]}")" "$@"
fi

usage() {
    echo "usage: $0 <CORE_ROOT> <ArenaBench.dll> <out-dir> [--quick] [--configs a,b,c] [--shapes S1,S3] [--reps N] [--verify]" >&2
    [[ $# -gt 0 ]] && echo "run-bench: $*" >&2
    exit 2
}

[[ $# -ge 3 ]] || usage
core_root=$(readlink -f "$1")
bench_dll=$(readlink -f "$2")
out_dir=$3
shift 3

quick=0
verify=0
config_list=""
shape_list=""
reps_arg=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --quick) quick=1 ;;
        --verify) verify=1 ;;
        --configs) [[ $# -ge 2 && -n "$2" ]] || usage "--configs needs a value"; config_list=$2; shift ;;
        --shapes) [[ $# -ge 2 && -n "$2" ]] || usage "--shapes needs a value"; shape_list=$2; shift ;;
        --reps) [[ $# -ge 2 && "$2" =~ ^[1-9][0-9]*$ ]] || usage "--reps needs a positive integer"; reps_arg=$2; shift ;;
        *) usage "unknown argument $1" ;;
    esac
    shift
done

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
if [[ $verify == 1 ]]; then
    # One twentieth of the normal iterations: the oracle suspends the EE and
    # walks the whole heap at every scope close.
    s1_iter=$((s1_iter / 20))
    s2_iter=$((s2_iter / 20))
    s3_iter=$((s3_iter / 20))
elif [[ $quick == 1 ]]; then
    reps=1
    s1_iter=$((s1_iter / 10))
    s2_iter=$((s2_iter / 10))
    s3_iter=$((s3_iter / 10))
fi
[[ -n "$reps_arg" ]] && reps=$reps_arg

all_shapes=(S1 S2 S3)
declare -A shape_args=(
    [S1]="--threads 1 --think-ms 0 --iterations $s1_iter"
    [S2]="--threads 12 --think-ms 0 --iterations $s2_iter"
    [S3]="--threads 256 --think-ms $s3_think --iterations $s3_iter"
)

# wb3-*: DOTNET_GCWriteBarrier=3 selects the existing non-region ("server")
# write barrier, which marks a card on (nearly) every reference store into the
# heap: a proxy for the cost an always-marking arena barrier would add.
# on-scope-nopace: on-scope without starting a gen0 GC when a fold at scope
# close or spill exhausts the gen0 budget (the pre-pacing behaviour).
# on-scope-q8k: arena quantum = the normal gen0 quantum (8 KB), separating
# "fewer allocator slow-path trips" from the GC effect of arenas.
# sized-scope: every scope is entered with a 128 KB size hint (one block
# reserved at entry). reuse-scope: the same with DOTNET_GCArenaReuseAtClose=1
# (a scope's region is reset at close and reused by the thread's next scope,
# no GC). reuse-scope-nosize: reuse without a size hint. reuse-scope-count:
# reuse-scope under the counting oracle (DOTNET_GCArenaVerifyClose=2: every
# close is checked, a violation is counted in counter 37 and the scope folded).
# reuse-scope-safe: reuse-scope with DOTNET_GCArenaSafeReset=1 (escapes are
# recorded and each close checks the closing thread's roots; a scope with a
# recorded escape or a root hit is folded, the rest are reset).
all_configs=(off-plain off-scope on-scope on-scope-nopace on-scope-q8k forcegen0-scope biggen0-plain wb3-plain wb3-scope sized-scope reuse-scope reuse-scope-nosize reuse-scope-count reuse-scope-safe)
declare -A config_env=(
    [off-plain]=""
    [off-scope]=""
    [on-scope]="DOTNET_GCArenaUnsafeNoBarrier=1"
    [on-scope-nopace]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaPaceAtClose=0"
    [on-scope-q8k]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaQuantum=0x2000"
    [forcegen0-scope]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaForceGen0=1"
    [biggen0-plain]="DOTNET_GCgen0size=0x10000000"
    [wb3-plain]="DOTNET_GCWriteBarrier=3"
    [wb3-scope]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCWriteBarrier=3"
    [sized-scope]="DOTNET_GCArenaUnsafeNoBarrier=1"
    [reuse-scope]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1"
    [reuse-scope-nosize]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1"
    [reuse-scope-count]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaVerifyClose=2"
    [reuse-scope-safe]="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1"
)
declare -A config_mode=(
    [off-plain]=plain
    [off-scope]=scope
    [on-scope]=scope
    [on-scope-nopace]=scope
    [on-scope-q8k]=scope
    [forcegen0-scope]=scope
    [biggen0-plain]=plain
    [wb3-plain]=plain
    [wb3-scope]=scope
    [sized-scope]=scope
    [reuse-scope]=scope
    [reuse-scope-nosize]=scope
    [reuse-scope-count]=scope
    [reuse-scope-safe]=scope
)
# Extra benchmark arguments per configuration.
declare -A config_args=(
    [sized-scope]="--scope-size 131072"
    [reuse-scope]="--scope-size 131072"
    [reuse-scope-count]="--scope-size 131072"
    [reuse-scope-safe]="--scope-size 131072"
)

# Comma-separated selection, validated and kept in the canonical order.
select_from() {   # $1 = selection ("" = all), rest = known names
    local sel=$1; shift
    local -a picked=()
    local name item found
    if [[ -z "$sel" ]]; then
        echo "$*"
        return
    fi
    IFS=, read -r -a items <<< "$sel"
    for item in "${items[@]}"; do
        found=0
        for name in "$@"; do [[ "$item" == "$name" ]] && found=1; done
        [[ $found == 1 ]] || { echo "run-bench: unknown name '$item' (known: $*)" >&2; return 1; }
    done
    for name in "$@"; do
        for item in "${items[@]}"; do
            if [[ "$item" == "$name" ]]; then picked+=("$name"); break; fi
        done
    done
    echo "${picked[*]}"
}
config_sel=$(select_from "$config_list" "${all_configs[@]}") || usage "bad --configs"
shape_sel=$(select_from "$shape_list" "${all_shapes[@]}") || usage "bad --shapes"
read -r -a configs <<< "$config_sel"
read -r -a shapes <<< "$shape_sel"

if [[ $verify == 1 ]]; then
    verify_failures=0
    # name|environment|extra arguments|checks. The first is the existing
    # variant R check; the second runs reuse-scope under the reuse oracle.
    verify_runs=(
        "verify|DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaVerifyClose=1||"
        "reuse-scope|DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaVerifyClose=1|${config_args[reuse-scope]}|reuse"
    )
    for vr in "${verify_runs[@]}"; do
      IFS='|' read -r vname venv vargs vcheck <<< "$vr"
      for shape in "${shapes[@]}"; do
        if [[ $vname == verify ]]; then
            label="verify/$shape"
            err="$out_dir/verify-$shape.stderr"
            vprefix=""
        else
            label="verify-$vname/$shape"
            err="$out_dir/verify-$vname-$shape.stderr"
            vprefix="$vname/"
        fi
        # shellcheck disable=SC2086
        cmd=(env -i PATH="$PATH" HOME="$HOME" LANG=C
             DOTNET_gcServer=0 DOTNET_gcConcurrent=0 $venv
             "$core_root/corerun" "$bench_dll"
             --mode scope --bytes "$bytes" --warmup "$warmup" --label "$label"
             ${shape_args[$shape]} $vargs)
        echo "run-bench: $label: ${cmd[*]:4}" >&2
        echo "== $label: ${cmd[*]:4}" >> "$log"
        set +e
        line=$(timeout 1800 "${cmd[@]}" 2> "$err")
        rc=$?
        set -e
        cat "$err" >> "$log"
        reason=""
        if [[ $rc -ne 100 || "$line" != "{"*"}" ]]; then
            reason="exit=$rc"
        else
            printf '{"config":"%s","shape":"%s","rep":1,%s\n' "${vname/#reuse-scope/verify-reuse-scope}" "$shape" "${line#\{}" >> "$results"
            # active: every enter returned true; arena13: oracle checks in the
            # measured phase; reuse: arena32 regions were reset at close.
            reason=$(python3 -I -c '
import json, sys
r = json.loads(sys.argv[1])
bad = []
if not r.get("active"): bad.append("not active (enterFalse=%s)" % r.get("enterFalse"))
if r.get("arena13_closeChecks", 0) <= 0: bad.append("counter 13 did not grow")
if sys.argv[2] == "reuse" and r.get("arena32_regionsResetAtClose", 0) <= 0: bad.append("counter 32 did not grow")
print("; ".join(bad))' "$line" "$vcheck")
            [[ -n "$reason" ]] && reason="exit=$rc ($reason)"
        fi
        if [[ -z "$reason" ]]; then
            echo "VERIFY $vprefix$shape PASS"
        else
            echo "VERIFY $vprefix$shape FAIL $reason"
            tail -n 10 "$err" | sed 's/^/    /'
            verify_failures=$((verify_failures + 1))
        fi
      done
    done
    if [[ $verify_failures -ne 0 ]]; then
        echo "run-bench: $verify_failures run(s) failed the contract check" >&2
        exit 1
    fi
    exit 0
fi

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
                 ${shape_args[$shape]} ${config_args[$config]:-})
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

scope_configs=()
for config in "${configs[@]}"; do
    [[ ${config_mode[$config]} == scope ]] && scope_configs+=("$config")
done
scope_csv=$(IFS=,; echo "${scope_configs[*]}")
python3 -I - "$results" "$s3_think" "$bytes" "$reps" "$(IFS=,; echo "${configs[*]}")" "$(IFS=,; echo "${shapes[*]}")" "$scope_csv" > "$table" <<'PY'
import json, statistics, sys

path, s3_think, bytes_per_iter, reps = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4])
configs = sys.argv[5].split(",")
shapes = sys.argv[6].split(",")
scope_configs = set(c for c in sys.argv[7].split(",") if c)
rows = [json.loads(l) for l in open(path) if l.strip()]

def med(rs, k):
    return statistics.median(r[k] for r in rs)

def fmt(v, digits=0):
    return f"{v:,.{digits}f}"

hdr = ["config", "shape", "active", "elapsed ms median (min-max)", "iter/s", "gen0-only GCs", "gen1 GCs",
       "gen2 GCs", "promoted bytes total", "total pause ms", "pause p50/p99/max ms", "peak RSS MB",
       "max heap MB", "CPU cores", "max committed MB (samples)", "c5 regions acquired", "c8 folded at GC",
       "c9 eph GCs in place", "c10 walked MB", "c14 GCs paced at close", "c31 lock-free enters", "c32 reset at close", "c34 slow-path allocs", "c37 closes with violation"]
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
            f'{fmt(med(ok, "maxCommittedBytes") / 2**20, 1)} ({fmt(med(ok, "heapSamples"))})',
        ] + ([
            fmt(med(ok, "arena5_regionsAcquired")),
            fmt(med(ok, "arena8_regionsToGen0AtGC")),
            fmt(med(ok, "arena9_ephemeralGCsWithArena")),
            fmt(med(ok, "arena10_arenaBytesWalkedAsRoots") / 2**20, 1),
            fmt(med(ok, "arena14_gcsPacedAtClose")),
            fmt(med(ok, "arena31_lockFreeEnters")),
            fmt(med(ok, "arena32_regionsResetAtClose")),
            fmt(med(ok, "arena34_slowPathAllocs")),
            fmt(med(ok, "arena37_violatingCloses")),
        ] if config in scope_configs else ["-"] * 9)) + " |")

out.append("")
out.append(f"Medians over {reps} repetition(s) per cell. All runs: DOTNET_gcServer=0 DOTNET_gcConcurrent=0, "
           f"{bytes_per_iter} bytes per iteration. S1 = 1 thread, S2 = 12 threads, S3 = 256 threads with "
           f"{s3_think} ms think time ({256 * bytes_per_iter:,} bytes in flight).")
out.append("GC counts are by condemned generation: gen0-only = count(0)-count(1), gen1 = count(1)-count(2), "
           "gen2 = count(2). Promoted bytes and pause percentiles come from the in-process GC event listener; "
           "max heap is the largest post-GC heap size (GCHeapStats generation sizes) over all GCs; "
           "CPU cores = process CPU time / elapsed.")
out.append("max committed = largest GCMemoryInfo.TotalCommittedBytes, read once per GC after it ends "
           "(samples = GCs sampled); it misses growth between GCs, so for runs with few GCs see peak RSS. "
           "c5/c8/c9/c10/c14 = deltas over the measured phase of arena counters 5 (regions acquired), 8 (regions "
           "folded at GC start), 9 (ephemeral GCs that left arenas in place), 10 (arena bytes walked as roots) "
           "and 14 (gen0 GCs started at scope close or spill because the fold exhausted the gen0 budget), "
           "scope-mode rows only. c31/c32/c34 = counters 31 (enters served from the thread's cached region without "
           "a lock), 32 (regions reset at close) and 34 (in-scope allocations that took the slow path). "
           "c37 = counter 37 (closes the counting oracle found a contract violation at, reuse-scope-count).")
out.append("sized-scope, reuse-scope, reuse-scope-count and reuse-scope-safe enter every scope with a 131072-byte size "
           "hint; reuse-* set DOTNET_GCArenaReuseAtClose=1; reuse-scope-count also sets DOTNET_GCArenaVerifyClose=2; "
           "reuse-scope-safe also sets DOTNET_GCArenaSafeReset=1.")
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
