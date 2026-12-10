# Flow arenas (arena scopes across `await`): stage A record

Branch `t3/arena-flow`, base `364d1c21604` (`t3/arena-integration-2`). Every result here is
**Reported** (the worker's own run). Commands are under "How it was run".

## What was built

An arena per logical operation that follows the operation's `ExecutionContext` across `await` and
thread hops. Internal API: `System.Runtime.ArenaFlowScope.Begin()` (returns null when flows are off)
and `Dispose()`. Switches: the safe-reset set (`GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1
GCArenaSafeReset=1`) plus `GCArenaFlow=1`; workstation or server GC with background GC off.

| Piece | Where |
|---|---|
| The flow token on the context: four bytes after the two booleans (same offsets and size as the base) | `ExecutionContext.cs` (`m_arenaFlow0..3`, `ArenaFlowToken`, `WithArenaFlow`) |
| Every write of `Thread._executionContext` goes through `ExecutionContext.SetThreadContext`, which with flows on calls `ArenaFlowScope.OnContextInstalled` (a `static readonly` switch the JIT folds) | `ExecutionContext.cs:101`; the writes: `ExecutionContext.cs:198,214,395,412,429,437,626,631`, `ThreadPoolWorkQueue.cs` (dispatch loop start), `AsyncHelpers.CoreCLR.cs` (`HandleSuspended`, `RestoreContextsOnSuspension`, both `FinishSuspension*`) |
| Attach/detach: an FCall (`GC._ArenaFlowSwitch` → `GC__ArenaFlowSwitch`, `vm/comutilnative.cpp:1556`) only when the installed token differs from the one the thread last asked for (`[ThreadStatic] t_attached`) | `ArenaFlowScope.CoreCLR.cs`, `gc/allocation.cpp` `arena_flow_switch` |
| Flow structures, token = slot + reuse generation, never freed | `gc/gcpriv.h` (`arena_flow`), `gc/allocation.cpp` `arena_flow_begin`, `arena_flow_recycle` |
| Allocation: each attached thread has its own block, handed out from the flow's current region under the flow's spin lock and the owning heap's `more_space_lock_soh` | `arena_flow_try_allocate`, hook in `try_allocate_more_space`, server GC routing in `allocate_more_space` |
| The travelling block | `arena_flow_detach` (kept), `arena_flow_attach` (handed to a thread attaching alone) |
| Overflow: another region; at `GCArenaFlowMaxSize` the arena is retired and the flow continues in a further arena | `arena_flow_try_allocate`, `arena_flow_retire_arena` |
| Close retires the arena (`arena_pending_list`) | `arena_flow_close` |
| At the next GC: retired regions encoded gen0 (condemned), kept off every list | `arena_flow_on_gc_start` |
| After marking: survived bytes recorded, then released whole or folded into gen0 before the plan phase | `arena_flow_capture_survived` (`mark_phase.cpp:3362`), `arena_flow_decide_pending` (`mark_phase.cpp:3400`) |
| Parked limits: fold after `GCArenaFlowParkGCs` (4) GCs parked, fold oldest beyond `GCArenaFlowParkedCap` (64 MB used), fold all open flows at a blocking gen2 GC | `arena_flow_on_gc_start` |
| Pacing: a GC when retired bytes reach the budget (largest of the gen0 budget, twice the bytes the last GC left in place, 16 MB) or 1,024 retired regions | `arena_flow_pending_budget`, `arena_flow_pace_pending` |
| Cards for older referrers of open flows kept across ephemeral GCs | `mark_through_cards_helper` (`gcpriv.h`), `check_demotion_helper(_sip)` (`relocate_compact.cpp`), `clear_gen1_cards` (`card_table.cpp`), `compact_phase` argument (`plan_phase.cpp`), `arena_cards_p` |
| Condemned range includes retired regions; ephemeral range includes arena regions in place | `compute_gc_and_ephemeral_range` (`collect.cpp`), `arena_extend_gc_range` |
| Synchronous fast path at close (only ever one thread, attached alone, no escape, the EE's close check of this thread finds nothing): regions released at once | `arena_flow_close_ranges`, `arena_flow_reset_fast`, `ArenaCloseCheck::CheckFlowClose` |
| Oracle for flow reclaim, poison mode for released flow regions | `arena_flow_verify_release`, `arena_flow_release_region` |
| Checked-only deliberate-violation hook `GCArenaFlowForceRelease` (read under `_DEBUG` only) | `arena_initialize`, `arena_flow_decide_pending` |
| Server GC: flows have an owning heap; heap count changes re-home open flows and retired regions | `arena_rehome` |
| Walk of arenas left in place: unchanged mechanism (full walk), now also over flows, with counters; card scan behind `GCArenaCardScan` (off) | `arena_walk_objects`, `arena_card_scan` |

Lifetime decisions: a flow begun inside a flow is separate and its `Dispose` puts the outer token
back; a synchronous scope inside a flow is inert (the thread keeps allocating in the flow); a flow
begun inside a synchronous scope does not attach on that thread until it installs the context again
after the scope closed (switch returns 2); dispose on any thread; dispose twice is a no-op;
never disposed: the scope's finalizer closes the flow once the scope object is unreachable (until
then the parked limits fold it); dispose while another thread is attached: the flow is closed and
its arena retired at once, the other thread keeps allocating in its current block (a retired
region) until its next slow-path allocation, which detaches it to gen0; the next GC retires its
context before condemning the region.

## Store paths this code adds (for the store catalogue)

- Attach, detach, travelling block, thread death: move bump ranges between contexts and parked
  slots; write free-object headers (`make_unused_array`) over unused tails. No reference stores.
- `Thread._executionContext = ec` through `SetThreadContext`: the same barriered field store as the
  base. An `ExecutionContext` created inside a flow (an `AsyncLocal` set) is an arena object stored
  into the (old) `Thread` object: an escape, carded by the barrier.
- Everything the async machinery allocates inside a flow is an arena object: state machine boxes,
  `Task`s and promises, `TimerQueueTimer`s, `ValueTask` sources, runtime-async `Continuation`
  objects (allocated by the runtime-async helpers and filled by JIT-generated code: whether those
  fills use a barrier when the continuation is fresh is exactly the "destination assumed gen0"
  class the catalogue must cover), interpreter continuation data (bulk copy with
  `InlinedSetCardsAfterBulkCopyHelper`, cards set).
- `ArenaFlowScope` itself is finalizable, so it is diverted to gen0 (`arena_begin_divert` now also
  diverts for a flow-attached thread).

## Why a retired region with nothing marked holds nothing reachable

The claim: at the GC that decides a retired flow region, if no object in it is marked, no reachable
location refers into it, so releasing it cannot leave a dangling reference.

1. **The region is condemned like gen0.** `arena_flow_on_gc_start` sets its region-table entry to
   gen0 and plan gen0 (`set_region_gen_num`) before marking; `compute_gc_and_ephemeral_range`
   widens `gc_low/gc_high` over it (ephemeral GCs) and the full-GC range already covers it. So every
   marking path (`gc_mark1` through `is_in_gc_range` and the region generation) treats a reference
   into it as a reference into the condemned generation. *Existing GC invariant:* whatever the mark
   phase reaches from a root or a live referrer in a condemned region is marked.
2. **Roots.** Every thread's stack and registers, explicit frames, thread statics and the
   finalization queue are reported by `GcScanRoots` / `ScanForFinalization` for every GC, whatever
   generation is condemned. *Existing.* Retiring a thread's context at GC start
   (`fix_allocation_contexts`, now also travelling blocks via `arena_flow_fix_blocks`) makes the
   region parseable; nothing about roots is new.
3. **Handles.** Strong, pinned, ref-counted and dependent handles are scanned by the mark phase;
   handle ages of handles to arena objects are kept at gen0 while arenas are in place (GcDemote
   when `arena_rejuvenate_handles_p`, now true when any flow is in place), so a gen0 GC scans them.
   Weak handles and the sync-block cache are cleared for unmarked objects before the decision runs
   (the decision is in the `gc_join_null_dead_syncblk` section, after `GcWeakPtrScan` and
   `GcWeakPtrScanBySingleThread`). *Existing, plus the rejuvenation condition.*
4. **Older generations (gen1/gen2/UOH) through cards.** At an ephemeral GC a referrer in a
   non-condemned generation is found only through its card. The card is set at store time: the
   arena barrier sets the destination's card unconditionally for a store of an arena reference into
   another region (`jithelpers_fastwritebarriers.S`, arena flavour), and so do the C++ paths
   (`ErectWriteBarrier` with `ArenaNoteStore`, bulk copies set every card of the range). *New:* the
   card must survive the ephemeral GCs between the store and the deciding GC, during which the
   referred object was in an open flow arena that reads as gen2. Four places would have dropped it,
   and each now keeps it while a flow is in place (`arena_cards_p`):
   `mark_through_cards_helper` counts a reference into an arena region as a cross-generation
   pointer (card not cleared); `check_demotion_helper` and `check_demotion_helper_sip` set the card
   of a promoted referrer; `compact_phase` copies cards with moved plugs instead of clearing them;
   `clear_gen1_cards` is skipped. This part is the least proven: it rests on those four being the
   only places that clear a card or fail to set one for a promoted referrer. The oracle (below)
   re-derives it at every release without cards, and the store-catalogue work covers the store
   side.
5. **Other arenas.** Arenas left in place (open flows and synchronous scopes) are walked as roots
   for references into condemned regions (`arena_walk_objects`, now including flows), which marks
   what they refer to. Retired regions being decided are condemned themselves: their marked objects
   are live, their unmarked ones dead.
6. **Statics.** Static fields live in pinned-heap holder arrays (UOH): case 4.
7. **Full GC.** Everything is condemned and marked from roots; cards do not matter. Open flows are
   folded into gen0 first (`arena_flow_on_gc_start`), as synchronous scopes are.

What is new rather than inherited: condemning regions that are on no generation list (1), the
decision point after marking (survived bytes from `survived_per_region`, the figure the plan phase
already relies on for every condemned region, captured before `sort_mark_list` reuses it), and the
card retention in (4).

**The oracle** (`GCArenaVerifyClose`, `arena_flow_verify_release`) checks every region about to be
released without trusting cards or the region's own marks: every object of every generation of
every heap (unmarked objects of condemned generations skipped as dead), every object of arenas in
place, the marked objects of retired regions being folded, every thread's roots (`GcScanRoots`, once
per heap number) and every handle. A reference found is `ARENA SAFE RESET MISS flow ...`: mode 1
aborts, modes 2/3 count it (counter 53) and fold the region instead. Poison mode quarantines and
poisons released flow regions (`arena_flow_release_region`).

**The escape record's role for a flow arena** is now only the card it causes to be set. The escape
byte itself is never read for a flow's reclaim decision (the GC's marking decides), except by the
synchronous fast path, which needs "nothing stored outside" exactly as a synchronous scope does.
For synchronous scopes nothing changed: an escaped open scope is still folded at the next GC.

## Stage A results (workstation GC, background GC off)

| Check | Result |
|---|---|
| F1 builds | Release and Checked `clr.runtime+clr.corelib`, exit 0 |
| F2 `ArenaFlow` (29 cases; `large-objects` written and skipped until the base-line large-object fix lands) | exit 100, 29 passed, on Release and Checked: plain, `GCArenaVerifyClose=1` and `2`, `GCArenaPoisonReset=1` and `2`, `TieredCompilation=0`; Checked `HeapVerify=1` and `JitStress=2`; five repeats on Release; `GCStress=0xC` on Checked for six cases (16,789 to 22,061 gen0 GCs each), all pass |
| F2 deliberate violations (Checked, `GCArenaFlowForceRelease=1`; kinds heap, old, handle, other-flow) | oracle mode 1: all four abort with `ARENA SAFE RESET MISS flow heap`; mode 2: all four counted and folded (exit 100, FOLDED); poison mode 2: all four abort with `ARENA USE AFTER RESET`. On Release the switch is not read: the object stays intact (exit 1, INTACT) |
| F3 existing suites and red teams (flows off), Release and Checked, W and SV | identical to a base build of `364d1c21604`, program by program: all pass except `ArenaRegex` (exit 1 on base and here: `interpreter: only 0 of 600 closes reset`); red team 72 held and the same 6 known unsafe-code breaks; red team 2: no break. One full W run showed `gc-other-thread-during-exits` HELD instead of RESETOK; alone, three runs each, RESETOK on base and here |
| F4 disassembly, flows off, tier 1 (driver `ArenaFlowDisasm`, base `364d1c21604` against this build) | `TieredPGO=1` (default): the methods that differ between this build and base are exactly the ones that differ between two runs of base (profile-driven layout: `Dispatch`, `RunFromThreadPoolDispatchLoop`, `RunInternal`, `RestoreChangedContextToThread`, `RuntimeAsyncTaskContinuation.Execute`, `RestoreExecutionContext`, `DispatchContinuations`); every other changed method identical. `TieredPGO=0`: `ShallowClone`, `SuppressFlow`, `RestoreFlow`, `SetLocalValue`, `RunFromThreadPoolDispatchLoop`, `RunForThreadPoolUnsafe`, `Dispatch`, `HandleSuspended`, `FinishSuspensionNoContinuationContext`, `QueueUserWorkItemCallback*.Execute` identical; **different**: `RunInternal`, `RestoreInternal`, `AsyncHelpers.RestoreContexts`, `RestoreExecutionContext`, `IndentedTextWriter.WriteAsync`/`OutputTabsAsync`: the JIT no longer inlines `RestoreChangedContextToThread` into them ("unprofitable": the folded branch still counts as IL). Forcing the inline (`AggressiveInlining`) makes them identical with `TieredPGO=0` but changes `DispatchContinuations` (2 more inlined sites) and, with PGO, async method stubs; not kept |
| F4 instructions (`ArenaFlowBench`, user-mode instructions per await resume on one pinned core, 3 interleaved rounds) | base 346, this build flows off 346 (every round); flows on, no flow open, 456; inside a flow (attach + detach per resume) 834. Time: 29.1–29.4 ns, 28.9–29.4, 37.3–37.5, 84.5–85.0 |
| F5 ASP.NET safety, 64 in flight, 20 s per endpoint (stage A runtime; stage B rows below) | oracle counting (`GCArenaVerifyClose=2`): `/heavy-work-flow` 117,511 requests, `/work-flow` 284,551; counters 52 and 53 0, no `ARENA SAFE RESET MISS`, all 200; 1,001 and 273 oracle checks of released regions. Poison mode 2: 87,771 and 178,753 requests, no `ARENA USE AFTER RESET`, no crash, all 200 |

