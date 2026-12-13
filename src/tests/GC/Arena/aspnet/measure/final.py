#!/usr/bin/env python3
"""The final performance campaign for the arena serial branch, run after integration.

Usage (W = the worktree; every machine step takes the lock exclusively, one run per lock):
  final.py plan    [--reps 3]                           the run list and its machine time (no machine)
  final.py prepare --final-commit SHA --final-core-root DIR
                                                        roots, @Commit stamps, the harness build, API checks
  final.py probe                                        matched gen0 budgets for the stock-gen0 rows
  final.py run     [--reps 3]                           the matrix, repetition-major, resumable
  final.py profile [--root DIR --commit SHA]            perf record -g, the 1 KB loop at 12 threads; with
                                                        --root, on that runtime (stamp SHA) into prof-SHA/
  final.py table                                        medians with ranges, profile buckets (no machine)
  final.py all     --final-commit SHA --final-core-root DIR [--reps 3]
Filters (any subcommand; they only choose which rows exist, never what a run does; default = everything):
  --flavours wks-bgc,svr-bgc   --shapes heavy,late   --concs 64,256
  --loops reset,wronghint      --loop-bytes 1024,102400   --threads 1,12
  --wronghint-threads 12       the wrong-hint loop at these thread counts only (default: --threads)
  --extras heavy:256           off-scoped and on-unscoped for these shape:conc rows only (default: all)
  --configs on-rerun,on-open   only these configurations (default: the six of the first campaign)
  --no-loops                   no loop rows (ASP.NET rows only)
Env: LOCK = the machine lock script (required except for plan/table); DRY=1 prints the commands instead.
     SCOPES_ENV = the switch that turns scopes on (default DOTNET_GCArenaScopes=1).

Configurations:
  stock       upstream 6d574553e55 (stamp checked), the unscoped endpoint or loop
  stock-gen0  the same, with a fixed gen0 budget (smallest = largest, see gen0_env) = the size whose peak
              resident memory is closest to the final branch's scoped run of the same row (found by `probe`)
  off         the final branch, scopes off, the unscoped endpoint or loop
  on          the final branch, scopes on, the scoped endpoint or loop
  off-scoped, on-unscoped   (default GC flavours only) unused-means-free: the API called with scopes
              off, and scopes on with no scope opened
  on-open     (only with --configs) the `on` row through the shipped API: ArenaScope.Open() and Dispose()
              in place of GC._EnterArenaScope and GC._ExitArenaScope (/heavy-sync-open, /heavy-late-open;
              the loop's --mix reset-open). No light endpoint and no wrong-hint loop have this variant.
  on-rerun, off-rerun   (only with --configs) `on` and `off` again under another name, for a later session:
              the same binaries as on-open (the harness as rebuilt, the loop from FoldCostOpen.dll), so
              on-open minus on-rerun is the cost of the API. They also record background GCs.
  stock-gen0x (only with --configs) stock at the next larger gen0 budget, only for the rows whose probe ended
              at the smallest budget (the probe could not go lower, so the match may be one-sided); the
              report takes whichever of stock-gen0 and stock-gen0x is closer in peak resident memory to `on`.
  stock-direct (only with --configs) stock on the shape's idiomatic endpoint (the handler returns the object
              and the framework serialises it: /api-orders-direct); only the shapes that have one.
GC flavours: workstation and server, each with background GC on (the default) and off.
ASP.NET rows: heavy (/heavy-sync[-scoped]), light (/sync-buf, /sync-scoped), late (the await first:
  /heavy-late[-scoped]), at 64 and 256 in flight. Server on cores 0-7, client on 8-11.
  Bench2 (only with --shapes; server/Bench2.cs): api (/api-orders[-scoped], a JSON page of 50-100 orders),
  fortunes (/fortunes[-scoped], the TechEmpower shape), ingest (POST /ingest[-scoped] with the body
  measure/bench2-ingest.json). Their scoped endpoints open the scope through ArenaScope.Open().
Loop rows (FoldCostM4): reset loops at 1 KB and 100 KB per scope, and the wrong-hint loop (every
  scope keeps an object and folds), at 1, 6 and 12 threads.
Every run records: pause time and pause share, p99 (ASP.NET), requests per second or ns per iteration,
  peak resident and peak committed, and perf stat cycles, instructions, L2 misses, DRAM fills; ASP.NET runs
  also the bytes allocated per request and the share of the closed scopes that were reset (the rest folded).
Outputs: artifacts/arena/final/{state.json,gen0.json,runs/*.json,prof/*.data}."""
import json, os, re, shutil, statistics, subprocess, sys, time

W = os.path.abspath(os.path.join(os.path.dirname(__file__), "../../../../../.."))
F = os.path.join(W, "artifacts/arena/final")
RUNS = os.path.join(F, "runs")
PROF = os.path.join(F, "prof")
M4 = os.path.join(W, "artifacts/arena/m4")
LOCK = os.environ.get("LOCK", "")
DRY = os.environ.get("DRY") == "1"
SCOPES_ENV = os.environ.get("SCOPES_ENV", "DOTNET_GCArenaScopes=1")
STOCK_COMMIT = "6d574553e558082e62acb45eec182efb57f44762"
CLIENT_COMMIT = "76e3c03e6b29f1bbe1aca97d655c560db2320436"
FC = os.path.join(F, "FoldCostM4.dll")
FC_OPEN = os.path.join(F, "FoldCostOpen.dll")  # FoldCostM4 plus --mix reset-open and the background GC count
H = os.path.join(F, "harness")
DOTNET_BUILD = os.path.join(W, ".dotnet/dotnet")
OVERLAY = ("libcoreclr.so", "libclrjit.so", "System.Private.CoreLib.dll")
EVENTS = "cycles,instructions,l2_cache_req_stat.ic_dc_miss_in_l2,r0843"  # 4 of 6 counters: no multiplexing
EVNAMES = {"l2_cache_req_stat.ic_dc_miss_in_l2": "l2_miss", "r0843": "fills_dram"}
BASE_ENV = f"env -i HOME={os.environ.get('HOME', '/tmp')} PATH=/usr/bin:/bin DOTNET_DbgEnableMiniDump=0"
FLAVOURS = {"wks-bgc": "DOTNET_gcServer=0 DOTNET_gcConcurrent=1", "wks-nobgc": "DOTNET_gcServer=0 DOTNET_gcConcurrent=0",
            "svr-bgc": "DOTNET_gcServer=1 DOTNET_gcConcurrent=1", "svr-nobgc": "DOTNET_gcServer=1 DOTNET_gcConcurrent=0"}
