# Arena safe reset: poison mode, stress matrix, misuse tests

Branch `t3/arena-poison-stress`, from `80d3d5383c1` (arena-spike). Linux x64, workstation
non-concurrent GC, regions. Release and Checked runtimes built from this branch. Mode names:
`U X` = `DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1` (unsafe reuse),
`S` = `U X` + `DOTNET_GCArenaSafeReset=1`, `O` = `S` + `DOTNET_GCArenaVerifyClose=1` (oracle),
`P` = `S` + `DOTNET_GCArenaPoisonReset=2`. Test letters: D = ArenaReuse, F = ArenaEscape,
C = ArenaCloseCheck, W = ArenaWork, M = ArenaMisuse.

Outcome: **no use of reset memory was found.** No cell printed `ARENA SAFE RESET MISS`,
`ARENA CONTRACT VIOLATION` or `ARENA USE AFTER RESET` outside the deliberate unsafe runs (Q2), and
no assert or crash. One cell family fails (F-ACCT) for a reason that reproduces with arenas off.

## Failures

| id | repro (Checked) | what it shows | state |
|---|---|---|---|
| F-ACCT | `DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCStress=0x3 corerun ArenaReuse.dll --stress --div 1000 --only accounting` | `FAIL: accounting: round 0: GetAllocatedBytesForCurrentThread grew by 183072 across the scope` (limit 64 KB, about 7 KB allocated). Same failure with no arena switch at all, so GCStress=0x3 inflates the per-thread allocated-bytes count; not an arena bug. The three gcs3 D cells stop at this sub-test; the sub-tests after it (enter-clear, idle-release, count-mode) were run alone with `--only` in S, O and P and pass. | open, test left as is |
| P-COMMIT | D under `P` (first poison version, Release) | Every fresh cached region inherited the old region's full commit and mode 2 decommitted behind the GC's books: after about 3,700 resets `get_free_region` failed, scopes ran without a region and spilled (`FAIL: reuse: counter 34 grew by 6234`). Detector bug, not a runtime bug. | fixed: commit only what was handed out, decommit through `decommit_heap_segment_pages_worker`, cap quarantined bytes, evict early when out of regions |
| P-BOOKS | every Q2 run on Checked (first poison version) | `ASSERT FAILED committed_by_oh[oh] == compute_committed_bytes_per_heap` (diagnostics.cpp): quarantined regions were counted only while an arena state was busy. Detector bug. | fixed: `arena_any_busy_p` is true while the quarantine is not empty |
| T-POISON | `S`+`P` `corerun ArenaReuse.dll` (no `--stress`) | `FAIL: enter-clear: an enter after the first cleared 4194240 bytes`: poison mode caches a fresh (possibly dirty) region instead of the reused one, so that cost expectation does not apply. | test: check skipped when `DOTNET_GCArenaPoisonReset` is set |
| T-SPILL | gcs3 D (`--stress`) | `gc-mid-scope: the gen2 GC in the scope did not fold it (counter 8)`: GCStress=0x3 makes every stress GC a blocking gen2 GC (`GCHeap::StressHeap`), which spills the scope before its first allocation (0 regions folded). | test: under `--stress` the scope must still not be reset (counter 32) |
| T-GEN0 | gcs3 F (`--stress`) | `gen0-object: the holder is not in gen0`: precondition; stress GCs promote it. | test: precondition skipped under `--stress` |
| T-KEEP | gcs3 C (`--stress --div 1000`) | `threads: no scope kept a reference`: 2 scopes per thread at 5% keep rate. | test: the last scope keeps if none did |
| T-ORACLE | gcs3 D `O` (`--stress`) | `verify-close: counter 13 did not grow`: under safe reset the oracle runs only on resetting closes, and no scope resets under GCStress=0x3. | test: check skipped under `--stress` with safe reset |

Logs of the superseded runs are kept next to the cell logs (`*.before-fix.log`,
`*.before-test-fix.log`, `*.timeout-div1000.log`) under `artifacts/arena/stress/cells/Checked/`.

## Q1: builds and default runs

Release and Checked `clr.runtime+clr.corelib` builds exit 0. D, F and C under `S`, with
`GCArenaPoisonReset` unset, exit 100 on both (final binaries).

## Q2: the detector detects (`U X` + `DOTNET_GCArenaPoisonReset=2`)

Each `--violate <kind>` now uses the escaped object after the close: it reads it (checking its
contents) and writes it through the path it escaped by (stack local, weak handle target, static,
thread static slot, cctor static, `lock` on the outside object whose sync block holds the scope's
lock object, the caught exception, the pooled array). The sync block kind keeps no reference the
test can read; its use is a blocking GC, which reads the object through the sync block table.

| kind | Release | Checked |
|---|---|---|
| stack, handle, static, syncblock, threadstatic, cctor, lock, exception, arraypool | 9/9 die (exit 134) with one `ARENA USE AFTER RESET` line each | 9/9 die (exit 134) with one `ARENA USE AFTER RESET` line each |

