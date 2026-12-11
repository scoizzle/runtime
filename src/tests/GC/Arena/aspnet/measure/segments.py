#!/usr/bin/env python3
"""Store-and-restore question (11 December): per flow, the segment allocated after its last real resume,
and whether anything allocated in it escaped. Input: server stderr of trace runs at 1 in flight on the
runtime with ARENA FLOW-MARK lines (t3/arena-measure 81a69fb6880).

Per flow (escapes attributed by region, as classify.py):
  attach points = switches TO this flow (after = the context's allocation pointer, the flow's travelling block)
  detach points = switches away while in this flow (before = the allocation pointer at the suspension)
  end           = the closer's allocation pointer at close
Segments: [begin attach, first detach), [attach k, detach k+1), ..., [last attach, end).
A segment is clean when no recorded escape stores an object whose address lies in it.
Usage: segments.py [--skip N] label=log ...  (markdown to stdout)"""
import collections, re, sys, importlib.util

spec = importlib.util.spec_from_file_location("c", __file__.replace("segments.py", "classify.py"))
c = importlib.util.module_from_spec(spec); spec.loader.exec_module(c)
MARK = re.compile(r"ARENA FLOW-MARK token=(\d+) seq=(\d+) thread=(\d+) kind=(\w+) to=(\d+) before=(\S+) after=(\S+)")


def h(x):
    return int(x, 16) if x.startswith("0x") else 0


def parse(path):
    flows, esc, marks, cur = [], [], [], None
    for line in open(path, errors="replace"):
        m = c.ESC.search(line)
        if m:
            t, s, th, p, f, meth, st, d, ref, dsta = m.groups()
            esc.append({"token": int(t), "seq": int(s), "thread": int(th), "path": p, "method": meth, "stored": st, "dst": d,
                        "addr": h(ref), "region": h(ref) >> c.REGION_SHIFT})
            continue
        m = MARK.search(line)
        if m:
            t, s, th, kind, to, before, after = m.groups()
            marks.append({"token": int(t), "seq": int(s), "thread": int(th), "kind": kind, "to": int(to), "before": h(before), "after": h(after)})
            continue
        m = c.CLOSE.search(line)
        if m:
            tok = int(m.group(1))
            mine = [e for e in esc if e["token"] == tok]
            mk = sorted([x for x in marks if x["token"] == tok], key=lambda x: x["seq"])
            esc, marks = [], []
            begin = sorted((e for e in mine if e["stored"] == "System.Threading.ExecutionContext" and
                            re.search(r"ArenaFlowScope\.BeginCore|ExecutionContext\.SetLocalValue|AsyncLocal`1.*set_Value", e["method"])),
                           key=lambda e: e["seq"])
            cur = {"token": tok, "bytes": int(m.group(5)), "region": begin[0]["region"] if begin else None, "esc": mine, "marks": mk,
                   "endpoint": None}
            flows.append(cur)
            continue
        m = c.APP.search(line)
        if m and cur is not None and cur["endpoint"] is None:
            cur["endpoint"], cur["suspended"] = m.group(1), int(m.group(2))
    return flows


BOUND = "last"
MEM_OFFSET = 0x98  # a region's first object (heap_segment_mem): the end of every flow that allocated nothing


def segments(f, bound="last"):
    """Returns ([start, end) segments, cut count) or None. A cut is a detach followed later by an attach
    to the same flow (any thread: at one request in flight the resume often runs on the same pool
    thread). The trace cannot tell a real suspension from an execution-context switch, so every pair is a
    cut: the final segment so found is the smallest the design could have. bound="first" instead keeps only
    the first cut (everything after the first resume as one segment): the largest."""
    R = f["region"]
    base = R << c.REGION_SHIFT
    inR = lambda a: a != 0 and (a >> c.REGION_SHIFT) == R
    ends = [x for x in f["marks"] if x["kind"] == "end" and inR(x["before"])]
    if not ends:
        return None
    end = ends[-1]["before"]
    cuts, pending = [], None
    for x in f["marks"]:
        if x["kind"] == "end":
            continue
        if x["to"] == f["token"]:
            if pending is not None:
                cuts.append(pending)
            pending = None
        elif inR(x["before"]):
            pending = x["before"]
    cuts = sorted(set(cuts))
    if bound == "first":
        cuts = cuts[:1]
    bounds = [base + MEM_OFFSET] + cuts + [end]
    segs = [[bounds[i], bounds[i + 1]] for i in range(len(bounds) - 1) if bounds[i + 1] >= bounds[i]]
    return segs, len(cuts)


