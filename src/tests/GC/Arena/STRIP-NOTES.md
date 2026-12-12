# Strip notes: `t3/arena-min`

This branch strips the synchronous arena scope down to what it needs. It starts from the built and verified candidate `4825cac2d25`. Part 1 (commits 1 to 8) only removes code. Part 2 (commits 9 to 13) changes the design.

The ledgers' line numbers are at `0d6f5f788c5`, which holds on-demand arming, background GC and flows, none of which are on this branch. So rows were mapped to this branch by item name.

## (a) H1, small form: scopes inert with `DOTNET_UseGCWriteBarrierCopy=0`

**On the candidate:**
- The GC's `arena_note_escape_barrier` got `installed_p == false` from the EE. `IsArenaEscapeBarrierInstalled`, `vm/writebarriermanager.cpp`, answers false first of all when the barrier copy is off.
- It recorded that as `arena_safe_reset_covered_p = false` and printed `ARENA SAFE RESET OFF: ... every scope is folded at close`.
- `arena_enter` did not test that flag, so on paper a scope opened and later folded.
- The measurement seemed to say otherwise: `ArenaStores` reported "the scope did not open".

**Found by running (2026-12-10, on the candidate's own build, `arena-verify-int2`, stamp `e941af439d2`): the old build was not inert.**
- A lone enter with the copy off opens a scope (`artifacts/arena/min/H1Probe.cs`): counter 1 +1, counter 3 +0. The same holds with the copy on, in Release and in Checked.
- With the copy off the GC prints `ARENA SAFE RESET OFF ... every scope is folded at close`, as its message said.
- `ArenaStores` on that build with the copy off: 100 cases ok, 365 not exercised, exit 1. With the copy on: 465 ok, exit 100.
- The 100 ok are the young direction: its scopes opened and folded. The 365 are the outside direction.
- `RunOutside` (`ArenaStores.cs`, the `!s_controlReset` early return) skips the outside cases on purpose when the plain control scope did not reset. Every close folds here, so a fold proves nothing.
- It returns before any enter. `Why()` then reported "the scope did not open", because the result's `Entered` was false. **The "inert" was this label.**
- Fixed on this branch: `Why()` now names the skip ("not run: the plain control scope did not reset ...").

**But the configuration it skipped was unsafe (H1Fold, `artifacts/arena/min/H1Fold.cs`, `run-h1fold.sh`, results in `h1fold.tsv`).**
- The program stores an arena payload into an older holder (gen2, gen1, LOH, POH) through 8 store kinds: field, array element, `Interlocked.CompareExchange`, `Volatile.Write`, by-ref local, struct copy, `Array.Copy`, `Span.CopyTo`. Then the scope closes (it folds), two gen0 GCs and a gen1 run, garbage is allocated, and the payload is read back.
- **Old build, copy off, loop mode (every store after the first GC):** no loss.
  - 8,000 iterations each, Release workstation and Release server GC;
  - 3,200 each, Checked workstation and Checked server;
  - 800 under `DOTNET_HeapVerify=1` on Checked.
- **Old build, copy off, `--fresh` (every store before the process's first GC): an access violation reading the payload back, in every run.** That is 40 of 40, Release and Checked, workstation and server. The `field` kind survives; the `array-element` store into an LOH `object[]` dangles.
- **Controls on the old build, `--fresh`:**
  - scopes off, copy off: no loss (3 of 3);
  - safe reset with the copy on: no loss (3 of 3);
  - unsafe mode alone, copy off: the same crash. That mode's documented contract forbids such stores.
- **Why.** With the copy off, compiled stores use `RhpAssignRef` / `RhpCheckedAssignRef` (`inc/jithelpers.h:183-184`, `vm/threads.cpp:1285`). They set a card only for a reference in `[g_ephemeral_low, g_ephemeral_high)` (`runtime/amd64/WriteBarriers.S:112-115`).
  - Under regions every GC end widens that range to the whole heap (`gc/collect.cpp:1352-1373`), so after the first GC arena references get their cards.
  - Before it, the range at startup does not cover the regions an arena takes (`get_free_region (max_generation)`). So the store of an arena reference into an older object (an LOH array) gets no card.
  - The close folds the region into gen0 (safe reset off: every close folds), and the next gen0 GC frees the payload under the uncarded holder.
- **Published commits with the behaviour:**
  - `775bd60d882`, the fork's `arena-scopes` (local branches `arena-spike`, `t3/arena-cand-record`);
  - the candidate `4825cac2d25`, which descends from it.
  - In both, `arena_enter` tests only `arena_enabled_p`, so a scope opens with safe reset on and `arena_safe_reset_covered_p` false.
- **Smallest fix for the published branch:** in `arena_enter`'s first test add `|| (arena_safe_reset_p && !arena_safe_reset_covered_p)`. That is commit 1's explicit enter test alone: no scope opens when safe reset is on but a store path does not record escapes.
- **This branch (`3431bf5a97f`), copy off:** no scope opens, in loop and in `--fresh`, Release and Checked, workstation and server. 0 opened, 0 lost.

**What this branch does instead (commit 1):**
- The behaviour is deliberately changed, not restored: with the copy off a scope now does not open at all, instead of opening and always folding, because a scope that can never reset only costs. The enter test is explicit. `arena_safe_p` now means "the escape table exists and the EE reported every store path covered". It is set only by `arena_note_escape_barrier`, and `arena_enter` returns inert without it (`gc/allocation.cpp`, the first test of `arena_enter`). So with the copy off every enter is inert, by a test anyone can read.
- The message now says what happens: `ARENA SCOPES OFF: <path> does not record arena escapes; no scope opens`.
- The case: `ArenaPlumbingNoBarrierCopy.csproj` runs `ArenaPlumbing` with `GCArenaScopes=1` and `UseGCWriteBarrierCopy=0`. It expects the inert branch:
  - enter returns false;
  - counters 0, 1, 2 and 4 do not move;
  - counter 3 grows;
  - id -2 reads 0.

## (b) Stock paths that pay a load and a branch when the feature is unused

With `GCArenaScopes` off, these per-operation paths still pay a load and a branch. Line numbers are at the end of part 1. Each will be fixed when on-demand arming comes back, not now.

1. **The gen0 allocation slow path.**
   - Where: `gc/allocation.cpp:3979-4003`, `try_allocate_more_space`.
   - What it pays: it tests `arena_of (acontext)`, a load of `gc_reserved_1` and a branch, on every gen0 slow-path allocation.
   - What would make it free: take the arena branch only through a slow-path entry that is installed when the first scope arms, for example a different `allocate_more_space` target or a flag tested only after the normal quantum is exhausted. Or keep the state pointer out of `gc_reserved_1` until arming.
2. **Server GC heap balancing at gen0.**
   - Where: `gc/allocation.cpp:4526-4535`, `allocate_more_space`.
   - What it pays: the same `arena_of` load and a branch before `balance_heaps`.
   - What would make it free: the same as 1. The test can sit behind the arming flag, which is false and constant until a scope opens.
3. **Server GC `alloc_context::get_alloc_heap` / `set_alloc_heap`.**
   - Where: `gc/gc.h:231-251`.
   - What it pays: a bit-0 tag test of `gc_reserved_1` on every heap lookup.
   - What would make it free: keep the arena state elsewhere (a side table keyed by context, or a field the EE adds to `ee_alloc_context`), so `gc_reserved_1` stays the plain heap pointer.
4. **`ErectWriteBarrier`.**
   - Where: `vm/gchelpers.cpp:1390` through `ArenaNoteStore`, `vm/gchelpers.inl:38`.
   - What it pays: a load of `g_arena_escape_table` and a branch on every C++ reference store into the heap.
   - What would make it free: route through the armed path only when the table is published at arming time, as the JIT barrier does. For example a patched function pointer, or a second `ErectWriteBarrier` body selected by the barrier manager.
5. **The bulk-copy card setter.**
   - Where: `vm/gchelpers.inl:142`, `InlinedSetCardsAfterBulkCopyHelper`.
   - What it pays: a load of the table and a branch per bulk copy.
   - What would make it free: as 4.
6. **Every non-null handle store.**
   - Where: `gc/handletable.inl:39-61`, `HndNoteArenaEscape` in `HndWriteBarrierWorker`.
   - What it pays: a load of `g_gc_arena_escape_table` and a branch.
   - What would make it free: as 4. The GC could also install the handle hook only once armed.
7. **Sync table entry creation.**
   - Where: `vm/syncblk.cpp:742-745`, `ArenaNoteSyncBlockEntry`.
   - What it pays: an out-of-line call, then a load and a branch.
   - What would make it free: inline the table test at the call site (a load and a branch, no call), and arm it as in 4.

**A gap, not a cost:** `check_for_full_gc` (`gc/allocation.cpp:4005`) runs only after the arena branch, so an allocation the arena serves never checks for an approaching full GC, and `GC.RegisterForFullGCNotification` comes later than stock for a program that allocates mostly inside scopes. The arming layer must keep the check ahead of the arena branch.

**Fix on this branch, part 2:** move the call ahead of the arena branch.
- It is safe: the function is the stock one, called with the same lock held as on the stock path. It only reads budgets and may set the approach event.
- The arena branch then runs as before.
- This is its own small commit in part 2.

**Not per operation** (per GC or per rare API), listed for completeness:
- `arena_any_busy_p` tests in `fix_allocation_contexts`, `repair_allocation_contexts`, `garbage_collect` and `do_post_gc`;
- (the `arena_rejuvenate_handles_p` tests in the mark, plan and relocate phases went with item 3 step 1: every GC folds every open scope, so those phases are stock again);
- the `arena_enabled_p` tests in `interface.cpp`;
- `GetTotalAllocatedBytesPrecise`'s per-thread `GetArenaCounter` virtual call when the GC has the arena interface. That one is a call, not a branch, and only on that API.

## (c) Removed here, needed back by a later layer

- **Commit 1:**
  - The switches `GCArenaUnsafeNoBarrier`, `GCArenaReuseAtClose` and `GCArenaSafeReset` became one, `GCArenaScopes`.
  - **On-demand arming** needs the split between "the feature is on" (`arena_enabled_p`) and "scopes may open" (`arena_safe_p`) back as a run-time state: armed or not, rather than covered at startup or not. Today `arena_safe_p` is fixed at GC initialization.
  - The unchecked contract mode and its oracle paths (`verifying_p` at a spill, the contract check at a GC-start fold, `ARENA CONTRACT VIOLATION`) are needed by no later layer.
- **Commit 2:**
  - The auto-scope stress mode went: `GCArenaAutoScope`, `EnterArenaScopeAuto`, `GC_ARENA_CLOSE_AUTO`, counters 60 to 63, `ArenaCloseCheck::AutoScopeOnAlloc` / `AutoScopeClose` / `AutoCheck`, and the hooks in `Alloc` and `Thread::CooperativeCleanup`.
  - The Regex change went: `Regex.RentRunner` / `ReturnRunner` / `ArenaScopeQuery`, `GC._InArenaScope`, `t_inArenaScope`, `s_arenaReuseMode` and `GC_ARENA_REUSE_ENABLED` (-4).
  - No later layer needs them.
  - The auto-scope mode was the only driver that ran the repo's own suites inside scopes (it found F-series bugs). **Background GC** and **async** will want a stress driver again; it can come back as a test-only harness rather than a runtime hook.

- **Commit 3:**
  - Size hints went: the sized enter (`EnterArenaScope`'s `sizeHint`, `GCInterface_EnterArenaScopeSized`, `GC._EnterArenaScopeSized`, `ArenaScope.Open(nuint)`) and the block hand-out (`arena_block_size`, `arena_hand_out_block`, `arena_retire_block`, `arena_account_block`, `arena_block_alloc_pending`, `arena_block_etw_running`, `block_start` / `block_limit` / `hint_left`, `GC_ARENA_UNCHARGED_BYTES`, counters 30 and 35).
  - The size cap went (`GCArenaMaxSize`, `arena_max_size`, `arena_state::bytes`). A scope now spills only when no free region is left after its one region GC, or in a no-GC region.
  - No later layer needs these.
  - **Async flows** used a per-flow size budget of their own (`GCArenaFlowMaxSize` at `0d6f5f788c5`), not this cap.
- **Commit 4:**
  - Escape attribution went: oracle mode 3 (`arena_record_escape`, `arena_object_start`, `arena_take_escapes`, `arena_escape_log`, `TakeArenaEscapes`, `gc_arena_escape`, `ArenaReportEscapes`, `ArenaResolveEscapesCoop`).
  - The escape trace went: `GCArenaEscapeTrace`, counters 55 to 57, `ArenaEscapeTraceRecord` / `Take`, the barrier's trace callout and its patch site, `ArenaReportStoreEscapes`, the `dladdr` include.
  - No later layer needs them for correctness.
  - **Async** and **background GC** debugging used attribution to say which store escaped. The tags keep it (`arena-save-2026-12-10/*`).
  - The barrier's escape path now jumps straight to the card store (`IsOldToYoung`), as the trace block's `jz` did when tracing was off.
- **Commit 5:**
  - The close check's site frame cache went (`GCArenaCheckSiteCache`, `ArenaSiteFrame`, `FillSiteFrame`, `SiteFrameClears`, `GC_ARENA_CLOSE_SITE_CACHED` / `FILLED`, counters 58 and 59).
  - The AVX2 scan went (`ScanStackAvx2`).
  - The fold log went (`GCArenaCheckLog` levels 1 to 4: `LogFold`, `LogNativeHint`, the phase profile, `ARENA SITE FILL`).
  - The cache was a cost repair: on real requests almost every close has a hit in the exit frame, and the cache avoided the precise walk.
  - **Measurement** may need it back if the walk's cost shows in pause-sensitive workloads; it is in the tags.
  - No later layer needs these for correctness.
- **Commit 6:** nothing was removed.
  - The oracle and poison mode are compiled only where `_DEBUG` is defined (Checked and Debug): `ARENA_CHECKER` in `gcpriv.h`, `_DEBUG` in the PAL hook and its EE install.
  - The line count grows by the `#ifdef` lines.
  - The config keys `GCArenaVerifyClose`, `GCArenaPoisonReset` and `GCArenaPoisonQuarantine` stay in every build (the GC config table has no per-flavour entries); Release ignores them.
  - Tests read `GC_ARENA_CHECKER_BUILT` (id -6) to expect the oracle's effects only where it exists.
- **Commit 7:**
  - Knobs became fixed rules: `GCArenaQuantum` is 32 KB, `GCArenaPaceAtClose` is always on, and the `GCArenaResetGCBudget` reset budget is 1 GB.
  - The enter back-off's switch and its five knobs became fixed: W 32, T 50 %, K 16 up to 1024, R 4.
  - Counters went: 12, 39 to 41, 54, 65, 66, the EE's 67 to 71, and the close-check timing (`checkNanos`).
  - **Measurement** will want the check time (54) and the back-off counters (67 to 70) back, but as an event or a test-side timer, not a runtime counter.
  - Part 2 step 1 (the wrong-hint bound) removed both back-offs, the enter back-off's site argument (`GCInterface_EnterArenaScopeAt`, `GC._EnterArenaScopeAt`, its ILLink entry) and counter 51. Nothing later needs a call-site argument.
- **Commit 8:**
  - Fork-only test files and records left the branch; they are in tag `arena-save-2026-12-10/candidate`:
    - the benchmarks and drivers (`ArenaBench`, `ArenaWork`, `ArenaFuzz`, `run-*.sh`, `fuzz-*`, `aspnet/` with its exclusions in `src/tests/Common/dirs.proj` and `src/tests/GC/GC.csproj`);
    - the red-team programs (`redteam*`);
    - the run records (`docs/TESTING.md`, `arch-support-plan.md`, `fuzz-results.md`, `repo-suites-results.md`, `server-gc-design.md`, `server-gc-stage1-results.md`, `stress-results.md`).
  - **Safety still open:** the red team's two Tier 2 breaks stay documented in `docs/safety-case.md` section 1:
    - `xthread-stack-read`;
    - `store-cpblk-gen0`, the raw block copy that `redteam/AttacksAudit.cs` reproduced.

    Their programs are only in the tag. A later layer that claims safety for unsafe code needs them back as tests.
- **After part 1 (the empty-scope rule, see (f)):** a GC never spills a scope that holds no object; the scope stays active with no region and takes its first region at its next allocation. Two later layers depend on that:
  - **Background GC:** an active scope with no region can take its first region while a background GC is in progress, so the background-GC gate has to be checked at region hand-out (`arena_try_allocate`'s `arena_get_new_region`), not only at enter.
  - **On-demand arming:** an active scope with no region counts as "in use" for the disarm test. If it did not, the barrier could be switched off between its enter and its first object, and that object would then exist with no escape recording.

## (d) Product line count

`git diff --shortstat 6d574553e55 -- src/coreclr src/libraries` after each commit:

| Commit | Files | Insertions | Deletions |
|---|--:|--:|--:|
| candidate `4825cac2d25` | 41 | 7758 | 20 |
| 1 one switch | 41 | 7657 | 20 |
| 2 auto-scope and Regex | 39 | 7162 | 14 |
| 3 size hints | 39 | 6808 | 14 |
| 4 attribution and tracing | 39 | 5888 | 14 |
| 5 close-check extras | 39 | 5216 | 14 |
| 6 checker Checked-only | 39 | 5290 | 14 |
| 7 counters and switches | 39 | 5166 | 14 |
| 8 tests and files | 39 | 5166 | 14 |

## (e) The reset budget (commit 7 fixed it at 1 GB)

**What it is for.** A reset charges nothing to the gen0 budget. A program whose allocation is almost all in scopes that reset would therefore never start a collection, and some things only happen at one. The reset budget is the rule that starts a gen0 GC (`arena_pace_reset_budget`) once the bytes reset since the last GC began reach it.

**What it should be relative to the gen0 budget.**
- A stock program that allocated the same bytes would collect once per gen0 budget. Relating the rule to the gen0 budget keeps the collection rate tied to what this heap's tuning already chose. A fixed 1 GB is not tied to it: against a typical workstation gen0 budget (a few MB up to the L3-derived size, tens of MB) it means 20 to 200 times fewer collections than stock, and the ratio changes with every machine.
- These collections are cheap. What they look at is the ordinary gen0 allocated outside scopes, and nothing of the reset scopes. So the price of collecting more often is small, and the pause goal is served by short collections, not by none.
- Proposed rule: **reset budget = 4 × the gen0 budget (`dd_desired_allocation (gen0)`, summed over heaps under server GC), clamped to at least one gen0 budget and at most 1 GB.**
  - 4 because a reset scope's bytes cost no survival or promotion work, so the gap can be longer than stock, but not unbounded.
  - It is read at each GC end, when `dd_desired_allocation` is set, so it follows the heap's tuning and the hard limit's shrinking of gen0.

**What it should be relative to memory load.** When memory load is at or above `high_memory_load_th` (or under a hard limit at its high-load threshold), the rule should drop to **one gen0 budget**. Memory load is observed only when a GC starts. A program that only resets scopes keeps its own heap small, but it still holds whatever the objects waiting for finalization or weak-reference clearing pin outside the managed heap: native memory, handles, mapped files. Under memory pressure the GC has to see the load to react to it, and only a collection lets it.

**Can 1 GB starve something that waits for a collection?** Yes, but only things whose trigger is a collection the program would otherwise have reached through gen0 allocation that it now makes inside resetting scopes. Allocation outside scopes still drives gen0 collections as stock. So does every allocation the arena sends elsewhere:
- finalizable objects allocated inside a scope are diverted to gen0;
- large objects go to the LOH and its budget;
- a spilled scope allocates in gen0.

What 1 GB can delay:
- **Finalizers.** This is the real starvation case. Objects that became unreachable before or outside the scopes (`SafeHandle`s owning OS handles, native buffers) wait for a collection to be found and queued. At 50 MB/s of scope allocation, 1 GB is 20 s between collections; a loop that leaks one handle per iteration can run out of handles first. The proposed rule (4 gen0 budgets, 1 under load) brings the gap back to a few times stock.
- **Weak references and `ConditionalWeakTable` / dependent handles.** They are cleared only by a collection, so caches keyed weakly keep their entries up to 1 GB of scope allocation longer: memory held, not lost. The same rule bounds it.
- **`GC.RegisterForFullGCNotification`.**
  - Not starved by the budget's size, but the notification has a gap of its own. The approach check (`check_for_full_gc`, `gc/allocation.cpp:4005`) runs on the allocation slow path only after the arena branch (`gc/allocation.cpp:3979-4003`). An allocation the arena serves returns before it.
  - The notification is about the gen2 and LOH budgets, which scope allocation does not consume. It still fires from LOH allocation, from allocation outside scopes and from the gen1 GC check (`gc/collect.cpp:331`).
  - A program that allocates only inside scopes gets it later than stock. It is never missed: the full collection it announces comes from those same budgets.
  - This is independent of 1 GB. It is worth one line in the arena branch when arming returns.
- **Memory-pressure callbacks.**
  - `GC.AddMemoryPressure` starts its own collections from its own accounting, unaffected.
  - `Gen2GcCallback` users (the shared `ArrayPool` trimming, `PortableThreadPool`'s gate thread) run at gen2 collections. The reset budget starts gen0 ones, so it neither feeds nor starves them; gen2 collections come from promotion, which resets do not cause. Same as a stock program whose gen0 garbage never survives.
  - `GCMemoryInfo` and `AppContext` memory-load reactions see a new value only at a collection: the memory-load point above.
- **`GC.WaitForPendingFinalizers` and `GC.Collect`.** Induced, so not affected.

**Test.** `ArenaRouting`'s `reset-budget` sub-test checks today's rule. A program that allocates only inside clean scopes gets at least one gen0 collection per 1 GB reset (counter 33), and fold pacing does not run (counter 14). If the rule becomes a multiple of the gen0 budget, the test reads the budget (`GC.GetGenerationBudget`, as `TestPacing` does) instead of the constant.

**Decided (manager, 2026-12-10):**
- The rule above replaces the fixed 1 GB in part 2, as its own commit after the four design changes.
- The commit's test: a loop of clean scopes that drops a finalizable object outside the scopes every so often must see each one finalized within a stated number of gen0 budgets of scope allocation.

## (f) Rules of folding

**First quantum (commit `0ce37f2ed63`).** The first quantum a region hands out is the ordinary allocation quantum; later ones are the arena quantum. A scope that allocates little commits, and if it folds is charged, what an ordinary thread's quantum would have cost, no more. Before it, a scope's first allocation committed 32 KB (commit 3 removed the size hints that had hidden this), and `ArenaFoldPressure` saw about 4 times the candidate's gen0 GCs per iteration.

**A fold may not leave a region in an older generation that holds less than it keeps committed.**
- Rule: a region folded while sparse (allocated under half of its committed bytes, after the tail decommit) is marked, and its heap's next GC compacts (`decide_on_compacting`, only where the stock decision sweeps; counter 79). A dense folded region is left to the stock decision: step 11 folds every open scope at every GC, and those regions can be dense with live data, where compacting would cost pause and stock sweeps.
- Measured without it (scratch instrumentation, `ArenaFoldPressure`'s server child, 2026-12-10):
  - With 32 KB first quanta, 1,387 of 1,422 server gen0 GCs and 242 of 247 gen1 GCs swept. The condemned gen0 was a median 45 KB over 12 heaps, at most 12 KB on one heap, under the 39 KB per-heap fragmentation limit. Each folded region was promoted in place to gen1 and then gen2 with a few live objects and its committed quantum, held until a gen2 GC (13 in 20 s).
  - At the peak: 16,475 sparse gen2 regions, 594 MB committed, under 9 MB allocated in all of gen2; 596 MB peak committed against 25 MB with scopes off.
  - With 8 KB first quanta: 93 of 573 gen0 GCs swept, 3,520 sparse gen2 regions (46 MB) at the peak, 2 to 3.5 times scopes off.
  - Workstation compacted every gen0 and gen1 GC: all folds land on its one heap (median 115 KB condemned).
- Workstation is not immune by construction (from reading `decide_on_compacting`; not shown by a run). It compacted here because the whole process's folds exceed the fragmentation limit on its one heap. A GC whose condemned generation is mostly live (burden under 50 %), or whose few folds stay under the limit, sweeps, and the sparse folded regions in it would be promoted in place the same way. The rule covers both.
- Checks: counter 80 counts sparse folded regions a GC still left in gen1 or gen2, counter 81 the most one heap left in one GC; only the last region a compaction filled can stay (`ArenaFoldPressure`: at most 1). `ArenaFoldPressure`'s server peak-committed bound is 2 x scopes off + 32 MB (3 x + 256 MB let a 2 to 3.5 times excess through).
- No `gc_heap_compact_reason` of its own: that enum's size is part of the DAC contract (`MAX_COMPACT_REASONS_COUNT`).

**A GC never spills a scope that holds no object.**
- Rule: at a blocking gen2 GC (which folds and spills every open scope) a scope with no region, or with only the cached region it took at enter and still empty, is not folded. An empty region goes back to the free list, as an idle cached region does at a gen2 GC; the scope stays active, as it already did at an ephemeral GC, and takes a region at its next allocation. Spilled, it would allocate in gen0 for the rest of its life for no reason: it holds no object and no escape byte.
- Measured before it (scratch instrumentation, `ArenaFoldPressure`'s workstation oracle child, where every GC is a gen2 GC started by the large object budget): the test's no-region closes were exactly the scopes a gen2 GC folded before their first region (10,240 of 10,240 and 10,599 of 10,599, two runs), about 1.8 of 16 threads per GC; 45 % of them were waiting for `more_space_lock_soh` in the allocation slow path. The candidate's sized enter took the first region at enter, so its scopes were never open without one; commit 3 moved it to the first allocation.
- Test: `ArenaReuse`'s `full-gc-before-alloc` (scopes open on 8 threads, a gen2 GC induced before any allocates; then with a large-object-threshold array every other round): every scope resets and no region is folded by a GC.
- Carried into part 2's step that folds every open scope at every GC.

## (g) The wrong-hint bound (part 2, step 1; threshold set in item 2)

**Rule.** Per thread, the last 16 closes that reset or folded are kept, one bit each (`arena_state::close_history`). When more than 2 of them folded, the thread's next 1,024 enters are inert (`pause_left`, counter 74), and the history starts empty when the pause ends (`gc_heap::arena_note_close`, `arena_enter`).
- A close counts as folding if it folded at close, or if a GC or a spill folded at least one of the scope's regions.
- A reset counts as a reset.
- An empty close is not recorded: nothing allocated, or a spill that moved no region.
- A wrong hint (every scope folds) opens at most 3 scopes per 1,027 enters.
- It is a share over a window and not a run of folds.
- It replaces the EE's per-site enter back-off and the close check's per-site back-off. The close check now runs on every close that can reset.

**Why 2 of 16 (12.5 %)** (decided by the manager, 2026-12-11; it was more than 8 of 16 in step 1). The measured break-even is the share of folding closes at which a thread does no better than without scopes. It is taken for scopes of 32 KB and more, because smaller resets do not save time; see (h). Measured on `b4dfdb2fdee` (scratch build, Release, one fold against resets of the same size):

| | 1 thread | 16 threads (12 cores) |
|---|---|---|
| workstation GC | 38-56 % | 43-74 % |
| server GC | 47-80 % | 11-15 % |

- A loaded server is the worst case. Each fold-paced GC costs 2 to 4 ms there against 1 ms on workstation; the sparse-fold compaction rule (f) is not the cause (switched off: the same pause per GC, and the sparse regions come back).
- One rule serves both modes.
- **The price:** on workstation, and on a server that is not loaded, a thread whose scopes fold 19 to 40 % of the time is paused although it would still gain.
- **The lever for later, not taken:** a smaller charge per fold under server GC, now that the regions stay committed (h), so that fewer GCs are started. It needs its own memory check.

**Tests.** No switch turns the bound off. Every test of fold mechanics keeps at most 2 of any 16 closes folding and requires counter 74 to be zero at its end, so a paused run fails instead of quietly exercising fewer cases.
- **Control scopes:** each folding scope is paired with control scopes that reset. A control scope's objects must reach the heap: an array the JIT can allocate on the stack leaves the scope empty, and an empty close is not a reset. They are passed to a method that is not inlined.
- **Deterministic single-thread sequences:** 1 fold per 7 resets, i.e. exactly 2 per 16; no GC can fold a control there. Applies to `ArenaBarrierCopyOff`/`On`, `ArenaStores`, `ArenaFoldPinned`, `ArenaRouting`'s pacing and between its sub-tests (15 after each sub-test), `ArenaReuse`'s zeroed-multi, and `ArenaCloseCheck`'s every-close-checked.
- **Workloads whose GCs can fold an open control scope:** 1 fold per 15 resets, i.e. one fold per 16 closes with one GC fold of margin. Applies to `ArenaFoldPressure --mix alt`, `ArenaRouting`'s stress, `ArenaCloseCheck`'s site-tier, `ArenaFoldPinned`, and `ArenaRegionDemand`'s burst.
  - `ArenaFoldPressure`'s oracle child needs 1 per 63: its large objects start a gen2 GC every few iterations, about 5,800 per run. Measured in Release: at 1 per 15 it paused 3 times a run, at 1 per 31 once in 3 runs, at 1 per 63 not in 3 runs.
- **Random fold schedules became fixed ones:** a random 5 to 8 % puts 3 folds into some window of 16. `ArenaEscape` threads went to 1 in 20; `ArenaCloseCheck` threads, site-threads and site-threads-trace to 1 in 32.
- **`ArenaCloseCheck`'s multi-thread sub-tests:** clustered gen2 GCs from other threads folded two open clean scopes of one thread inside one window. Their gen0 and gen1 GCs are now staggered per thread, with one gen2 GC per thread at its own point, and every thread waits for the others before its final full GC.
- **`ArenaFoldPressure`** is the wrong-hint test (`--mix all`: at most 3 opens per 1,027 enters per thread, and the direct bound of 2x GCs + 2, 2x time + 100 ms, 2x memory + 32 MB against the median of three scopes-off runs). It is also the fold-mechanics test (`--mix alt`).
- **Finding from step 1:** one fold and one reset, repeated, sat exactly at the old bound (8 of 16), and a GC that catches a control scope open folds it. Every alternating child paused (1 to 13 times plain, 71 to about 800 times in the oracle children, 1,871 to 9,444 regions folded by GCs); `ArenaRouting`'s stress showed 600 GC folds and 100,576 inert enters. Hence the margin in the mixes above.

**Long scopes and collections (for the step that folds every open scope at every GC).**
- Once every open scope is folded at the start of every collection, a scope that is open when a GC starts counts as a fold.
- So, at 2 of 16, a thread is paused once more than 2 of its last 16 recorded scopes spanned a GC.
- Under server GC every heap's GC suspends every thread, so every thread with a scope open at that moment records a fold.
- The one interval a test here gives: `ArenaFoldPressure`'s server child with scopes off did 13 to 14 gen0 GCs in 0.15 to 0.5 s of an allocation-heavy loop, a GC every 10 to 40 ms. At that rate scopes longer than roughly 1 to 5 ms span a GC often enough to pause their threads. Their next 1,024 requests run without scopes (stock behaviour, no fold cost), then 16 more closes decide again.
- That is the intended outcome: such scopes bring no benefit and each costs a fold. But the scope-per-request pattern pays off on a busy server only while requests are short against the GC interval; a long request needs a scope around its allocation-heavy inner part.
- **Measured** at 359ef755320 (fold at every GC), 2026-12-11, Release, server GC with background GC off, `/heavy-sync-scoped` (about 172 KB per scope, one scope per request) on 8 server cores, 3 runs of 20 s each at 64 and at 256 in flight:
  - about 100 GCs per run (one every 0.2 s; scopes keep them rare), 4 to 6 regions folded per GC: the scopes open when the EE suspended, about the 6 to 7 requests in flight at the server (the rest wait in the queue);
  - by Little's law a scope lasts 0.11 to 0.15 ms, an order of magnitude below the 1 to 5 ms estimate above (which assumed a GC every 10 to 40 ms; with scopes the GC interval here is about 200 ms);
  - 1 close in about 1,300 folds (99.92 % reset), no thread paused (counter 74 = 0);
  - pause share 0.6 to 1.0 % of wall time against 20 to 22 % for the same work unscoped on the same build (`/heavy-sync`), requests per second +41 % at 64 and +55 % at 256, peak committed 192 to 209 MB against 183 to 228 MB.
  - So a request-sized scope is far from the bound here. The bound would bite where GCs are frequent for other reasons (a large unscoped share of allocation) and requests are long; not measured.

**Known behaviour: collections started by one thread can pause threads whose hints are right** (recorded at the manager's request, 2026-12-11, after item 3 step 3).
- Every collection folds every open scope that holds objects, on every thread, and each counts as a fold in that thread's history (16 closes, more than 2 folds pauses it).
- So a thread whose scopes are all correct is paused when collections catch 3 of its last 16 scopes open. Those collections need not be its own.
- Under server GC that happens in bursts. One thread's fold pacing (arena_pace_gen0) can start a collection as soon as the previous one ends, so two collections can run back to back and catch two consecutive scopes of another thread, or of the same thread right after its own deliberate fold.
- In particular, collections caused by a wrong hint on one thread (its scopes fold, each fold charges the gen0 budget and paces a collection) can pause threads whose own hints are right.
- **Measured at 35659b8a19b** (Release, background GC off): the share of scope closes whose scope a collection caught open (counter 8, one region per scope, over closes).
  - Scoped ASP.NET endpoint `/heavy-sync-scoped` at 256 in flight, 3 runs of 20 s:
    - workstation: 1 in 937 to 948 (142 to 155 collections a run);
    - server: 1 in 1,317 to 1,420 (106 to 111 collections a run; 1 in about 1,300 at 359ef755320);
    - no thread paused (counter 74 = 0).
  - `ArenaFoldPressure`'s server alternating child: deliberate folds every 16 closes, 7.7 M closes, about 1,450 collections. Collections caught 1 scope in about 7,200 on average (1,064 regions, the traced run), yet paused a thread about once in 6 runs, all through back-to-back pairs right after a deliberate fold.
  - At one deliberate fold per 32 closes (the test setting since 35098ffb6ef): 1 in 18,000 to 23,000 (666 and 843 of 15.4 M), server with DATAS off 1 in 63,000 to 79,000, workstation 1 in 26,000 to 28,000; no pause in 12 runs.
- **To re-measure after T3 and T2**, which change the timing of enters, closes and collections: both shares above, and the alternating child's pause rate at one fold per 16 closes.

## (h) Regions kept committed for scopes (server GC)

**Rule** (`compute_basic_region_budgets`, `arena_get_new_region`): each heap counts the basic regions its scopes took since the last GC. At each GC its demand becomes the larger of that count and half the previous demand, and the demand is added to the heap's basic free-region budget, so the GC keeps that many free regions committed instead of decommitting them.
- A burst is kept for about log2 (burst) + 1 GCs, then the budget is the stock one.
- The demand drops to zero under high memory load or near the hard limit.
- Server GC only, and only when scopes can open (`arena_safe_p`). Workstation GC keeps its free regions committed already.
- Counters: 82 (regions kept, summed over GCs), 83 (kept at the last GC).

**Why:** a fold hands its region to gen0, and the scope's next allocation takes another basic region. Server GC decommitted the regions the folds returned and the scopes committed them again: a few system calls and first-touch faults per fold, under the heap's allocation lock. Measured before the rule (scratch build, 2026-12-11): 82 µs per fold on one thread, and 82 % of the wall time waiting for that lock on 16 threads.

**Tests:**
- `ArenaFoldPressure` runs server GC with DATAS on and off. Peak committed and peak resident of the wrong-hint, alternating and pure-reset children must stay within 2 x the scopes-off median + 32 MB.
- `ArenaRegionDemand`: a burst of folds, then idle GCs. The rule must have kept regions (counter 82), keep none after the idle GCs (counter 83 = 0, within log2 (most kept) + 2 GCs), and committed and resident memory must be within the same bound, DATAS on and off.

**Measured after the rule** (scratch build of `b4dfdb2fdee`, 2026-12-11; `ArenaFoldPressure`'s alternating child, one fold per two resets, Release):

| server GC | wall per worker | commits | decommits | GC pause |
|---|--:|--:|--:|--:|
| 16 threads, DATAS on, rule off | 20,023 ms for 12,000 iterations (cap) | 389,309 | 197,088 | 2,440 ms |
| 16 threads, DATAS on, rule on | 9,884 ms for 30,000 | 54,411 | 33,654 | 7,262 ms |
| 16 threads, DATAS off, rule off | 20,016 ms for 12,000 (cap) | 382,424 | 191,242 | 691 ms |
| 16 threads, DATAS off, rule on | 3,987 ms for 30,000 | 32,334 | 15,906 | 1,959 ms |
| 1 thread, DATAS on, rule off / on | 2,380 / 209 ms | 60,227 / 735 | 30,138 / 197 | 69 / 50 ms |
| scopes off (DATAS on, 16 / 1 threads) | 261 / 49 ms | | | 123 / 9 ms |

- On one thread a server fold now costs what a workstation fold costs: about 5 µs (server (209 - 49) / 30,000; workstation (217 - 42) / 30,000).
- On 16 threads the server child is dominated by GC pauses (7.3 s of 9.9 s): about 1,400 gen0 GCs started by fold charging, and in most of them the rule of folding (f) forces a compaction (counter 79: 2,545).
- The decommit list was empty at every GC start, in both DATAS modes, with and without the rule.
- Memory with the rule (`ArenaFoldPressure`, `ArenaRegionDemand`): scopes on stays at or below scopes off, committed and resident, DATAS on and off. A burst's kept regions halve per GC and reach zero after 8 to 10 idle GCs.

**When a reset saves time** (the same scratch build; per-iteration time of a scope that resets against the same allocation with no scope, the feature off):
- One thread: a reset costs time below about 16 KB per scope (+0.6 µs at 100 B and 1 KB, +0.3 µs at 4 KB), breaks even at about 16 KB, and saves from 32 KB (1.6 to 2.8 µs at 32 KB, 4 to 9 µs at 100 KB), in both GC modes.
- 16 threads (12 cores): a reset costs time at 1 KB and below (+3.9 to +6.4 µs), saves from about 4 KB (5 µs), and saves most at large sizes (270 to 320 µs at 100 KB), because the GCs it avoids dominate there.
- So scopes of about 1 KB or less buy fewer GCs and less memory, not wall time. Single-threaded they pay in time from about 16 to 32 KB per scope, and under a loaded server from about 4 KB.
- The single-thread cost of a small reset (about 0.6 µs over plain allocation, 100 B scope): the close check 0.28 µs, the exit call and the reset 0.18 µs, the first allocation's slow path 0.13 µs, and the enter call 0.06 µs.
- The shared counters account for 0.02 to 0.04 µs of that on one thread, and 0.4 to 1.4 µs of the 3.9 to 6.4 µs excess at 16 threads (counters compiled out). The rest of the 16-thread excess is not attributed.

**The escape-recording barrier with no scope open** (16 reference stores per iteration, the feature on against off): +0.7 ns per store on one thread, +1.1 (workstation) to +2.8 ns (server) per store on 16 threads, i.e. 10 to 15 % of the store loop and 1 to 5 % of its wall time.

## (i) Every GC folds every open scope (item 3, step 1)

**Rule** (`gc_heap::arena_on_gc_start`): every GC, of any generation and however it started, folds every open scope that holds objects into gen0 before it marks, and the scope spills: it allocates from gen0 until it closes.
- A scope that holds no object is not spilled. With no region it stays active; with only an empty region (the cached one it took at enter), that region goes back to the free list and the scope stays active. Its next allocation takes a region.
- So no arena region with objects is ever left in place across a GC. The GC sees only ordinary gen0 objects, and nothing a scope allocated before a GC is ever reset.
- **Removed:** the left-in-place path, i.e. `arena_walk_objects` (mark and relocate), `arena_rejuvenate_handles_p` (handle ages: `GcDemote` instead of `GcPromotionsGranted`), `arena_left_in_place_p`, and counters 9 (ephemeral GCs that left arenas in place) and 10 (bytes walked). `mark_phase.cpp` and `relocate_compact.cpp` are stock again; `plan_phase.cpp` keeps only the rule of folding (f).
- **Kept:** "a GC never spills a scope that holds no object" (now at every GC, not only full ones) and the sparse-fold compaction rule (f), which also covers the regions these folds produce.
- **Consequence for the wrong-hint bound (g):** a scope open across any GC counts as a fold, so a thread whose scopes regularly span GCs is paused. That is intended: such scopes bring no benefit and each costs a fold.

**Tests:**
- New `ArenaFoldAtGc` (+ server project): gen0, gen1, gen2 and another thread's GC while a scope is open fold it (counter 8). After the GC the scope takes nothing from an arena (34), the close resets nothing (32, 33) and folds nothing more (6), and the data stays intact. A scope that held nothing at a gen0 GC stays open, takes its next allocation from an arena and is reset at close. Counter 74 = 0.
- Rewritten:
  - `ArenaCollectible`: the precondition "an ephemeral GC walked the open arena (counter 10)" became "the GC folded the open scope (counter 8)", in both GC modes; the walk check had been workstation-only.
  - `ArenaRouting` gc-in-scope-ephemeral: A no longer stays in place in generation 0 while X is promoted (counters 9 + 2, 10, 4 grew). Now the scope folds at the first GC (8), A is promoted (generation > 0) as is X, the spilled scope takes nothing more from an arena (4 unchanged), and a full GC collects A after the close.
  - `ArenaRouting` stress: "counter 9 grew" became "counter 8 grew".
  - `ArenaStores` young direction: the precondition `walked` (counter 10, not reliable under server GC) became `gc-folded` (counter 8, reliable in both modes).
  - `ArenaCloseCheck`'s multi-thread sub-tests: with every GC folding the scopes open on every thread, two GCs close together plus one keeping close in a window of 16 paused a thread about once in 6 runs. Changes: thread 0 alone starts their explicit GCs (gen0 and gen1 every 400 or 500 of its scopes, one gen2 in the middle); `threads` keeps one close per 128 and follows any close that did not reset with 15 clean ones. 20 of 20 passed after.
  - `ArenaFoldPressure`'s alternating and reset-only children: their GCs come every few milliseconds (the oracle child about every 4 ms), and at d766de9ec5a one run in each build paused a child (workstation oracle at 1:63, server without DATAS at 1:15). Any control scope a GC folded is now followed by at least 15 clean ones (`ControlScopes`, from `GC_ARENA_LAST_CLOSE_RESET`). 10 of 10 passed after.
  - At 35659b8a19b its server alternating children still paused about once in 6 runs. Traced: right after a deliberate fold, two GCs in a row (a thread's fold pacing request starts a GC as soon as the previous one ends) each caught one of the next two control scopes, so 3 folds in 16 closes, which no extension after the fact can prevent. The alternating children (scopes on and their scopes-off baselines) now run one fold per 32 closes (the oracle child stays at 64). 12 of 12 passed after. A deviation from the agreed 1:15 mix, like the oracle child's 1:63.

## (j) The cached region (kept, item 3 step 2)

**Decision** (manager, 2026-12-11): keep it, on the measurement against `t3/arena-min-nocache` (`b7e6b86e378`, kept as a branch so the measurement can be repeated; results in `artifacts/arena/min/nocache/results.md`). That variant enters under the lock and returns a reset region to the free list.
- 12-thread reset loop: 3.5 to 10 times the scopes per second with the cache (1 KB: 2.6 M/s against 0.27 M/s on workstation, 2.1 M/s against 0.28 M/s on server; 100 KB: 647 K/s against 178 K/s, 546 K/s against 171 K/s).
- Scoped ASP.NET endpoint at 256 in flight: 4 to 7 % more requests per second with the cache (workstation 38,557 against 35,946; server 39,258 against 37,727).
- No memory saved by dropping it.

**Invariants** (the comment at `arena_state::cached` in `gcpriv.h` is the reference; this is its mirror). While a state's `cached` is not null, its region:
- **I1** is held by that state alone. Not by its open scope (`cached` is null while a scope is active or spilled: enter takes it, reset stores one only when there is none), by no other state, on no free region list (`heap_segment_containing_free_list` null), and on no generation's list. `heap_segment_flags_arena` is set only on a region just taken from the free list (`arena_get_new_region`, `arena_cache_fresh_region`) and cleared only by the two ways out (`arena_release_region` to the free list, `arena_fold` to gen0).
- **I2** is empty: `allocated == mem`, `next == null`.
- **I3** has escape byte CLEAN when `arena_safe_p`.
- **I4** belongs to the state's heap (server GC).
- **I5** has no allocation context pointing into it (nothing is parked since item 3 step 3).
- **I6** is counted in its heap's committed bytes through the state.

**Transitions**, and what serialises each:
- **T1 reset stores** the scope's only region, emptied (`arena_reset_scope`). Owning thread, cooperative mode; no lock when the scope had at most one region, else under `more_space_lock_soh`. The quantum is trimmed first.
- **T2 enter takes it** (`arena_enter`). Owning thread, cooperative mode, no lock. Or under the lock, when the no-GC region setting forced the locked path and a GC ended it during the wait.
- **T3 GC start releases it** at a blocking gen2 GC, or at any GC if the thread entered no scope since the previous one. EE suspended.
- **T4 thread detach releases it.** Owning thread under the lock (server GC re-reads it under the lock).
- **T5 poison mode** (`GCArenaPoisonReset`) quarantines the reset region and caches a fresh one from the free list. Under the lock.
- **T6 heap count change** moves it to a heap in service (`arena_rehome`). EE suspended.

**Why the lock-free T1 and T2 cannot race:**
- Only the owner and code running with the EE suspended (T3, T6, the committed count) touch the field.
- The owner does T1 and T2 in cooperative mode without reaching a GC-safe point.
- No other thread can reach the region: it is on no free list (I1), on no generation, and only the owner's context points into it.
- The no-GC setting read without the lock changes only with the EE suspended.

**Checks, fatal in every build:**
- `gc_heap::arena_check_cached` at T1, T2, T3, T4, T5 and T6: I1 as far as one region shows it (flag, free list), I2, I3, I4.
- A reset of a state that already has a cached region.
- `arena_check_no_context_in` at every release (I5).
- I1's "no other state" and "no generation" rest on the flag argument (checking them needs a walk).

## (l) The reset decision against other threads (audit of 35659b8a19b, "ARM64 item 3")

**Claim checked (manager's reading, confirmed against the code):** a reset cannot race a store by another thread, on any ISA.
- **The claim:** another thread T2 can be the first to record an escape after the closing thread T1 has read the escape byte.
- **Refuted because:** every path by which T2 obtains a reference to an object of T1's scope passes through a store that T1 itself executes, or runtime code on T1's thread executes for it, into memory outside the scope's region. That store sets the region's escape byte in T1's own program order, before T1's close reads it. Later stores by T2 only set a byte that is already set.

**Why every path starts with T1's store:**
- Only T1 allocates in the scope's regions. An arena allocation is served only through the allocating thread's own context (`gc_heap::arena_of (acontext)`, `allocation.cpp:3970`; `arena_try_allocate`, called at `allocation.cpp:3980`). No other thread's context points into them (I5 in (j); `arena_check_no_context_in`). So at the start only T1 holds references into the scope, in its registers, stack and the scope's own objects.
- A reference moves to another thread only through memory that thread can read:
  - the GC heap outside the region;
  - a handle;
  - a sync block entry;
  - native memory;
  - T1's stack, read through a raw pointer.
- Each case:
  - **Heap stores.** The JIT write barrier stores first (`jithelpers_fastwritebarriers.S:389`) and then sets the byte to `GC_ARENA_ESC_STORE` when the reference is in an arena region and the destination is in another region (`:486-494`). The C++ paths go through `ErectWriteBarrier` → `ArenaNoteStore` (`gchelpers.cpp:1390`, `gchelpers.inl:38-61`), and the bulk copy card setter through `InlinedSetCardsAfterBulkCopyHelper` (`gchelpers.inl:142-146`). `Interlocked.Exchange` / `CompareExchange` on references are FCalls that call `ErectWriteBarrier` after the exchange (`comutilnative.cpp:1510-1535`). The reference is visible to other threads before the byte is set, but T1 sets the byte before it returns, so before its close, which is all the decision needs. The barrier sits on every heap store stock CoreCLR needs a card for; a store without a barrier would already be a GC hole in stock.
  - **Handles:** every non-null handle store runs `HndNoteArenaEscape` (`handletable.inl:36-52`, called at `:61`), whatever the handle type: strong, weak, pinned, dependent, and the handles the runtime creates for `Thread.Start`, exceptions and `Marshal`.
  - **Sync block entries:** `ArenaNoteSyncBlockEntry` (`gchelpers.cpp:1340-1356`, called at `syncblk.cpp:744`).
  - **Native memory:** a reference stored there without a handle is invisible to the GC (the object can move or die) and is outside the contract in stock too. So is reading a reference out of another thread's stack through a raw pointer (`Unsafe.AsPointer` on a local). Both are outside the contract here, as the catalogue's `raw/pointer-write` and `raw/copyblock` cases are labelled.
  - **Runtime code on T1's behalf** stores through the same paths: a `TaskCompletionSource` or an awaited task's continuation slot (heap store), `ExecutionContext`/`AsyncLocal` (heap), `Thread.Start`'s delegate (heap field of the `Thread` object, then a handle), exceptions (handles), `Monitor` (sync block entry).
  - **Async continuations:** the state machine box is stored into the awaited task by T1 before T2 can run it.
- **The closer's read:** `arena_exit` reads the escape bytes (`arena_escaped_p` → `arena_escape_byte`, a `VolatileLoad`, `allocation.cpp:6476`, `:6771-6772`). It reads them after every store T1 made in the scope, in T1's program order. That holds on any ISA for a thread's own stores.
- **T1's own roots** (stack, registers, thread statics, exceptions in flight) are the close check's job (`vm/arenaclosecheck.cpp`).
- **Objects created by another thread inside the scope's region:** none. Allocation by the runtime "for" T1 happens on T1's thread with T1's context.

**Store-catalogue cases that exercise a hand-off to another thread** (`ArenaStores`):
- `fresh/tcs-other-thread` (`ArenaStores.cs:1456`): `SetResult` from a second thread.
- `fresh/async-yield` (`:1433`): an async continuation that runs after the scope.
- `runtime/gchandle` (`:1827`), `runtime/weakreference-set`, `runtime/weakreference-target`, `runtime/dependent-handle`, `runtime/conditional-weak-table`.
- `runtime/monitor-control` (`:1948`).
- The `OtherThread` destination variant (`Variants.OtherThread`, `:372`): the destination object is created on another thread.

**Open for the frame-ownership step:** an `await` inside a scope whose continuation runs the exit on another thread closes that thread's state, not T1's. The argument above holds for whichever thread closes a given state, but the ownership rule decides which state that is.

## (m) ARM64: what enabling it would need (audit of 35659b8a19b)

Out of scope for shipping. The feature is compiled out on ARM64: the escape table (`allocation.cpp`, `arena_initialize_escape_table`), `FEATURE_ARENA_ESCAPE_BARRIER` (`gchelpers.h`) and the barrier flavour (`writebarriermanager.cpp`) are `TARGET_AMD64 && TARGET_UNIX`. So `arena_safe_p` stays false and every enter is inert. Enabling it would need:
1. **The escape store's ordering** (audit item 1). The escape byte is written with a plain store on both hot paths (`jithelpers_fastwritebarriers.S:493`, `gchelpers.inl:61`), neither release-ordered nor ordered before the reference store.
   - By (l), the reset decision reads only bytes the closing thread wrote itself, so program order is enough for it.
   - Any reader of escape bytes on another thread without an EE suspension (for example a background GC deciding about open scopes concurrently) would need the audit's fix: write the escape byte first with release semantics, then a full barrier, then the reference. The same goes if (l) ever stops holding.
   - On ARM64 the barrier itself also has to be written: an arm64 flavour with escape recording, and the region-shift patching.
2. **Fold publication** (audit item 2) is already correct on ARM64. The fold stores generation and plan generation, then `VOLATILE_MEMORY_BARRIER()` (`dmb ish`), then clears the arena flag. Readers (`interface.cpp`, `WhichGeneration` / `IsEphemeral`) load the flag, then a barrier, then the generation. No change needed.
3. Audit item 4 is benign. A concurrent barrier can set `GC_ARENA_ESC_STORE` on a region just folded and reset to `NONE`. That costs unconditional card sets until the region is reused as an arena, which resets the byte. It is not a correctness bug.

## (n) Independent review of 488a315573c (another model family, reading only)

**Verdicts:**
- Sound: the cached region, the hand-off argument (l), regions kept committed, the wrong-hint bound, the quantum retired at enter, and the refusal without escape recording.
- Unsound: fold at every collection (H1, H2).

**Outcome, one commit each:**
- **H1, confirmed and fixed** (`90d2061dbcf`). `garbage_collect_pm_full_gc` ran the arena pass on every heap's GC thread without a join.
  - Under server GC with DATAS off and provisional mode forced (`DOTNET_GCProvModeStress=1`), 5 of 6 runs stopped with `ARENA FATAL: cached region ... at GC start: it is not an arena region` and one hung.
  - With DATAS on (few heaps), 6 of 6 passed.
  - Now joined (`gc_join_arena_pm_full_gc`). `ArenaPmFullGc` passed 6 of 6 after.
- **H2, refuted by the code, guarded by a test** (`113465b4593`).
  - The arena pass at a GC's start runs before `gc1`, and `decide_on_compacting` runs in `gc1`'s plan phase (`plan_phase.cpp:4526`).
  - `arena_sparse_fold_p` is per heap (`PER_HEAP_FIELD_MAINTAINED`), set by the heap the region folds on.
  - `ArenaSparseGcStart`: 480 GC-start sparse folds, none left older, server and workstation, Release and Checked.
  - A race I first suspected in `arena_check_sparse_left` does not exist: the flag is per heap.
- **H3 and its part-5 note, confirmed in part and fixed** (`5014fb49dd5`).
  - A spill under `pause_no_gc` folded a scope's single empty region. `ArenaNoGcRegion`'s empty case was red in all four configurations before, green after.
  - The spill and the close no longer charge gen0's budget inside a no-GC region.
  - The holding case's charge did not end the region in the test's setup. The path exists (a negative budget makes the next allocation collect, and a collection ends the region, `should_proceed_with_gc`), and the rule is now that it never happens.
- **Comment corrections (a) and (b)**: `gcpriv.h` at `arena_state::cached`.
  - (a) `settings.pause_mode` does change outside a GC; the comment now says why a stale read is sound.
  - (b) `arena_enter` now takes the cached region before the scope becomes active, so I1 holds at every point (a reorder, not a comment).
- **Part 4: an idle heap kept its region demand.** `change_heap_count` now zeroes `arena_regions_taken` and `arena_region_demand` of the heaps going idle, after `arena_rehome`.

**Every arena routine that GC code calls, and its synchronisation** (checked for the H1 pattern):

| Routine | Called from | Synchronisation |
|---|---|---|
| `arena_on_gc_start` | `garbage_collect` (`collect.cpp`, the `joined_generation_to_condemn` block) | inside `if (gc_t_join.joined())`, one thread |
| `arena_on_gc_start` | `garbage_collect_pm_full_gc` | was unjoined (H1); now `gc_join_arena_pm_full_gc`, one thread |
| `arena_fix_thread_context` | `fix_allocation_contexts` (EE context enumeration) | each heap's GC thread, only for contexts that point into its own regions (`heap_of (alloc_ptr) == arena->heap`) |
| `arena_check_sparse_left` | `gc1`, after `plan_phase`, every heap | touches only its own heap's flag and regions; the shared counters are interlocked |
| `compute_basic_region_budgets` (keep rule) | joined budget pass | one thread |
| `arena_rehome` | `change_heap_count` | heap 0's thread, EE suspended, between the other heaps' joins |
| `arena_accumulate_committed_bytes` | `compute_committed_bytes_per_heap` | each heap counts only the states of its own heap; reads only |
| `arena_open_used_bytes` | `do_post_gc` (heap 0) | EE suspended, reads only |
| `arena_open_used_bytes` | `GetTotalMemory` | under `arena_enter_list_lock` |
| `arena_fold (…, true)` | `arena_on_gc_start` | always under one of the two joined sections above |

## (k) Independent review list (item 7)

Code the line review could not establish by reading; each entry names what the reviewer gets as input.
1. **The cached region** (`arena_state::cached`; `arena_enter`'s lock-free path, `arena_exit`'s lock-free reset, `arena_reset_scope`, `arena_on_gc_start`, `arena_thread_detach`, `arena_cache_fresh_region`, `arena_rehome`). Input: the invariants, transitions and race argument in (j), and the comment at `arena_state::cached`. The question: does every path that reads or writes `cached`, or the region it names, keep I1 to I6, and is the race argument complete?
3. **The fixes from the first independent review** (n): the joined arena pass at a provisional full GC (`garbage_collect_pm_full_gc`), the no-GC rules in `arena_fold` and the spill, and the cached-region ordering in `arena_enter`. Input: (n) and the tests named there.
2. **The reset decision against other threads** (`arena_exit`'s read of the escape bytes; every escape-recording store path). Input: the argument in (l) with its `file:line` list. The question: is there a way for another thread to obtain a reference to a scope object that does not pass through a store by the closing thread (or runtime code on its thread) into memory outside the region, short of what (l) names as outside the contract?

## Part 2 order

Decided by the manager, 2026-12-10, after the fold rules above:

1. **Done (see (g)).** The wrong-hint bound (was step 12): as decided, a majority over 16 closes (more than 8 folded), not a run of 8; a pause of 1,024 enters; counter 74. `ArenaFoldPressure` became its test (`ArenaWrongHint` on `t3/arena-min-p2-tests` is superseded). It must turn `ArenaFoldPressure`'s server collection-count check green with the bounds as they are; that check stays red and visible until then. Its own test takes collections, time and peak committed under server GC. Record: with scopes on the server child did about 200,000 iterations in its 20 s cap against 480,000 in 0.2 s with scopes off.
2. Fold every open scope at every collection's start (was step 11, `ArenaFoldAtGc`); then re-check the rule of folding and the memory bound against it.
3. Enter under the lock without the cached region (was step 9), measured on both sides first: Release, alone, three repetitions, workstation and server GC; the scoped ASP.NET endpoint at 256 in flight (if usable on this branch) and a 12-thread loop of resetting scopes of about 1 KB and 100 KB; scopes or requests per second, pause share, peak committed.
4. Retire the gen0 buffer at enter (was step 10).
5. Frame ownership (was step 13, `ArenaOwnership`).
6. The reset budget: 4 x the gen0 budget, clamped between one gen0 budget and 1 GB, one gen0 budget at high memory load. With the finalizer test.
7. `check_for_full_gc` ahead of the arena branch.

The tests of steps 11 to 13 are on `t3/arena-min-p2-tests`.

