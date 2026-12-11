#!/usr/bin/env python3
"""Arena ASP.NET matrix (copied from flow-measure's run_matrix.py and reworked).

Usage:
  run_matrix.py [--out DIR] [--warmup S] [--duration S] [--reps N] [--configs A,B,...] [--concs 1,8,...]
  run_matrix.py --safety [--out DIR]       C with DOTNET_GCArenaVerifyClose=2, conc 64, 20 s per scoped endpoint
  run_matrix.py --smoke [--out DIR]        every configuration and endpoint once, conc 8, 3 s, no warm-up
  run_matrix.py --heavy [--roots DIR] ...  the heavy-request matrix S1-S6 (results/heavy-matrix.md); with
                                           --safety, the heavy scoped endpoints under GCArenaVerifyClose=2

Every server+client pair runs under the machine-wide measurement lock (flock on
/tmp/arena-build.lock, the lock with-build-lock.sh takes), one lock per run, so
other work can interleave between runs. Do not run this script under
with-build-lock.sh: it would wait on itself. With ARENA_LOCK_HELD=1 it takes no
lock (the caller holds it).

The server is pinned to cores 0-7 and the client to cores 8-11. The client
always runs on dotnet-stock.
"""
import argparse, fcntl, json, os, signal, statistics, subprocess, sys, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "../../../../.."))
ROOTS = os.path.join(REPO, "artifacts/arena/aspnet")
HEAVY_ROOTS = os.path.join(REPO, "artifacts/arena/aspnet-heavy")
STOCK = os.path.join(ROOTS, "dotnet-stock/dotnet")
ARENA = os.path.join(ROOTS, "dotnet-arena/dotnet")
SERVER = os.path.join(HERE, "server/bin/Release/net12.0/Server.dll")
CLIENT = os.path.join(HERE, "client/bin/Release/net12.0/Client.dll")
URL = "http://127.0.0.1:5077"
LOCK_FILE = "/tmp/arena-build.lock"


def repo_relative(obj):
    """Recorded results name paths relative to the repo root (server log heads, client stack
    traces and the output directory carry absolute paths of the checkout)."""
    if isinstance(obj, str):
        return obj.replace(REPO + os.sep, "")
    if isinstance(obj, dict):
        return {k: repo_relative(v) for k, v in obj.items()}
    if isinstance(obj, (list, tuple)):
        return [repo_relative(v) for v in obj]
    return obj
SERVER_CPUS = "0-7"
CLIENT_CPUS = "8-11"

# Reuse mode is inert under concurrent GC (gc_heap::arena_enter returns false when
# gc_can_use_concurrent), so A-D and F use workstation non-concurrent GC.
WKS = {"DOTNET_gcServer": "0", "DOTNET_gcConcurrent": "0"}
UX = {"DOTNET_GCArenaUnsafeNoBarrier": "1", "DOTNET_GCArenaReuseAtClose": "1"}
UXS = dict(UX, DOTNET_GCArenaSafeReset="1")
CONCS = [1, 8, 64, 256]
CONFIGS = {
    # name: (dotnet, env, endpoints, concs, expected gcConfig values)
    "A": (STOCK, WKS, ["/json-buf", "/sync-buf"], CONCS, {"isServerGC": False, "concurrent": False}),
    "B": (ARENA, WKS, ["/json-buf", "/sync-buf"], CONCS, {"isServerGC": False, "concurrent": False}),
    "C": (ARENA, dict(WKS, **UXS), ["/json-scoped", "/sync-scoped"], CONCS, {"isServerGC": False, "concurrent": False}),
    "D": (ARENA, dict(WKS, **UX), ["/json-scoped", "/sync-scoped"], CONCS, {"isServerGC": False, "concurrent": False}),
    "E": (STOCK, {"DOTNET_gcServer": "1"}, ["/json-buf", "/sync-buf"], CONCS, {"isServerGC": True}),
    "F": (ARENA, WKS, ["/work"], [64, 256], {"isServerGC": False, "concurrent": False}),
}
SAFETY_ENV = dict(WKS, **UXS, DOTNET_GCArenaVerifyClose="2")
SAFETY_ENDPOINTS = ["/json-scoped", "/sync-scoped"]

# Heavy-request matrix (--heavy). "json" and "sync" are the light reference endpoints: their -buf
# form unscoped, their -scoped twin under the arena switches.
HEAVY_ALL = ["/heavy-work", "/heavy-sync", "/heavy-json", "/json-buf", "/sync-buf"]
HEAVY_ONLY = ["/heavy-work", "/heavy-sync", "/heavy-json"]
HEAVY_SCOPED = ["/heavy-sync-scoped", "/heavy-json-scoped", "/json-scoped", "/sync-scoped"]
# GCGen0MaxBudget is the config the brief names (as GCDGen0MaxBudget, which the runtime does not
# read); it only raises the cap on the dynamic gen0 budget. S6g sets the gen0 budget itself.
GEN0_MAX = {"DOTNET_GCgen0MaxBudget": "0x10000000"}
GEN0_SIZE = {"DOTNET_GCgen0size": "0x10000000"}
SVR = {"DOTNET_gcServer": "1", "DOTNET_gcConcurrent": "0"}
HEAVY_SV = ["/heavy-sync", "/heavy-json"]
HEAVY_SV_SCOPED = ["/heavy-sync-scoped", "/heavy-json-scoped"]
HEAVY_CONFIGS = {
    "S1": ("stock", WKS, HEAVY_ALL, CONCS, {"isServerGC": False, "concurrent": False}),
    "S2": ("stock", {"DOTNET_gcServer": "0", "DOTNET_gcConcurrent": "1"}, HEAVY_ALL, CONCS, {"isServerGC": False, "concurrent": True}),
    "S3": ("stock", {"DOTNET_gcServer": "1"}, HEAVY_ALL, CONCS, {"isServerGC": True}),
    "S4": ("arena", WKS, HEAVY_ALL, CONCS, {"isServerGC": False, "concurrent": False}),
    "S5": ("arena", dict(WKS, **UXS), HEAVY_SCOPED, CONCS, {"isServerGC": False, "concurrent": False}),
    "S6": ("arena", dict(WKS, **GEN0_MAX), HEAVY_ONLY, CONCS, {"isServerGC": False, "concurrent": False}),
    "S6g": ("arena", dict(WKS, **GEN0_SIZE), HEAVY_ONLY, CONCS, {"isServerGC": False, "concurrent": False}),
    # Unsafe reuse (U X, no safe reset): known to crash; run once only to record that (--configs S5u --reps 1).
    "S5u": ("arena", dict(WKS, **UX), ["/heavy-sync-scoped", "/heavy-json-scoped"], [64], {"isServerGC": False, "concurrent": False}),
    # Server GC (arena scopes need background GC off; DATAS stays at its default).
    "V1": ("stock", {"DOTNET_gcServer": "1"}, HEAVY_SV, [64, 256], {"isServerGC": True}),
    "V2": ("stock", SVR, HEAVY_SV, [64, 256], {"isServerGC": True, "concurrent": False}),
    "V3": ("arena", SVR, HEAVY_SV, [64, 256], {"isServerGC": True, "concurrent": False}),
    "V4": ("arena", dict(SVR, **UXS), HEAVY_SV_SCOPED, [64, 256], {"isServerGC": True, "concurrent": False}),
}
HEAVY_DEFAULT = "S1,S2,S3,S4,S5,S6,S6g"