DEFAULT_FLAVOURS = ("wks-bgc", "svr-bgc")
SHAPES = {"heavy": ("/heavy-sync", "/heavy-sync-scoped"), "light": ("/sync-buf", "/sync-scoped"),
          "late": ("/heavy-late", "/heavy-late-scoped")}
OPEN_PATHS = {"heavy": "/heavy-sync-open", "late": "/heavy-late-open"}  # the scoped endpoint through ArenaScope
# Bench2: chosen with --shapes only, so the default matrix is the first campaign's.
BENCH2_SHAPES = {"api": ("/api-orders", "/api-orders-scoped"), "fortunes": ("/fortunes", "/fortunes-scoped"),
                 "ingest": ("/ingest", "/ingest-scoped")}
DIRECT_PATHS = {"api": "/api-orders-direct"}  # the idiomatic endpoint of a shape (stock-direct)
BODY_FILES = {"/ingest": "measure/bench2-ingest.json", "/ingest-scoped": "measure/bench2-ingest.json"}  # POST bodies, in the harness
ARENASCOPE_PATHS = set(OPEN_PATHS.values()) | {scoped for _, scoped in BENCH2_SHAPES.values()}  # scoped through ArenaScope.Open()
CONFIGS = ("stock", "stock-gen0", "off", "on", "off-scoped", "on-unscoped")  # --configs; also the rest of ALL_CONFIGS
ALL_CONFIGS = CONFIGS + ("on-open", "on-rerun", "off-rerun", "stock-gen0x", "stock-direct")
CONCS = (64, 256)
LOOPS = {"reset": ("plain-reset", "reset"), "wronghint": ("plain-fold", "fold")}  # (unscoped mix, scoped mix)
LOOP_BYTES = (1024, 102400)
THREADS = (1, 6, 12)
WRONGHINT_THREADS = None  # None: the same as THREADS (--wronghint-threads)
EXTRAS = None             # None: every row of the default flavours; else {(shape, conc)} (--extras)
ALL_FLAVOURS = dict(FLAVOURS)  # the profile's flavours do not depend on the filters
GEN0_MB = (4, 8, 16, 32, 64, 128, 256, 512)  # per heap; probed by bisection on peak resident memory
ASP_WARM, ASP_DUR, LOOP_SECONDS = 10, 20, 8
PROBE_WARM, PROBE_DUR, PROBE_SECONDS = 5, 10, 5


# ---------------------------------------------------------------- roots and stamps

def stamp(lib):
    """The @Commit stamp compiled into a libcoreclr.so."""
    with open(lib, "rb") as f:
        m = re.search(rb"@Commit: ([0-9a-f]{7,40})", f.read())
    return m.group(1).decode() if m else None


def state():
    return json.load(open(os.path.join(F, "state.json")))


def roots():
    s = state()
    return {"stock": os.path.join(M4, "roots/stock-6d574553e55"), "asp-stock": os.path.join(M4, "roots/asp-stock"),
            "asp-client": os.path.join(M4, "roots/asp-client"), "final": s["final_root"], "asp-final": s["asp_final_root"]}


def libof(root):
    if os.path.exists(os.path.join(root, "libcoreclr.so")):
        return os.path.join(root, "libcoreclr.so")
    fw = os.path.join(root, "shared/Microsoft.NETCore.App")
    (ver,) = os.listdir(fw)
    return os.path.join(fw, ver, "libcoreclr.so")


def expected_stamps():
    c = state()["final_commit_full"]
    return {"stock": STOCK_COMMIT, "asp-stock": STOCK_COMMIT, "asp-client": CLIENT_COMMIT, "final": c, "asp-final": c}


def check_stamps(names=None):
    """Fails unless every root carries the commit it stands for. Returns {root: stamp}."""
    if DRY:
        return {}
    r, want, got = roots(), expected_stamps(), {}
    for k in names or r:
        got[k] = stamp(libof(r[k]))
        if got[k] != want[k]:
            sys.exit(f"STAMP MISMATCH {k}: {r[k]} has @Commit {got[k]}, expected {want[k]}")
    return got


def guard_root(path):
    """An ASP.NET root must be a real copy: no link on it, and not the SDK the builds use."""
    real = os.path.realpath(path)
    for bad in (os.path.realpath(os.path.join(W, ".dotnet")), os.path.realpath(os.path.join(M4, "roots/asp-client"))):
        if real == bad or real.startswith(bad + "/"):
            sys.exit(f"root guard: {path} resolves into {bad}")
    for p in (path, os.path.join(path, "shared"), os.path.join(path, "shared/Microsoft.NETCore.App")):
        if os.path.islink(p):
            sys.exit(f"root guard: {p} is a symbolic link")


# ---------------------------------------------------------------- the lock

class Done:
    def __init__(self, rc, out, err):
        self.returncode, self.stdout, self.stderr = rc, out, err


