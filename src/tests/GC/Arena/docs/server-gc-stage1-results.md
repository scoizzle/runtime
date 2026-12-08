# Arena scopes under server GC, stage 1: results

Stage 1 of `server-gc-design.md`: arena scopes with safe reset under server GC with background GC off (`DOTNET_gcServer=1 DOTNET_gcConcurrent=0`). Branch `t3/arena-server-gc-stage1`, base `f1eeae74070` (`arena-spike`). Every result here is **Reported** (the worker's own run). Raw logs are under `artifacts/arena/server-gc/` in the worker's checkout.

Shorthand as in `TESTING.md`: W = workstation non-concurrent, SV = server non-concurrent, U X S = safe reset, V1/V2 = `GCArenaVerifyClose`, R/K = Release/Checked. D/F/C/T = `ArenaReuse`/`ArenaEscape`/`ArenaCloseCheck`/`ArenaRouting`.

## What changed

| Piece | Change |
|---|---|
| Build | `ARENA_SCOPES` is defined for `USE_REGIONS`, with or without `MULTIPLE_HEAPS` |
| Per-thread state | Server GC keeps the alloc heap in `gc_reserved_1`. A context with arena state stores the state's address there with bit 0 set, and the alloc heap moves into the state's first field. `alloc_context::get_alloc_heap`/`set_alloc_heap` (`gc.h`) follow the tag. No interface or cDAC change |
| Owning heap | `arena_state::heap`. It is fixed when a scope starts without a cached region (the context's alloc heap, chosen as a first allocation would choose it), and kept while the state holds a cached region. Regions come from that heap's free list, fold into that heap's gen0 and budget, and are changed under that heap's `more_space_lock_soh` (`arena_lock_heap` retries if the state was re-homed while waiting) |
| Balancing | `allocate_more_space` sends an active, non-diverting scope's slow path to `arena->heap` without `balance_heaps`. `try_allocate_more_space` returns `retry` if the state was re-homed meanwhile |
| Open list | `arena_list_lock`, a dedicated spin lock under server GC (workstation keeps `more_space_lock_soh`). `GetTotalBytesInUse` takes it |
| Lock order | Never two allocation locks at once. At thread death the parked gen0 quantum is retired under its own heap's lock before the arena heap's lock is taken. The oracle and pacing drop the allocation lock before suspending the EE or starting a GC (server GC never holds an allocation lock across a GC) |
| Context fixing | Arena quanta are fixed by `GCHeap::FixAllocContext` on the heap of the quantum, which is the arena's heap. Each heap fixes only the parked quanta in its own regions. The owner's `alloc_bytes` correction is deferred (`pending_alloc_bytes`) and applied in the joined section (`arena_on_gc_start`) or by the oracle, because two GC threads could otherwise update one context at once |
| Mark and relocate | `arena_walk_objects` is per heap: each GC thread walks only the arenas of its own heap, so every slot is visited once. It passes the card-marking-stealing argument (`__this`). Checked builds record the GC index per state and phase and abort with `ARENA WALK TWICE` if a state is walked twice in one GC |
| Fold, release, cached regions | Per heap, with Checked asserts that a region's heap is the heap it folds into or is returned to |
| Committed accounting | `arena_accumulate_committed_bytes` counts only the calling heap's states |
| Heap count change | `arena_rehome` (called from `change_heap_count` after the contexts are fixed and before free lists move) moves every state on a retiring heap, with its open and cached regions, to `heap_number % new_n_heaps` (`set_heap_for_contained_basic_regions`, Debug per-heap committed bytes moved too). Counted in the new counter 15 |
| Pacing | Server GC: starts `GarbageCollectGeneration(0)` directly, without the allocation lock |
| Totals | `GetTotalAllocatedBytes`'s server branch adds `arena_unlocked_alloc_bytes` |
| Oracle | `arena_check_strict` scans roots once per heap number (`thread_number` 0 to n_heaps-1), so threads homed on every heap are seen. `arena_check_contract` walks every heap's generations. The oracle suspends and restarts with every heap's `gc_done` event, and fixes and repairs every heap's contexts. Stack-root messages name the heap scan that found the root |
| Tests | D, F, C, T, `ArenaPlumbing` and the red team no longer skip under server GC. New `ArenaHeapCount.cs` (G6). `run_matrix.py`: configs V1 to V4 and `--safety --server` |

Size: `git diff --stat f1eeae74070 -- src/coreclr`: 6 files, +631 / −90 (the study estimated about +600 / −150). Nothing outside `src/coreclr/gc` changed.

## Where the code differed from the study

1. **No new `gc_alloc_context` field.** The study proposed adding one. Tagging `gc_reserved_1` and moving the alloc heap into the state needs no GC/EE interface change and no NativeAOT buffer-size change. The cost is that `get_alloc_heap` tests a bit.
2. **The oracle needed one more fix the study did not foresee.** Under server GC, `GcScanRoots` with `condemned == max_gen` also enumerates the statics' pinned holder arrays (`MarkShouldCompeteForStatics`), and `SystemDomain::EnumAllStaticGCRefs` asserts it runs on a GC thread. The first Checked V1 and V2 runs aborted there (all 3 V1 programs and 7 of 9 V2 bodies; Release does not assert). The oracle now passes `condemned = max_generation - 1` under server GC. The condemned generation has no other use in `GcScanRoots`, and those arrays are pinned-heap objects that `arena_check_contract` already walks, as in workstation GC, whose `GcScanRoots` never enumerates them.
3. **The fold charges one heap's budget, so a single thread under server GC can allocate up to the rest of the total gen0 budget before the next GC.** `ArenaRouting accounting` asserted a gen0 GC within 4 MB after a 32 MB fold. Under SV it saw none within 5–67 MB, for every heap count, because ordinary allocation is balanced to the heaps with budget left. This is the expected server-GC behaviour (§6 of the study). The check now counts GCs from before the exit (a paced GC at close counts) and, under server GC only, bounds the allocation by the remaining total budget (`GC.GetGenerationBudget(0)` minus the fold) plus 4 MB. The workstation bound is unchanged, 4 MB.
4. **The oracle reads the closing thread's home heap through the EE as before.** A thread with no home heap yet is scanned as heap 0. That is the GC's own rule (`IsThreadUsingAllocationContextHeap`).
5. **Re-homing is cheap but rare.** DATAS changed the heap count 2–3 times in each 90 s G6 run. With scopes at rest it mostly grows; shrinks (which re-home) happened once per run.

## Results

Builds: Release and Checked `clr.runtime+clr.corelib`, exit 0.

### Correctness (G2 to G6)

| Set | Runs | Result |
|---|---|---|
| G2, W U X S: D, F, C; W U: T. R and K | 8 | all exit 100 |
| G2, red team (78 attacks), W U X S, R | 1 | 72 held (69 held, 3 reset correctly), 6 broken: `store-cpblk-gen0`, `xthread-stack-read`, `audit-cpblk-finalizable`, `audit-memorycopy-pinned`, `audit-cpblk-other-thread-dest`, `audit-cpblk-loh` (the known six; the program exits 1 when any attack breaks) |
| G3, SV U X S: D, F, C; SV U: T; plus T under SV U X S (prints `SKIP reuse-mode` by design, as under W). For each of `GCHeapCount` unset, 1, 2, `c` and `GCDynamicAdaptationMode` 0 and 1. R and K | 60 | all exit 100 |
| G3, the same (D, F, C, T) with `HeapVerify=1`, K | 24 | all exit 100 |
| G4, SV U X S V1: D, F, C, and the nine `--violate` kinds. DATAS default, and `GCHeapCount=c GCDynamicAdaptationMode=0`. R and K | 48 | D, F, C exit 100; all 36 `--violate` runs print `FOLDED`; no `ARENA SAFE RESET MISS` or `ARENA CONTRACT VIOLATION` anywhere |
| G4, SV U X S V2, K: six bodies at 12 threads × 1,000, and json, framework, leaky with `--cold --fresh-seeds`. DATAS default and 12 fixed heaps | 18 | all exit 100; counters 52 and 53 are 0 in every run (for example json at 12 heaps: 12,000 closes, 12,000 oracle checks, 12,000 resets) |
| G4, the oracle catches a miss: red team `xthread-stack-read`, SV U X S V1 | 6 (DATAS, R) + 20 (12 heaps, R) + 20 (12 heaps, K) | every run aborts (134) with `ARENA SAFE RESET MISS stack`. The message names the heap scan that found the reader's root. With DATAS the process had one heap (`scan 0 of 1`). With 12 heaps the reader was homed on heap 0 in 38 runs and on heaps 7 and 2 in two Checked runs (`home heap scan 7 of 12`, `home heap scan 2 of 12`). Before the fix those two would have been invisible to the oracle |
| G5, red team, SV U X S, R and K | 2 | verdicts identical to workstation, attack for attack: 72 held, the same 6 broken |
| G6, `ArenaHeapCount` (below), 90 s, V1, V2, and `HeapVerify=1`, R and K | 6 | all exit 100; oracle clean (V1 no abort, V2 counters 37, 52, 53 all 0) |

**G6 test.** `ArenaHeapCount.cs`: 12 threads open and close sized scopes (1 in 64 held open 2 ms across other threads' GCs, 1 in 100 escaping into an older array, re-checked at every phase change and at the end) under load that alternates between high (4 s) and low (8 s). The heap count comes from the GC's own `GCGlobalHeapHistory` events (`NumHeaps`). The test fails if the count never changed.

| Run | Heap count history | Changes | Re-homed states (counter 15) | Scopes | Resets |
|---|---|--:|--:|--:|--:|
| R V1 | 1→2→7→12 | 3 | 0 | 771,131 | 763,358 |
| R V2 | 1→4→3 | 2 | 4 | 25,278 | 24,909 |
| R HeapVerify | 1→3→2 | 2 | 4 | 24,712 | 24,340 |
| K V1 | 1→2→7→12 | 3 | 0 | 449,069 | 444,557 |
| K V2 | 1→5→4 | 2 | 4 | 23,726 | 23,386 |
| K HeapVerify | 1→5→4 | 2 | 2 | 23,941 | 23,608 |

### Repo GC tests (G7)

`src/tests/GC`, priority 0, 112 tests, SV, Checked: base runtime (`6d574553e55`), this branch with no switch, this branch with U X S. Each: 111 pass, 1 fail. The failing test is the same in all three, `GC/API/GC/GetConfigurationVariables`, with the same assertion on the base runtime: `dynamic_heap_count_data.new_n_heaps != old_n_heaps` (`dynamic_heap_count.cpp:1029`). **No test passes on the base and fails on this branch.**

### Measurements (G8)

**ArenaWork**, 12 threads, warm-up 200, hint 131072, Release, median of 3 (min–max for iterations/s). Each run held the lock alone. framework = `--fw-parts all-regex-instance,regex-static` (every part but the two Regex parts).

| body | config | iterations/s | p99 µs | p99.9 µs | % iterations with a GC | pause share % | peak RSS MB | % scopes reset | gen0/gen1/gen2 |
|---|---|--:|--:|--:|--:|--:|--:|--:|--:|
| alloc | SV, no scopes | 86,060 (85,713–88,370) | 1,937 | 6,076 | 3.73 | 43.8 | 111 | – | 2911/697/36 |
| alloc | SV, U X S | 631,944 (595,939–673,028) | 48 | 195 | 0.00 | 0.0 | 85 | 100.0 | 0/0/0 |
| alloc | W, U X S | 644,582 (581,161–662,794) | 47 | 192 | 0.00 | 0.0 | 84 | 100.0 | 0/0/0 |
| json | SV, no scopes | 33,704 (33,645–33,937) | 2,106 | 8,370 | 4.82 | 22.9 | 92 | – | 1025/166/3 |
| json | SV, U X S | 45,758 (44,095–46,379) | 781 | 2,432 | 0.00 | 0.0 | 81 | 100.0 | 0/0/0 |
| json | W, U X S | 44,709 (42,648–45,171) | 922 | 3,414 | 0.00 | 0.0 | 70 | 100.0 | 0/0/0 |
| framework | SV, no scopes | 58,028 (56,243–59,014) | 1,937 | 6,420 | 2.63 | 22.7 | 111 | – | 1064/66/4 |
| framework | SV, U X S | 75,074 (74,741–75,351) | 882 | 4,384 | 0.12 | 0.7 | 75 | 99.0 | 49/2/2 |
| framework | W, U X S | 78,562 (75,486–78,972) | 664 | 4,376 | 0.17 | 2.8 | 83 | 99.0 | 69/0/0 |

**ASP.NET heavy requests**, `run_matrix.py --heavy --configs V1,V2,V3,V4`, 10 s warm-up, 20 s measured, 3 reps, median (min–max). Server on cores 0–7, client on 8–11. V1: stock runtime, server GC defaults (background GC on, DATAS). V2: stock, SV. V3: this runtime, SV, no switch. V4: this runtime, SV U X S, `-scoped` twins.

| endpoint | in flight | cfg | req/s (min–max) | p50 ms | p99 ms | p99.9 ms | pause share % | gen0/gen1/gen2 | peak RSS MB | % scopes reset |
|---|--:|---|--:|--:|--:|--:|--:|--:|--:|--:|
| /heavy-sync | 64 | V1 | 25,916 (25,699–26,011) | 2.05 | 7.63 | 12.38 | 20.96 | 1,476/1,070/8 | 194 | n/a |
| /heavy-sync | 64 | V2 | 25,921 (23,653–26,141) | 2.05 | 7.72 | 12.70 | 21.06 | 1,499/1,064/9 | 191 | n/a |
| /heavy-sync | 64 | V3 | 25,766 (25,704–25,864) | 2.08 | 7.57 | 13.57 | 21.55 | 1,539/1,086/10 | 194 | n/a |
| /heavy-sync-scoped | 64 | V4 | 35,254 (35,113–35,569) | 1.67 | 5.48 | 8.74 | 1.99 | 314/0/0 | 159 | 100.0 |
| /heavy-sync | 256 | V1 | 25,188 (25,162–25,294) | 9.61 | 23.12 | 32.18 | 20.78 | 1,194/933/13 | 234 | n/a |
| /heavy-sync | 256 | V2 | 25,767 (25,472–26,016) | 9.36 | 23.38 | 35.40 | 20.56 | 1,206/928/13 | 235 | n/a |
| /heavy-sync | 256 | V3 | 25,304 (23,850–25,769) | 9.54 | 23.64 | 37.67 | 20.86 | 1,198/928/11 | 228 | n/a |
| /heavy-sync-scoped | 256 | V4 | 38,503 (38,299–39,315) | 6.46 | 14.15 | 22.58 | 1.22 | 214/0/0 | 195 | 100.0 |
| /heavy-json | 64 | V1 | 9,670 (9,619–9,747) | 5.73 | 23.18 | 56.57 | 10.07 | 598/420/0 | 206 | n/a |
| /heavy-json | 64 | V2 | 9,390 (8,888–9,692) | 5.78 | 25.64 | 57.95 | 10.23 | 576/418/0 | 201 | n/a |
| /heavy-json | 64 | V3 | 9,733 (8,867–9,767) | 5.68 | 24.05 | 56.63 | 10.39 | 594/433/0 | 213 | n/a |
| /heavy-json-scoped | 64 | V4 | 10,104 (10,000–10,452) | 5.44 | 26.07 | 56.51 | 1.10 | 118/0/0 | 183 | 100.0 |
| /heavy-json | 256 | V1 | 9,722 (9,676–9,828) | 24.63 | 60.67 | 85.18 | 10.35 | 461/352/1 | 276 | n/a |
| /heavy-json | 256 | V2 | 9,802 (9,750–9,805) | 24.54 | 63.44 | 87.28 | 9.87 | 471/345/1 | 276 | n/a |
| /heavy-json | 256 | V3 | 9,679 (9,611–10,024) | 24.80 | 61.93 | 88.48 | 10.26 | 466/352/1 | 276 | n/a |
| /heavy-json-scoped | 256 | V4 | 10,785 (10,663–10,869) | 22.52 | 53.30 | 76.56 | 0.54 | 41/11/1 | 240 | 100.0 |

Safety run (V2 oracle), SV U X S `GCArenaVerifyClose=2`, 64 in flight, 20 s per endpoint: counters 52 and 53 are 0 on all four scoped endpoints (`/heavy-sync-scoped` 13,370 scopes, 13,365 reset; `/heavy-json-scoped` 6,413 and 6,413; `/json-scoped` 15,672 and 15,666; `/sync-scoped` 14,362 and 14,359), with no folds.

**Answer.** Yes: on heavy requests, scopes on server GC beat stock server GC, and they use less memory. At 256 in flight, `/heavy-sync` goes from 25,188 requests/s with stock server GC at its defaults to 38,503 (+53%), and from 25,767 with stock SV (+49%). p99 drops from 23.1 to 14.2 ms, pause share from 20.8% to 1.2%, and peak RSS from 234 to 195 MB. At 64 in flight: 25,916 to 35,254 (+36%), p99 7.6 to 5.5 ms, RSS 194 to 159 MB. `/heavy-json` gains less, because serialisation dominates: +11% at 256 (9,722 to 10,785, p99 60.7 to 53.3 ms, RSS 276 to 240 MB) and +4.5% at 64 (9,670 to 10,104, with p99 26.1 against 23.2 ms, worse). Every scope reset. The branch's runtime with no switch (V3) is within run-to-run noise of stock SV (V2) in all four cells (−1.8% to +3.6%). In ArenaWork, scopes on server GC run 7.3× (alloc), 1.36× (json) and 1.29× (framework without Regex) the iterations of plain server GC, and are within 5% of scopes on workstation GC.

## Open problems

1. **The cross-thread oracle check was exercised on a non-zero heap only twice in 46 runs.** The reader thread's home heap is chosen by the GC at its first allocation, so the test cannot pick it. Both times the oracle caught the miss.
2. **DATAS changed the heap count only 2–3 times per 90 s run**, and re-homing ran 2–4 times per run (none in the V1 runs, where the count only grew). The re-homing path is exercised but not hammered. A stress mode (`STRESS_DYNAMIC_HEAP_COUNT`) build was not tried.
3. **`GetConfigurationVariables` fails under SV on the base runtime too** (a DATAS assertion). It is not caused by this change, but it means that test gives no signal under SV.
4. `arena_open_used_bytes` under server GC reads other threads' region chains without their heap's lock (only `arena_list_lock`, which keeps states alive). The figure is approximate, as it already was for the lock-free reuse path. It is reporting only.
5. Not run: GC stress, a 48-hour run, background GC (out of scope), arm64.

