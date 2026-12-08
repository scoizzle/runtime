#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# Runs the ArenaWork matrix: does arena reuse mode still win when the scope
# body does real work, when other threads allocate, and against the GC
# configurations people actually run?
#
# Usage: run-work.sh <CORE_ROOT> <ArenaWork.dll> <out-dir> [options]
#
# Options:
#   --sections A,A2,B,C,D,E   run only these sections (default: all)
#   --reps N                  repetitions per cell (default 3)
#   --quick                   1 repetition, a tenth of the iterations (smoke test)
#
# Sections:
#   A   contract check: each body, 1 and 4 threads, reuse mode with
#       DOTNET_GCArenaVerifyClose=1 (aborts with ARENA CONTRACT VIOLATION on a
#       reference into a closing scope). Bodies that fail are left out of the
#       scope-mode runs of B and D.
#   A2  the same check for alloc and json at 4 threads with background load
#       (2 threads x 50 MB/s, 64 MB retained), so gen1/gen2 collections and
#       pool trimming happen while scopes are in use.
#   B   bodies x {1,12} threads, scopes off vs reuse mode (hint 131072),
#       DOTNET_gcServer=0 DOTNET_gcConcurrent=0, no background load.
#   C   scopes off, same bodies and threads, four other GC configurations.
#   D   alloc and json, 12 threads plus background load, off vs reuse.
#   E   compute-hashonly (compute without building/collecting the graph),
#       1 and 12 threads, for the allocation+collection share of compute.
#
# Every corerun invocation runs under the machine-wide measurement lock (one
# lock per run, so other work can interleave between runs). Writes
# <out-dir>/results.jsonl, <out-dir>/contract.md, <out-dir>/tables.md (also
# printed), <out-dir>/runs.log and per-run stderr for the contract checks.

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

