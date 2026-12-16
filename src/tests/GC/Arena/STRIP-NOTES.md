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

**Fixed on this branch, part 2:** the call is ahead of the arena branch in `try_allocate_more_space` (`gc/allocation.cpp`).
- It is safe: the function is the stock one, called with the same lock held as on the stock path. It only reads budgets and may set the approach event.
- The arena branch then runs as before.
- Test: `ArenaFullGcNotify` (workstation and server projects). It gives gen2 a consumed budget and exhausts gen1's (64 KB cap), registers for the notification, and allocates the same batches with scopes on and off; the approach point in bytes allocated must agree within the stated tolerance. Two closes in sixteen keep their batch (the scopes fold and charge the gen0 budget); the other fourteen reset. A scope that reset charges nothing, and the stock check's 2 MB gen0 gate could not open, so the test states a tolerance that covers the gate's later opening (only one eighth of the bytes charge gen0). With the check after the arena branch the scopes-on child gets no notification inside the measured loop.
- The first version of the test kept every batch, so every scope folded; the wrong-hint bound then paused the thread after three folds and the ordinary allocations that followed notified in both orders (green on the red build). The 2-of-16 schedule above keeps the scopes opening.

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

**Tried and measured (t3/arena-min-budget, merged at 07bbe97bad7):** 4 × the gen0 budget summed over heaps, clamped to [one gen0 budget, 1 GB], recomputed at every blocking GC's end. Against the same build with the fixed 1 GB (ed404d1590f, Release, 3 reps; `artifacts/arena/min/steps/budget/`):

| Workload | 4 × gen0 | fixed 1 GB |
|---|---|---|
| scoped ASP.NET `/heavy-sync-scoped` at 256 in flight, workstation | 29,394 req/s, pause share 20.5 %, ~2,280 GCs per 20 s | 38,313 req/s, 2.1 %, ~155 GCs |
| the same, server | 36,570 req/s, 6.8 % | 38,791 req/s, 0.95 % |
| 12-thread 100 KB reset loop, workstation | 61-168 K scopes/s, 28-33 % | 610-632 K scopes/s, 2.1 % |
| the same, server | 37 K/s, 28-30 % | 524 K/s, 1.4 % |

- At this machine's gen0 budget, 4 gen0 budgets is 11 to 16 MB: one GC per few MB of resets at request rates. Every GC also folds every open scope, so the cost compounds.
- A finalizable object dropped outside the scopes every 20 ms (the loop's finalizer probe): with 1 GB, p50 9-13 ms, p99 20-27 ms, max 36-45 ms, all finalized; nothing starved in these workloads, which collect often anyway.

**Decided (manager, 2026-12-11), as implemented (`arena_update_reset_gc_budget`):** the reset budget is a **fixed 1 GB backstop**, and **one gen0 budget** (summed over heaps) at or above the high memory load threshold (or low memory). It is set at each blocking GC's end; the initial value is 1 GB.

**Rejected:**
- A collection whenever finalizable objects are pending: a real server creates them continuously (sockets, handles), so it would collect nearly as often as the rule above.
- A time-based floor, or a larger multiple of the gen0 budget: tuning numbers with no principle behind them.

**The reasoning:**
- In stock .NET a collection is triggered by allocation that counts against the gen0 budget. A program that allocates little collects rarely and its finalizers wait accordingly; finalization timing is not a guarantee.
- A reset scope's bytes are memory reused, not allocation that needs collecting, and everything allocated outside scopes still charges gen0 exactly as in stock.
- So a program that allocates mostly inside resetting scopes behaves like a program that allocates less, which is the benefit, not a behaviour change.
- The 1 GB backstop bounds the extreme (a program allocating only inside resetting scopes).
- Under memory pressure a collection is what returns memory, hence one gen0 budget there.
- This reverses the proposal at the top of this section (relate the budget to the gen0 budget), on measurement.

**Tests:** `ArenaResetBudget`, one case per project:
- `backstop` (workstation and server projects): a program allocating only inside resetting scopes gets a collection within 1 GB of resets, plus 64 MB of slack (a dropped finalizable object is finalized).
- `high-load` (`ArenaResetBudgetHighLoad`, `...HighLoadServer`): a 256 MB hard limit, `GCHighMemPercent=1` and gen0 at 1 MB per heap. The object is finalized within 20 gen0 budgets, far below the backstop.
- Both report the finalizer probe (MB reset and ms to the finalizer) as a number, not a bound.
- `ArenaRouting`'s reset-budget sub-test expects at least one gen0 GC per 1 GB reset.
- `ArenaFullGcNotify` (the `check_for_full_gc` move, which stays) is unchanged.

## (f) Rules of folding

**First quantum (commit `0ce37f2ed63`).** The first quantum a region hands out is the ordinary allocation quantum; later ones are the arena quantum. A scope that allocates little commits, and if it folds is charged, what an ordinary thread's quantum would have cost, no more. Before it, a scope's first allocation committed 32 KB (commit 3 removed the size hints that had hidden this), and `ArenaFoldPressure` saw about 4 times the candidate's gen0 GCs per iteration.

**A fold may not leave a region in an older generation that holds less than it keeps committed.**
- Rule: a region folded while sparse (allocated under half of its committed bytes, after the tail decommit) is marked, and may not be swept into gen2. Its heap's next ephemeral GC compacts (`decide_on_compacting`, `arena_sparse_rule_compacts_p`, only where the stock decision sweeps; counter 79). A dense folded region is left to the stock decision: step 11 folds every open scope at every GC, and those regions can be dense with live data, where compacting would cost pause and stock sweeps.
- Full GCs (`t3/arena-sparse-fold-fix`): a full GC is not compacted for a region marked in gen0. Its sweep promotes the region to gen1 only; `arena_check_sparse_left` keeps the mark there (`heap_segment_flags_arena_sparse_gen1`, `arena_sparse_gen1_p`), also across gen0 GCs, which do not condemn it, and the heap's next GC that condemns gen1 compacts it out. A full GC still compacts when a marked region is already in gen1 (no gen1 GC since the full GC that swept it there), because its sweep would promote it to gen2. So no sweep puts a marked region in gen2, and a compaction clears the mark (counted in 80 if the region stays sparse, as before).
  - Why: every GC folds the scopes open at its start, so a server that keeps scopes open had a sparse fold before every full GC, and the rule compacted every one. The worldsim game server (split mode, 1,000 clients, workstation non-concurrent GC, `c2ec6de3908`): 14 of 14 gen2 GCs compacted with scopes on (mean 105.7 ms) against 3 of 12 with scopes off (80.5 ms); p99 rose from about 72 ms to about 107 ms. Scopes off with compaction forced gave about 116 ms. Its gen2 GCs are started by large-object allocation.
  - Test: `ArenaSparseFullGc` (gen1-then-gen2 pairs: the rule changes no gen2 GC; gen2 pairs in a row: the second compacts where the first swept; counter 80 unchanged).
- Destinations (`t3/arena-sparse-fold-fix`, `f0f1ff4faf4`): a compaction does not use a marked region as a destination (`arena_plan_leave_sparse_dest`, called by `allocate_in_condemned_generations` when its allocation region is a marked region it has not allocated in). A compaction slides survivors toward the front of the plan walk, so no destination may be ahead of the plug being planned.
  - The plug is past the region: the region's own survivors are all planned elsewhere. Without pinned survivors it is planned empty, counted with `process_remaining_regions`'s empty regions (`arena_plan_skipped_regions`), freed, and the destination moves on. Counter 88.
  - The plug is in the region: an empty free region is linked in front of it and becomes the destination. Nothing in it is ahead of any plug. When it fills, the marked region is reached again. Counter 89.
  - A region with pinned survivors (or with none left on the free list) stays a destination, as before: its pins stay in place and the pinned-plug queue walks it.
  - Why: with full GCs deferred to the next gen1 GC, that compaction runs after the scope's data has died, and the plan phase filled a generation's regions in list order. The first marked region took every survivor and stayed sparse in gen1 or gen2: counter 80 at 17 to 77 in `ArenaSparseGcStart`, and counter 81 at 26 to 70 in `ArenaFoldPressure` (`6c4cdf8b9e3`). Moving marked regions to the end of gen1 after the sweep (`6c4cdf8b9e3`) is reverted: the order no longer matters.
  - Gated on the heap's `arena_sparse_fold_p` and `arena_sparse_gen1_p`, which only a sparse fold sets: with scopes off the plan phase is stock.
- Server GC moves regions between heaps (`0b1691082ad`): `equalize_promoted_bytes`, after every mark phase and at a heap count change, and `change_heap_count`, which hands the generations of idle heaps to others. A marked region moved to a heap with clear flags was not compacted, not skipped and not checked: it was promoted in place, and counted only once that heap folded again (counter 80 at 2 to 4 in `ArenaSparseGcStart` on server GC, counter 81 at 19 to 24 in `ArenaFoldPressure`'s DATAS children). `arena_sparse_flags_rehome` sets the flags from the regions' marks after both moves; it walks gen0 and gen1 only if some heap had a flag set.
  - Measured at `0b1691082ad`: acceptance rows for `ArenaSparseGcStart`, `ArenaSparseFullGc`, `ArenaFoldCharge`, `ArenaFoldPressure`, `ArenaFoldAtGc`, `ArenaCollectionFolds`, `ArenaEmptyClose`, `ArenaFoldPinned`, `ArenaBgc*`, `ArenaReuse` and `ArenaEscape` all pass (140 rows). Counter 80 is 0 in every `ArenaSparseGcStart` and `ArenaSparseFullGc` server row and in every `ArenaFoldPressure` child. Peak committed in `ArenaFoldPressure`'s server alt scopes-on child, 3 clean runs each: 11, 13 and 11 MB against 13, 13 and 13 MB with the GC at `a7d8efc31c4`. Worldsim, 1,000 clients: split p99 median 63.74 ms against 70.66 ms off, 45,912 against 40,785 cmds/s, counter 80 at 0 or 1 per run (worldsim-stress `results/desktop-0b16910/sparse-fix-2`).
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
  - "Nothing allocated" means the scope holds no object, whether or not it took its thread's cached region at enter (`gc_heap::arena_no_object_p`). Such a close folds nothing, charges nothing, leaves the region cached, and moves neither the fold nor the reset counters.
  - Until `f5a723a910b` only a scope with no region closed empty. One that had taken the cached region (any scope after a reset) and allocated nothing was folded: its empty region went to gen0, charged, and the close counted as a fold in the history. The EE's check does not run for a scope with no object (`arena_get_close_ranges` returns no range), and the unchecked exit folded. So empty scopes after resets paused threads whose hints were right, and each cost a fold.
  - Test: `ArenaEmptyClose` (fixed sequences of empty, resetting and folding scopes on one thread; every enter must open or be inert as the rule says with the empty scopes left out; an empty scope folds no region and keeps the cached one). Red at `f5a723a910b` in all four configurations ("an empty scope folded a region at its close").
  - Not changed: a thread that exits with an empty scope open still folds its region (`arena_thread_detach`); that goes with the ownership step (O5).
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
- **Workloads whose GCs can fold an open control scope:** 1 fold per 15 resets, i.e. one fold per 16 closes with one GC fold of margin; `ArenaFoldPressure --mix alt` moved to 1 per 31 after the reset budget began starting gen0 GCs between its folds (two GC folds in one window). Applies to `ArenaRouting`'s stress, `ArenaCloseCheck`'s site-tier, `ArenaFoldPinned`, and `ArenaRegionDemand`'s burst.
  - `ArenaFoldPressure`'s oracle child needs 1 per 63: its large objects start a gen2 GC every few iterations, about 5,800 per run. Measured in Release: at 1 per 15 it paused 3 times a run, at 1 per 31 once in 3 runs, at 1 per 63 not in 3 runs.
  - At `f5a723a910b` that child still paused a worker in 2 of 11 Release runs under workstation GC (1 of 12 when re-measured: one deliberate fold and two control scopes folded by collections within 16 closes). The mix stays at 1 per 63; the check became exact instead of "counter 74 = 0":
    - Every worker of every scopes-on child keeps the bound's rule itself (`Bound` in `ArenaFoldPressure.cs`: 16 closes, more than 2 folded, 1,024 inert enters) from what it sees: whether each enter opened, and whether each close reset (`GC_ARENA_LAST_CLOSE_RESET`). **Every enter must open or be inert exactly as the rule says**, and counter 74 must equal the rule's total.
    - The alternating scopes-on children (`--explained-pauses`: the oracle child, and since `9cac76d7bbd` the plain ones under server and workstation GC) may be paused, and then only with control scopes that did not reset in the tripping window (never on their deliberate folds alone), and for at most 1 % of their enters, so a run that mostly pauses still fails. "Counter 74 = 0" there was the approximation the model replaces. The reset-only child still requires counter 74 = 0.
    - Why the plain alternating children too: at `9cac76d7bbd` one Release run of three paused both server alternating children (1 fold per 32; 2 pauses with DATAS, 1 without), each pause a deliberate fold followed at once by two control scopes that collections folded.
    - **Unexplained:** the number of scopes collections caught open in the server alternating child (counter 8, same build, same machine, Release, DATAS on) varied from run to run: 418, 615 and 1,062 (the paused run), with 1,833, 1,459 and 1,283 gen0 collections; without DATAS 254, 180 and 704. The paused run caught about twice as many scopes with fewer collections.
    - The model is exact only while no scope spills for lack of a region (counter 73; 0 in every recorded run): `GC_ARENA_LAST_CLOSE_RESET` cannot tell a spilled scope that held nothing (not recorded) from a fold. A failing enter prints counter 73.
    - It prints each pause (`PAUSE worker ... last 16 closes ...`).
    - Shown red: with the rule's pause set to 1,023 enters or its threshold to 3 in the test, the child fails at the first enter that differs.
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
- **Measured** at 359ef755320 (fold at every GC), 2026-12-11, Release, server GC with background GC off, `/heavy-sync-scoped` (about 172 KB per scope, one scope per request), the server process on 8 of the machine's 12 hardware threads (6 cores), 3 runs of 20 s each at 64 and at 256 in flight:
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

## (o) T4: the first quantum at enter

**Rule** (`gc_heap::arena_hand_first_quantum`, called by both paths of `arena_enter` that take the cached region): the scope's first quantum is handed out at the enter, in the cached region, without a lock. It is exactly what `arena_try_allocate` would hand out first there (the ordinary allocation quantum), cleared as `adjust_limit_clr` clears it (only below the region's `used` mark), and counted on the context and in `arena_unlocked_alloc_bytes`. So a scope that allocates less than a quantum takes no allocation slow path and no lock at all.
- Not handed out: in a no-GC region, when the region is not committed that far, or when the thread has no cached region (its first scope, or after a fold or a GC released it). The first allocation then takes the slow path as before.
- The other half of T4, the thread's retired gen0 span going back into its context at the close (`arena_take_back_gen0`), was already on the branch (part 2, step 4).
- Why no lock is needed: the owning thread in cooperative mode, a region that is the state's alone (I1 of (j)).
- An empty scope still closes empty: its handed quantum is trimmed back, `arena_no_object_p` reads the context's pointer.
- Counter 75: scopes whose first quantum was handed out at the enter.

**Test:** `ArenaEnterQuantum`: scopes under 1 KB take no arena slow path (counter 34) and get their quantum at the enter (75); every object reads zero as allocated although the scope before filled the same memory with 0xFF, also after scopes larger than a quantum and after a first object larger than the quantum or a large object; the thread's allocated bytes are the same inside a scope as outside, and 0 across an empty scope; a gen0 GC right after the enter leaves the scope open.

**The allocation tick** (`gc_heap::arena_settle_enter_quantum`, `arena_report_tick_pending`). `GCAllocationTick` and `allocated_since_last_gc` are per-heap figures kept under the allocation lock by the slow path (`update_alloc_info`), which a scope within its first quantum never takes.
- The bytes of first quanta are carried in the thread's state (`tick_pending`) and join the figures of the heap whose lock the thread next holds on a gen0 slow path; the allocation made there fires the tick with its own type, as stock does.
- A quantum the scope outgrew counts whole, as stock counts quanta. One the scope stayed within counts what was used of it, settled wherever the context leaves the quantum without a slow path (reset, fold, a GC's fix of the context, a divert, thread detach). Leaving it unsettled is fatal in every build.
- Once 100 KB (one tick) are waiting, the next enter hands out no quantum, so that scope's first allocation takes the slow path and reports them: one slow path per 100 KB of small scopes.
- Dropped: what is still waiting when the thread dies (under one tick).
- Before T4 a scope under one quantum reported a whole quantum each time, several times what it allocated; now it reports what it used.
- Test: `ArenaAllocTick` (an `EventListener` sums the tick amounts fired on the allocating thread): the ticks must cover between half and twice the thread's allocated bytes, for 32 MB allocated in scopes of about 0.5 KB.

## (p) Ownership: a token per scope (step 3)

Design: `docs/ec-ownership-design.md` (copied from `t3/arena-async` `b55c85a22f9`). What is on the branch, one commit per rule:

| Rule | Commit | What |
|---|---|---|
| O1 | `fafa511dbc1` | `ArenaScope` holds a token, (managed thread id << 32) \| a per-thread sequence number; `Thread._arenaScope`, `_arenaScopeSeq`, `_arenaScopeActive`, mirrored in `ThreadBaseObject` |
| O2 | `5d9157ca731` | `Dispose` closes the thread's scope only when its token is the thread's |
| O4b | `d6a253a704d` | an enter recycles an open scope that holds no object (counter 76) |
| O4 | `6869580773c` | an enter recycles a spilled scope; a fold by a GC or a spill is recorded for the wrong-hint bound when it happens (H4), and `spill_folded` is gone |
| O3 | `e330c5963cf` | `arena_spill` and its QCall; the hook in `ExecutionContext.CaptureForSuspension`; no GC started (H5); counters 77 and 84 |
| O3, runtime async | `428694edc5f` | the hook in `RuntimeAsyncAwaitState.CaptureContexts`, only for a scope opened in the suspending activation (H1, H3); `Thread._arenaScopeActivation` |
| fix | `520b9e196e1` | `ArenaScope.Open` reads `Thread.CurrentThread` and the activation before the enter |

**Two defects found by running each rule's cases alone on its own build, both fixed:**
- The first O3 commit (`cc18d70a58c`, replaced by `e330c5963cf`) added its QCall out of order in a table that is searched by binary search: Checked asserted "is not registered in the QCall entrypoint table", Release took a segmentation fault at the first suspension inside a scope.
- `ArenaScope.Open` read its thread statics after the GC enter. A thread's first access to a thread static makes the runtime allocate its storage on the GC heap and keep it, so that object was the scope's and had escaped: a thread's first scope opened through `ArenaScope` was never empty and never reset. (A first guess, that the JIT's first compile of `Open` allocated in the scope, was wrong: a warm-up changed nothing.) This also explains the one close with a recorded escape that `ArenaPlumbing` showed with scopes on (its API section).

**Evidence** (the tests as at the branch head, each rule's cases with `--only`, Release and Checked, workstation and server GC, one exclusive lock call per run, 90 s timeout; exit code on the build before the rule, then on the rule's build):

| Rule | Cases | Before | Own build |
|---|---|---|---|
| O1 | `o1-token` | `84c69a9405c`: 1 x 4 | 100 x 4 |
| O2 | `o2-other-thread`, `o2-stale`, `o2-spilled-once` | `fafa511dbc1`: 1 x 4 (3 of 3 fail) | 1 x 4: only `o2-other-thread`, by the `Open` defect; 100 x 4 from `520b9e196e1` |
| O4b | `o4b-abandoned-empty` | `5d9157ca731`: 1 x 4 | 1 x 4, by the `Open` defect; 100 x 4 from `520b9e196e1` |
| O4 | `o4-abandoned-spilled`; `ArenaAbandonedScope` | `d6a253a704d`: 1 x 4; 1 x 4 | 100 x 4; 100 x 4 |
| O3 | `o3-suspend`, `o3-sync`, `o3-empty`, `o3-accounting` | `6869580773c`: 1 x 4 | `e330c5963cf`: 100 x 4 |
| O3, runtime async | the same with runtime async state machines | `e330c5963cf`: 1 x 4 | `428694edc5f`: 1 x 4 by `o3-empty` alone (see below) |
| the activation compare (H3) | `o3-not-awaited` | a scratch build of `428694edc5f` with the compare removed (never committed): 1 x 4, "the suspension of a call that was not awaited spilled the opener's scope (counter 84)" | `428694edc5f`: 100 x 4 |
| `Open` reads before the enter | `first-scope`, `o2-other-thread`, `o4b-abandoned-empty`, `o3-empty` | `428694edc5f`: 1 x 4 (4 of 4 fail) | `520b9e196e1`: 100 x 4 (old-style) |

**Known behaviour, runtime async:** a scope that suspends before it allocated anything folds one region. The `Suspend` helpers allocate the suspension's continuation objects and call `CaptureContexts` last, so those objects are the scope's when the spill runs. Old-style async captures first, and its empty scope gives its region back. `o3-empty` pins both. Moving the test to the top of each `Suspend` helper would remove it, at the price of five more edits to stock code; not done.

**Deviations from the design's test table:**
- No Checked-only hook breaks a rule: each rule's cases are shown red on the build before it, and the activation compare on a scratch build.
- The "call not awaited" row expects the opener's scope to reset. It cannot: the unawaited call's continuation is allocated in the scope and registered with its awaited task, an escape. The case checks that the scope does not spill, still allocates from the arena, and closes at its `Dispose`.
- The fatal `ARENA SCOPE WEDGED` check is not there: the enter recycles in the code path where it would have stood.
- Not written: the two-continuations (`WhenAll`) row, the `ExecutionContext.Run` row, the thread-exit row (O5; thread detach is unchanged) and the H7 race row.

**Semantic change (O4b):** an enter nested in an outer scope that has not allocated yet replaces it. `ArenaRouting` and `ArenaPlumbing` allocate in the outer scope before the nested enter.

**The tests fail promptly:** every wait in `ArenaOwnership` and `ArenaAbandonedScope` is bounded at 20 s. Before that, a failing `o2-other-thread` left a foreground thread waiting and the process sat until the run's 600 s timeout, holding the machine lock.

## (q) Integration of the lanes (step 4)

**What was put together**, on T4 and ownership: lane C (`t3/arena-min-free` `3f851d61bc7`, 7 commits) and lane B (`t3/arena-min-bgc` `97455f1b1e1`, 6 commits), each commit picked in order.
- Lane B's stock-code fix (a background GC that does not start releases the `last_bgc_info` slot it claimed, `collect.cpp`) is a commit of its own, ahead of lane B's first commit.
- Counters: lane B's 75 to 77 became 85 to 87 (enters made inert by a background GC, barrier switches, scopes folded at a background GC's start); 75 to 77 and 84 are T4's and ownership's.
- `arena_spill` (ownership O3) passes lane C's deferred-decommit list to its fold and runs the decommits after it leaves the lock.
- Lane B's empty spill at the gate no longer sets `spill_folded` (removed by O4).

