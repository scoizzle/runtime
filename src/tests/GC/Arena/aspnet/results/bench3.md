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

## Still to measure

Every stock, tuned and limited-stock row; the `ref` (`57612b33a23`) scoped rows as the
"before"; then the fixes root (`b6187706620`) as `on-fix` (default 32 KB call-site back-off)
and `on-fix-nobackoff` (`DOTNET_GCArenaSiteBackoffBytes=0`), in the closed-loop, fixed-load
and memory-limited runs, with site counters 100-104 showing which shapes went inert.
