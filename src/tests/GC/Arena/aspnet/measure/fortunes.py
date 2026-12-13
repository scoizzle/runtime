#!/usr/bin/env python3
"""The fortunes investigation (t3/arena-fortunes): why a ~11 KB/request shape loses
1.5-2% (workstation GC) and 3.4-4.1% (server GC) with arena scopes, while larger
shapes win.

It runs the bench2 `fortunes` endpoint on the 57612b33a23 runtime against the same
runtime with scopes off, stock, and stock at the memory-matched gen0 budget, records
the arena's 576-era counters (regions kept, GCs for a region, sparse folds and the
compactions they force), the server's own CPU per request, perf stat user counters,
and perf record -g profiles.

Usage (every machine step takes LOCK exclusively, one run per lock):
  fortunes.py run  --flavours svr-bgc --configs stock-gen0,on --reps 3
  fortunes.py run  --flavours svr-bgc --configs on --profile        # perf record -g
  fortunes.py counters                                             # table of saved runs
  fortunes.py profile <prof.data>                                  # bucket a profile
  fortunes.py stack --flavour svr-bgc --conc 64                    # gdb stack-span sample
Setup: the roots are the bench2 ones under artifacts/arena/{final,m4}; the harness is
artifacts/arena/final/harness and must be rebuilt after server/Program.cs changes
(the arena counters 72-87 below are read by that change). For --profile, the runtime
root needs a libcoreclr.so.dbg with the same GNU build ID as its libcoreclr.so (find it
under another worktree's artifacts/, check with readelf -n, and copy it beside the .so).
Env: LOCK = the machine lock script (required except counters/profile).
"""
import glob, json, os, re, statistics, subprocess, sys, time

W = os.path.abspath(os.path.join(os.path.dirname(__file__), "../../../../../../"))
F = os.path.join(W, "artifacts/arena/final")
FORT = os.path.join(W, "artifacts/arena/fortunes")
RUNS = os.path.join(FORT, "runs")
PROF = os.path.join(FORT, "prof")
H = os.path.join(F, "harness")
LOCK = os.environ.get("LOCK", "")
DRY = os.environ.get("DRY") == "1"

STOCK_COMMIT = "6d574553e558082e62acb45eec182efb57f44762"
FINAL_COMMIT = "57612b33a2311b28ee061c6d1ae54bf33791fff1"
DOTNET = os.path.join(W, ".dotnet/dotnet")
BASE_ENV = f"env -i HOME={os.environ.get('HOME', '/tmp')} PATH=/usr/bin:/bin DOTNET_DbgEnableMiniDump=0"
FLAVOURS = {"wks-bgc": "DOTNET_gcServer=0 DOTNET_gcConcurrent=1",
            "svr-bgc": "DOTNET_gcServer=1 DOTNET_gcConcurrent=1"}
SCOPES = "DOTNET_GCArenaScopes=1"
EVENTS = "cycles,instructions"
WARM, DUR = 10, 20

