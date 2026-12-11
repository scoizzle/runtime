#!/usr/bin/env python3
"""Per endpoint: share of flows whose stopping classes (those outside the reclaimable set) are exactly one class."""
import collections, sys
sys.argv = sys.argv  # same inputs as classify.py
import importlib.util
spec = importlib.util.spec_from_file_location("c", __file__.replace("only.py", "classify.py")); c = importlib.util.module_from_spec(spec); spec.loader.exec_module(c)
print("| endpoint | stopped only by completer registration | only by user store | only by completer + user store | only by unclassified | other combinations |")
print("|---|---:|---:|---:|---:|---:|")
for spec_ in sys.argv[1:]:
    label, path = spec_.split("=", 1)
    flows = [f for f in c.parse(path) if f["endpoint"] is not None][100:]
    flows = [f for f in flows if f["region"] is not None]
    cnt = collections.Counter()
    for f in flows:
        stop = frozenset(c.classify(e) for e in f["escapes"]) - c.RECLAIMABLE
        if f["lost"]: stop |= {"unclassified"}
        if not stop: continue
        if stop == {"completer registration"}: cnt["c"] += 1
        elif stop == {"user store"}: cnt["u"] += 1
        elif stop <= {"completer registration", "user store", "unclassified"} and stop >= {"completer registration", "user store"}: cnt["cu"] += 1
        elif stop == {"unclassified"}: cnt["x"] += 1
        else: cnt["o"] += 1
    n = len(flows); P = lambda k: f"{100.0 * cnt[k] / n:.1f}%"
    print(f"| {label} | {P('c')} | {P('u')} | {P('cu')} | {P('x')} | {P('o')} |")
