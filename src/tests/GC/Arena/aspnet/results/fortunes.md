# Why arena scopes lose on the fortunes shape (t3/arena-fortunes, 2026-12-13)

Investigation only: no product code changed. Measurements on the bench2 runtime
`57612b33a2311b28ee061c6d1ae54bf33791fff1` (`@Commit` checked, symbols from the
matching `libcoreclr.so.dbg`, build ID `739a688473edf87670e796f382b4557d1f2a5b50`)
against stock `6d574553e55`, with the client `76e3c03e6b29`. Every machine step went
through `artifacts/arena/with-build-lock.sh`, exclusively, one run per lock. The
machine has an intermittent faulty memory cell; every odd run was repeated, and the
numbers below are medians of 2-4 repetitions (per-run data in `fortunes-runs.json`).

Harness: `measure/fortunes.py` (this directory). It runs the bench2 fortunes endpoint
through the client, records the whole server dump including the 576-era arena counters
(ids 72-87: GCs for a region, regions kept, sparse folds and their compactions), the
server's own CPU per request, and per-run `perf record -g` or `perf stat` data.

## 0. The benchmark's "fixed" gen0 budget is not fixed

`final.py`'s `gen0_env` sets `DOTNET_GCgen0MaxBudget`. The runtime key is
`GCGen0MaxBudget` (`src/coreclr/gc/gcconfig.h`), and on Linux the lookup is
case-sensitive: every `stock-gen0`/`probe` row of bench2 ran with **min = probed
budget, max = 200 MB** (the default; read back from `GC.GetConfigurationVariables`
in every dump), not with a fixed budget. With the correctly spelled
`DOTNET_GCGen0MaxBudget`, min = max and the budget is really fixed. This matters:
the scoped and stock runs interact with the *adaptive* gen0 budget in opposite ways
(§2), and that interaction is most of the server-GC loss. The memory match itself
(the probe) is unaffected (it matched peak RSS), but what it matched was two
different budget behaviours.

## 1. H1 - fixed per-scope cost: confirmed, and it is the whole workstation loss

`perf record -g` of the server during a scoped and a matched-stock fortunes run
(server GC, 64 in flight); shares are of all user samples of that run:

| bucket (symbols) | scopes on, svr | scopes on, wks |
|---|--:|--:|
| close check: `ArenaCloseCheck::CheckAndExit` (roots + stack scan) | 1.8% | 1.8% |
| enter/exit: `GCHeap::EnterArenaScope`, `arena_enter/exit`, `try_allocate_more_space`, allocation helpers | 1.0% | 1.0% |
| reset: `arena_reset_scope`, `memclr`, brick clear | 0.3% | 0.3% |
| **arena machinery, total** | **3.1%** | **3.1%** |
| GC (mark/plan/compact/sweep) | 1.5% | 1.8% |