Attach and detach cost about 244 instructions and 27 ns each (the study estimated 10–20 ns).

### Parked arenas: what the walk costs (decision 8, `ArenaFlowParked`, Release, 20 gen0 GCs, nothing folded)

| parked flows | each | in place per GC | walk per GC (mark + relocate) | GC pause mean (max) | regions with a card set |
|---:|---:|---:|---:|---:|---:|
| 256 | 10 KB | 2.5 MB | 0.66 ms | 1.3 (3.1) ms | 256 of 256 |
| 256 | 150 KB | 37.5 MB | 8.0 ms | 8.6 (17.2) ms | 256 of 256 |
| 256 | 1 MB | 256 MB | 53.9 ms | 54.6 (105.9) ms | 256 of 256 |
| 1,000 | 10 KB | 9.9 MB | 2.6 ms | 3.3 (7.7) ms | 1,000 of 1,000 |
| 1,000 | 150 KB | 147 MB | 30.9 ms | 31.7 (61.6) ms | 1,000 of 1,000 |
| 1,000 | 1 MB | 1,000 MB | 208 ms | 209 (397) ms | 1,000 of 1,000 |

About 0.21 ms per MB in place, nearly all of the pause. Every parked region had a card set even
with no young reference in the program's own objects: the async machinery stores young references
into arena objects (the box awaiting a younger task). Card scan (`GCArenaCardScan=1`, 256 × 150 KB):
6.6 ms per GC against 8.0 ms: skipping card-free regions saves nothing here; a scan that starts
at the carded object instead of the region start would be needed. On the ASP.NET endpoints 99 to
100% of walked regions had a card set.

### ASP.NET (`run_matrix.py --flow`, 10 s warm-up, 20 s, 3 reps, median)

See `artifacts/arena/aspnet-heavy/f6-stageA/results.md` in the worker checkout for min–max.

| endpoint | in flight | config | req/s | p50 ms | p99 ms | pause % | gen0/gen1/gen2 | peak RSS MB | CPU µs/req | reclaimed whole | walk per GC | retired per GC |
|---|--:|---|--:|--:|--:|--:|---|--:|--:|--:|--:|--:|
| heavy-work | 64 | FW1 stock wks | 6,660 | 8.11 | 36.30 | 16.9 | 1/196/3 | 352 | 345 | | | |
| | | FW2 stock svr | 7,562 | 8.11 | 15.45 | 19.6 | 18/778/0 | 207 | 385 | | | |
| | | FW3 off | 6,630 | 8.10 | 35.62 | 16.5 | 3/199/4 | 355 | 344 | | | |
| | | FW4 flow | 6,327 | 9.32 | 17.79 | 22.4 | 1,091/0/0 | 195 | 361 | 98.3% | 5.5 MB, 1.8 ms | 16.4 MB |
| heavy-work | 256 | FW1 | 13,368 | 11.14 | 63.86 | 45.0 | 0/209/0 | 393 | 307 | | | |
| | | FW2 | 10,933 | 23.03 | 44.70 | 53.2 | 2/854/82 | 388 | 570 | | | |
| | | FW3 | 14,179 | 10.87 | 58.96 | 44.4 | 0/214/1 | 394 | 294 | | | |
| | | FW4 | 12,541 | 20.97 | 39.67 | 42.8 | 518/273/0 | 356 | 316 | 99.2% | 22.2 MB, 6.8 ms | 44.6 MB |
| work | 64 | FW1 | 15,508 | 4.07 | 7.61 | 2.9 | 267/208/0 | 174 | 102 | | | |
| | | FW2 | 15,819 | 3.95 | 6.56 | 1.8 | 178/122/0 | 176 | 102 | | | |
| | | FW3 | 15,820 | 3.98 | 6.62 | 2.8 | 247/217/0 | 172 | 102 | | | |
| | | FW4 | 13,885 | 4.19 | 15.16 | 8.3 | 271/0/0 | 334 | 160 | 99.8% | 0.18 MB, 0.11 ms | 6.1 MB |
| work | 256 | FW1 | 45,470 | 5.39 | 12.44 | 8.3 | 39/429/0 | 198 | 94 | | | |
| | | FW2 | 46,625 | 5.25 | 11.20 | 3.1 | 117/114/0 | 203 | 92 | | | |
| | | FW3 | 44,812 | 5.45 | 12.61 | 8.2 | 39/428/0 | 214 | 95 | | | |
| | | FW4 | 34,832 | 6.37 | 19.07 | 18.5 | 449/229/0 | 607 | 129 | 99.7% | 0.72 MB, 0.44 ms | 6.2 MB |

**Where flows are worse.** Throughput is lower than the same runtime with the switches off in all
four cells (−4.6% and −11.5% on `/heavy-work`, −12% and −22% on `/work`) and lower than stock
server GC in three (better only on `/heavy-work` at 256: +14.7%). The GC pause share is higher in
three cells (22.4 against 16.5% on `/heavy-work` at 64; 8.3 against 2.8% and 18.5 against 8.2% on
`/work`). `/work` uses far more memory (peak RSS 334 and 607 MB against 172 and 214) and 30 to 57%
more CPU per request. What is better: `/heavy-work` p99 (17.8 against 35.6 ms at 64, 39.7 against
59.0 at 256, also below stock server GC at 256), and `/heavy-work` peak RSS (195 against 355 MB at
64, 356 against 394 at 256); 98 to 99.8% of flow arenas are released whole at the next GC.