def locked(cmd):
    """One exclusive lock per call. The workloads carry their own `timeout`."""
    if DRY:
        print("LOCKED: " + " ".join(cmd.split()))
        return Done(0, "", "")
    if not LOCK:
        sys.exit("LOCK is not set: every machine step takes the machine lock")
    p = subprocess.run([LOCK, "bash", "-c", cmd], capture_output=True, text=True)
    return Done(p.returncode, p.stdout, p.stderr)


# ---------------------------------------------------------------- prepare

def git_full(sha):
    return subprocess.run(["git", "-C", W, "rev-parse", sha], capture_output=True, text=True, check=True).stdout.strip()


def prepare(final_commit, core_root):
    full = git_full(final_commit)
    short = full[:11]
    got = stamp(os.path.join(core_root, "libcoreclr.so"))
    if got != full:
        sys.exit(f"{core_root}/libcoreclr.so has @Commit {got}, expected {full}")
    if not os.path.exists(os.path.join(core_root, "libcoreclr.so.dbg")):
        print("WARNING: no libcoreclr.so.dbg beside the final runtime; the profile will have no runtime symbols")
    os.makedirs(os.path.join(F, "roots"), exist_ok=True)
    final_root = os.path.join(F, "roots", f"final-{short}")
    asp_final = os.path.join(F, "roots", f"asp-final-{short}")
    fw_src = os.path.dirname(libof(os.path.join(M4, "roots/asp-stock")))
    stock_root = os.path.join(M4, "roots/stock-6d574553e55")
    script = f"""set -e
rm -rf {final_root} {asp_final} {H}
cp -a {core_root} {final_root}
cp -a {M4}/roots/asp-stock {asp_final}
FW={asp_final}/shared/Microsoft.NETCore.App/{os.path.basename(fw_src)}
for f in {' '.join(OVERLAY)}; do cp {core_root}/$f $FW/$f; done
[ -f {core_root}/libcoreclr.so.dbg ] && cp {core_root}/libcoreclr.so.dbg $FW/ || true
cp {M4}/FoldCostM4.dll {F}/
{DOTNET_BUILD} $(ls {W}/.dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1) -nologo -nostdlib -noconfig -o+ -unsafe \
  $(for f in {stock_root}/System.Private.CoreLib.dll {stock_root}/System.Runtime.dll {stock_root}/System.*.dll; do echo -r:$f; done | sort -u) \
  -out:{FC_OPEN} {W}/src/tests/GC/Arena/aspnet/measure/FoldCostOpen.cs 2>&1 | tail -5
test -f {FC_OPEN}
mkdir -p {H}
cd {W}/src/tests/GC/Arena/aspnet
tar --exclude=bin --exclude=obj --exclude=bin-ra --exclude=obj-ra --exclude=__pycache__ --exclude=results -cf - . | tar -C {H} -xf -
cd {H}
{DOTNET_BUILD} build -c Release server/Server.csproj -nologo -v q 2>&1 | tail -3
{DOTNET_BUILD} build -c Release client/Client.csproj -nologo -v q 2>&1 | tail -3
test -f {H}/server/bin/Release/net12.0/Server.dll
test -f {H}/client/bin/Release/net12.0/Client.dll
"""
    p = locked(script)
    print(p.stdout[-1500:], p.stderr[-1500:])
    if p.returncode:
        sys.exit(f"prepare failed rc={p.returncode}")
    guard_root(asp_final)
    json.dump({"final_commit_full": full, "final_root": final_root, "asp_final_root": asp_final,
               "core_root_source": core_root, "prepared": time.strftime("%Y-%m-%d %H:%M:%S")},
              open(os.path.join(F, "state.json"), "w"), indent=1)
    print("stamps:", check_stamps())
    # The API must bind on the final branch, or the scoped rows would silently measure nothing.
    rec = loop_run("check-loop-on", "final", "svr-bgc", "reset", 1024, 1, True, seconds=1, force=True)
    if not DRY and (not rec["result"] or rec["result"].get("active") != "1"):
        sys.exit("FoldCostM4 found no working scope API on the final branch (active=0): update its binding")
    rec = asp_run("check-asp-on", "asp-final", "svr-bgc", SCOPES_ENV, "/heavy-sync-scoped", 64, warm=2, dur=4, force=True)
    if not DRY and rec.get("probe_enter") is not True:
        sys.exit("the server's ArenaApi did not bind or enter on the final branch: update ArenaApi.Bind")
    rec = loop_run("check-loop-open", "final", "svr-bgc", "reset-open", 1024, 1, True, seconds=1, force=True, dll=FC_OPEN)
    if not DRY and (not rec["result"] or rec["result"].get("active") != "1"):
        sys.exit("FoldCostOpen: ArenaScope.Open() opened nothing on the final branch (active=0): update its binding")
    rec = asp_run("check-asp-open", "asp-final", "svr-bgc", SCOPES_ENV, "/heavy-sync-open", 64, warm=2, dur=4, force=True)
    if not DRY and rec.get("probe_open") is not True:
        sys.exit("the server's ArenaScopeApi did not bind or open on the final branch: update ArenaScopeApi.Bind")
    print("prepare ok")


# ---------------------------------------------------------------- one run

def parse_perf(path):
    out = {}
    if not os.path.exists(path):
        return None
    for line in open(path):
        f = line.strip().split(",")
        if len(f) < 3 or line.startswith("#") or f[0].startswith("<"):
            continue
        try:
            out[EVNAMES.get(f[2], f[2])] = float(f[0])
        except ValueError:
            pass
    return out


def done(name):
    p = os.path.join(RUNS, name + ".json")
    if os.path.exists(p):
        r = json.load(open(p))
        if r.get("ok"):
            return r
    return None


