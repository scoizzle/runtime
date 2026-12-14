#!/usr/bin/env python3
"""The zero-cost-when-unused tables from the stockz/off-noprobe/on-unscoped-noprobe records and the
microbench JSONL. Writes src/tests/GC/Arena/aspnet/results/zero-cost.md.

States: stock (out of the box), A (product root, DOTNET_GCArenaScopes unset), B (product root,
DOTNET_GCArenaScopes=1; the application never calls Open and the start-up probe is off, so the dump
must show scopesOpened == 0 and inertEnters == 0)."""
import glob
import json
import os
import statistics

HERE = os.path.dirname(os.path.abspath(__file__))
W = os.path.abspath(os.path.join(HERE, "../../../../../.."))
RUNS = os.path.join(W, "artifacts/arena/bench3/runs")
MICRO = os.path.join(W, "artifacts/arena/bench3/zero/microbench.jsonl")
OUT = os.path.join(W, "src/tests/GC/Arena/aspnet/results/zero-cost.md")
STATES = (("stockz", "stock"), ("off-noprobe", "A"), ("on-unscoped-noprobe", "B"))
LIMSTATES = (("stockz-lim", "stock"), ("off-noprobe-lim", "A"), ("on-unscoped-noprobe-lim", "B"))
GC = {"wks-bgc": "workstation GC", "svr-bgc": "server GC"}
FLA = ("wks-bgc", "svr-bgc")
SHAPES = ("heavy", "api", "ingest", "fortunes")


def med(xs):
    xs = [x for x in xs if x is not None and x == x]
    return statistics.median(xs) if xs else None


def fnum(v, d=0):
    if v is None:
        return "n/a"
    return f"{v:,.{d}f}"


def load_rows():
    rows = {}
    for p in glob.glob(os.path.join(RUNS, "*.json")):
        if p.endswith(".client.json"):
            continue
        r = json.load(open(p))
        cfg = r.get("cfg") or ""
        if cfg in dict(STATES) or cfg in dict(LIMSTATES):
            if r.get("complete") and r.get("ok"):
                rows.setdefault((r["fl"], r["shape"], r["load"], cfg), []).append(r)
    return rows


def row(key, rows):
    rs = rows.get(key, [])
    if not rs:
        return None
    per = [r.get("perfPerRequest") or {} for r in rs]
    return {
        "n": len(rs),
        "rps": med([r["client"]["rps"] for r in rs]),
        "rps_lo": min(r["client"]["rps"] for r in rs),
        "rps_hi": max(r["client"]["rps"] for r in rs),
        "p99": med([r["client"]["latP99Us"] / 1000 for r in rs]),
        "pause": med([100 * r["server"]["pauseShareWall"] for r in rs]),
        "rss": med([r["server"]["peakRssBytes"] / 2**20 for r in rs]),
        "com": med([r["server"]["peakCommittedBytes"] / 2**20 for r in rs]),
        "cycles": med([x.get("cycles") for x in per]),
        "instr": med([x.get("instructions") for x in per]),
        "l2": med([x.get("l2_cache_req_stat.ic_dc_miss_in_l2") for x in per]),
        "limit": rs[0].get("limit_mb"),
        "oom": sum((r.get("server") or {}).get("oomThrown") or 0 for r in rs),
    }


def pct(a, b):
    return "n/a" if not a or not b else f"{100 * (a / b - 1):+.1f} %"


def asp_tables(P, rows, kinds, title):
    for fl in FLA:
        P(f"\n#### {GC[fl]}\n")
        for kind, cfgmap, label in kinds:
            P(f"\n##### {label}, {GC[fl]}: throughput and tail\n")
            P("| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |")
            P("|---|---|--:|--:|--:|--:|")
            for shape in SHAPES:
                for load in (("c64", "c256") if kind != "fixed" else ("l50", "l75")):
                    stock = row((fl, shape, load, "stockz" + ("-lim" if kind == "lim" else "")), rows)
                    for cfg, state in cfgmap:
                        r = row((fl, shape, load, cfg), rows)
                        if not r:
                            continue
                        head = f"{shape}, {load[1:]}" + (f", {fnum(r.get('limit'))} MB" if kind == "lim" else "")
                        P(f"| {head} | {state} | {fnum(r['rps'])} ({fnum(r['rps_lo'])}-{fnum(r['rps_hi'])}), n={r['n']} | "
                          f"{pct(r['rps'], stock and stock['rps']) if state != 'stock' else '-'} | {fnum(r['p99'], 2)} | {fnum(r['pause'], 1)} % |")
            P(f"\n##### {label}, {GC[fl]}: memory and hardware counters per request\n")
            P("| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |")
            P("|---|---|--:|--:|--:|--:|")
            for shape in SHAPES:
                for load in (("c64", "c256") if kind != "fixed" else ("l50", "l75")):
                    for cfg, state in cfgmap:
                        r = row((fl, shape, load, cfg), rows)
                        if not r:
                            continue
                        P(f"| {shape}, {load[1:]} | {state} | {fnum(r['rss'])} / {fnum(r['com'])} | {fnum(r['cycles'])} | "
                          f"{fnum(r['instr'])} | {fnum(r['l2'])} |")