**Why.** (1) Each flow takes a whole 4 MB region, however little it allocates: `/work` (7.7 KB per
request) is paced by the 1,024-retired-region trigger (a GC every ~1,024 requests, 6.2 MB retired
per GC), and every request touches a fresh region's first pages: memory and CPU. (2) GCs are more
frequent than with stock gen0 (1,091 gen0 GCs against about 200 gen1 GCs at `/heavy-work` 64): each
GC walks every open flow in full (5.5 MB and 1.8 ms at 64, 22 MB and 6.8 ms at 256). The pending
budget (twice the bytes in place, at least 16 MB) halves the S3-style count against the gen0
budget alone (62 against 24 GCs in the same smoke run) but does not reach stock's GC count on the
heavy shape. (3) Attach and detach (about 27 ns each, 4 to 8 per request) and the flow middleware.
What would change it: flows sharing regions (blocks carved from per-heap flow regions, a region
released when all its blocks' flows are retired and nothing in it is marked), and a card scan
that does not walk whole regions.

## Stage B (server GC, background GC off)

### The mark-list range defect (found by the Checked server GC runs, fixed in `1455a97d43f`)

- **What ended up on the mark list.** Objects of retired flow regions (closed flows, and arenas
  retired at the size cap) that the deciding GC marked. Those regions are condemned off-list: from
  `arena_flow_on_gc_start` to `arena_flow_decide_pending` they are encoded gen0 but on no
  generation list. `m_boundary` puts every marked object of a condemned region on the mark list,
  so their survivors are there. Parked (open) flows are encoded gen2, never condemned, never marked,
  never on the mark list.
- **Why it tripped.** Server GC's `sort_mark_list` (`mark_phase.cpp`) computes the sort range
  `[low, high)` and the ephemeral size from the condemned generations' region lists only; the
  retired regions were outside it (`assert ((low <= item) && (item < high))`, `mark_phase.cpp:403`).
  Workstation GC sorts with `slow`/`shigh`, which `m_boundary` updates at every push
  (`gcinternal.h:2185`), so it was not affected.
- **What Release did with such an item.** With more than 8,192 items per heap on AVX2 hardware,
  `do_vxsort` (`gc.cpp:2930`) packs each 64-bit item into 32 bits relative to `range_low` when the
  range fits (`vxsort.h:216`, `packer.h:60`): an item outside the range comes back as a different
  address. The pieces assigned per region would then hold wrong addresses and the plan phase of a
  folded region would read plugs that are not objects. **Corruption, shown in Release** by the case
  `mark-list-wide` (12,000 survivors in a retired flow region and 12,000 in gen0, 8 rounds): server
  GC, DATAS at one heap, `DOTNET_GCgen0size=0x8000000`, the AVX2 sort reached (lldb on
  `do_vxsort_avx2`); a Release build without the fix segfaults 3 of 3 runs, with it 3 of 3 pass;
  Checked without the fix asserts 3 of 3 even without `GCgen0size`. Without the larger gen0 budget
  Release does not reach the sort: the GC drops a mark list longer than 1/256 of the ephemeral
  bytes, and before the fix the retired regions were not counted in those bytes. Earlier tests
  passed because their lists stayed under the AVX2 threshold or were dropped that way.
- **The fix.** `sort_mark_list` widens `low`, `high` and the ephemeral size over the regions on
  `arena_deciding_list` (`mark_phase.cpp`, `USE_REGIONS && ARENA_SCOPES` block). After it, every
  Checked server GC configuration passes (table below).

A second Checked-only assert, in the flow oracle under server GC (`is_in_heap_range` on an
interior stack root that points outside the heap), was a diagnostic bug: the oracle now uses a plain
range check, as the scope oracle does (`arena_flow_condemned_p`, `278c0c75a79`). It also aborts under
workstation GC with `GCArenaVerifyClose=1`. **It reproduces with the old test program on the old
runtime:** `ArenaFlow` compiled from the `bc96afca88e` source on a Checked `bc96afca88e` runtime
aborts 5 of 12 runs (an independent verifier: 5 of 9 in another series); the fixed runtime 0 of 20.
With `ArenaFlow` compiled from the `d24b4ef834e` source the old runtime aborted 0 of 6 (and 0 of 8
here, with only the old range check restored): the newer program's cases change which roots are
live when a flow region is released.

### Independent verification of `d24b4ef834e` (clean checkout, Release and Checked)

Whole suite 33 passed, 1 skipped (`large-objects`), Release and Checked, workstation GC, server GC
and Checked server GC with 2 heaps (5 of 5 exit 100). `mark-list-wide` (server GC,
`GCgen0size=0x8000000`): old Release segfault 3 of 3, old Checked assert 3 of 3, new 6 of 6 pass.
`stale-token`: old 4 of 20,000 matched (first at 4,095) in 2 of 2 runs, new 0. `--violate
old-nobarrier`: old fails as in the table, new FOLDED 4 of 4. `collectible-open-flow`: old fails
with `GCArenaCardScan=1` only, new passes both. `mark-overflow-retired` (Checked,
`GCArenaMarkStackLimit=10`): new 6 of 6, 240,034 or 240,035 objects rescanned.

### F5 on `d24b4ef834e` (ASP.NET, 64 in flight, 20 s per endpoint)

| run | endpoint | requests | non-200 | misses (53) | use after reset | released whole | oracle checks |
|---|---|--:|--:|--:|--:|--:|--:|
| server GC, `GCArenaVerifyClose=2` | `/heavy-work-flow` | 78,817 | 0 | 0 | 0 | 74,519 | 550 |
| | `/work-flow` | 184,636 | 0 | 0 | 0 | 178,330 | 175 |
| server GC, `GCArenaPoisonReset=2` | `/heavy-work-flow` | 76,551 | 0 | 0 | 0 | 73,240 | |
| | `/work-flow` | 172,464 | 0 | 0 | 0 | 168,767 | |
| workstation GC, `GCArenaVerifyClose=2` | `/heavy-work-flow` | 116,911 | 0 | 0 | 0 | 113,175 | 996 |
| | `/work-flow` | 282,096 | 0 | 0 | 0 | 277,207 | 271 |

### Large objects and the oracle

The flow oracle (`arena_flow_verify_release`) runs inside the deciding GC (the mark phase's joined
section): it neither suspends the EE nor marks a GC as started (it does not use
`arena_verify_suspend`), so it does not add GCs that a hard-limit large-object allocation would
count as retries. The synchronous fast path at close released regions without any oracle hook; it
is now disabled while `GCArenaVerifyClose` is set, so every flow region released under the oracle
is checked by it. `large-objects` stays skipped until the base-line fix is named.

### Collectible types in flows

A retired flow region is condemned at the deciding GC: marking an object in it goes through
`mark_through_object` (`mark_phase.cpp:2418`), which marks the object's class (loader) object when
the type is collectible. So a reachable instance in a retired region keeps its loader alive until
the region is released (released only if nothing in it was marked, in which case no instance is
reachable); a region with a reachable instance is folded and its objects are ordinary gen0
objects. While the flow is open (parked or attached) the full walk reports the loader for every
object (`arena_walk_region`, `COLLECTIBLE_CLASS` block). The card scan (`GCArenaCardScan=1`) used
to report it only when the object's first card was set and skipped regions with no card at all; no
store sets that card (`ErectWriteBarrierForMT` has no caller), and an arena object is never promoted
(where the stock GC sets the card of an object whose loader is younger,
`check_class_object_demotion`). Case `collectible-open-flow` (an emitted collectible type whose
loader object is young, one instance in an open flow, two gen0 GCs) showed the loader collected
with the card scan on. Fixed in `d24b4ef834e`: the card scan reports the loader of every
collectible object, and its mark phase scans regions with no card too (they carried a card in 100%
of the ASP.NET cases, so this costs nothing there). The case passes with the card scan on and off.

### Review defects (two reading reviews of `bc96afca88e`)

| # | claim | verdict | evidence | fix |
|---|---|---|---|---|
| 1 | a mark stack overflow never rescans retired regions | **confirmed** | case `mark-overflow-retired` (20,000 nodes, each with 24 references, in a flow, rooted from a static) with the Checked-only `GCArenaMarkStackLimit=10`: unfixed, 6 of 6 runs corrupt the heap (W and SV; plain, oracle, poison); without the hook the stack grows and nothing overflows. The old runtime has no such setting, so the 'before' is this recipe: on `08436440ea2` or later, change the condition of the `ARENA_SCOPES` block at the end of `process_mark_overflow_internal` (`mark_phase.cpp`) to `if (false && ...)` in both its `MULTIPLE_HEAPS` and workstation forms, build Checked, run with `GCArenaMarkStackLimit=10` | `process_mark_overflow_internal` also walks `arena_deciding_list` (`08436440ea2`); 6 of 6 pass, 240,034 objects rescanned |
| 2 | `sort_mark_list` range excludes retired regions; Release exposed above 8,192 items | **confirmed, Release shown** | see above | `1455a97d43f` |
| 3 | a retire that finds no record leaves the regions on a closed flow | **confirmed** by reading, out of memory only | | a reserve record allocated at init, never pooled: a retire always finds a pending record, a pooled one or the reserve (`FATAL_GC_ERROR` if not) |
| 4 | tokens repeat (12-bit generation, last-in first-out reuse) | **confirmed** | case `stale-token`: a context captured in a closed flow, run inside 20,000 later flows: 4 matches, the first at flow 4,095 | 18 slot bits and 14 generation bits, oldest free slot first and only once 1,024 are free: 0 of 20,000; a slot wraps after about 16.8 million flows. Not eliminated; harm is performance only (a stale context's allocations go to an unrelated flow) |
| 5 | the counting oracle folds a rescued region with nothing marked, and the plan phase frees it anyway | **confirmed**, and the card was missing too | `--violate old-nobarrier` (a store without the write barrier into an older array, no forced release): old build counts the miss, then segfaults (Release, W and SV) or asserts in Checked (W: `RawGetMethodTable()` in `SetMarked`; SV on `bc96afca88e`: the `sort_mark_list` range assert, defect 2) | counting mode marks every object of a rescued region and what it reaches (`arena_flow_keep_rescued`; mark list off for that GC, survival recounted from the mark bits), and sets the slot's card; FOLDED, exit 100, W and SV, Release and Checked |
| 6 / D4 | cost with flows off before tier 1 or without PGO | **confirmed** (see below) | | not changed |
| D3 | card scan misses collectible loaders | **confirmed** | above | above |

### Stage B results: ASP.NET under server GC (`run_matrix.py --flow`, 10 s warm-up, 20 s, 3 reps, median; 8 heaps, DATAS)

`artifacts/arena/aspnet-heavy/f6-stageB/results.md` in the worker checkout has min–max. FW2 stock
server GC (background GC on), FW7 stock with background GC off, FW6 this runtime with the switches
off, FW5 flows (U X S + `GCArenaFlow`, `-flow` endpoints). Runtime: `7241d5fbc6f` (the stage B fixes
since change no pacing).

| endpoint | in flight | config | req/s | p50 ms | p99 ms | pause % | gen0/gen1/gen2 | peak RSS MB | CPU µs/req | reclaimed whole | walk thread-ms / pause ms |
|---|--:|---|--:|--:|--:|--:|---|--:|--:|--:|--:|
| heavy-work | 64 | FW2 | 7,564 | 8.12 | 15.89 | 20.4 | 24/790/0 | 207 | 391 | | |
| | | FW7 | 7,463 | 8.15 | 16.45 | 22.9 | 41/769/0 | 210 | 381 | | |
| | | FW6 | 7,345 | 8.21 | 16.39 | 23.0 | 34/757/0 | 208 | 384 | | |
| | | FW5 | 4,310 | 12.35 | 32.62 | 20.9 | 585/18/3 | 3,034 | 774 | 97.4% | 1,502 / 4,186 |
| heavy-work | 256 | FW2 | 10,950 | 23.34 | 45.28 | 53.4 | 1/835/60 | 366 | 576 | | |
| | | FW7 | 11,522 | 22.43 | 44.00 | 53.4 | 0/804/42 | 336 | 531 | | |
| | | FW6 | 11,811 | 22.20 | 39.57 | 52.8 | 0/836/37 | 328 | 545 | | |
| | | FW5 | 5,116 | 41.40 | 198.98 | 28.2 | 376/39/1 | 2,903 | 741 | 99.0% | 3,425 / 5,653 |
| work | 64 | FW2 | 15,670 | 3.84 | 6.97 | 1.9 | 172/113/0 | 176 | 107 | | |
| | | FW7 | 15,824 | 3.93 | 6.59 | 1.9 | 185/116/0 | 171 | 102 | | |
| | | FW6 | 15,070 | 4.36 | 8.06 | 1.7 | 157/116/0 | 167 | 104 | | |
| | | FW5 | 9,142 | 5.02 | 20.62 | 15.6 | 165/2/7 | 427 | 279 | 99.6% | 35 / 3,135 |
| work | 256 | FW2 | 48,510 | 5.12 | 10.24 | 3.0 | 38/190/1 | 203 | 94 | | |
| | | FW7 | 46,717 | 5.29 | 10.68 | 2.5 | 110/131/0 | 208 | 95 | | |
| | | FW6 | 48,449 | 5.12 | 10.38 | 2.8 | 63/189/1 | 204 | 94 | | |
| | | FW5 | 10,565 | 18.30 | 173.56 | 20.3 | 185/19/1 | 480 | 274 | 99.7% | 148 / 4,059 |

**Server GC flows are much worse than workstation flows**, in every cell: throughput −41% and
−57% (`/heavy-work`), −39% and −78% (`/work`) against the same runtime with the switches off, CPU
per request 2 to 2.9 times, and peak RSS about 3 GB on `/heavy-work` while the GC's own peak
committed bytes stay at 167 MB (FW5 `/heavy-work` 64; FW6: 207 RSS, 193 committed). The resident
memory the GC no longer counts as committed is the first thing to explain (below). The switches-off
runtime matches stock server GC (FW6 against FW7: −1.6% to +3.7%).

**(a) The walk's share of the pause (server GC).** Counter 93 is thread time summed over the
heaps' GC threads, so against the wall pause it is an upper bound: `/heavy-work` 36% at 64 and
61% at 256, `/work` 1.1% and 3.6%. (The walk times include the per-object card check that counter
99 adds.)

### Pacing (workstation and server GC, `--reps 1`, `GCArenaFlowPendingRegions=0x2000`)

| endpoint | in flight | budget | W req/s | W gen0/gen1 | W pause % | W RSS MB | S req/s | S pause % | S RSS MB |
|---|--:|--:|--:|---|--:|--:|--:|--:|--:|
| heavy-work | 64 | 16 MB floor (FW4/FW5) | 6,327 | 1,091/0 | 22.4 | 195 | 4,310 | 20.9 | 3,034 |
| | | 32 MB | 6,832 | 600/0 | 14.2 | 250 | 4,522 | 23.3 | 3,035 |
| | | 64 MB | 7,185 | 316/0 | 10.3 | 293 | 4,827 | 24.7 | 2,998 |
| | | 96 MB | 7,300 | 214/0 | 8.4 | 360 | 4,945 | 25.0 | 2,996 |
| | | 128 MB | **7,372** | 162/0 | 7.7 | 338 | 5,041 | 21.5 | 2,970 |
| | | switches off (FW3 / FW6) | 6,630 | 3/199 | 16.5 | 355 | 7,345 | 23.0 | 208 |
| heavy-work | 256 | 16 MB floor | 12,541 | 518/273 | 42.8 | 356 | 5,116 | 28.2 | 2,903 |
| | | 32 MB | 10,641 | 553/384 | 52.7 | 308 | 5,003 | 28.6 | 2,930 |
| | | 64 MB | 14,130 | 416/206 | 38.7 | 448 | 5,629 | 29.5 | 2,983 |
| | | 96 MB | 16,119 | 348/125 | 31.1 | 601 | 5,671 | 29.4 | 2,995 |
| | | 128 MB | **18,110** | 262/137 | 26.0 | 604 | 5,997 | 27.8 | 2,880 |
| | | switches off | 14,179 | 0/214 | 44.4 | 394 | 11,811 | 52.8 | 328 |

Workstation: the review's account holds. With a budget near what stock gen0 uses, flows pass the
switches-off runtime on `/heavy-work` (+11% at 64, +28% at 256, p99 19.3 against 35.6 ms and 31.4
against 59.0) at the cost of more RSS at 256 (604 against 394 MB). The fixed 16 MB floor was the
cause of the GC count. Server GC: the budget moves throughput by 15% at most and RSS not at all;
pacing is not the server GC problem.

`/work`, retired regions per GC (`GCArenaFlowPendingRegions`; default 1,024):

| in flight | regions | W req/s | W gen0/gen1 | W pause % | W pause ms per GC | W RSS MB | W CPU µs/req | S req/s | S RSS MB |
|--:|--:|--:|---|--:|--:|--:|--:|--:|--:|
| 64 | 256 | 13,024 | 1,014/0 | 14.5 | 2.9 | 187 | 174 | 8,048 | 757 |
| | 1,024 (FW4/FW5) | 13,885 | 271/0 | 8.3 | 6.3 (FW4v) | 334 | 160 | 9,142 | 427 |
| | 4,096 | 14,798 | 113/0 | 5.9 | 10.4 | 307 | 147 | 9,289 | 412 |
| | switches off | 15,820 | 247/217 | 2.8 | | 172 | 102 | 15,070 | 167 |
| 256 | 256 | 25,369 | 1,204/768 | 36.4 | 3.7 | 230 | 151 | 7,475 | 630 |
| | 1,024 | 34,832 | 449/229 | 18.5 | 5.5 (FW4v) | 607 | 129 | 10,565 | 480 |
| | 4,096 | 37,165 | 225/57 | 13.1 | 9.3 | 553 | 127 | 11,466 | 437 |
| | switches off | 44,812 | 39/428 | 8.2 | | 214 | 95 | 48,449 | 204 |

Pause per GC grows with the regions released per GC, but by about 1.5 µs per region ((9.3 − 3.7)
ms / 3,840 regions at 256): at 1,024 regions that is 1.5 ms of a 5.5 ms GC. Fewer GCs pay more than
cheaper GCs here. RSS at 256 regions is lower (187 against 334 MB at 64), as the RSS-per-region
reading predicts, but throughput drops.

### (b) Where the CPU per request goes (workstation `/work`, 64 in flight)

FW4 160 µs per request against 102 with the switches off: +58 µs.

| part | evidence | µs/req |
|---|---|--:|
| first touch of each flow's block (32 KB quantum against 8 KB) | FW4q 152 | about 8 |
| decommit and recommit of free regions | FW4v (`GCRetainVM=1`) 159 | about 1 |
| GCs: pause | 8.3% of 20 s over 277,700 requests; 4,096 regions per GC: 147 µs | about 6 (13 with the GC count) |
| the walk | counter 93 | 0.1 |
| attach and detach | 4 to 8 per request at about 27 ns | 0.2 |
| not explained | | about 35 to 40 |

The first review's account (region release and per-flow acquisition) explains part of the pause
but not the CPU; first touch and decommit are small. What is left is per-flow work outside the GC:
`ArenaFlowScope.Begin`/`Dispose` (two QCalls, the global flow lock taken five to six times per
flow, a fresh region from the free list per flow), and the flow middleware itself (one more
async state machine, a `TaskCompletionSource` and the finalizable scope object per request), which
the switches-off rows do not run. `perf` is not installed here; the isolating runs are below.

### (c) Card census (`GCArenaCardCensus=1`, `/heavy-work-flow` and `/work-flow`, 64 in flight)

| run | walked regions with a card | slots under set cards | slots whose child is condemned: carded / uncarded | walked KB per region | carded-object KB per carded region |
|---|---|--:|--:|--:|--:|
| W `/heavy-work-flow` | 41,344 of 41,344 | 3,528,146 | 207,394 / **0** | 139 | 2.2 |
| W `/work-flow` | 7,529 of 7,529 | 1,431,499 | 46,970 / **0** | 5.3 | 5.4 |
| S `/heavy-work-flow` | 24,707 of 26,395 | 1,534,861 | 123,503 / **0** | 140 | 2.2 |
| S `/work-flow` | 5,322 of 5,395 | 1,004,775 | 33,024 / **0** | 5.3 | 5.4 |

(The last two columns are from the stage B FW4/FW5 rows.) No slot that needed a card lacked one: the
card requirement held on every walked slot. **Which stores set the cards:** in every run one pair
appears once per region: an async state machine box in the arena referring to the flow's
`ExecutionContext`, which `ArenaFlowScope.Begin` allocates in gen0 before the thread attaches
(41,215 slots for 41,344 regions on W `/heavy-work-flow`). Where the table filled inside the window
(S `/work-flow`) the flow middleware's box also refers to its `TaskCompletionSource` and to the
`ArenaFlowScope` object (finalizable, so diverted to gen0), each once per region. Both reviews'
accounts are right; the `ExecutionContext` is the one in every region. (The table has 8 entries and
filled during warm-up on the other runs: their later pairs are counted only in the overflow
counter.)

On `/heavy-work` a scan that starts at carded objects would visit 2.2 KB of a 139 KB region (1.6%);
on `/work` the region holds 5.3 KB and the carded objects 5.4 KB (everything; the region is tiny).

### Isolation runs (`--reps 1`)

| run | endpoint | in flight | req/s | CPU µs/req | p99 ms | peak RSS MB | GC peak committed MB |
|---|---|--:|--:|--:|--:|--:|--:|
| FW3f: `-flow` endpoints, flows off, W | `/work-flow` | 64 | 14,223 | 108 | 8.61 | 171 | 158 |
| | | 256 | 43,207 | 100 | 7.96 | 195 | 180 |
| | `/heavy-work-flow` | 64 | 6,636 | 348 | 34.79 | 347 | 318 |
| | | 256 | 12,826 | 316 | 61.39 | 393 | 384 |
| FW6f: the same, S | `/heavy-work-flow` | 64 | 7,154 | 407 | 16.22 | 208 | 192 |
| | | 256 | 11,459 | 524 | 28.38 | 323 | 287 |
| | `/work-flow` | 64 | 15,097 | 104 | 6.76 | 167 | 160 |
| | | 256 | 44,815 | 94 | 6.85 | 204 | 197 |
| FW5v: S flows, `GCRetainVM=1` | `/heavy-work-flow` | 64 | 4,352 | 740 | 24.37 | 3,038 | 169 |
| | | 256 | 5,188 | 727 | 131.67 | 3,120 | 229 |
| | `/work-flow` | 64 | 8,938 | 290 | 14.61 | 425 | 176 |
| | | 256 | 10,569 | 275 | 153.43 | 489 | 169 |
| FW4r: W flows, 1 MB regions | `/heavy-work-flow` | 64 / 256 | 6,404 / 12,665 | 352 / 314 | | 193 / 348 | |
| | `/work-flow` | 64 / 256 | 14,226 / 36,229 | 156 / 126 | | 285 / 558 | |
| FW5r: S flows, 1 MB regions | `/heavy-work-flow` | 64 / 256 | 4,607 / 4,591 | 596 / 867 | | **4,321 / 10,140** | 154 / 173 |
| | `/work-flow` | 64 / 256 | 9,187 / 10,159 | 299 / 341 | | 986 / 1,099 | 157 / 158 |

- **The flow middleware** (an extra async layer, a `TaskCompletionSource` and the scope object per
  request) costs about 6 µs per request on `/work` (FW3f against FW3: 108 against 102 at 64, 100
  against 95 at 256; −10% and −3.6% throughput) and nothing measurable on `/heavy-work`; under server GC (FW6f against FW6) −2.6% to −7.5%
  with normal memory, so the server GC flow results are not the middleware's. Of the 58
  µs on `/work` at 64, about 30 remain unexplained after first touch, decommit, GCs, walk, attach
  and detach, and the middleware; what is left is per-flow work in `Begin`/`Dispose` and region
  acquisition and release, which `perf` would split (not installed here).
- **Region size (1 MB, workstation)** changes nothing measurable (within 3% of FW4 everywhere).
- **Server GC flows hold resident memory the GC does not count as committed.** Under workstation
  GC peak RSS tracks the GC's peak committed bytes (FW4 `/work-flow` 256: 608 against 614 MB);
  under server GC with flows it does not (FW5 `/heavy-work-flow` 64: 3,034 against 167 MB), and it
  gets worse with smaller regions (1 MB: 10.1 GB at 256) and is not changed by `GCRetainVM`. The
  switches-off runtime under server GC is normal (FW6: 208 against 193). So it is not gradual
  decommit, and it grows with the number of regions turned over: memory committed or kept resident
  outside the GC's accounting, per region, under server GC only. Not found yet; the open runs split
  DATAS off and one heap. This is the first thing to fix before any server GC number means
  anything, and plausibly the cause of the doubled CPU per request (page faults and the kernel).

### D4: cost with flows off (instructions per await resume, `ArenaFlowBench`, one pinned core)

| mode | IL CoreLib: base / this build | R2R CoreLib: base / this build |
|---|---|---|
| tier 1 with PGO (default) | 346 / 346 | 346 / 346 |
| tier 1, `TieredPGO=0` | 391 / 414 (+23) | 391 / 414 (+23) |
| `TieredCompilation=0` | 397 / 420 (+23) | 455 / 465 (+10) |
| no tier-up (`TC_CallCounting=0`) | 1,817 / 1,847 (+30) | 1,015 / 1,025 (+10) |

Time, IL CoreLib, three interleaved timed rounds: tier 1 29.2–29.9 ns both; `TieredCompilation=0`
42.5–42.9 base against 40.2–40.4 here (the instruction count is higher, the time is not);
no tier-up 243.5–245.9 against 247.4–247.9. R2R: both CoreLibs compiled with a crossgen2 built from
this branch (the SDK package's crossgen2 output was not used by the runtime). The +23 without PGO
is one cause: `RestoreChangedContextToThread` is no longer inlined into `RunInternal` (two call
sites per resume; its IL grew by the `Enabled` check, which the non-PGO inliner counts although the
branch folds). `AggressiveInlining` on it fixes this and changes PGO-on code elsewhere (stage A F4).

### Judgements asked for

- **Recommendation.** Not shared regions and not the object-start card scan first: (1) the server
  GC resident-memory defect above, which decides every server GC number; (2) a pending budget that
  follows what stock gen0 would use (measured: flows then beat the switches-off runtime on
  `/heavy-work`, +11% and +28%), capped by memory load and the hard limit; (3) allocate the flow's
  `ExecutionContext` in the arena (or promote it) and drop the scope's finalizer (the census shows
  these are the stores that card every region). Then, of the two: the **object-start card scan**
  for heavy flows (walk 59% of the pause on `/heavy-work` at 256 with the 128 MB budget; the carded
  objects are 2.2 KB of 139 KB per region, so it would visit about 1.6% of the bytes), behind the
  watermark below so that it does not depend on the store catalogue; **shared regions** for small
  flows (`/work`: 5.3 KB per 4 MB region; pause, RSS and much of the per-flow cost follow the region
  count) after that.
- **The watermark (second review): sound, with three conditions.** Walk fully only the objects
  allocated since the last GC (above a per-region mark set at each GC; contexts and travelling
  blocks are retired at GC start, so every object allocated after a GC lies above it), card-scan the
  rest. The walk of a crossing object must set the card of every slot whose child is condemned
  **or in another arena region** (open or retired: a reference into an open flow needs no card now
  but does once that flow retires), and the card at the object's start when its type is
  collectible (what `check_class_object_demotion` does for a promoted object). Cards must then not
  be cleared while they refer into an arena region (as `arena_cards_p` keeps them now). Under those
  conditions the card requirement for objects below the mark is the stock GC's own (a store after
  the object's first GC goes through the barrier), and the barrier-less "destination is fresh"
  stores land above the mark by construction, provided no GC can run between the allocation and
  such a store, which the stock GC already requires.
- **Clearing arena cards: the second review's rule**, clear a card when none of its slots refers
  to a condemned generation or into another arena region, the stock rule with arena regions counted
  as younger. It matters only once a card scan is the mechanism; with the full walk cards cost
  nothing at mark time. Today the box that awaited a task keeps its card for the life of the flow.
- **Relocate from the slots the mark walk recorded: agree.** Nothing writes an arena slot between
  the mark and relocate phases (EE suspended; the plan phase does not touch off-list regions; the
  counting oracle only sets cards), so a slot list recorded during the mark walk (slots whose child
  was condemned) is exactly what relocation needs; fall back to the full walk if the list overflows.
- **Store paths this stage adds:** none in managed code. In the GC, the counting oracle sets the
  card of a slot it finds (`arena_flow_verify_objects`); the census reads only.

## Stage C: designs proposed for review (not built)

### Shared regions for small flows

**What.** A flow starts in a per-heap shared flow region: each block it takes (one quantum) is
carved from the heap's current shared region, which many flows use. A flow that reaches a threshold
(proposed 64 KB) takes private regions from then on, as today. The aim is `/work`: 5.3 KB per flow
in a whole 4 MB region, where pause, RSS and much of the per-flow cost follow the region count.

**Membership.** A shared region keeps a count of the flows that still hold a block in it
(incremented when a block is handed to a flow, decremented when that flow retires its arena: close,
size cap, or the park fold), under the heap's `more_space_lock_soh`, which every block hand-out
already holds. A flow lists the shared regions it took blocks from (at most a few, since it moves to
private regions at the threshold).

**When such a region may be condemned.** Only when its count is zero: every flow that allocated in
it has retired. Until then it stays in place like an open flow's region (encoded gen2, on no
generation list, walked as roots by the full walk or card scan, its referrers' cards kept), and the
objects of flows that closed earlier stay in it, treated as live. When the last flow retires, the
region joins `arena_pending_list` as a unit and the next GC condemns it like any retired region.
When it is sealed is below.

**What 'nothing marked' means for it.** The same as for a private region, over the whole region: at
the deciding GC every object of every flow that used it is condemned, so nothing marked means no
reachable reference to any of them (the stage A argument applies unchanged, because the argument is
about a condemned region, not about a flow). Something marked folds the whole region, including dead
objects of other flows, which the plan phase then frees as ordinary gen0 garbage.

**Sealing, and the bound on how long a closed flow's objects stay roots.** The rule:
1. At every GC start the heap's current shared region is sealed (no further blocks), whatever its
   fill. Contexts and travelling blocks are retired at GC start (`fix_allocation_contexts`,
   `arena_flow_fix_blocks`), so after that no thread holds a block in a sealed region: no thread
   ever allocates in it again. New blocks come from a new current region.
2. A sealed region whose count is zero joins `arena_pending_list` at that GC start and is condemned
   and decided by that GC.
3. A sealed region whose count is still above zero after `GCArenaFlowParkGCs` GCs (default 4) is
   folded, whether the flows that hold blocks in it are attached or parked: no thread allocates in
   it (point 1), so folding it is safe, and each flow drops it from its list.

Bound: a shared region is current for at most one GC interval; it is then sealed, and is decided
at the first GC at which its count is zero, or folded at the park limit, so every shared region is
decided or folded within `GCArenaFlowParkGCs` + 1 GCs of being created (5 with the default). The
objects of a closed flow stay roots for at most that long, on a quiet server as on a busy one (a
quiet server's GCs are what bound it in time; a server with no GCs allocates nothing).

**The synchronous fast path** is not used for a flow that holds a block in a shared region: it
resets a flow's regions at close without a GC, which needs the flow to own them. A flow that
reached private regions keeps it for those only if it holds no shared block.

**The parked limits.** A parked flow past the limit folds its arena; for a shared region that means
folding the whole region, including the open blocks of other flows: always safe (folding never
frees), and each such flow drops the region from its list and allocates elsewhere. The parked cap
counts a shared region's bytes once.

**What changes in the safety argument.** Only the condition for condemning a region (count zero,
sealed) and the fold of shared regions; marking, the decision, the oracle and the cards are as now.
The risk is in the count. Reachable objects of a flow still open are marked through its roots
(stack, context, in-place arenas are walked as roots), so a wrong count does not by itself free a
reachable object; the danger is a flow that keeps allocating into a region after the region was
released (a block handed out without an increment, or a decrement before the flow's last block in
it is retired). That is a use after release, which poison mode detects (released regions are
quarantined and poisoned) and which the oracle cannot see. So the count needs its own check: in the
Checked build, a GC that condemns a shared region asserts that no open flow lists it and no context
holds a block in it.

### The watermark for parked flows (the card scan made independent of the store catalogue)

**What.** Each open flow region gets a mark at each GC: its `allocated` at the end of that GC.
At the next ephemeral GC the objects above the mark (allocated since) are walked in full; those
below are card-scanned (only slots under set cards).

**Conditions for soundness** (all needed):
1. Every object allocated after a GC lies above that GC's mark. Contexts and travelling blocks are
   retired at GC start (`fix_allocation_contexts`, `arena_flow_fix_blocks`), and blocks are handed
   out from `allocated` upward, so yes.
2. When an object crosses the mark (its first card-scanned GC follows the full walk), the full walk
   sets (keeps) the card of every slot whose child, **after** this GC, is in any generation younger
   than the arena region reads (gen0 or gen1, including objects the GC in progress promotes or
   demotes into them), **or in any other arena region** (open or retired: a reference into an open
   flow needs no card now but does once that flow retires and its region is condemned), and the
   card of the object's start if its type is collectible (what `check_class_object_demotion` does
   for a promoted object). This is the stock rule, not 'condemned in this GC': a slot whose child
   is in gen1 during a gen0 GC must keep its card, or the next gen1 GC card-scans it with the card
   clear. *(Corrected after review: the first version said 'condemned generation', one case short.)*
   The full walk already applies the stock rule to every slot it visits: arena regions are walked
   with `current_gen = max_generation`, and `mark_through_cards_helper` counts a slot as a
   cross-generation pointer when the child, after relocation, is younger than that (or, with
   `arena_cards_p`, in an arena region); the watermark only has to turn 'counted' into 'card set'
   for the crossing objects, which the census shows is already true (no slot with a condemned child
   under a clear card), but which the design must guarantee rather than observe.
3. Those cards are never cleared while their slots refer into an arena region (as `arena_cards_p`
   keeps them now; the stock clearing rule counts a reference into an arena region as younger).
4. A store into an object below the mark goes through the write barrier (it sets the card for an
   ephemeral or arena referent). Stores that skip the barrier because the destination is believed
   fresh must happen with no GC between the allocation and the store, so the object is still above
   the mark. The stock GC already relies on that for objects that survive a GC.
5. Relocation updates slots exactly as marking visited them (full above, carded below), and the
   mark moves to `allocated` only after the GC.

Under these, a slot below the mark that refers to a condemned object always has its card set, so
the card scan finds every reference the full walk would, without trusting the store catalogue for
the risk class it exists for (barrier-less fills of fresh objects).

### Review note: arena objects and the finalization and weak-handle scans

An inference in the design review was that an arena object is not marked in an ephemeral GC, so an
object reachable only through another arena object would look unreachable to the finalization,
weak-handle and dependent-handle scans. It does not, for regions in place: those scans ask
`GCHeap::IsPromoted2`, which under regions returns true for any object whose region's generation is
above the condemned one (`interface.cpp:772`, `is_in_condemned_gc` at `gcinternal.h:159`); an open
flow's region is encoded gen2, so its objects count as promoted, and the objects they refer to in
the condemned generations are marked by the arena walk (`mark_phase.cpp:3218`) before the short weak
scan (3382), finalization (3406) and the dependent-handle rescans. A retired region being decided is
different by design: it is encoded gen0 at GC start, so `is_mark_set` decides for its objects, an
unmarked one is dead for those scans exactly as for the release decision, and that is the premise
of the release. (A full GC folds open flows into gen0 first, so stock marking applies.)

## Stage C results

Commits: `f8d5b04dd2d` (C0), `6f734ca4be7` (C1), `f91c60bfadb` (C2), `af951004e0a` (C3/C4, the flow
as an `AsyncLocal`), `842bba79594` (outer-context fix). Timed rows: one pass of
`aspnet/verify-flow.sh` (3 repetitions, 10 s + 20 s, medians) on `842bba79594`.

| cell | config | req/s | p99 ms | pause % | gen0/gen1/gen2 | peak RSS MB | CPU µs/req |
|---|---|--:|--:|--:|---|--:|--:|
| W `/heavy-work` 64 | switches off | 6,448 | 37.56 | 17.6 | 0/188/2 | 346 | 354.9 |
| | flows, no setting | **7,485** | 15.52 | 5.3 | 208/0/0 | 521 | 279.4 |
| | flows, budget 128 MB | 7,478 | 15.55 | 4.3 | 165/0/0 | 580 | 283.0 |
| W `/heavy-work` 256 | switches off | 12,301 | 71.51 | 43.5 | 0/188/0 | 394 | 308.3 |
| | flows, no setting | **15,133** | 48.87 | 19.5 | 156/68/0 | 710 | 309.0 |
| | flows, budget 128 MB | 17,202 | 30.40 | 26.5 | 250/133/0 | 603 | 295.4 |
| S `/heavy-work` 64 | switches off | 6,927 | 22.83 | 19.3 | 192/533/0 | 206 | 351.0 |
| | flows | 5,537 | 17.32 | 21.6 | 1,656/0/0 | 342 | 341.6 |
| W `/work` 64 | switches off | 14,328 | 8.88 | 2.8 | 238/198/0 | 172 | 102.6 |
| | flows | **14,796** | 9.76 | 5.4 | 320/0/0 | 471 | 129.4 |

**C1 (server GC memory).** Cause and fix as reported: released flow regions were surplus to the
free-region budget (`compute_basic_region_budgets`, from gen0..gen2 growth only) and server GC queued
them for gradual decommit, committed and unusable; new flows took fresh regions (15,980 committed
region heads of 196 KB at steady state, 2.7 GB resident against 167 MB the GC reported, which leaves
the free bucket out). The budget now includes the regions flows took from each heap since the last
GC (`arena_flow_regions_taken`, snapshotted at GC start, added to the budget but not the minimum: the
minimum made the deficit loop in `distribute_free_regions` spin, which hung a run before the fix
was committed). Server GC flows: RSS 3,034 → 342 MB, req/s 4,310 → 5,537 (against 6,927 off).

**C2 (pacing).** The GC counts retired flow bytes as gen0 allocation (`dd_begin_data_size`) and bytes
left in place as gen0 survival (`out` in `compute_new_dynamic_data`); the pending budget is the stock
rule's per-heap result taken before server GC combines the heaps and DATAS bounds them by gen2 size
(`arena_flow_gen0_rule_budget`), at least twice the bytes in place, capped by the gen0 minimum at
high memory load and by a quarter of the room under the hard limit; the region trigger is the
larger of the configured count and the budget over a quantum. Acceptance met: workstation
`/heavy-work` +16% and +23% over switches off with no setting, p99 15.5 against 37.6 and 48.9
against 71.5 ms; **peak RSS 521 against 346 and 710 against 394 MB**. Server GC: under DATAS the rule
still gives about 10 MB per GC, so server flows run more GCs than before (1,656 gen0 in 20 s); not
tuned further.

**C3 (cards).** The scope object and the context its `AsyncLocal` creates are now allocated in the
arena (attach before setting the value), and the scope has no finalizer (the GC closes a flow parked
for `GCArenaFlowParkGCs` collections: counter 102, 0 in these runs). Census (`GCArenaCardCensus`, 64
in flight): **every walked region still has a card** (8,810 of 8,810 W `/heavy-work-flow`; 11,757 of
11,757 W `/work-flow`; 35,180 of 35,180 S `/heavy-work-flow`; 8,667 of 8,667 S `/work-flow`), and
no slot that needed a card lacked one. The stores moved rather than went away: one per region each
from the arena context's AsyncLocal value map to the request's `System.Diagnostics.Activity` (set
by ASP.NET before the flow, gen0) and from the arena context to the shared change-notification
array (gen0 by design, see below); under server GC also the middleware's box to its
`TaskCompletionSource` and runtime-async continuations. Removing them would need every value the
flow's context inherits to be old, which the flow does not control.

**The ~30 µs per request on `/work` (counting, `GCArenaFlowTiming`, W, 64 in flight).** Per
request: `arena_flow_begin` 1 call, 0.44 µs; `arena_flow_close` 1 call, 10.9 µs (it includes the GC
that its pacing check starts and the wait for it: about 320 gen0 GCs over 295,000 requests); 3
switches, 0.55 µs; `arena_flow_new_region` 1 call, 2.5 µs; `arena_flow_release_region` 1 call,
1.0 µs (inside the GC); the retire 0.3 µs. With the middleware (about 6 µs) that accounts for most
of the 27 µs gap now (129.4 against 102.6); the region per flow (2.5 + 1.0 µs) is what shared
regions would remove.

### The flow as an `AsyncLocal` (design change in `af951004e0a`)

**Why.** C4: any test of the switch left in the context-install paths shows at tier 0 and in R2R
code; with the flow carried by an `AsyncLocal` the install paths are the base code byte for byte
(`ExecutionContext.cs`, `ThreadPoolWorkQueue.cs` reverted to `364d1c21604`; only the four
runtime-async restores in `AsyncHelpers.CoreCLR.cs`, which raise no AsyncLocal notification in base,
test `ArenaFlowScope.Enabled`).

**Cost (instructions per await resume, `ArenaFlowBench`, one pinned core).**

| mode | IL base / this | R2R base / this |
|---|---|---|
| tier 1 with PGO | 346 / 346 | 346 / 346 |
| `TieredPGO=0` | 391 / 391 | 391 / 391 |
| `TieredCompilation=0` | 397 / 397 | 455 / 455 |
| no tier-up | 1,817 / 1,817 | 1,015 / 1,015 |

Flows on: no flow open 384 instructions, 44.6 ns (token design: 456, 54.5 ns); inside a flow
(attach and detach on every resume) 986 instructions, 137 ns (token design: 834, 89 ns): about 48 ns
more per resume inside a flow.

**What happens on a context switch.** A context whose chain set the flow `AsyncLocal` has change
notifications; `ExecutionContext` already calls `OnValuesChanged` whenever either the outgoing or
the incoming context has them (`RunInternal`/`RestoreChangedContextToThread`, the thread-pool
dispatch and reset, `Restore`). `OnValuesChanged` looks the flow `AsyncLocal` up in both contexts'
value maps and, if the scope object differs, calls `ArenaFlowScope.OnFlowChanged`, which compares
the scope's token with the thread's attached token and calls the `GC__ArenaFlowSwitch` FCall only
if they differ. Contexts whose chain never began a flow never take this path. `Begin` registers the
notification with a sentinel value (token 0) before attaching, because the notification array is
shared by reference by every later context of the chain: created inside the arena it made the outer
context Dispose restores refer into the flow's region (found by `--violate old-nobarrier` no longer
reaching its state; case `outer-context-released` fails without the fix and passes with it).

**Behaviour.** Fan-out (`fanout-2/8/64`), `SuppressFlow` (`suppress-unsafe-queue`: the suppressed
work runs without the context, so without the flow, as before), `ExecutionContext.Run` on a captured
context (`run-other-context`), AsyncLocal semantics (`asynclocal`, `asynclocal-notifications`) and
stale contexts (`stale-token`: 0 of 20,000) all pass. A stale context's value is the disposed scope,
whose token is 0, so it never attaches; the token scheme (18 + 14 bits, oldest-first reuse) is kept
as the GC-side check for a token read just before a concurrent `Dispose` zeroes it.

**Suite on `842bba79594`.** `ArenaFlow` (35 cases) on Release and Checked, workstation and server
GC: plain, oracle 1 and 2, poison 2, card scan, census, forced overflow: all pass except one
Checked server GC oracle-2 run, which asserted in `Object::ValidateInner` (`object.cpp:504`,
`!IsLargeObject(this)` for an object believed to be in the small-object heap) during `mark-list-wide`;
not reproduced in 3 runs of that case and 11 further full runs (9 under lldb). Open. Forced
violations: oracle mode 2 counts and folds (exit 100), poison aborts with `ARENA USE AFTER RESET`,
`old-nobarrier` FOLDED, on both GC modes.

## Shared regions: the rules the code follows (review corrections 1 to 4)

These replace the proposal above where they differ.

- **R0. What the safety rests on.** A shared region is sealed at every GC start, after every
  context and travelling block was retired (`fix_allocation_contexts`, `arena_flow_fix_blocks`), and
  a flow never hands out a block from a sealed region (blocks come only from the heap's current
  shared region). So no thread allocates in a region once it is sealed, and condemning a sealed
  region is the same act as condemning a retired private region: what is reachable is marked
  (roots, cards of older referrers, the walk of every arena in place), nothing marked means nothing
  reachable. Membership decides only *when* a sealed region is condemned (after the flows that
  used it closed, so that it is released whole rather than folded), not whether condemning it is
  safe.
- **R1 (correction 1). A shared region in place is seen by everything that sees an open flow's
  region:** `in_place_p` and so `arena_cards_p` and `arena_left_in_place_p` (handle rejuvenation,
  `GcDemote`), `arena_extend_gc_range`, `arena_walk_objects` and the card scan (each heap walks its
  own list), `arena_rehome` (the list of a removed heap moves to the surviving heap), the oracle's
  walk of arenas in place (`arena_flow_verify_release`), the pacing's bytes in place, and the
  synchronous fast path's exclusion (R5).
- **R2 (correction 2). Membership is one entry per (flow, region)**, added at hand-out under the
  heap's `more_space_lock_soh` and then the flow lock, in the flow's own list (at most 4; a flow
  whose list is full, or which reached `GCArenaFlowSharedLimit` bytes in shared blocks, takes
  private regions from then on). **There is no shared counter**: at GC start, with the EE suspended,
  the GC marks every region listed by an open flow as in use, so no two threads ever update a count
  and there is no lost update. A closed flow's entries stop counting when it closes; the size-cap
  retire concerns private regions only and leaves the list alone.
- **R3. Sealing and the bound** (as stated earlier): every GC start seals the current shared region
  of every heap; a sealed region not in use joins the deciding list of that GC; one still in use
  after `GCArenaFlowParkGCs` GCs is folded, **attached flows included** (nobody allocates in it, R0),
  and dropped from every flow's list. Every shared region is decided or folded within
  `GCArenaFlowParkGCs` + 1 GCs of its creation. A full GC folds every shared region.
- **R4 (correction 3). A fold updates every flow that lists the region** (the GC scans all flows'
  lists with the EE suspended); since a flow's tail and travelling block are never in a sealed
  region's future (R0: hand-out only from the current region, travelling blocks retired at GC
  start), no slow path can hand out from a folded region. Trimming a block in a shared region never
  gives space back to the region (another flow may be handing out from it under the heap lock): the
  unused tail becomes a free object.