usage() {
    echo "usage: $0 <CORE_ROOT> <ArenaWork.dll> <out-dir> [--sections A,A2,B,C,D,E] [--reps N] [--quick]" >&2
    [[ $# -gt 0 ]] && echo "run-work: $*" >&2
    exit 2
}

[[ $# -ge 3 ]] || usage
core_root=$(readlink -f "$1")
dll=$(readlink -f "$2")
out_dir=$3
shift 3

sections="A,A2,B,C,D,E"
reps=3
quick=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --quick) quick=1 ;;
        --sections) [[ $# -ge 2 ]] || usage "--sections needs a value"; sections=$2; shift ;;
        --reps) [[ $# -ge 2 && "$2" =~ ^[1-9][0-9]*$ ]] || usage "--reps needs a positive integer"; reps=$2; shift ;;
        *) usage "unknown argument $1" ;;
    esac
    shift
done
[[ $quick == 1 ]] && reps=1

[[ -x "$core_root/corerun" ]] || { echo "run-work: no corerun in $core_root" >&2; exit 2; }
[[ -f "$dll" ]] || { echo "run-work: $dll not found" >&2; exit 2; }
command -v python3 > /dev/null || { echo "run-work: python3 is required" >&2; exit 2; }

has_section() { [[ ",$sections," == *",$1,"* ]]; }

mkdir -p "$out_dir"
results="$out_dir/results.jsonl"
log="$out_dir/runs.log"
contract="$out_dir/contract.md"
tables="$out_dir/tables.md"
: > "$results"
: > "$log"

bodies=(alloc json text compute)
warmup=200
scope_hint=131072
# Iterations per thread, calibrated (before any scope-mode run) for ~10-20 s
# with scopes off under DOTNET_gcServer=0 DOTNET_gcConcurrent=0.
declare -A iters=(
    [alloc/1]=500000  [alloc/12]=70000
    [json/1]=65000    [json/12]=21000
    [text/1]=115000   [text/12]=30000
    [compute/1]=90000 [compute/12]=31000
    [compute-hashonly/1]=90000 [compute-hashonly/12]=31000
)
verify_iters=2000
verify_bg_iters=200
if [[ $quick == 1 ]]; then
    for k in "${!iters[@]}"; do iters[$k]=$((iters[$k] / 10)); done
    verify_iters=200
    verify_bg_iters=50
fi

wks_nc="DOTNET_gcServer=0 DOTNET_gcConcurrent=0"
reuse_env="DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1"
verify_env="$wks_nc $reuse_env DOTNET_GCArenaVerifyClose=1"
declare -A gc_env=(
    [wks-nonconc]="$wks_nc"
    [wks-conc]="DOTNET_gcServer=0 DOTNET_gcConcurrent=1"
    [svr-nonconc]="DOTNET_gcServer=1 DOTNET_gcConcurrent=0"
    [svr-conc]="DOTNET_gcServer=1 DOTNET_gcConcurrent=1"
    [wks-nonconc-gen0-256m]="$wks_nc DOTNET_GCgen0size=0x10000000"
)
c_configs=(wks-conc svr-nonconc svr-conc wks-nonconc-gen0-256m)
declare -A bg_args=(
    [none]=""
    [bg-2x50-64]="--bg-threads 2 --bg-mb-per-sec 50 --bg-retain-mb 64"
    [bg-4x200-256]="--bg-threads 4 --bg-mb-per-sec 200 --bg-retain-mb 256"
)

failures=0

# run_one <section> <config> <body> <threads> <bg> <rep> <env> <args...>
run_one() {
    local section=$1 config=$2 body=$3 threads=$4 bg=$5 rep=$6 envs=$7
    shift 7
    local label="$section/$config/$body/t$threads/$bg/$rep"
    # A clean environment, so nothing inherited leaks into a run.
    # shellcheck disable=SC2086
    local cmd=(env -i PATH="$PATH" HOME="$HOME" LANG=C $envs
               "$core_root/corerun" "$dll" --label "$label" "$@")
    echo "run-work: $label" >&2
    echo "== $label: ${cmd[*]:4}" >> "$log"
    local line rc
    set +e
    line=$("${LOCK_CMD[@]}" timeout 1800 "${cmd[@]}" 2>> "$log")
    rc=$?
    set -e
    if [[ $rc -ne 100 || "$line" != "{"*"}" ]]; then
        echo "run-work: $label FAILED (exit $rc), see $log" >&2
        echo "== $label exit $rc" >> "$log"
        printf '{"section":"%s","config":"%s","body":"%s","threads":%d,"bg":"%s","rep":%d,"failed":true,"exitCode":%d}\n' \
            "$section" "$config" "$body" "$threads" "$bg" "$rep" "$rc" >> "$results"
        failures=$((failures + 1))
        return 0
    fi
    printf '{"section":"%s","config":"%s","bg":"%s","rep":%d,%s\n' "$section" "$config" "$bg" "$rep" "${line#\{}" >> "$results"
}

# ---- A / A2: contract check ----
declare -A passed=()
for b in "${bodies[@]}"; do passed[$b]=1; done

# verify_one <name> <body> <threads> <iterations> <bg>
verify_one() {
    local name=$1 body=$2 threads=$3 its=$4 bg=$5
    local err="$out_dir/contract-$name-$body-t$threads.stderr"
    # shellcheck disable=SC2086
    local cmd=(env -i PATH="$PATH" HOME="$HOME" LANG=C $verify_env
               "$core_root/corerun" "$dll" --label "$name/$body/t$threads" --mode scope --scope-size "$scope_hint"
               --body "$body" --threads "$threads" --iterations "$its" --warmup "$warmup" --progress ${bg_args[$bg]})
    echo "run-work: contract $name $body t$threads" >&2
    echo "== contract $name/$body/t$threads: ${cmd[*]:4}" >> "$log"
    local line rc
    set +e
    line=$("${LOCK_CMD[@]}" timeout 3600 "${cmd[@]}" 2> "$err")
    rc=$?
    set -e
    grep -v '^progress:' "$err" >> "$log" || true
    local result
    if [[ $rc -eq 100 && "$line" == "{"*"}" ]]; then
        result=$(python3 -I -c '
import json, sys
r = json.loads(sys.argv[1])
ok = r["active"] and r["arena13_closeChecks"] == r["enterTrue"] and r["arena32_blocksResetAtClose"] > 0
print(("clean" if ok else "NOT VERIFIED") + " (%d scopes closed and checked, %d reset at close, %d gen0/%d gen1/%d gen2 GCs)" % (
    r["arena13_closeChecks"], r["arena32_blocksResetAtClose"], r["gen0Count"], r["gen1Count"], r["gen2Count"]))' "$line")
        printf '{"section":"%s","config":"verify","bg":"%s","rep":1,%s\n' "$name" "$bg" "${line#\{}" >> "$results"
        [[ $result == clean* ]] || passed[$body]=0
    else
        passed[$body]=0
        local viol last
        viol=$(grep -m1 'ARENA CONTRACT VIOLATION' "$err" || echo "no violation line")
        # The iteration each thread had entered last (the one in flight at the abort).
        last=$(grep '^progress:' "$err" | awk '{t[$3]=$6} END {for (k in t) printf "t%s:%s ", k, t[k]}')
        result="ABORT exit=$rc: $viol; last iteration entered per thread: $last"
    fi
    echo "| $name | $body | $threads | $result |" >> "$contract"
}

if has_section A || has_section A2; then
    {
        echo "| check | body | threads | result |"
        echo "|---|---|---|---|"
    } > "$contract"
    if has_section A; then
        for b in "${bodies[@]}"; do
            for t in 1 4; do verify_one A "$b" "$t" "$verify_iters" none; done
        done
    fi
    if has_section A2; then
        for b in alloc json; do verify_one A2 "$b" 4 "$verify_bg_iters" bg-2x50-64; done
    fi
    {
        echo ""
        echo "A: reuse mode (DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaVerifyClose=1, hint $scope_hint),"
        echo "$verify_iters iterations per thread after $warmup unscoped warm-up iterations. A2: the same at 4 threads,"
        echo "$verify_bg_iters iterations, with 2 background threads at 50 MB/s each and 64 MB retained."
    } >> "$contract"
    cat "$contract"
fi

scope_bodies=()
for b in "${bodies[@]}"; do [[ ${passed[$b]} == 1 ]] && scope_bodies+=("$b"); done
is_scope_body() { [[ " ${scope_bodies[*]} " == *" $1 "* ]]; }

# ---- B ----
if has_section B; then
    for b in "${bodies[@]}"; do
        for t in 1 12; do
            for ((rep = 1; rep <= reps; rep++)); do
                run_one B off "$b" "$t" none "$rep" "$wks_nc" \
                    --mode plain --body "$b" --threads "$t" --iterations "${iters[$b/$t]}" --warmup "$warmup"
                if is_scope_body "$b"; then
                    run_one B reuse "$b" "$t" none "$rep" "$wks_nc $reuse_env" \
                        --mode scope --scope-size "$scope_hint" --body "$b" --threads "$t" --iterations "${iters[$b/$t]}" --warmup "$warmup"
                fi
            done
        done
    done
fi

# ---- E ----
if has_section E; then
    for t in 1 12; do
        for ((rep = 1; rep <= reps; rep++)); do
            run_one E off compute-hashonly "$t" none "$rep" "$wks_nc" \
                --mode plain --body compute-hashonly --threads "$t" --iterations "${iters[compute-hashonly/$t]}" --warmup "$warmup"
        done
    done
fi

# ---- C ----
if has_section C; then
    for b in "${bodies[@]}"; do
        for t in 1 12; do
            for c in "${c_configs[@]}"; do
                for ((rep = 1; rep <= reps; rep++)); do
                    run_one C "$c" "$b" "$t" none "$rep" "${gc_env[$c]}" \
                        --mode plain --body "$b" --threads "$t" --iterations "${iters[$b/$t]}" --warmup "$warmup"
                done
            done
        done
    done
fi

# ---- D ----
if has_section D; then
    for b in alloc json; do
        for bg in bg-2x50-64 bg-4x200-256; do
            for ((rep = 1; rep <= reps; rep++)); do
                # shellcheck disable=SC2086
                run_one D off "$b" 12 "$bg" "$rep" "$wks_nc" \
                    --mode plain --body "$b" --threads 12 --iterations "${iters[$b/12]}" --warmup "$warmup" ${bg_args[$bg]}
                if is_scope_body "$b"; then
                    # shellcheck disable=SC2086
                    run_one D reuse "$b" 12 "$bg" "$rep" "$wks_nc $reuse_env" \
                        --mode scope --scope-size "$scope_hint" --body "$b" --threads 12 --iterations "${iters[$b/12]}" --warmup "$warmup" ${bg_args[$bg]}
                fi
            done
        done
    done
fi

python3 -I - "$results" "$reps" > "$tables" <<'PY'
import json, statistics, sys

path, reps = sys.argv[1], int(sys.argv[2])
rows = [json.loads(l) for l in open(path) if l.strip()]
med = statistics.median

def f(v, d=0):
    return f"{v:,.{d}f}"

def mmm(vals, d=0):
    return f"{f(med(vals), d)} ({f(min(vals), d)}-{f(max(vals), d)})"

def cell_rows(section, config, body, threads, bg):
    return [r for r in rows if r.get("section") == section and r["config"] == config and r.get("body") == body
            and r.get("threads") == threads and r.get("bg") == bg]

def keys(section):
    seen = []
    for r in rows:
        if r.get("section") != section:
            continue
        k = (r["config"], r["body"], r["threads"], r["bg"])
        if k not in seen:
            seen.append(k)
    return seen

hdr = ["config", "body", "thr", "bg", "active", "elapsed ms med (min-max)", "iter/s med (min-max)", "vs off",
       "GCs g0/g1/g2", "total pause ms", "pause p50/p99/max ms", "promoted MB", "peak RSS MB", "cores",
       "KB/iter", "lat p50/p90/p99/p99.9/max us", "iters with GC (%)", "lat mean GC / no-GC us",
       "lat p99 GC / no-GC us", "c9 eph GCs w/ scope", "c10 walked MB", "c31 cached enters", "c32 resets",
       "c34 slow allocs"]

def table(section, base_lookup):
    out = ["| " + " | ".join(hdr) + " |", "|" + "|".join("---" for _ in hdr) + "|"]
    failed = []
    for (config, body, threads, bg) in keys(section):
        cell = cell_rows(section, config, body, threads, bg)
        ok = [r for r in cell if not r.get("failed")]
        failed += [f"{config}/{body}/t{threads}/{bg}/{r['rep']} exit {r['exitCode']}" for r in cell if r.get("failed")]
        if not ok:
            out.append(f"| {config} | {body} | {threads} | {bg} | FAILED |" + " - |" * (len(hdr) - 5))
            continue
        scope = ok[0]["mode"] == "scope"
        act = [r["active"] for r in ok]
        active = ("true" if all(act) else "false" if not any(act) else "mixed") if scope else "-"
        if len(ok) != reps:
            active += f" (n={len(ok)})"
        ips = med([r["iterPerSec"] for r in ok])
        base = base_lookup(body, threads, bg)
        vs = f"{ips / base:.2f}x" if base else "-"
        g = lambda k: med([r[k] for r in ok])
        out.append("| " + " | ".join([
            config, body, str(threads), bg, active,
            mmm([r["elapsedMs"] for r in ok]), mmm([r["iterPerSec"] for r in ok]), vs,
            f"{f(g('gen0OnlyGCs'))}/{f(g('gen1OnlyGCs'))}/{f(g('gen2Count'))}",
            f(g("totalPauseMs"), 1),
            f"{g('pauseP50Ms'):.2f}/{g('pauseP99Ms'):.2f}/{g('pauseMaxMs'):.2f}",
            f(g("promotedBytesTotal") / 2**20, 1),
            f(g("peakRssBytes") / 2**20, 0),
            f(g("avgCoresBusy"), 2),
            f(g("bytesPerIteration") / 1000, 1),
            f"{f(g('latP50Us'))}/{f(g('latP90Us'))}/{f(g('latP99Us'))}/{f(g('latP999Us'))}/{f(g('latMaxUs'))}",
            f"{f(g('gcIters'))} ({g('gcItersPct'):.2f}%)",
            f"{f(g('latMeanGcUs'))} / {f(g('latMeanNoGcUs'))}",
            f"{f(g('latP99GcUs'))} / {f(g('latP99NoGcUs'))}",
        ] + ([
            f(g("arena9_ephemeralGCsWithArena")),
            f(g("arena10_arenaBytesWalked") / 2**20, 1),
            f(g("arena31_cachedBlockEnters")),
            f(g("arena32_blocksResetAtClose")),
            f(g("arena34_slowPathAllocs")),
        ] if scope else ["-"] * 5)) + " |")
    if failed:
        out.append("")
        out.append("FAILED runs: " + "; ".join(failed))
    return out

def off_ips(section, body, threads, bg):
    ok = [r for r in cell_rows(section, "off", body, threads, bg) if not r.get("failed")]
    return med([r["iterPerSec"] for r in ok]) if ok else None

out = []
notes = ("Medians over the repetitions, (min-max) for elapsed and iter/s. 'vs off' = median iter/s over the median of "
         "the scopes-off run of B (wks-nonconc) for the same body and threads (D: the off run with the same background load). "
         "GCs: gen0-only/gen1-only/gen2 by condemned generation. Pause figures from the in-process GC event listener "
         "(suspend begin to restart end). Latency = wall time of each measured iteration (all threads pooled; scope rows "
         "include enter and exit). 'iters with GC' = iterations during which GC.CollectionCount(0) changed. "
         "c9/c10/c31/c32/c34 = arena counter deltas over the measured phase (scope rows only).")
if any(r.get("section") == "B" for r in rows):
    out += ["## B: body sweep, no background load, DOTNET_gcServer=0 DOTNET_gcConcurrent=0 (reuse = scope mode, "
            "DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1, hint 131072)", ""]
    out += table("B", lambda b, t, bg: off_ips("B", b, t, "none"))
    out += ["", notes, ""]
if any(r.get("section") == "C" for r in rows):
    out += ["## C: GC configuration baselines, scopes off (vs off = against the B scopes-off run, "
            "wks-nonconc)", ""]
    out += table("C", lambda b, t, bg: off_ips("B", b, t, "none"))
    out += ["", "wks-conc = DOTNET_gcServer=0 DOTNET_gcConcurrent=1; svr-nonconc = DOTNET_gcServer=1 DOTNET_gcConcurrent=0; "
            "svr-conc = DOTNET_gcServer=1 DOTNET_gcConcurrent=1; wks-nonconc-gen0-256m = DOTNET_gcServer=0 "
            "DOTNET_gcConcurrent=0 DOTNET_GCgen0size=0x10000000.", ""]
if any(r.get("section") == "D" for r in rows):
    out += ["## D: mixed load, 12 scope threads plus background threads, DOTNET_gcServer=0 DOTNET_gcConcurrent=0", ""]
    out += table("D", lambda b, t, bg: off_ips("D", b, t, bg))
    out += ["", "bg-2x50-64 = 2 background threads x 50 MB/s, 64 MB retained in total; bg-4x200-256 = 4 x 200 MB/s, "
            "256 MB retained. Achieved background rate per run is in results.jsonl (bgMbPerSecAchieved).", ""]
    ach = {}
    for r in rows:
        if r.get("section") == "D" and not r.get("failed"):
            ach.setdefault((r["config"], r["body"], r["bg"]), []).append(r["bgMbPerSecAchieved"])
    out.append("Achieved background MB/s (median, all bg threads together): " +
               "; ".join(f"{c}/{b}/{bg}: {med(v):.0f}" for (c, b, bg), v in ach.items()))
    out.append("")
if any(r.get("section") == "E" for r in rows):
    out += ["## E: allocation+collection share of compute (scopes off, wks-nonconc)", ""]
    out.append("| threads | compute ms | compute-hashonly ms | alloc ms | share = 1 - hashonly/compute | share = alloc/compute |")
    out.append("|---|---|---|---|---|---|")
    for t in (1, 12):
        def el(section, body):
            ok = [r for r in cell_rows(section, "off", body, t, "none") if not r.get("failed")]
            return med([r["elapsedMs"] / r["iterations"] for r in ok]) if ok else None
        c, h, a = el("B", "compute"), el("E", "compute-hashonly"), el("B", "alloc")
        if c and h:
            out.append(f"| {t} | {c * 1000:.1f} us/iter | {h * 1000:.1f} us/iter | " +
                       (f"{a * 1000:.1f} us/iter" if a else "-") + f" | {100 * (1 - h / c):.1f}% | " +
                       (f"{100 * a / c:.1f}%" if a else "-") + " |")
    out += ["", "Per-iteration times per thread (elapsed / iterations per thread). hashonly runs the same hashing and "
            "walk over graphs prebuilt before measurement (200 graphs, ~20 MB, so it reads them from memory rather "
            "than cache); alloc is the graph build + walk + GC alone.", ""]
print("\n".join(out))
PY

cat "$tables"
if [[ $failures -ne 0 ]]; then
    echo "run-work: $failures run(s) failed (see $log); tables written" >&2
fi
exit 0
