#!/usr/bin/env python3
"""Bench3: the ASP.NET shapes again, with a tuned baseline that is really fixed, latency at a fixed
request rate, and runs under a heap hard limit.

Usage (W = the worktree; every machine step takes the lock exclusively, one run per lock):
  bench3.py build                                   the harness (server and client), once
  bench3.py add-root --name ref|fix --commit SHA --core-root DIR
                                                    a product runtime: asp-stock with DIR's runtime laid over it
  bench3.py run   --loads c64,c256 --configs stock --reps 3
  bench3.py derive                                  rates.json and limits.json from the stock closed-loop rows
  bench3.py limits                                  re-derive limits.json from the stock-base rows (stock
                                                    with a huge limit, so the final harness's small catalogues)
  bench3.py probe --product ref --loads c64,c256,l50,l75
                                                    the memory-matched fixed gen0 budget of every row
  bench3.py run   --loads ... --configs stock,tuned,on-ref,stock-lim,on-ref-lim --reps 3 [--match ref]
  bench3.py run   ... --fourth                      a fourth repetition of the closed-loop rows where scopes
                                                    and a baseline are within 2 %
  bench3.py rerun --name NAME                       run one recorded row again (an odd result; the old
                                                    record and its logs are replaced)
  bench3.py table [--products ref,fix]              the tables (no machine)
  bench3.py export FILE                             one compact line per run (no machine)
Filters: --flavours wks-bgc,svr-bgc  --shapes heavy,api,ingest,fortunes  --loads c64,c256,l50,l75
Env: LOCK = the machine lock script (required except derive/table/export); DRY=1 prints the commands.
Before every timed run the driver records /proc/loadavg and the PIDs holding the machine lock's files in the
record, and waits while any other process holds them: only one worker uses the machine at a time.

Loads:
  c64, c256   closed loop, 64 and 256 requests in flight (the client's default mode).
  l50, l75    open loop at 50 % and 75 % of out-of-the-box stock's largest closed-loop req/s for the shape
              and GC mode (the larger of its c64 and c256 medians; `derive` freezes it in rates.json). The
              client issues requests on a schedule and measures from the scheduled time (client/Program.cs,
              --rate), with at most 256 connections.
Configurations:
  stock       upstream 6d574553e55, the unscoped endpoint, no GC settings (out of the box)
  tuned       the same with a FIXED gen0 budget (GCgen0size = GCGen0MaxBudget, final.gen0_env), the value
              found by `probe` for the row; every such run checks what the runtime reports (final.gen0_check)
  on-NAME     the product root NAME (add-root), scopes on, the endpoint whose work runs in ArenaScope.Open()
  on-NAME-nobackoff  the same with DOTNET_GCArenaSiteBackoffBytes=0 (the fixes branch's per-call-site
              size back-off off; only meaningful for a product that has the setting)
  X-lim       X (stock or on-NAME) under DOTNET_GCHeapHardLimit = out-of-the-box stock's median peak committed
              of the same closed-loop row, rounded up to the next 16 MB (limits.json); X-lim80: 80 % of that.
              Closed loop only. `tuned` has no limited row: a fixed gen0 budget fights the limit's own budget
              rules, and the comparison is at one memory size by construction.
The probe (rule of bench2, with a fixed budget): the product's scoped run of the row gives the target peak
  resident memory; stock runs at power-of-two budgets chosen by bisection; the budget whose peak resident
  memory is closest wins, and of two that tie (within 1 % of the target of each other) the one where stock
  does better (req/s; p99 for the open-loop rows). When the two powers of two around the target both miss it
  by more than 3 %, the value halfway (6, 12, 24, 48, 96, 192 MB) is probed too and can win; match.json says
  where that happened.
Outputs: artifacts/arena/bench3/{state.json,rates.json,limits.json,match.json,runs/*.json}."""
import glob, hashlib, json, math, os, re, statistics, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import final as FN  # stamps, the lock, the environment, gen0_env and gen0_check

W = FN.W
B = os.path.join(W, "artifacts/arena/bench3")
RUNS = os.path.join(B, "runs")
H = os.path.join(B, "harness")
M4 = FN.M4
DRY = FN.DRY
SCOPES_ENV = FN.SCOPES_ENV
FLAVOURS = {k: FN.FLAVOURS[k] for k in ("wks-bgc", "svr-bgc")}
# (unscoped, scoped through ArenaScope.Open()), and the POST body of the shape
SHAPES = {"heavy": ("/heavy-sync", "/heavy-sync-open"), "api": ("/api-orders", "/api-orders-scoped"),
          "ingest": ("/ingest", "/ingest-scoped"), "fortunes": ("/fortunes", "/fortunes-scoped")}
BODY = {"ingest": "measure/bench2-ingest.json"}
LOADS = ("c64", "c256", "l50", "l75")
RATE_CONNS = 256
# The load generator's own settings. A larger client gen0 budget was tried and made its pauses much worse
# (26 collections of 64 MB over 10 s paused 2.3 s in total, against 87 ms for 92 collections at the default):
# the default is what every row uses, and sendLag reports what it costs.
CLIENT_ENV = "DOTNET_gcServer=0"
POW2 = (4, 8, 16, 32, 64, 128, 256, 512)
WARM, DUR, PROBE_WARM, PROBE_DUR = 10, 20, 5, 10
PORT = 5077
# The zero-cost campaign's per-request hardware counters, measured on the server for the window (user
# mode: perf_event_paranoid is 2 here, so the kernel's share is not attributable to the rows).
EVENTS = "cycles,instructions,l2_cache_req_stat.ic_dc_miss_in_l2"
# The machine lock's files (with-build-lock.sh): the main lock and the "a shared/timed run is waiting or
# active" markers. Before a timed run the driver refuses to start while another process holds any of them
# (only one worker uses the machine at a time), and records the load average it saw.
LOCK_FILES = (os.environ.get("ARENA_LOCK_FILE", "/tmp/arena-build.lock"),
              os.environ.get("ARENA_SHARED_MARK", "/tmp/arena-shared.mark"),
              os.environ.get("ARENA_TIMED_MARK", "/tmp/arena-timed.mark"))


# ---------------------------------------------------------------- state

def jload(name, default=None):
    p = os.path.join(B, name)
    return json.load(open(p)) if os.path.exists(p) else ({} if default is None else default)


def jsave(name, obj):
    os.makedirs(B, exist_ok=True)
    json.dump(obj, open(os.path.join(B, name), "w"), indent=1, sort_keys=True)


def roots():
    r = {"asp-stock": os.path.join(M4, "roots/asp-stock"), "asp-client": os.path.join(M4, "roots/asp-client")}
    for name, v in jload("state.json").get("products", {}).items():
        r["asp-" + name] = v["root"]
    return r