- **R5. The synchronous fast path** requires an empty shared list (checked again under the flow
  lock).
- **R6 (the check the review asked for).** When a sealed shared region is condemned, the GC checks
  that no allocation context and no travelling block points into it and that no open flow lists it;
  Checked asserts, Release folds the region instead of condemning it and counts it (counter 103), so
  a wrong membership costs speed, not memory safety.

### Shared regions: where each rule is in the code (`a4f5052dff2`, `src/coreclr/gc/allocation.cpp` unless noted)

- **R0.** Hand-out only from the heap's current shared region:
  `arena_flow_shared_allocate` (10698), reached from `arena_flow_try_allocate` before the private
  path (11016). A full current region is sealed there (`s->sealed = true`,
  `arena_shared_current = nullptr`). Every GC start seals each heap's current region
  (`arena_shared_on_gc_start`, 10877, at 10889), after contexts and travelling blocks were retired
  (`arena_on_gc_start` runs `fix_allocation_contexts` and `arena_flow_fix_blocks` first). Nothing
  hands out from a sealed region: the private path uses the flow's own `tail`, never a shared
  region.
- **R1.** Shared regions in place are enumerated by:
  - `in_place_p`, so `arena_cards_p` and `arena_left_in_place_p` (11354);
  - `arena_extend_gc_range` (9717);
  - `arena_walk_objects` (8458) and `arena_card_scan` (9629), each heap walking its own regions;
  - `arena_rehome` (6546);
  - `arena_flow_verify_release` (11720);
  - `arena_in_place_bytes`;
  - `arena_accumulate_committed_bytes` (9434), the Checked commit check, which was missing from
    the first draft of R1 and was caught by its assert;
  - `arena_any_busy_p` (`gcpriv.h:3096`), so the GC hooks run while only shared regions remain;
  - the gen0 pacing extras (11354).