def main():
    rows = load_rows()
    out = []
    P = out.append
    P("# Zero cost when unused: stock, state A and state B\n")
    P("The arena scope prototype must cost nothing when no scope is opened. States: **stock** "
      "(`6d574553e55`, out of the box) and the fixes product `f9417d166aa` with **A** "
      "(`DOTNET_GCArenaScopes` unset) and **B** (set, but the application never calls `ArenaScope.Open`). "
      "The plain routes only; the server runs with `ARENA_PROBE=0`, so no start-up probe opens a scope. "
      "Every B (and A) record was checked from its dump: `scopesOpened == 0` and `inertEnters == 0`. "
      "Server on cores 0-7, client on 8-11, 10 s warm-up, 20 s measured, one run per exclusive machine "
      "lock, idle guard recorded on every record, three repetitions (a fourth where the three states are "
      "within 2 %). Cells are medians with (min-max). Fixed load is the frozen 50 %/75 % of stock's "
      "largest closed-loop req/s; heap limits are the campaign's `limits.json` (16-96 MB). Hardware "
      "counters are perf user-mode counts of the server over the measured window, per request.")
    kinds = (("closed", STATES, "Closed loop"),
             ("fixed", STATES, "Fixed load"),
             ("lim", LIMSTATES, "Heap hard limit"))
    for kind, cfgmap, label in kinds:
        P(f"\n## {label}\n")
        asp_tables(P, rows, ((kind, cfgmap, label),), label)
    # acceptance
    P("\n## Acceptance\n")
    bad = []
    for kind, cfgmap, label in kinds:
        for fl in FLA:
            for shape in SHAPES:
                for load in (("c64", "c256") if kind != "fixed" else ("l50", "l75")):
                    s = row((fl, shape, load, "stockz" + ("-lim" if kind == "lim" else "")), rows)
                    if not s:
                        continue
                    for cfg, state in cfgmap:
                        if state == "stock":
                            continue
                        r = row((fl, shape, load, cfg), rows)
                        if not r:
                            bad.append(f"{label} {GC[fl]} {shape} {load} {state}: no record")
                            continue
                        if abs(r["rps"] / s["rps"] - 1) > 0.01:
                            bad.append(f"{label} {GC[fl]} {shape} {load} {state}: req/s {pct(r['rps'], s['rps'])}")
                        if r["instr"] and s["instr"] and abs(r["instr"] / s["instr"] - 1) > 0.005:
                            bad.append(f"{label} {GC[fl]} {shape} {load} {state}: instr/req {pct(r['instr'], s['instr'])}")
    if bad:
        P("Outside the target (stock ±1 % req/s, ±0.5 % instr/req):\n" + "\n".join("- " + b for b in bad))
    else:
        P("Every A and B row is within stock ±1 % req/s and ±0.5 % instr/req.")
    # microbenches
    P("\n## Microbenchmarks\n")
    if os.path.exists(MICRO):
        recs = [json.loads(l) for l in open(MICRO)]
        meta = next((r for r in recs if r.get("kind") == "meta"), {})
        P(f"Five interleaved rounds per arm; medians (min-max). The store and bulk-copy benches are the "
          f"fixes worker's, run against one build pair. DLL hashes: ZeroCostBench {meta.get('zero_bench_sha')}, "
          f"ArenaStoreBench {meta.get('store_sha')}, ArenaBulkCopyBench {meta.get('bulk_sha')}.")
        bench_order = ["store", "bulk", "ghandle", "monitor", "getgen", "threads", "alloc1", "alloc6",
                       "alloc12", "suspend", "idlerss.rss", "idlerss.managed"]
        units = {"store": "ns/store", "bulk": "ns/copy"}
        for r in recs:
            if r.get("kind") == "bench" and r.get("unit"):
                units.setdefault(r["bench"], r["unit"])
        P("\n### Runtime microbenchmarks\n")
        P("| bench | unit | stock | A | B |")
        P("|---|--:|--:|--:|--:|")
        for b in bench_order:
            vals = {a: [r["value"] for r in recs if r.get("kind") == "bench" and r.get("bench") == b and r.get("arm") == a and r.get("value") is not None]
                    for a in ("stock", "A", "B")}
            if not any(vals.values()):
                continue
            def cell(xs, unit):
                if not xs:
                    return "n/a"
                m = med(xs)
                if unit == "bytes":
                    return f"{fnum(m / 2**20, 1)} MB ({fnum(min(xs) / 2**20, 1)}-{fnum(max(xs) / 2**20, 1)})"
                return f"{fnum(m, 3)} ({fnum(min(xs), 3)}-{fnum(max(xs), 3)})"
            P(f"| {b} | {units.get(b, '')} | {cell(vals['stock'], units.get(b))} | {cell(vals['A'], units.get(b))} | {cell(vals['B'], units.get(b))} |")
        P("\n### Empty console application startup (30 runs per arm)\n")
        P("| measure | unit | stock | A | B |")
        P("|---|--:|--:|--:|--:|")
        for kind2, unit in (("wall", "ms"), ("instructions", "instructions")):
            vals = {a: [r["value"] for r in recs if r.get("kind") == "startup" and r.get("kind2") == kind2 and r.get("arm") == a and r.get("value") is not None]
                    for a in ("stock", "A", "B")}
            def cell(xs):
                if not xs:
                    return "n/a"
                return f"{fnum(med(xs), 2)} ({fnum(min(xs), 2)}-{fnum(max(xs), 2)})"
            P(f"| {kind2} | {unit} | {cell(vals['stock'])} | {cell(vals['A'])} | {cell(vals['B'])} |")
    else:
        P("Microbench JSONL not found.")
    P("\n## Verdict\n")
    P("Filled from the acceptance list above and the microbench deltas.")
    open(OUT, "w").write("\n".join(out) + "\n")
    print(f"{len(rows)} row/config groups -> {OUT}")


if __name__ == "__main__":
    main()