**Found by the first table on the merged head** (`3484e2d6724`: 153 PASS, 16 FAIL of 169):
- **Lane C, item 4, under server GC: a close ran its fold's decommits after the pacing GC.** That GC can already have returned the folded region to a free list or handed it on. Checked: asserts in the free-region and committed-bytes accounting; Release: segmentation faults (12 rows: `ArenaHeapCount`, `ArenaRouting`, `ArenaStores`, `ArenaCloseCheck`, `ArenaFoldPressure`'s server children, `ArenaBgc`, `ArenaBgcServer`). It reproduces on lane C's own head and build (`ArenaRouting`, server GC: Checked exit 134, Release 139) and not on the builds before the lanes or on lane B's. Fixed: the decommits run before the pacing GC, as on workstation GC.
- **T4 and `ArenaNoGcRegion`** (4 rows): a scope's first small objects after a no-GC region starts are served from the quantum handed out at the enter, so that scope holds objects when it spills, and the spill folds a region (charging nothing, the region does not end early). The test's empty case now makes its first allocation larger than any first quantum; a new case pins the first-quantum behaviour.

**The wrong-hint bound in the multi-thread stress sub-tests.** `ArenaRouting`'s `stress` and `ArenaCloseCheck`'s `threads`, `site-threads` and `site-threads-trace` required counter 74 = 0 where collections fold open scopes. Measured, `ArenaRouting` Checked workstation: 0, 3 and 7 failures in 10 runs on `1c9a1d32012`, `520b9e196e1` and `418116dfd3b`; with the `stress` sub-test alone 1 of 3 on `1c9a1d32012` too, and the same workload on every build (about 2.3 million closes, about 12,000 scopes folded by collections, 0 to 2 pauses a run). Their workers now keep the bound's rule themselves, as `ArenaFoldPressure`'s do (see (g)): each enter exactly as the rule says, counter 74 equal to the rule's total, at most 1 % of enters inert.
- **Not explained:** why the whole `ArenaRouting` test failed more often on the later builds than on `1c9a1d32012` when the `stress` sub-test alone shows the same rate; the merged head runs about 30 % more gen2 collections in that sub-test (368 to 382 against 278 to 297).

## (r) The campaign (`verify/acceptance.sh`), 12 Dec 2026

