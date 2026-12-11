#!/usr/bin/env python3
"""Measurement 4 (hardware counters). Every run takes the machine lock exclusively (LOCK bash -c).
Usage: m4.py loops|syscall|aspnet|record|table [--reps N]
Inputs under artifacts/arena/m4 (roots, FoldCost.dll, harness); outputs under artifacts/arena/m4/runs."""
import json, os, re, shlex, subprocess, sys, time

W = os.path.abspath(os.path.join(os.path.dirname(__file__), "../../../../../.."))
O = os.path.join(W, "artifacts/arena/m4")
R = os.path.join(O, "runs")
LOCK = os.environ.get("LOCK", "")
ROOTS = {k: os.path.join(O, "roots", v) for k, v in
         {"stock": "stock-6d574553e55", "branch": "branch-35659b8a19b", "prerule": "prerule-7886728db6b",
          "asp-stock": "asp-stock", "asp-branch": "asp-branch", "asp-client": "asp-client",
          "branch-sym": "branch-35659b8a19b-sym", "asp-branch-sym": "asp-branch-sym"}.items()}
FC = os.path.join(O, "FoldCostM4.dll")  # FoldCost with tolerant API binding (runs on stock); same loop body
H = os.path.join(O, "harness")
HW = ("cycles,instructions,L1-dcache-loads,L1-dcache-load-misses,dTLB-load-misses,l2_cache_req_stat.ic_dc_miss_in_l2,"
      "r0843,r0243,cache-misses,page-faults,context-switches,cpu-migrations")
NAMES = {"r0843": "fills_dram", "r0243": "fills_other_cache", "l2_cache_req_stat.ic_dc_miss_in_l2": "l2_miss"}
TP = ("syscalls:sys_enter_madvise,syscalls:sys_enter_mprotect,syscalls:sys_enter_mmap,syscalls:sys_enter_munmap,"
      "tlb:tlb_flush,page-faults,context-switches,cpu-migrations,dTLB-load-misses")
BASE_ENV = f"env -i HOME={os.environ['HOME']} PATH=/usr/bin:/bin DOTNET_DbgEnableMiniDump=0 DOTNET_gcConcurrent=0"


def locked(cmd, timeout=None):
    """Run cmd (a shell string) under the machine lock, exclusively. No timeout here: the wait for the
    lock can be long; the workloads carry their own `timeout`."""
    full = [LOCK, "bash", "-c", cmd] if LOCK else ["bash", "-c", cmd]
    return subprocess.run(full, capture_output=True, text=True, timeout=timeout)


def parse_perf(path):
    out = {}
    for line in open(path):
        if not line.strip() or line.startswith("#"):
            continue
        f = line.strip().split(",")
        if len(f) < 3:
            continue
        val, ev = f[0], f[2]
        ev = ev.split("/")[0] if ev.startswith("cpu/") else ev
        if val.startswith("<"):
            continue
        out[NAMES.get(ev, ev)] = float(val)
    return out


def parse_result(text):
    m = re.search(r"RESULT .*", text)
    if not m:
        return None
    d = dict(kv.split("=", 1) for kv in m.group(0).split()[1:] if "=" in kv)
    return d