def loop_run(name, root, flavour, mix, nbytes, threads, scopes, gen0=None, seconds=LOOP_SECONDS, force=False, dll=None):
    os.makedirs(RUNS, exist_ok=True)
    if not force and (r := done(name)):
        return r
    pf = os.path.join(RUNS, name + ".perf")
    env = f"{BASE_ENV} {FLAVOURS[flavour]}" + (f" {SCOPES_ENV}" if scopes else "") + (f" {gen0_env(gen0)}" if gen0 else "")
    work = (f"timeout 180 {roots()[root]}/corerun {dll or FC} --mix {mix} --bytes {nbytes} --threads {threads} "
            f"--iters 100000000 --seconds {seconds}")
    t0 = time.strftime("%H:%M:%S")
    p = locked(f"{env} perf stat -x, -o {pf} -e {EVENTS} -- {work}")
    m = re.search(r"RESULT .*", p.stdout)
    res = dict(kv.split("=", 1) for kv in m.group(0).split()[1:] if "=" in kv) if m else None
    active_ok = res is not None and res.get("active") == ("1" if scopes else "0")
    rec = {"name": name, "kind": "loop", "start": t0, "root": root, "stamp": None if DRY else stamp(libof(roots()[root])),
           "flavour": flavour, "mix": mix, "bytes": nbytes, "threads": threads, "scopes": scopes, "gen0_mb": gen0,
           "dll": os.path.basename(dll or FC),
           "rc": p.returncode, "result": res, "perf": parse_perf(pf), "stderr": p.stderr[-1500:],
           "ok": p.returncode == 100 and active_ok}
    if not DRY:
        json.dump(rec, open(os.path.join(RUNS, name + ".json"), "w"), indent=1)
    print(f"[{t0}] {name} rc={p.returncode} active_ok={active_ok} iters={res and res.get('iters')}", flush=True)
    return rec


def gen0_env(mb):
    """A FIXED gen0 budget: the smallest (GCgen0size) and the largest (GCGen0MaxBudget) set to the same value.
    The names are the runtime's (src/coreclr/gc/gcconfig.h) and are case-sensitive on Linux. Until bench3 the
    second was spelled GCgen0MaxBudget, which the runtime does not read: those rows (the first campaign's and
    bench2's stock-gen0) ran with the smallest budget set and the largest at its default (200 MB per heap
    under server GC; the larger of 6 MB and the smallest budget under workstation GC, so the workstation rows
    with 8 MB or more were fixed anyway). gen0_check() reads the result back from the runtime."""
    return f"DOTNET_GCgen0size={hex(mb << 20)} DOTNET_GCGen0MaxBudget={hex(mb << 20)}"


def gen0_check(mb, server):
    """Whether the runtime used the fixed budget of gen0_env(mb), from a server dump: the largest budget as the
    GC reports it after its own adjustments (GC.GetConfigurationVariables), and, when the server reports it
    (bench3 harness), the budget in force at every collection of the window (GC.GetGenerationBudget(0))."""
    want = mb << 20
    cfg = ((server.get("gcConfig") or {}).get("all") or {})
    b = server.get("gen0Budget") or {}
    out = {"want": want, "gen0size_reported": int(cfg.get("Gen0Size", -1)), "max_reported": int(cfg.get("GCGen0MaxBudget", -1)),
           "heap_count": int(cfg.get("HeapCount", -1)),
           "budget_min": b.get("min"), "budget_max": b.get("max"), "budget_samples": b.get("samples")}
    # Both env variables must be in force. The largest budget (GCGen0MaxBudget) is what the GC computed at
    # init and reports here, so this is the effective largest budget, not just the environment.
    # The runtimes of this campaign do not list Gen0Size in GetConfigurationVariables (it is absent), so the
    # smallest budget is checked through the budget the GC had in force at every collection instead: under
    # workstation GC (one heap) a fixed smallest = largest budget shows as min = max = want over all samples.
    out["max_ok"] = out["max_reported"] == want
    if out["gen0size_reported"] >= 0:
        out["max_ok"] = out["max_ok"] and out["gen0size_reported"] == want
    if out["heap_count"] == 1 and (out["budget_samples"] or 0) > 0:
        out["max_ok"] = out["max_ok"] and out["budget_min"] == want and out["budget_max"] == want
    return out