# Flow arenas (--flow): the awaiting endpoints and their -flow twins (FlowMiddleware begins a flow
# outermost in the pipeline). FW1-FW4 workstation (stage A), FW5-FW6 server GC with background GC
# off (stage B), both at 64 and 256 in flight.
FLOW = {"DOTNET_GCArenaFlow": "1"}
FLOW_PLAIN = ["/heavy-work", "/work"]
FLOW_EPS = ["/heavy-work-flow", "/work-flow"]
FLOW_CONFIGS = {
    "FW1": ("stock", WKS, FLOW_PLAIN, [64, 256], {"isServerGC": False, "concurrent": False}),
    "FW2": ("stock", {"DOTNET_gcServer": "1"}, FLOW_PLAIN, [64, 256], {"isServerGC": True}),
    "FW3": ("arena", WKS, FLOW_PLAIN, [64, 256], {"isServerGC": False, "concurrent": False}),
    "FW4": ("arena", dict(WKS, **UXS, **FLOW), FLOW_EPS, [64, 256], {"isServerGC": False, "concurrent": False}),
    "FW5": ("arena", dict(SVR, **UXS, **FLOW), FLOW_EPS, [64, 256], {"isServerGC": True, "concurrent": False}),
    "FW6": ("arena", SVR, FLOW_PLAIN, [64, 256], {"isServerGC": True, "concurrent": False}),
    "FW7": ("stock", SVR, FLOW_PLAIN, [64, 256], {"isServerGC": True, "concurrent": False}),
    # Decomposition: flows with 1 MB basic regions (GCRegionSize) instead of 4 MB.
    "FW4r": ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCRegionSize="0x100000"), FLOW_EPS, [64, 256], {"isServerGC": False, "concurrent": False}),
    "FW5r": ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCRegionSize="0x100000"), FLOW_EPS, [64, 256], {"isServerGC": True, "concurrent": False}),
    # Decomposition: free regions stay committed (GCRetainVM), and a smaller arena quantum (8 KB).
    "FW4v": ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCRetainVM="1"), FLOW_EPS, [64, 256], {"isServerGC": False, "concurrent": False}),
    "FW4q": ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCArenaQuantum="0x2000"), FLOW_EPS, [64, 256], {"isServerGC": False, "concurrent": False}),
}
# Review experiments (no build): pacing of retired flow regions. Heavy-work with a larger pending
# budget (bytes; regions raised so the byte budget decides), /work with fewer or more retired
# regions per GC, and the 8 KB quantum under server GC.
for _mb in (32, 64, 96, 128):
    _b = {"DOTNET_GCArenaFlowPendingBudget": hex(_mb << 20), "DOTNET_GCArenaFlowPendingRegions": "0x2000"}
    FLOW_CONFIGS["FW4b%d" % _mb] = ("arena", dict(WKS, **UXS, **FLOW, **_b), ["/heavy-work-flow"], [64, 256], {"isServerGC": False, "concurrent": False})
    FLOW_CONFIGS["FW5b%d" % _mb] = ("arena", dict(SVR, **UXS, **FLOW, **_b), ["/heavy-work-flow"], [64, 256], {"isServerGC": True, "concurrent": False})
for _n in (256, 4096):
    _r = {"DOTNET_GCArenaFlowPendingRegions": hex(_n)}
    FLOW_CONFIGS["FW4n%d" % _n] = ("arena", dict(WKS, **UXS, **FLOW, **_r), ["/work-flow"], [64, 256], {"isServerGC": False, "concurrent": False})
    FLOW_CONFIGS["FW5n%d" % _n] = ("arena", dict(SVR, **UXS, **FLOW, **_r), ["/work-flow"], [64, 256], {"isServerGC": True, "concurrent": False})
# Card census (GCArenaCardCensus, diagnostic; run with --roots on a runtime that has it).
FLOW_CONFIGS["FW4c"] = ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCArenaCardCensus="1"), FLOW_EPS, [64], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FW5c"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCArenaCardCensus="1"), FLOW_EPS, [64], {"isServerGC": True, "concurrent": False})
# Isolation: the -flow endpoints (flow middleware) with flows off; server GC flows with free
# regions kept committed (GCRetainVM).
FLOW_CONFIGS["FW3f"] = ("arena", WKS, FLOW_EPS, [64, 256], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FW6f"] = ("arena", SVR, FLOW_EPS, [64, 256], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FW5v"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCRetainVM="1"), FLOW_EPS, [64, 256], {"isServerGC": True, "concurrent": False})
# Server GC resident memory the GC does not count as committed: DATAS off, and one heap.
FLOW_CONFIGS["FW5d"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCDynamicAdaptationMode="0"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FW5h1"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCDynamicAdaptationMode="0", DOTNET_GCHeapCount="1"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
# Counting instead of sampling (GCArenaFlowTiming): calls and time of the flow entry points.
FLOW_CONFIGS["FW4t"] = ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCArenaFlowTiming="1"), ["/work-flow"], [64], {"isServerGC": False, "concurrent": False})
# Shared regions off (GCArenaFlowShared=0: a region per flow), the comparison rows for sharing.
FLOW_CONFIGS["FW4s0"] = ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCArenaFlowShared="0"), ["/work-flow"], [64, 256], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FW5s0"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCArenaFlowShared="0"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
# Shared regions on (the default), as explicit rows for the same cells.
FLOW_CONFIGS["FW4s1"] = ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCArenaFlowShared="1"), ["/work-flow"], [256], {"isServerGC": False, "concurrent": False})
# Size hints withheld (FLOW_HINT=0, read by the server's flow middleware): every flow starts
# shared, so heavy flows become hybrid (the cost of a misprediction).
FLOW_CONFIGS["FW4h0"] = ("arena", dict(WKS, **UXS, **FLOW, FLOW_HINT="0"), FLOW_EPS, [64, 256], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FW5h0"] = ("arena", dict(SVR, **UXS, **FLOW, FLOW_HINT="0"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FW5q"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCArenaQuantum="0x2000"), FLOW_EPS, [64, 256], {"isServerGC": True, "concurrent": False})
# Memory-parity sweep (hints withheld): shared limit 256 KB or 1 MB (l256, l1m) x pending budget the
# rule's own (r) or fixed 128/64/32 MB, workstation (w) and server GC (s); FX = /heavy-work-flow at
# 64 and 256, FY = /work-flow at 64. FXsd/FYsd: server GC with DATAS off. FW6d: its switches-off row.
for _mode, _base, _srv in (("w", WKS, False), ("s", SVR, True)):
    for _ln, _lim in (("l256", "0x40000"), ("l1m", "0x100000")):
        for _bn, _bud in (("r", None), ("128", 128), ("64", 64), ("32", 32)):
            _env = dict(_base, **UXS, **FLOW, FLOW_HINT="0", DOTNET_GCArenaFlowSharedLimit=_lim)
            if _bud is not None:
                _env.update({"DOTNET_GCArenaFlowPendingBudget": hex(_bud << 20), "DOTNET_GCArenaFlowPendingRegions": "0x2000"})
            _exp = {"isServerGC": _srv, "concurrent": False}
            FLOW_CONFIGS["FX%s%s%s" % (_mode, _ln, _bn)] = ("arena", _env, ["/heavy-work-flow"], [64, 256], _exp)
            FLOW_CONFIGS["FY%s%s%s" % (_mode, _ln, _bn)] = ("arena", _env, ["/work-flow"], [64], _exp)