def loop_run(name, root, gc, mix, nbytes, threads, scopes, events=HW, sudo_tp=False, seconds=10, extra=""):
    os.makedirs(R, exist_ok=True)
    pf = os.path.join(R, name + ".perf")
    env = f"{BASE_ENV} DOTNET_gcServer={gc}" + (" DOTNET_GCArenaScopes=1" if scopes else "") + (" " + extra if extra else "")
    done = os.path.join(R, name + ".json")
    if os.path.exists(done):
        old = json.load(open(done))
        if old.get("rc") == 100 and old.get("perf"):
            return old
    work = f"timeout 180 {ROOTS[root]}/corerun {FC} --mix {mix} --bytes {nbytes} --threads {threads} --iters 100000000 --seconds {seconds}"
    if sudo_tp:
        cmd = f"sudo -n perf stat -x, -o {pf} -e {events} -- sudo -n -u scot {env} {work}"
    else:
        cmd = f"{env} perf stat -x, -o {pf} -e {events} -- {work}"
    t0 = time.strftime("%H:%M:%S")
    p = locked(cmd)
    res = parse_result(p.stdout)
    rec = {"name": name, "start": t0, "dll": os.path.basename(FC), "root": root, "gc": gc, "mix": mix, "bytes": nbytes, "threads": threads, "scopes": scopes,
           "rc": p.returncode, "result": res, "perf": parse_perf(pf) if os.path.exists(pf) else None, "stderr": p.stderr[-2000:]}
    json.dump(rec, open(os.path.join(R, name + ".json"), "w"), indent=1)
    print(f"[{t0}] {name} rc={p.returncode} iters={res and res.get('iters')}", flush=True)
    return rec


def loops(reps):
    variants = [("stock", "plain-reset", False), ("off", "plain-reset", False), ("on", "reset", True)]
    for rep in range(reps):
        for gc in (0, 1):
            for nbytes in (1024, 102400):
                for threads in (1, 6, 12, 16):
                    for label, mix, scopes in variants:
                        root = "stock" if label == "stock" else "branch"
                        loop_run(f"loop-{label}-{'svr' if gc else 'wks'}-b{nbytes}-t{threads}-r{rep}", root, gc, mix, nbytes, threads, scopes)


def syscall(reps):
    for rep in range(reps):
        for root in ("prerule", "branch"):
            for gc in (1, 0):
                loop_run(f"sys-{root}-{'svr' if gc else 'wks'}-alt3-t16-r{rep}", root, gc, "alt --controls 2", 0, 16, True,
                         events=TP, sudo_tp=True)
            loop_run(f"sys-{root}-svr-reset1k-t16-r{rep}", root, 1, "reset", 1024, 16, True, events=TP, sudo_tp=True)


def aspnet_run(name, root, env_extra, path, conc, warm=10, dur=20):
    """Server on cores 0-7 under perf stat -p for the measured window; client on 8-11."""
    os.makedirs(R, exist_ok=True)
    pf = os.path.join(R, name + ".perf")
    cj = os.path.join(R, name + ".client.json")
    sl = os.path.join(R, name + ".server.log")
    server = (f"{BASE_ENV} DOTNET_gcServer=1 {env_extra} ASPNETCORE_URLS=http://127.0.0.1:5077 "
              f"taskset -c 0-7 {ROOTS[root]}/dotnet {H}/server/bin/Release/net12.0/Server.dll")
    client = (f"{BASE_ENV} taskset -c 8-11 {ROOTS['asp-client']}/dotnet {H}/client/bin/Release/net12.0/Client.dll "
              f"--url http://127.0.0.1:5077 --path {path} --conc {conc} --warmup {warm} --duration {dur} --out {cj}")
    script = f"""
{server} > {sl} 2>&1 &
S=$!
for i in $(seq 150); do curl -s -o /dev/null http://127.0.0.1:5077/ctl/ping && break; sleep 0.2; done
PID=$(pgrep -P $S -f Server.dll || echo $S)
PID=$(pgrep -f 'harness/server/bin/Release/net12.0/Server.dll' | head -1)
{client} > {R}/{name}.client.log 2>&1 &
C=$!
sleep {warm + 0.5}
perf stat -x, -o {pf} -e {HW} -p $PID -- sleep {dur - 1}
wait $C; echo client=$?
kill -TERM $S; wait $S 2>/dev/null
"""
    t0 = time.strftime("%H:%M:%S")
    p = locked(script)
    rec = {"name": name, "start": t0, "root": root, "env": env_extra, "path": path, "conc": conc, "window_s": dur - 1,
           "rc": p.returncode, "out": p.stdout[-500:], "perf": parse_perf(pf) if os.path.exists(pf) else None}
    if os.path.exists(cj):
        c = json.load(open(cj))
        rec["client"] = c["client"]
        s = c["server"]
        rec["server"] = {k: s.get(k) for k in ("rps", "requests", "gen0Count", "gen1Count", "gen2Count", "pauseTotalMs", "pauseShareWall", "peakRssBytes", "allocatedBytes")}
    json.dump(rec, open(os.path.join(R, name + ".json"), "w"), indent=1)
    print(f"[{t0}] {name} rc={p.returncode} rps={rec.get('client', {}).get('rps')}", flush=True)
    return rec