At the measured CPU of 66.5-68.7 us/request (server's `cpuPerRequestUs`), 3.1% is
**~2.1 us of CPU per request**: ~1.2 us close check, ~0.7 us enter+exit, ~0.2 us
reset. `perf annotate` on `CheckAndExit` puts ~90% of its samples on the 4-words-per-step
scan loop (`mov (%rbx),%r8` / `sub` / `cmp` / `cmov` / `ja` at `0x36996c-0x369a0d`).

The stack the scan reads: sampled with `lldb` (breakpoint at the `RunCheck` call in
`arenaclosecheck.cpp:408`) on a scoped server under load, ten samples:
`stackBase - scanStart = 7344` bytes on every sample (two different thread stacks).
That is 918 words, i.e. roughly 50-70 managed frames of this pipeline. It matches the
microbenchmark curve: ~1.1 us/close at 64 frames, and 576 has the 4-word unrolled
scan but no AVX2 scan and no site frame cache. There were **no stack hits** in the
measured runs (counters 48/49 = 0, 1 hit in 1.38 M closes), so the precise walk never
runs; the conservative scan is the cost.

Instruction counts (`perf stat` on the server as a child, user mode only; per request
estimated over warm-up + measured window, same protocol for every row):

| | stock-gen0 | off-gen0 (same runtime, scopes off) | on |
|---|--:|--:|--:|
| svr, instructions/request | 58,908 | 58,924 | **68,129** (+15.6% vs off) |
| wks, instructions/request | 57,501 | 60,088 | **67,012** (+11.5% vs off) |

So the scopes add ~9,000 instructions per request, of which the scan loop is ~3,000;
the rest is the escape-recording write barrier, the enter/exit QCalls and the reset.
That is consistent with the +2.4-4.2% CPU of `on` against `off` at the same budget
(svr 66.88 -> 69.71 us in the main batch; 62.03 -> 63.50 us in the repeat batch;
wks 67.94 -> 69.97 us and 61.57 -> 63.73 us). Workstation collects *fewer* GCs with
scopes (418 vs 503), which buys back ~1.5 us, so its net loss is 1.5-2%: the pure
scope cost minus a small GC saving.

Verdict: confirmed. The close check is the largest term, but enter/exit/reset together
are another 43% of the arena cost; bounding only the scan would recover at most
~0.5 us/request (0.7%).

## 2. H2 - server GC pause share: confirmed, but not through folds or compactions

Counters, server GC, 64 in flight, 32 MB min budget (the bench2 match), medians:

| | stock-gen0 | off-gen0 | on |
|---|--:|--:|--:|
| req/s | 70,269 | 71,463 | 67,338 |
| CPU us/request | 66.19 | 66.88 | 69.71 |
| gen0 collections (20 s) | 492 | 501 | **626 (+27%)** |
| pause share of wall | 2.39% | 2.38% | **3.17%** |
| pause per collection | 0.97 ms | 0.95 ms | 1.01 ms |
| p99 ms | 2.65 | 2.48 | 2.80 |
| scopes reset | - | - | 99.87% |

* Every fold is a scope open when a GC starts: `regionsFoldedAtGc_8` = 1,779,
  `regionsFoldedAtExit_6` = 0, escape folds 42/46 = 0, close-check folds 47/50 = 0.
* **No compaction is forced by the sparse-fold rule**: `sparseFolds_78` = 1,779
  (every folded region is sparse), but `sparseFoldCompactions_79` = **0** and
  `sparseLeftOlder_80/81` = 0. The rule marks the region and asks the next GC to
  compact; in these runs the folded objects were condemned in the same GC, so no
  heap ever compacted because of them.
* **No GC is started for lack of a region**: `gcsNoRegion_72` = 0,
  `spillsNoRegion_73` = 0. Server keeps only `regionsKept_82 / GCs` = 3.5 free
  regions committed on average (`regionsKeptNow_83` = 3 at the last GC).
* The extra collections are ordinary gen0 budget collections, 1 per 2,150 requests
  against 1 per 2,853 for stock at the same nominal budget.

The cause is the budget *accounting*, not the folds: each ~10 KB scope is charged to
the gen0 figures as its 8 KB first quantum plus a 32 KB arena quantum
(`bytesAllocated/scopesOpened` = 40,949 bytes per scope against 9,960 bytes actually
reclaimed per reset, `bytesReclaimedClose_33/resets`), and the arena allocations are
supposed not to be charged at all ("Arena allocation is not charged to the gen0
budget", `arena_try_allocate`). With an adaptive budget the scoped run lands in a
state where it collects 27% more often; with min = max = 32 MB the same scopes
collect **52**, ten times fewer than stock's 493. The budget path, not the work,
decides the number:

| min budget (max 200 MB, the bench2 env) | 16 MB | 32 MB | 64 MB |
|---|--:|--:|--:|
| scopes on: gen0 collections | 106 | **626** | 26 |
| scopes off: gen0 collections | 993 | 501 | 245 |

At 16 and 64 MB the scoped run collects only from allocation outside the scopes
(~1.2 KB/request) and the reset budget; at 32 MB, the exact budget the RSS probe
picked for fortunes, it collects from the inflated arena charges too. That
non-monotonicity is a prototype bug in the interaction between the arena's gen0
bookkeeping and the adaptive budget, and it is what bench2 measured.

With a genuinely fixed budget (`DOTNET_GCGen0MaxBudget`) and a fair memory match
(on-fixed32 has 234 MB peak RSS; stock at a fixed 64 MB has 225 MB):

| | stock fixed 64 MB | on fixed 32 MB |
|---|--:|--:|
| req/s | 70,050 | 69,411 |
| CPU us/request | 65.97 | 67.20 |
| gen0 collections | 240 | 52 |
| pause share | 1.17% | **0.23%** |
| p99 ms | 2.76 | 2.67 |
| peak RSS MB | 224.8 | 234.5 |

Scopes still lose ~0.9% of throughput (the ~2 us CPU) but they *do* buy pause and p99
here; the 3.4-4.1% of bench2 is ~1% scope CPU + ~2.5% this adaptive-budget storm.

## 3. H3 - memory: real, but it is arena regions outside GC accounting

With scopes on, each thread's reset scope keeps its region cached
(`arena->cached`, released only at a gen2 GC or a GC at which the thread did not
enter). Those regions are on no generation list, so `GC.GetGCMemoryInfo` (and thus
`peakCommittedBytes`) does not see them. Measured gaps committed -> peak RSS:

| | committed MB | peak RSS MB | gap |
|---|--:|--:|--:|
| wks stock-gen0 | 180.7 | 185.7 | 5.0 |
| wks on | 176.7 | 197.8 | **21.1** |
| svr stock-gen0 | 181.9 | 188.8 | 6.9 |
| svr on | 167.3 | 184.2 | **16.9** |

The ~12-16 MB is the cached regions (workstation has more threads, hence more cached
regions). It does not shrink the effective gen0 budget: with a fixed 32 MB budget the
scopes collect 52 times, not more, and arena bytes are not charged to
`dd_new_allocation` (`arena_try_allocate`). It does explain why `on` uses ~10-12 MB
more RSS than *default-budget* stock, and why the bench2 RSS match moved stock to
32 MB. (That match also hides a second effect: at `on-fixed32` the scopes' fewer GCs
let gen0 bank 45 MB more, which the RSS probe would match with a ~64-96 MB stock
budget.)

Verdict: the memory is real and invisible to GC counters, but it is not the cause of
the loss.

## 4. H4 - cost outside the scope: real but small

Scopes on raise instructions/request by 15.6% (svr) and 11.5% (wks) against the same
runtime with scopes off (§1), so the escape-recording write barrier and the always-on
arena code are measurable. But the feature flag off (`off-gen0`) is within noise of
stock in both batches (58,924 vs 58,908 instructions; CPU 62.03-66.88 vs
61.81-66.19 us), so there is no large always-on tax; the 3-4% "when enabled" figure
is the per-scope work, not a flat barrier cost. `JIT_CheckedWriteBarrier` is 0.4% of
the scoped profile.

## 5. Main cause

At 10.9 KB per request the scope's fixed cost - ~2.1 us of CPU per request (close
check's 7.3 KB conservative stack scan ~1.2 us, enter/exit ~0.7 us, reset ~0.2 us;
+9,000 instructions) - is several times the gen0 work it removes, while on server GC
the arena's gen0 bookkeeping (40.9 KB charged per 10.0 KB scope) drives the adaptive
budget to 27% more gen0 collections at the memory-matched setting, adding ~0.8 points
of pause share and 6-18% worse p99 (bench2). Workstation sees the same scope cost with
fewer GCs, hence the smaller 1.5-2% loss. Larger shapes (52 KB api, 145 KB heavy)
clear the break-even because their GC work per request exceeds the fixed ~2 us.

Break-even from these numbers: GC work per request is ~0.2-1.0 us for fortunes at the
matched budget, ~2.7 us for the 52 KB api and tens of us for heavy; the fixed scope
cost is ~2 us. A scope has to remove more than ~2 us of GC work to pay.

## 6. Fix proposal

**(a) Do not open scopes for small work: per-site size back-off (primary).**
The prototype already has a per-site enter back-off for sites that fold
(`GCArenaEnterBackoff`). Extend the same site record with the bytes the site's last
window of scopes allocated (`counter 4` delta / closes is already the average size,
40.9 KB here) and make the enter inert when the site's average used bytes is below a
threshold (32 KB is a safe start: it is above fortunes' 10.0 KB used and below api's
~45 KB). Sites never pay a close check until a probe scope shows the size has grown.
Expected: fortunes returns to `off`/stock (+1.5-4.2% server, +1.5-2.7% workstation;
i.e. removes the 3.1% arena CPU and the 27% GC storm), api/ingest/heavy unchanged
because their scopes exceed the threshold. This is the only fix that removes the
fixed cost rather than trimming it.

**(b) Charge the gen0 budget by used bytes and fix the harness key.** At close, do
not leave the 32 KB quantum charge in `allocated_since_last_gc`/`dd_new_allocation`
for a scope that resets (the 10 KB scope currently looks like 41 KB of allocation to
the budget controller). With that, the scoped run's gen0 frequency should follow the
allocation it actually does. Also correct `gen0_env` in `measure/final.py` to
`DOTNET_GCGen0MaxBudget` so `stock-gen0` really fixes the budget. Expected on server:
removes the ~2.5% extra-collection part and the 6-18% p99 tail; verify with
`stock-fixed32`/`on-fixed32` (the numbers above) and per-GC counts (626 -> ~52 at
min 32 if the accounting, not the adaptive heuristic, is the trigger).

**(c) Trim the close check.** 576 scans with a 4-word loop and no site frame cache;
the later arena-cleanup line has an AVX2 16-word scan and a per-site frame cache
(`vm/arenaclosecheck.cpp`). The scan is ~90% of `CheckAndExit` samples and has no
hits here, so AVX2 is the part that helps: expected ~0.2-0.4 us/request (0.3-0.6%).
Verify with a profile of `CheckAndExit` per request and a repeated fortunes run; do
not expect it to close a 3% gap on its own.

Expected total for the fortunes shape: (a) + (b) recover the 3.4-4.1% server and
1.5-2% workstation losses and the p99 tail; (c) is a small extra. The larger shapes
must be re-run unchanged.

## 7. How to verify

```bash
LOCK=artifacts/arena/with-build-lock.sh
python3 measure/fortunes.py run --flavours svr-bgc,wks-bgc \
  --configs stock-gen0,off-gen0,on --reps 3
python3 measure/fortunes.py counters
# fixed-budget control (correct key: the harness' DOTNET_GCgen0MaxBudget is not read)
python3 measure/fortunes.py run --flavours svr-bgc \
  --configs stock-fixed32,on-fixed32 --reps 3
# profiles (perf record -g) and the scan span (lldb)
python3 measure/fortunes.py run --flavours svr-bgc --configs stock-gen0,on \
  --reps 1 --profile --tag prof
python3 measure/fortunes.py stack --flavours svr-bgc --concs 64
```

Acceptance for a fixed runtime: `on` within 0.5% of `off-gen0` on fortunes for both
GC flavours at the same budget; gen0 collections with `on` no more than `off`; the
`heavy`/`api` rows unchanged; `checkNanos` (counter 54 on branches that have it) or
the `CheckAndExit` profile share not higher than this build.