Every row is one exclusive lock call. Both campaigns: Release and Checked, workstation and server GC, background GC off and on (the `ArenaBgc` projects only on), Checked again with `DOTNET_HeapVerify=1`, the store catalogue's directions, three GC-stress rounds, the repository GC tree in six configurations and the JIT tree in two against the upstream baseline `6d574553e55`.

| | Campaign 1, `05f1533c22c` | Campaign 2, `ebb15534149` |
|---|---|---|
| All rows | 376 PASS, 124 FAIL of 500 | 460 PASS, 40 FAIL of 500 |
| Plain rows (background GC off, no heap verification) | 148 PASS, 0 FAIL | 147 PASS, 1 FAIL |
| Background GC on (no heap verification) | 139 PASS, 13 FAIL | 137 PASS, 15 FAIL |
| Heap verification | 54 PASS, 90 FAIL | 136 PASS, 8 FAIL (all 8 are background-GC-on rows that fail without it too) |
| Store catalogue with the barrier copy off | 0 of 4 | 0 of 4 |
| GC-stress rounds | 0 of 9 | 0 of 9 |
| Tree runs and comparisons | no tree ran (script fault); the comparisons passed with 0 tests | 8 of 8 ran; 5 of 8 comparisons pass |

**Fixed between the two:**
- **Heap verification:** `arena_take_back_gen0` put a span back into a context that heap verification had filled with 0xcc (a free object's contents), clearing only its header. Since `35659b8a19b`, so in the published phase 1 too; with scopes off it does not occur.
- **The script:** the tree rows could not run from a prebuilt copy outside the runner's own directory, and a comparison of zero tests passed.

**What still fails in campaign 2 (40 rows), by cause:**
- **Background GC on, 23 rows (15 and their 8 heap-verification twins), all test assumptions, no crash:**
  - `ArenaFullGcNotify` and `...Server`, 12 rows: "a child did not reach the notification"; its scopes-off child fails too, so the test assumes background GC off.
  - `ArenaRouting`, 4 rows: its rule check cannot tell an enter the background-GC gate made inert from one the bound made inert (3 rows), and under heap verification 2 % of the enters were inert (1 row).
  - `ArenaEnterQuantum`, 3 rows (server): "gc-after-enter: the scope was not reset".
  - `ArenaHeapCount`, 3 rows (server): the bound paused a thread (2), "no arena state was re-homed" (1).
  - `ArenaBgc`, 1 row: the bound paused a worker in its test 1 (about 1 run in 25); its other failures in that run cascade from the process-wide counter.
- **Store catalogue with the barrier copy off, 4 rows:** the script expects exit 100, the test exits 1 ("not exercised: ... the plain control scope did not reset"): no scope opens there by design, and the two disagree about what that run should return.
- **GC-stress rounds (`GCStress=0xC`), 9 rows:** `ArenaReuse` "counters 1/2 did not grow by the scope count", `ArenaEscape` "the scope did not open", `ArenaCloseCheck` "the wrong-hint bound made 18 (24) enters inert". Not looked into further.
- **GC tree under server GC, 3 comparisons:** one test, `GC/API/GC/GetConfigurationVariables`, aborts on the Checked root with the DATAS assert `dynamic_heap_count_data.new_n_heaps != old_n_heaps` (`dynamic_heap_count.cpp:1029`), with scopes off, on, and on with background GC. It passes on the Release root and on the upstream Release root, and fails the same way on `f5a723a910b` and `520b9e196e1`. The baseline was recorded under workstation GC; whether upstream's own Checked build asserts there is not established (no upstream Checked root at hand).
- **`ArenaCloseCheck` Checked server, 1 row:** "threads: the wrong-hint bound made 1024 of 10130 enters inert, more than 1 %". The pause itself was as the rule says; the 1 % floor was wrong for a sub-test of 10,000 enters, where one pause is 10 %. The floor is now 1 % or one pause, whichever is larger (also in `ArenaRouting`).

**The trees, campaign 2:** GC tree, workstation GC: 112 tests, 112 pass, 0 regressions with scopes off, on, and on with background GC. JIT tree: 3,907 tests, 3,751 pass, 0 regressions against the baseline, scopes off and on.

## (s) After campaign 2: the manager's decisions, the cross-family review, and what was found (12 Dec 2026)

**The failing rows of campaign 2 (40), by decision:**
- **`ArenaFullGcNotify`/`Server` with background GC on (12): not applicable.** Full-GC notification is not supported with concurrent GC in stock .NET; the test's scopes-off control child times out too. `acceptance.sh` gives the verdict N/A only when the row's own log shows that, and prints the reason. In one row of campaign 2 the scopes-on child got the notification and only the control timed out; that is N/A as well, and the reason says which case it was.
- **`ArenaRouting` with background GC on (4): the test's copy of the rule could not tell an enter a background GC made inert from the bound's pause.** The GC now reports, per thread, how the last enter ended and how many folds and resets it recorded (`GC_ARENA_LAST_ENTER`, `GC_ARENA_NOTED_FOLDS`, `GC_ARENA_NOTED_RESETS`), and `ArenaRouting`, `ArenaCloseCheck` and `ArenaBgc` (all five tests) replay exactly those records. The bound itself is unchanged.
- **Store catalogue with the barrier copy off (4): the script was right.** The test now checks the inert contract there and exits 100.
- **GC-stress rounds (9): safety only**, with the reason in the script. `ArenaEscape`'s "the scope did not open" was the bound (counter 74 = 1, counter 85 = 0, no other inert enter).
- **GC tree under server GC (3 comparisons, one test): stock.** `GC/API/GC/GetConfigurationVariables` asserts `dynamic_heap_count_data.new_n_heaps != old_n_heaps` (`dynamic_heap_count.cpp:1029`) on the upstream Checked root of `6d574553e55`, 3 runs of 3 under server GC, and passes 3 of 3 there under workstation GC. The comparison lists it as known stock for the server labels only.
- **Runtime async spill position:** left as pinned (`o3-empty`). Follow-up for the async branch: with the spill check at the top of the five `Suspend` helpers an await-first scope would fold nothing.

**Investigated, tests not changed (manager's decision pending):**
- **`ArenaEnterQuantum` "gc-after-enter: the scope was not reset" (3 rows, server, background GC on): by design.** The test's forced gen0 collection was itself escalated to a background GC (the background GC's index equals the last GC's index, gen2 +1). The scope held no object, so it stayed active; its first allocation while the background GC ran spilled it (`arena_try_allocate` at the gate), and its close is then not a reset and records nothing. With background GC off: 0 of 200 such scopes.
- **`ArenaHeapCount` "no arena state was re-homed" (1 row): chance.** A shrink re-homes only the states on the heaps going idle. In 6 runs 2 of 34 shrinks re-homed nothing; the failing run had 2 shrinks. The Checked asserts that every state is on a heap in service did not fire.
- **`ArenaHeapCount` "the wrong-hint bound made 1024 enters inert" (2 rows, background GC on): by design.** At the pause, both paused workers of a probe run had, in their last 16 recorded closes, a fold at a background GC's start plus two more folds (another background GC's start, a blocking collection, or the scope's own escape). The 15 control scopes the test runs after a fold were inert while the background GC ran (80 to 221 enters) and record nothing, so they did not dilute the history. 1 run in 8.
- **`ArenaRouting` Checked server with background GC on (2 rows on `21bbebe6c2d`): the same mechanism.** The rule holds exactly (counter 74 equals the rule's total, 28 and 13 pauses), but 2.0 % and 2.4 % of the enters were inert, over the 1 % floor; 195,400 and 61,779 enters were inert by a background GC. The floor is not loosened.

**Cross-family review of `f5a723a910b..a518e9550e1` (DeepSeek), three findings:**
1. **A fold's deferred decommit was not in its charge or its sparse test.** Fixed; `ArenaFoldCharge`. Before (runtime of `a518e9550e1`): 116 folds of 48 KB to the first collection, 34 % of a 16 MB gen0 budget, every fold counted sparse. After: 315 folds, 92 %, none sparse.
2. **The ownership token repeated across threads** (managed thread ids are reused, the per-thread sequence restarted at 1). Fixed: tokens come from one process-wide 64-bit count, handed to threads in blocks of 2^20 (`Thread._arenaScopeNext`); this also removes the 32-bit per-thread sequence, which came round after 2^32 scopes. `ArenaOwnership` `o2-reused-thread-id` fails on the old runtime ("disposing a dead thread's scope value closed the first scope of the thread that got its managed thread id") and passes on the new one, 8 of 8.
3. **Counter 87 went by a collection-index mark.** The start pass now counts the scopes it folds and the background GC's start reports that number. No failing run was found for the old count.
- **Checked once, fine:** `WriteBarrierManager::Validate()` runs at every startup on x64 (`Initialize()`, `writebarriermanager.cpp`) and asserts in every build that the arena flavour's patch locations are 8-byte aligned; in the Checked object they are at offsets 8, 32, 48, 72 (`RegionToGeneration`), 112 and 152 from the function's start.

**The extra gen2 collections in `ArenaRouting`'s stress sub-test are not explained by finding 1.** Checked, workstation, the sub-test alone, same test binary, 3 runs each: 251 to 266 on `520b9e196e1` (before the lanes), 343 to 356 on `3484e2d6724` (lanes merged), 340 to 351 on `b0aa4b1131f`, 337 to 342 on `21bbebe6c2d` (with the fix). The lanes brought it (also 7 % more collections in all and 6 % fewer iterations); which lane is open.

**Under GC stress, a small array seen in generation 2 right after its allocation is promotion**, not a wrong answer: the one time it was seen, 17 collections (one of them gen2) had run between the allocation and the look; with none or one in between, 301 looks found generation 0.

## (t) Campaign 3, the owner's rule for collection-forced folds, and what the cross-check found (12 Dec 2026)

**Campaign 3 (`47444fecd50`): 494 PASS, 12 N/A, 7 FAIL of 513.** The 12 N/A are the full-GC notification rows with background GC on. The 7:
- `ArenaEnterQuantum` with background GC on (3): by design, see (s); the test now excuses exactly that case.
- `ArenaRouting` Checked server with background GC on (2): over the 1 % floor; gone with the owner's rule below.
- `ArenaEnterQuantum` Checked workstation, background GC off (1): the runtime's cast cache, below.
- GC tree, server GC, scopes on, background GC on (1): `GC/API/NoGCRegion/Callback`, below.

**The runtime's cast cache can fold a scope.** When a cast misses the cache and the table is full, `CastCache::TryGrow` (and `CastCache.cs`) allocates a larger table on the calling thread and stores it in the static `CastHelpers.s_table`. Inside a scope that table is a scope object stored outside the scope: a real escape, recorded as a store (counter 43), and the scope folds. Safe, and counted as one fold in the thread's history.
- Found from `ArenaEnterQuantum` "warm-up, scope 1: the scope was not reset" with no collection at all. A scratch build that prints what refers into an escaped scope at its close showed, in every failing run, slot 0 of the runtime's first statics array referring to an `int[102]` in the scope: 17 entries of 6 ints, the table grown from 8 to 16.
- In 100 runs with the table's identity read before and after every scope, 4 failed, all 4 with the table replaced inside the failing scope, and no scope failed to reset without that.
- Checked runtimes start the table at 8 entries (512 at most), Release at 128 (4,096 at most), so Checked rows show it. Whether it grows in a given scope depends on type addresses: 4 to 9 failures in 100 runs under every JIT setting tried.
- The same holds for anything the runtime allocates for itself inside a scope and keeps (thread statics storage was the earlier case, (p)).
- **Decided (manager, 12 Dec): known behaviour, no product change.** A runtime cache grown inside a scope escapes and folds it; it is safe and bounded by the wrong-hint rule, and other lazily grown runtime statics behave the same, so fixing one cache would not end it. In Release the cast table starts at 128 entries, so it is rare there. Follow-up only if benchmarks show folds from it. `ArenaEnterQuantum` excuses a scope during which the table was replaced, and nothing else.

**`GC/API/NoGCRegion/Callback` under server GC with background GC on is flaky on stock.** The whole merged GC test binary, Checked: upstream `6d574553e55` fails it 2 of 8 times ("Test #5 failed: NoGCRegion mode must be set"); this branch 1 of 5 with scopes off and 4 of 5 with scopes on (twice "Test #7 failed: Allocated memory exceeds specified memory for NoGCRegion mode", not seen on stock so far). Alone, the test passes 5 of 5 either way.
- **Settled: stock, not ours.** The merged binary runs it sixth, after five small tests, in one process. A reproducer that runs those six tests in one process fails as the tree does. 30 runs each, server GC, background GC on, Checked, arms interleaved, 4 at once (shared lock, load average 3 to 13 during the runs, the same for every arm):

| | pass | Test #5 "mode must be set" | Test #7 "allocated memory exceeds" | Test #9 "allocated memory exceeds" |
|---|---|---|---|---|
| upstream `6d574553e55` | 14 | 8 | 6 | 2 |
| ours, scopes off (`6ddb8bb015a`) | 15 | 3 | 6 | 6 |
| ours, scopes on (`6ddb8bb015a`) | 12 | 6 | 6 | 6 |

  "Test #7" shows on upstream as often as on either of ours, so it is the stock runtime's (the test races the finalizer thread that runs the no-GC region callback, and fails more the more the machine is loaded). The whole-tree samples earlier (1 or 2 failures in 2 to 8 runs) were too few to compare. No difference between the arms is resolved by 30 runs each (the largest, Test #5 8 against 3, is within chance). Listed as known stock in `acceptance.sh`'s tree comparison under the server background-GC label only, with these counts (manager's decision, 12 Dec).

**The owner's rule (12 Dec): a fold forced by a collection is not a wrong hint.** Only a fold the scope causes itself is recorded in the thread's history: an escape found at its close, or its own spill. A fold at a collection's start (blocking or background) and a spill at a background GC's gate are not recorded, and the close after one records nothing. The GC counts them per thread (`GC_ARENA_COLLECTION_FOLDS`).
- Why: with background GC on, the scopes a thread runs while a background GC is in progress are inert and record nothing, so they do not dilute the history; two background GC starts and one more fold within 16 recorded closes paused threads whose scopes were all correct ((s)).
- `ArenaCollectionFolds`: 64 scopes each folded by a blocking gen0 collection started inside it, and 12 by background GCs (over 64 MB of live gen2 objects: with a small gen2 the GC runs every gen2 collection it is asked for as a blocking one): no pause, nothing recorded. Three scopes that escape at their close still pause the thread for exactly 1,024 enters. Before the rule: "scope 0: the wrong-hint history recorded 1 folds".
- `ArenaRouting` Checked server with background GC on: 0 pauses (was 28 and 13 pauses, 2.0 % and 2.4 % of enters inert).
- **Known cost:** a thread whose scopes always outlive a collection is no longer paused, and pays a fold per scope. Measured (Release, 10 s, median of 3, K iterations a second): a loop whose every scope allocates 1 KB, starts a gen0 collection inside itself and allocates 1 KB more, so every scope is folded by its collection.

| | scopes off | scopes on, this rule (`6ddb8bb015a`) | scopes on, before (`47444fecd50`, paused) |
|---|---|---|---|
| Workstation, 1 thread | 8.06 | 7.37 (-9 %) | 7.43 of 7.81 (-5 %) |
| Workstation, 12 threads | 2.55 | 2.38 (-7 %) | 2.51 of 2.51 (0 %) |
| Server, 1 thread | 3.74 (3.50 to 3.97) | 4.74 (+27 %) | 3.97 of 3.39 (+17 %) |
| Server, 12 threads | 2.06 | 1.94 (-6 %) | 2.07 of 2.04 (+1 %) |

  - Before the rule the bound paused such a thread almost at once (counter 74 about equal to the iterations) and it ran as with scopes off. Now every scope opens and is folded (counter 8 equals the iterations): 6 to 9 % of a loop that is one collection per iteration, about 12 microseconds a scope on one workstation thread. Server GC with one thread is faster with scopes on in both builds and varies more; not explained.
  - The 1 KB resetting loop is not touched by the rule (same figures on both builds). Scopes on against off, K scopes a second: workstation 1 thread 1,524 against 2,765; 12 threads 3,663 against 4,409; server 1 thread 1,532 against 2,431; 12 threads 4,415 against 2,907. Gen0 collections in 10 s: 159 against 7,269 on one workstation thread. A 1 KB scope costs more than the allocation it saves except on a loaded server ((g): the break-even is at 32 KB and more).

**The tests' copy of the rule is fed by what the worker sees, and the GC's record is checked against it.** Per close: reset (`GC_ARENA_LAST_CLOSE_RESET`), folded at the close, taken by a collection (`GC_ARENA_COLLECTION_FOLDS`), or empty (the thread's allocated bytes did not move). The GC's record of the history (`GC_ARENA_NOTED_FOLDS`, `GC_ARENA_NOTED_RESETS`) must move by exactly one reset, one fold, or nothing. In `ArenaRouting`, `ArenaCloseCheck`, `ArenaBgc`, `ArenaFoldPressure`, `ArenaEmptyClose` and `ArenaHeapCount`.
- **It found a recording defect at once** (Checked builds, `GCArenaVerifyClose`): a close that suspends the EE for the oracle did not look at the scope again after the suspension, so a scope a collection folded during that wait was recorded as a reset. `ArenaFoldPressure`'s oracle child, 8 of 8 Checked rows: "a scope closed not reset, 1 taken by a collection, and the GC recorded 0 folds and 1 resets". Fixed.

**`ArenaHeapCount`:** every worker checks after every enter and exit that its arena state is on a heap in service (`GC_ARENA_STATE_HEAP_IN_SERVICE`); the run continues, up to three times its length, while nothing was re-homed, and fails as not exercised if nothing was by then (no rerun); the rule check replaces "counter 74 = 0".

**The extra gen2 collections of `ArenaRouting`'s stress sub-test are explained: lane C's item 5 (128 KB commit chunks), now withdrawn.** A scope of about 106 KB kept a committed tail under `commit_min_th` (64 KB), which a fold charges and does not give back: 147.9 KB charged per fold against 112.0 KB with 32 KB commits; more allocation-triggered collections, more promotion, about 30 % more gen2. The bisect over lane C's picks (another worker, gen2 in the sub-test, Checked workstation): before 267 to 292, `a8f486c52ac` 289 to 303, `bc41db16e34` (item 5) 350 to 362, merged 347 to 362; the chunk at 32 KB on `3484e2d6724`: 273 to 286. Item 5's commit saving was never measured; it is withdrawn (manager, 12 Dec) pending a measured saving, and `arena_commit_chunk` is one quantum again. After the withdrawal (`8877dae3d02`) against before (`6ddb8bb015a`), the sub-test alone, Checked workstation, one test binary from current source, 3 exclusive runs each, interleaved, with a sampler that saw no other process above 20 % CPU during any run: gen2 263 to 270 against 316 to 344, all collections 2,605 to 2,663 against 2,720 to 2,803, iterations 144.8 K to 145.6 K against 136.5 K to 138.6 K; all 6 pass, no pause. (A first set of these runs used a test binary from before the owner's rule, whose copy of the bound counted collection-forced folds, and failed 3 of 6 on that; discarded.) What was measured here, before the bisect: Checked, workstation, the sub-test alone, one test binary, 3 runs each:

| Build | gen2 | all collections | iterations |
|---|---|---|---|
| Lanes' base `f5a723a910b` | 273 to 286 | 2,727 to 2,765 | 138 K to 141 K |
| Lane B `c5beecee0f2` | 257 to 270 | 2,589 to 2,732 | 127 K to 139 K |
| Lane C `3f851d61bc7` | 346 to 361 | 2,967 to 3,022 | 130 K |
| Before the lanes `520b9e196e1` | 280 to 289 | 2,660 to 2,667 | 146 K to 148 K |
| Head `9f307c8c1af` | 347 to 352 | 2,813 to 2,838 | 140 K to 142 K |
| Head with the chunk at 32 KB (scratch) | 297 to 312 | 2,677 to 2,715 | 145 K to 148 K |

- This test's folding scope allocates 80 to 110 KB. With the 128 KB chunk it ends with 136 KB committed and a tail under 64 KB, which is neither given back nor left uncharged: the fold is charged 136 KB where 32 KB chunks charged about 104 KB.
- Collections the GC starts for allocation: about 410 a run against about 235 with 32 KB chunks (GC start events by reason); the collector thread's own rounds are slightly fewer, so this is not the test going round faster. More of the gen1 collections it asks for become gen2 (230 to 255 against 144 to 176).
- By the rule of folding the charge is right (the memory is held until the collection). On this workload the chunk costs collections and 4 % of the iterations; item 5's gain was one commit per 128 KB for larger scopes. About 20 gen2 of the increase are not attributed. The review's finding 1 (the deferred decommit in the charge) is not it: these folds have no tail to give back.

**With one-quantum commits a 48 KB fold is still charged about 78 KB.** The fold charges what stays committed, and a committed tail under `commit_min_th` (64 KB) is kept, not given back: the same mechanism as item 5, smaller (`ArenaFoldCharge` on `8877dae3d02`: the first collection after 215 folds of 48 KB, 63 % of a 16 MB gen0 budget; 1 of 215 folds counted sparse, a region reused while still committed from its last use). An input to the follow-up the owner is considering: charge the bytes used, and leave commit and decommit to the GC's own policy. No product change now. `ArenaFoldCharge` now requires what the rule implies (at most the objects plus a kept tail under 64 KB: 43 % of the budget or more; at most one fold in 20 sparse) and still fails on the review's defect (34 %, every fold sparse).

**`ArenaBulkCopyBench` moves with code layout.** 1,000-element reference copy, Release, scopes off, ns per copy: stock 144; `f5a723a910b` 172; lane B 166; lane C 170; `520b9e196e1` 173 to 183; `3484e2d6724`, `418116dfd3b`, `05f1533c22c` 168 to 177; `ebb15534149` 228 to 232; `b0aa4b1131f` 176 to 177; `21bbebe6c2d`, `47444fecd50` 232 to 239. `ebb15534149` and `b0aa4b1131f` differ only by per-thread counters in the GC. With scopes on and no scope open: 1,030 on the lanes' base and lane B, 170 on lane C (its item 1), 233 to 239 on the head. `ArenaStoreBench`: 3.7 ns a store on the head, 3.9 on stock. `ArenaOffSame.sh`: 3 of 3.

**The 1 KB loop on `47444fecd50`** (K scopes a second, median of 3; T4 build `84c69a9405c` in brackets): workstation 1 thread 1,600 (1,577), 12 threads 3,726 (3,585); server 1 thread 1,601 (1,533), 12 threads 4,457 (4,242).

**The old Checked `find_next_marked` assert has an unknown cause and is open (12 Dec; revised 14 Dec).** It is rare, its three dumps share one signature, and it reproduces on unmodified upstream; the measured facts are below. The cause is unknown and under investigation.
- The record: `size (xl) > 0` in the GC's plan phase, seen once in about 1,540 runs on `e941af439d2` (red-team harness, case `hc-reset-pacing`), no dump. The re-loops of that time left 5 dumps; symbolized, all 5 were the EventPipe assert (`ep_buffer_write_event`), drafted for upstream separately, none this one.
- Reproduction: the harness ported to the final build (scratch, never committed: the plain enter, one switch, a stale nesting check dropped, the removed 1 MB reset-budget knob replaced by a high memory load, `GCHeapHardLimit=0x40000000 GCHighMemPercent=1`; and the arena entry points optional, so it runs on a stock runtime as plain allocation). Server GC, non-concurrent, `GCMaxHeapCount=2`, `GCDTargetTCP=28` (DATAS moves the heap count between 1 and 2), `RSV_MS=3000`, about 22 s a run, full dumps.
- Arms (interleaved where it says so, 4 at once, shared lock):

| Runtime | Runs | `size (xl) > 0` aborts |
|---|---|---|
| final `8877dae3d02` Checked, scopes on (156 alone, then 81 interleaved) | 237 | 2 |
| final `8877dae3d02` Checked, scopes off (interleaved) | 81 | 0 |
| upstream `6d574553e55` Checked (interleaved) | 71 | 1 |

- The signature, the same in all three dumps: a gen2 (or gen1) region, flags 0; heap 1 of 2 in a gen2 plan; an array of the workload's sequence (`byte[200 + (k & 511)]`, lengths 589, 682 and 516, payload zeroed, the previous object its predecessor in the sequence) whose method-table word has **bit 0x80 cleared** (0x...90 -> 0x...10, 0x...a0 -> 0x...20) and nothing else; and the header always at **page offset 0xfd0**, 48 bytes before a 4 KB boundary. `size (xl)` reads 0 because the cleared pointer lands 0x80 before the real method table. The GC itself uses only bits 0x1 and 0x2 of that word.
- The upstream dump has no matching symbols (its `.dbg` has another build ID and its build tree is gone), so it was matched by a scan of the whole dump for any rare word that becomes a very common method table once bit 0x80 is set: one hit in our dump (the known one), and in the upstream dump one at page offset 0xfd0 with the same shape (the `byte[]` method table, length 516); its crashing thread has the same stack shape (assert, plan phase, `gc1`, `garbage_collect`, the server GC thread).
- A read-only search of the product diff (another model family) found no write that can clear bit 0x80 in the heap: every heap write the change adds is a whole word or a zeroing range; the tables that do bit clears (`set_region_plan_gen_num`, `clear_card`) live in separate reservations.
- No sign that scopes raise the rate (2 in 237 on, 1 in 71 upstream).
- **A memory test.** A sweep of the test machine's memory (17 GiB, 2 passes, 9 patterns) reported one failing word, intermittent, with the identical signature: **bit 0x80 read as 0 after being written as 1, at page offset 0xfd0** (guest physical frame 0x5560b2). It is not established as the cause.
- **Conclusion.** The assert is not attributed to this change: it reproduces on unmodified upstream `6d574553e55` (1 in 71) as well as on the final build (2 in 237 with scopes on, 0 in 81 with scopes off). The cause is unknown and under investigation. The draft upstream report was never filed; nothing is reported upstream yet.
- **What it means for the other records.** Every run in these notes was made on this machine. The benchmark medians repeated across sessions (the final table's `on` and `on-rerun` rows).

**Workstation GC, 12 threads, every 1 KB scope keeps an object (benchmark, not pursued).** Scopes on ran 14,163 ns an iteration against 7,183 off, with 45 % against 72 % of the time in GC and 55 against 33 MB resident; at 100 KB a scope, and under server GC, there was no difference. The wrong-hint bound was active (6.75 of 6.77 million enters inert; 3 scopes open and fold per 1,011 enters per thread). Gen0 collections per iteration were the same as with scopes off; the loss was outside GC, with CPU cycles 2.2 times and instructions 1.17 times scopes-off, and DRAM fills 2.3 times: waiting, not work. Reading: under workstation GC each of those folds, and the region the thread's next scope then takes, runs under the one allocation lock every thread needs to refill its allocation context, so a high fold rate of tiny scopes serialises the threads (server GC has a lock and a free list per heap). Committed memory ratchets with that region turnover, since workstation keeps freed regions committed. The "Exit" time in that benchmark is not the cost of an exit: an inert enter makes no exit call there, and the interval only collects waiting. Not pursued (owner, 12 Dec): nobody wraps a 1 KB task in a scope, so this loop measures fixed costs, not a placement the design must serve. An escalating pause for repeated wrong hints was proposed and dropped with it.

**Campaign trimming (owner-approved, 12 Dec).** `ArenaFoldPressure`, `ArenaRegionDemand` and `ArenaFoldPinned` never ran a background-GC child: their children set their own GC mode, so the old bgc1 rows (and the other outer modes) were labels, not coverage. Background GC is covered by `ArenaRouting`, `ArenaCloseCheck` and the `ArenaBgc` projects. They now run one row per build and heap verification. Also dropped: the rows of the four server variants that equal their base project once the outer mode applies, `ArenaBgcServer`'s workstation rows (`GCHeapCount` is server-only), and the Checked full-GC notification rows with background GC on (one N/A row per project and GC mode remains); the GC and JIT tree runs go alongside each other. 527 rows become 441.

**`acceptance.sh --jobs N`** (the machine rule of 12 Dec): rows that only say pass or fail run N at once under the shared lock; the rows whose verdict depends on collection timing run alone; a shared row that fails runs once more alone and both rows stay in the table.

## (v) The cleanup list (owner-approved), 13 Dec 2026

Branch `t3/arena-cleanup` on `t3/arena-min` (`77c1a7ff503`), one commit per item. Code as of `57612b33a23`: Release and Checked builds green, both `libcoreclr.so` stamped `@Commit: 57612b33a23...`. The campaign ran on `5e03bd2b3c1`, two code commits earlier (see the end). Rows named below are `verify/acceptance.sh` rows.

**Defects.**
- **D1, a standalone GC built before the arena interface** (`ac5704ad9c4`). `ChangeWriteBarrierTo` called `IGCHeap::ArenaNoteBarrierFlavour` on every barrier change without the version test (`GCHeapUtilities::IsArenaScopeSupported`) that every other arena entry point makes; so did the hook-3 lookup in `SwitchToWriteWatchBarrier` (`GetArenaCounter`). Both make the test now. No red test: it needs a `libclrgc.so` built from a tree without the arena interface, loaded under this EE.
  - **The same skew in the other direction, found here and fixed (manager, 13 Dec; `57612b33a23`).** `GCToEEInterface::StompWriteBarrier` (`vm/gcenv.ee.cpp`, `WriteBarrierOp::Initialize`) read `args->arena_escape_table` and `args->arena_poison_fault` and wrote `args->arena_escape_barrier_installed` and `arena_escape_uncovered`. An older GC's `WriteBarrierParameters` ends before those fields: the reads were of whatever follows it on the GC's stack (a non-null word installed the arena barrier over a wild table), and the writes landed outside the GC's structure. The three places make the version test first; on an older GC no table is set and the stock barrier is installed. No red test, for the same reason.
- **D2, the escape table cannot be allocated** (`d121fd6b812`). `init_gc_heap` returned 0 and the process did not start. Owner's decision: scopes are off instead. `arena_initialize_escape_table` clears `arena_enabled_p` (and the oracle's and poison mode's switches, which depend on it), prints one `ARENA SCOPES OFF` line and the GC starts as with `GCArenaScopes=0`; `arena_safe_p` stays false and every enter is inert.
  - Hook, Checked and Debug builds only: `DOTNET_GCArenaTestFailEscapeTable=1` fails that allocation. `ArenaPlumbingNoEscapeTable` runs `ArenaPlumbing` with it (on a Release runtime the hook does not exist and the project is one more scopes-on run).
  - Red, Checked build with the hook and without the fix: "GC heap initialization failed with error 0x8007000E", exit 255, 2 runs of 2; the same build without the hook exits 100.
  - Green: `ARENA SCOPES OFF: the escape table (18691 bytes) could not be allocated; no scope opens`, `PASS active=False ... noEscapeTable=True`, exit 100, under workstation and server GC, background GC off and on, and with the oracle and poison mode asked for (5 runs of 5); the project's 8 Checked rows pass.
- **D3, the stock fix in `collect.cpp`** (a background GC that does not start gives back the `last_bgc_info` slot it claimed) is its own commit, `c3a1a05863d`: one file, 14 lines, no arena code. Nothing changed here.

**Removed, no behaviour change.**
- `gc/init.cpp`: the local `use_concurrent_gc_p`; the line is the stock one again (`a748c0b0f75`).
- `gc/interface.cpp`: `s_arenaInertEnters`, which existed only in a GC built without regions (`f7aae49e927`). The stubs stay. There counter 3 now reads 0 like every other counter; no row runs that GC.
- `vm/writebarriermanager.cpp`: the hook-3 lookup at a background GC's start is under `_DEBUG` (`d2ea2b71722`). `ArenaBgcHooks`, Checked: "hook 3 ...: exit 134, caught: ARENA BGC FATAL: arena write barrier still installed at a background GC start".
- `gc/allocation.cpp`: the two `dprintf (2, ...)` lines of `arena_pace_gen0` and `arena_pace_reset_budget` (`31386d30ad8`).
- `vm/syncblk.cpp`: the escape-table test before `ArenaNoteSyncBlockEntry`, which makes the same test (`5cbd904a3ef`). (b) 7 is as written again: with the feature off a new sync table entry pays a call, a load and a branch.
- `gc/allocation.cpp`: `locked_p` in `arena_exit` is declared only under server GC, where it is read; `GCArenaBgcTest` takes only 1, 2, 3, 4, 6 and 9, the hooks some code tests (`006149ff117`).
- `gc/gcpriv.h`: `arena_commit_chunk`, an alias of `arena_quantum` since item 5 was withdrawn ((t)); `arena_try_allocate` names `arena_quantum` (`34906fdc67c`).

**Removed after its test, measured, and put back.**
- **The four-word unroll of the close check's stack scan** (`ScanStack`, `vm/arenaclosecheck.cpp`) stays (manager, 13 Dec). It was removed as listed (`5e03bd2b3c1`: `RunCheck` called `ScanWords`, one plain loop; `ArenaCloseCheck`, Checked, 8 rows of 8) and the removal was reverted (`e9d940f6387`), with one comment line above the loop that carries the figure.
  - **The plain loop costs 37 to 45 % of a small scope's closes.** The list's test says pass or fail only. A scratch loop (not committed): a scope that allocates 1 KB and resets, closed with the stack some frames deep, each frame holding 256 bytes of locals; Release, workstation GC, one thread, 2 s a depth, 5 rounds interleaved under the exclusive lock on an otherwise idle machine; the two runtimes are `5e03bd2b3c1` and the same commit with the unroll put back. K closes a second, median (range):

| Frames below the scope | with the unroll | plain loop (`5e03bd2b3c1`) | |
|---|---|---|---|
| 0 | 2,299 (2,042 to 2,594) | 1,443 (1,312 to 1,656) | -37 % |
| 64 | 890 (842 to 919) | 507 (496 to 539) | -43 % |
| 512 | 170 (167 to 171) | 93 (92 to 94) | -45 % |
| 2,048 | 44.2 (43.7 to 44.5) | 24.5 (24.3 to 24.5) | -45 % |

  - Every scope reset in every run (no fold, no inert enter). Per close the plain loop is 0.26 microseconds more with nothing below the scope, 0.85 at 64 frames, 4.9 at 512. The scan is most of a check that finds nothing, as the loop's comment says. `ArenaCloseCheck` passes either way, so no test here would have caught the loss.

**Kept: the test fails without it.**
- **The brick clear in `arena_get_new_region`.** Without it, Checked: 18 of 28 rows abort with `brick_table[b] != 0` (`check_gen0_bricks`, `card_table.cpp`): `ArenaStores` 8 of 8, `ArenaReuse` 5 of 8, `ArenaCloseCheck` 3 of 8, `ArenaFoldPressure` 2 of 2. A region comes off the free list with its bricks at 0 (`clear_region_info`); a fold puts it into gen0 as it is; the stock GC requires every gen0 brick to be set once `gen0_bricks_cleared` is, checks it at every blocking GC, and in a Release build breaks into the debugger there. The comment now says so (`22da6a56756`).
- **The large-object retry exemption under the oracle** (`allocate_more_space`, `ARENA_CHECKER && MULTIPLE_HEAPS`). Without it (and with the brick clear back), `ArenaFoldPressure` Checked, 2 rows of 2: "svr alt scopes-on-oracle: ... allocation threw OutOfMemoryException" and the same for `svr-nodatas`, 4 server oracle children of 4. `ArenaFoldPinned` passes without it, 2 rows of 2. Code unchanged, no commit.

**Not done: the list's premise does not hold.**
- **`ArenaScope.IsActive`** is not without callers. Three tests call it by reflection (`get_IsActive`): `ArenaAbandonedScope.cs:52`, `ArenaOwnership.cs:105`, `ArenaPlumbing.cs:110`, 28 calls. No product code calls it. It stays (manager, 13 Dec).
- **`HasInterpreterFrame` replaced by "scopes off when `FEATURE_INTERPRETER` is compiled in".** `FEATURE_INTERPRETER` is compiled into every Debug and Checked build on x64 (`clrfeatures.cmake:107-117`), so that rule would switch scopes off on every Checked runtime, and with them the oracle, poison mode, the hooks and every Checked row (`docs/safety-case-3.md` says the same of the GC's `gcConservative` flag). **Decided (manager, 13 Dec): `HasInterpreterFrame` stays as it is**, the safety path of the builds that have the interpreter compiled in.
  - **Open: no test on this branch runs the interpreter with scopes on.** The fold at a close with an interpreter frame on the thread is exercised by nothing here; its test record (`docs/safety-case-3.md`, `redteam3/RtInterp.cs`) is from a runtime and a test that are not on this branch.
  - Not tried, if a startup rule is wanted later: off when the interpreter is enabled for the process (`g_pConfig->EnableInterpreter()`, set by `DOTNET_Interpreter` or `DOTNET_InterpMode`; it gates loading the interpreter, `vm/jitinterface.cpp`), next to the `gcConservative` rule in `GetBooleanConfigValue`. It changes behaviour: today only a close with an interpreter frame on its thread folds.

**Kept by decision:** poison mode (`GCArenaPoisonReset`).

**Comments.**
- `gcconfig.h`, `GCArenaTestGCsBeforeEnterLock`: cited `ArenaBarrierCases`, not on this branch; its one user is `ArenaBgc` hook 2, with -1. No test sets a positive value (`32a26672a20`).
- Counter 7 is `arena_cnt_regions_folded_spill` (was `..._cap`); the id stays (`e02400198be`).
- `arena_thread_detach`: cited "F4 in `docs/repo-suites-results.md`"; states the risk instead (`a687c5fcaa8`).
- `arena_open_used_bytes`: names the lock of each GC, as `GCHeap::GetTotalBytesInUse` does (`57698d12637`).
- `gcinterface.h`: one line on the minor version, 10 to 14: four prototype stages, one bump each (`1c71e16e1d3`, `2ea0170124c`, and the merges `61cab5d2604` and `e73492b4590`) (`7760ac1fea9`).
- `docs/safety-case-3.md`: counter 71 was removed (`d74b5ea803e`).
- Seen, not on the list, left: `gcpriv.h:1818` cites `bgc-stage2a-design.md`, not on this branch; `docs/safety-case-3.md:150` describes a test run that read counter 71.

**The campaign on `5e03bd2b3c1`: 448 PASS, 0 FAIL, 4 N/A of 452** (`acceptance.sh --jobs 4`, 1 h 44 min).
- 452 rows, 12 of them `ArenaPlumbingNoEscapeTable`'s, new here (440 without them). The 4 N/A are the full-GC notification rows with background GC on ((s)). No shared row needed its second run; the GC-stress rounds, 9 of 9.
- GC tree, 153 tests, 112 of them in the baseline: 153 pass under workstation GC with scopes off, on, and on with background GC; under server GC 152 pass in each of the three, the other being the known stock failure (`GetConfigurationVariables`); 0 regressions in all six. JIT tree: 3,907 tests, 3,751 pass, 0 regressions, scopes off and on.
- The roots and the test tree were built in this worktree. The two baselines are the files recorded on upstream `6d574553e55` (Checked) on 13 Dec, copied, not recorded again.
- The rows named under each item above were run before it, on Checked builds of the work in progress.
- It ran with the plain scan loop and before the `StompWriteBarrier` test: the two code commits after it (`e9d940f6387`, `57612b33a23`) were not run through a full campaign.

**The focused run on `57612b33a23`: 187 PASS, 0 FAIL of 187** (`acceptance.sh --no-trees --only ... --jobs 4`, 12 min): 159 test rows and the 28 compile rows.
- Release and Checked, workstation and server GC, background GC off and on, Checked again with `DOTNET_HeapVerify=1`: `ArenaBgc`, `ArenaBgcHooks`, `ArenaBgcServer`, `ArenaStores` and the 12 catalogue rows, `ArenaEscape`, `ArenaBarrierCopyOn`, `ArenaBarrierCopyOff`, `ArenaCloseCheck`, `ArenaRouting`, and the five `ArenaPlumbing` projects (`ArenaPlumbingNoEscapeTable` among them). No shared row needed its second run. `ArenaBgcHooks`, Checked: hook 3 caught as before.
- The unroll is in that Release build: one run of the scratch loop on it, 821 K closes a second at 64 frames and 143 K at 512 (the plain loop gave 507 and 93).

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


## (w) The three fixes for the fortunes loss (owner-approved), 13 Dec 2026

From `src/tests/GC/Arena/aspnet/results/fortunes.md` (branch `t3/arena-fortunes`): the fortunes shape (11 KB a request) lost 3.4-4.1 % of throughput under server GC and 1.5-2 % under workstation; the JSON page (52 KB) and heavy (145 KB) shapes won; ingest (21 KB) tied. Three changes, one commit each, on `t3/arena-fixes` from `t3/arena-min`. Evidence runs took the machine lock exclusively, one run per lock, and every odd single result was repeated.

### (w.1) The close check's stack scan, eight words per step where the CPU has AVX2

**Change.** `vm/arenaclosecheck.cpp`: `ScanStackAvx2` reads eight words a step, subtracts the range's base and flips the sign bit of each lane, and compares it as signed against the span with the sign bit flipped the same way (AVX2 has no unsigned 64-bit compare). A step with a word that may be inside goes through `ScanWords` over those eight words, so the hit list and its order are the scalar path's. `ScanStack` (four words, one branch) stays for every CPU without AVX2 and for the tail. The CPU test is `minipal_getcpufeatures() & XArchIntrinsicConstants_Avx2`, asked once per process (CPUID traps to the hypervisor in a virtual machine). The function is compiled with `__attribute__((target("avx2")))`, so no other code can pick up AVX2 instructions.

**Test.** `ArenaCloseCheck`'s `scan-lanes`: a window of 32 reference slots in the opener's frame, kept alive to after the close so the GC reports every slot at the close; a reference to one of the scope's two objects in slot *i* must fold the scope (the conservative scan found the word, the precise walk kept it) for every *i* from 0 to 31, a reference to an object allocated outside the scope must reset it, and the scope's first and last objects are covered by name. The 32 slots cover every lane of the eight-word step whatever the window's alignment. Each fold is followed by 15 resets, so the wrong-hint bound never pauses the thread. A skipped lane would make the close reset (no fold): the test is red for exactly the bug it guards. Green on the scalar and the AVX2 runtime, four full runs of the test each (`PASS tests=14`, 418 K to 430 K closes a run).
- **Red run (scratch, never committed).** The same tree with the AVX2 loop's step changed to 16 words (`p += 16`, so half the lanes are never read), Release, is red: the full `ArenaCloseCheck` stops at `keepalive` before reaching `scan-lanes` ("the kept scope object was corrupted after later scopes and a GC": a close whose lane was skipped reset a scope that still had a live reference), and `--only scan-lanes` dies with SIGSEGV, 2 runs of 2. Logs: `artifacts/arena/fixes/logs/scan-lanes-red-full.out` and `scan-lanes-red.out`. The probe was reverted and the line rebuilt before the final roots.

**Measurement.** `ArenaCloseScanBench` (one thread opens a scope, allocates 1 KB and resets it; each frame below the loop holds 256 bytes of locals, so every close's scan reads that much more; 2 s a depth). Two Release runtimes from the same tree, one scalar, one AVX2 (only `arenaclosecheck.cpp` differs), five interleaved rounds under the exclusive lock, medians of 5. Closes a second:

| Frames below the scope | scalar | AVX2 | |
|---|--:|--:|--:|
| 0 | 1,769,152 | 2,219,996 | +25.5 % |
| 64 | 752,191 | 974,736 | +29.6 % |
| 512 | 154,091 | 213,786 | +38.7 % |
| 2,048 | 40,835 | 57,319 | +40.4 % |

No close failed to reset or to open in any run (`not_reset=0 inert=0`). The scan is most of a check that finds nothing, so the win grows with the stack. On the fortunes stack (918 words, `fortunes.md` §1) the bench's 512-frame row applies: about 1.2 us a close becomes 0.87 us.

### (w.2) A reset scope's charge to gen0's budget: none (item 1; no product change)

**The rule holds.** A scope that resets charges nothing to `dd_new_allocation`. The only arena decrement of the budget is `arena_fold` (`allocation.cpp:8265`, what a fold keeps committed); `arena_reset_scope` and `arena_exit_locked` do not touch it, and `adjust_limit_clr` only feeds the ETW/allocation-tick figures (`update_alloc_info`, `allocated_since_last_gc`, a diagnostic-only per-heap field). The 40.9 KB in `fortunes.md` §2 is `bytesAllocated/scopesOpened` = **counter 4** (`arena_cnt_bytes_allocated`), bytes handed out in quanta: the 8 KB first quantum handed at the enter (`arena_hand_first_quantum`) plus a 32 KB arena quantum (`arena_try_allocate`), 40,992 bytes for a 10 KB scope. It is not a budget charge.

**Probe** (`artifacts/arena/fixes/probe/reset-charge-base.out`, one exclusive lock call; 64,000 iterations of a 10 KB scope, fixed 16 MB gen0, one thread):

| | bytes allocated | gen0 GCs |
|---|--:|--:|
| no scope, workstation | 634.8 MB | 40 |
| scopes on, every scope resets, workstation | 634.8 MB | **0** |
| no scope, server | 634.8 MB | 10 |
| scopes on, every scope resets, server | 634.8 MB | **0** |
| scopes on, 1,200 bytes outside each scope, workstation | 710.9 MB | 4 |
| scopes on, 1,200 bytes outside each scope, server | 710.9 MB | 1 |

64,000 opened, 64,000 reset, 0 folded by a collection, 0 inert. Per scope, counter 4 grew by 40,992 and counter 33 (bytes reclaimed at close) by 10,424. With bytes outside the scopes, the collections are the outside bytes' (4 x 16 MB of outside allocation for 4 workstation collections), not the scopes'.

**The adaptive-budget difference `fortunes.md` saw is not a charge either.** At a fixed 32 MB budget the scoped run collects 52 times against stock's 240-493 (its own §2 table); at min 32 MB / max 200 MB the scoped run's lower gen0 survival moves the adaptive budget to a different value, so it collects 626. Nothing in the reset path feeds the budget.

**Test.** `ArenaResetCharge`: a fixed 16 MB gen0 budget. A control of 4 budgets with no scope collects (4 collections). 8 budgets in 12,905 resetting 10 KB scopes collect **0**; every scope opens and resets; the resets reclaim what they allocated. Two Release runs of two passed (`PASS`, exit 100). It would go red if a reset's bytes reached the budget, and it names counter 4's 40,992 bytes so the two figures are not read for each other again.

### (w.3) The per-call-site size back-off (item 2)

**Rule** (`vm/comutilnative.cpp`, `GCInterface_EnterArenaScopeFromOpen`). A scope costs a fixed ~2 us (enter, close check, exit, reset) and saves the gen0 work of what it allocates, so a site whose scopes allocate little costs more than it saves. The unit is the **call site of `ArenaScope.Open`**, not the thread: all threads run the same handler, so one site's behaviour is one decision for the process.

- **The site.** `Open` is `[MethodImpl(NoInlining)]` and calls the new QCall `GC._EnterArenaScopeFromOpen`, whose only caller it is. The runtime takes the `InlinedCallFrame`'s caller return address (into `Open`) and unwinds frames (`Thread::VirtualUnwindCallFrame`) until it reaches `Open`, returning the return address into `Open`'s caller. Per code address the distance from its stack pointer to its caller's is cached (32 slots, keyed by the code address, torn reads rejected by a 32-bit check of the address), so an enter after the first pays a few loads, not a walk. No new public API and no `CallerFilePath`/`CallerLineNumber`.
- **The decision.** A per-process table of 1,024 slots, indexed by a hash of the site address; sites that collide share a slot. Each slot keeps the bytes of its last window of 64 closes. When a window completes with an average under `GCArenaSiteBackoffBytes`, the site goes inert: its enters return `false` without calling the GC, exactly as when the GC refuses an enter. Every 1,024th **inert enter on a thread** is a probe that opens a real scope; a probe that allocates at least the threshold re-admits the site, one below it leaves it inert. **The default is 0 (off); 32,768 opts in.** See "Default off" below.
- **Default off (owner decision, 13 Dec 2026, after bench3).** bench3, uncontended, medians of 3, stock out of the box: with the back-off on at 32,768, the shapes whose single `Open` site goes inert (fortunes 11 KB, ingest 21 KB; the counters showed one site inert and about 280,000 to 750,000 inert enters a run, one probe per 1,024) were consistently **slower than stock**: wks ingest -6 % / -4 %, wks fortunes -4 % / -3 %, svr ingest -3 % / -1 %, svr fortunes -2 % / 0 % (64 / 256 in flight). With the back-off off the same shapes won +1 % to +17 % (one row -4 %). P2 says a declined hint costs no more than none, so the inert path breaks P2, and that is exactly the cost this item exists to avoid; the owner made the back-off **off by default and opt-in** through `GCArenaSiteBackoffBytes`. The 32,768 threshold remains the value to opt in at: the break-even it came from (fortunes 11 KB and ingest 21 KB tie or lose, the JSON page at 52 KB wins) is unchanged. `ArenaSiteBackoff` sets 32,768; the inert path's own cost is under measurement, (w.4).
- **What is measured.** The thread's exact SOH allocated bytes (`alloc_bytes - unused` of the allocation context, the figure `GC.GetAllocatedBytesForCurrentThread` reports), sampled at the enter and at the close. The enter's gen0 retirement and the close's take-back do not change it. A scope folded by a collection still counts what it allocated; a scope spilled at a suspension has no sample.
- **Not backed off:** the enters of `GC._EnterArenaScope` (the tests' direct calls), a scope whose site could not be found (counter 104), and any enter while the switch is off. Field updates are lock-free; a lost update only delays a decision.
- **Why 32 KB.** The measured break-even (`fortunes.md` §2 and §5): fortunes at 11 KB and ingest at 21 KB tie or lose, the JSON page at 52 KB wins. 32 KB is above the first two and below the third.
- **Counters** (VM ids, read through the existing `GC._GetArenaCounter`): 100 enters an inert site made inert, 101 probes, 102 sites that went inert, 103 probes that re-admitted a site, 104 enters from `Open` whose site was not found. They are process totals from per-thread sharded counters ((w.4)): an inert enter bumps a thread-private cache line.

**Test** (`ArenaSiteBackoff`, its own call sites as dynamic methods). Small: a 4 KB site goes inert after 64 closes; of the next 4,096 enters exactly 4 are probes, 4,092 are inert at the site, and no other state changes. Large: 512 scopes of 100 KB and the site never goes inert (512 opened, 0 inert). Growing: a 4 KB site goes inert, then 64 KB scopes: the first probe opens and re-admits (1,024 inert enters, 1 probe, 1 re-admit), and the next window opens every time. Red on the item-3 runtime (`small` and `growing` fail: 4,096 scopes of 4 KB and the site never goes inert), green on the item-2 runtime, workstation and server GC; 2 runs each.

**Enter cost** (`ArenaEnterCostBench`: one dynamic-method call site; opens, allocates, closes; Release, `TieredCompilation=0`, 2 s, five interleaved exclusive rounds, medians):

| Site | runtime | ns per open+alloc+close | opened |
|---|---|--:|--:|
| 1 KB | item-3 runtime (no back-off) | 414.5 (376.4-429.1) | 100 % |
| 1 KB | item-2, `GCArenaSiteBackoffBytes=0` | 343.7 (339.6-445.4) | 100 % |
| 1 KB | item-2, opt-in 32,768, after the first window | **121.7 (115.6-125.5)** | 0.098 % (1 probe in 1,024) |
| 100 KB | item-3 runtime | 2,899.5 (2,855.0-3,384.2) | 100 % |
| 100 KB | item-2, back-off off | 2,930.7 (2,823.0-3,059.0) | 100 % |
| 100 KB | item-2, opt-in 32,768 (never inert) | 2,961.2 (2,900.9-3,040.5) | 100 % |

With the back-off off the new call path costs nothing measurable (343.7 against 414.5 at 1 KB; ranges overlap). At a site that keeps opening the site lookup is at most ~1 % of a 100 KB scope (2,961 against 2,931; run-to-run noise is of that size). Once a 1 KB site is inert, the per-request cost falls from 414.5 ns to 121.7 ns (-70.6 %): the inert enter allocates in gen0, with no scan, exit or reset.

**Projects that must keep every enter opening** set `DOTNET_GCArenaSiteBackoffBytes=0` (the default now; kept explicit against a future opt-in): `ArenaAbandonedScope` and `ArenaAbandonedScopeServer`, `ArenaOwnership` and `ArenaOwnershipRuntimeAsync`, `ArenaPlumbingConservative`, `ArenaPlumbingNoBarrierCopy`, `ArenaPlumbingNoEscapeTable`, `ArenaPlumbingScopesOn`. They call `ArenaScope.Open` from one site (a dynamic method or a reflection invoke) and are about ownership, abandonment and plumbing, not the back-off; a 64-close window could otherwise make them inert. `ArenaPlumbing` itself (`GCArenaScopes=0`) needs nothing.

### (w.4) The inert path's cost: analysis and fix (measurement pending, 13 Dec 2026)

**Symptom.** With the back-off on and a shape's one `Open` site inert, throughput was 2-6 % below stock, while the same runtime with the site opening scopes was above it. The single-thread figure (121.7 ns an inert open+close, (w.3)) is ~0.7 % of a 60 K request/s process and cannot explain that; the cost must grow with threads. The hypotheses below are read from the code; none is measured yet.

**What one inert enter does** (`GCInterface_EnterArenaScopeFromOpen`, `vm/comutilnative.cpp`):
1. `GCX_COOP()` and, at the end, `UpdateCombinedLimit`, then the QCall's return transition (the managed `Open` is `NoInlining`, so a real call and frame).
2. `ArenaFindSite`: hash the `InlinedCallFrame`'s caller return address, read the 32-slot per-code-address frame cache, read the return address from the stack; after the first enter per code address, no unwinding.
3. Hash the site into `s_arenaSites[1024]`, read `inert`; if inert, **read-modify-write `enters`** (a plain volatile load + store) and **`InterlockedIncrement64` counter 100**; every 1,024th enter sets `probe` instead. (This is the path before the fix below.)

**Candidates, by expected weight under 12 threads:**
- **(a) Counter 100 on every inert enter: a locked (interlocked) read-modify-write on one process-wide 8-byte field, on one cache line, from every thread.** Locked RMWs on a line shared by 12 cores serialise and drain store buffers; 1-2 us per op under contention is ordinary. This is the only per-enter operation that gets more expensive with more threads, and it is my first suspect.
- **(b) The site slot's `enters` on every inert enter: a plain RMW on the same 64-byte line the enter also reads (`inert`).** Every inert enter dirties that line, so 12 threads ping-pong it; the line also holds `closes`/`bytes`, which a learning or probe close writes. Second suspect, and it compounds (a): two shared lines dirty per request.
- **(c) `ArenaFindSite`'s frame cache (32 slots) and the site table lookups** are read-mostly after warmup and clean in every core's cache; a per-enter read should cost a few cycles. Not expected to scale with threads. A one-entry per-thread memo (`t_arenaLastRa` -> slot) would remove the hash and the frame-cache read if (c) matters.
- **(d) The QCall transition and the non-inlined `Open`** are a constant per request (~100 ns in the single-thread bench). The back-off-off rows pay the same transition and still beat stock, so it is the floor, not the differentiator.
- **(e) The probe every 1,024th enter** opens a real 1 KB scope (first quantum, commit, close check, reset): ~415 ns amortised to 0.4 ns. Not it.
- **(f) False sharing inside the table** is avoided: `ArenaSite` is `alignas(64)`. But the EE counters 100-104 share one line (only 100 is hot) and `s_arenaSiteThreshold` is read-only.

**Likely cause: (a) + (b)** - two contended shared writes on every inert enter. 121.7 ns single-threaded is consistent with cheap uncontended atomics; at 12 threads the same lines serialise the process.

**Fix applied (13 Dec 2026; measurement pending on the machine):**
1. **Counter 100 is off the hot line.** The EE counters are 16 padded shards per id, and a thread takes a shard once (`ArenaSiteShard`, a thread-local round-robin index). Each inert enter increments its own shard's line; `GetArenaCounter` sums the 16. Probes/backoffs/readmits/unknown (101-104) are rare and use the same shards.
2. **No shared write per inert enter.** The site's `enters` RMW is gone; the probe is driven by a thread-local countdown (`t_arenaProbeCountdown`), one clock per thread across inert sites, advanced only on inert enters: 0 arms it at 1,024, and when it reaches 0 that enter is a probe and the clock reloads to 1,024. An inert enter now reads the site's `inert` flag (a clean line in every core) and writes only thread-local state.
3. **No last-site memo:** not cheap here. The input to `ArenaFindSite` is the return address into `Open`, the same for every caller, and the site itself is the return address read from the caller's stack, so a one-entry memo would still have to read it and could return the wrong site for a method with two `Open` sites. The per-code-address frame cache already removes the unwinding.
4. **Floor:** the QCall transition stays. If the fixed inert path is still above stock by more than noise at 12 threads, the remaining gap is (d), and P2 would need a managed-side skip that the current API cannot express without a per-site token; measure (d) first (the `GCArenaScopes=0` `Open` path, which does the QCall and nothing else).

**Measurement plan (when the benchmark worker gives the machine back):**
- **Multi-threaded inert microbench** (new, scratch or committed): one shared dynamic-method `Open` site, N = 1, 2, 4, 8, 12 threads, 1 KB scopes, 2 s each, exclusive lock; runtimes/arms: stock/no `Open`, item-2 threshold 0, item-2 32,768 (inert), and the fixed build. Report ns per enter and the open rate. Prediction: the inert ns/enter rises with N before the fix and is flat after; the threshold-0 arm is flat in both.
- **QCall floor:** the same bench with `DOTNET_GCArenaScopes=0` (Open calls the QCall, no arena state) against an arm that does not call Open at all.
- **bench3 inert shapes:** fortunes and ingest, wks and svr, 64/256 in flight, medians of 3, stock and the fixed runtime with 32,768; require the inert rows within noise of stock and the back-off-off rows unchanged; the counters must still show one inert site.
- **P2 check:** inert-site throughput against the same endpoint with no `Open` at all (stock), within noise.

**Measured (14 Dec 2026; after = `33e5d3b7fb4`, before = `c2a2b8e3693`; exclusive, idle-guarded: load 1.67-1.99 and CPU idle 99-100 % before every arm):**

`ArenaSiteEnterBench`, one shared `Open` site, 1/2/4/8/12 threads, 2 s, five interleaved rounds, medians; ns per open+close normalised to one thread:

| bytes | arm | 1 | 2 | 4 | 8 | 12 |
|---:|---|--:|--:|--:|--:|--:|
| 0 | no `Open` (control) | 3.9 | 4.3 | 4.8 | 6.2 | 8.7 |
| 0 | before, inert | 42.6 | 103.2 | 179.0 | 252.3 | **354.9** |
| 0 | after, inert | 45.3 | 52.9 | 55.1 | 69.4 | **88.4** |
| 1024 | no `Open` (control) | 70.4 | 189.4 | 375.6 | 1,070.2 | 2,020.7 |
| 1024 | before, inert | 114.7 | 272.5 | 499.6 | 1,177.4 | 2,194.4 |
| 1024 | after, inert | 116.6 | 256.8 | 414.1 | 1,097.6 | 2,161.6 |
| 1024 | before, opening | 329.3 | 569.6 | 1,039.2 | 1,683.0 | 2,218.5 |
| 1024 | after, opening | 331.7 | 545.7 | 1,052.4 | 1,687.6 | 2,168.0 |

- **The inert enter is flat after the fix.** 45.3 to 88.4 ns from 1 to 12 threads (1.95x), the same ratio as the no-`Open` control (3.9 to 8.7, 2.2x: six cores, twelve SMT threads). Before: 42.6 to 354.9 (8.3x). At 12 threads the fix is 4.0x faster, at 8 3.6x, at 4 3.3x, at 2 2.0x, at 1 unchanged.
- **At 1 KB the arm is allocation-bound**, not enter-bound: the no-`Open` control is 2,020.7 ns at 12 threads. Before-inert is 2,194.4 and after-inert 2,161.6; the inert increment over no-`Open` falls from 173.3 to 140.9 ns at 12 threads and from 124.0 to 38.5 ns at 4.

**bench3, small shapes with the back-off opted in (`DOTNET_GCArenaSiteBackoffBytes=32768`; medians of 3; stock out of the box and under the heap limit; the paused campaign's stock records, plus a same-session `recheck-` stock run for six rows):**

| row | stock | on-fixsite | vs stock | same-session stock | vs it | old on-fix (before) |
|---|--:|--:|--:|--:|--:|--:|
| wks fortunes c64 | 62,964 | 62,933 | -0.1 % | - | - | -4.0 % |
| wks fortunes c256 | 77,480 | 76,632 | -1.1 % | - | - | -3.0 % |
| wks ingest c64 | 29,301 | 28,495 | -2.7 % | 28,814 | -1.1 % | -5.9 % |
| wks ingest c256 | 30,002 | 29,118 | -2.9 % | 29,657 | -1.8 % | -3.8 % |
| svr fortunes c64 | 57,121 | 57,272 | +0.3 % | - | - | -2.0 % |
| svr fortunes c256 | 69,467 | 72,923 | +5.0 % | - | - | 0.0 % |
| svr ingest c64 | 31,369 | 31,204 | -0.5 % | - | - | -2.7 % |
| svr ingest c256 | 33,855 | 33,961 | +0.3 % | - | - | -0.7 % |
| wks fortunes c64 lim16 | 49,701 | 53,084 | +6.8 % | 51,515 | +3.0 % | - |
| wks fortunes c256 lim32 | 62,347 | 64,699 | +3.8 % | - | - | - |
| wks ingest c64 lim32 | 26,015 | 26,179 | +0.6 % | - | - | - |
| wks ingest c256 lim32 | 25,602 | 26,072 | +1.8 % | 26,649 | -2.2 % | - |
| svr fortunes c64 lim16 | 55,377 | 51,046 | -7.8 % | 56,057 | **-8.9 %** | - |
| svr fortunes c256 lim48 | 74,816 | 76,640 | +2.4 % | - | - | - |
| svr ingest c64 lim48 | 28,092 | 29,292 | +4.3 % | - | - | - |
| svr ingest c256 lim48 | 32,876 | 32,070 | -2.5 % | 33,197 | -3.4 % | - |

The counters in every opt-in row show one inert site and about one probe per 1,024 inert enters (e.g. 1,262,048 inert and 1,233 probes in wks fortunes c64), so the back-off was active as intended. Without the limit the fix moves the small shapes from -5.9 to -3.8 points (before) to within 1.8 points of a same-session stock (wks ingest -1.1/-1.8; the rest within 0.5 or above). **One limit-on row remains out:** svr fortunes c64 at a 16 MB heap hard limit is -8.9 %. Its cause is measured, and it is not the enter path: the arena's cached regions (kept alive by the 1-in-1,024 probes) count as committed under the hard limit, so that row runs at a gen0 budget of 1.33-1.60 MB against stock's 2.28-3.25 MB, with 7,728-9,089 gen0 collections against 5,117-5,738 and 13-16 MB committed against 11-12. It is a property of opting in, and the default is off; making probes give their region back instead of caching it is a possible follow-up.

**Tests (code head `33e5d3b7fb4`):** focused rows 240 PASS, 0 FAIL, 0 N/A (Release + Checked, workstation and server, background GC off and on, Checked again with `DOTNET_HeapVerify=1`); trimmed campaign `acceptance.sh --no-trees --jobs 4` 457 PASS, 0 FAIL, 4 N/A of 461. The four N/A are the known full-GC-notification rows with background GC on (`ArenaFullGcNotify` and `ArenaFullGcNotifyServer`, Release bgc1).

**Done when (owner's criteria):** the inert microbenchmark's cost is flat across 1/2/4/8/12 threads; the bench3 small-shape rows with the back-off opted in (fortunes and ingest, wks and svr, 64/256, medians of 3) match stock within noise; `ArenaSiteBackoff`, the focused rows and the trimmed campaign pass; item 1 (default off) and item 2 committed separately.

## (x) Zero cost when unused: gating, arming, and the memory-order contract (14 Dec 2026)

**Before** (`f9417d166aa`; full tables in `results/zero-cost.md`, stock `6d574553e55`; closed loop, medians of 3-4, plain routes, `ARENA_PROBE=0`): with `DOTNET_GCArenaScopes=1` and no scope opened (**B**), instructions per request were **+4.65 %** median (+3.08...+11.00), outside ±0.5 % on **16 of 16** closed-loop rows; fixed load +4.63 % (+2.88...+8.19, 16/16); heap limit +4.02 % (+3.58...+6.53, 16/16). Closed-loop req/s was -8.1...+4.3 %. **A** (switch unset) was within noise on app rows (+0.34 % instructions, -0.40...+6.33) but the bulk-copy microbench cost **+3.7 %** even with the switch off, and B cost +5.5 %; store barrier flat (3.730 / 3.715 / 3.710 ns/store); empty console startup +0.03 % instructions.

**Attribution.** Same-binary profile of A vs B (`profile-ab`, `profile-ab-tc0`; stock-vs-B pairs consistent): the JIT write-barrier stub `stub WriteBarrier<WriteBarrier>` was **+812-891 instructions/request** (22-28 % of the delta; 1,739 -> 2,550); the C++ store hooks (`ErectWriteBarrier`, `ArenaNoteSyncBlockEntry`) +7; allocation -24; bulk +3 in fortunes; GC card/arena checks ~+40; the rest was a broad ~4-5 % spread across managed Tier1 methods (same code, not localized; partly run noise/GC phases). Installing the arena barrier at startup was the definite B-state cost; the escape table and the hooks were the A-state cost.

**Gating design (commit `62f98e52b2d`).** `DOTNET_GCArenaScopes` remains the master switch. At startup the GC only records that the feature can open (`GC_ARENA_SCOPES_ENABLED (-2)`) and the EE only reports whether the arena barrier can be armed (every store path records escapes, the copy is on, a region barrier is selected, not the debug barrier). No barrier is installed, no escape table exists, every runtime GC check tests one armed flag (`arena_safe_p`, false until armed), the VM's C++ store hooks test `g_arenaArmed` with one load and a branch, and the bulk copy's escape scan is out of line behind that branch; escape-byte stores use `VolatileStore` (release on weak CPUs). The first successful enter arms the arena once for the process: the GC allocates the escape table (`ArenaPrepareArm`; failure prints the ARENA SCOPES OFF line and turns the feature off, inert), the EE publishes the table, suspends the runtime and patches the barrier copy at `JIT_WriteBarrier` in place (`WriteBarrierManager::ArmArenaBarrier`, so already-jitted code sees the arena barrier), the GC marks armed (`ArenaNoteArmed`, release) and the EE sets `g_arenaArmed`; only then is a region handed out. Checked asserts in `arena_get_new_region` and `arena_hand_first_quantum` prove armed before any region exists. Interface: `GC_ARENA_SCOPES_ENABLED (-2)` now means "can open", new `GC_ARENA_ARMED (-14)`, `-7` reports the arena barrier flavour, `GC_INTERFACE_MINOR_VERSION` 14 -> 15, `WriteBarrierParameters.arena_scopes_enabled`, `IGCHeap::ArenaPrepareArm/ArenaNoteArmed`, and runtime GC checks moved from `arena_enabled_p` to `arena_safe_p`. `ArenaPlumbing` checks `-2=1, -14=0, -7=0` before the first enter and all 1 after it; `ArenaSiteBackoff` checks the same at the first `ArenaScope.Open`; `ArenaNoEscapeTable` (Checked, allocation failure) prints `ARENA SCOPES OFF: the escape table (18691 bytes) could not be allocated; no scope opens` and stays inert.

**Memory-order contract (both ports; arm64 relay).** The arm64 port found a lost-card bug; the shared contract, stated in `docs/design/features/arena-scopes.md` and kept in the code:
1. **An escape-byte store is release.** In the arena barrier on arm64 this is `stlrb`; in the C++ hooks (`ArenaNoteStore`, `ArenaNoteSyncBlockEntry`, `ArenaNoteBulkCopyEscapes`) and the GC's `HndNoteArenaEscape` it is `VolatileStore` (release on arm64). A plain store let a GC card scan see the reference before the escape byte and faulted intermittently on arm64.
2. **The barrier's escape-byte read is acquire on weak-memory targets** (`ldarb` on arm64), on the arena path only, so an unarmed runtime is unaffected (the arena barrier is not installed until the first Open).
3. **`arena_fold` publishes the region table before clearing the escape byte.** It sets the region generation to 0 in the heap segment and region table and clears the arena flag (`set_region_gen_num(0)`, `heap_segment_plan_gen_num(region)=0`, `VOLATILE_MEMORY_BARRIER()`, clear flags), then clears the escape byte with `arena_set_escape_byte(NONE)`, which is a release `VolatileStore`. On arm64 the barrier's escape-byte load and region-table load can reorder without (2) and lose a card; (1)-(3) close it. x64 is TSO and needs no barrier instructions; the order is kept and checked in `arena_fold` (`set_region_gen_num(0)` -> `VOLATILE_MEMORY_BARRIER()` -> clear arena flag -> `arena_set_escape_byte`, `VolatileStore`), with the contract recorded in a comment there.

**After** (`62f98e52b2d` Release root, state A and B with the same `asp-gate` root, 3 interleaved repetitions, closed loop; stock `stockz` records of the same session; all 96 new records `ok`, `scopesOpened=0`, `inertEnters=0`; work `artifacts/arena/fixes/logs/bench3-zeroafter.log`, records `runs/*-zeroafter-{off,on}-r*`):

| row (closed loop) | stock req/s | A req/s | B req/s | stock instr/req | A instr | B instr |
|---|--:|--:|--:|--:|--:|--:|
| wks-bgc-heavy-c64 | 13,396 | 13,006 (-2.9 %) | 13,649 (+1.9 %) | 1,157,690 | +1.00 % | -0.86 % |
| wks-bgc-heavy-c256 | 13,372 | 13,503 (+1.0 %) | 13,407 (+0.3 %) | 1,165,967 | -0.35 % | +0.56 % |
| wks-bgc-api-c64 | 13,346 | 13,279 (-0.5 %) | 13,389 (+0.3 %) | 1,789,403 | +0.14 % | +1.24 % |
| wks-bgc-api-c256 | 13,035 | 13,066 (+0.2 %) | 12,899 (-1.0 %) | 1,801,535 | +0.57 % | +0.30 % |
| wks-bgc-ingest-c64 | 27,806 | 28,291 (+1.7 %) | 28,443 (+2.3 %) | 536,507 | +0.47 % | +0.24 % |
| wks-bgc-ingest-c256 | 28,865 | 29,005 (+0.5 %) | 28,961 (+0.3 %) | 546,511 | +0.46 % | +0.48 % |
| wks-bgc-fortunes-c64 | 68,549 | 69,292 (+1.1 %) | 69,636 (+1.6 %) | 58,687 | -0.28 % | -0.00 % |
| wks-bgc-fortunes-c256 | 73,526 | 78,400 (+6.6 %) | 78,397 (+6.6 %) | 64,209 | +0.33 % | -0.11 % |
| svr-bgc-heavy-c64 | 22,133 | 23,357 (+5.5 %) | 21,833 (-1.4 %) | 1,023,122 | +0.04 % | -0.60 % |
| svr-bgc-heavy-c256 | 23,055 | 23,193 (+0.6 %) | 22,835 (-1.0 %) | 1,032,053 | -0.16 % | -0.10 % |
| svr-bgc-api-c64 | 15,244 | 15,864 (+4.1 %) | 15,876 (+4.1 %) | 1,757,764 | +0.18 % | +0.03 % |
| svr-bgc-api-c256 | 15,713 | 15,801 (+0.6 %) | 15,634 (-0.5 %) | 1,773,152 | -0.16 % | +0.13 % |
| svr-bgc-ingest-c64 | 31,098 | 31,406 (+1.0 %) | 31,107 (+0.0 %) | 527,685 | -0.00 % | -0.03 % |
| svr-bgc-ingest-c256 | 33,616 | 34,611 (+3.0 %) | 35,029 (+4.2 %) | 528,836 | +0.96 % | +0.97 % |
| svr-bgc-fortunes-c64 | 63,301 | 58,658 (-7.3 %) | 59,008 (-6.8 %) | 62,620 | +6.60 % | +6.05 % |
| svr-bgc-fortunes-c256 | 82,018 | 83,819 (+2.2 %) | 83,208 (+1.5 %) | 55,321 | -0.10 % | +0.11 % |

- **B is no longer systematically above stock.** B vs stock instructions: median **+0.12 %**, range -0.86...+6.05, outside ±0.5 % on 6 of 16 rows (before: 16 of 16, +3.08...+11.00); A vs stock: median +0.16 %, range -0.35...+6.60 (4 of 16 outside). B vs A instructions: median **-0.01 %** (range -1.84...+1.09); B vs A req/s: median **-0.08 %**. B vs stock req/s: median +0.32 % (range -6.78...+6.62); A vs stock: +0.99 % (-7.33...+6.63). The residual rows are row-level run noise and the known adaptive-gen0 mode artefact: svr fortunes c64 is the one instruction outlier in both A and B (+6.60 / +6.05 %, and both -7.3 / -6.8 % req/s); the before study had the same row moving with GC mode (stock one 77,526 req/s repetition against 57-58 k). A and B match each other there; 3 repetitions per state against stock's 3-4. Fixed load and heap-limit rows were not re-measured after gating; the closed loop is the run type that showed B's systematic +4.65 % instruction cost.
- **Microbenches after** (`artifacts/arena/fixes/logs/zero-micro-after.out`, 5 interleaved rounds, medians): store **3.714 / 3.711 / 3.732 ns/store** (stock / A / B; flat); bulk copy **165.260 / 169.780 (+2.7 %) / 169.070 (+2.3 %) ns/copy** (before: 166.770 / 172.900 (+3.7 %) / 175.940 (+5.5 %)). The residual bulk-copy 2-3 % is compiled-in codegen in the hot helper, not the scan (skipped when unarmed): removing the arena block from the card helper in a scratch build measured 166.26 vs stock 167.13 in the same session; FCIMPL-level dispatch variants were worse (bulk2: A +4.7 %, B +5.1 %; bulk3: A +5.3 % / +3.7 % alt session, B +3.9 %), as was a volatile spill of the scan's source pointer (old 62f 169.80, spill 171.38, stock 166.76). Kept `62f98e52b2d`; bulk copy is not a bench3 hot path.
- **Tests and campaign at `62f98e52b2d`** (Release and Checked roots stamped `62f98e52b2d2b0d13561887d7cb38df2b86d26ff`): focused acceptance rows (`--only '^Arena(Routing|CloseCheck|Reuse|FoldPressure|EnterQuantum|AllocTick|Stores|Bgc|Plumbing|SiteBackoff|ResetCharge|AbandonedScope|Ownership)' --no-trees --jobs 4`, work `artifacts/arena/acceptance/62f98e52b2d-focused`) **240 PASS, 0 FAIL**; trimmed campaign (`--no-trees --jobs 4`, work `artifacts/arena/acceptance/62f98e52b2d-campaign`) **457 PASS, 0 FAIL, 4 N/A**. The 4 N/A are the known full-GC-notification rows with background GC on (`ArenaFullGcNotify` and `ArenaFullGcNotifyServer`, Release bgc1: full-GC notification is not supported with concurrent GC in stock .NET; the scopes-off control child timed out exactly as the scopes-on child did). Checked `ArenaNoEscapeTable` passed inert with the expected line; the arming asserts were active and did not fire.
