#!/usr/bin/env python3
"""The bench2 report from final.py's run records (artifacts/arena/final/runs): for every flavour, shape and
in-flight count, the rows stock, matched stock, off and on as median (min-max) of the repetitions, and
`on` against stock and against matched stock.

  bench2-table.py [--shapes api,fortunes,ingest,heavy] [--runs DIR]

Matched stock is stock-gen0 (the probed gen0 budget). Where the probe ended at the smallest budget there is
a stock-gen0x row as well (the next budget up); the one whose median peak resident memory is closer to
`on` is the match, and the other is printed and marked "(not the match)". When the two are within 1 MB
of each other in that distance (memory does not tell them apart), the larger budget is the match: it is
stock's better result, so the comparison errs against the scopes; the summary gives both.
A repetition counts as odd when its req/s is more than 5% from its row's median; they are listed, not removed."""
import glob, json, os, re, statistics, sys

W = os.path.abspath(os.path.join(os.path.dirname(__file__), "../../../../../.."))
arg = lambda k, d=None: sys.argv[sys.argv.index(k) + 1] if k in sys.argv else d
RUNS = arg("--runs", os.path.join(W, "artifacts/arena/final/runs"))
SHAPES = arg("--shapes", "api,fortunes,ingest,heavy").split(",")
CONFIGS = ("stock", "stock-direct", "stock-gen0", "stock-gen0x", "off", "on", "on-open")


def fmt(v):
    return f"{v:,.0f}" if abs(v) >= 100 else (f"{v:,.2f}" if abs(v) >= 1 else f"{v:.3f}")


def med(xs):
    return f"{fmt(statistics.median(xs))} ({fmt(min(xs))}-{fmt(max(xs))})"


rows = {}
for p in sorted(glob.glob(os.path.join(RUNS, "asp-*-r[0-9]*.json"))):
    if p.endswith(".client.json"):
        continue
    r = json.load(open(p))
    m = re.match(r"asp-(wks|svr)-(bgc|nobgc)-(\w+)-c(\d+)-(.+)-r(\d+)$", r["name"])
    if not m or m.group(3) not in SHAPES or m.group(5) not in CONFIGS:
        continue
    key = (f"{m.group(1)}-{m.group(2)}", m.group(3), int(m.group(4)), m.group(5))
    if not r.get("ok"):
        print(f"NOT OK, excluded: {r['name']}")
        continue
    s, c, a = r["server"], r["client"], r.get("arena") or {}
    rows.setdefault(key, []).append({
        "name": r["name"], "gen0": r.get("gen0_mb"), "rps": c["rps"], "pause": 100 * s["pauseShareWall"], "p99": c["latP99Us"] / 1000,
        "rss": s["peakRssBytes"] / 2**20, "com": s["peakCommittedBytes"] / 2**20, "bpr": s["bytesPerRequest"],
        "gcs": s["gen0Count"] + s["gen1Count"] + s["gen2Count"], "bgc": (s.get("recordedByKind") or [0, 0, 0])[2],
        "reset": 100 * a["scopesReset"] / a["scopesClosed"] if a.get("scopesClosed") else None})

M = lambda key, col: statistics.median(x[col] for x in rows[key])
print("| GC | shape | in flight | configuration | n | req/s | pause share % | p99 ms | peak RSS MB | peak committed MB | bytes/request | GCs | scopes reset % |")
print("|---|---|--:|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|")
summary, odd = [], []
for fl in ("wks-bgc", "svr-bgc"):
    for shape in SHAPES:
        for conc in (64, 256):
            k = lambda cfg: (fl, shape, conc, cfg)
            if k("on") not in rows:
                continue
            match = "stock-gen0"
            other = ""
            if k("stock-gen0x") in rows:
                if abs(M(k("stock-gen0x"), "rss") - M(k("on"), "rss")) < abs(M(k("stock-gen0"), "rss") - M(k("on"), "rss")) + 1:
                    match = "stock-gen0x"
                o = "stock-gen0" if match == "stock-gen0x" else "stock-gen0x"
                other = f" ({100 * (M(k('on'), 'rps') / M(k(o), 'rps') - 1):+.1f}% vs gen0 {rows[k(o)][0]['gen0']} MB)"
            for cfg in CONFIGS:
                if k(cfg) not in rows:
                    continue
                xs = rows[k(cfg)]
                label = cfg
                if cfg.startswith("stock-gen0"):
                    label = f"stock, gen0 {xs[0]['gen0']} MB" + (" (matched)" if cfg == match else " (not the match)")
                reset = med([x["reset"] for x in xs]) if xs[0]["reset"] is not None else ""
                print(f"| {fl} | {shape} | {conc} | {label} | {len(xs)} | " + " | ".join(med([x[c] for x in xs]) for c in ("rps", "pause", "p99", "rss", "com", "bpr", "gcs")) + f" | {reset} |")
                mrps = M(k(cfg), "rps")
                odd += [f"{x['name']} ({x['rps']:,.0f} req/s against the row's median {mrps:,.0f})" for x in xs if abs(x["rps"] / mrps - 1) > 0.05]
            d = lambda cfg, col: M(k("on"), col) / M(k(cfg), col) - 1
            summary.append(f"| {fl} | {shape} | {conc} | {M(k('on'), 'bpr') / 1024:.1f} | {100 * d('stock', 'rps'):+.1f}% | {100 * d(match, 'rps'):+.1f}%{other} | "
                           f"{M(k('on'), 'pause'):.2f} / {M(k(match), 'pause'):.2f} / {M(k('stock'), 'pause'):.2f} | "
                           f"{M(k('on'), 'p99'):.2f} / {M(k(match), 'p99'):.2f} / {M(k('stock'), 'p99'):.2f} | "
                           f"{M(k('on'), 'rss'):.0f} / {M(k(match), 'rss'):.0f} / {M(k('stock'), 'rss'):.0f} | "
                           f"{M(k('on'), 'com'):.0f} / {M(k(match), 'com'):.0f} / {M(k('stock'), 'com'):.0f} | {100 * (M(k('off'), 'rps') / M(k('stock'), 'rps') - 1):+.1f}% |")
print("\n`on` against stock and against matched stock (medians; the three-part cells are on / matched stock / stock):\n")
print("| GC | shape | in flight | KB/request | req/s, on vs stock | req/s, on vs matched stock | pause share % | p99 ms | peak RSS MB | peak committed MB | req/s, off vs stock |")
print("|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|")
print("\n".join(summary))
print("\nOdd repetitions (req/s more than 5% from the row's median; kept in the medians):")
print("\n".join("- " + o for o in odd) if odd else "- none")
print(f"\nRuns: {sum(len(xs) for xs in rows.values())}. Background GCs the server recorded in the measured windows, by shape: "
      + ", ".join(f"{sh} {sum(x['bgc'] for key, xs in rows.items() if key[1] == sh for x in xs)}" for sh in SHAPES))