def asp_run(name, root, flavour, env_extra, path, conc, gen0=None, warm=ASP_WARM, dur=ASP_DUR, force=False):
    os.makedirs(RUNS, exist_ok=True)
    if not force and (r := done(name)):
        return r
    pf, cj = os.path.join(RUNS, name + ".perf"), os.path.join(RUNS, name + ".client.json")
    sl, cl = os.path.join(RUNS, name + ".server.log"), os.path.join(RUNS, name + ".client.log")
    for f in (pf, cj, sl, cl):
        if os.path.exists(f):
            os.remove(f)
    R = roots()
    env = f"{BASE_ENV} {FLAVOURS[flavour]} {env_extra}" + (f" {gen0_env(gen0)}" if gen0 else "")
    server = (f"{env} ASPNETCORE_URLS=http://127.0.0.1:5077 taskset -c 0-7 {R[root]}/dotnet "
              f"{H}/server/bin/Release/net12.0/Server.dll")
    client = (f"{BASE_ENV} DOTNET_gcServer=0 taskset -c 8-11 {R['asp-client']}/dotnet {H}/client/bin/Release/net12.0/Client.dll "
              f"--url http://127.0.0.1:5077 --path {path} --conc {conc} --warmup {warm} --duration {dur} --out {cj}"
              + (f" --body-file {os.path.join(H, BODY_FILES[path])}" if path in BODY_FILES else ""))
    script = f"""
{server} > {sl} 2>&1 &
S=$!
for i in $(seq 150); do curl -s -o /dev/null http://127.0.0.1:5077/ctl/ping && break; sleep 0.2; done
{client} > {cl} 2>&1 &
C=$!
sleep {warm + 0.5}
perf stat -x, -o {pf} -e {EVENTS} -p $S -- sleep {dur - 1}
wait $C; echo client=$?
kill -TERM $S; wait $S 2>/dev/null
"""
    t0 = time.strftime("%H:%M:%S")
    p = locked(script)
    rec = {"name": name, "kind": "asp", "start": t0, "root": root, "stamp": None if DRY else stamp(libof(R[root])),
           "flavour": flavour, "env": env_extra, "gen0_mb": gen0, "path": path, "conc": conc, "window_s": dur - 1,
           "rc": p.returncode, "out": p.stdout[-500:], "perf": parse_perf(pf), "ok": False}
    if os.path.exists(sl):
        m = re.search(r"probe enter=(True|False)", open(sl, errors="replace").read())
        rec["probe_enter"] = (m.group(1) == "True") if m else None
        m = re.search(r"probe open=(True|False)", open(sl, errors="replace").read())
        rec["probe_open"] = (m.group(1) == "True") if m else None
    if os.path.exists(cj):
        c = json.load(open(cj))
        rec["client"], s = c["client"], c["server"]
        rec["server"] = {k: s.get(k) for k in ("rps", "requests", "gen0Count", "gen1Count", "gen2Count", "pauseTotalMs",
                                               "pauseShareWall", "peakRssBytes", "peakCommittedBytes", "allocatedBytes",
                                               "bytesPerRequest", "pausePerGcP99Ms", "pausePerGcMaxMs", "gcConfig",
                                               "recordedByGen", "recordedByKind", "lastBackgroundGcIndex", "gcMissed",
                                               "gen0Budget")}
        a = s.get("arena") or {}
        rec["arena"] = {k: a.get(k) for k in ("scopesOpened", "scopesClosed", "scopesReset", "scopesFolded", "resetShare",
                                             "inertEnters", "bytesPerScope", "foldReasons", "escapesByPath")}
        clean = not c["client"].get("errors") and not c["client"].get("non200")
        # On the final branch the server's start-up probe must enter exactly when scopes are switched on.
        rec["ok"] = clean and (root != "asp-final" or rec.get("probe_enter") is (SCOPES_ENV in env_extra))
        if path in ARENASCOPE_PATHS and SCOPES_ENV in env_extra:  # these rows must really open scopes through ArenaScope.Open()
            rec["ok"] = rec["ok"] and rec.get("probe_open") is True
        if gen0:  # a tuned row is only a tuned row if the runtime took the budget
            rec["gen0_check"] = gen0_check(gen0, s)
            rec["ok"] = rec["ok"] and rec["gen0_check"]["max_ok"]
    if not DRY:
        json.dump(rec, open(os.path.join(RUNS, name + ".json"), "w"), indent=1)
    print(f"[{t0}] {name} rc={p.returncode} ok={rec['ok']} rps={rec.get('client', {}).get('rps')}", flush=True)
    return rec


# ---------------------------------------------------------------- the matrix

def asp_specs(gen0):
    """(name, root, flavour, env, path, conc, gen0) for one repetition."""
    out = []
    for fl in FLAVOURS:
        for shape, (plain, scoped) in SHAPES.items():
            for conc in CONCS:
                b = f"asp-{fl}-{shape}-c{conc}"
                out.append((f"{b}-stock", "asp-stock", fl, "", plain, conc, None))
                g = gen0.get(f"asp:{fl}:{shape}:{conc}", "?")
                out.append((f"{b}-stock-gen0", "asp-stock", fl, "", plain, conc, g))
                if g == GEN0_MB[0]:  # the probe ended at the smallest budget: the next one up as well
                    out.append((f"{b}-stock-gen0x", "asp-stock", fl, "", plain, conc, GEN0_MB[1]))
                if shape in DIRECT_PATHS:
                    out.append((f"{b}-stock-direct", "asp-stock", fl, "", DIRECT_PATHS[shape], conc, None))
                out.append((f"{b}-off", "asp-final", fl, "", plain, conc, None))
                out.append((f"{b}-on", "asp-final", fl, SCOPES_ENV, scoped, conc, None))
                if fl in DEFAULT_FLAVOURS and (EXTRAS is None or (shape, conc) in EXTRAS):
                    out.append((f"{b}-off-scoped", "asp-final", fl, "", scoped, conc, None))
                    out.append((f"{b}-on-unscoped", "asp-final", fl, SCOPES_ENV, plain, conc, None))
                out.append((f"{b}-off-rerun", "asp-final", fl, "", plain, conc, None))
                out.append((f"{b}-on-rerun", "asp-final", fl, SCOPES_ENV, scoped, conc, None))
                if shape in OPEN_PATHS:
                    out.append((f"{b}-on-open", "asp-final", fl, SCOPES_ENV, OPEN_PATHS[shape], conc, None))
    return [x for x in out if config_of(x[0]) in CONFIGS]


def config_of(name):
    """The configuration a run name ends with (the longest match: stock-gen0 before stock)."""
    return max((c for c in ALL_CONFIGS if name.endswith("-" + c)), key=len)


def loop_specs(gen0):
    """(name, root, flavour, mix, bytes, threads, scopes, gen0, dll) for one repetition."""
    out = []
    for fl in FLAVOURS:
        for loop, (plain, scoped) in LOOPS.items():
            for nb in LOOP_BYTES:
                for t in (WRONGHINT_THREADS if loop == "wronghint" and WRONGHINT_THREADS is not None else THREADS):
                    b = f"loop-{fl}-{loop}-b{nb}-t{t}"
                    out.append((f"{b}-stock", "stock", fl, plain, nb, t, False, None, FC))
                    if loop == "reset":
                        out.append((f"{b}-stock-gen0", "stock", fl, plain, nb, t, False, gen0.get(f"loop:{fl}:{nb}:{t}", "?"), FC))
                    out.append((f"{b}-off", "final", fl, plain, nb, t, False, None, FC))
                    out.append((f"{b}-on", "final", fl, scoped, nb, t, True, None, FC))
                    out.append((f"{b}-off-rerun", "final", fl, plain, nb, t, False, None, FC_OPEN))
                    out.append((f"{b}-on-rerun", "final", fl, scoped, nb, t, True, None, FC_OPEN))
                    if loop == "reset":
                        out.append((f"{b}-on-open", "final", fl, "reset-open", nb, t, True, None, FC_OPEN))
    return [x for x in out if config_of(x[0]) in CONFIGS]


