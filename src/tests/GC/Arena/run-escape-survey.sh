#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# Escape survey for the arena scope prototype: how often do realistic scope
# bodies leave a reference to a scope object alive after the scope closes,
# what escaped and what held it.
#
# Usage: run-escape-survey.sh <CORE_ROOT> <ArenaWork.dll> <outdir> [--quick]
#
# Every run: workstation non-concurrent GC, scopes on, reuse at close, and the
# oracle in attribution mode (DOTNET_GCArenaVerifyClose=3: every close stops
# the runtime, checks the heap, stacks, handles and sync blocks, counts a
# violating close, folds it instead of resetting it, and prints one
# 'ARENA ESCAPE' line per reference found). ArenaWork runs --mode scope with
# the default per-iteration size and prints 'ARENA ITER' markers that tie
# each thread's escape lines to its measured iteration.
#
# Matrix: bodies alloc json text compute framework leaky; 1 and 12 worker
# threads with --cold --fresh-seeds (5,000 iterations per thread at 1 thread,
# 1,000 at 12); and the same bodies at 1 thread without --cold/--fresh-seeds
# (warm-up outside scopes, measured iterations repeat warm-up seeds) as a
# control. --quick runs 300 / 100 iterations instead (to try the script).
#
# Each corerun run takes the machine-wide lock (like run-work.sh); never wrap
# this script itself in the lock. Writes per cell <cell>.json (the JSON line)
# and <cell>.stderr (escape lines and markers), then survey.md. Exits 0 when
# every run completed (violations are results, not failures), 1 otherwise.

set -u