# root, path, extra env, gen0 MB
CONFIGS = {
    "stock":        ("asp-stock", "/fortunes", "", None),
    "stock-gen0":   ("asp-stock", "/fortunes", "", 32),
    "stock-gen0-16": ("asp-stock", "/fortunes", "", 16),
    "stock-gen0-64": ("asp-stock", "/fortunes", "", 64),
    "off":          ("asp-final", "/fortunes", "", None),
    "off-gen0":     ("asp-final", "/fortunes", "", 32),
    "off-gen0-16":  ("asp-final", "/fortunes", "", 16),
    "off-gen0-64":  ("asp-final", "/fortunes", "", 64),
    "on":           ("asp-final", "/fortunes-scoped", SCOPES, None),
    "on-gen0-16":   ("asp-final", "/fortunes-scoped", SCOPES, 16),
    "on-gen0-64":   ("asp-final", "/fortunes-scoped", SCOPES, 64),
    # the harness's gen0_env spells the max budget DOTNET_GCgen0MaxBudget, which the runtime
    # does not read (the key is GCGen0MaxBudget); these fix it for real (min == max).
    "stock-fixed32": ("asp-stock", "/fortunes", "DOTNET_GCGen0MaxBudget=0x2000000", 32),
    "on-fixed32":   ("asp-final", "/fortunes-scoped", SCOPES + " DOTNET_GCGen0MaxBudget=0x2000000", 32),
    "on-fixed16":   ("asp-final", "/fortunes-scoped", SCOPES + " DOTNET_GCGen0MaxBudget=0x1000000", 16),
    "on-fixed64":   ("asp-final", "/fortunes-scoped", SCOPES + " DOTNET_GCGen0MaxBudget=0x4000000", 64),
    "on-q8":        ("asp-final", "/fortunes-scoped", SCOPES + " DOTNET_GCArenaQuantum=0x2000", None),
    "on-q16":       ("asp-final", "/fortunes-scoped", SCOPES + " DOTNET_GCArenaQuantum=0x4000", None),
    "on-q64":       ("asp-final", "/fortunes-scoped", SCOPES + " DOTNET_GCArenaQuantum=0x10000", None),
}


def roots():
    return {"asp-stock": os.path.join(W, "artifacts/arena/m4/roots/asp-stock"),
            "asp-client": os.path.join(W, "artifacts/arena/m4/roots/asp-client"),
            "asp-final": glob.glob(os.path.join(F, "roots/asp-final-*"))[0]}


def libof(root):
    if os.path.exists(os.path.join(root, "libcoreclr.so")):
        return os.path.join(root, "libcoreclr.so")
    fw = os.path.join(root, "shared/Microsoft.NETCore.App")
    return os.path.join(fw, os.listdir(fw)[0], "libcoreclr.so")


def stamp(lib):
    with open(lib, "rb") as f:
        m = re.search(rb"@Commit: ([0-9a-f]{7,40})", f.read())
    return m.group(1).decode() if m else None


def check_stamps():
    r = roots()
    got = {k: stamp(libof(r[k])) for k in r}
    want = {"asp-stock": STOCK_COMMIT, "asp-client": None, "asp-final": FINAL_COMMIT}
    for k, v in want.items():
        if v and got[k] != v:
            sys.exit(f"STAMP MISMATCH {k}: {got[k]} != {v}")
    return got


class Done:
    def __init__(self, rc, out, err):
        self.returncode, self.stdout, self.stderr = rc, out, err


def locked(cmd):
    if DRY:
        print("LOCKED: " + " ".join(cmd.split()))
        return Done(0, "", "")
    if not LOCK:
        sys.exit("LOCK is not set: every machine step takes the machine lock")
    p = subprocess.run([LOCK, "bash", "-c", cmd], capture_output=True, text=True)
    return Done(p.returncode, p.stdout, p.stderr)


def gen0_env(mb):
    return f"DOTNET_GCgen0size={hex(mb << 20)} DOTNET_GCgen0MaxBudget={hex(mb << 20)}"


def parse_perf(path):
    out = {}
    if not os.path.exists(path):
        return None
    for line in open(path):
        f = line.strip().split(",")
        if len(f) < 3 or line.startswith("#") or f[0].startswith("<"):
            continue
        try:
            out[f[2].removesuffix(":u")] = float(f[0])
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