def aspnet(reps, gen0_by_conc):
    for rep in range(reps):
        for conc in (64, 256):
            g = gen0_by_conc[conc]
            aspnet_run(f"asp-branch-scoped-c{conc}-r{rep}", "asp-branch", "DOTNET_GCArenaScopes=1", "/heavy-sync-scoped", conc)
            aspnet_run(f"asp-branch-unscoped-c{conc}-r{rep}", "asp-branch", "", "/heavy-sync", conc)
            aspnet_run(f"asp-stock-c{conc}-r{rep}", "asp-stock", "", "/heavy-sync", conc)
            aspnet_run(f"asp-stock-gen0{g}-c{conc}-r{rep}", "asp-stock", f"DOTNET_GCgen0size={hex(g << 20)} DOTNET_GCgen0MaxBudget={hex(g << 20)}", "/heavy-sync", conc)


def record():
    """perf record -g: the 1 KB reset loop at 12 and 16 threads (cycles; and fills from other caches),
    and the scoped ASP.NET server at 256 in flight."""
    os.makedirs(R, exist_ok=True)
    for threads in (12,):
        for ev in ("cycles", "r0243"):
            d = os.path.join(R, f"rec-loop-on-svr-b1024-t{threads}-{ev}.data")
            env = f"{BASE_ENV} DOTNET_gcServer=1 DOTNET_GCArenaScopes=1 DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0"
            cmd = (f"{env} perf record -e {ev} -c {'1000003' if ev == 'cycles' else '2003'} -g -o {d} -- "
                   f"{ROOTS['branch-sym']}/corerun {FC} --mix reset --bytes 1024 --threads {threads} --iters 100000000 --seconds 8")
            p = locked(cmd)
            print(f"record {d} rc={p.returncode} {p.stderr[-200:]}", flush=True)
    d = os.path.join(R, "rec-asp-branch-scoped-c256.data")
    server = (f"{BASE_ENV} DOTNET_gcServer=1 DOTNET_GCArenaScopes=1 DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0 ASPNETCORE_URLS=http://127.0.0.1:5077 "
              f"taskset -c 0-7 {ROOTS['asp-branch-sym']}/dotnet {H}/server/bin/Release/net12.0/Server.dll")
    client = (f"{BASE_ENV} taskset -c 8-11 {ROOTS['asp-client']}/dotnet {H}/client/bin/Release/net12.0/Client.dll "
              f"--url http://127.0.0.1:5077 --path /heavy-sync-scoped --conc 256 --warmup 10 --duration 15 --out {R}/rec-asp.client.json")
    script = f"""
{server} > {R}/rec-asp.server.log 2>&1 &
S=$!
for i in $(seq 150); do curl -s -o /dev/null http://127.0.0.1:5077/ctl/ping && break; sleep 0.2; done
PID=$S
{client} > {R}/rec-asp.client.log 2>&1 &
C=$!
sleep 10.5
perf record -e cycles -c 1000003 -g -p $PID -o {d} -- sleep 12
wait $C
kill -TERM $S; wait $S 2>/dev/null
"""
    p = locked(script)
    print(f"record {d} rc={p.returncode}", flush=True)


