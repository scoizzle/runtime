#!/usr/bin/env python3
"""Classifies each flow's escapes (measurement 1, t3/arena-measure).

Input: server stderr logs of runs at 1 request in flight, with GCArenaEscapeTrace=2 and
MEASURE_TRACE=1 (runtime 4c32fc09239). Per flow, in order:
  ARENA STORE-ESCAPE token=T seq=S thread=N path=P first=F method=M stored=TYPE dst=D   (0 or more)
  ARENA FLOW-CLOSE token=T reset=R attached=A maxattached=X bytes=B escapes=E lost=L
  APP FLOW path=/x-flow suspended=0|1

Usage: classify.py [--skip N] <label>=<stderr log> ...   (prints markdown; --json FILE for the raw table)
A flow belongs to every class it has an escape in. Classes are decided by the stored object's type and
the store site (method+offset for compiled stores; for the native paths only the path id). A store
whose class cannot be told from these is 'unclassified'.
"""
import collections, json, re, sys

ESC = re.compile(r"ARENA STORE-ESCAPE token=(\d+) seq=(\d+) thread=(\d+) path=(\w+) first=(\d) method=(.*?) stored=(.*?) dst=(\S+) ref=(\S+) dstaddr=(\S+)$")
REGION_SHIFT = 22  # 4 MB basic regions (the default); with GCArenaFlowShared=0 each flow has its own
CLOSE = re.compile(r"ARENA FLOW-CLOSE token=(\d+) reset=(\d) attached=(\d+) maxattached=(\d+) bytes=(-?\d+) escapes=(\d+) lost=(\d+)")
APP = re.compile(r"APP FLOW path=(\S+) suspended=(\d)")

# Classes, decided in this order by the store site (method) and the stored object's type.
# 1. link only: the chain put into its root task's state field.
LINK_SITES = [r"RuntimeAsyncTask`1\[.*\]\.SetContinuationState"]
# 2. frames: a continuation stored anywhere, or anything stored into a continuation by the runtime's
#    own suspension and resumption code (frame links, leaf continuations, resume stubs).
CONTINUATION_TYPES = [r"^Continuation_\d+_\d+_\d+$", r"^System\.Runtime\.CompilerServices\.Continuation$",
                      r"RuntimeAsyncTaskContinuation$", r"ValueTaskSourceContinuation$"]
FRAME_SITES = [r"AsyncHelpers\.AllocContinuation", r"AsyncHelpers\.Suspend", r"AsyncHelpers\.TransparentSuspend",
               r"AsyncHelpers\.ReturnTaskContinuation", r"RuntimeAsyncTaskContinuation[.+]", r"AsyncHelpers\+ValueTaskSourceContinuation\.",
               r"AsyncHelpers\.Await", r"AsyncHelpers\.UnsafeAwait"]
# 3. async machinery of the operation's own chain: its root task or box, the delegate that resumes it,
#    and the execution context (and AsyncLocal map) the flow runs under.
OWN_CHAIN_TYPES = [r"AsyncHelpers\+RuntimeAsyncTask`1", r"AsyncStateMachineBox", r"^System\.Action$", r"MoveNextRunner",
                   r"^System\.Threading\.ExecutionContext$", r"AsyncLocalValueMap", r"^System\.Runtime\.ArenaFlowScope$",
                   r"^System\.Threading\.IAsyncLocal\[\]$"]
# 4. completer registration: an object the operation made, handed to what will complete it.
COMPLETER_SITES = [r"System\.Threading\.TimerQueue\.", r"System\.Threading\.TimerQueueTimer\.", r"ThreadPoolWorkQueue",
                   r"System\.Threading\.ThreadPool\.", r"Task\.AddTaskContinuation", r"Task\.AddCompletionAction",
                   r"Task\.UnsafeSetContinuationForAwait", r"Task\.SetContinuationForAwait", r"PipeAwaitable",
                   r"ManualResetValueTaskSourceCore`1.*OnCompleted", r"System\.Net\.Sockets\.", r"SynchronizationContext",
                   r"CancellationTokenSource.*(Register|CallbackNode|Registrations)", r"SocketAwaitableEventArgs",
                   r"ThreadPoolValueTaskSource"]
# Native store paths (erect: C++ stores and interlocked operations; bulk: copies) give no site.


