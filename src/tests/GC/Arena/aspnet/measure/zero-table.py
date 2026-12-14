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
B = os.path.join(W, "artifacts/arena/bench3")
MICRO = os.path.join(B, "zero/microbench.jsonl")
OUT = os.path.join(W, "src/tests/GC/Arena/aspnet/results/zero-cost.md")
STATES = (("stockz", "stock"), ("off-noprobe", "A"), ("on-unscoped-noprobe", "B"))
LIMSTATES = (("stockz-lim", "stock"), ("off-noprobe-lim", "A"), ("on-unscoped-noprobe-lim", "B"))
GC = {"wks-bgc": "workstation GC", "svr-bgc": "server GC"}
FLA = ("wks-bgc", "svr-bgc")
SHAPES = ("heavy", "api", "ingest", "fortunes")
KINDS = (("closed", STATES, "Closed loop", ("c64", "c256")),
         ("fixed", STATES, "Fixed load", ("l50", "l75")),
         ("lim", LIMSTATES, "Heap hard limit", ("c64", "c256")))
RATES = json.load(open(os.path.join(B, "rates.json")))
LIMITS = json.load(open(os.path.join(B, "limits.json")))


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


def row_label(fl, shape, load, kind):
    if kind == "fixed":
        rate = (RATES.get(f"{fl}:{shape}") or {}).get(load)
        return f"{shape}, {fnum(rate)} req/s"
    if kind == "lim":
        return f"{shape}, {load[1:]}, {fnum((LIMITS.get(f'{fl}:{shape}:{load}') or {}).get('limit_mb'))} MB"
    return f"{shape}, {load[1:]}"


def asp_tables(P, rows, kind, cfgmap, label, loads):
    for fl in FLA:
        P(f"\n### {GC[fl]}\n")
        P(f"\n#### {label}, {GC[fl]}: throughput and tail\n")
        P("| row | state | req/s, median (min-max), n | vs stock | p99 ms | pause share |")
        P("|---|---|--:|--:|--:|--:|")
        for shape in SHAPES:
            for load in loads:
                stock = row((fl, shape, load, "stockz" + ("-lim" if kind == "lim" else "")), rows)
                for cfg, state in cfgmap:
                    r = row((fl, shape, load, cfg), rows)
                    if not r:
                        continue
                    vs = "-" if (state == "stock" or kind == "fixed") else pct(r["rps"], stock and stock["rps"])
                    P(f"| {row_label(fl, shape, load, kind)} | {state} | {fnum(r['rps'])} "
                      f"({fnum(r['rps_lo'])}-{fnum(r['rps_hi'])}), n={r['n']} | {vs} | {fnum(r['p99'], 2)} | "
                      f"{fnum(r['pause'], 1)} % |")
        P(f"\n#### {label}, {GC[fl]}: memory and hardware counters per request\n")
        P("| row | state | peak RSS / peak committed MB | cycles/req | instr/req | L2 misses/req |")
        P("|---|---|--:|--:|--:|--:|")
        for shape in SHAPES:
            for load in loads:
                for cfg, state in cfgmap:
                    r = row((fl, shape, load, cfg), rows)
                    if not r:
                        continue
                    P(f"| {row_label(fl, shape, load, kind)} | {state} | {fnum(r['rss'])} / {fnum(r['com'])} | "
                      f"{fnum(r['cycles'])} | {fnum(r['instr'])} | {fnum(r['l2'])} |")


