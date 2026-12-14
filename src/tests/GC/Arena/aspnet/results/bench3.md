# Bench3: the four shapes with a really fixed gen0 budget, fixed-load latency and a heap limit

**In progress.** No table in this file is final yet; the campaign is paused and has not been
re-run on an idle machine. The harness is committed on `t3/arena-bench3` (`f26565ab37b`, then
the driver changes below); its binaries, roots and stamps are recorded in
`artifacts/arena/bench3/state.json`, which is not committed.

## The first session's records are invalid

The manager's rule is that only one worker uses the machine at a time. The first session
(2026-12-13 15:06-15:33) measured 17 completed records while the fixes worker was building and
testing on the same machine, so **none of them is valid performance data**. They are kept
unmodified, not deleted, under `artifacts/arena/bench3/invalid-contended/` (with the
contended campaign log); `artifacts/arena/bench3/runs/` is empty, so the driver will not skip
any of those rows and every row of the campaign is measured fresh. The invalid set covers
11 of the 16 stock closed-loop rows at one repetition each, no probes and no scoped rows.

## What the harness does differently from bench2

- The tuned baseline is a really fixed gen0 budget: `DOTNET_GCgen0size` and the correctly
  spelled `DOTNET_GCGen0MaxBudget` are both set to the probed value. bench2 wrote
  `GCgen0MaxBudget`, which the runtime never read. Every tuned run reads the two settings
  back from `GC.GetConfigurationVariables` and, under workstation GC, checks that the budget
  in force at every collection stayed at the value; a tuned row that did not is not valid.
- The fixed-load rows use an open-loop client: one scheduler thread waits on an absolute
  `CLOCK_MONOTONIC` time for each request's due time and one asynchronous sender per
  connection sends it; latency is measured from the due time (no coordinated omission). The
  driver records the scheduler's wake-up lateness and the time from due time to send, and
  waits while another worker holds the machine lock before starting a timed run.
- The memory-limited rows set `DOTNET_GCHeapHardLimit` to the out-of-the-box stock peak
  committed of the same closed-loop row rounded up to 16 MB, and count first-chance
  out-of-memory exceptions and requests made while the server was gone.

## The heap-limit dump failure (fixed)

Under `DOTNET_GCHeapHardLimit` the server answered `/ctl/dump` with HTTP 500 after the measured
window: the dump built the full per-GC and request-level derivation (tens of megabytes) on a
heap the limit had left little room in, and it ran out. Throughput and latency were clean (no
client errors), but the server statistics were missing. Nine such `stock-lim` records are kept
under `artifacts/arena/bench3/invalid-dump-under-limit/`, and the server now answers a compact
dump (the scalars, GC configuration, budget samples, arena and site counters the campaign reads,
`"compact": true`) whenever a hard limit is set, falling back to it after a forced collection if
the full dump throws an out-of-memory exception. Verified at the affected limits in both GC modes
and on an unlimited run; the nine rows are re-measured.

## Harness corrections after the first heap-limit rows

- The server allocated its full catalogues (72 MB of per-GC records plus 72 MB of request
  latencies) even under `GCHeapHardLimit`, so the harness itself consumed most of every limited
  row's limit. Under a hard limit it now sizes them for the window (`instrCaps` in the dump), and
  an out-of-memory in the GC sentinel's `GC.GetGCMemoryInfo` (which aborted the process silently)
  is a missed sample. Every `*-lim` record measured before that change (commit `22abc84`) is kept
  under `artifacts/arena/bench3/invalid-limit-harness/` and is re-measured.
- The limits had been derived from the unlimited stock peak committed, which included those
  catalogues. They are re-derived from `stock-base` rows: stock run with a huge (16 GB),
  non-binding `GCHeapHardLimit`, which selects the same small catalogues a limited run uses, so
  their peak committed is stock's own. `limits.json` records each row's stock peak and new limit.
- The open-loop sender built every request as a GET with a body, so every ingest row at 50 %/75 %
  before commit `3add0291` was answered 405. Those records are kept under
  `artifacts/arena/bench3/invalid-ingest-get/` and are re-measured.

## Inert path after the fix

The fixes worker added root `asp-fixsite-33e5d3b7fb4` (`@Commit 33e5d3b7fb4`) and measured the two
shapes whose `ArenaScope.Open` call site allocates below the 32 KB back-off threshold, fortunes
(11 KB per request) and ingest (21 KB), in both GC modes at 64 and 256 in flight, three repetitions,
out of the box and under the re-derived heap limits (24 `on-fixsite` and 24 `on-fixsite-lim` records).
The runtime reports `siteBackoff=present`; the dump's counters 100-104 show the site inert
(`sitesInert_102 = 1`, about 1.4-1.5 M inert enters, one probe enter per 1,024, and the number of
scopes actually opened equal to the probes). Eighteen `recheck-*` records (six rows, three
repetitions) re-measure earlier low-limit/stock rows. These are not campaign configurations, so they
are excluded from the tables (their row keys would otherwise merge with a campaign row) and are
included in the export `bench3-runs.json`, with their site counters.

## Still to measure

Every stock, tuned and limited-stock row; the `ref` (`57612b33a23`) scoped rows as the
"before"; then the fixes root (`b6187706620`) as `on-fix` (default 32 KB call-site back-off)
and `on-fix-nobackoff` (`DOTNET_GCArenaSiteBackoffBytes=0`), in the closed-loop, fixed-load
and memory-limited runs, with site counters 100-104 showing which shapes went inert.