def anymatch(pats, s):
    return any(re.search(p, s) for p in pats)


def classify(e):
    """One escape -> class name."""
    stored, site = e["stored"], e["method"]
    if anymatch(LINK_SITES, site):
        return "link only"
    if anymatch(CONTINUATION_TYPES, stored) or anymatch(FRAME_SITES, site):
        return "frames"
    if anymatch(OWN_CHAIN_TYPES, stored):
        return "async machinery (own chain)"
    # Stored types whose store outside the flow's region can only be one thing, whatever site the
    # inliner reports (TimerQueue.LinkTimer, inlined into DelayPromise..ctor, is reported there).
    if stored == "System.Threading.TimerQueueTimer":
        return "completer registration"          # linked into a TimerQueue (or a neighbour timer)
    if stored == "Microsoft.Win32.SafeHandles.SafeFileHandle+ThreadPoolValueTaskSource":
        return "completer registration"          # queued to the thread pool / cached on the handle
    if stored.startswith("System.Threading.CancellationTokenSource+") and anymatch([r"CancellationToken", r"PrepareCancellationTokenSource"], site):
        return "completer registration"          # registration into the client's pending-requests source
    if stored.startswith("System.Collections.Concurrent.ConcurrentStack`1+Node[System.Net.Http.HttpConnection]"):
        return "user store"                      # the connection pool's idle stack (node made in the flow)
    if re.search(r"ConcurrentQueue", site):
        return "user store"                      # a ConcurrentQueue (here: the test app's completer queue)
    if site.startswith("native:"):
        return "unclassified"
    if anymatch(COMPLETER_SITES, site):
        return "completer registration"
    if re.search(r"Task|Awaiter|Promise|TaskCompletionSource|ValueTaskSource", stored):
        return "async machinery (other)"
    return "user store"


RECLAIMABLE = {"link only", "frames", "async machinery (own chain)"}
ORDER = ["link only", "frames", "async machinery (own chain)", "async machinery (other)",
         "completer registration", "user store", "unclassified"]


def parse(path):
    flows, pending = [], []
    cur = None
    for line in open(path, errors="replace"):
        line = line.rstrip("\n")
        m = ESC.search(line)
        if m:
            t, s, th, p, f, meth, st, d, ref, dsta = m.groups()
            pending.append({"token": int(t), "seq": int(s), "thread": int(th), "path": p, "first": int(f),
                            "method": meth, "stored": st, "dst": d, "region": (int(ref, 16) if ref.startswith("0x") else 0) >> REGION_SHIFT,
                            "dstregion": (int(dsta, 16) if dsta.startswith("0x") else 0) >> REGION_SHIFT})
            continue
        m = CLOSE.search(line)
        if m:
            t, r, a, x, b, n, lost = (int(v) for v in m.groups())
            mine = [e for e in pending if e["token"] == t]
            # The flow's region: that of the context its Begin stored into the thread (always its first
            # recorded store). Stores of objects in other regions are older flows' objects, recorded
            # because a retired flow's regions stay arena regions until the next GC decides them.
            begin = sorted((e for e in mine if e["stored"] == "System.Threading.ExecutionContext" and
                            re.search(r"ArenaFlowScope\.BeginCore|ExecutionContext\.SetLocalValue|AsyncLocal`1.*set_Value", e["method"])),
                           key=lambda e: e["seq"])
            region = begin[0]["region"] if begin else None
            cur = {"token": t, "reset": r, "attached": a, "maxattached": x, "bytes": b,
                   "escapes": [e for e in mine if region is not None and e["region"] == region],
                   "older": sum(1 for e in mine if region is None or e["region"] != region),
                   "region": region, "lost": lost, "endpoint": None, "suspended": None}
            pending = []
            flows.append(cur)
            continue
        m = APP.search(line)
        if m and cur is not None and cur["endpoint"] is None:
            cur["endpoint"], cur["suspended"] = m.group(1), int(m.group(2))
    return flows


