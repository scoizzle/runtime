#!/usr/bin/env python3
"""Pause against memory (11 December): one row per config in <dir>/runs, median (min-max) over repetitions.
Flow columns: regions released whole (counter 90) and folded (91) per collection, and bytes of open
flows walked per collection (counter 82)."""
import glob, json, os, re, statistics, sys

rows = {}
for d in sys.argv[1:]:
    for f in sorted(glob.glob(os.path.join(d, "runs", "*.json"))):
        cfg = re.sub(r"_r\d+$", "", os.path.basename(f)[:-5])
        r = json.load(open(f))
        s, c = r["server"], r["client"]
        fl = (s.get("arena") or {}).get("flow") or {}
        gcs = s["gen0Count"] + s["gen1Count"] + s["gen2Count"]
        rows.setdefault(cfg, []).append({
            "req/s": c["rps"], "p99 ms": c["latP99Us"] / 1000, "gen0": s["gen0Count"], "gen1": s["gen1Count"], "gen2": s["gen2Count"],
            "pause ms": s["pauseTotalMs"], "pause %": 100 * s["pauseShareWall"], "ms/GC": s["pauseTotalMs"] / gcs if gcs else 0,
            "peak RSS MB": s["peakRssBytes"] / 2**20,
            "released/GC": fl.get("regionsReleased_90", 0) / gcs if gcs else 0,
            "folded/GC": fl.get("regionsFolded_91", 0) / gcs if gcs else 0,
            "walked KB/GC": fl.get("walkedBytes_82", 0) / gcs / 1024 if gcs else 0,
        })
cols = ["peak RSS MB", "pause ms", "pause %", "ms/GC", "gen0", "gen1", "gen2", "req/s", "p99 ms", "released/GC", "folded/GC", "walked KB/GC"]
dig = {"pause %": 2, "p99 ms": 1, "ms/GC": 2, "released/GC": 1, "folded/GC": 2}
print("| config | n | " + " | ".join(cols) + " |")
print("|---|---:|" + "---:|" * len(cols))
for cfg, runs in sorted(rows.items(), key=lambda kv: statistics.median(x["peak RSS MB"] for x in kv[1])):
    cells = []
    for k in cols:
        v = [x[k] for x in runs]
        g = dig.get(k, 0)
        cells.append(f"{statistics.median(v):,.{g}f}" + (f" ({min(v):,.{g}f}–{max(v):,.{g}f})" if len(v) > 1 else ""))
    print(f"| {cfg} | {len(runs)} | " + " | ".join(cells) + " |")