Example: `ARENA USE AFTER RESET: address 0x7df485800060: the address is in a quarantined region of a
reset scope. Region [0x7df485800000, 0x7df485c00000), objects up to 0x7df485800088, quarantine slot
1 of 4096, reset by OS thread 2162505 at reset #2 (that thread's reset #2); faulting OS thread
2162505; poison mode 2` (syncblock: the fault is in the GC's sync block scan).

## Q3: the same nine under `S` + poison mode 2

All nine exit 100 on Release and on Checked, print `USED <kind> ok=True` and `FOLDED`, and print no
report.

## Q4: stress matrix (Checked)

Each cell: `S / O / P`. `pass` = exit 100 and none of `ARENA SAFE RESET MISS`,
`ARENA CONTRACT VIOLATION`, `ARENA USE AFTER RESET`, `ASSERT FAILED`, `Fatal error`, crash.

| stress setting | D | F | C | W-alloc | W-json | W-text | W-compute | W-framework | W-leaky |
|---|---|---|---|---|---|---|---|---|---|
| none (default run) | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| TieredCompilation=0 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| TieredPGO=0 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| JitMinOpts=1 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| OSR forced early | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| JitStress=1 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| JitStress=2 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| JitStressRegs=0x9 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| ReadyToRun=0 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| R2R CoreLib (crossgen2) | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| HeapVerify=1 | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| GCStress=0x3 | F-ACCT / F-ACCT / F-ACCT | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |
| GCStress=0xC | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass | pass / pass / pass |

Cuts (every row except the default one runs with `--stress`):

| row | D, F, C | W (`--mode scope`) |
|---|---|---|
| default | full | 100 iterations, 20 warm-up, 12 threads |
| tiering, JIT stress, R2R rows | `--div 5` (long loops / 5) | 100 iterations, 20 warm-up, 12 threads |
| HeapVerify=1 | `--div 10` | 40 iterations, 10 warm-up, 12 threads |
| GCStress=0x3 | `--div 1000`, every fixed-size loop scaled too, `GCArenaMaxSize=0x100000` | 6 iterations, 2 warm-up, 2 threads (W-alloc and W-json `S`: 20, 5, 4); 12 threads do not fit: every allocation is a full GC, a cell takes 3 to 7 minutes |
| GCStress=0xC | `--div 1000`, `GCArenaMaxSize=0x800000` | 10 iterations, 2 warm-up, 12 threads |

Settings: OSR row = `TC_QuickJitForLoops=1 OSR_HitLimit=1 TC_OnStackReplacement_InitialCounter=1`;
`JitStressRegs=0x9` = limit to callee-saved registers plus reversed caller/callee preference.
A precompiled CoreLib could be obtained: the Checked IL CoreLib compiled with the build's
crossgen2 (`crossgen2 IL/System.Private.CoreLib.dll -O --targetos:linux --targetarch:x64`); the
other rows use the IL CoreLib (the rest of the framework is R2R as shipped in Core_Root).

What the GC stress rows exercise: under GCStress=0x3 every stress GC is a blocking gen2 GC, so
nearly every scope spills before its close and almost nothing resets (D: 0 close checks); the row
tests fold/spill paths, not reset. GCStress=0xC (90% gen0 GCs at each JIT'd instruction) leaves
scopes in place and resets them (D under `P`: 83 checked closes reset, all clean).

## Q5: misuse and interactions (ArenaMisuse.cs)

Run under `O` and `P`, Release and Checked. Each case reads back what stays reachable right after
the close, after 1,000 more scopes and after a blocking compacting GC, then checks that allocation
and `GC.Collect()` still work. Outcome counters: reset (32), fold(escape) (42), fold(close-check)
(47), fold(escape-at-gc) (46), regions-folded-at-exit (6), spill(gc) (8), inert (3).

| case | outcome (identical in all four runs) | Release O | Release P | Checked O | Checked P |
|---|---|---|---|---|---|
| exit-without-enter | noop | pass | pass | pass | pass |
| double-exit | reset x1, entered=True, value=2 | pass | pass | pass | pass |
| nested-1000 | fold(close-check) x1, regions-folded-at-exit 1, inert x999, enters-true=1 | pass | pass | pass | pass |
| exception-no-exit | fold(escape-at-gc) x1, spill(gc) 1, inert x10, entered=True, open-after-throw=True, open-after-more-scopes=True, later-ok=True;left-open-closed-by-runner | pass | pass | pass | pass |
| thread-ends-open | regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| exit-other-thread | fold(escape) x1, regions-folded-at-exit 1, entered=True, A-still-open-after-B-exit=True, B-open=False | pass | pass | pass | pass |
| enter-in-finalizer | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| enter-in-cctor | fold(escape) x1, regions-folded-at-exit 1, entered=True, first-read-ok=True | pass | pass | pass | pass |
| enter-in-lock | reset x1, entered=True | pass | pass | pass | pass |
| enter-with-stackalloc | reset x1, entered=True | pass | pass | pass | pass |
| hint-0 | reset x1, entered=True | pass | pass | pass | pass |
| hint-1 | reset x1, entered=True | pass | pass | pass | pass |
| hint-cap | reset x1, entered=True | pass | pass | pass | pass |
| hint-cap+1 | reset x1, entered=True | pass | pass | pass | pass |
| hint-max | reset x1, entered=True | pass | pass | pass | pass |
| gc-collect-2-compacting | spill(gc) 1, entered=True | pass | pass | pass | pass |
| nogc-region | noop, entered=True, started=True | pass | pass | pass | pass |
| loh | fold(escape) x1, regions-folded-at-exit 1, entered=True, gen=2 | pass | pass | pass | pass |
| pinned-array | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| uninitialized-array | fold(close-check) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| finalizable | fold(escape) x1, regions-folded-at-exit 1, entered=True, finalized=True, payload-ok=True | pass | pass | pass | pass |
| fixed | fold(close-check) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| pinned-gchandle | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| weak-handles | fold(escape) x1, regions-folded-at-exit 1, entered=True, targets-right-after=True | pass | pass | pass | pass |
| dependent-handle | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| conditional-weak-table | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| hashcode | reset x1, entered=True | pass | pass | pass | pass |
| monitor | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| string-intern | fold(escape) x1, regions-folded-at-exit 1, entered=True, scope-string-interned=True | pass | pass | pass | pass |
| thread-start | reset x1000, fold(escape) x1, regions-folded-at-exit 1, entered=True, thread-read-ok=True | pass | pass | pass | pass |
| threadlocal | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| asynclocal | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |
| static-event | fold(escape) x1, regions-folded-at-exit 1, entered=True | pass | pass | pass | pass |

Notes: `exception-no-exit` leaves the scope open; the next ten enters are inert and their
callers do not exit, so the scope stays open until a GC folds it (the runner then closes it).
`exit-other-thread`: an exit on a thread with no scope does nothing; the scope stays open on its own
thread. `nogc-region`: the no-GC region starts inside the scope and the scope closes with nothing
to fold or reset. Every hint value, including `nuint.MaxValue`, is accepted and clamped.

## Q6: repo smoke (src/tests/GC, 112 tests, Checked runtime)

| run | pass | fail | differs from base runs |
|---|---|---|---|
| every switch off | 112 | 0 | none |
| `U X S` set, no scope opened | 112 | 0 | none |

Base runs `base-run1..3`: 112/112. `diff-smoke.sh` reports no regression for either run.

## The poison mode

- `DOTNET_GCArenaPoisonReset=1|2`, `DOTNET_GCArenaPoisonQuarantine` (regions, default 4096); off by
  default, and with it off no code path changes. Only with reuse at close (`U X`).
- At every reset (`arena_reset_scope`, allocation.cpp) each region of the scope goes into a FIFO
  ring (`arena_quarantine_region`) instead of the cache or the free list; a fresh region from the
  free list is cached in its place so the next enter still takes the lock-free path
  (`arena_cache_fresh_region`). The lock-free reset is not used in poison mode.
- Mode 1 fills the objects (header words included) with a word pointing into a reserved, never
  committed range (one 64 KB span per ring slot), so using it as a pointer or method table faults
  and names the slot. Mode 2 decommits the region (the GC's books through
  `decommit_heap_segment_pages_worker`, the first page directly), so any read or write faults.
- A region leaves the ring for the free list after 4096 later quarantined regions, earlier if the
  ring holds more than 2 GB committed or the GC has no free region left.
- Fault report: the PAL SIGSEGV handler (`pal/src/exception/signal.cpp`) calls a hook the EE sets
  from `WriteBarrierParameters::arena_poison_fault` (gcenv.ee.cpp); `gc_heap::arena_poison_fault`
  prints `ARENA USE AFTER RESET` (address, region, objects end, slot, resetting thread and reset
  number, faulting thread) and the PAL aborts. Works for faults in JIT'd code, helpers and the GC.

What it cannot detect: a use after the region left the quarantine; in mode 1, reads of
non-reference fields (they return poison words) and writes (they succeed); a stale reference that
is held but never dereferenced (an ephemeral GC never traces into the quarantined, gen2-encoded
region; a gen2 GC or heap verification does, and then reports it); anything about folds (missing
cards); the lock-free reset path and in-place region reuse, which poison mode replaces. Linux only;
the report is printed from a signal handler with `fprintf`.

## Test switches

`--stress` (D, F, C; accepted by W, which has no reset expectation) keeps every must-fold, data and
safety check and relaxes only must-reset expectations: reset counts, cached regions, lock-free
enters, regions acquired, slow-path allocations, no GC during reuse, which check folded. A scope
that must fold must still not be reset. `--div <n>` divides the long loop counts.