def main():
    args = sys.argv[1:]
    skip, jout, census = 100, None, False
    while args and args[0].startswith("--"):
        if args[0] == "--skip":
            skip = int(args[1]); args = args[2:]
        elif args[0] == "--census":
            census = True; args = args[1:]
        elif args[0] == "--json":
            jout = args[1]; args = args[2:]
    rows, raw = [], {}
    for spec in args:
        label, path = spec.split("=", 1)
        allflows = [f for f in parse(path) if f["endpoint"] is not None][skip:]
        flows = [f for f in allflows if f["region"] is not None]
        noregion = len(allflows) - len(flows)
        n = len(flows)
        if n == 0:
            rows.append(f"| {label} | 0 | | | | | | | |")
            continue
        cls_flows = collections.Counter()
        pairs = collections.defaultdict(collections.Counter)
        reclaim = 0
        for f in flows:
            classes = set()
            for e in f["escapes"]:
                c = classify(e)
                e["class"] = c
                classes.add(c)
                pairs[c][(e["stored"], e["method"] if not e["method"].startswith("native:") else e["path"] + ":" + e["method"], e["dst"])] += 1
            if f["lost"]:
                classes.add("unclassified")
            f["classes"] = sorted(classes)
            if not classes:
                cls_flows["none"] += 1
            for c in classes:
                cls_flows[c] += 1
            if classes <= RECLAIMABLE:
                reclaim += 1
            if f["attached"] > 1:
                cls_flows["other thread attached at close"] += 1
        if census:
            cc = collections.Counter((e["class"], e["path"], re.sub(r"\+0x[0-9a-f]+$", "", e["method"]) if not e["method"].startswith("native:") else "native", e["stored"], e["dst"]) for f in flows for e in f["escapes"])
            print(f"## census {label} ({n} flows)")
            for k, v in cc.most_common(60):
                print(f"{v:7d} {v / n:6.2f}/flow  " + " | ".join(k))
        bytes_all = sum(f["bytes"] for f in flows)
        bytes_reclaim = sum(f["bytes"] for f in flows if set(f["classes"]) <= RECLAIMABLE)
        raw[label] = {"bytesPerFlowMean": bytes_all / n, "bytesReclaimShare": bytes_reclaim / bytes_all if bytes_all else 0, "flows": n, "olderPerFlow": sum(f["older"] for f in flows) / n, "noRegion": noregion, "classes": dict(cls_flows), "reclaimable": reclaim,
                      "suspended": sum(f["suspended"] for f in flows), "reset": sum(f["reset"] for f in flows),
                      "maxattachedMax": max(f["maxattached"] for f in flows),
                      "bytesMedian": sorted(f["bytes"] for f in flows)[n // 2],
                      "escapesPerFlowMedian": sorted(len(f["escapes"]) for f in flows)[n // 2],
                      "lostFlows": sum(1 for f in flows if f["lost"]),
                      "top": {c: [[list(k), v] for k, v in pairs[c].most_common(5)] for c in pairs}}
    if jout:
        json.dump(raw, open(jout, "w"), indent=1)
    P = lambda k, n: f"{100.0 * k / n:.1f}%"
    print("| endpoint | flows | older flows' stores per flow (excluded) | suspended | reset at close | mean bytes/flow | share of bytes in reclaimable flows | median bytes | median escapes/flow | **reclaimable whole by the concept** | " +
          " | ".join(["none"] + ORDER + ["other thread attached at close"]) + " |")
    print("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|" + "---:|" * (len(ORDER) + 2))
    for label, d in raw.items():
        n = d["flows"]
        print(f"| {label} | {n} | {d['olderPerFlow']:.1f} | {P(d['suspended'], n)} | {P(d['reset'], n)} | {d['bytesPerFlowMean']:,.0f} | {100 * d['bytesReclaimShare']:.1f}% | {d['bytesMedian']:,} | {d['escapesPerFlowMedian']} | **{P(d['reclaimable'], n)}** | " +
              " | ".join(P(d["classes"].get(c, 0), n) for c in ["none"] + ORDER + ["other thread attached at close"]) + " |")
    print()
    for label, d in raw.items():
        print(f"\n### {label}: five most frequent (stored type, store site, destination) per stopping class\n")
        for c in ORDER:
            if c in RECLAIMABLE or c not in d["top"]:
                continue
            print(f"- **{c}** (in {P(d['classes'].get(c, 0), d['flows'])} of flows):")
            for (stored, site, dst), v in d["top"][c]:
                print(f"  - {v}× `{stored}` at `{site}` into {dst}")


if __name__ == "__main__":
    main()
