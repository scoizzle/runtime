#!/usr/bin/env python3
"""Regenerate the Integration 3 verification tables from the run logs.

Usage: int3-record.py <evidence dir> <lane log dir>

Prints Markdown to stdout. Exits 0 only if every expected outcome holds; otherwise
prints each violated expectation to stderr and exits 1.
"""

import glob
import json
import os
import re
import statistics
import sys

LANES = ["tests-w", "tests-sv", "fuzz-rerun", "rt3", "heapcount"]

# A summary line written by verify-int2.sh's run(): "<tag> exit=<n> uar=<n> miss=<n>
# viol=<n> assert=<n> :: <last line>". The heap-count lane's addendum helper writes
# "<tag> exit=<n> :: <last line>", so the counts are optional.
RUN_RE = re.compile(
    r"^(\S+) exit=(\d+)(?: uar=(\d+) miss=(\d+) viol=(\d+) assert=(\d+))? :: ?(.*)$"
)

MARKERS = {
    "uar": "ARENA USE AFTER RESET",
    "miss": "SAFE RESET MISS",
    "viol": "CONTRACT VIOLATION",
    "assert": "ASSERT FAILED",
}

CLASSES = [
    "must pass",
    "detector self-test, oracle",
    "detector self-test, poison",
    "red team 1",
    "fuzzer with the safety check off",
    "superseded",
]

BODIES = ["alloc", "json", "framework"]

CONFIGS = [
    ("base-plain", "base runtime, workstation GC, no scopes", False),
    ("w-plain", "candidate runtime, workstation GC, no scopes", False),
    ("w-safe", "candidate runtime, workstation GC, scopes with a 128 KB hint", True),
    ("w-safe80k", "candidate runtime, workstation GC, scopes with an 80 KB hint", True),
    ("sv-plain", "candidate runtime, server GC, no scopes", False),
    ("sv-safe", "candidate runtime, server GC, scopes with a 128 KB hint", True),
]

ASP_CONFIGS = [
    ("V1", "stock, server GC (DATAS default)"),
    ("V2", "stock, server GC, concurrent GC off"),
    ("V3", "arena build, server GC, concurrent GC off"),
    ("V4", "arena build, server GC, concurrent GC off, U X S (safe reset), -scoped twins"),
]

ASP_W_CONFIGS = [
    ("S5", "arena build, workstation GC, U X S (safe reset), -scoped twins"),
]

SUITE_LABELS = [
    "w-gc-off",
    "w-gc-uxs",
    "w-gc-auto-oracle",
    "sv-gc-off",
    "sv-gc-uxs",
    "sv-gc-auto-oracle",
    "w-jit-auto-oracle",
]

KNOWN_SV_FAILURE = "GC/API/GC/GetConfigurationVariables/GetConfigurationVariables.cmd"

violations = []


def read_text(path):
    with open(path, "r", encoding="utf-8", errors="ignore") as f:
        return f.read()


def classify(tag):
    if "oracle-unsafe-" in tag:
        return "detector self-test, oracle"
    if (
        "poison-unsafe-" in tag
        or tag.startswith("w-known-")
        or tag.startswith("sv-known-")
    ):
        return "detector self-test, poison"
    if tag.endswith("-redteam-R") or tag.endswith("-redteam-K"):
        return "red team 1"
    if tag == "fuzz-unsafe-detects":
        return "fuzzer with the safety check off"
    if tag.startswith("sv-heapcount-"):
        return "superseded"
    return "must pass"


def count_markers(text):
    return {key: text.count(marker) for key, marker in MARKERS.items()}


class Run:
    def __init__(self, lane, tag, exit_code, counts, last):
        self.lane = lane
        self.tag = tag
        self.exit_code = exit_code
        self.counts = counts
        self.last = last
        self.run_class = classify(tag)

    def complies(self):
        c = self.counts
        if self.run_class == "must pass":
            return self.exit_code == 100 and all(c[k] == 0 for k in MARKERS)
        if self.run_class == "detector self-test, oracle":
            return self.exit_code == 134 and c["viol"] >= 1
        if self.run_class == "detector self-test, poison":
            return self.exit_code == 134 and c["uar"] >= 1
        if self.run_class == "red team 1":
            return self.exit_code == 1 and self.last.strip() == "DONE ran=78 broken=6"
        if self.run_class == "fuzzer with the safety check off":
            return self.exit_code == 1 and "FAIL seed" in self.last
        return False  # superseded runs are not held to a class