def asp_run(name, root, flavour, env_extra, path, conc, gen0=None, warm=WARM, dur=DUR,
            perf_stat=False, profile=False, force=False):
    os.makedirs(RUNS, exist_ok=True)
    if not force and (r := done(name)):
        return r
    pf = os.path.join(RUNS, name + ".perf")
    pdata = os.path.join(PROF, name + ".data")
    cj = os.path.join(RUNS, name + ".client.json")
    sl = os.path.join(RUNS, name + ".server.log")
    for f in (pf, cj, sl, pdata):
        if os.path.exists(f):
            os.remove(f)
    R = roots()
    env = f"{BASE_ENV} {FLAVOURS[flavour]} {env_extra}" + (f" {gen0_env(gen0)}" if gen0 else "")
    server = (f"{env} ASPNETCORE_URLS=http://127.0.0.1:5077 taskset -c 0-7 {R[root]}/dotnet "
              f"{H}/server/bin/Release/net12.0/Server.dll")
    if profile:
        os.makedirs(PROF, exist_ok=True)
        server = f"perf record -e cycles -c 1000003 -g -o {pdata} -- bash -c 'exec {server}'"
    elif perf_stat:
        server = f"perf stat -x, -o {pf} -e {EVENTS} -- bash -c 'exec {server}'"
    client = (f"{BASE_ENV} DOTNET_gcServer=0 taskset -c 8-11 {R['asp-client']}/dotnet "
              f"{H}/client/bin/Release/net12.0/Client.dll --url http://127.0.0.1:5077 --path {path} "
              f"--conc {conc} --warmup {warm} --duration {dur} --out {cj}")
    script = f"""
fuser -k -KILL 5077/tcp 2>/dev/null; sleep 0.3
{server} > {sl} 2>&1 &
S=$!
for i in $(seq 150); do curl -s -o /dev/null http://127.0.0.1:5077/ctl/ping && break; sleep 0.2; done
{client} > /dev/null 2>&1 &
C=$!
wait $C; echo client=$?
pkill -TERM -P $S 2>/dev/null; sleep 1; kill -TERM $S 2>/dev/null; wait $S 2>/dev/null
"""
    t0 = time.strftime("%H:%M:%S")
    p = locked(script)
    rec = {"name": name, "kind": "asp", "start": t0, "root": root, "stamp": None if DRY else stamp(libof(R[root])),
           "flavour": flavour, "env": env_extra, "gen0_mb": gen0, "path": path, "conc": conc,
           "window_s": dur, "rc": p.returncode, "ok": False, "perf": parse_perf(pf),
           "profile": os.path.relpath(pdata, FORT) if profile and os.path.exists(pdata) else None}
    if os.path.exists(sl):
        m = re.search(r"probe enter=(True|False)", open(sl, errors="replace").read())
        rec["probe_enter"] = (m.group(1) == "True") if m else None
        m = re.search(r"probe open=(True|False)", open(sl, errors="replace").read())
        rec["probe_open"] = (m.group(1) == "True") if m else None
    if os.path.exists(cj):
        c = json.load(open(cj))
        rec["client"] = c["client"]
        rec["server"] = c["server"]  # the whole dump, arena counters included
        clean = not c["client"].get("errors") and not c["client"].get("non200")
        rec["ok"] = clean and (root != "asp-final" or rec.get("probe_enter") is (SCOPES in env_extra))
        if path == "/fortunes-scoped" and SCOPES in env_extra:
            rec["ok"] = rec["ok"] and rec.get("probe_open") is True
    if not DRY:
        json.dump(rec, open(os.path.join(RUNS, name + ".json"), "w"), indent=1)
    print(f"[{t0}] {name} rc={p.returncode} ok={rec['ok']} rps={rec.get('client', {}).get('rps')}", flush=True)
    return rec


# ---------------------------------------------------------------- profile buckets

BUCKETS = [
    ("close check (roots + stack scan)", r"ArenaCloseCheck|CheckAndExit|ScanStack|ScanWords|ArenaCheck|RunCheck|"
     r"StackWalkFrames|EECodeManager|GcInfoDecoder|EnumGcRefs|ArenaCloseCheckScanThreadRoots|GetArenaScopeRanges|"
     r"arena_get_close_ranges"),
    ("scope enter and exit (QCalls, locks, regions)", r"EnterArenaScope|ExitArenaScope|arena_enter|arena_exit|"
     r"arena_lock_heap|arena_hand_first_quantum|arena_start_scope|arena_settle|arena_update_busy|arena_trigger_gen0|"
     r"arena_get_new_region|arena_gc_for_region|arena_try_allocate"),
    ("reset and fold (memclr, bricks, regions)", r"arena_reset_scope|arena_fold|arena_account_block|arena_retire_block|"
     r"arena_release_region|arena_trim_quantum|arena_cache|memclr|memset"),
    ("GC (mark, plan, compact, sweep)", r"gc_heap::|GarbageCollect|::mark_|::plan_|relocate|compact|sweep|"
     r"generation::|bgc|background"),
    ("framework and request work", r"System\.|Microsoft\.|Program::|Bench2|Buffered|Fortune|aspnet|Kestrel|"
     r"Http|Json|Encoding|ArrayPool|StringBuilder"),
]
ARENA = BUCKETS[:3]