def load_gen0():
    p = os.path.join(F, "gen0.json")
    return json.load(open(p)) if os.path.exists(p) else {}


def probe():
    """For each row: the final branch's scoped run gives the target peak resident memory; stock is then
    run at gen0 budgets chosen by bisection over GEN0_MB, and the closest one is kept."""
    check_stamps()
    gen0 = load_gen0()

    def bisect(key, target, run):
        lo, hi, seen = 0, len(GEN0_MB) - 1, []
        while lo <= hi:
            mid = (lo + hi) // 2
            rss = run(GEN0_MB[mid])
            if rss is None:
                break
            seen.append((abs(rss - target), GEN0_MB[mid], rss))
            if rss < target:
                lo = mid + 1
            else:
                hi = mid - 1
        if seen:
            gen0[key] = min(seen)[1]
            json.dump(gen0, open(os.path.join(F, "gen0.json"), "w"), indent=1)
            print(f"probe {key}: target {target:,.0f}, probed {[(g, r) for _, g, r in seen]} -> {gen0[key]} MB", flush=True)

    for fl in FLAVOURS:
        for shape, (plain, scoped) in SHAPES.items():
            for conc in CONCS:
                key = f"asp:{fl}:{shape}:{conc}"
                if key in gen0:
                    continue
                t = asp_run(f"probe-{fl}-{shape}-c{conc}-on", "asp-final", fl, SCOPES_ENV, scoped, conc, warm=PROBE_WARM, dur=PROBE_DUR)
                if not t.get("ok"):
                    print(f"probe target failed: {t['name']}", flush=True)
                    continue
                bisect(key, t["server"]["peakRssBytes"], lambda g: (asp_run(
                    f"probe-{fl}-{shape}-c{conc}-stock-gen0{g}", "asp-stock", fl, "", plain, conc, gen0=g,
                    warm=PROBE_WARM, dur=PROBE_DUR).get("server") or {}).get("peakRssBytes"))
        for nb in (LOOP_BYTES if "reset" in LOOPS else ()):
            for t in THREADS:
                key = f"loop:{fl}:{nb}:{t}"
                if key in gen0:
                    continue
                on = loop_run(f"probe-{fl}-b{nb}-t{t}-on", "final", fl, "reset", nb, t, True, seconds=PROBE_SECONDS)
                if not on.get("ok"):
                    print(f"probe target failed: {on['name']}", flush=True)
                    continue
                bisect(key, float(on["result"]["peakResidentMB"]), lambda g: float((loop_run(
                    f"probe-{fl}-b{nb}-t{t}-stock-gen0{g}", "stock", fl, "plain-reset", nb, t, False, gen0=g,
                    seconds=PROBE_SECONDS).get("result") or {}).get("peakResidentMB", "nan")))


def run(reps):
    check_stamps()
    gen0 = load_gen0()
    for rep in range(reps):  # repetition-major: drift spreads over every configuration
        for n, root, fl, env, path, conc, g in asp_specs(gen0):
            if g == "?":
                sys.exit(f"no gen0 probe for {n}: run `probe` first")
            asp_run(f"{n}-r{rep}", root, fl, env, path, conc, gen0=g)
        for n, root, fl, mix, nb, t, sc, g, dll in loop_specs(gen0):
            if g == "?":
                sys.exit(f"no gen0 probe for {n}: run `probe` first")
            loop_run(f"{n}-r{rep}", root, fl, mix, nb, t, sc, gen0=g, dll=dll)


# ---------------------------------------------------------------- the profile (T2 and T3)

# Buckets, by symbol. T3 (the shared-write step) addresses the first, T2 (the managed fast path) the second.
BUCKETS = [
    ("allocator lock and shared allocation state (T3)",
     r"enter_spin_lock|leave_spin_lock|try_allocate_more_space|allocate_more_space|adjust_limit_clr|soh_try_fit|"
     r"a_fit_free_list|get_new_region|arena_update_busy|arena_note_|arena_take_back|arena_fix_context|arena_lock|"
     r"arena_unlocked|more_space"),
    ("native enter and exit: transition and bookkeeping (T2)",
     r"EnterArenaScope|ExitArenaScope|_EnterArenaScope|_ExitArenaScope|arena_enter|arena_exit|GetArenaScopeRanges|"
     r"QCall|PInvoke|InlinedCallFrame|Preemptive|RareDisable|ThePreStub|GetThread|__tls_get_addr|tls_get"),
    ("close check (stack scan)", r"CheckAndExit|ArenaCloseCheck|StackFrameIterator|EECodeManager|GcInfoDecoder|Unwind|"
     r"unwind|ExecutionManager|FindMethodCode|RangeSection|EnumGcRefs|CrawlFrame"),
    ("reset", r"arena_reset|memset|memclr|clear_memory"),
    ("collections", r"gc_heap::(mark|plan|relocate|compact|sweep|garbage_collect|gc1|background|bgc)|GarbageCollect|"
     r"gc_thread|mark_object|scan_"),
    ("benchmark overhead (Stopwatch; the reflection-bound delegates)",
     r"clock_gettime|vdso|minipal_hires|QueryPerformance|Stopwatch|DelegateShuffleThunk"),
    ("loop body (JIT)", r"Program::|FoldCost|Churn|Worker"),
    ("kernel scheduler", r"pick_next|update_curr|__schedule|sched_yield|eevdf|switch_to|finish_task_switch|"
     r"enqueue_|dequeue_|yield"),
]


