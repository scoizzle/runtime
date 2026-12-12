# Arena scopes: scope-bounded allocation the GC can reset

**Status:** experimental prototype, off by default, Linux x64 only. One product switch. This document
describes the stripped version on `t3/arena-min` at `488a315573c`; it is written to support a design
discussion, not to claim that the work is ready for an unconditional default.

**How the numbers were produced:** every number below cites the commit and the record it was measured
at. Numbers measured before the stripping (the candidate `e4e9cd2a3a8`/`4825cac2d25`, the published
`775bd60d882`, or the async-flow branches) are marked **to be re-measured** and are not evidence for
the stripped code. Numbers measured on this branch after the stripping are marked as such.

## What a scope is

A scope is opened and closed on one thread:

```csharp
using (ArenaScope.Open())   // internal; no public API on this branch
{
    // ordinary allocations
}
```

While it is open, the thread's small-object allocations come from private regions taken from the
heap's free-region list. At close the runtime either

- **resets** the scope: its regions are emptied and kept for the thread's next scope, with no
  collection and nothing charged to the gen0 budget; or
- **folds** the scope: its regions are threaded onto gen0 as they stand and their bytes are charged to
  the gen0 budget, which is what would have happened without the scope.

A fold is always safe. A reset is allowed only when two independent checks find no reference into the
scope: the escape barrier over every store path, and the close check of the closing thread's roots.

The feature is not a manual-lifetime construct: a reachable object is never freed. A scope is a
performance hint, in the same class as `GC.TryStartNoGCRegion`.

## The one switch

`DOTNET_GCArenaScopes=1` enables the prototype; it is off by default. The config entry is
`GCArenaScopes` (`gc/gcconfig.h` on this branch), and it is the only product switch. Entry returns
false, and the scope is inert, when:

- the platform is not Linux x64 (the escape table, the barrier flavour and the close-check install are
  compiled only for `TARGET_AMD64 && TARGET_UNIX`);
- stack roots are reported conservatively (`DOTNET_gcConservative=1`): the close check could not see
  them, so the GC never turns scopes on (`vm/gcenv.ee.cpp`);
- `DOTNET_UseGCWriteBarrierCopy=0` removes the copying write barrier, so some store paths would record
  no escape. Since strip commit `6b1540934a2` entry is explicitly refused in that configuration and
  the runtime prints `ARENA SCOPES OFF: <path> does not record arena escapes; no scope opens`. The
  regression test is `ArenaBarrierCopyOff` (`1c75e9dcce3`);
- another scope is already open on the thread (nested enter);
- the wrong-hint bound has paused the thread (below).

Two Checked-only diagnostics are test tools, not product switches: `GCArenaVerifyClose` (the oracle,
which re-derives reachability at close) and `GCArenaPoisonReset` (which quarantines and decommits reset
memory so a stale use faults). Release builds ignore both.

## Design as it now is

### Allocation and regions

The thread's allocation context is routed into region(s) taken from the heap's free list. The first
quantum a region hands out is the ordinary allocation quantum, so a scope that allocates little
commits little (`0ce37f2ed63`). The arena quantum is fixed at 32 KB (strip commit `230404fdc00`).
Large objects and finalizable objects are allocated outside the scope, in gen0/LOH as stock.

### Reset at close and fold

At close, if the escape bytes of all regions are clear and the close check finds no root of the closing
thread in the scope, the regions are reset: emptied and cached for the thread's next scope. Otherwise
the regions are folded into gen0 at close. If a collection runs while the scope is open, every region
that holds an object is folded at the start of that collection instead (see below); such a scope is
"spilled" and allocates from gen0 until it closes.

### The escape barrier

A byte per region records whether a reference to one of its objects was stored outside that region.
Every path that can make a scope object reachable from outside its region sets it:

- the JIT write barrier, a variant of the region barrier that tests the stored value's region before
  the usual early exit (`vm/amd64/jithelpers_fastwritebarriers.S`);
- the runtime's barriered reference stores and bulk copies (`ErectWriteBarrier` →
  `ArenaNoteStore`, `InlinedSetCardsAfterBulkCopyHelper` in `vm/gchelpers.*`), and reference
  `Interlocked.Exchange`/`CompareExchange`;
- every non-null handle store (`HndNoteArenaEscape`, `gc/handletable.inl`);
- sync block entry creation (`ArenaNoteSyncBlockEntry`, called from `vm/syncblk.cpp`).

