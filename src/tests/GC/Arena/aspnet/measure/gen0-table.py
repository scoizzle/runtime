#!/usr/bin/env python3
"""Measurement 2 table: median (min-max) over the repetitions of each config in <dir>/runs."""
import glob, json, os, re, statistics, sys

d = sys.argv[1]
rows = {}
for f in sorted(glob.glob(os.path.join(d, "runs", "*.json"))):
    name = os.path.basename(f)[:-5]
    cfg = re.sub(r"_r\d+$", "", name)
    r = json.load(open(f))
    s, c = r["server"], r["client"]
    rows.setdefault(cfg, []).append({
        "req/s": c["rps"], "p99 ms": c["latP99Us"] / 1000, "gen0": s["gen0Count"], "gen1": s["gen1Count"], "gen2": s["gen2Count"],
        "pause ms": s["pauseTotalMs"], "pause share %": 100 * s["pauseShareWall"], "peak RSS MB": s["peakRssBytes"] / 2**20,
    })
cols = ["req/s", "p99 ms", "gen0", "gen1", "gen2", "pause ms", "pause share %", "peak RSS MB"]
print("| config | n | " + " | ".join(cols) + " |")
print("|---|---:|" + "---:|" * len(cols))
for cfg, runs in rows.items():
    cells = []
    for k in cols:
        v = [x[k] for x in runs]
        dig = 2 if k in ("p99 ms", "pause share %") else 0
        cells.append(f"{statistics.median(v):,.{dig}f} ({min(v):,.{dig}f}–{max(v):,.{dig}f})")
    print(f"| {cfg} | {len(runs)} | " + " | ".join(cells) + " |")