def report_buckets(data):
    p = subprocess.run(["perf", "report", "-i", data, "--stdio", "-g", "none", "--no-children",
                        "--sort", "symbol", "--percent-limit", "0.01"], capture_output=True, text=True)
    rows = []
    for line in p.stdout.splitlines():
        m = re.match(r"\s+([\d.]+)%\s+\[(.)\]\s+(.*\S)", line)
        if m:
            rows.append((float(m.group(1)), m.group(2), m.group(3).strip()))
    share = {b: 0.0 for b, _ in BUCKETS}
    share["other"] = 0.0
    matched = []
    for pct, kind, sym in rows:
        for b, rx in BUCKETS:
            if re.search(rx, sym):
                share[b] += pct
                matched.append((pct, sym))
                break
        else:
            share["other"] += pct
    return share, rows


# ---------------------------------------------------------------- commands

def run(flavours, configs, concs, reps, perf_stat, profile, tag=""):
    check_stamps()
    for rep in range(reps):
        for fl in flavours:
            for cfg in configs:
                root, path, env, gen0 = CONFIGS[cfg]
                for conc in concs:
                    asp_run(f"f-{fl}-fortunes-c{conc}-{cfg}{'-' + tag if tag else ''}-r{rep}",
                            root, fl, env, path, conc, gen0=gen0, perf_stat=perf_stat, profile=profile)


def counters():
    rows = {}
    for p in sorted(glob.glob(os.path.join(RUNS, "*.json"))):
        if p.endswith(".client.json"):
            continue
        r = json.load(open(p))
        if not r.get("ok"):
            continue
        key = re.sub(r"-r\d+$", "", r["name"])
        s, c, a = r["server"], r["client"], r["server"].get("arena") or {}
        g = lambda k: a.get(k)
        rows.setdefault(key, []).append({
            "n": 1, "rps": c["rps"], "cpuUs": s["cpuPerRequestUs"], "pause%": 100 * s["pauseShareWall"],
            "p99": c["latP99Us"] / 1000, "gc": s["collectionCount0"], "rss": s["peakRssBytes"] / 2**20,
            "committed": s["peakCommittedBytes"] / 2**20, "bytes/req": s["bytesPerRequest"],
            "reset%": (100 * a["scopesReset"] / a["scopesClosed"]) if a.get("scopesClosed") else None,
            "checkNs": None, "gcsNoRegion": g("gcsNoRegion_72"), "regionsKept": g("regionsKept_82"),
            "sparseFolds": g("sparseFolds_78"), "sparseCompact": g("sparseFoldCompactions_79"),
            "regionsAcq": g("regionsAcquired_5"), "foldGc": (a.get("foldReasons") or {}).get("regionsFoldedAtGc_8"),
            "bpr": a.get("bytesPerScope"), "cyc/req": (r.get("perf") or {}).get("cycles"),
            "instr/req": (r.get("perf") or {}).get("instructions"),
        })
    for k in rows:
        for r in rows[k]:
            # perf stat measured the server for its whole wall window, warm-up included; report per request
            # only when the counters are present (the run's measured window is `window_s`).
            pass
    cols = ["rps", "cpuUs", "pause%", "p99", "gc", "rss", "committed", "bytes/req", "reset%", "gcsNoRegion",
            "regionsKept", "sparseFolds", "sparseCompact", "regionsAcq", "foldGc", "bpr", "cyc/req", "instr/req"]
    print("| run | n | " + " | ".join(cols) + " |")
    print("|---|--:|" + "--:|" * len(cols))
    for k in sorted(rows):
        med = []
        for c in cols:
            xs = [x[c] for x in rows[k] if x[c] is not None]
            if not xs:
                med.append("-")
            elif isinstance(xs[0], float):
                med.append(f"{statistics.median(xs):,.2f}")
            else:
                med.append(f"{statistics.median(xs):,}")
        print(f"| {k} | {len(rows[k])} | " + " | ".join(med) + " |")