A set byte means "fold", never "free". The barrier is installed only together with the feature; the
stripped branch does not have on-demand arming, so when the feature is on the barrier stays installed
even with no scope open. Its measured cost is in the table below.

The escape byte is written with a plain store. This is sufficient for the reset decision because that
decision is made by the thread that wrote every escape byte itself, in its own program order (see the
argument in the project's strip notes, section (l)). It would not be sufficient for a reader on
another thread without an EE suspension, such as a concurrent background GC.

### The close check

The close check (`vm/arenaclosecheck.cpp`) looks for references into the scope in the closing thread's
own roots:

1. roots outside the stack frames: explicit `GCFrame`s, exceptions in flight, the tail-call argument
   buffer, non-collectible thread statics, and the process-wide external-memory-handle list;
2. a conservative scan of the thread's stack from the exit QCall's call-site SP to the stack base, for
   words inside the scope's address ranges;
3. on any hit, a precise walk of the thread's frames with the GC's own stack-crawl callback, as a GC
   at that point would report them, including interior and pinned slots and funclets. The scope
   resets only if no reported slot refers into it and every hit lies in a frame the walk visited or
   above the outermost managed frame.

The scan starts at the call site of the exit QCall. That shortcut is justified by the inlined-P/Invoke
frame saving every callee-saved register in the managed prolog; the argument and its `file:line` list
are in the close-check header. The stripped branch runs the check on every close that can reset; the
per-site frame cache and the AVX2 scan were removed (see below).

Where the runtime does not report the thread's stack precisely, the feature is not allowed to reset:
`gcConservative` makes every enter inert, and a close with an interpreter frame on the thread folds
without a scan because interpreted locals live on the interpreter's own stack.

### Every collection folds every open scope

Every GC, of any generation and however it started, folds every open scope that holds objects into
gen0 before it marks (`gc_heap::arena_on_gc_start`, commit `359ef755320`). The scope then spills and
allocates from gen0 until it closes. So:

- no arena region with objects is ever left in place across a collection;
- nothing allocated in a scope that was open across a collection is reset;
- a scope that holds no object is not spilled: with no region it stays active; with only the empty
  cached region it took at entry, that region goes back to the free list and the scope stays active;
- the GC sees only ordinary gen0 objects, so the stock mark/relocate code applies.

The left-in-place walk (`arena_walk_objects`), the handle-age demotion and the "left in place"
counters were removed with this rule. The sparse-fold rule remains: a region folded while it was
allocated under half of its committed bytes is marked, and the heap's next GC compacts
(`decide_on_compacting`, only where the stock decision already sweeps). Dense folded regions keep the
stock decision.

### The cached region

A reset stores the scope's emptied region in `arena_state::cached`, and the next enter takes it without
a lock. The invariants (`gcpriv.h`, commit `d766de9ec5a`) are:

- I1: the state alone holds it: no open scope, no other state, no free list, no generation list;
- I2: it is empty (`allocated == mem`, `next == null`);
- I3: its escape byte is clear when scopes can open;
- I4: under server GC it belongs to the state's heap;
- I5: no allocation context points into it;
- I6: it is counted in the heap's committed bytes through the state.

The transitions are reset (owner, cooperative, no lock when the scope had one region), enter (owner,
cooperative, no lock), a blocking gen2 GC or any GC after an enter-free interval (EE suspended), thread
detach, poison mode, and heap-count change. Fatal checks run in every build at each transition. The
negative argument is simple: only the owner and code running with the EE suspended touch the field; the
region is on no list; and no other thread's allocation context points into it. The decision to keep the
cache, and its measurement, are in the table below.

### The wrong-hint bound

Per thread, the last 16 closes that reset or folded are kept as bits. A close counts as folding if it
folded at close or if a GC or spill folded at least one of its regions. When more than 2 of the 16
folded, the thread's next 1,024 enters are inert; the history starts empty when the pause ends
(`gc_heap::arena_note_close`, commit `7886728db6b`; threshold `ff4853fce19`). A wrong hint therefore
opens at most 3 scopes per 1,027 enters. Empty closes are not recorded.

The rule replaces both the earlier per-call-site enter back-off and the close-check back-off. There is
no switch to turn it off. It is a share over a window, not a run of folds, because a single fold in a
window is not a wrong hint. Once every GC folds every open scope, a scope that spans a GC counts as a
fold, so long scopes are paused too; that is intended.

### Regions kept committed under server GC

Under server GC a heap counts the basic regions its scopes took since the last GC. At each GC its
demand becomes the larger of that count and half the previous demand, and the demand is added to the
heap's basic free-region budget, so the GC keeps that many free regions committed instead of
decommitting them (`compute_basic_region_budgets`, `arena_get_new_region`, commit `b4dfdb2fdee`). The
demand drops to zero under high memory load or near a hard limit. Workstation GC keeps its free regions
committed already.

### Reset budget

A reset charges nothing to the gen0 budget, so a program that allocates only in resetting scopes would
never start a collection, and finalizers, weak caches and pool trimming would wait indefinitely. The
stripped branch has one fixed rule: `arena_reset_gc_budget` is 1 GB (`0x40000000`), and a close that
brings the bytes reset since the last GC began to 1 GB starts an ordinary gen0 GC (strip commit
`230404fdc00`; `arena_pace_reset_budget`). The proposed replacement, 4 × the gen0 budget clamped to
[one gen0 budget, 1 GB], with one gen0 budget under memory load, is **not implemented** on this
branch.

## Background GC

**Status: not supported on this branch.** With `GCArenaScopes=1` the runtime sets
`gc_can_use_concurrent = false` at GC initialization (`gc/init.cpp` on this branch), so background GC
does not run. `DOTNET_gcConcurrent=1` has no effect while scopes are enabled. Server GC and
workstation GC both work with background GC off.

This is a deliberate limitation, not a claim that it is impossible. Resetting a scope while a
background GC is marking would require the background GC to see and agree with the escape decision and
the close check; that work is not in this branch. The acceptance table keeps background-GC-on rows
(marked inert) so they become real rows when the work lands. Earlier background-GC design work exists
on other branches and is not part of this design.

## Async

**Status: a scope is thread-bound; there is no reclaim across a real suspension.** An `await` inside a
scope does not carry the scope to the resuming thread. The resuming thread's `Dispose` either closes
its own scope or does nothing; the opener's scope stays open on the opener's thread until a collection
folds it. The safety argument still holds for whichever thread closes a given state, because both
checks are per-thread, but the opener's thread can keep allocating unrelated work into the scope in the
meantime.

A design for correct ownership exists as a note only (`ec-ownership-design.md` on the async branch):
a token of `(managed thread id, per-thread sequence)` in the `ArenaScope` value, a spill at the first
real suspension (a fold, or a release if the scope holds nothing), and recycling at the next enter.
It is not built on this branch. The three measurements that decide against reclaim at close are:

1. **Where a request's flow escapes** (escape trace, one request in flight, ten await kinds): every
   endpoint that suspends escapes through its own chain machinery, frames, a completer registration
   (timer, thread-pool work item, cancellation registration) and, where services are bound, a user
   store. The flow's own execution context stored into `Thread._executionContext` is an escape in
   100% of flows. Read from the library source, the registrations are gone before the request ends;
   lasting stores exist only in two `HttpClient` caches.
2. **The budget control** (`/heavy-work`, 3 repetitions): on server GC, stock with gen0 raised to the
   flows' memory has 564 ms total pause and 13.3 ms p99 against the flows' 602 ms and 14.1 ms; on
   workstation GC the stock default is 3,118 ms and 35 ms p99, stock with a 192 MB budget is 2,166 ms
   and 52 ms, and the flows are 1,200 ms and 18.7 ms.
3. **Pause against memory** (both sides tuned along a curve): on server GC there is no advantage for
   flows at equal memory (a tie at about 205 MB; stock with a larger budget is 20–45% lower from about
   275 MB up). On workstation GC at about 350 MB, stock with a 192 MB budget has 17% less total pause
   than flows (1,581 against 1,900 ms), with pauses 3.7 times longer (13.9 against 3.7 ms per
   collection) and p99 32 against 14 ms; from about 400 MB flows have 40–52% less pause.

These were measured on the async-flow prototype (branches from `b4dfdb2fdee`, records of 10–11
December 2026), not on this branch, and are **to be re-measured** if an async design is proposed. The
reason is not that ownership is wrong; it is that reclaim at an `await` buys nothing on server GC and
only a narrow workstation region above the stock memory point, while the ownership machinery is a new
runtime contract.

## The minimum useful scope size

Measured at `b4dfdb2fdee` (scratch build, Release, per-iteration time of a scope that resets against the
same allocation with the feature off; record: strip notes (h)):

| Configuration | Scope size | Result |
|---|--:|---|
| One thread | 100 B, 1 KB | costs about +0.6 µs per scope |
| One thread | 4 KB | costs about +0.3 µs |
| One thread | about 16 KB | break-even |
| One thread | 32 KB | saves 1.6–2.8 µs |
| One thread | 100 KB | saves 4–9 µs |
| 16 threads (12 cores) | 1 KB and below | costs +3.9–6.4 µs |
| 16 threads (12 cores) | about 4 KB | saves about 5 µs |
| 16 threads (12 cores) | 100 KB | saves 270–320 µs |

So a useful synchronous scope on one thread is at least about 16–32 KB of allocation; on a loaded
server, about 4 KB. Scopes of about 1 KB or less still reduce the number of collections and peak
memory, but they do not save wall time. The small-reset cost breakdown at 100 B on one thread is
0.28 µs close check + 0.18 µs exit and reset + 0.13 µs first-allocation slow path + 0.06 µs enter ≈
0.6 µs.

## Measurements

All figures are medians or ranges as stated at the cited record. "Re-measure" means the number was
measured before the stripping and is not evidence for this branch.

### The cached region (kept, measured after stripping)

Source: commit `b7e6b86e378` (`t3/arena-min-nocache` compared with this branch), record
`nocache/results.md`, 2026-12-11. The variant enters under the lock and returns a reset region to the
free list.

- 12-thread reset loop, scopes per second with the cache against without: 3.5 to 10 times. At 1 KB:
  2.6 M/s against 0.27 M/s on workstation GC, 2.1 M/s against 0.28 M/s on server GC. At 100 KB:
  647 K/s against 178 K/s, 546 K/s against 171 K/s.
- Scoped ASP.NET endpoint at 256 in flight: 4 to 7% more requests per second with the cache
  (workstation 38,557 against 35,946; server 39,258 against 37,727).
- No memory was saved by dropping the cache.

Re-measure: no.

### The wrong-hint bound (measured after stripping)

Source: commit `b4dfdb2fdee`, scratch build, Release, one fold against resets of the same size, 2026-12-11
(record: strip notes (g)). Break-even share of folding closes (the share at which a thread does no
better than without scopes), for scopes of 32 KB and more:

| | 1 thread | 16 threads (12 cores) |
|---|--:|--:|
| workstation GC | 38–56% | 43–74% |
| server GC | 47–80% | 11–15% |

- On workstation, and on a server that is not loaded, a thread whose scopes fold 19–40% of the time is
  paused although it would still gain.
- Before the bound, the server child of `ArenaFoldPressure` did about 200,000 iterations in its 20 s
  cap against 480,000 in about 0.2 s with scopes off. This is the cost the bound removes.
  **Re-measure** (recorded before the bound landed; the test and its mixes changed with the bound).

### Long scopes under fold-at-every-GC (measured after stripping)

Source: commit `359ef755320`, 2026-12-11, Release, server GC with background GC off,
`/heavy-sync-scoped` (about 172 KB per scope, one scope per request) on 8 server cores, 3 runs of 20 s
each at 64 and at 256 in flight (record: strip notes (g)):

- about 100 GCs per run (one every 0.2 s); 4 to 6 regions folded per GC, about the 6 to 7 requests in
  flight at the server;
- by Little's law a scope lasts 0.11 to 0.15 ms;
- 1 close in about 1,300 folds (99.92% reset); no thread paused (counter 74 = 0);
- pause share 0.6 to 1.0% of wall time against 20 to 22% for the same work unscoped on the same build
  (`/heavy-sync`); requests per second +41% at 64 and +55% at 256; peak committed 192 to 209 MB
  against 183 to 228 MB.

Re-measure: no.

### Fold mechanics and the first quantum (measured after stripping)

Source: commits `0ce37f2ed63` (first quantum) and `46e21dabec4` (sparse-fold compaction), scratch
instrumentation, 2026-12-10 (record: strip notes (f)).

Without the sparse-fold rule, 32 KB first quanta:

- 1,387 of 1,422 server gen0 GCs and 242 of 247 server gen1 GCs swept;
- the condemned gen0 was a median 45 KB over 12 heaps, at most 12 KB on one heap, under the 39 KB
  per-heap fragmentation limit;
- each folded region was promoted in place to gen1 and then gen2 with a few live objects and its
  committed quantum, held until a gen2 GC (13 in 20 s);
- at the peak: 16,475 sparse gen2 regions, 594 MB committed, under 9 MB allocated in all of gen2;
  596 MB peak committed against 25 MB with scopes off.

With 8 KB first quanta: 93 of 573 gen0 GCs swept; 3,520 sparse gen2 regions (46 MB) at the peak; 2 to
3.5 times scopes off. Workstation GC compacted every gen0 and gen1 GC; its condemned gen0 median was
115 KB.

A GC never spills a scope that holds no object. Measured before that rule (scratch instrumentation,
`ArenaFoldPressure`'s workstation oracle child, where every GC is a gen2 GC started by the large-object
budget): the no-region closes were exactly the scopes a gen2 GC folded before their first region
(10,240 of 10,240 and 10,599 of 10,599 in two runs), about 1.8 of 16 threads per GC; 45% of them were
waiting for `more_space_lock_soh` in the allocation slow path.

Re-measure: no (measured after the stripping; the instrumentation was scratch, the rules are in the
branch).

### Regions kept committed under server GC (measured after stripping)

Source: commit `b4dfdb2fdee` scratch build, 2026-12-11; `ArenaFoldPressure`'s alternating child, one fold
per two resets, Release (record: strip notes (h)).

Before the rule: 82 µs per fold on one thread, and 82% of wall time waiting for the allocation lock on
16 threads.

After the rule:

| server GC | wall per worker | commits | decommits | GC pause |
|---|--:|--:|--:|--:|
| 16 threads, DATAS on, rule off | 20,023 ms for 12,000 iterations (cap) | 389,309 | 197,088 | 2,440 ms |
| 16 threads, DATAS on, rule on | 9,884 ms for 30,000 | 54,411 | 33,654 | 7,262 ms |
| 16 threads, DATAS off, rule off | 20,016 ms for 12,000 (cap) | 382,424 | 191,242 | 691 ms |
| 16 threads, DATAS off, rule on | 3,987 ms for 30,000 | 32,334 | 15,906 | 1,959 ms |
| 1 thread, DATAS on, rule off / on | 2,380 / 209 ms | 60,227 / 735 | 30,138 / 197 | 69 / 50 ms |
| scopes off (DATAS on, 16 / 1 threads) | 261 / 49 ms | | | 123 / 9 ms |

- On one thread a server fold now costs about 5 µs (server (209 − 49) / 30,000; workstation
  (217 − 42) / 30,000).
- On 16 threads the server child is dominated by GC pauses (7.3 s of 9.9 s): about 1,400 gen0 GCs
  started by fold charging, and in most of them the sparse-fold rule forces a compaction (counter 79:
  2,545).
- A burst's kept regions halve per GC and reach zero after 8 to 10 idle GCs.

Re-measure: no.

### Cost of a reset and of the barrier (measured after stripping)

Source: commit `b4dfdb2fdee` scratch build (record: strip notes (h)). The per-size results are in
"The minimum useful scope size" above.

- The shared counters cost 0.02 to 0.04 µs of the 0.6 µs small-reset cost on one thread, and 0.4 to
  1.4 µs of the 3.9 to 6.4 µs excess at 16 threads (counters compiled out). The rest of the 16-thread
  excess is not attributed.
- The escape-recording barrier with no scope open (16 reference stores per iteration, feature on
  against off): +0.7 ns per store on one thread; +1.1 ns (workstation) to +2.8 ns (server) per store on
  16 threads. That is 10 to 15% of the store loop and 1 to 5% of its wall time.

Re-measure: no.

### Async (measured before stripping, on the flow prototype)

Source: `async-plan.md` on `t3/arena-async`, measurements of 10–11 December 2026; the numbers are
summarised under "Async" above (0% of suspending flows reset; the 100% execution-context escape; the
budget table 564/13.3 against 602/14.1 ms and 3,118/35, 2,166/52, 1,200/18.7 ms; the memory curve at
about 205 MB, 275 MB, 350 MB, 400 MB, 17%, 1,581/1,900 ms, 3.7 times, 13.9/3.7 ms, 32/14 ms, 40–52%).

**Re-measure: yes.** These are from the flow prototype, not from this branch, and no async code is
part of the stripped design.

## What was removed and why

The stripped branch starts from the candidate `4825cac2d25`. Part 1 (commits 1–8) only removes code;
part 2 changes the design. One section, because the reasons are the same: a removed mechanism either
had no later user, cost something on a stock path, or was replaced by a simpler rule.

- **Three switches and two unchecked modes → one switch.** `GCArenaUnsafeNoBarrier`,
  `GCArenaReuseAtClose` and `GCArenaSafeReset` became `GCArenaScopes`. The unchecked contract mode and
  its oracle paths went: no later layer needs them, and a product must never have an unchecked mode.
- **The auto-scope stress mode and the Regex library change.** `GCArenaAutoScope`,
  `EnterArenaScopeAuto`, the allocation and thread-cleanup hooks, and Regex's rent/return runner all
  went. They existed to run the repository's suites inside scopes; background GC and async can get a
  test-only driver later. The Regex change was a library policy change, not a GC requirement.
- **Size hints and the size cap.** `Open(nuint)`, the sized QCall, the block hand-out, `GCArenaMaxSize`
  and `arena_state::bytes` went. A scope now spills only when the free-region list is empty or in a
  no-GC region. Size hints were never part of the minimum, and they carried a large-object bug.
- **Escape attribution and tracing.** Oracle mode 3, `arena_record_escape`, the escape log, the trace
  counters and the barrier's trace patch site went. They were debugging tools; the escape byte is all
  the reset decision needs. Tags keep the instrumentation for a later investigation.
- **The close-check site frame cache, the AVX2 scan and the fold log.** The cache was a cost repair
  for the precise walk; on this branch every close that can reset runs the walk. The measurement may
  ask for the cache again on a pause-sensitive workload, which is why it is kept in a tag, but no
  later layer needs it for correctness. The fold log was a measurement tool.
- **Counters and knobs.** `GCArenaQuantum` became fixed at 32 KB; `GCArenaPaceAtClose` is always on;
  `GCArenaResetGCBudget` is fixed at 1 GB. The enter back-off's five knobs and its site argument went;
  the wrong-hint bound replaced both back-offs. Counters that no kept test or product path reads went
  with them.
- **The left-in-place walk and the handle-age demotion.** With every collection folding every open
  scope that holds objects, `arena_walk_objects`, `arena_rejuvenate_handles_p`, `arena_left_in_place_p`
  and their counters are dead. `mark_phase.cpp` and `relocate_compact.cpp` are stock again.
- **Fork-only tests and records.** Benchmarks, fuzzers, the ASP.NET harness, red-team programs and the
  old run records left the branch. They are in tag `arena-save-2026-12-10/candidate`. The red-team
  programs are still the evidence for the two unsafe-code rules below; a later layer that claims
  safety for unsafe code needs them back as tests.

The two later layers that were designed but **not** ported to this branch are on-demand arming
(keeping stock paths free when the feature is unused) and background GC. Their absence is why this
branch still pays a branch in several per-operation paths when the feature is off, and why background
GC is forced off.

## Limits and open questions

- **Unsafe code.** For code that does not use `unsafe`, `Unsafe` or raw memory copies, an escape costs
  the gain for that scope, never correctness. Two rules must hold for unsafe code while a scope is
  open: a reference to a scope object must reach heap memory through a write barrier, and a thread must
  not read a reference out of another thread's stack through a pointer. A raw block copy of a
  reference into an object outside the scope is not seen; the `raw` group of `ArenaStores` documents
  it and is outside the safe-reset contract.
- **Cost when off.** The stock write barrier is installed when the feature is off, so ordinary stores
  run stock code. Several runtime helpers still test a global before taking the stock path (allocation
  slow path, server heap balancing, `ErectWriteBarrier`, bulk copies, handle stores, sync block
  entries). The measured size of that cost on this branch is not in this document; on-demand arming is
  the designed fix. The branch also has not had the repository's 48-hour GC stress run.
- **Background GC.** Not supported; scopes force it off. This is the main deployment limitation for a
  large long-lived heap.
- **Async.** No reclaim across a real suspension; see above.
- **Platforms.** Linux x64 only. Enabling other architectures would need the escape-store ordering
  fixed for a concurrent reader, an ARM64 barrier flavour with escape recording, and the region-shift
  patching. ARM64 fold publication is already correct (the fold stores the generation, then a full
  barrier, then clears the arena flag; readers load the flag, barrier, then generation).
- **No public API.** The entry points are internal. A public API and its compatibility story are not
  part of this branch.