def main():
    args = sys.argv[1:]
    skip = 100
    global BOUND
    if args and args[0].startswith("--bound="):
        BOUND = args[0].split("=", 1)[1]; args = args[1:]
    if args and args[0] == "--skip":
        skip = int(args[1]); args = args[2:]
    print("| endpoint | flows | detach/attach pairs per flow (cuts) | flows with a cut | flows with a clean final segment (any escape counts) | the same, frames and link exempt | mean bytes per flow | mean bytes in the final segment | share of all bytes in clean final segments | flows without usable marks |")
    print("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    detail = {}
    for spec_ in args:
        label, path = spec_.split("=", 1)
        flows = [f for f in parse(path) if f["endpoint"] is not None and f["region"] is not None][skip:]
        n = len(flows); bad = 0; susp = 0; nsusp = 0; clean = 0; clean_x = 0; tot = 0; fin = 0; recl = 0
        stop = collections.Counter(); pairs = collections.Counter(); multi = collections.Counter()
        for f in flows:
            sr = segments(f, BOUND)
            if not sr:
                bad += 1
                continue
            segs, ncut = sr
            mine = [e for e in f["esc"] if e["region"] == f["region"]]
            total = segs[-1][1] - segs[0][0]
            last = segs[-1]
            in_last = [e for e in mine if last[0] <= e["addr"] < last[1]]
            classes = {c.classify(e) for e in in_last}
            susp += ncut; nsusp += 1 if ncut else 0
            tot += total; fin += last[1] - last[0]
            if not in_last:
                clean += 1; recl += last[1] - last[0]
            if classes <= {"link only", "frames"}:
                clean_x += 1
            for k in classes:
                stop[k] += 1
            for e in in_last:
                pairs[(c.classify(e), e["stored"], re.sub(r"\+0x[0-9a-f]+$", "", e["method"]) if not e["method"].startswith("native:") else e["path"] + ":native")] += 1
            if len(segs) > 2:
                for i, s in enumerate(segs):
                    multi[(i, any(s[0] <= e["addr"] < s[1] for e in mine))] += 1
        m = n - bad
        P = lambda k: f"{100.0 * k / m:.1f}%" if m else "n/a"
        print(f"| {label} | {m} | {susp / m if m else 0:.2f} | {P(nsusp)} | {P(clean)} | {P(clean_x)} | {tot / m if m else 0:,.0f} | {fin / m if m else 0:,.0f} | "
              f"{100.0 * recl / tot if tot else 0:.1f}% | {bad} |")
        detail[label] = (m, stop, pairs, multi)
    for label, (m, stop, pairs, multi) in detail.items():
        if not m:
            continue
        print(f"\n### {label}: what stops the final segment\n")
        for k, v in stop.most_common():
            print(f"- {k}: {100.0 * v / m:.1f}% of flows")
        for (cl, st, site), v in pairs.most_common(6):
            print(f"  - {v}× [{cl}] `{st}` at `{site}`")
        if multi:
            print(f"\nsegments of flows with more than one suspension (index: dirty / total):")
            idx = sorted({i for i, _ in multi})
            print("  " + ", ".join(f"{i}: {multi[(i, True)]}/{multi[(i, True)] + multi[(i, False)]}" for i in idx))


if __name__ == "__main__":
    main()