def profile(path):
    data = path if os.path.exists(path) else os.path.join(FORT, path)
    share, rows = report_buckets(data)
    print(f"\n### {os.path.basename(data)}\n\n| bucket | share |\n|---|--:|")
    for b, v in share.items():
        print(f"| {b} | {v:.1f}% |")
    print("\n| top symbols | share |\n|---|--:|")
    for pct, kind, sym in rows[:25]:
        print(f"| `{sym[:100]}` | {pct:.2f}% |")


def stack(flavour, conc):
    """Sample the close check's scan span (stackBase - call-site SP) with lldb breakpoints at the
    ScanStack call in ArenaCloseCheck::CheckAndExit, run under the debugger so ptrace is allowed."""
    R = roots()
    root, path, env, _ = CONFIGS["on"]
    server = (f"{BASE_ENV} {FLAVOURS[flavour]} {SCOPES} ASPNETCORE_URLS=http://127.0.0.1:5077 "
              f"taskset -c 0-7 lldb -b -s {{cmds}} -- {R[root]}/dotnet {H}/server/bin/Release/net12.0/Server.dll")
    client = (f"{BASE_ENV} DOTNET_gcServer=0 taskset -c 8-11 {R['asp-client']}/dotnet "
              f"{H}/client/bin/Release/net12.0/Client.dll --url http://127.0.0.1:5077 --path {path} "
              f"--conc {conc} --warmup 2 --duration 8 --out /tmp/fortunes-stack.client.json")
    log = os.path.join(FORT, "stack.log")
    gdbcmds = os.path.join(FORT, "stack.lldb")
    open(gdbcmds, "w").write("""settings set target.process.stop-on-exec false
breakpoint set --file arenaclosecheck.cpp --line 408
breakpoint modify --ignore-count 5
breakpoint command add -o "frame variable scanStart stackBase" -o "continue" 1
run
""")
    script = f"""
fuser -k -KILL 5077/tcp 2>/dev/null; sleep 0.3
rm -f {log}
{server.format(cmds=gdbcmds)} > {log} 2>&1 &
G=$!
for i in $(seq 400); do curl -s -o /dev/null http://127.0.0.1:5077/ctl/ping && break; sleep 0.2; done
{client} > /dev/null 2>&1 &
sleep 1
pkill -TERM -P $G 2>/dev/null
sleep 1; kill -TERM $G 2>/dev/null
wait $G 2>/dev/null
"""
    locked(script)
    for line in open(log, errors="replace"):
        if re.search(r"\$?\d+$", line.strip()) or "error" in line.lower():
            print(line.rstrip())


def main(argv):
    if len(argv) < 2:
        sys.exit(__doc__)
    cmd = argv[1]

    def opt(name, default=None):
        return argv[argv.index(name) + 1] if name in argv else default

    reps = int(opt("--reps", 1))
    flavours = opt("--flavours", "svr-bgc").split(",")
    configs = opt("--configs", "stock-gen0,on").split(",")
    concs = [int(c) for c in opt("--concs", "64").split(",")]
    if cmd == "run":
        run(flavours, configs, concs, reps, "--perf-stat" in argv, "--profile" in argv, opt("--tag", ""))
    elif cmd == "counters":
        counters()
    elif cmd == "profile":
        for p in argv[2:]:
            profile(p)
    elif cmd == "stack":
        stack(flavours[0], concs[0])
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main(sys.argv)