def expected():
    e = {"asp-stock": FN.STOCK_COMMIT, "asp-client": FN.CLIENT_COMMIT}
    for name, v in jload("state.json").get("products", {}).items():
        e["asp-" + name] = v["commit"]
    return e


def check_stamps(names=None):
    if DRY:
        return {}
    r, want, got = roots(), expected(), {}
    for k in names or r:
        got[k] = FN.stamp(FN.libof(r[k]))
        if got[k] != want[k]:
            sys.exit(f"STAMP MISMATCH {k}: {r[k]} has @Commit {got[k]}, expected {want[k]}")
    return got


def sha256(path):
    return hashlib.sha256(open(path, "rb").read()).hexdigest()


def loadavg():
    try:
        return open("/proc/loadavg").read().split()[:3]
    except OSError:
        return ["?", "?", "?"]


def lock_holders():
    """PIDs holding any of the machine lock's files, minus this process and its ancestors. None when fuser
    is unavailable. The lock script keeps a file open (flock) for as long as a run is waiting or active, so
    a holder is another worker's queued or running job."""
    import shutil
    if not shutil.which("fuser"):
        return None
    pids = set()
    for f in LOCK_FILES:
        if not os.path.exists(f):
            continue
        p = subprocess.run(["fuser", f], capture_output=True, text=True)
        for w in (p.stdout + " " + p.stderr).replace(":", " ").split():
            if w.isdigit():
                pids.add(int(w))
    mine, pid = set(), os.getpid()
    while pid > 1:
        mine.add(pid)
        try:
            pid = int(open(f"/proc/{pid}/stat").read().split()[3])
        except OSError:
            break
    return sorted(p for p in pids if p not in mine)


def cpu_idle_pct(seconds=0.3):
    """Share of all CPUs idle over a short sample (/proc/stat's idle+iowait over total)."""
    def snap():
        v = list(map(int, open("/proc/stat").readline().split()[1:]))
        return v[3] + v[4], sum(v)
    i0, t0 = snap()
    time.sleep(seconds)
    i1, t1 = snap()
    return 100.0 * (i1 - i0) / max(1, t1 - t0)


def guard_idle():
    """Before a timed run: record the load average, other lock holders and the CPU's own idleness right now;
    wait while another job holds the machine lock (or its shared/timed marker, i.e. is queued) or the CPUs
    are busy. Never starts a timed run beside another one. The load average carries the preceding row of
    this campaign (the same processes are gone; the CPU sample is the instantaneous check)."""
    while True:
        la, others = loadavg(), lock_holders()
        if others:
            print(f"[guard] another job is on the machine (lock holders {others}, load {' '.join(la)}); waiting",
                  flush=True)
            time.sleep(15)
            continue
        idle = cpu_idle_pct()
        if idle >= 95.0:
            return {"loadavg": la, "other_lock_holders": [], "cpu_idle_pct": round(idle, 1)}
        print(f"[guard] the CPUs are busy ({idle:.0f} % idle, load {' '.join(la)}); waiting", flush=True)
        time.sleep(5)


def harness_ids():
    return {f: sha256(os.path.join(H, f)) for f in ("server/bin/Release/net12.0/Server.dll", "client/bin/Release/net12.0/Client.dll")}