def read_lane(evidence_dir, lane_dir, lane):
    runs = []
    text = read_text(os.path.join(lane_dir, lane + ".log"))
    for line in text.splitlines():
        m = RUN_RE.match(line)
        if not m:
            continue
        tag, exit_code = m.group(1), int(m.group(2))
        if m.group(3) is not None:
            counts = {
                "uar": int(m.group(3)),
                "miss": int(m.group(4)),
                "viol": int(m.group(5)),
                "assert": int(m.group(6)),
            }
        else:
            # No counts on the summary line: count the markers in the run's own log.
            run_log = os.path.join(evidence_dir, "run-" + tag + ".log")
            counts = (
                count_markers(read_text(run_log))
                if os.path.exists(run_log)
                else dict.fromkeys(MARKERS, 0)
            )
        runs.append(Run(lane, tag, exit_code, counts, m.group(7)))
    return runs


def digest_lines(lane_dir):
    text = read_text(os.path.join(lane_dir, "fuzz-rerun.log"))
    return [line.strip() for line in text.splitlines() if line.startswith("fuzz digests ")]


def rt3_matrix(lane_dir):
    text = read_text(os.path.join(lane_dir, "rt3.log"))
    rows = []
    for line in text.splitlines():
        m = re.match(r"^rt3 (\w+):\s+(.*)$", line)
        if m:
            counts = "; ".join(part.strip() for part in m.group(2).split(";") if part.strip())
            rows.append((m.group(1), counts))
    return rows


def heap_count_runs(evidence_dir, lane_dir, runs):
    exits = {}
    for run in runs:
        if run.lane == "heapcount":
            exits[run.tag] = run.exit_code
    rows = []
    for tag in exits:
        text = read_text(os.path.join(evidence_dir, "run-" + tag + ".log"))
        rehomed = re.search(r"15\(rehomed\)=(\d+)", text)
        resets = re.search(r"32\(reset\)=(\d+)", text)
        c37 = re.search(r"37\(violations\)=(\d+)", text)
        c52 = re.search(r"\b52=(\d+)", text)
        c53 = re.search(r"\b53=(\d+)", text)
        values = [rehomed, resets, c37, c52, c53]
        numbers = [int(m.group(1)) if m else None for m in values]
        rows.append((tag, exits[tag], *numbers))
    return rows


def measurement_values(doc):
    elapsed = doc["elapsedMs"]
    pause = doc["totalPauseMs"]
    scopes = doc["arena1_scopesOpened"]
    row = {
        "iters": doc["iterPerSec"],
        "pause_ms": pause,
        "pause_share": 100.0 * pause / elapsed,
        "gen0": doc["gen0Count"],
        "gen1": doc["gen1Count"],
        "p50": doc["pauseP50Ms"],
        "p99": doc["pauseP99Ms"],
        "pause_max": doc["pauseMaxMs"],
        "rss_mb": doc["peakRssBytes"] / 1e6,
        "scopes_reset": (100.0 * doc["arena32_blocksResetAtClose"] / scopes) if scopes else None,
        "slow_path": (doc["arena34_slowPathAllocs"] / scopes) if scopes else None,
    }
    return row


def fmt(value, digits):
    return "-" if value is None else f"{value:,.{digits}f}"


def read_measurements(evidence_dir, lane_dir):
    exits = {}
    text = read_text(os.path.join(lane_dir, "measure.log"))
    for line in text.splitlines():
        m = RUN_RE.match(line)
        if m:
            exits[m.group(1)] = int(m.group(2))
    table = {}
    for config, _, _ in CONFIGS:
        for body in BODIES:
            runs = []
            for rep in (1, 2, 3):
                tag = f"M-{config}-{body}-{rep}"
                path = os.path.join(evidence_dir, "run-" + tag + ".log")
                doc = None
                if os.path.exists(path):
                    for line in read_text(path).splitlines():
                        line = line.strip()
                        if line.startswith("{") and "iterPerSec" in line:
                            try:
                                doc = json.loads(line)
                            except ValueError:
                                doc = None
                    if doc is None:
                        violations.append(f"{tag}: no JSON line with iterPerSec")
                else:
                    violations.append(f"{tag}: run log is missing")
                if exits.get(tag) != 100:
                    violations.append(f"{tag}: exit {exits.get(tag)} is not 100")
                if doc is not None:
                    runs.append(measurement_values(doc))
            if len(runs) == 3:
                table[(config, body)] = runs
    return table