- **R2.** One list entry per (flow, region), added in `arena_flow_shared_allocate` under this
  heap's `more_space_lock_soh` (held by the caller) and the flow lock. Use is computed only at GC
  start (`arena_shared_on_gc_start`: `in_use` from open flows' lists). There is no shared counter.
  A flow over `GCArenaFlowSharedLimit` or with a full list sets `private_mode`. `nshared` is reset
  at begin (9983), recycle (10014), and for closed flows at GC start (10902).
- **R3.** `arena_shared_on_gc_start`:
  - not in use → retired onto `arena_pending_list` with `heap_segment_flags_arena_pending`, before
    that list becomes this GC's deciding list (called at 11227);
  - in use for `GCArenaFlowParkGCs` GCs → `arena_fold_one`, attached flows or not;
  - full GC → fold.
- **R4.** A fold or retire calls `arena_shared_unlist` (10812), which removes the region from every
  flow's list with the EE suspended. `arena_trim_quantum` never gives space back in a shared region
  (7770).
- **R5.** The fast path's re-check requires `flow->nshared == 0` (10445), and
  `arena_flow_close_ranges` returns no ranges for such a flow (10314).
- **R6.** `arena_shared_unused_p` (10846) checks every allocation context
  (`GcEnumAllocContexts`), every travelling block and every open flow's list. A region that fails
  is folded, not condemned: Checked asserts (10935), Release counts it in counter 103.
- **Pacing.** A closed flow's shared bytes count towards the pending budget (10520).

**Tests** (`ArenaFlow`, Release and Checked, workstation and server GC):
- `shared-escape-old` (correction 1): a flow with only shared blocks stores into an old array;
  gen0 and gen1 GCs run with the flow open and after it closed; the holder is checked after churn.
- `shared-many-flows` (R2/R6): 6 rounds of 64 flows hopping threads, with GCs; counter 103 must
  stay 0.
- `shared-parked-fold` (correction 3): one flow parked past the limit while 128 flows on the
  thread pool allocate from shared regions across the fold.
- `shared-attached-bounded` (correction 4): a flow that never detaches, 24 GCs; at most 3 shared
  regions in place.
- `leaked-flow-closed`: a scope never disposed is closed by the park limit; a late Dispose is
  harmless.

All pass, and counter 103 stayed 0. With R1 removed from `in_place_p` and `arena_extend_gc_range`
(a build made only for this check), `shared-escape-old` is caught in every mode:
- the oracle reports `ARENA SAFE RESET MISS` under both GC modes;
- poison reports `ARENA USE AFTER RESET` under workstation GC;
- plain runs die without a result.

### Shared regions: code review corrections (`0005efcfb94`) and what stays known

- **R0, restated** (the first wording was false: a full region is sealed between GCs while threads
  still hold blocks in it): **no block survives a GC start, and nothing is handed out from a sealed
  region after that GC start.** That is what condemning or folding a sealed region relies on.
- **R6 is fatal in every build** (`ARENA SHARED REGION IN USE`, then `FATAL_GC_ERROR`): a hit is a
  block that survived a GC start, and folding a region with a live block would let a thread
  bump-allocate into space the plan phase reclaims. A retire of such a block could not be shown
  complete, so there is no fallback. The check covers every allocation context, every travelling
  block and every arena state's saved context (`saved_alloc_ptr`, a flow thread's block during a
  diverted finalizable allocation). Its open-flow half was a tautology and was removed. It runs
  before both a retire and a fold.