_dd = {"DOTNET_GCDynamicAdaptationMode": "0"}
FLOW_CONFIGS["FXsd"] = ("arena", dict(SVR, **UXS, **FLOW, **_dd, FLOW_HINT="0", DOTNET_GCArenaFlowSharedLimit="0x100000"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FYsd"] = ("arena", dict(SVR, **UXS, **FLOW, **_dd, FLOW_HINT="0", DOTNET_GCArenaFlowSharedLimit="0x100000"), ["/work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FW6d"] = ("arena", dict(SVR, **_dd), FLOW_PLAIN, [64], {"isServerGC": True, "concurrent": False})
# Limit runs: one request in 100 held 2 s (HEAVY_SLOW_EVERY), shared limit 1 MB, hints withheld,
# with the switches-off rows; order size through --heavy-lines.
_slow = {"HEAVY_SLOW_EVERY": "100", "HEAVY_SLOW_MS": "2000"}
FLOW_CONFIGS["FZw"] = ("arena", dict(WKS, **UXS, **FLOW, FLOW_HINT="0", DOTNET_GCArenaFlowSharedLimit="0x100000", **_slow), ["/heavy-work-flow"], [64], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FZs"] = ("arena", dict(SVR, **UXS, **FLOW, FLOW_HINT="0", DOTNET_GCArenaFlowSharedLimit="0x100000", **_slow), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FZw0"] = ("arena", dict(WKS, **_slow), ["/heavy-work"], [64], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FZs0"] = ("arena", dict(SVR, **_slow), ["/heavy-work"], [64], {"isServerGC": True, "concurrent": False})
# Gen0-budget control (t3/arena-measure, measurement 2): switches off, /heavy-work, the gen0 budget
# raised to <MB> (GCgen0size, and GCgen0MaxBudget so that the cap does not undo it); FGw workstation,
# FGs server GC with background GC off (the FW3 and FW6 rows with a larger budget).
for _mb in (16, 24, 32, 48, 64, 96, 128, 192, 256, 288, 320, 352, 384, 448, 512, 768, 1024):
    _g = {"DOTNET_GCgen0size": hex(_mb << 20), "DOTNET_GCgen0MaxBudget": hex(_mb << 20)}
    FLOW_CONFIGS["FGw%d" % _mb] = ("arena", dict(WKS, **_g), ["/heavy-work"], [64], {"isServerGC": False, "concurrent": False})
    FLOW_CONFIGS["FGs%d" % _mb] = ("arena", dict(SVR, **_g), ["/heavy-work"], [64], {"isServerGC": True, "concurrent": False})
# Pause against memory (t3/arena-measure, 11 December): flows with the pending budget lowered to
# <MB> (GCArenaFlowPendingBudget; GCArenaFlowPendingRegions raised so that the bytes decide), so that
# they collect more often and hold less; FPw workstation, FPs server GC; -s0: private regions only.
for _mb in (1, 2, 4, 6, 8, 12, 16, 20, 24, 32, 36, 40, 44, 48, 56, 64, 96, 128):
    _p = {"DOTNET_GCArenaFlowPendingBudget": hex(_mb << 20), "DOTNET_GCArenaFlowPendingRegions": "0x2000"}
    FLOW_CONFIGS["FPw%d" % _mb] = ("arena", dict(WKS, **UXS, **FLOW, **_p), ["/heavy-work-flow"], [64], {"isServerGC": False, "concurrent": False})
    FLOW_CONFIGS["FPs%d" % _mb] = ("arena", dict(SVR, **UXS, **FLOW, **_p), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
    FLOW_CONFIGS["FPw%ds0" % _mb] = ("arena", dict(WKS, **UXS, **FLOW, **_p, DOTNET_GCArenaFlowShared="0"), ["/heavy-work-flow"], [64], {"isServerGC": False, "concurrent": False})
    FLOW_CONFIGS["FPs%ds0" % _mb] = ("arena", dict(SVR, **UXS, **FLOW, **_p, DOTNET_GCArenaFlowShared="0"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_CONFIGS["FW4s0x"] = ("arena", dict(WKS, **UXS, **FLOW, DOTNET_GCArenaFlowShared="0"), ["/heavy-work-flow"], [64], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FW5s0x"] = ("arena", dict(SVR, **UXS, **FLOW, DOTNET_GCArenaFlowShared="0"), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
# Async plan (t3/arena-async, docs/async-plan.md), run by measure/run-F.sh.
# F: no hint, GCPromotionThreshold <T> MB (a runtime built from t3/arena-async; the knob is ignored by
# other builds), at the default gen0 budget or with gen0 <G> MB; FTw workstation, FTs server GC.
# FFw/FFs: the F build with every switch off (its baseline; the same rows as FW3/FW6 under another name).
FLOW_CONFIGS["FFw"] = ("arena", WKS, ["/heavy-work"], [64], {"isServerGC": False, "concurrent": False})
FLOW_CONFIGS["FFs"] = ("arena", SVR, ["/heavy-work"], [64], {"isServerGC": True, "concurrent": False})
for _t in (8, 16, 32, 64, 128):
    _f = {"DOTNET_GCPromotionThreshold": hex(_t << 20)}
    for _g in (0, 32, 64, 128, 192, 256, 320, 384):
        _gs = {"DOTNET_GCgen0size": hex(_g << 20), "DOTNET_GCgen0MaxBudget": hex(_g << 20)} if _g else {}
        _sfx = ("g%d" % _g) if _g else ""
        FLOW_CONFIGS["FTw%d%s" % (_t, _sfx)] = ("arena", dict(WKS, **_f, **_gs), ["/heavy-work"], [64], {"isServerGC": False, "concurrent": False})
        FLOW_CONFIGS["FTs%d%s" % (_t, _sfx)] = ("arena", dict(SVR, **_f, **_gs), ["/heavy-work"], [64], {"isServerGC": True, "concurrent": False})
# D proxy (c819140e8e5): flows with every parked open flow folded at each GC (GCArenaFlowParkedCap=1;
# 0 means no cap), pending budget <P> MB (none: the default), so that in-flight requests are promoted
# as D would promote them while finished flows are still decided by marking.
for _p in (0, 8, 16, 24, 32, 40, 48, 64):
    _d = {"DOTNET_GCArenaFlowParkedCap": "1"}
    if _p:
        _d.update({"DOTNET_GCArenaFlowPendingBudget": hex(_p << 20), "DOTNET_GCArenaFlowPendingRegions": "0x2000"})
    _sfx = str(_p) if _p else ""
    FLOW_CONFIGS["FDw%s" % _sfx] = ("arena", dict(WKS, **UXS, **FLOW, **_d), ["/heavy-work-flow"], [64], {"isServerGC": False, "concurrent": False})
    FLOW_CONFIGS["FDs%s" % _sfx] = ("arena", dict(SVR, **UXS, **FLOW, **_d), ["/heavy-work-flow"], [64], {"isServerGC": True, "concurrent": False})
FLOW_DEFAULT = "FW1,FW2,FW3,FW4"
HEAVY_SAFETY_ENDPOINTS = ["/heavy-sync-scoped", "/heavy-json-scoped", "/json-scoped", "/sync-scoped"]


class Lock:
    def __enter__(self):
        self.f = None
        if os.environ.get("ARENA_LOCK_HELD"):
            return self
        self.f = open(LOCK_FILE, "a")
        t = time.time()
        fcntl.flock(self.f, fcntl.LOCK_EX)
        waited = time.time() - t
        if waited > 1:
            sys.stderr.write(f"[{time.strftime('%H:%M:%S')}] lock acquired after {waited:.0f} s\n")
        return self

    def __exit__(self, *a):
        if self.f:
            fcntl.flock(self.f, fcntl.LOCK_UN)
            self.f.close()


def clean_env(extra):
    env = {k: v for k, v in os.environ.items() if not (k.startswith("DOTNET_") or k.startswith("COMPlus_"))}
    env.pop("DOTNET_ROOT", None)
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env.update(extra)
    return env


def tail(path, n=20):
    try:
        with open(path, errors="replace") as f:
            return "".join(f.readlines()[-n:])
    except OSError as e:
        return f"<{e}>"


def start_server(dotnet, extra_env, log_path):
    env = clean_env(extra_env)
    env["ASPNETCORE_URLS"] = URL
    log = open(log_path, "w")
    p = subprocess.Popen(["taskset", "-c", SERVER_CPUS, dotnet, SERVER], env=env, stdout=log, stderr=subprocess.STDOUT, cwd=HERE)
    deadline = time.time() + 60
    while time.time() < deadline:
        if p.poll() is not None:
            raise RuntimeError(f"server exited early (code {p.returncode})")
        try:
            with urllib.request.urlopen(URL + "/ctl/ping", timeout=1) as r:
                if r.status == 200:
                    return p
        except Exception:
            time.sleep(0.2)
    p.kill()
    raise RuntimeError("server did not become ready")


def stop_server(p):
    if p.poll() is not None:
        return p.returncode
    p.send_signal(signal.SIGTERM)
    try:
        p.wait(timeout=20)
    except subprocess.TimeoutExpired:
        p.kill(); p.wait()
    return p.returncode


def run_one(out_dir, name, dotnet, env, path, conc, warmup, duration, expect):
    """Returns (result dict or None, failure dict or None)."""
    out = os.path.join(out_dir, "runs", name + ".json")
    slog = os.path.join(out_dir, "logs", name + ".server.log")
    clog = os.path.join(out_dir, "logs", name + ".client.log")
    with Lock():
        try:
            p = start_server(dotnet, env, slog)
        except RuntimeError as e:
            return None, {"name": name, "error": str(e), "serverTail": tail(slog)}
        try:
            with open(clog, "w") as cl:
                r = subprocess.run(["taskset", "-c", CLIENT_CPUS, STOCK, CLIENT, "--url", URL, "--path", path, "--conc", str(conc),
                                    "--warmup", str(warmup), "--duration", str(duration), "--out", out],
                                   stdout=cl, stderr=subprocess.STDOUT, env=clean_env({}), timeout=warmup + duration + 180)
            rc = r.returncode
        except subprocess.TimeoutExpired:
            rc = "timeout"
        finally:
            src = stop_server(p)
    sys.stderr.write(f"[{time.strftime('%H:%M:%S')}] {name}: client exit {rc}, server exit {src} {tail(clog, 1).strip()}\n")
    if rc != 0 or not os.path.exists(out):
        return None, {"name": name, "error": f"client exit {rc}, server exit {src}", "serverTail": tail(slog), "clientTail": tail(clog)}
    res = json.load(open(out))
    cfg = res["server"]["gcConfig"]
    for k, v in expect.items():
        if cfg.get(k) != v:
            return None, {"name": name, "error": f"gc config mismatch {k}={cfg.get(k)} expected {v}", "serverTail": tail(slog)}
    res["serverLogHead"] = open(slog, errors="replace").read(2000)
    return res, None


def get(d, key):
    for part in key.split("."):
        if d is None:
            return None
        d = d[int(part)] if isinstance(d, list) else d.get(part)
    return d


def agg(runs, key):
    vals = [get(r, key) for r in runs]
    vals = [v for v in vals if v is not None]
    if not vals:
        return None
    return {"median": statistics.median(vals), "min": min(vals), "max": max(vals)}


def fmt(a, scale=1.0, digits=1):
    if a is None:
        return "n/a"
    f = lambda x: f"{x * scale:,.{digits}f}"
    return f"{f(a['median'])} ({f(a['min'])}–{f(a['max'])})"


METRICS = [
    "client.rps", "client.latP50Us", "client.latP99Us", "client.latP999Us", "client.latMaxUs",
    "server.rps", "server.gen0DuringShare", "server.pauseShareWall", "server.gen0Count", "server.gen1Count", "server.gen2Count",
    "server.peakRssBytes", "server.bytesPerRequest", "server.threadSwitchShare", "server.cpuMs",
    "server.arena.scopesOpened", "server.arena.scopesReset", "server.arena.scopesFolded", "server.arena.resetShare",
    "server.arena.inertEnters", "server.arena.bytesPerScope", "server.arena.checkNanosPerClose",
    "server.arena.foldReasons.escapedAtClose_42", "server.arena.foldReasons.escapedFoldedAtGc_46",
    "server.arena.foldReasons.closeCheckFolds_47", "server.arena.foldReasons.closeCheckRootFolds_50",
    "server.arena.foldReasons.closeCheckSkipped_51", "server.arena.foldReasons.regionsFoldedAtGc_8",
    "server.arena.escapesByPath.store_43", "server.arena.escapesByPath.handle_44", "server.arena.escapesByPath.syncblock_45",
    "server.arena.checkMisses_52", "server.arena.safeMisses_53",
    "server.peakCommittedBytes", "server.allocatedBytes", "server.requests", "server.pauseTotalMs", "server.wallMs",
    "server.promotedShareOfAlloc", "server.m2DeadShare", "server.promotedAndDeadShareOfAlloc", "server.m2Intervals",
    "server.gcMissed", "server.gcRecorded", "server.pausePerGcP50Ms", "server.pausePerGcP99Ms", "server.pausePerGcMaxMs",
    "server.promotedPerEphemeralMean", "server.inFlightAtGcMean", "server.arena.bytesAllocated", "server.arena.scopesClosed",
    "server.arena.counters.54", "server.gcConfig.heapCount",
    "server.arena.flow.begun_71", "server.arena.flow.closed_72", "server.arena.flow.reclaimedWhole_73",
    "server.arena.flow.foldedSurvivors_74", "server.arena.flow.foldedParkedGcs_75", "server.arena.flow.foldedParkedCap_76",
    "server.arena.flow.foldedFullGc_77", "server.arena.flow.foldedSizeCap_78", "server.arena.flow.reclaimedWholeShare",
    "server.arena.flow.attaches_79", "server.arena.flow.fanoutAttaches_80", "server.arena.flow.fastCloses_88",
    "server.arena.flow.walkedBytesPerGc", "server.arena.flow.walkMicrosPerGc", "server.arena.flow.pendingBytesPerGc",
    "server.arena.flow.regionsWithCardShare", "server.arena.flow.gcsByPendingBudget_89", "server.arena.flow.oracleChecks_97",
    "server.cpuPerRequestUs", "server.arena.flow.walkMicros_93", "server.arena.flow.gcsWalked_94",
    "server.arena.flow.cardedObjectBytesPerCardedRegion", "server.arena.flow.walkedBytesPerRegion",
    "server.arena.flow.regionsWithCard_85", "server.arena.flow.regionsNoCard_84", "server.arena.flow.walkedBytes_82",
    "server.arena.flow.attaches_79", "server.pausePerGcP50Ms",
]


def write_md(out, cells, failures, a):
    I = lambda x: fmt(x, 1, 0)
    P = lambda x: fmt(x, 100, 2)
    MS = lambda x: fmt(x, 1 / 1000, 2)
    MB = lambda x: fmt(x, 1 / (1024 * 1024), 0)
    L = [f"# Arena ASP.NET matrix\n",
         f"Each cell: {a.warmup:g} s warm-up, {a.duration:g} s measured, {a.reps} reps; median (min–max). "
         f"Server on cores {SERVER_CPUS}, client on {CLIENT_CPUS} (dotnet-stock). Latency is client-side.\n",
         "A: stock, wks non-concurrent, -buf. B: arena build, switches off, -buf. C: arena, U X S (safe reset), -scoped. "
         "D: arena, U X (unsafe reuse), -scoped. E: stock, server GC (DATAS default), -buf. F: arena, switches off, /work.\n"]
    pairs = [("json", ["/json-buf", "/json-scoped"]), ("sync", ["/sync-buf", "/sync-scoped"]), ("work", ["/work"])]
    cols = [("req/s", "client.rps", I), ("p50 ms", "client.latP50Us", MS), ("p99 ms", "client.latP99Us", MS),
            ("p99.9 ms", "client.latP999Us", MS), ("max ms", "client.latMaxUs", MS),
            ("% reqs hit by gen0", "server.gen0DuringShare", P), ("pause share %", "server.pauseShareWall", P),
            ("gen0 GCs", "server.gen0Count", I), ("gen1", "server.gen1Count", I), ("gen2", "server.gen2Count", I),
            ("peak RSS MB", "server.peakRssBytes", MB), ("% scopes reset", "server.arena.resetShare", P)]
    for title, eps in pairs:
        rows = [c for c in cells if c["endpoint"] in eps]
        if not rows:
            continue
        L.append(f"\n## {title}\n")
        L.append("| cfg | endpoint | conc | n | " + " | ".join(c[0] for c in cols) + " |")
        L.append("|---|---|---:|---:|" + "---:|" * len(cols))
        for c in rows:
            L.append(f"| {c['cfg']} | {c['endpoint']} | {c['conc']} | {c['n']} | " + " | ".join(col[2](c["metrics"][col[1]]) for col in cols) + " |")
    # arena detail
    L.append("\n## Arena scopes (C and D)\n")
    acols = [("opened", "server.arena.scopesOpened", I), ("reset", "server.arena.scopesReset", I), ("folded", "server.arena.scopesFolded", I),
             ("escaped at close (42)", "server.arena.foldReasons.escapedAtClose_42", I),
             ("escaped, folded at GC (46)", "server.arena.foldReasons.escapedFoldedAtGc_46", I),
             ("close-check folds (47)", "server.arena.foldReasons.closeCheckFolds_47", I),
             ("root folds (50)", "server.arena.foldReasons.closeCheckRootFolds_50", I),
             ("check skipped (51)", "server.arena.foldReasons.closeCheckSkipped_51", I),
             ("escapes store/handle/sync (43/44/45)", None, None),
             ("check ns/close", "server.arena.checkNanosPerClose", I), ("bytes/scope", "server.arena.bytesPerScope", I)]
    L.append("| cfg | endpoint | conc | " + " | ".join(c[0] for c in acols) + " |")
    L.append("|---|---|---:|" + "---:|" * len(acols))
    for c in cells:
        if c["cfg"] not in ("C", "D"):
            continue
        vals = []
        for col in acols:
            if col[1] is None:
                m = c["metrics"]
                vals.append("/".join(I(m[k]).split(" ")[0] for k in ("server.arena.escapesByPath.store_43", "server.arena.escapesByPath.handle_44", "server.arena.escapesByPath.syncblock_45")))
            else:
                vals.append(col[2](c["metrics"][col[1]]))
        L.append(f"| {c['cfg']} | {c['endpoint']} | {c['conc']} | " + " | ".join(vals) + " |")
    # B vs A
    L.append("\n## B vs A (switch-off check): % difference of medians, B relative to A\n")
    L.append("| endpoint | conc | req/s A | req/s B | Δ req/s | p99 A ms | p99 B ms | Δ p99 |")
    L.append("|---|---:|---:|---:|---:|---:|---:|---:|")
    for c in cells:
        if c["cfg"] != "A":
            continue
        b = next((x for x in cells if x["cfg"] == "B" and x["endpoint"] == c["endpoint"] and x["conc"] == c["conc"]), None)
        ra, rb = c["metrics"]["client.rps"], b and b["metrics"]["client.rps"]
        pa, pb = c["metrics"]["client.latP99Us"], b and b["metrics"]["client.latP99Us"]
        if not (ra and rb and pa and pb):
            L.append(f"| {c['endpoint']} | {c['conc']} | n/a | n/a | n/a | n/a | n/a | n/a |")
            continue
        L.append(f"| {c['endpoint']} | {c['conc']} | {ra['median']:,.0f} | {rb['median']:,.0f} | {100 * (rb['median'] / ra['median'] - 1):+.1f}% | "
                 f"{pa['median'] / 1000:.2f} | {pb['median'] / 1000:.2f} | {100 * (pb['median'] / pa['median'] - 1):+.1f}% |")
    if failures:
        L.append("\n## Failures\n")
        for f in failures:
            L.append(f"### {f['name']}\n\n{f['error']}\n\nserver log, last 20 lines:\n\n```\n{f.get('serverTail', '')}```\n")
            if f.get("clientTail"):
                L.append(f"client log, last 20 lines:\n\n```\n{f['clientTail']}```\n")
    open(os.path.join(out, "results.md"), "w").write("\n".join(L) + "\n")


HEAVY_FAMILIES = [("heavy-work", ["/heavy-work"]), ("heavy-sync", ["/heavy-sync", "/heavy-sync-scoped"]),
                  ("heavy-json", ["/heavy-json", "/heavy-json-scoped"]), ("json (light reference)", ["/json-buf", "/json-scoped"]),
                  ("sync (light reference)", ["/sync-buf", "/sync-scoped"])]


def write_heavy_md(out, cells, failures, a):
    I = lambda x: fmt(x, 1, 0)
    P = lambda x: fmt(x, 100, 2)
    P1 = lambda x: fmt(x, 100, 1)
    MS = lambda x: fmt(x, 1 / 1000, 2)
    MB = lambda x: fmt(x, 1 / (1024 * 1024), 0)
    KB = lambda x: fmt(x, 1 / 1024, 1)
    L = ["# Arena ASP.NET heavy-request matrix\n",
         f"Each cell: {a.warmup:g} s warm-up, {a.duration:g} s measured, {a.reps} reps; median (min–max). "
         f"Server on cores {SERVER_CPUS}, client on {CLIENT_CPUS} (dotnet-stock). Latency is client-side.\n",
         "S1: stock, wks non-concurrent. S2: stock, wks concurrent. S3: stock, server GC (DATAS default). "
         "S4: arena build, switches off. S5: arena, U X S (safe reset), -scoped twins. "
         "S6: arena, switches off, GCgen0MaxBudget=256 MB. S6g: arena, switches off, GCgen0size=256 MB. "
         "S4, S6 and S6g run wks non-concurrent.\n",
         "promoted % = gen0 survivors as a share of bytes allocated; dead % = share of the bytes that entered gen1 "
         "that were dead at the next gen1 GC (M2); prom+dead % = their product, the share of allocation promoted and then dead.\n"]
    cols = [("req/s", "client.rps", I), ("p50 ms", "client.latP50Us", MS), ("p99 ms", "client.latP99Us", MS),
            ("p99.9 ms", "client.latP999Us", MS), ("max ms", "client.latMaxUs", MS),
            ("% reqs hit by gen0", "server.gen0DuringShare", P1), ("pause share %", "server.pauseShareWall", P),
            ("gen0 GCs", "server.gen0Count", I), ("gen1", "server.gen1Count", I), ("gen2", "server.gen2Count", I),
            ("peak RSS MB", "server.peakRssBytes", MB), ("peak committed MB", "server.peakCommittedBytes", MB),
            ("KB/req", "server.bytesPerRequest", KB), ("KB/scope", "server.arena.bytesPerScope", KB),
            ("promoted %", "server.promotedShareOfAlloc", P1), ("dead % (M2)", "server.m2DeadShare", P1),
            ("prom+dead %", "server.promotedAndDeadShareOfAlloc", P1), ("% scopes reset", "server.arena.resetShare", P)]
    for title, eps in HEAVY_FAMILIES:
        rows = [c for c in cells if c["endpoint"] in eps]
        if not rows:
            continue
        L.append(f"\n## {title}\n")
        L.append("| cfg | endpoint | conc | n | " + " | ".join(c[0] for c in cols) + " |")
        L.append("|---|---|---:|---:|" + "---:|" * len(cols))
        for c in sorted(rows, key=lambda c: (c["conc"], list(CONFIGS).index(c["cfg"]))):
            L.append(f"| {c['cfg']} | {c['endpoint']} | {c['conc']} | {c['n']} | " + " | ".join(col[2](c["metrics"][col[1]]) for col in cols) + " |")
    L.append("\n## Arena scopes (S5, V4)\n")
    acols = [("opened", "server.arena.scopesOpened", I), ("reset", "server.arena.scopesReset", I), ("folded", "server.arena.scopesFolded", I),
             ("escaped at close (42)", "server.arena.foldReasons.escapedAtClose_42", I),
             ("escaped, folded at GC (46)", "server.arena.foldReasons.escapedFoldedAtGc_46", I),
             ("close-check folds (47)", "server.arena.foldReasons.closeCheckFolds_47", I),
             ("root folds (50)", "server.arena.foldReasons.closeCheckRootFolds_50", I),
             ("check skipped (51)", "server.arena.foldReasons.closeCheckSkipped_51", I),
             ("c52/c53", None, None),
             ("check ns/close (54/closes)", "server.arena.checkNanosPerClose", I), ("KB/scope", "server.arena.bytesPerScope", KB)]
    L.append("| cfg | endpoint | conc | " + " | ".join(c[0] for c in acols) + " |")
    L.append("|---|---|---:|" + "---:|" * len(acols))
    for c in cells:
        if c["cfg"] not in ("S5", "V4"):
            continue
        m = c["metrics"]
        vals = ["/".join(I(m[k]).split(" ")[0] for k in ("server.arena.checkMisses_52", "server.arena.safeMisses_53")) if col[1] is None
                else col[2](m[col[1]]) for col in acols]
        L.append(f"| {c['cfg']} | {c['endpoint']} | {c['conc']} | " + " | ".join(vals) + " |")
    if failures:
        L.append("\n## Failures\n")
        for f in failures:
            L.append(f"### {f['name']}\n\n{f['error']}\n\nserver log, last 20 lines:\n\n```\n{f.get('serverTail', '')}```\n")
            if f.get("clientTail"):
                L.append(f"client log, last 20 lines:\n\n```\n{f['clientTail']}```\n")
    open(os.path.join(out, "results.md"), "w").write("\n".join(L) + "\n")


def write_flow_md(out, cells, failures, a):
    I = lambda x: fmt(x, 1, 0)
    P = lambda x: fmt(x, 100, 2)
    P1 = lambda x: fmt(x, 100, 1)
    MS = lambda x: fmt(x, 1 / 1000, 2)
    MB = lambda x: fmt(x, 1 / (1024 * 1024), 0)
    KB = lambda x: fmt(x, 1 / 1024, 1)
    U = lambda x: fmt(x, 1, 1)
    L = ["# Flow arena matrix\n",
         f"Each cell: {a.warmup:g} s warm-up, {a.duration:g} s measured, {a.reps} reps; median (min–max). "
         f"Server on cores {SERVER_CPUS}, client on {CLIENT_CPUS} (dotnet-stock). Latency is client-side.\n",
         "FW1: stock, wks non-concurrent. FW2: stock, server GC (defaults). FW3: this runtime, wks, switches off. "
         "FW4: this runtime, wks, U X S + GCArenaFlow, -flow endpoints. FW5: this runtime, server GC (background off), "
         "U X S + GCArenaFlow, -flow endpoints. FW6: this runtime, server GC (background off), switches off. "
         "FW7: stock, server GC, background off.\n"]
    cols = [("req/s", "client.rps", I), ("p50 ms", "client.latP50Us", MS), ("p99 ms", "client.latP99Us", MS),
            ("pause share %", "server.pauseShareWall", P),
            ("gen0 GCs", "server.gen0Count", I), ("gen1", "server.gen1Count", I), ("gen2", "server.gen2Count", I),
            ("peak RSS MB", "server.peakRssBytes", MB), ("CPU µs/req", "server.cpuPerRequestUs", U),
            ("KB/req", "server.bytesPerRequest", KB), ("% flows reclaimed whole", "server.arena.flow.reclaimedWholeShare", P1),
            ("walked KB/GC", "server.arena.flow.walkedBytesPerGc", KB), ("walk µs/GC", "server.arena.flow.walkMicrosPerGc", U),
            ("pending KB/GC", "server.arena.flow.pendingBytesPerGc", KB), ("% walked regions with a card", "server.arena.flow.regionsWithCardShare", P1),
            ("walk thread-ms total", "server.arena.flow.walkMicros_93", lambda x: fmt(x, 1 / 1000, 0)), ("pause ms total", "server.pauseTotalMs", I),
            ("walked KB/region", "server.arena.flow.walkedBytesPerRegion", KB), ("carded-object KB/carded region", "server.arena.flow.cardedObjectBytesPerCardedRegion", KB),
            ("attaches", "server.arena.flow.attaches_79", I), ("requests", "server.requests", I)]
    for title, eps in [("heavy-work", ["/heavy-work", "/heavy-work-flow"]), ("work", ["/work", "/work-flow"])]:
        rows = [c for c in cells if c["endpoint"] in eps]
        if not rows:
            continue
        L.append(f"\n## {title}\n")
        L.append("| cfg | endpoint | conc | n | " + " | ".join(c[0] for c in cols) + " |")
        L.append("|---|---|---:|---:|" + "---:|" * len(cols))
        for c in sorted(rows, key=lambda c: (c["conc"], c["cfg"])):
            L.append(f"| {c['cfg']} | {c['endpoint']} | {c['conc']} | {c['n']} | " + " | ".join(col[2](c["metrics"][col[1]]) for col in cols) + " |")
    if failures:
        L.append("\n## Failures\n")
        for f in failures:
            L.append(f"### {f['name']}\n\n{f['error']}\n\nserver log, last 20 lines:\n\n```\n{f.get('serverTail', '')}```\n")
    open(os.path.join(out, "results.md"), "w").write("\n".join(L) + "\n")


def guard_roots(dotnets):
    """A root must be a real directory outside the shared SDK: a root that is a link
    into the SDK makes every runtime overlay replace the runtime every other build on
    the machine uses. Refuses to run on such a root, or while the SDK's runtime is a
    locally built one (42.42.42: the SDK was overwritten)."""
    sdk = os.path.realpath(os.path.join(REPO, ".dotnet"))
    for exe in dotnets:
        root = os.path.dirname(exe)
        for p in (root, os.path.join(root, "shared")):
            if os.path.islink(p):
                sys.exit("root guard: %s is a symbolic link" % p)
        real = os.path.realpath(root)
        if real == sdk or real.startswith(sdk + os.sep):
            sys.exit("root guard: %s resolves inside the SDK (%s)" % (root, real))
    import glob
    for lib in glob.glob(os.path.join(sdk, "shared/Microsoft.NETCore.App/*/libcoreclr.so")):
        with open(lib, "rb") as f:
            if b"42.42.42" in f.read():
                sys.exit("SDK GUARD: %s carries a locally built runtime (42.42.42): the shared SDK was overwritten" % lib)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=os.path.join(ROOTS, "matrix"))
    ap.add_argument("--warmup", type=float, default=10)
    ap.add_argument("--duration", type=float, default=20)
    ap.add_argument("--reps", type=int, default=3)
    ap.add_argument("--configs", default="A,B,C,D,E,F")
    ap.add_argument("--concs", default=None)
    ap.add_argument("--safety", action="store_true")
    ap.add_argument("--server", action="store_true", help="with --safety: server GC (gcServer=1, gcConcurrent=0)")
    ap.add_argument("--smoke", action="store_true")
    ap.add_argument("--heavy", action="store_true")
    ap.add_argument("--roots", default=None)
    ap.add_argument("--endpoints", default=None, help="only these endpoints (comma-separated)")
    ap.add_argument("--heavy-lines", type=int, default=None, help="HEAVY_LINES for the server (order size)")
    ap.add_argument("--flow", action="store_true", help="the flow arena matrix FW1-FW7 (heavy roots)")
    ap.add_argument("--poison", action="store_true", help="with --flow --safety: poison mode instead of the oracle")
    a = ap.parse_args()
    if a.flow:
        a.heavy = True
    if a.heavy:
        global STOCK, ARENA, SAFETY_ENDPOINTS
        roots = a.roots or HEAVY_ROOTS
        STOCK = os.path.join(roots, "dotnet-stock/dotnet")
        ARENA = os.path.join(roots, "dotnet-arena/dotnet")
        CONFIGS.clear()
        only = a.endpoints.split(",") if a.endpoints else None
        for k, (root, env, eps, concs, expect) in (FLOW_CONFIGS if a.flow else HEAVY_CONFIGS).items():
            if a.heavy_lines:
                env = dict(env, HEAVY_LINES=str(a.heavy_lines))
            CONFIGS[k] = (STOCK if root == "stock" else ARENA, env, [e for e in eps if only is None or e in only], concs, expect)
        SAFETY_ENDPOINTS = HEAVY_SAFETY_ENDPOINTS
        if a.configs == "A,B,C,D,E,F":
            a.configs = FLOW_DEFAULT if a.flow else HEAVY_DEFAULT
        if a.out == os.path.join(ROOTS, "matrix"):
            a.out = os.path.join(roots, "matrix")
    guard_roots((STOCK, ARENA))
    os.makedirs(os.path.join(a.out, "runs"), exist_ok=True)
    os.makedirs(os.path.join(a.out, "logs"), exist_ok=True)
    for f in (STOCK, ARENA, SERVER, CLIENT):
        if not os.path.exists(f):
            sys.exit(f"missing {f}")

    if a.safety and a.flow:
        # Flow arenas at 64 in flight: the oracle counting (GCArenaVerifyClose=2), or poison mode.
        out = []
        ok = True
        base_env = dict(SVR if a.server else WKS, **UXS, **FLOW)
        env = dict(base_env, DOTNET_GCArenaPoisonReset="2") if a.poison else dict(base_env, DOTNET_GCArenaVerifyClose="2")
        expect = {"isServerGC": a.server, "concurrent": False}
        for ep in FLOW_EPS:
            name = ("poison" if a.poison else "safety") + ("_svr" if a.server else "") + ep.replace("/", "_")
            res, fail = run_one(a.out, name, ARENA, env, ep, 64, a.warmup, a.duration, expect)
            slog = os.path.join(a.out, "logs", name + ".server.log")
            uar = open(slog, errors="replace").read().count("ARENA USE AFTER RESET") if os.path.exists(slog) else -1
            miss = open(slog, errors="replace").read().count("ARENA SAFE RESET MISS") if os.path.exists(slog) else -1
            if fail:
                out.append({"endpoint": ep, "failure": fail, "useAfterReset": uar, "missLines": miss}); ok = False
                print(json.dumps(fail, indent=1))
                continue
            ar = res["server"]["arena"]
            fl = ar["flow"]
            line = {"endpoint": ep, "requests": res["client"]["requests"], "non200": res["client"]["non200"],
                    "c52": ar["checkMisses_52"], "c53": ar["safeMisses_53"], "useAfterReset": uar, "missLines": miss,
                    "flowsBegun": fl["begun_71"], "flowsClosed": fl["closed_72"], "reclaimedWhole": fl["reclaimedWhole_73"],
                    "foldedSurvivors": fl["foldedSurvivors_74"], "fastCloses": fl["fastCloses_88"],
                    "oracleChecks": fl["oracleChecks_97"], "regionsReleased": fl["regionsReleased_90"]}
            ok = ok and line["c52"] == 0 and line["c53"] == 0 and uar == 0 and miss == 0 and line["non200"] == 0
            out.append(line)
            print(json.dumps(line))
        json.dump(repo_relative(out), open(os.path.join(a.out, "flow-safety.json"), "w"), indent=1)
        return 0 if ok else 1

    if a.safety:
        out = []
        ok = True
        safety_env = dict(SAFETY_ENV, **SVR) if a.server else SAFETY_ENV
        safety_expect = {"isServerGC": a.server, "concurrent": False}
        for ep in SAFETY_ENDPOINTS:
            name = "safety" + ep.replace("/", "_")
            res, fail = run_one(a.out, name, ARENA, safety_env, ep, 64, a.warmup, a.duration, safety_expect)
            if fail:
                out.append({"endpoint": ep, "failure": fail}); ok = False
                print(json.dumps(fail, indent=1))
                continue
            ar = res["server"]["arena"]
            line = {"endpoint": ep, "requests": res["client"]["requests"], "c52": ar["checkMisses_52"], "c53": ar["safeMisses_53"],
                    "opened": ar["scopesOpened"], "reset": ar["scopesReset"], "folded": ar["scopesFolded"],
                    "foldReasons": ar["foldReasons"], "escapesByPath": ar["escapesByPath"], "violatingCloses37": ar["counters"][37]}
            ok = ok and line["c52"] == 0 and line["c53"] == 0
            out.append(line)
            print(json.dumps(line))
        json.dump(repo_relative(out), open(os.path.join(a.out, "safety.json"), "w"), indent=1)
        return 0 if ok else 1

    if a.smoke:
        fails = 0
        for cfg in a.configs.split(","):
            dotnet, env, eps, _, expect = CONFIGS[cfg]
            for ep in eps:
                res, fail = run_one(a.out, f"smoke_{cfg}{ep.replace('/', '_')}", dotnet, env, ep, 8, 0, 3, expect)
                if fail:
                    fails += 1
                    print(json.dumps(fail, indent=1))
                    continue
                ar = res["server"]["arena"]
                print(f"{cfg} {ep}: rps={res['client']['rps']:.0f} non200={res['client']['non200']} bytes/req={res['server']['bytesPerRequest']:.0f} "
                      f"arena present={ar['present']} "
                      f"opened={ar['scopesOpened']} reset={ar['scopesReset']} folded={ar['scopesFolded']} inert={ar['inertEnters']} "
                      f"log={res['serverLogHead'].splitlines()[0] if res['serverLogHead'] else ''}")
        return 1 if fails else 0

    started = time.time()
    raw, failures = [], []
    cfgs = a.configs.split(",")
    concs_override = [int(x) for x in a.concs.split(",")] if a.concs else None
    # repetitions outermost so drift spreads across cells
    for rep in range(a.reps):
        for cfg in cfgs:
            dotnet, env, eps, concs, expect = CONFIGS[cfg]
            for ep in eps:
                for conc in (concs_override or concs):
                    name = f"{cfg}{ep.replace('/', '_')}_c{conc}_r{rep}"
                    res, fail = run_one(a.out, name, dotnet, env, ep, conc, a.warmup, a.duration, expect)
                    if fail:
                        failures.append(fail)
                        raw.append({"cfg": cfg, "endpoint": ep, "conc": conc, "rep": rep, "failure": fail})
                    else:
                        raw.append({"cfg": cfg, "endpoint": ep, "conc": conc, "rep": rep, "result": res})
                    json.dump(repo_relative({"raw": raw, "failures": failures}), open(os.path.join(a.out, "partial.json"), "w"))
    cells = []
    for cfg in cfgs:
        dotnet, env, eps, concs, expect = CONFIGS[cfg]
        for ep in eps:
            for conc in (concs_override or concs):
                runs = [r["result"] for r in raw if r["cfg"] == cfg and r["endpoint"] == ep and r["conc"] == conc and "result" in r]
                nfail = sum(1 for r in raw if r["cfg"] == cfg and r["endpoint"] == ep and r["conc"] == conc and "failure" in r)
                cells.append({"cfg": cfg, "endpoint": ep, "conc": conc, "n": len(runs), "failed": nfail,
                              "metrics": {m: agg(runs, m) for m in METRICS}})
    results = {"started": time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(started)), "elapsedS": time.time() - started,
               "params": vars(a), "cells": cells, "failures": failures, "raw": raw}
    json.dump(repo_relative(results), open(os.path.join(a.out, "results.json"), "w"), indent=1)
    (write_flow_md if a.flow else (write_heavy_md if a.heavy else write_md))(a.out, cells, failures, a)
    print(os.path.join(a.out, "results.md"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