def table_loops():
    import glob, statistics
    rows = {}
    for f in sorted(glob.glob(os.path.join(R, "loop-*.json"))):
        r = json.load(open(f))
        if not r.get("result") or not r.get("perf"):
            continue
        key = re.sub(r"-r\d+$", "", r["name"])
        res, pf = r["result"], r["perf"]
        it = float(res["iters"]); thr = int(res["threads"]); el = float(res["elapsedMs"]) / 1000
        g = lambda k: pf.get(k, float("nan"))
        rows.setdefault(key, []).append({
            "ns/iter/thread": float(res["wallPerWorkerMs"]) * 1e6 / (it / thr),
            "cycles": g("cycles") / it, "instr": g("instructions") / it,
            "L1 miss": g("L1-dcache-load-misses") / it, "L1 miss %": 100 * g("L1-dcache-load-misses") / g("L1-dcache-loads"),
            "L2 miss": g("l2_miss") / it, "fills other cache": g("fills_other_cache") / it, "fills DRAM": g("fills_dram") / it,
            "DRAM MB/s": g("fills_dram") * 64 / el / 1e6, "dTLB miss": g("dTLB-load-misses") / it,
            "faults/1k": 1000 * g("page-faults") / it, "cs/1k": 1000 * g("context-switches") / it, "migr/1k": 1000 * g("cpu-migrations") / it,
            "gcs": sum(int(x) for x in res["gcs"].split("/")),
        })
    cols = ["ns/iter/thread", "cycles", "instr", "L1 miss", "L1 miss %", "L2 miss", "fills other cache", "fills DRAM", "DRAM MB/s", "dTLB miss", "faults/1k", "cs/1k", "migr/1k", "gcs"]
    print("| run (variant-gc-bytes-threads) | n | " + " | ".join(cols) + " |")
    print("|---|---:|" + "---:|" * len(cols))
    def order(k):
        m = re.match(r"loop-(\w+)-(\w+)-b(\d+)-t(\d+)", k)
        return (m.group(2), int(m.group(3)), int(m.group(4)), ["stock", "off", "on"].index(m.group(1)))
    for key in sorted(rows, key=order):
        v = rows[key]
        cells = []
        for c in cols:
            xs = [x[c] for x in v]
            m = statistics.mean(xs)
            cells.append(f"{m:,.0f}" if abs(m) >= 100 else f"{m:,.2f}")
        print(f"| {key[5:]} | {len(v)} | " + " | ".join(cells) + " |")


def table_asp():
    import glob, statistics
    rows = {}
    for f in sorted(glob.glob(os.path.join(R, "asp-*.json"))):
        r = json.load(open(f))
        if not r.get("perf") or not r.get("client"):
            continue
        key = re.sub(r"-r\d+$", "", r["name"])
        reqs = r["client"]["rps"] * r["window_s"]
        pf = r["perf"]; g = lambda k: pf.get(k, float("nan"))
        s = r["server"]
        rows.setdefault(key, []).append({
            "req/s": r["client"]["rps"], "p99 ms": r["client"]["latP99Us"] / 1000,
            "cycles/req": g("cycles") / reqs, "instr/req": g("instructions") / reqs, "L1 miss/req": g("L1-dcache-load-misses") / reqs,
            "L2 miss/req": g("l2_miss") / reqs, "fills other cache/req": g("fills_other_cache") / reqs, "fills DRAM/req": g("fills_dram") / reqs,
            "DRAM MB/s": g("fills_dram") * 64 / r["window_s"] / 1e6, "dTLB miss/req": g("dTLB-load-misses") / reqs,
            "faults/req": g("page-faults") / reqs, "cs/req": g("context-switches") / reqs,
            "GCs": s["gen0Count"] + s["gen1Count"] + s["gen2Count"], "pause ms": s["pauseTotalMs"], "peak RSS MB": s["peakRssBytes"] / 2**20,
        })
    cols = ["req/s", "p99 ms", "cycles/req", "instr/req", "L1 miss/req", "L2 miss/req", "fills other cache/req", "fills DRAM/req", "DRAM MB/s", "dTLB miss/req", "faults/req", "cs/req", "GCs", "pause ms", "peak RSS MB"]
    print("| run | n | " + " | ".join(cols) + " |")
    print("|---|---:|" + "---:|" * len(cols))
    for key in sorted(rows):
        v = rows[key]
        cells = []
        for c in cols:
            m = statistics.mean([x[c] for x in v])
            cells.append(f"{m:,.0f}" if abs(m) >= 100 else f"{m:,.2f}")
        print(f"| {key[4:]} | {len(v)} | " + " | ".join(cells) + " |")