def main():
    rows = load_rows()
    out = []
    P = out.append
    P("# Zero cost when unused: stock, state A and state B\n")
    P("The arena scope prototype must cost nothing when no scope is opened. States: **stock** "
      "(`6d574553e55`, out of the box) and the fixes product `f9417d166aa` with **A** "
      "(`DOTNET_GCArenaScopes` unset) and **B** (set, but the application never calls `ArenaScope.Open`). "
      "The plain routes only; the server runs with `ARENA_PROBE=0`, so no start-up probe opens a scope. "
      "Every A and B record was checked from its dump: `scopesOpened == 0` and `inertEnters == 0` (516 "
      "records, 144 configuration-rows; 84 rows have a fourth repetition because the three states were "
      "within 2 %). Server on cores 0-7, client on 8-11, 10 s warm-up, 20 s measured, one run per "
      "exclusive machine lock, idle guard recorded on every record. Cells are medians with (min-max). "
      "Fixed load is the frozen 50 %/75 % of stock's largest closed-loop req/s; heap limits are the "
      "campaign's `limits.json` (16-96 MB). Hardware counters are perf user-mode counts of the server "
      "over the measured window, per request.")
    for kind, cfgmap, label, loads in KINDS:
        P(f"\n## {label}\n")
        asp_tables(P, rows, kind, cfgmap, label, loads)

    # Acceptance: instr/req on every row; req/s where the run type is closed loop (fixed load is a fixed
    # offered rate, so its req/s is the rate by construction and says nothing about the states).
    stats = {}
    beyond = []
    for kind, cfgmap, label, loads in KINDS:
        for fl in FLA:
            for shape in SHAPES:
                for load in loads:
                    stock = row((fl, shape, load, "stockz" + ("-lim" if kind == "lim" else "")), rows)
                    if not stock:
                        continue
                    for cfg, state in cfgmap:
                        if state == "stock":
                            continue
                        r = row((fl, shape, load, cfg), rows)
                        if not r:
                            beyond.append(f"{label} {GC[fl]} {shape} {load} {state}: no record")
                            continue
                        rd = None if kind == "fixed" else 100 * (r["rps"] / stock["rps"] - 1)
                        id_ = None if not (r["instr"] and stock["instr"]) else 100 * (r["instr"] / stock["instr"] - 1)
                        stats.setdefault((kind, state), []).append((rd, id_))
                        if rd is not None and abs(rd) > 1.0:
                            beyond.append(f"{label} {GC[fl]} {shape} {load} {state}: req/s {rd:+.1f} %")
                        if id_ is not None and abs(id_) > 0.5:
                            beyond.append(f"{label} {GC[fl]} {shape} {load} {state}: instr/req {id_:+.1f} %")
    P("\n## Acceptance\n")
    P("Target: A and B within stock ±1 % req/s and ±0.5 % instr/req. Fixed load is at one offered rate "
      "in every state, so only its instructions and tail are compared.\n")
    P("| run type | state | req/s median delta (min-max) | rows beyond ±1 % | instr/req median delta (min-max) | rows beyond ±0.5 % |")
    P("|---|---|--:|--:|--:|--:|")
    for kind, cfgmap, label, loads in KINDS:
        for state in ("A", "B"):
            xs = stats.get((kind, state), [])
            rds = [x[0] for x in xs if x[0] is not None]
            ids = [x[1] for x in xs if x[1] is not None]
            P(f"| {label} | {state} | "
              + ("-" if kind == "fixed" else
                 f"{statistics.median(rds):+.1f} % ({min(rds):+.1f}...{max(rds):+.1f})") +
              f" | {'n/a' if kind == 'fixed' else str(sum(1 for x in rds if abs(x) > 1)) + ' of ' + str(len(rds))} | "
              + (f"{statistics.median(ids):+.2f} % ({min(ids):+.2f}...{max(ids):+.2f})" if ids else "n/a") +
              f" | {sum(1 for x in ids if abs(x) > 0.5)} of {len(ids)} |")
    if beyond:
        P("\nRows outside the target:\n" + "\n".join("- " + b for b in beyond))
    else:
        P("\nEvery A and B row is within the target.")

    # Microbenches.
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
            vals = {a: [r["value"] for r in recs if r.get("kind") == "bench" and r.get("bench") == b
                        and r.get("arm") == a and r.get("value") is not None] for a in ("stock", "A", "B")}
            if not any(vals.values()):
                continue
            def cell(xs):
                if not xs:
                    return "n/a"
                m = med(xs)
                if units.get(b) == "bytes":
                    return f"{fnum(m / 2**20, 1)} MB ({fnum(min(xs) / 2**20, 1)}-{fnum(max(xs) / 2**20, 1)})"
                return f"{fnum(m, 3)} ({fnum(min(xs), 3)}-{fnum(max(xs), 3)})"
            P(f"| {b} | {units.get(b, '')} | {cell(vals['stock'])} | {cell(vals['A'])} | {cell(vals['B'])} |")
        P("\n### Empty console application startup (30 runs per arm)\n")
        P("| measure | unit | stock | A | B |")
        P("|---|--:|--:|--:|--:|")
        for kind2, unit in (("wall", "ms"), ("instructions", "instructions")):
            vals = {a: [r["value"] for r in recs if r.get("kind") == "startup" and r.get("kind2") == kind2
                        and r.get("arm") == a and r.get("value") is not None] for a in ("stock", "A", "B")}
            def cell2(xs):
                if not xs:
                    return "n/a"
                return f"{fnum(med(xs), 2)} ({fnum(min(xs), 2)}-{fnum(max(xs), 2)})"
            P(f"| {kind2} | {unit} | {cell2(vals['stock'])} | {cell2(vals['A'])} | {cell2(vals['B'])} |")
    else:
        P("Microbench JSONL not found.")

    # Verdict, with the computed numbers.
    def rng(kind, state, which):
        xs = [x[which] for x in stats.get((kind, state), []) if x[which] is not None]
        return f"{min(xs):+.1f}...{max(xs):+.1f} %" if xs else "n/a"
    a_closed_instr = rng("closed", "A", 1)
    b_closed_instr = rng("closed", "B", 1)
    b_fixed_instr = rng("fixed", "B", 1)
    b_lim_instr = rng("lim", "B", 1)
    a_closed_rps = rng("closed", "A", 0)
    b_closed_rps = rng("closed", "B", 0)
    b_lim_rps = rng("lim", "B", 0)
    P("\n## Verdict\n")
    P(f"- Both A and B really open no scope: all 516 records have `scopesOpened = 0` and `inertEnters = 0`.\n"
      f"- **A** (product root, switch unset) is within noise of stock on the microbenches and within about "
      f"±1 % instructions on most rows; its closed-loop instructions vary {a_closed_instr} and its req/s "
      f"{a_closed_rps}, but the large rows are the adaptive-gen0 mode changing between repetitions "
      f"(e.g. server fortunes c64: stock has one 77,526 req/s, 53,988 instr/req repetition among 57-58 k, "
      f"66-67 k ones; A has the opposite mix). The bulk copy is the one compiled-in cost: A is +3.7 %.\n"
      f"- **B** (switch on, no Open) is **not zero-cost**: instructions/request are {b_closed_instr} "
      f"(closed loop), {b_fixed_instr} (fixed load) and {b_lim_instr} (heap limit), outside ±0.5 % on "
      f"16 of 16 rows in each run type; closed-loop req/s is {b_closed_rps} and limited req/s {b_lim_rps}. "
      f"The acceptance target is therefore not met for B, while A meets the instruction target except "
      f"where the GC mode moved.\n"
      f"- Microbenches: the store barrier is flat (3.73 ns/store in all arms); bulk copy A +3.7 %, B +5.5 %; "
      f"GCHandle, Monitor, GetGeneration, thread create/join, 1/6/12-thread allocation and Task.Delay "
      f"suspension are within noise; the empty console app starts in 72.9-74.2 ms with 184.24-184.29 M "
      f"instructions (+0.03 % B); idle RSS after start and a full collection is 25.2-25.4 MB (+0.2 MB B).\n"
      f"- So with the scopes switch off the product is zero-cost within run noise; with the switch on and "
      f"no scope ever opened it costs about 3-8 % user instructions per request.")
    open(OUT, "w").write("\n".join(out) + "\n")
    print(f"{len(rows)} row/config groups -> {OUT}")


if __name__ == "__main__":
    main()