- **R5 is redundant for safety, kept as defence in depth.** The arena barrier records every store
  of an arena reference into another region as an escape (`jithelpers_fastwritebarriers.S`), and an
  escape already rules out the fast path.
- The exact-fit form of the boundary assert (from the candidate's `49613370455`) is used at the
  three flow hand-out sites. A list entry is added only after the region has grown.
- **Known, not safety:**
  - shared retires do not count in `arena_pending_regions`, so the region trigger does not see them;
  - the parked cap ignores shared bytes;
  - `arena_shared::sealed` is read only by the assert.
- **Tests added for the review:**
  - `shared-walk-gen0-child` (R1, mark and relocate walks, with and without `GCArenaCardScan`);
  - `--violate shared-referrer` (the oracle reports a referrer as `gen 2, arena, shared`);
  - `--violate shared-keep-block` with Checked hook `GCArenaSharedHook=1` (R0 broken → R6 aborts);
  - `--violate shared-unlist` with `GCArenaSharedHook=2` (R4 broken → `ARENA SHARED LIST DANGLING`,
    a Checked validation at every GC start);
  - `shared-attached-bounded`, pinned to the park-limit fold counter and at most 6 regions in place;
  - the heap-count program with `GCDTargetTCP=28`: the heap count went down as well as up (4 to 32
    changes), 139 to 599 rehomes, all pass under the oracle and under poison, R6 never hit (R1(d)).
- **Cost of the async kind of 'library caches make a scope fold':** a static created lazily on first
  use inside a flow lands in that flow's region and keeps it (the region folds instead of being
  released). Example: Checked CoreLib's `Debug.Assert` in `ExecutionContext.SetLocalValue` creates
  `EqualityComparer<IAsyncLocal>.Default` inside the first flow of a process. Release CoreLib does
  not, but any library cache can. No cheap counter: it shows only as a fold.

### (d): size hints, so that flows are not hybrid in the steady state

Shared regions were a regression on heavy flows (`/heavy-work` peak RSS 2.5 to 3.7 GB, 10 to 17% of
private regions folded against 1% before). A heavy flow starts shared and outgrows the 64 KB limit
(**hybrid**). Its shared region is still in place, held by other open flows, after it closes, so its
dead shared objects are walked as roots and mark its private region, which folds. Condemning shared
regions at every GC would not cure it: the open flows' first blocks would be promoted to gen1 and
mark the private regions through cards after they close.

- `ArenaFlowScope.BeginSized(long)` passes a size hint (`ArenaFlowBegin(acontext, sizeHint)`). At or
  above `GCArenaFlowSharedLimit` the flow is private from the start (counter 152) and never takes a
  shared block.
- `ArenaFlowClose` returns the bytes the flow allocated (`ArenaFlowScope.BytesAllocated`).
- The server's middleware keeps, per path, the largest recent size: a new maximum at once, a smaller
  value decays it by an eighth per flow. It passes that as the hint; the first flows of a path have
  none. `FLOW_HINT=0` withholds the hints, for the misprediction rows.
- A flow that outgrows the limit without a hint still becomes hybrid. That is safe and costs a
  fold. Counter 150 counts hybrid flows and 151 their private regions that were folded.
- Case `sized-flow-private`: a hinted flow takes no shared block and is not hybrid; the same work
  without a hint is hybrid.