def table_sys():
    import glob
    print("| run | iters | madvise | mprotect | mmap | munmap | tlb_flush | page faults | context switches | dTLB miss/iter | gcs | wall ns/iter/thread |")
    print("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for f in sorted(glob.glob(os.path.join(R, "sys-*.json"))):
        r = json.load(open(f)); res, pf = r["result"] or {}, r["perf"] or {}
        it = float(res.get("iters", "nan")); thr = int(res.get("threads", 1))
        g = lambda k: pf.get(k, float("nan"))
        print(f"| {r['name'][4:]} | {it:,.0f} | {g('syscalls:sys_enter_madvise'):,.0f} | {g('syscalls:sys_enter_mprotect'):,.0f} | {g('syscalls:sys_enter_mmap'):,.0f} | "
              f"{g('syscalls:sys_enter_munmap'):,.0f} | {g('tlb:tlb_flush'):,.0f} | {g('page-faults'):,.0f} | {g('context-switches'):,.0f} | "
              f"{g('dTLB-load-misses') / it:,.2f} | {res.get('gcs')} | {float(res.get('wallPerWorkerMs', 'nan')) * 1e6 / (it / thr):,.0f} |")


if __name__ == "__main__":
    mode = sys.argv[1]
    reps = int(sys.argv[sys.argv.index("--reps") + 1]) if "--reps" in sys.argv else 1
    if mode == "loops":
        loops(reps)
    elif mode == "syscall":
        syscall(reps)
    elif mode == "aspnet":
        g = json.loads(os.environ.get("GEN0", '{"64": 64, "256": 128}'))
        aspnet(reps, {int(k): v for k, v in g.items()})
    elif mode == "aspnet-auto":
        # Probes (one run each): the scoped endpoint's peak RSS per concurrency, then stock with gen0
        # budgets; the gen0 size whose peak RSS is closest to the scoped one is used for the timed rows.
        chosen = {}
        for conc in (64, 256):
            s = aspnet_run(f"probe-scoped-c{conc}", "asp-branch", "DOTNET_GCArenaScopes=1", "/heavy-sync-scoped", conc)
            target = s["server"]["peakRssBytes"]
            best = None
            for g in (8, 16, 32, 64):
                r = aspnet_run(f"probe-stock-gen0{g}-c{conc}", "asp-stock", f"DOTNET_GCgen0size={hex(g << 20)} DOTNET_GCgen0MaxBudget={hex(g << 20)}", "/heavy-sync", conc)
                d = abs(r["server"]["peakRssBytes"] - target)
                if best is None or d < best[0]:
                    best = (d, g)
            chosen[conc] = best[1]
        json.dump(chosen, open(os.path.join(R, "gen0-chosen.json"), "w"))
        print("chosen gen0 MB per heap:", chosen, flush=True)
        aspnet(reps, chosen)
    elif mode == "aspnet-one":
        # aspnet-one <name> <root> <env> <path> <conc>
        aspnet_run(*sys.argv[2:6], int(sys.argv[6]))
    elif mode == "record":
        record()
    elif mode == "table":
        table_loops(); print(); table_sys(); print(); table_asp()