if [[ $# -lt 3 ]]; then
    echo "usage: $0 <CORE_ROOT> <ArenaWork.dll> <outdir> [--quick]" >&2
    exit 2
fi

core_root=$1
dll=$2
outdir=$3
quick=0
if [[ $# -ge 4 ]]; then
    if [[ $4 == "--quick" ]]; then quick=1; else echo "run-escape-survey: unknown option $4" >&2; exit 2; fi
fi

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
CELL_TIMEOUT="${ARENA_SURVEY_TIMEOUT:-3600}"

[[ -x "$core_root/corerun" ]] || { echo "run-escape-survey: no corerun in $core_root" >&2; exit 2; }
[[ -f "$dll" ]] || { echo "run-escape-survey: $dll not found" >&2; exit 2; }
command -v python3 > /dev/null || { echo "run-escape-survey: python3 is required" >&2; exit 2; }

mkdir -p "$outdir"
bodies=(alloc json text compute framework leaky)
if [[ $quick -eq 1 ]]; then iters1=300; iters12=100; else iters1=5000; iters12=1000; fi

cells="$outdir/cells.tsv"
: > "$cells"
failed=0

# run_cell <name> <threads> <iterations> <extra args...>
run_cell() {
    local name=$1 threads=$2 iterations=$3
    shift 3
    local json="$outdir/$name.json" err="$outdir/$name.stderr"
    local start end rc line
    echo "run-escape-survey: $name (threads $threads, iterations $iterations $*)" >&2
    start=$(date +%s)
    line=$(env DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 \
               DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaVerifyClose=3 \
               "${LOCK_CMD[@]}" timeout "$CELL_TIMEOUT" "$core_root/corerun" "$dll" --label "survey/$name" \
               --mode scope --threads "$threads" --iterations "$iterations" "$@" 2> "$err")
    rc=$?
    end=$(date +%s)
    printf '%s\n' "$line" > "$json"
    if [[ $rc -ne 100 || "$line" != "{"*"}" ]]; then
        echo "run-escape-survey: $name FAILED (exit $rc), see $err" >&2
        failed=1
    fi
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$name" "$threads" "$iterations" "$rc" "$((end - start))" "$*" >> "$cells"
}

for b in "${bodies[@]}"; do
    run_cell "cold-$b-t1" 1 "$iters1" --body "$b" --cold --fresh-seeds
done
for b in "${bodies[@]}"; do
    run_cell "cold-$b-t12" 12 "$iters12" --body "$b" --cold --fresh-seeds
done
for b in "${bodies[@]}"; do
    run_cell "warm-$b-t1" 1 "$iters1" --body "$b"
done

python3 - "$outdir" "$cells" "$quick" <<'PYEOF'
import collections, json, os, re, sys

outdir, cells_path, quick = sys.argv[1], sys.argv[2], sys.argv[3] == "1"
PHASES = ["1", "2-10", "11-100", "101-1000", "1001+"]

def phase_of(it):  # 1-based measured iteration
    return 0 if it == 1 else 1 if it <= 10 else 2 if it <= 100 else 3 if it <= 1000 else 4

esc_re = re.compile(r"^ARENA ESCAPE close=(\d+) thread=(\d+) kind=(\S+) obj=(\S+) holder=(\S+)(.*)$")
iter_re = re.compile(r"^ARENA ITER thread=(\d+) iter=(\d+) violations=(\d+)$")
drop_re = re.compile(r"^ARENA ESCAPE-DROPPED thread=(\d+) count=(\d+)$")

cells = []
with open(cells_path) as f:
    for row in f:
        name, threads, iterations, rc, secs, args = row.rstrip("\n").split("\t")
        cells.append(dict(name=name, threads=int(threads), iterations=int(iterations), rc=int(rc), secs=int(secs), args=args))

def pct(a, b):
    return f"{100.0 * a / b:.1f}%" if b else "-"

def md(s):
    return s.replace("|", "\\|")

out = []
out.append("# Arena scope escape survey")
out.append("")
out.append("Every run: `DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 "
           "DOTNET_GCArenaVerifyClose=3`, `ArenaWork --mode scope` with the default per-iteration size (no size hint). "
           "Mode 3 checks every close with the runtime suspended, folds a violating scope instead of resetting it "
           "(so the run stays correct) and prints one line per reference into the scope (at most 64 per close).")
out.append("")
out.append("- `cold-*`: `--cold --fresh-seeds` (no warm-up anywhere; every worker thread's first call of the body is inside a scope; "
           "seeds never repeat). `warm-*`: the control, today's best case (100 warm-up iterations per thread outside scopes, "
           "measured iterations repeat warm-up seeds).")
out.append("- A *violating close* is a close where the oracle found at least one reference (counter 37). Counters 38-41 count each violating "
           "close once, by the kind found first (heap, then stack, sync block, handle). *References* are the `ARENA ESCAPE` lines: every "
           "slot that referred into the scope, so one close can contribute several.")
out.append("- Phases are measured iterations per thread: 1, 2-10, 11-100, 101-1,000, 1,001+. Phase counts from the escape lines are exact per "
           "thread (each line carries the closing thread's managed id and is followed by that thread's `ARENA ITER` marker). The JSON "
           "`violationsPhase*` fields read the process-wide counter 37 around each iteration and are approximate with 12 threads.")
out.append("- Triple = (obj, holder, kind): obj is the type of the scope object referred to; holder is, for heap, the type of the referring object "
           "(with `@static:Class::field` when it is the statics table holding that static, `@static-box:Class::field` for a static box, "
           "`@in-static:Class::field` when a gen2/pinned-heap holder is itself the value of that static, `@threadstatic:Class` for a thread static "
           "base; statics of non-collectible types only), for stack the method of the frame "
           "(`<thread-static-table-root>` / `<non-stack-root>` when the root is not a frame slot of the closing thread), for handle the handle type, "
           "for syncblock the object type.")
if quick:
    out.append("- **--quick run**: 300 iterations per thread at 1 thread, 100 at 12 threads.")
out.append("")

out.append("## Runs")
out.append("")
out.append("| cell | threads | iterations/thread | exit | seconds |")
out.append("|---|---|---|---|---|")
for c in cells:
    out.append(f"| {c['name']} | {c['threads']} | {c['iterations']} | {c['rc']} | {c['secs']} |")
out.append("")

global_triples = collections.defaultdict(lambda: dict(count=0, phases=collections.Counter(), cells=set(), threads_iters=collections.defaultdict(set)))
summary_rows = []
details = []

for c in cells:
    name = c["name"]
    j = {}
    try:
        with open(os.path.join(outdir, name + ".json")) as f:
            txt = f.read().strip()
            j = json.loads(txt) if txt.startswith("{") else {}
    except (OSError, ValueError):
        j = {}
    pending = collections.defaultdict(list)   # thread -> escape tuples not yet tied to an iteration
    refs = []                                 # (thread, close, kind, obj, holder, iter or None)
    dropped = 0
    try:
        with open(os.path.join(outdir, name + ".stderr"), errors="replace") as f:
            for line in f:
                line = line.rstrip("\n")
                m = esc_re.match(line)
                if m:
                    close, thread, kind, obj, holder, _ = m.groups()
                    pending[thread].append((thread, int(close), kind, obj, holder))
                    continue
                m = iter_re.match(line)
                if m:
                    thread, it, _ = m.groups()
                    for e in pending.pop(thread, []):
                        refs.append(e + (int(it),))
                    continue
                m = drop_re.match(line)
                if m:
                    dropped += int(m.group(2))
    except OSError:
        pass
    for lst in pending.values():
        for e in lst:
            refs.append(e + (None,))

    closed = j.get("arena2_scopesClosed", 0)
    viol = j.get("arena37_violatingCloses", 0)
    kinds_first = {k: j.get(f"arena{id}_{n}", 0) for k, id, n in
                   (("heap", 38, "violationsHeap"), ("stack", 39, "violationsStack"),
                    ("handle", 40, "violationsHandle"), ("syncblock", 41, "violationsSyncBlock"))}
    ref_kinds = collections.Counter(r[2] for r in refs)
    closes_by_phase = [set() for _ in PHASES]
    unattributed = set()
    for r in refs:
        key = (r[0], r[1])
        if r[5] is None:
            unattributed.add(key)
        else:
            closes_by_phase[phase_of(r[5])].add(key)
    json_phase = [j.get("violationsPhase" + p.replace("+", "plus").replace("-", "_"), 0) for p in PHASES]

    triples = collections.defaultdict(lambda: dict(count=0, phases=collections.Counter()))
    for r in refs:
        t = (r[3], r[4], r[2])
        ph = phase_of(r[5]) if r[5] is not None else None
        triples[t]["count"] += 1
        g = global_triples[t]
        g["count"] += 1
        g["cells"].add(name)
        if ph is not None:
            triples[t]["phases"][ph] += 1
            g["phases"][ph] += 1

    summary_rows.append(f"| {name} | {closed} | {viol} | {pct(viol, closed)} | " +
                        " | ".join(f"{kinds_first[k]} ({pct(kinds_first[k], viol)})" for k in ("heap", "stack", "handle", "syncblock")) +
                        f" | {len(refs)} | " + " / ".join(str(len(s)) for s in closes_by_phase) +
                        f" | {'yes' if j.get('phaseCountsApproximate') else 'no'}: " + " / ".join(str(v) for v in json_phase) + " |")

    d = []
    d.append(f"### {name}")
    d.append("")
    if c["rc"] != 100 or not j:
        d.append(f"**Run failed** (exit {c['rc']}); see `{name}.stderr`.")
        d.append("")
    d.append(f"- scopes closed: {closed}; violating closes: {viol} ({pct(viol, closed)}); scopes reset (counter 32): "
             f"{j.get('arena32_blocksResetAtClose', 0)}; checks (counter 13): {j.get('arena13_closeChecks', 0)}; "
             f"bytes/iteration: {j.get('bytesPerIteration', 0):.0f}; GCs gen0/1/2: {j.get('gen0Count', 0)}/{j.get('gen1Count', 0)}/{j.get('gen2Count', 0)}")
    d.append("- violating closes by first kind: " + ", ".join(f"{k} {v} ({pct(v, viol)})" for k, v in kinds_first.items()))
    d.append(f"- references (escape lines): {len(refs)}" + (f" (+{dropped} over the 64-per-close cap)" if dropped else "") + "; by kind: " +
             (", ".join(f"{k} {v} ({pct(v, len(refs))})" for k, v in ref_kinds.most_common()) or "none"))
    d.append("- violating closes per phase (" + " / ".join(PHASES) + "): from escape lines " +
             " / ".join(str(len(s)) for s in closes_by_phase) + (f" (+{len(unattributed)} not tied to an iteration)" if unattributed else "") +
             "; from counter 37 around each iteration " + " / ".join(str(v) for v in json_phase) +
             (" (approximate: process-wide counter, 12 threads)" if j.get("phaseCountsApproximate") else ""))
    d.append("")
    if triples:
        d.append("| # | count | kind | obj | holder | phases (count) |")
        d.append("|---|---|---|---|---|---|")
        for i, (t, v) in enumerate(sorted(triples.items(), key=lambda kv: (-kv[1]["count"], kv[0]))[:15], 1):
            phs = ", ".join(f"{PHASES[p]} ({n})" for p, n in sorted(v["phases"].items())) or "-"
            d.append(f"| {i} | {v['count']} | {t[2]} | `{md(t[0])}` | `{md(t[1])}` | {phs} |")
        d.append("")
    else:
        d.append("No escapes.")
        d.append("")
    details.extend(d)

out.append("## Per cell")
out.append("")
out.append("| cell | scopes closed | violating closes | share | heap first | stack first | handle first | syncblock first | references | violating closes per phase (lines: 1 / 2-10 / 11-100 / 101-1000 / 1001+) | counter-37 phases (approx?: same order) |")
out.append("|---|---|---|---|---|---|---|---|---|---|---|")
out.extend(summary_rows)
out.append("")
out.extend(details)

out.append("## All cells: escape triples")
out.append("")
out.append("Classification by the measured iterations (per thread) a triple occurred in: *one-off* = only in iterations 1-10; "
           "*persistent* = keeps occurring after iteration 100; *early* = seen in 11-100 but never after 100.")
out.append("")
out.append("| count | class | kind | obj | holder | phases (count) | cells |")
out.append("|---|---|---|---|---|---|---|")
for t, v in sorted(global_triples.items(), key=lambda kv: (-kv[1]["count"], kv[0])):
    ph = v["phases"]
    if ph[3] or ph[4]:
        cls = "persistent"
    elif ph[2]:
        cls = "early"
    elif ph[0] or ph[1]:
        cls = "one-off"
    else:
        cls = "unattributed"
    phs = ", ".join(f"{PHASES[p]} ({n})" for p, n in sorted(ph.items())) or "-"
    out.append(f"| {v['count']} | {cls} | {t[2]} | `{md(t[0])}` | `{md(t[1])}` | {phs} | {', '.join(sorted(v['cells']))} |")
out.append("")

with open(os.path.join(outdir, "survey.md"), "w") as f:
    f.write("\n".join(out) + "\n")
print("run-escape-survey: wrote " + os.path.join(outdir, "survey.md"), file=sys.stderr)
PYEOF
py=$?

if [[ $failed -ne 0 || $py -ne 0 ]]; then
    exit 1
fi
exit 0