def build():
    if os.path.exists(H) and "--force" not in sys.argv:
        sys.exit(f"{H} exists: one harness build serves every run of the campaign (--force to replace it)")
    src = os.path.join(W, "src/tests/GC/Arena/aspnet")
    p = FN.locked(f"""set -e
rm -rf {H}; mkdir -p {H}
cd {src}
tar --exclude=bin --exclude=obj --exclude=bin-ra --exclude=obj-ra --exclude=__pycache__ --exclude=results -cf - . | tar -C {H} -xf -
cd {H}
{FN.DOTNET_BUILD} build -c Release server/Server.csproj -nologo -v q 2>&1 | tail -3
{FN.DOTNET_BUILD} build -c Release client/Client.csproj -nologo -v q 2>&1 | tail -3
test -f {H}/server/bin/Release/net12.0/Server.dll
test -f {H}/client/bin/Release/net12.0/Client.dll
""")
    print(p.stdout[-1500:], p.stderr[-1500:])
    if p.returncode:
        sys.exit(f"build failed rc={p.returncode}")
    s = jload("state.json")
    head = subprocess.run(["git", "-C", W, "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip()
    dirty = subprocess.run(["git", "-C", W, "status", "--porcelain", "--", "src/tests/GC/Arena/aspnet"], capture_output=True, text=True).stdout.strip()
    s["harness"] = {"built": time.strftime("%Y-%m-%d %H:%M:%S"), "head": head, "uncommitted": dirty, "sha256": harness_ids()}
    jsave("state.json", s)
    print("harness:", s["harness"])


def add_root(name, commit, core_root):
    full = FN.git_full(commit)
    got = FN.stamp(os.path.join(core_root, "libcoreclr.so"))
    if got != full:
        sys.exit(f"{core_root}/libcoreclr.so has @Commit {got}, expected {full}")
    dst = os.path.join(B, "roots", f"asp-{name}-{full[:11]}")
    fw_src = os.path.dirname(FN.libof(os.path.join(M4, "roots/asp-stock")))
    p = FN.locked(f"""set -e
rm -rf {dst}; mkdir -p {os.path.dirname(dst)}
cp -a {M4}/roots/asp-stock {dst}
FW={dst}/shared/Microsoft.NETCore.App/{os.path.basename(fw_src)}
for f in {' '.join(FN.OVERLAY)}; do cp {core_root}/$f $FW/$f; done
[ -f {core_root}/libcoreclr.so.dbg ] && cp {core_root}/libcoreclr.so.dbg $FW/ || true
""")
    if p.returncode:
        sys.exit(f"add-root failed rc={p.returncode}: {p.stderr[-800:]}")
    FN.guard_root(dst)
    s = jload("state.json")
    s.setdefault("products", {})[name] = {"commit": full, "root": dst, "source": core_root, "added": time.strftime("%Y-%m-%d %H:%M:%S")}
    jsave("state.json", s)
    print("stamps:", check_stamps())


# ---------------------------------------------------------------- one run

def done(name):
    p = os.path.join(RUNS, name + ".json")
    if os.path.exists(p):
        r = json.load(open(p))
        if r.get("complete"):
            return r
    return None


def asp_run(name, root, fl, env_extra, path, load, rate=None, gen0=None, limit_mb=None, shape=None, cfg=None,
            warm=WARM, dur=DUR, force=False):
    """load: 'c64'/'c256' (closed loop) or 'l50'/'l75' (open loop at `rate` req/s)."""
    os.makedirs(RUNS, exist_ok=True)
    if not force and (r := done(name)):
        return r
    guard = {} if DRY else guard_idle()
    cj, sl, cl, pf = (os.path.join(RUNS, name + e) for e in (".client.json", ".server.log", ".client.log", ".perf"))
    for f in (cj, sl, cl, pf):
        if os.path.exists(f):
            os.remove(f)
    R = roots()
    want = expected()[root]
    got = None if DRY else FN.stamp(FN.libof(R[root]))
    if not DRY and got != want:
        sys.exit(f"STAMP MISMATCH {root}: @Commit {got}, expected {want}")
    if not DRY and harness_ids() != jload("state.json")["harness"]["sha256"]:
        sys.exit("the harness binaries are not the ones `build` recorded")
    env = f"{FN.BASE_ENV} {FLAVOURS[fl]} {env_extra}".rstrip()
    if gen0:
        env += f" {FN.gen0_env(gen0)}"
    if limit_mb:
        env += f" DOTNET_GCHeapHardLimit={hex(limit_mb << 20)}"
    server = f"{env} ASPNETCORE_URLS=http://127.0.0.1:{PORT} taskset -c 0-7 {R[root]}/dotnet {H}/server/bin/Release/net12.0/Server.dll"
    how = f"--rate {rate} --conc {RATE_CONNS}" if load[0] == "l" else f"--conc {int(load[1:])}"
    client = (f"{FN.BASE_ENV} {CLIENT_ENV} taskset -c 8-11 {R['asp-client']}/dotnet {H}/client/bin/Release/net12.0/Client.dll "
              f"--url http://127.0.0.1:{PORT} --path {path} {how} --warmup {warm} --duration {dur} --out {cj}"
              + (f" --body-file {os.path.join(H, BODY[shape])}" if shape in BODY else ""))
    script = f"""
if curl -s -o /dev/null --max-time 1 http://127.0.0.1:{PORT}/ctl/ping; then echo port-busy=1; exit 3; fi
{server} > {sl} 2>&1 &
S=$!
up=0
for i in $(seq 150); do
  curl -s -o /dev/null http://127.0.0.1:{PORT}/ctl/ping && {{ up=1; break; }}
  kill -0 $S 2>/dev/null || break
  sleep 0.2
done
echo started=$up
if [ $up = 1 ]; then
  timeout {warm + dur + 90} {client} > {cl} 2>&1 & C=$!
  sleep {warm + 0.5}
  perf stat -x, -o {pf} -e {EVENTS} -p $S -- sleep {dur - 1} 2>>{cl}
  wait $C; echo client=$?
fi
if kill -0 $S 2>/dev/null; then echo alive=1; else echo alive=0; fi
kill -TERM $S 2>/dev/null; wait $S 2>/dev/null; echo server=$?
"""
    t0 = time.strftime("%Y-%m-%d %H:%M:%S")
    p = FN.locked(script)
    num = lambda k: (lambda m: int(m.group(1)) if m else None)(re.search(rf"{k}=(-?\d+)", p.stdout))
    rec = {"name": name, "start": t0, "root": root, "stamp": got, "fl": fl, "shape": shape, "load": load, "cfg": cfg,
           "rate": rate, "env": env_extra, "gen0_mb": gen0, "limit_mb": limit_mb, "path": path, "warm": warm, "dur": dur,
           "rc": p.returncode, "started": num("started"), "client_rc": num("client"), "alive": num("alive"),
           "server_rc": num("server"), "ok": False, "complete": False, "why": [],
           "loadavg": guard.get("loadavg"), "other_lock_holders": guard.get("other_lock_holders"),
           "cpu_idle_pct": guard.get("cpu_idle_pct")}
    rec["perf"] = None if DRY else {k.removesuffix(":u"): v for k, v in (FN.parse_perf(pf) or {}).items()}
    log = open(sl, errors="replace").read() if os.path.exists(sl) else ""
    for key, rx in (("probe_enter", r"probe enter=(True|False)"), ("probe_open", r"probe open=(True|False)")):
        m = re.search(rx, log)
        rec[key] = (m.group(1) == "True") if m else None
    m = re.search(r"GC CONFIG: (.*)", log)
    rec["gc_line"] = m.group(1).strip() if m else None
    rec["server_log_tail"] = log[-600:] if (rec["alive"] != 1 or rec["started"] != 1) else ""
    why = rec["why"]
    if os.path.exists(cj):
        c = json.load(open(cj))
        rec["client"], s = c["client"], c["server"]
        if s is None:
            why.append("no dump: the server did not answer at the end")
        else:
            rec["server"] = {k: s.get(k) for k in (
                "rps", "requests", "wallMs", "cpuMs", "cpuPerRequestUs", "gen0Count", "gen1Count", "gen2Count", "pauseTotalMs",
                "pauseShareWall", "peakRssBytes", "peakCommittedBytes", "rssBytes", "allocatedBytes", "bytesPerRequest",
                "pausePerGcP50Ms", "pausePerGcP99Ms", "pausePerGcMaxMs", "recordedByGen", "recordedByKind",
                "lastBackgroundGcIndex", "gcMissed", "gen0Budget", "oomThrown", "oomThrownSinceStart", "compact")}
            rec["gc_config"] = (s.get("gcConfig") or {}).get("all")
            a = s.get("arena") or {}
            rec["arena"] = {k: a.get(k) for k in ("scopesOpened", "scopesClosed", "scopesReset", "scopesFolded", "resetShare",
                                                 "inertEnters", "bytesPerScope", "foldReasons", "siteCounters")}
            cc = c["client"]
            failures = (cc.get("errors") or 0) + (cc.get("non200") or 0)
            if failures and not limit_mb:
                why.append(f"{failures} failed requests")
            if cc.get("mode") == "open":
                if cc.get("shed") or cc.get("unanswered"):
                    why.append(f"open loop: shed {cc.get('shed')}, unanswered {cc.get('unanswered')}")
                # The scheduler must wake on time; sendLag (due time to send) also includes tokens waiting
                # because every connection is busy, which is the queueing the fixed-load measurement is for
                # and is reported, not a failure.
                rec["send_lag_p99_us"] = cc.get("sendLagP99Us")
                rec["sched_lag_p99_us"] = cc.get("schedLagP99Us")
                if (cc.get("schedLagP50Us") or 0) > 1000:
                    why.append(f"the client's scheduler was late: {cc.get('schedLagP50Us') / 1000:.1f} ms at p50")
                want_due = max(1, round((rec["rate"] or 0) * dur))
                if abs((cc.get("due") or 0) - want_due) > max(10, 0.01 * want_due):
                    why.append(f"open loop issued {cc.get('due')} requests due in the window, not {want_due}")
            scoped_run = SCOPES_ENV in env_extra
            if "ARENA_PROBE=0" in env_extra:
                # The zero-cost states: no probe, and the measured window must show no scope and no inert enter.
                a = rec.get("arena") or {}
                if (a.get("scopesOpened") or 0) != 0:
                    why.append(f"{a.get('scopesOpened')} scopes opened with the probe off")
                if (a.get("inertEnters") or 0) != 0:
                    why.append(f"{a.get('inertEnters')} inert enters with the probe off")
            else:
                if root not in ("asp-stock",) and rec["probe_enter"] is not scoped_run:
                    why.append(f"probe enter={rec['probe_enter']} with scopes {'on' if scoped_run else 'off'}")
                if scoped_run and rec["probe_open"] is not True:
                    why.append("ArenaScope.Open() opened nothing")
            if gen0:
                rec["gen0_check"] = FN.gen0_check(gen0, s)
                if not rec["gen0_check"]["max_ok"]:
                    why.append(f"the runtime reports Gen0Size {rec['gen0_check']['gen0size_reported']} and "
                               f"GCGen0MaxBudget {rec['gen0_check']['max_reported']}, not {gen0 << 20} for both")
            if limit_mb and int((rec["gc_config"] or {}).get("GCHeapHardLimit", -1)) != limit_mb << 20:
                why.append(f"the runtime reports GCHeapHardLimit {(rec['gc_config'] or {}).get('GCHeapHardLimit')}, not {limit_mb << 20}")
            rec["ok"] = not why
    else:
        why.append("no client result" + ("" if rec["started"] == 1 else ": the server did not start"))
    # Per-request hardware counters over the perf window (dur - 1 s of the measured window).
    per = {}
    srv = rec.get("server") or {}
    if rec.get("perf") and (srv.get("rps") or 0) > 0:
        n = srv["rps"] * (dur - 1)
        per = {k: (v / n if n else None) for k, v in rec["perf"].items()}
    rec["perfPerRequest"] = per
    # A limited run that failed (no start, died, requests refused) is a result, not a run to repeat blindly.
    rec["complete"] = rec["ok"] or bool(limit_mb and rec["rc"] != 3)
    if not DRY:
        json.dump(rec, open(os.path.join(RUNS, name + ".json"), "w"), indent=1)
    cl_ = rec.get("client", {})
    print(f"[{t0[11:]}] {name} ok={rec['ok']} rps={cl_.get('rps') and round(cl_['rps'])} p99={cl_.get('latP99Us') and round(cl_['latP99Us'])}us "
          f"rss={(rec.get('server') or {}).get('peakRssBytes', 0) / 2**20:.0f}MB" + (f" WHY: {'; '.join(why)}" if why else ""), flush=True)
    return rec


# ---------------------------------------------------------------- rates, limits, the matrix

def stock_closed(fl, shape, load):
    """The complete out-of-the-box stock closed-loop runs of a row."""
    out = []
    for p in sorted(glob.glob(os.path.join(RUNS, f"{fl}-{shape}-{load}-stock-r[0-9]*.json"))):
        if not p.endswith(".client.json"):
            r = json.load(open(p))
            if r.get("ok"):
                out.append(r)
    return out


def derive():
    """Freezes the open-loop rates and the hard limits from the stock closed-loop rows (never overwrites)."""
    rates, limits = jload("rates.json"), jload("limits.json")
    for fl in FLAVOURS:
        for shape in SHAPES:
            meds = {}
            for load in ("c64", "c256"):
                rs = stock_closed(fl, shape, load)
                if len(rs) < 3:
                    continue
                meds[load] = statistics.median(r["client"]["rps"] for r in rs)
                k = f"{fl}:{shape}:{load}"
                if k not in limits:
                    pc = statistics.median(r["server"]["peakCommittedBytes"] for r in rs)
                    lim = math.ceil(pc / (16 << 20)) * 16
                    limits[k] = {"stock_peak_committed_mb": round(pc / 2**20, 1), "limit_mb": lim, "limit80_mb": math.ceil(lim * 0.8), "n": len(rs)}
            k = f"{fl}:{shape}"
            if len(meds) == 2 and k not in rates:
                top = max(meds.values())
                rates[k] = {"stock_max_rps": round(top), "from": max(meds, key=meds.get), "l50": round(top * 0.5), "l75": round(top * 0.75)}
    jsave("rates.json", rates)
    jsave("limits.json", limits)
    return rates, limits


def limits_from_base():
    """Re-derive limits.json from the stock-base closed-loop rows: stock runs with a huge, non-binding
    GCHeapHardLimit, which selects the small catalogues a limited run uses, so their peak committed is
    stock's own under the final harness (the old limits were derived from unlimited runs whose 144 MB of
    catalogues were part of the peak). The new limit is that peak rounded up to 16 MB. Rows with fewer
    than three ok runs keep the old limit and are reported."""
    old = jload("limits.json")
    new = dict(old)
    for fl in FLAVOURS:
        for shape in SHAPES:
            for load in ("c64", "c256"):
                pat = os.path.join(RUNS, f"{fl}-{shape}-{load}-stock-base-lim*-r[0-9]*.json")
                rs = [json.load(open(p)) for p in sorted(glob.glob(pat)) if not p.endswith(".client.json")]
                rs = [r for r in rs if r.get("ok") and r.get("server")]
                k = f"{fl}:{shape}:{load}"
                if len(rs) < 3:
                    print(f"limits {k}: {len(rs)} ok stock-base runs, keeping {old.get(k, {}).get('limit_mb')} MB", flush=True)
                    continue
                pc = statistics.median(r["server"]["peakCommittedBytes"] for r in rs)
                lim = math.ceil(pc / (16 << 20)) * 16
                new[k] = {"stock_peak_committed_mb": round(pc / 2**20, 1), "limit_mb": lim,
                          "limit80_mb": math.ceil(lim * 0.8), "n": len(rs), "from": "final harness, old non-binding limit"}
                print(f"limits {k}: {old.get(k, {}).get('limit_mb')} -> {lim} MB (stock peak committed "
                      f"{pc / 2**20:.1f} MB, n={len(rs)})", flush=True)
    jsave("limits.json", new)
    return new


def spec(fl, shape, load, cfg, match_product):
    """The run a configuration means for a row, or None when the row has no such run."""
    plain, scoped = SHAPES[shape]
    base = f"{fl}-{shape}-{load}"
    m = re.fullmatch(r"(.+?)-lim(80)?", cfg)
    core, lim, rate = (m.group(1) if m else cfg), None, None
    if m:
        if load[0] != "c" or core == "tuned":
            return None
        L = jload("limits.json").get(f"{fl}:{shape}:{load}")
        if not L:
            sys.exit(f"no limit for {base}: run the stock closed-loop rows and `derive` first")
        lim = L["limit80_mb"] if m.group(2) else L["limit_mb"]
    if load[0] == "l":
        r = jload("rates.json").get(f"{fl}:{shape}")
        if not r:
            sys.exit(f"no rate for {fl} {shape}: run the stock closed-loop rows and `derive` first")
        rate = r[load]
    if core == "stock":
        root, path, env, gen0, nm = "asp-stock", plain, "", None, "stock"
    elif core == "stockz":
        # The same out-of-the-box stock as `stock`, under its own name: the zero-cost campaign measures every
        # state with the hardware counters in this harness build, without touching the campaign's stock rows.
        root, path, env, gen0, nm = "asp-stock", plain, "", None, "stockz"
    elif core == "off-noprobe":
        root, path, env, gen0, nm = "asp-fixcost", plain, "ARENA_PROBE=0", None, "off-noprobe"
    elif core == "on-unscoped-noprobe":
        root, path, env, gen0, nm = "asp-fixcost", plain, SCOPES_ENV + " ARENA_PROBE=0", None, "on-unscoped-noprobe"
    elif core == "stock-base":
        # Stock with a huge, non-binding hard limit: the presence of DOTNET_GCHeapHardLimit selects the small
        # catalogues, so its peak committed is what a limited row of this shape would use (the source of the
        # limits, replacing the old unlimited peak that included the 144 MB catalogues).
        root, path, env, gen0, nm, lim = "asp-stock", plain, "", None, "stock-base", 16384
    elif core == "tuned":
        g = jload("match.json").get(match_product, {}).get(base)
        if not g:
            sys.exit(f"no matched budget for {base} against {match_product}: run `probe --product {match_product}` first")
        root, path, env, gen0, nm = "asp-stock", plain, "", g["mb"], f"tuned{g['mb']}"
    elif core.startswith("on-"):
        # on-NAME is the scoped configuration at its default; on-NAME-nobackoff turns the product's
        # per-call-site size back-off off (GCArenaSiteBackoffBytes=0, the fixes branch). Both are reported.
        prod, extra, nm = core[3:], "", core
        if prod.endswith("-nobackoff"):
            prod = prod[:-len("-nobackoff")]
            extra, nm = " DOTNET_GCArenaSiteBackoffBytes=0", f"on-{prod}-nobackoff"
        root, path, env, gen0 = "asp-" + prod, scoped, SCOPES_ENV + extra, None
        if root not in roots():
            sys.exit(f"no product root {prod}: add-root first")
    else:
        sys.exit(f"unknown configuration {cfg}")
    name = f"{base}-{nm}" + (f"-lim{lim}" if lim else "")
    return {"name": name, "root": root, "fl": fl, "env_extra": env, "path": path, "load": load, "rate": rate, "gen0": gen0,
            "limit_mb": lim, "shape": shape, "cfg": cfg}


def run_spec(sp, rep=None, **kw):
    a = dict(sp)
    name = a.pop("name")
    return asp_run(name if rep is None else f"{name}-r{rep}", **a, **kw)


def med_rps(sp, n=3):
    rs = [r for r in (done(f"{sp['name']}-r{i}") for i in range(n)) if r and r.get("ok")]
    return statistics.median(r["client"]["rps"] for r in rs) if len(rs) == n else None


def close_rows(fls, shapes, loads, configs, match_product):
    """Closed-loop rows where a scoped configuration is within 2 % of a baseline (medians of three)."""
    out = set()
    for fl in fls:
        for shape in shapes:
            for load in loads:
                if load[0] != "c":
                    continue
                for on in (c for c in configs if c.startswith("on-")):
                    bases = ["stock-lim" + on.split("-lim", 1)[1]] if "-lim" in on else ["stock", "tuned"]
                    a = med_rps(spec(fl, shape, load, on, match_product))
                    for b in bases:
                        sb = spec(fl, shape, load, b, match_product) if b in configs else None
                        v = med_rps(sb) if sb else None
                        if a and v and abs(a / v - 1) < 0.02:
                            out.add((fl, shape, load))
    return out


def run(fls, shapes, loads, configs, reps, match_product, fourth):
    check_stamps()
    derive()
    only = close_rows(fls, shapes, loads, configs, match_product) if fourth else None
    if fourth:
        print("fourth repetition for:", sorted(only), flush=True)
    for rep in ([3] if fourth else range(reps)):  # repetition-major: drift spreads over every configuration
        for fl in fls:
            for shape in shapes:
                for load in loads:
                    if only is not None and (fl, shape, load) not in only:
                        continue
                    for cfg in configs:
                        sp = spec(fl, shape, load, cfg, match_product)
                        if sp:
                            run_spec(sp, rep)
        derive()


# ---------------------------------------------------------------- the probe

def zero_fourth():
    """A fourth repetition of every closed-loop, fixed-load and limited row whose three zero-cost states
    (stockz, off-noprobe, on-unscoped-noprobe, or their -lim variants) have medians within 2 % of each
    other: the row is in the regime where the comparison is pure noise, so it gets the fourth run."""
    groups = ((("c64", "c256"), ("stockz", "off-noprobe", "on-unscoped-noprobe")),
              (("l50", "l75"), ("stockz", "off-noprobe", "on-unscoped-noprobe")),
              (("c64", "c256"), ("stockz-lim", "off-noprobe-lim", "on-unscoped-noprobe-lim")))
    todo = []
    for loads, cfgs in groups:
        for fl in FLAVOURS:
            for shape in SHAPES:
                for load in loads:
                    sps = [spec(fl, shape, load, c, "ref") for c in cfgs]
                    vals = []
                    for sp in sps:
                        rs = [done(f"{sp['name']}-r{i}") for i in range(3)]
                        if all(rs):
                            vals.append(statistics.median(r["client"]["rps"] for r in rs))
                    if len(vals) == 3 and (max(vals) - min(vals)) / statistics.median(vals) < 0.02:
                        todo.append((fl, shape, load, cfgs))
    for fl, shape, load, cfgs in todo:
        print(f"fourth: {fl} {shape} {load} {cfgs}", flush=True)
        for c in cfgs:
            run_spec(spec(fl, shape, load, c, "ref"), 3)
    return len(todo)


def probe(fls, shapes, loads, product):
    check_stamps()
    match = jload("match.json")
    mine = match.setdefault(product, {})
    again = "--again" in sys.argv  # re-probe rows that are already in match.json (new runs, not the old records)
    for fl in fls:
        for shape in shapes:
            for load in loads:
                base = f"{fl}-{shape}-{load}"
                if base in mine and not again:
                    continue
                on = spec(fl, shape, load, f"on-{product}", product)
                t = asp_run(f"probe-{on['name']}", **{k: v for k, v in on.items() if k != "name"},
                            warm=PROBE_WARM, dur=PROBE_DUR, force=again)
                if not t.get("ok"):
                    print(f"probe target failed: {t['name']}", flush=True)
                    continue
                target, seen = t["server"]["peakRssBytes"], {}

                def at(mb):
                    st = spec(fl, shape, load, "stock", product)
                    r = asp_run(f"probe-{base}-tuned{mb}", **{**{k: v for k, v in st.items() if k != "name"}, "gen0": mb, "cfg": "tuned"},
                                warm=PROBE_WARM, dur=PROBE_DUR, force=again)
                    if r.get("ok"):
                        better = r["client"]["rps"] if load[0] == "c" else -r["client"]["latP99Us"]
                        seen[mb] = (r["server"]["peakRssBytes"], better)
                        return seen[mb][0]
                    return None

                lo, hi = 0, len(POW2) - 1
                while lo <= hi:
                    mid = (lo + hi) // 2
                    rss = at(POW2[mid])
                    if rss is None:
                        break
                    if rss < target:
                        lo = mid + 1
                    else:
                        hi = mid - 1
                if not seen:
                    print(f"probe {base}: no stock run succeeded", flush=True)
                    continue
                below = [g for g in seen if seen[g][0] < target]
                above = [g for g in seen if seen[g][0] >= target]
                between = None
                if below and above and min(abs(v[0] - target) for v in seen.values()) > 0.03 * target:
                    a, b = max(below), min(above)
                    if a < b and b == 2 * a:  # the two powers of two around the target both miss it
                        between = a * 3 // 2
                        at(between)
                dist = {g: abs(v[0] - target) for g, v in seen.items()}
                best = min(dist.values())
                tied = [g for g in dist if dist[g] <= best + 0.01 * target]
                pick = max(tied, key=lambda g: seen[g][1])
                mine[base] = {"mb": pick, "target_rss_mb": round(target / 2**20, 1), "between_probed": between,
                              "is_between": pick not in POW2, "tied": sorted(tied),
                              "probed": {str(g): {"rss_mb": round(v[0] / 2**20, 1), "better": round(v[1], 1)} for g, v in sorted(seen.items())}}
                jsave("match.json", match)
                print(f"probe {base} vs {product}: target {target / 2**20:.0f} MB, "
                      f"{[(g, round(v[0] / 2**20)) for g, v in sorted(seen.items())]} -> {pick} MB"
                      + (" (halfway value)" if pick not in POW2 else "") + (f" tie {sorted(tied)}" if len(tied) > 1 else ""), flush=True)


def rerun(name):
    """One recorded row again, from the record itself (the odd-result repeat of the campaign)."""
    p = os.path.join(RUNS, name + ".json")
    if not os.path.exists(p):
        sys.exit(f"no record {p}")
    r = json.load(open(p))
    sp = {"name": name, "root": r["root"], "fl": r["fl"], "env_extra": r["env"], "path": r["path"], "load": r["load"],
          "rate": r["rate"], "gen0": r["gen0_mb"], "limit_mb": r["limit_mb"], "shape": r["shape"], "cfg": r["cfg"]}
    return asp_run(**sp, force=True)


# ---------------------------------------------------------------- tables

def records(export=False):
    """Run records. The campaign's tables use only its own configurations: the fixes worker's inert-path
    rows (`on-fixsite`, `recheck-*`) and the `stock-base` limit baseline are kept out (a recheck-* record
    has the same row key as a campaign stock-lim row and would otherwise merge into it). The export takes
    every record, those included."""
    out = []
    for p in sorted(glob.glob(os.path.join(RUNS, "*-r[0-9]*.json"))):
        name = os.path.basename(p)
        if p.endswith(".client.json") or name.startswith(("probe-", "check-")):
            continue
        r = json.load(open(p))
        cfg = r.get("cfg") or ""
        if not export and (name.startswith("recheck-") or "fixsite" in cfg or cfg == "stock-base"):
            continue
        out.append(r)
    return out


def fnum(v, unit=""):
    if v is None or v != v:
        return "n/a"
    s = f"{v:,.0f}" if abs(v) >= 100 else (f"{v:,.1f}" if abs(v) >= 10 else f"{v:,.2f}")
    return s + unit


def med(xs):
    xs = [x for x in xs if x is not None and x == x]
    return statistics.median(xs) if xs else None


class Row:
    """The repetitions of one configuration of one row."""
    def __init__(self, recs):
        self.recs = recs
        self.good = [r for r in recs if r.get("ok")]
        g = self.good
        self.n = len(g)
        self.rps = med([r["client"]["rps"] for r in g])
        self.rps_lo = min((r["client"]["rps"] for r in g), default=None)
        self.rps_hi = max((r["client"]["rps"] for r in g), default=None)
        self.pause = med([100 * r["server"]["pauseShareWall"] for r in g])
        self.rss = med([r["server"]["peakRssBytes"] / 2**20 for r in g])
        self.com = med([r["server"]["peakCommittedBytes"] / 2**20 for r in g])
        self.p50, self.p99, self.p999, self.pmax = (med([r["client"][k] / 1000 for r in g]) for k in ("latP50Us", "latP99Us", "latP999Us", "latMaxUs"))
        p99s = [r["client"]["latP99Us"] / 1000 for r in g]
        self.p99_lo = min(p99s) if p99s else None
        self.p99_hi = max(p99s) if p99s else None
        self.lag99 = med([r["client"].get("sendLagP99Us", float("nan")) / 1000 for r in g])
        self.sched99 = med([r["client"].get("schedLagP99Us", float("nan")) / 1000 for r in g])
        self.gcs = med([r["server"]["gen0Count"] + r["server"]["gen1Count"] + r["server"]["gen2Count"] for r in g])
        self.reset = med([100 * a["scopesReset"] / a["scopesClosed"] for a in (r.get("arena") or {} for r in g) if a.get("scopesClosed")])
        self.inert = med([a.get("inertEnters") for a in (r.get("arena") or {} for r in g) if a.get("inertEnters") is not None])
        self.opened = med([a.get("scopesOpened") for a in (r.get("arena") or {} for r in g) if a.get("scopesOpened") is not None])
        self.oom = sum(((r.get("server") or {}).get("oomThrown") or 0) for r in recs)
        self.failed_reqs = sum(((r.get("client") or {}).get("errors") or 0) + ((r.get("client") or {}).get("non200") or 0) for r in recs)
        self.died = sum(1 for r in recs if r.get("alive") != 1 or r.get("started") != 1)
        self.bad = [r for r in recs if not r.get("ok")]


def gather():
    by = {}
    for r in records():
        by.setdefault((r["fl"], r["shape"], r["load"], r["cfg"], r.get("gen0_mb")), []).append(r)
    return {k: Row(v) for k, v in by.items()}


def pct(a, b):
    return "n/a" if not a or not b else f"{100 * (a / b - 1):+.1f} %"


def labels(products):
    st = jload("state.json").get("products", {})
    return {p: f"scopes, `{st[p]['commit'][:11]}`" + {"ref": " (before the fixes)", "fix": " (with the fixes)"}.get(p, "") for p in products if p in st}


def table(products):
    rows, match, rates, limits = gather(), jload("match.json"), jload("rates.json"), jload("limits.json")
    lab = labels(products)
    products = [p for p in products if p in lab]
    out = []
    P = out.append

    def tuned_of(fl, shape, load, product):
        g = match.get(product, {}).get(f"{fl}-{shape}-{load}")
        return (g["mb"], rows.get((fl, shape, load, "tuned", g["mb"]))) if g else (None, None)

    def scoped_lines(fl, shape, load, suffix=""):
        """Out of the box and the scoped configurations: the headline comparison (no tuned rows)."""
        lines = [("out of the box", rows.get((fl, shape, load, "stock" + suffix, None)), None, None)]
        for p in products:
            for extra, tag in (("", ""), ("-nobackoff", ", back-off off")):
                r = rows.get((fl, shape, load, f"on-{p}{extra}" + suffix, None))
                if r:
                    lines.append((lab[p] + tag, r, p, None))
        return lines

    def tuned_lines(fl, shape, load):
        """Out of the box and the hand-tuned (fixed gen0 budget) row: the side comparison."""
        lines = [("out of the box", rows.get((fl, shape, load, "stock", None)), None, None)]
        shown = set()
        for p in products:
            mb, r = tuned_of(fl, shape, load, p)
            if mb and mb not in shown:
                shown.add(mb)
                lines.append((f"tuned, gen0 fixed at {mb} MB", r, None, mb))
        return lines

    def throughput(fl, lines_of, title):
        P(f"\n### {title}\n")
        P("| shape, in flight | configuration | req/s, median (min-max), n | req/s vs out of the box |")
        P("|---|---|--:|--:|")
        for shape in SHAPES:
            for load in ("c64", "c256"):
                lines = lines_of(fl, shape, load)
                stock = lines[0][1]
                for label, r, prod, mb in lines:
                    if not r or not r.n:
                        continue
                    P(f"| {shape}, {load[1:]} | {label} | {fnum(r.rps)} req/s ({fnum(r.rps_lo)}-{fnum(r.rps_hi)}), n={r.n} | "
                      f"{pct(r.rps, stock and stock.rps) if (prod or mb) else '-'} |")

    def pauses(fl, lines_of, title):
        P(f"\n### {title}\n")
        P("| shape, in flight | configuration | pause share of wall time; p99 latency | peak RSS / peak committed |")
        P("|---|---|--:|--:|")
        for shape in SHAPES:
            for load in ("c64", "c256"):
                for label, r, prod, mb in lines_of(fl, shape, load):
                    if r and r.n:
                        P(f"| {shape}, {load[1:]} | {label} | {fnum(r.pause)} %; {fnum(r.p99)} ms | "
                          f"{fnum(r.rss)} MB / {fnum(r.com)} MB |")

    def latency(fl, lines_of, title):
        P(f"\n### {title}\n")
        P("| shape, request rate | configuration | latency p50 / p99 median (min-max) / p99.9 / max | pause share; peak RSS / peak committed |")
        P("|---|---|--:|--:|")
        for shape in SHAPES:
            for load in ("l50", "l75"):
                rate = (rates.get(f"{fl}:{shape}") or {}).get(load)
                for label, r, prod, mb in lines_of(fl, shape, load):
                    if r and r.n:
                        P(f"| {shape}, {fnum(rate)} req/s | {label} | {fnum(r.p50)} / {fnum(r.p99)} ({fnum(r.p99_lo)}-{fnum(r.p99_hi)}) / "
                          f"{fnum(r.p999)} / {fnum(r.pmax)} ms | {fnum(r.pause)} %; {fnum(r.rss)} MB / {fnum(r.com)} MB |")

    def limited(fl, gc, suffix, what, lines_of):
        if not any(k[0] == fl and k[3].endswith(suffix) for k in rows):
            return
        P(f"\n### Heap hard limit = {what}, {gc}: closed loop\n")
        P("| shape, in flight, limit | configuration | req/s (vs out of the box under the limit); p99 latency | pause share; peak RSS; out of memory |")
        P("|---|---|--:|--:|")
        for shape in SHAPES:
            for load in ("c64", "c256"):
                L = limits.get(f"{fl}:{shape}:{load}") or {}
                lim = L.get("limit80_mb" if suffix == "-lim80" else "limit_mb")
                lines = lines_of(fl, shape, load, suffix)
                stock = lines[0][1]
                for label, r, prod, mb in lines:
                    if not r:
                        continue
                    oom = "none" if not (r.oom or r.failed_reqs or r.died) else \
                        f"{r.oom:,} thrown, {r.failed_reqs:,} failed requests, server gone in {r.died} of {len(r.recs)} runs"
                    perf = "no valid run" if not r.n else (f"{fnum(r.rps)} req/s" + (f" ({pct(r.rps, stock and stock.rps)})" if prod else "") + f"; {fnum(r.p99)} ms")
                    mem = "n/a" if not r.n else f"{fnum(r.pause)} %; {fnum(r.rss)} MB"
                    P(f"| {shape}, {load[1:]}, {fnum(lim)} MB | {label} | {perf} | {mem}; {oom} |")

    # HEADLINE: scopes against stock's defaults, every GC mode, all three run types.
    P("\n## Headline: scopes against stock's defaults")
    for fl in FLAVOURS:
        gc = {"wks-bgc": "workstation GC", "svr-bgc": "server GC"}[fl]
        P(f"\n## {gc}")
        throughput(fl, scoped_lines, f"Closed loop, {gc}: throughput")
        pauses(fl, scoped_lines, f"Closed loop, {gc}: pauses and memory")
        latency(fl, scoped_lines, f"Fixed load at 50 % and 75 % of out-of-the-box stock's largest req/s, {gc}: latency from the scheduled send time")
        limited(fl, gc, "-lim", "out-of-the-box stock's peak committed under the final harness, rounded up to 16 MB", scoped_lines)
        limited(fl, gc, "-lim80", "80 % of that limit", scoped_lines)

    # SIDE: hand-tuned gen0. Only the definition; no interpretation.
    P("\n## Side comparison: hand-tuned gen0")
    P("\nStock with a fixed gen0 budget (the smallest and largest budget set to the same value), matched per row "
      "on the scoped run's peak resident memory. Separate from the headline above.")
    for fl in FLAVOURS:
        gc = {"wks-bgc": "workstation GC", "svr-bgc": "server GC"}[fl]
        P(f"\n### {gc}")
        throughput(fl, tuned_lines, f"Closed loop, {gc}: throughput")
        pauses(fl, tuned_lines, f"Closed loop, {gc}: pauses and memory")
        latency(fl, tuned_lines, f"Fixed load at 50 % and 75 %, {gc}: latency from the scheduled send time")

    lags = [(row.lag99, row.sched99, k) for k, row in rows.items() if k[2][0] == "l" and row.n and row.lag99 == row.lag99]
    if lags:
        worst = max(lags)
        P(f"\nThe client kept the schedule on the fixed-load rows: its scheduler's wake-up lateness p99 has median "
          f"{med([x[1] for x in lags]):.2f} ms over {len(lags)} rows, largest {max(x[1] for x in lags):.2f} ms. "
          f"The time from the due time to the send (p99) has median {med([x[0] for x in lags]):.2f} ms and largest "
          f"{worst[0]:.2f} ms ({worst[2][0]} {worst[2][1]} {worst[2][2]}): beyond the scheduler that is requests whose "
          f"connection was still busy, i.e. queueing the latency must include.")
    bad = [r["name"] + " (" + "; ".join(r.get("why") or []) + ")" for row in rows.values() for r in row.bad if not r.get("limit_mb")]
    if bad:
        P("\nRuns that are in no median (not valid): " + ", ".join(sorted(bad)))
    odd = []
    for (fl, shape, load, cfg, mb), row in sorted(rows.items(), key=str):
        if load[0] == "c" and row.n > 1:
            for r in row.good:
                if abs(r["client"]["rps"] / row.rps - 1) > 0.05:
                    odd.append(f"{r['name']} ({r['client']['rps']:,.0f} req/s against the row's median {row.rps:,.0f})")
    if odd:
        P("\nOdd repetitions (req/s more than 5 % from the row's median; kept in the medians):\n" + "\n".join("- " + o for o in odd))
    print("\n".join(out))


def export(path):
    out = []
    for r in records(export=True):
        c, s, a = r.get("client") or {}, r.get("server") or {}, r.get("arena") or {}
        out.append({"name": r["name"], "start": r["start"], "ok": r["ok"], "why": r.get("why"), "stamp": r["stamp"], "rate": r.get("rate"),
                    "gen0_mb": r.get("gen0_mb"), "limit_mb": r.get("limit_mb"), "alive": r.get("alive"),
                    "rps": c.get("rps"), "p50_us": c.get("latP50Us"), "p99_us": c.get("latP99Us"), "p999_us": c.get("latP999Us"),
                    "max_us": c.get("latMaxUs"), "send_lag_p99_us": c.get("sendLagP99Us"), "errors": c.get("errors"), "non200": c.get("non200"),
                    "client_cores": c.get("cpuCores"), "pause_share": s.get("pauseShareWall"), "peak_rss": s.get("peakRssBytes"),
                    "peak_committed": s.get("peakCommittedBytes"), "gcs": [s.get("gen0Count"), s.get("gen1Count"), s.get("gen2Count")],
                    "bytes_per_request": s.get("bytesPerRequest"), "gen0_budget": s.get("gen0Budget"), "oom_thrown": s.get("oomThrown"),
                    "compact_dump": s.get("compact"),
                    "gen0_max_reported": (r.get("gc_config") or {}).get("GCGen0MaxBudget"),
                    "hard_limit_reported": (r.get("gc_config") or {}).get("GCHeapHardLimit"),
                    "scopes_closed": a.get("scopesClosed"), "scopes_reset": a.get("scopesReset"), "inert_enters": a.get("inertEnters"),
                    "site_counters": a.get("siteCounters")})
    json.dump({"state": jload("state.json"), "rates": jload("rates.json"), "limits": jload("limits.json"), "match": jload("match.json"),
               "runs": out}, open(path, "w"), indent=0)
    print(f"{len(out)} runs -> {path}")


if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    arg = lambda k, d=None: sys.argv[sys.argv.index(k) + 1] if k in sys.argv else d
    csv = lambda k, d: arg(k).split(",") if arg(k) else list(d)
    fls, shapes, loads = csv("--flavours", FLAVOURS), csv("--shapes", SHAPES), csv("--loads", LOADS)
    for x, known, what in ((fls, FLAVOURS, "flavour"), (shapes, SHAPES, "shape"), (loads, LOADS, "load")):
        for n in x:
            if n not in known:
                sys.exit(f"unknown {what} {n}: one of {', '.join(known)}")
    if mode == "build":
        build()
    elif mode == "add-root":
        add_root(arg("--name"), arg("--commit"), arg("--core-root"))
    elif mode == "derive":
        print(json.dumps(derive(), indent=1))
    elif mode == "limits":
        print(json.dumps(limits_from_base(), indent=1))
    elif mode == "probe":
        probe(fls, shapes, loads, arg("--product"))
    elif mode == "zero-fourth":
        print("rows given a fourth repetition:", zero_fourth())
    elif mode == "run":
        # A step-boundary pause: the step in flight (already imported this module) finishes its runs; the
        # next `run` exits without starting anything. artifacts/arena/bench3/STOP is written by the manager
        # or campaign driver and removed by the resume script.
        if os.path.exists(os.path.join(B, "STOP")):
            sys.exit("STOP: the bench3 campaign is paused at a step boundary (remove artifacts/arena/bench3/STOP)")
        configs = csv("--configs", ("stock",))
        prods = sorted(jload("state.json").get("products", {}))
        run(fls, shapes, loads, configs, int(arg("--reps", 3)), arg("--match", "fix" if "fix" in prods else "ref"), "--fourth" in sys.argv)
    elif mode == "rerun":
        rerun(arg("--name"))
    elif mode == "table":
        table(csv("--products", sorted(jload("state.json").get("products", {}), reverse=True)))
    elif mode == "export":
        export(sys.argv[2])
    else:
        sys.exit(__doc__)