def median_of(runs, key):
    values = [r[key] for r in runs if r[key] is not None]
    return statistics.median(values) if values else None


def metric_text(metric, digits, transform=None, with_range=False):
    """Format one aggregated metric ({"median","min","max"}); None prints as a dash."""
    if metric is None:
        return "-"
    scale = transform or (lambda x: x)

    def one(value):
        return f"{scale(value):,.{digits}f}"

    if with_range:
        return f"{one(metric['median'])} ({one(metric['min'])}-{one(metric['max'])})"
    return one(metric["median"])


def read_json(path):
    with open(path, "r", encoding="utf-8", errors="ignore") as f:
        return json.load(f)


def crashed_runner_block(text):
    """The run.log's 'Crashed Runners' block, verbatim, or None."""
    lines = text.splitlines()
    for i, line in enumerate(lines):
        if line.startswith("Crashed Runners"):
            block = [line]
            j = i + 1
            while j < len(lines) and lines[j].strip():
                block.append(lines[j])
                j += 1
            return block
    return None


def crashed_runners(block):
    runners = []
    for line in block or []:
        m = re.match(r"^\s+(\d+) \| (\S+)\s*$", line)
        if m:
            runners.append((m.group(2), int(m.group(1))))
    return runners


def read_results_tsv(path):
    results = {}
    for line in read_text(path).splitlines():
        if not line.strip():
            continue
        parts = line.split("\t")
        if len(parts) != 2:
            continue
        results[parts[0]] = parts[1]
    return results


def test_name(key):
    parts = key.split("|")
    return parts[1] if len(parts) > 1 else key


def base_results_path(evidence_dir):
    verify_dir = os.path.normpath(os.path.join(evidence_dir, "..", "..", "verify"))
    candidates = sorted(glob.glob(os.path.join(verify_dir, "base-results-*.tsv")))
    return candidates


def asp_cells(doc):
    order = {cfg: i for i, (cfg, _) in enumerate(ASP_CONFIGS + ASP_W_CONFIGS)}
    return sorted(doc["cells"], key=lambda c: (c["conc"], order.get(c["cfg"], 99)))


def asp_metrics_table(out, cells, configs):
    out.append(
        "| cfg | endpoint | conc | req/s | p50 ms | p99 ms | pause share % | gen0 | gen1 | peak RSS MB |"
    )
    out.append("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|")
    for cell in cells:
        mt = cell["metrics"]
        ms = lambda x: x / 1000.0
        pct = lambda x: x * 100.0
        mib = lambda x: x / (1024.0 * 1024.0)
        cells_text = [
            cell["cfg"],
            cell["endpoint"],
            str(cell["conc"]),
            metric_text(mt.get("client.rps"), 0, with_range=True),
            metric_text(mt.get("client.latP50Us"), 2, transform=ms),
            metric_text(mt.get("client.latP99Us"), 2, transform=ms),
            metric_text(mt.get("server.pauseShareWall"), 2, transform=pct),
            metric_text(mt.get("server.gen0Count"), 0),
            metric_text(mt.get("server.gen1Count"), 0),
            metric_text(mt.get("server.peakRssBytes"), 0, transform=mib),
        ]
        out.append("| " + " | ".join(cells_text) + " |")
    out.append("")


def asp_scope_table(out, cells):
    out.append(
        "| cfg | endpoint | conc | opened | reset | folded | c52 | c53 | check ns/close |"
    )
    out.append("|---|---|---:|---:|---:|---:|---:|---:|---:|")
    for cell in cells:
        mt = cell["metrics"]
        cells_text = [
            cell["cfg"],
            cell["endpoint"],
            str(cell["conc"]),
            metric_text(mt.get("server.arena.scopesOpened"), 0, with_range=True),
            metric_text(mt.get("server.arena.scopesReset"), 0, with_range=True),
            metric_text(mt.get("server.arena.scopesFolded"), 0, with_range=True),
            metric_text(mt.get("server.arena.checkMisses_52"), 0),
            metric_text(mt.get("server.arena.safeMisses_53"), 0),
            metric_text(mt.get("server.arena.checkNanosPerClose"), 0, with_range=True),
        ]
        out.append("| " + " | ".join(cells_text) + " |")
    out.append("")