def build_id(path):
    """The GNU build ID of an ELF file, or None."""
    p = subprocess.run(["readelf", "-n", path], capture_output=True, text=True)
    m = re.search(r"Build ID: ([0-9a-f]+)", p.stdout)
    return m.group(1) if m else None


def profile(root=None, commit=None):
    """With root and commit: profile that runtime (its stamp must be the commit) into prof-<commit>/.
    The runtime's symbols must be its own: libcoreclr.so.dbg beside it with the same build ID, or the
    runtime's frames come out as bare addresses and every bucket but the JIT's is empty."""
    if root:
        full, prof = git_full(commit), os.path.join(F, f"prof-{git_full(commit)[:11]}")
        if not DRY and stamp(os.path.join(root, "libcoreclr.so")) != full:
            sys.exit(f"STAMP MISMATCH: {root}/libcoreclr.so has @Commit {stamp(os.path.join(root, 'libcoreclr.so'))}, expected {full}")
    else:
        check_stamps(["final"])
        root, prof = roots()["final"], PROF
    if not DRY:
        so, dbg = build_id(os.path.join(root, "libcoreclr.so")), build_id(os.path.join(root, "libcoreclr.so.dbg"))
        if so is None or so != dbg:
            sys.exit(f"SYMBOLS MISMATCH: {root}/libcoreclr.so has build ID {so}, its .dbg has {dbg}")
        print(f"profile root {root}: libcoreclr.so and its .dbg share build ID {so}", flush=True)
    os.makedirs(prof, exist_ok=True)
    for fl in ("svr-bgc", "wks-bgc"):
        for ev in ("cycles", "r0243") if fl == "svr-bgc" else ("cycles",):
            d = os.path.join(prof, f"loop-{fl}-reset-b1024-t12-{ev}.data")
            env = f"{BASE_ENV} {ALL_FLAVOURS[fl]} {SCOPES_ENV} DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0"
            p = locked(f"{env} perf record -e {ev} -c {'1000003' if ev == 'cycles' else '2003'} -g -o {d} -- "
                       f"timeout 120 {root}/corerun {FC} --mix reset --bytes 1024 --threads 12 "
                       f"--iters 100000000 --seconds 8")
            print(f"profile {os.path.basename(d)} rc={p.returncode}", flush=True)


def profile_table():
    import glob
    for d in sorted(glob.glob(os.path.join(F, "prof*", "*.data"))):
        p = subprocess.run(["perf", "report", "-f", "-i", d, "--stdio", "--no-children", "-g", "none", "--sort", "symbol",
                            "--percent-limit", "0.01"], capture_output=True, text=True)
        rows = []
        for line in p.stdout.splitlines():
            m = re.match(r"\s+([\d.]+)%\s+\[(.)\]\s+(.*\S)", line)
            if m:
                rows.append((float(m.group(1)), m.group(2), m.group(3).strip()))
        share = {b: 0.0 for b, _ in BUCKETS}
        share["other kernel"] = share["other"] = 0.0
        for pct, kind, sym in rows:
            for b, rx in BUCKETS:
                if re.search(rx, sym):
                    share[b] += pct
                    break
            else:
                share["other kernel" if kind == "k" else "other"] += pct
        print(f"\n### {os.path.basename(os.path.dirname(d))}/{os.path.basename(d)}\n\n| bucket | share |\n|---|--:|")
        for b, v in share.items():
            print(f"| {b} | {v:.1f}% |")
        print("\n| top symbols | share |\n|---|--:|")
        for pct, _, sym in rows[:20]:
            print(f"| `{sym[:110]}` | {pct:.2f}% |")


# ---------------------------------------------------------------- tables

def med(xs):
    xs = [x for x in xs if x == x]
    if not xs:
        return "n/a"
    f = lambda v: f"{v:,.0f}" if abs(v) >= 100 else (f"{v:,.2f}" if abs(v) >= 1 else f"{v:.3f}")
    return f"{f(statistics.median(xs))} ({f(min(xs))}-{f(max(xs))})" if len(xs) > 1 else f(xs[0])