- **The runtime learning the hint per call site itself** would need: a call-site key at `Begin`
  (the caller's return address or a `CallerFilePath`/`CallerLineNumber` interned id, as the
  synchronous close check keys its learned sites), a small table of the largest recent bytes per
  key (written at close from the flow's `total_bytes`), and the same decay. It is about the size of
  the close check's site table, and needs no API change.

### The intermittent `ValidateInner` assert

- **Seen:** on `842bba79594` (here, `VerifyClose=2`) and on `629cfb5ec7e` (the verifier,
  `VerifyClose=1`), Checked, server GC, in `mark-list-wide`.
- **Not reproduced on `a4f5052dff2` and later:** 17 valid whole-suite runs, Checked, server GC,
  `VerifyClose=1`, with the new diagnostic on. 3 further runs were invalid (the test assembly was
  recompiled while they ran).
- **The diagnostic** (`GCHeap::ArenaDiagObject`, called from `Object::ValidateInner` before it
  tears down) prints: the object's address; its region's bounds, generation, plan generation and
  arena flags (arena, shared, retired, releasing); the method table and whether it is the free
  type; the size; whether the address is beyond the region's allocated end; whether the region is
  quarantined; and the GC index.
- **Still open.** The review's remaining candidate, a stale non-interior root to a large free
  object, is neither confirmed nor ruled out.

**(d) results** (one timed pass of `verify-flow.sh`, 3 repetitions, on `77459a72551`; shared regions
on, the middleware's hints on; the hints-withheld rows with `FLOW_HINT=0`, 3 repetitions):

| cell | switches off | flows, hints | flows, hints withheld |
|---|---|---|---|
| W `/heavy-work` 64 | 6,611 req/s, p99 35.6 ms, RSS 348 MB | **7,604**, 13.7 ms, **586 MB** | 7,053, 23.0 ms, 2,238 MB |
| W `/heavy-work` 256 | 13,735, 58.7, 398 | **19,441**, 28.4, **661** | 11,837, 43.8, 2,525 |
| W `/work` 64 | 14,936, 7.8, 170 | **14,926**, 7.9, 251 | 15,761, 6.8, 254 |
| W `/work` 256 | (not in the script) | | 47,266, 11.2, 308 |
| S `/heavy-work` 64 | 7,321, 15.7, 208 | 5,607, 17.7, 343 | 6,138, 27.8, 946 |

With the 128 MB budget: 7,697 at 64 and 18,369 at 256.

| run | hybrid flows (150) | their private regions folded (151) | private regions folded per request |
|---|---|---|---|
| W `/heavy-work`, hints | 0 of 152,423 (64), 0 of 390,770 (256) | 0 | 0.0033, 0.0023 |
| W `/heavy-work`, hints withheld | all 141,337 (64) and 238,933 (256) | 12,386 and 43,629 | 0.088, 0.183 |
| S `/heavy-work`, hints | 0 of 112,279 | 0 | 0.088 |
| S `/heavy-work`, hints withheld | all 123,159 | 83,562 | 0.679 |
| W `/work`, either | 0 | 0 | 0 (0.002 regions taken per request) |

**Cost of a misprediction, for the cost section.** With the hint withheld, a heavy flow costs 2.2
to 2.5 GB resident on this workload (against 586 and 661 MB with the hint) and 0 to 14 percent of
throughput against the switches-off runtime (7,053 against 6,611 req/s at 64, 11,837 against 13,735
at 256; against the hinted flows, 7 and 39 percent). So for a workload that mixes small and heavy
flows the hint is not optional: the caller passes it, or the runtime learns it per call site.
Sharing leaves server GC `/heavy-work` unchanged (5,607 req/s hinted, 5,554 in stage C without
shared regions); the server GC gap is a separate problem.

In the hinted runs every heavy flow was begun private (counter 152 = flows begun) and took no
shared block; `/work` flows took only shared blocks. Counter 103 = 0 in every run. The cost of a
misprediction: hints withheld on `/heavy-work` gives 7,053 and 11,837 req/s with 2.2 to 2.5 GB of
RSS, against 7,604 and 19,441 with 586 and 661 MB. **Server GC folds 8.8% of private regions per
request without any sharing**; that is the server GC behaviour of stage C, and sharing does not
change it.

## Server GC: the pending budget under DATAS (`7bb64b059a3`)

**Cause of the server GC gap** (counters, untimed): DATAS sized the flow pending budget. The stock
rule's gen0 budget was blended with the previous desired allocation (`linear_allocation_model`), which
DATAS bounds by the gen2 size that flows keep small, so the budget fell to about 11 MB per GC: 1,188
gen0 GCs in 25 s and 27 percent pause on `/heavy-work` at 64. Locks (5 refills per request, global flow
lock contended 1 to 3 percent) and the single-threaded decision sections (0.4 to 1.2 percent of the run)
were not the gap.

**Change** (flows only, `arena_flow_enabled_p`): each heap's flow rule budget is the stock rule
f(survival) x survivors from that heap's own begin size and survivors (both count flow bytes), within
the gen0 minimum and maximum, not blended and not bounded by DATAS. `arena_flow_pending_budget` sums it
over heaps. DATAS's own gen0 sizing (`dd_desired_allocation`) is untouched; a flows-off process runs one
added bool test, and the budget is read only on a flow's close.

**Cost (memory bound).** The retired bytes waiting for a collection are at most
B = max(sum over heaps of min(max(f x survivors_h, gen0min_h), gen0max_h), 2 x bytes in place, the
heaps' gen0 minimums); then, as final caps, the heaps' gen0 minimums at high memory load and at most a
quarter of the room under a hard limit; never less than one allocation quantum (review D2). With
DATAS at 8 heaps gen0max is 25 MB per heap: B <= 200 MB plus twice the bytes in place (measured maximum
200 MB). On `/heavy-work` that is about 300 MB more committed than the switches-off runtime (498 against
189 MB) for 0.8 GCs per 1,000 requests instead of 5.4 and a 6 percent pause share instead of 39 percent.
A small process stays small: at one request in flight the budget stays at 4.4 to 25 MB (its floor is
the heaps' gen0 minimums, 4.4 MB in total at 8 heaps), peak RSS 179 MB against 160 MB off.

| run (server GC, `/heavy-work` 64, hints) | GCs per 1k req | pause | budget min/last/max MB | peak RSS / committed MB | folds per req |
|---|---|---|---|---|---|
| before the change | ~8 | 27% | ~11 per GC | 320 / 191 | 0.051 |
| after | 0.8 | 6.0% | 12 / 200 / 200 | 708 / 498 | 0.0042 |
| after, DATAS off | 0.6 | 7.0% | 40 / 338 / 357 | 2,574 / 643 | 0.0032 |
| switches off | 5.4 | 39% | | 209 / 189 | |

Open: DATAS off shows 2.6 GB resident against 643 MB committed, the shape of the decommit-list problem
fixed in C1.

**The scope's reach after Dispose.** Allocating the scope object outside the arena moved the keeper of
folded regions from `ArenaFlowScope` to the flow's `AsyncLocalValueMap` (the context map that
continuations captured in the flow still hold) at the same fold rate (0.0034 to 0.0045 per request,
within noise); it was dropped. The benchmark's middleware drops its reference to the scope after
reading the flow's bytes.

## The `ValidateInner` assert: an allocation context extended past any quantum (fixed)

**What was seen.** Checked, server GC, the oracle on, whole suite: about 1 run in 10 at
`629cfb5ec7e` asserted in `Object::ValidateInner` (a large object in a small-object region). A full
dump (`DbgMiniDumpType=4`; type 2 dies in createdump's DAC heap walk while the heap is mid-GC) showed:
- the root was the live local `warm = new Leaf[24000]` (192,024 bytes) of `mark-list-wide`, in an OSR
  body;
- the array had been bump-allocated by the JIT fast path into a gen0 region, with 1.2 MB of the main
  thread's objects contiguous around it. The thread's allocation context had exposed more than 192 KB.

**The transition** (a ring of the last 16 writes of each thread's context, Checked diagnostics):
1. A thread attached to a flow parks its gen0 quantum, which still has room.
2. Its first allocation in the flow takes the slow path. `arena_flow_try_allocate` finds no free
   region: under the oracle, 20,000 back-to-back flows in `stale-token` retire 4 MB regions faster
   than collections return them. Its failure path restores the parked quantum, detaches the thread
   and returns false with `more_space_lock_soh` held.
3. `try_allocate_more_space` then took the stock gen0 path. Stock code never enters that path with room
   left in the context, so it does not check. `soh_try_fit` handed out a new quantum at the region's
   end, contiguous with the restored quantum's limit, and `adjust_limit_clr` extended the context:
   same pointer, limit plus 8 KB, once per fallback.

**What it could do on Release.** No overlap and no write past the region: each extension is memory
`soh_try_fit` gave this context from the region's end under the heap lock. The worst case is objects
of 85 KB or more allocated in a small-object region (`GC.GetGeneration` reports 0, compaction copies
them, Checked asserts), and the unused middle charged as allocated until the next GC retires the
context.

**Without flows: not present.** The synchronous scopes' spill path (`arena_try_allocate`, also at the
candidate without flow code) restores the quantum, then releases the lock and returns "can allocate",
so `allocate()` retries the bump in it first.

**Fix.** The flow failure path does the same: release the lock and return `a_state_can_allocate`.
`allocate()` retries the bump in the restored quantum; an empty or too-small one comes back to the
slow path with no flow attached and takes the stock gen0 path.

**Permanent guards (Checked).**
- At the end of the arena hooks in `try_allocate_more_space`: for an arena thread, the gen0 path is
  entered only when the context cannot serve the request (`alloc_ptr + size > alloc_limit`, or an
  empty context).
- At every combined-limit recompute in the EE (`AssertAllocContextBounded`, from
  `ee_alloc_context::UpdateCombinedLimit`): no context exposes more than the LOH threshold. Gen0 quanta
  are a few KB, and arena blocks are capped below the threshold by `arena_context_cap`.

**Case `fallback-context-bounded`.** 64 flows are begun, each in its own `ExecutionContext`. Inside
`GC.TryStartNoGCRegion` (where a flow takes no block and falls back), the thread runs once on each
context, then allocates a 100,000-byte array, which must be in the LOH. Without the fix (head build
`7bb64b059a3`) the array is in generation 0 on Release and Checked, under both GC modes. With the
fix it is in generation 2 on all four. The case runs first in the suite: later, other threads'
allocations in the same region break the contiguity the defect needs (at its earlier place it passed
on the build without the fix in 6 of 6 whole-suite runs). First, it fails in whole-suite runs on the
build without the fix (Release and Checked, both GC modes) and passes with it.

**Audit: the exits of the arena allocation paths, and the context's state at each.**

| exit | context | why no restored quantum is extended |
|---|---|---|
| `arena_try_allocate` (scopes): never returns false; the spill path restores the parked quantum | the parked quantum | releases the lock and returns true: `allocate()` retries the bump |
| `arena_flow_try_allocate` success (a shared block, or a private block) | a fresh block, handed out by `adjust_limit_clr` | the lock is released by the hand-out; no gen0 path |
| `arena_flow_try_allocate` failure: flow not open, `pause_no_gc`, commit failure, or no free region | the parked quantum (the entry trimmed the exhausted block first) | the fix: returns `a_state_can_allocate` |
| `arena_flow_shared_allocate` false: over the shared limit, list full, commit failure, no shared region | empty, both locks held, `private_mode` set | not an exit: it continues to the private path above |
| a finalizable allocation (divert) | the parked quantum, swapped in by `GCHeap::Alloc` | `allocate()`'s bump runs before any slow path, and the slow path is entered only when the parked quantum cannot serve; its contiguous extension then leaves less than one quantum of room (stock arithmetic, review D1 below) |
| attach | the travelling block or empty | not an allocation path |

**Why the shared-region builds did not hit it in 17 runs.** The path is unchanged (same failure code
at HEAD); only the trigger became rare. With sharing, the small flows of `stale-token` take 8 KB blocks
from one shared region per heap instead of a fresh 4 MB region each, so the free regions do not run
out. The new case shows the defect was present at the head before the fix.

## Flows as a lifetime hint: the shared limit, learning, and what a wrong hint costs (design note, no code)

**Premise (the owner's).** The scope tells the GC one thing: the objects allocated inside are
expected to die with it. The GC stays the authority. It decides at a collection whether a region is
released (nothing reachable) or folded (kept, as gen0), and it may decline the hint at any time. A
size is not something the caller knows, so the proposed API takes none.

**API.** `ArenaFlowScope.Begin()` and `Dispose()` only. `BeginSized(long)` is not proposed. It stays an
internal test hook (`sized-flow-private`) for the runtime's private-from-start path. If learning per
origin is wanted (below), the smallest addition is `Begin(object? origin)`: a key that says where a
flow comes from (an endpoint identity), never how big it is.

### The rule the limit rests on (step 1)

References between objects of one region cost nothing, and neither do references between regions
decided at the same collection. A region folds only when a referrer region is still in place while
the region is decided. A flow that lives wholly in shared regions is decided with its neighbours once
they have all closed. A flow that outgrows the shared limit becomes hybrid: its private regions are
decided at the next collection while its shared region stays in place (other flows still list it),
and that region's dead objects then keep the private regions, which fold.

Step 1, W `/heavy-work` at 64 in flight, flows of about 150 KB, no hints:

| shared limit | hybrid | regions per request | folds per request | peak RSS |
|---|---|---|---|---|
| 64 KB (now) | all | about 1 private plus 0.014 shared | 0.046 | 4,444 MB |
| 256 KB | 0 | 0.038 shared | 0.0008 | 389 MB |
| 512 KB | 0 | 0.038 shared | 0.0009 | 387 MB |

These numbers come from a build that had not passed the safety steps for the allocation-context defect
since fixed (`b7f1014c443`). They show the direction only, and are re-measured in the timed pass.

### The limit: one generous fixed value, learning only above it

The limit is a cap, not a reservation: a flow takes 8 KB blocks on demand, so a light flow under a
1 MB limit uses only what it allocates. What a large limit costs:
- **Walk.** A shared region in place is walked as roots: 3.5 MB per region against 142 KB for private
  flows. Per collection that is 11.6 to 12.1 MB (4.0 to 4.1 ms) against 5.7 to 5.9 MB (2.0 to 2.1 ms).
  Pause share was 3.7 against 6.4 percent on W (141 collections against 223), and 3.8 against 3.1
  percent under server GC.
- **Holding.** A shared region stays in place while any of its flows (about 26 heavy ones) is open. A
  slow flow keeps up to 4 regions (its memberships) in place until the park limit folds them. Not
  measured yet.
- **The hybrid penalty moves to flows above the limit.** It vanishes only for flows that start
  private, which needs either a size from the caller (not proposed) or learning.
- **Upper end.** A region is 4 MB and a flow lists at most 4 regions. A limit at or above a region makes
  most large flows span regions and use up their memberships.

**Runs that would settle it:**
1. A slow flow among fast ones (1 request in 100 open for 2 s): regions in place, park-limit folds, RSS.
2. Flows of 1 MB and 4 MB at limits of 256 KB, 1 MB and 4 MB.
3. 256 in flight.
4. Server GC at 8 and more heaps (one current shared region per heap).

**What learning would decide, and whether it is worth it.**
- **Above the limit:** an origin whose flows outgrow the limit should start private. That is one bit
  per origin: set at a hybrid close; cleared after, say, 16 consecutive closes under half the limit,
  and set again by one overflow.
- **Duration:** if run 1 shows slow flows pinning regions, the same bit, set by time open.
- **Small limits for small origins** buy nothing measured (a limit is not a reservation). Size classes
  are not worth their complexity.

Recommendation: a fixed limit (1 MB, pending runs 1 and 2) and no learning. Add the per-origin bit only
if the hybrid cost of flows above the limit shows on a real workload. It needs `Begin(object? origin)`,
because the call site is one middleware line for every ASP.NET request.

### What a wrong hint costs, against the same code with no flow

| wrong hint | cost today | parity would take | floor, if parity is not reachable |
|---|---|---|---|
| **Objects mostly outlive the flow** | every close folds. The region becomes gen0 as is (no copy); the costs are the region switch and the arena walk while it is open | ~0 if the fold is a relabel; the walk can be skipped when nothing is in place | one 4 MB region per flow until the next GC: address space and the touched pages, against the same bytes in stock gen0 |
| **Outgrows the shared limit (hybrid)** | 64 KB limit: 2.2 to 2.5 GB resident and 0 to 14% throughput (`/heavy-work`); counters 150/151 | a limit above the flow's size (no hybrid at 256 KB for 150 KB flows), or the learned bit | flows above any fixed limit pay one fold of their private regions per collection that decides them |
| **Parked past the limit (never closed, or very slow)** | folded after `GCArenaFlowParkGCs` collections (counters 75, 102): its regions become gen0 | it is then plain gen0 (parity), apart from the regions held until the park limit | the regions it held, for that many collections |
| **Begun where flows are inert** | `Begin` returns null and the code runs as without flows: parity | | |

### Conditions under which the GC declines the hint (specified behaviour)

| condition | what happens | counter |
|---|---|---|
| flows disabled, or the write barrier does not record escapes on every store path | `Begin` returns null (inert) | none yet: a "begins declined" counter is needed |
| a no-GC region (`pause_no_gc`) | `Begin` returns null; an open flow's allocations fall back to gen0 | none yet (same counter); a fallback shows as flow detaches without attaches |
| background GC enabled (`gc_can_use_concurrent`) | `Begin` returns null (inert) | none yet (same counter) |
| no free region, or a commit failure | the flow's allocation falls back to gen0 (the thread leaves the flow) | none yet: a "fallbacks" counter is needed |
| something in the flow is still reachable at the deciding collection | its regions fold | 74, 91 |
| parked past `GCArenaFlowParkGCs`, or the parked-bytes cap | the flow is folded or closed | 75, 76, 102 |
| a full (gen2) collection | open flows' regions and shared regions fold | 77 |
| the size cap (`GCArenaFlowMaxSize`) | the arena is retired; the flow continues in a further arena | 78 |
| a shared region failing the R6 check | folded, not condemned | 103 (fatal in every build since review) |
| conservative stack scanning | not declined explicitly: more roots only mark more, so more folds | none |

### Safety: none of R0 to R6 depends on the limit's value

- R0: hand-out only from the current region; no block survives a GC start.
- R1: the enumeration of regions in place.
- R2: one entry per (flow, region), at most 4. The limit only decides when a flow goes private.
- R3: the seal and the park bound are counted in collections, not bytes.
- R4: a fold updates every list; a trim never gives space back.
- R5: the fast path needs an empty list.
- R6: contexts, travelling blocks and parked quanta.

A per-origin limit would be a field of the flow, read where the global is read now
(`arena_flow_shared_allocate`, under the heap's lock and the flow's lock): no new rule. The shared
block stays at most `arena_context_cap`: the invariant every context keeps, now a Checked assert at
every combined-limit recompute.

### Order of proof

A cheap experiment first (step 1 for the limit); then the safety argument above, a review by someone
who did not write it, and a test that fails when the rule is broken (`--violate shared-*`, R6); only
then numbers quoted as results.

### Server GC

A heavy flow in shared regions takes 19 blocks per request against about 5 refills private (32 KB
quantum): about 4 times the `more_space_lock_soh` acquisitions. This was not visible at 8 heaps (7,642
against 7,553 req/s, CPU 313 against 318 us per request, untimed). If lock waits show at more heaps,
the shared block can grow to the context cap (about 85 KB) with no rule change, which is about 2 refills
per heavy flow.

## Measurement integrity: test runtimes written into the shared SDK (9-10 December)

**What happened.** This worktree's `.dotnet` is a symbolic link to the main checkout's SDK.
`verify-flow.sh` made its two dotnet roots with `cp -a "$MAIN/.dotnet" ...`. With `MAIN` pointing at
this worktree, that copied the link, not the directory, so both roots (and a probe root later copied
from one of them) were the shared SDK, and every runtime overlay replaced the runtime of the SDK
that every task on the machine builds with. Running dotnet and MSBuild processes crashed at each
overwrite (the "build tool segmentation faults" reported on 9 and 10 December).

**The writes into the SDK:**

| when | by | runtime written |
|---|---|---|
| 9 Dec 21:51 | smoke test of `verify-flow.sh` after `f8d5b04dd2d` | the build of that evening |
| 10 Dec 00:36 | `verify-c` (stage C timed) | `Core_Root_ReleaseD` |
| 10 Dec 06:07 | `verify-s` (shared regions timed) | `Core_Root_ReleaseS` |
| 10 Dec 07:40 | `verify-h` ((d) timed) | `Core_Root_ReleaseH` |
| 10 Dec 08:19, ~09:05, 11:54 | the server GC probe root `aspnet-sv` | the builds of `073118f6665`, `7bb64b059a3`, and the tree on `9dbc9cf10ff` |

The SDK was restored at 11:59 on 10 December from this worktree's untouched stock copy, and its
runtime folder is now read-only. Every copy of the SDK any task made between 9 Dec 21:51 and 10 Dec
11:59 carried a build of this branch.

**Which reported numbers stand:**
- **Stage A and stage B** (`f6-stageA`, `f6-stageB` and the other runs with the default roots, all
  before 21:51 on the 9th) ran from real directories: `aspnet-heavy/dotnet-stock` is genuine stock
  (12.0.26.55802, `76e3c03e`, untouched since 6 December), and `aspnet-heavy/dotnet-arena` is this
  branch. The stock rows FW1, FW2, FW7 and "switches off against stock: -1.6 to +3.7 percent" stand
  as measured.
- **Stage C, shared regions, (d), hints withheld** (`verify-c`, `verify-s`, `verify-h`, `f6-shared-cmp`,
  `f6-hints-withheld`) ran from the SDK with the runtime copied in at the start of each window. The
  only writer into the SDK was this worktree, and no overlay fell inside a window. These cells compare
  the switches off against flows on one runtime (no stock row), so they stand as like-for-like
  comparisons on the named build. Independent re-runs from real roots agree.
- **The untimed probes of 10 December** each ran the build they are labelled with (counts, not timings).

**Guards** (`7ac46a90279`): `verify-flow.sh` creates each root as a new real directory from the
resolved SDK. `root-guard.sh` and `run_matrix.py` refuse a root, path or `shared` folder that is a link
or resolves inside the SDK, and refuse to run while the SDK's runtime is a locally built one
(42.42.42).

## Cost section: the memory column

`GCMemoryInfo.TotalCommittedBytes` ("GC-committed" in the tables above) counts only regions on
generation lists. It leaves out arena regions in place (open flows, shared regions), retired regions
waiting for a collection, the heaps' free lists and the global decommit list, so it understates the
memory of flow arenas. Resident memory (peak RSS) is the memory column from here on; GC-committed is
kept only as a diagnostic.

## Server GC: the free-region pool (decommit surplus given back while flows take regions)

**Cause** (counters 196-199, server GC, `/heavy-work-flow` at 64, DATAS off): a GC found about 9,700
free basic regions against a budget of about 1,800 (25 for the generations plus the flow demand, which
matched the flow regions released, 1,792 against 1,787). It sent about 7,900 of them to the global
decommit list as surplus; ageing sent none. The gradual step (`DECOMMIT_SIZE_PER_MILLISECOND`, 160 KB
per ms, on the GC thread between GCs) decommits only a slice before the next GC, which takes the list
back as surplus and sends it again: about 2.4 to 2.8 GB stayed committed on the list. The pool grew
because, under server GC, regions on the decommit list cannot be handed out until the next GC: flows
that found the free lists empty mid-interval committed fresh regions. Workstation GC does not have
this: after its step it gives what remains back to the free lists.

**Change** (`arena_flow_return_decommit_surplus`, server GC, flows only, `GCArenaFlowReturnSurplus`,
default on): at the end of `decide_on_decommit_strategy`, unless memory is low or the heap is near
its hard limit (when the caller decommits at once), and only while flows took regions in the last
interval, the decommit list keeps what the gradual step can decommit before the next GC and gives the
rest back to the heaps' free lists, round-robin (a free region has no heap).
- **The interval:** the last GC interval (`dd_time_clock - dd_previous_time_clock` of gen0), clamped
  to [100 ms, 10 s]. A very short interval keeps at least one step's worth (16 MB) on the list. A very
  long one keeps at most 10 s of decommit (1.6 GB), the stock cap of one step.
- **The bound on the free pool:** flows take free regions before committing fresh ones, so the pool
  stops growing at about the largest number of regions taken in one interval, plus at most the kept
  slice. The excess the step does not reach is decommitted at later GCs.
- **Idle:** with no flow regions taken in an interval the change does nothing, and the stock gradual
  decommit (DATAS off) or the ageing of free regions (DATAS on: `max(20, heap count)` GCs) gives the
  memory back.

The first version handed each region to `heap_segment_heap (region)`, which is null for a free region:
every server run with it crashed in the GC thread. Fixed before the results below.

**Results** (untimed counts, server GC, `/heavy-work-flow` at 64; same build, the change switched off
for the "without" rows):

| run | req/s | peak RSS | free regions per GC | surplus per GC | decommit list at the last GC |
|---|---|---|---|---|---|
| flows, DATAS off, with | 7,328 | **655 MB** | 2,529 | 526 | 0 |
| flows, DATAS off, without | 6,991 | 2,661 MB | 8,273 | 6,459 | 2,599 MB |
| flows, DATAS on, with | 7,341 | **513 MB** | 1,398 | 161 | 0 |
| flows, DATAS on, without | 7,097 | 621 MB | 1,651 | 371 | 8 MB |
| switches off, DATAS off | 7,465 | 484 MB | 65 | 9 | 0 |
| switches off, DATAS on | 5,999 | 213 MB | 8 | 8 | 0 |

DATAS off now peaks at 655 MB against 2,661 MB without the change, but stays above DATAS on with it
(513 MB). Against the switches-off runtime, flows still cost 171 MB (DATAS off) and 300 MB (DATAS on)
of peak resident memory on this workload: that is the pending budget and a region per heavy flow (the
memory-parity sweep is the next timed step).

**Idle** (20 s of load, then 60 s idle with a gen0 GC every 5 s, resident memory):

| run | end of load | +10 s | +30 s | +60 s |
|---|---|---|---|---|
| flows, DATAS off, with | 604 | 268 | 266 | 266 |
| switches off, DATAS off | 424 | 367 | 300 | 259 |
| flows, DATAS on, with | 497 | 342 | 342 | 340 |
| switches off, DATAS on | 216 | 214 | 213 | 210 |

With a GC every 2 s (30 GCs in the minute), DATAS on: flows with the change 536 / 360 / 359 / **214**
MB, without it 434 / 312 / 312 / 189, switches off 211 / 207 / 204 / 190. The DATAS-on plateau is the
stock ageing of free regions (decommitted after 20 GCs), not the change; once aged, the memory goes
back to the switches-off level.

## GCMemoryInfo and GC.GetTotalMemory count arena memory

- `TotalCommittedBytes` adds the committed bytes of the regions arenas hold:
  - active scopes' regions;
  - flows in place;
  - retired regions waiting or being decided;
  - shared regions and quarantined regions.

  Free lists, the decommit list and idle cached scope regions stay out, as stock leaves free regions
  out (`arena_committed_bytes`).
- `HeapSizeBytes` (as of the last GC) adds the bytes allocated in open arenas (as before). At the end
  of a GC no retired region is waiting: they were all decided, so a retired term there is always 0 and
  was dropped (review).
- `GC.GetTotalMemory(false)` (now) also adds the bytes allocated in retired regions waiting for a GC,
  the analogue of gen0 objects before a GC.
- Case `memory-info-counts-arenas` (a flow holding 6 MB, second in the suite after an aggressive GC):

  | | committed | heap size | GetTotalMemory |
  |---|---|---|---|
  | in place, after a GC | +6 MB | +6 MB | +6 MB |
  | closed, before a GC | +6 MB (the last GC's info) | +6 MB (the last GC's info) | +6 MB (was 0 before the change) |
  | after the GC that releases it | | back to baseline | back to baseline |

- Committed after the release is reported, not checked. Under server GC the region goes to the free
  list (4 MB remains). Under workstation GC gen0 takes it as its allocation region with its pages
  committed (6 MB remains): stock gen0 accounting.
- Without the change the case fails: committed does not count the flow in place, and GetTotalMemory
  does not count a closed flow waiting for a GC.

## Review of `ceb36570767..ca40de37c06` (another model family, reading only): findings and answers

Sound as written: size hint, counters and diagnostics, the parked close. Also found sound:
- the fallback releases the lock exactly once;
- there is no unbounded retry (the fallback clears `arena->flow`);
- the restored context cannot be one a GC retired;
- the two new asserts cannot fire with flows off;
- a hint cannot skip a retire or a seal;
- the budget books nothing twice;
- the surplus return runs single-threaded after the join, so the gradual decommit step cannot run
  beside it;
- the accounting walks are safe under their locks;
- a late `Dispose` or resume after the parked close is harmless.

**D1 (divert enters the gen0 slow path with a partly used quantum): refuted, no fix.**
- `allocate()` bumps first, so the slow path is entered only when the context's room r is smaller
  than the object s (asserted for arena threads at the end of the arena hooks).
- The contiguous case adds `limit_from_size`, max(padded s, q), and the bump takes s, so the room left
  is r + q - s (below q) when s <= q, or about r when s > q. It stays below one quantum however often
  it repeats; parking does not change that.
- The flow-fallback defect differed by entering with r >= s.
- Synchronous scopes divert the same way (also in the candidate), with the same bound: stock
  behaviour.
- Cases `divert-context-bounded-flow` and `-scope`: 64 finalizable objects of 9,000 bytes in a flow
  or scope, all diverted (counter 11). The largest room left after a diverted allocation must be at
  most one stock quantum (`CLR_SIZE`, 8,224 bytes; measured 7,544 and 8,112). A 100,000-byte array
  in gen0 afterwards must be in the LOH.
- The contiguous extension itself (counter 207) did not occur in any run: all 64 objects got
  non-contiguous space. Neither a compacting GC, tiered compilation off nor a large gen0 budget
  changed that, so managed code cannot force it. The bound rests on the arithmetic; the counter is
  printed.

**D2 (the caps on the pending budget were not final): fixed.**
- `return max (budget, floor)` overrode both caps; when the room under the hard limit was under four
  floors, the budget exceeded a quarter of it.
- Now the floor applies to the unconstrained budget, the high-load and hard-limit caps are final, and
  one quantum (`CLR_SIZE`) is the least.
- Case `pending-budget-bounds`: gauges ordered and at least one quantum; under `GCHeapHardLimit` the
  largest budget is at most a quarter of the limit (a regression run with a 2 GB limit).
- The cost-section sentence becomes: "at most a quarter of the room under a hard limit, the heaps'
  gen0 minimums at high memory load, and never less than one allocation quantum".

**D3 (regions returned to a free list kept their age): fixed differently.**
- A region that reached the decommit list by ageing (unused for `max(20, heap count)` GCs) was handed
  back with its age and sent to the list again at the next GC.
- Stock's workstation path does the same: `transfer_regions` keeps ages; only
  `add_region_in_descending_order` resets them.
- Resetting the age would delay the idle shrink by up to 20 more GCs, so the return now leaves aged
  regions on the list (true surplus) and gives back only surplus over the budget.

**Further correction found while testing D3: no return under memory pressure.**
- Under high memory load or near the hard limit, the return ran whenever the caller had decided
  nothing to decommit at once, which could hand back regions the GC meant to give to the system.
- It now does nothing then.
- Large regions reach the decommit list only by ageing or under memory pressure
  (`distribute_surplus_p` keeps large surplus on the free lists otherwise), so none is ever returned.
  Case `surplus-return` requires that (counter 209 = 0).

**D4 (`BytesAllocated` could report another flow's bytes): fixed.** The close reads `total_bytes`
after the token check, under the flow's lock, on both paths.

**Tests that could not detect a violation, now `Require`d:**
- the budget gauges and caps (`pending-budget-bounds`);
- surplus returned under server GC with the switch on, none with it off (regression run `nrs`), none
  under workstation GC, no large region (`surplus-return`).
- The lists' counts and committed sums are checked by the Checked GC itself: `verify_committed_bytes`
  at compacting GCs recounts the free lists and the decommit list into the free bucket.
- The `HeapSizeBytes` retired term was unreachable and is dropped, with its claim.
