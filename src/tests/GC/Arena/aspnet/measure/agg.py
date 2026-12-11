#!/usr/bin/env python3
"""Measurement 1 at 64 in flight: the build's own flow counters per endpoint (no attribution)."""
import glob, json, os, sys
d = sys.argv[1]
print("| endpoint | requests | flows closed (72) | reset at close (fast close, 88) | retired then reclaimed whole by marking (73) | retired then folded with survivors (74) | closed with another thread attached (95) | attaches per flow (79) | fan-out attaches (80) | first escapes by path: store/handle/syncblock (43/44/45) | GCs |")
print("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
for f in sorted(glob.glob(os.path.join(d, "*.json"))):
    r = json.load(open(f)); s = r["server"]; a = s["arena"]; fl = a["flow"]; e = a["escapesByPath"]
    n = fl["closed_72"] or 1
    P = lambda k: f"{100.0 * fl[k] / n:.1f}%"
    print(f"| {os.path.basename(f)[:-5]} | {r['client']['requests']:,} | {fl['closed_72']:,} | {P('fastCloses_88')} | {P('reclaimedWhole_73')} | {P('foldedSurvivors_74')} | {P('closeAttached_95')} | {fl['attaches_79'] / n:.2f} | {fl['fanoutAttaches_80']:,} | {e['store_43']}/{e['handle_44']}/{e['syncblock_45']} | {s['gen0Count'] + s['gen1Count'] + s['gen2Count']} |")