def table():
    import glob
    asp, loop, bad = {}, {}, []
    for p in sorted(glob.glob(os.path.join(RUNS, "*-r[0-9]*.json"))):
        if p.endswith(".client.json"):  # the client's own output beside each ASP.NET record, not a record
            continue
        r = json.load(open(p))
        if not r.get("ok"):
            bad.append(r["name"])
            continue
        key = re.sub(r"-r\d+$", "", r["name"])
        # perf names a counter it could only count in user mode (perf_event_paranoid) with a :u suffix
        pf = {EVNAMES.get(k.removesuffix(":u"), k.removesuffix(":u")): v for k, v in (r.get("perf") or {}).items()}
        g = lambda k: pf.get(k, float("nan"))
        if r["kind"] == "asp":
            s, c = r["server"], r["client"]
            n = c["rps"] * r["window_s"]
            asp.setdefault(key, []).append({
                "pause ms": s["pauseTotalMs"], "pause share %": 100 * s["pauseShareWall"], "p99 ms": c["latP99Us"] / 1000,
                "req/s": c["rps"], "peak RSS MB": s["peakRssBytes"] / 2**20, "peak committed MB": s["peakCommittedBytes"] / 2**20,
                "bytes/req": s["bytesPerRequest"],
                "scopes reset %": (lambda a: 100 * a["scopesReset"] / a["scopesClosed"] if a.get("scopesClosed") else float("nan"))(r.get("arena") or {}),
                "cycles/req": g("cycles") / n, "instr/req": g("instructions") / n, "L2 miss/req": g("l2_miss") / n,
                "DRAM fills/req": g("fills_dram") / n, "GCs": s["gen0Count"] + s["gen1Count"] + s["gen2Count"],
                "gen2 GCs": s["gen2Count"],
                "background GCs": (s.get("recordedByKind") or [0, 0, float("nan")])[2]})
        else:
            res = r["result"]
            it, thr, el = float(res["iters"]), int(res["threads"]), float(res["elapsedMs"])
            loop.setdefault(key, []).append({
                "pause ms": float(res["gcPauseMs"]), "pause share %": 100 * float(res["gcPauseMs"]) / el,
                "ns/iter/thread": float(res["wallPerWorkerMs"]) * 1e6 / (it / thr),
                "peak RSS MB": float(res["peakResidentMB"]), "peak committed MB": float(res["peakCommittedMB"]),
                "cycles/iter": g("cycles") / it, "instr/iter": g("instructions") / it, "L2 miss/iter": g("l2_miss") / it,
                "DRAM fills/iter": g("fills_dram") / it, "GCs": sum(int(x) for x in res["gcs"].split("/")),
                "gen2 GCs": int(res["gcs"].split("/")[2]),
                "background GCs seen": float(res.get("bgcSeen", "nan"))})
    for title, rows in (("ASP.NET", asp), ("Loops", loop)):
        if not rows:
            continue
        cols = list(next(iter(rows.values()))[0])
        print(f"\n## {title}: median (min-max) of the repetitions\n")
        print("| row | n | " + " | ".join(cols) + " |")
        print("|---|--:|" + "--:|" * len(cols))
        for k in sorted(rows):
            print(f"| {k.split('-', 1)[1]} | {len(rows[k])} | " + " | ".join(med([x[c] for x in rows[k]]) for c in cols) + " |")
    if bad:
        print(f"\nExcluded (not ok: wrong scope state, client errors or a failed run): {', '.join(bad)}")
    profile_table()


def plan(reps):
    gen0 = {}
    a, l = asp_specs(gen0), loop_specs(gen0)
    asp_s, loop_s = ASP_WARM + ASP_DUR + 6, LOOP_SECONDS + 3
    probes_asp = len(FLAVOURS) * len(SHAPES) * len(CONCS) * 4 * (PROBE_WARM + PROBE_DUR + 6)
    loop_rows = len(FLAVOURS) * len(LOOP_BYTES) * len(THREADS) if "reset" in LOOPS else 0
    probes_loop = loop_rows * 4 * (PROBE_SECONDS + 3)
    total = reps * (len(a) * asp_s + len(l) * loop_s) + probes_asp + probes_loop + 4 * 12
    print(f"ASP.NET runs per repetition: {len(a)}; loop runs per repetition: {len(l)}; repetitions: {reps}")
    print(f"probes: {len(FLAVOURS) * len(SHAPES) * len(CONCS)} ASP.NET rows and {loop_rows} loop rows, about 4 runs each")
    print(f"estimated machine time: {total / 3600:.1f} h (ASP.NET {reps * len(a) * asp_s / 3600:.1f} h, "
          f"loops {reps * len(l) * loop_s / 3600:.1f} h, probes {(probes_asp + probes_loop) / 3600:.1f} h, profile 0.1 h)")
    if "--list" in sys.argv:
        for s in a + l:
            print("  ", s[0])
    else:
        for s in a[:6] + l[:4]:
            print("  e.g.", s[0])


if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else "plan"
    arg = lambda k, d=None: sys.argv[sys.argv.index(k) + 1] if k in sys.argv else d
    reps = int(arg("--reps", 3))
    csv = lambda k: arg(k).split(",") if arg(k) else None

    def keep(d, names, what):
        for n in names:
            if n not in d:
                sys.exit(f"unknown {what} {n}: one of {', '.join(d)}")
        return {k: v for k, v in d.items() if k in names}
    if csv("--flavours"):
        FLAVOURS = keep(FLAVOURS, csv("--flavours"), "flavour")
    if csv("--shapes"):
        SHAPES = keep({**SHAPES, **BENCH2_SHAPES}, csv("--shapes"), "shape")
    if csv("--loops"):
        LOOPS = keep(LOOPS, csv("--loops"), "loop")
    if "--no-loops" in sys.argv:
        LOOPS = {}
    if csv("--concs"):
        CONCS = tuple(int(x) for x in csv("--concs"))
    if csv("--loop-bytes"):
        LOOP_BYTES = tuple(int(x) for x in csv("--loop-bytes"))
    if csv("--threads"):
        THREADS = tuple(int(x) for x in csv("--threads"))
    if csv("--wronghint-threads"):
        WRONGHINT_THREADS = tuple(int(x) for x in csv("--wronghint-threads"))
    if csv("--configs"):
        for n in csv("--configs"):
            if n not in ALL_CONFIGS:
                sys.exit(f"unknown configuration {n}: one of {', '.join(ALL_CONFIGS)}")
        CONFIGS = tuple(csv("--configs"))
    if arg("--extras") is not None:
        EXTRAS = {(x.split(":")[0], int(x.split(":")[1])) for x in arg("--extras").split(",") if x}
    if mode == "plan":
        plan(reps)
    elif mode == "prepare":
        prepare(arg("--final-commit"), arg("--final-core-root"))
    elif mode == "probe":
        probe()
    elif mode == "run":
        run(reps)
    elif mode == "profile":
        profile(arg("--root"), arg("--commit"))
    elif mode == "table":
        table()
    elif mode == "all":
        prepare(arg("--final-commit"), arg("--final-core-root"))
        probe(); run(reps); profile(); table()
    else:
        sys.exit(__doc__)