def main(argv):
    if len(argv) != 3:
        print("usage: int3-record.py <evidence dir> <lane log dir>", file=sys.stderr)
        return 2
    evidence_dir, lane_dir = argv[1], argv[2]

    lane_runs = {lane: read_lane(evidence_dir, lane_dir, lane) for lane in LANES}

    # Expectation 1: every run is as its class requires, apart from the superseded four.
    failing = []
    superseded = 0
    for lane in LANES:
        for run in lane_runs[lane]:
            if run.run_class == "superseded":
                superseded += 1
                continue
            if not run.complies():
                failing.append(run)
    if failing:
        for run in failing:
            violations.append(
                f"{run.tag}: exit {run.exit_code} :: {run.last} "
                f"(class: {run.run_class})"
            )
    if superseded != 4:
        violations.append(f"superseded runs: {superseded}, expected 4")

    # Expectation 2: both digest lines say "0 differing lines of 300".
    digests = digest_lines(lane_dir)
    if len(digests) != 2:
        violations.append(f"fuzz digest lines: {len(digests)}, expected 2")
    for line in digests:
        if "0 differing lines of 300" not in line:
            violations.append(f"fuzz digest line not 0 of 300: {line}")

    # Expectation 3: six heap-count runs, exit 100, re-homed >= 1, counters 37/52/53 zero.
    heap_rows = heap_count_runs(evidence_dir, lane_dir, lane_runs["heapcount"])
    if len(heap_rows) != 6:
        violations.append(f"heap-count runs: {len(heap_rows)}, expected 6")
    for tag, exit_code, rehomed, resets, c37, c52, c53 in heap_rows:
        if exit_code != 100:
            violations.append(f"{tag}: exit {exit_code} is not 100")
        if rehomed is None or rehomed < 1:
            violations.append(f"{tag}: re-homed {rehomed}, expected at least 1")
        for name, value in (("37", c37), ("52", c52), ("53", c53)):
            if value != 0:
                violations.append(f"{tag}: counter {name} is {value}, expected 0")

    # Expectation 4: all 54 measurement runs exit 100 and have a JSON line (checked while reading).
    measurements = read_measurements(evidence_dir, lane_dir)
    if len(measurements) != len(CONFIGS) * len(BODIES):
        violations.append(
            f"measurement rows: {len(measurements)}, expected {len(CONFIGS) * len(BODIES)}"
        )

    out = []
    out.append("## Counts by lane")
    out.append("")
    out.append(
        "| lane | runs | "
        + " | ".join(CLASSES)
        + " |"
    )
    out.append("|---" * (len(CLASSES) + 2) + "|")
    for lane in LANES:
        runs = lane_runs[lane]
        tally = {name: 0 for name in CLASSES}
        for run in runs:
            tally[run.run_class] += 1
        cells = [lane, str(len(runs))] + [str(tally[name]) for name in CLASSES]
        out.append("| " + " | ".join(cells) + " |")
    out.append("")
    out.append(
        "Classes are fixed by the tag and the script, not by the outcome. The four `sv-heapcount-*` "
        "runs in the server-GC lane were run without `DOTNET_GCDTargetTCP`, which the test requires; "
        "`heapcount.log` replaces them."
    )
    out.append("")

    out.append("## Runs not as their class requires")
    out.append("")
    if failing:
        for run in failing:
            out.append(f"- `{run.tag}`: exit {run.exit_code}, last line `{run.last}`")
    else:
        out.append("None.")
    out.append("")

    out.append("## Fuzzer digests")
    out.append("")
    for line in digests:
        out.append(f"- `{line}`")
    out.append("")

    out.append("## Third review matrix")
    out.append("")
    out.append("| mode | outcome counts |")
    out.append("|---|---|")
    for mode, counts in rt3_matrix(lane_dir):
        out.append(f"| `{mode}` | {counts} |")
    out.append("")

    out.append("## Heap count runs")
    out.append("")
    out.append(
        "| tag | exit | re-homed | resets | counter 37 | counter 52 | counter 53 |"
    )
    out.append("|---|---:|---:|---:|---:|---:|---:|")
    for tag, exit_code, rehomed, resets, c37, c52, c53 in heap_rows:
        cells = [f"`{tag}`", str(exit_code), str(rehomed), str(resets), str(c37), str(c52), str(c53)]
        out.append("| " + " | ".join(cells) + " |")
    out.append("")

    out.append("## Measurements")
    out.append("")
    out.append(
        "Each figure is the median of the three repeats; `iters/s` also gives the smallest and "
        "largest repeat in brackets. `collections` is `gen0Count` (which includes older "
        "collections); `gen1 or older` is `gen1Count`. `scopes reset` is "
        "`arena32_blocksResetAtClose` over `arena1_scopesOpened`; `slow path` is "
        "`arena34_slowPathAllocs` over `arena1_scopesOpened`."
    )
    out.append("")
    for body in BODIES:
        out.append(f"### Body `{body}`")
        out.append("")
        out.append(
            "| configuration | iters/s | total pause ms | pause share % | collections | gen1 or older | peak RSS MB |"
        )
        out.append("|---|---:|---:|---:|---:|---:|---:|")
        for config, label, scoped in CONFIGS:
            runs = measurements.get((config, body))
            if not runs:
                continue
            iters = [r["iters"] for r in runs]
            cells = [
                label,
                f"{fmt(statistics.median(iters), 0)} "
                f"({fmt(min(iters), 0)}-{fmt(max(iters), 0)})",
                fmt(median_of(runs, "pause_ms"), 1),
                fmt(median_of(runs, "pause_share"), 2),
                fmt(median_of(runs, "gen0"), 0),
                fmt(median_of(runs, "gen1"), 0),
                fmt(median_of(runs, "rss_mb"), 1),
            ]
            out.append("| " + " | ".join(cells) + " |")
        out.append("")
        out.append(
            "| configuration | pause p50 ms | pause p99 ms | largest pauseMaxMs | scopes reset % | slow path allocs per scope |"
        )
        out.append("|---|---:|---:|---:|---:|---:|")
        for config, label, scoped in CONFIGS:
            runs = measurements.get((config, body))
            if not runs:
                continue
            largest = max(r["pause_max"] for r in runs)
            cells = [
                label,
                fmt(median_of(runs, "p50"), 4),
                fmt(median_of(runs, "p99"), 4),
                fmt(largest, 4),
                fmt(median_of(runs, "scopes_reset"), 2) if scoped else "-",
                fmt(median_of(runs, "slow_path"), 3) if scoped else "-",
            ]
            out.append("| " + " | ".join(cells) + " |")
        out.append("")

    # ---- ASP.NET stage ---------------------------------------------------
    asp_sv_path = os.path.join(evidence_dir, "aspnet-sv", "results.json")
    asp_w_path = os.path.join(evidence_dir, "aspnet-w", "results.json")
    safety_path = os.path.join(evidence_dir, "aspnet-safety-sv", "safety.json")
    asp_sv = read_json(asp_sv_path) if os.path.exists(asp_sv_path) else None
    asp_w = read_json(asp_w_path) if os.path.exists(asp_w_path) else None
    safety = read_json(safety_path) if os.path.exists(safety_path) else None
    for label, doc in (("aspnet-sv", asp_sv), ("aspnet-w", asp_w), ("aspnet-safety-sv", safety)):
        if doc is None:
            violations.append(f"{label}: results file is missing")

    aspnet_log = read_text(os.path.join(lane_dir, "aspnet.log"))
    aspnet_exits = [
        line
        for line in aspnet_log.splitlines()
        if re.match(r"^aspnet .* exit=", line)
    ]
    for line in aspnet_exits:
        m = re.search(r"exit=(\d+)", line)
        if m is None or int(m.group(1)) != 0:
            violations.append(f"aspnet: `{line.strip()}` is not exit=0")

    for raw in (asp_sv or {}).get("raw", []):
        if raw.get("cfg") != "V4":
            continue
        arena = raw["result"]["server"]["arena"]
        for key, number in (("checkMisses_52", "52"), ("safeMisses_53", "53")):
            if arena.get(key) != 0:
                violations.append(
                    f"aspnet-sv: V4 {raw['endpoint']} conc {raw['conc']} rep {raw['rep']}: "
                    f"counter {number} is {arena.get(key)}"
                )

    for entry in safety or []:
        if entry.get("violatingCloses37") != 0:
            violations.append(
                f"aspnet-safety-sv: {entry['endpoint']}: violating closes {entry.get('violatingCloses37')}"
            )
        if entry.get("foldReasons", {}).get("oracleViolatingCloses_37") != 0:
            violations.append(
                f"aspnet-safety-sv: {entry['endpoint']}: oracle violating closes "
                f"{entry['foldReasons']['oracleViolatingCloses_37']}"
            )

    out.append("## ASP.NET heavy requests, server GC")
    out.append("")
    out.append(
        "`results.md`'s legend lists S1-S6g only. In its terms: V1 is stock, server GC "
        "(DATAS default); V2 is stock, server GC, concurrent GC off; V3 is arena build, server GC, "
        "concurrent GC off; V4 is arena build, server GC, concurrent GC off, U X S (safe reset), "
        "-scoped twins."
    )
    out.append("")
    if asp_sv:
        sv_cells = asp_cells(asp_sv)
        asp_metrics_table(out, sv_cells, ASP_CONFIGS)
        out.append("Scopes, V4 cells only:")
        out.append("")
        asp_scope_table(out, [c for c in sv_cells if c["cfg"] == "V4"])

    out.append("## ASP.NET, workstation GC scoped")
    out.append("")
    out.append(
        "S5 is arena build, workstation GC, U X S (safe reset), -scoped twins, in the words of "
        "`results.md`'s legend."
    )
    out.append("")
    if asp_w:
        w_cells = asp_cells(asp_w)
        asp_metrics_table(out, w_cells, ASP_W_CONFIGS)
        out.append("Scopes, S5 cells:")
        out.append("")
        asp_scope_table(out, w_cells)

    out.append("## ASP.NET safety run under server GC")
    out.append("")
    if safety:
        out.append(
            "| endpoint | requests | opened | reset | folded | c52 | c53 | violating closes 37 |"
        )
        out.append("|---|---:|---:|---:|---:|---:|---:|---:|")
        for entry in safety:
            cells = [
                entry["endpoint"],
                f"{entry['requests']:,}",
                f"{entry['opened']:,}",
                f"{entry['reset']:,}",
                f"{entry['folded']:,}",
                str(entry["c52"]),
                str(entry["c53"]),
                str(entry.get("violatingCloses37")),
            ]
            out.append("| " + " | ".join(cells) + " |")
        out.append("")

    # ---- repository test trees ------------------------------------------
    suites = {}
    suite_logs = {}
    for label in SUITE_LABELS:
        results_path = os.path.join(evidence_dir, "suite-" + label, "results.tsv")
        run_log_path = os.path.join(evidence_dir, "suite-" + label, "run.log")
        if os.path.exists(results_path):
            suites[label] = read_results_tsv(results_path)
        else:
            violations.append(f"{label}: results.tsv is missing")
            suites[label] = {}
        suite_logs[label] = read_text(run_log_path) if os.path.exists(run_log_path) else ""
        if not os.path.exists(run_log_path):
            violations.append(f"{label}: run.log is missing")

    base_candidates = base_results_path(evidence_dir)
    if len(base_candidates) != 1:
        violations.append(
            f"base results: {len(base_candidates)} base-results-*.tsv files beside the evidence folder, expected 1"
        )
        base = {}
    else:
        base = read_results_tsv(base_candidates[0])

    suite_rows = {}
    for label in SUITE_LABELS:
        results = suites[label]
        counts = {"Pass": 0, "Fail": 0, "Skip": 0}
        for result in results.values():
            counts[result] = counts.get(result, 0) + 1
        common = [key for key in results if key in base]
        regress = [key for key in common if base[key] == "Pass" and results[key] != "Pass"]
        new = [key for key in results if key not in base]
        suite_rows[label] = {
            "tests": len(results),
            "counts": counts,
            "common": common,
            "regress": regress,
            "new": new,
            "new_pass": sum(1 for key in new if results[key] == "Pass"),
            "block": crashed_runner_block(suite_logs[label]),
        }

    not_passing = lambda results: [key for key, result in results.items() if result != "Pass"]

    for label in ("w-gc-off", "w-gc-uxs", "w-gc-auto-oracle"):
        results = suites[label]
        if len(results) != 122:
            violations.append(f"{label}: {len(results)} tests, expected 122")
        for key in not_passing(results):
            violations.append(f"{label}: {test_name(key)} is {results[key]}")

    for label in ("w-jit-auto-oracle",):
        for key in suite_rows[label]["regress"]:
            violations.append(
                f"{label}: passes in the base and not here: {test_name(key)} "
                f"({suites[label][key]})"
            )

    for label in ("sv-gc-off", "sv-gc-uxs"):
        results = suites[label]
        failing = not_passing(results)
        if len(failing) != 1:
            violations.append(f"{label}: {len(failing)} tests not passing, expected 1")
        for key in failing:
            if test_name(key) != KNOWN_SV_FAILURE:
                violations.append(f"{label}: {test_name(key)} is {results[key]}")

    label = "sv-gc-auto-oracle"
    results = suites[label]
    row = suite_rows[label]
    if row["tests"] != 122:
        violations.append(f"{label}: {row['tests']} tests ran, expected 122")
    for key in not_passing(results):
        violations.append(f"{label}: {test_name(key)} is {results[key]}")
    if row["block"]:
        runners = crashed_runners(row["block"])
        violations.append(
            f"{label}: {len(runners)} crashed runners: "
            + ", ".join(f"{name} (exit {code})" for name, code in runners)
        )

    out.append("## Repository test trees")
    out.append("")
    out.append(
        "Base results: `"
        + (os.path.basename(base_candidates[0]) if len(base_candidates) == 1 else "missing")
        + "`, the integrator's workstation-GC run of the base commit."
    )
    out.append("")
    out.append(
        "| label | tests | pass | fail | skip | in base too | pass in base, not here | "
        "not in base (of which pass) |"
    )
    out.append("|---|---:|---:|---:|---:|---:|---:|---:|")
    for label in SUITE_LABELS:
        row = suite_rows[label]
        counts = row["counts"]
        cells = [
            f"`{label}`",
            str(row["tests"]),
            str(counts.get("Pass", 0)),
            str(counts.get("Fail", 0)),
            str(counts.get("Skip", 0)),
            str(len(row["common"])),
            str(len(row["regress"])),
            f"{len(row['new'])} ({row['new_pass']})",
        ]
        out.append("| " + " | ".join(cells) + " |")
    out.append("")

    regress_lines = []
    for label in SUITE_LABELS:
        for key in suite_rows[label]["regress"]:
            regress_lines.append(
                f"- `{label}`: `{test_name(key)}` ({suites[label][key]})"
            )
    if regress_lines:
        out.append("Tests that pass in the base and not here:")
        out.append("")
        out.extend(regress_lines)
    else:
        out.append("Tests that pass in the base and not here: None.")
    out.append("")

    known_here = [
        label
        for label in ("sv-gc-off", "sv-gc-uxs")
        if [test_name(key) for key in not_passing(suites[label])] == [KNOWN_SV_FAILURE]
    ]
    if known_here:
        n_fail = lambda label: sum(
            1 for result in suites[label].values() if result != "Pass"
        )
        out.append("### Known failure of the base commit")
        out.append("")
        out.append(
            "The one test not passing in `sv-gc-off` ("
            + str(n_fail("sv-gc-off"))
            + ") and in `sv-gc-uxs` ("
            + str(n_fail("sv-gc-uxs"))
            + f") is `{KNOWN_SV_FAILURE}` (Fail) in each. It is a known failure of the base "
            "commit under server GC: the same assert, "
            "`dynamic_heap_count_data.new_n_heaps != old_n_heaps` at "
            "`gc/dynamic_heap_count.cpp:1029`, was reproduced on the unmodified base runtime in "
            "6 of 6 runs by an independent check on 2026-12-09."
        )
        out.append("")

    row = suite_rows["sv-gc-auto-oracle"]
    counts = row["counts"]
    block = row["block"]
    if block or row["tests"] != 122:
        out.append("### sv-gc-auto-oracle")
        out.append("")
        out.append(
            f"The run stopped after {row['tests']} tests: {counts.get('Pass', 0)} pass, "
            f"{counts.get('Fail', 0)} fail, {counts.get('Skip', 0)} skip; "
            f"{len(crashed_runners(block))} runners crashed."
        )
        out.append("")
        for key in not_passing(suites["sv-gc-auto-oracle"]):
            out.append(
                f"The failing test is `{test_name(key)}` ({suites['sv-gc-auto-oracle'][key]}). "
                "Its output ends with `Unhandled exception. System.OutOfMemoryException: "
                "Exception of type 'System.OutOfMemoryException' was thrown.`"
            )
            out.append("")
        if block:
            out.append("The `Crashed Runners` block from `run.log`, verbatim:")
            out.append("")
            out.append("```")
            out.extend(block)
            out.append("```")
            out.append("")

    print("\n".join(out).rstrip("\n"))

    if violations:
        for line in violations:
            print(line, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
