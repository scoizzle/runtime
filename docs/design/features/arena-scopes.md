# Arena scopes: scope-bounded allocation the GC can reset

**Status:** experimental prototype, off by default, Linux x64 with regions only. It is written up here
to support a design discussion with the runtime team, not as a change that is ready to merge.

**Where the code is:** fork `github.com/scoizzle/runtime`, branch `arena-scopes-min`, on upstream base
`6d574553e55`. Phase 1 is commit `a942be7812e`, phase 2 is `d87eb5c7d37`. The commits after it are
a cleanup of phase 2 (notes (v)) and documentation. This document describes phase 2 with that
cleanup.

**Where the numbers come from:** every performance number is from the final measurement campaign of
12 December 2026 (runtime build `8877dae3d02`, whose product code is identical to the published
phase 2) unless the text names another record. Design findings cite the section of the design record,
[`src/tests/GC/Arena/STRIP-NOTES.md`](../../../src/tests/GC/Arena/STRIP-NOTES.md), as "notes (x)". The
last section maps each headline number to its source row.

## Summary

A scope marks a stretch of code on one thread whose small allocations are expected to be dead when it
ends:

```csharp
using (ArenaScope.Open())
{
    // ordinary allocations
}
```

While the scope is open the thread allocates from regions of its own. When it closes, the runtime
either **resets** it (the regions are emptied and reused, with no collection and nothing charged to
the gen0 budget) or **folds** it (the regions become ordinary gen0 regions, as if the scope had not
been there). A reset happens only when two independent checks find no reference into the scope. A
reachable object is never freed: the scope is a hint, in the same class as `GC.TryStartNoGCRegion`,
not a manual lifetime.

Measured against stock .NET in the same GC mode, with stock given a gen0 budget that brings it to the
same peak memory (medians of 3 runs; ranges are in "Measurements"):

- **Server GC, requests that allocate about 145 KB each, 256 in flight:** 38,194 against 27,131
  requests per second (+41 %), time paused 0.9 % against 14.7 %, p99 14.0 against 20.3 ms, at 236
  against 230 MB peak resident memory.
- **Workstation GC, the same requests at 256 in flight:** 2.2 times the requests per second
  (38,144 against 17,325); with an `await` before the scoped work, 2.5 times (30,823 against 12,255).

Scopes are meant for request-sized work, and that is where they pay: the rows above, and a loop of
100 KB scopes (1.5 to 13 times less time per iteration than stock at matched memory). What a scope
costs:

- **A fixed cost per scope** of about 0.3 microseconds on one thread, for the enter, the close check
  and the reset. A microbenchmark of 1 KB scopes shows it: 626 against 311 ns per iteration on
  workstation GC, 629 against 362 ns on server GC.
- **A fold per scope for scopes that always outlive a collection:** 6 to 9 % on a loop built to
  hit it.
- **With the switch on and no scope opened,** 2.8 to 4.0 % more instructions per request, not
  visible in requests per second.

A scope that is not used costs nothing that the measurements resolve: with the switch off, and with
it on and no scope opened, requests per second match stock within the run-to-run range.

## What a scope is

- **One thread.** A scope is opened and closed on one thread. Nested opens are inert, except that an
  open nested in an outer scope that has not allocated yet replaces it (notes (p), rule O4b).
- **Small objects only.** Large objects and finalizable objects are allocated outside the scope, in
  the large object heap and gen0 as in stock.
- **Reset or fold at close.** If no escape was recorded for the scope's regions and the close check
  finds no root of the closing thread in them, the scope resets. Otherwise it folds.
- **A fold is always safe.** It is what would have happened without the scope: the objects are in
  gen0 and their bytes are charged to the gen0 budget.
- **A scope that holds no object closes empty.** Nothing is folded, charged or recorded
  (notes (g)).

### The API

The prototype's entry point is an internal disposable struct in CoreLib:

```csharp
namespace System.Runtime
{
    internal readonly struct ArenaScope : IDisposable
    {
        internal static ArenaScope Open();
        internal bool IsActive { get; }
        public void Dispose();
    }
}
```

`Open()` returns an inactive value when the runtime cannot open a scope (the switch is off, the
platform is not supported, a scope is already open on the thread, a background GC is in progress, or
the thread's scopes are paused by the wrong-hint rule). Disposing an inactive value does nothing.
There is no size hint and no way to ask whether a scope reset. There is no reference assembly entry.
A public API and its name are open questions; the proposal is this shape made public.

### Usage

A scope goes around synchronous, allocation-heavy work of request size, after any `await`:

```csharp
app.MapGet("/orders/{id}", async (int id, OrderStore store, HttpContext ctx) =>
{
    Order order = await store.LoadAsync(id);             // I/O first, outside the scope
    byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);   // rented outside the scope
    int length;
    using (ArenaScope.Open())
    {
        length = Render(order, buffer);                  // only bytes leave the scope
    }
    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, length));
    ArrayPool<byte>.Shared.Return(buffer);
});
```

In a batch loop, one scope per batch and not per item:

```csharp
foreach (string[] batch in File.ReadLines(path).Chunk(1_000))
{
    using (ArenaScope.Open())
    {
        foreach (string line in batch)
            total += Parse(line).Amount;                 // only values leave the scope
    }
}
```

Two shapes do not pay:

```csharp
// The work is smaller than the scope's fixed cost, and `key` is still referenced, so it folds.
using (ArenaScope.Open()) { key = id.ToString(); }

// A scope around an await. It spills at the suspension; nothing resets.
using (ArenaScope.Open())
{
    Order order = await store.LoadAsync(id);
    return Render(order);
}
```

### The switch

`DOTNET_GCArenaScopes=1` enables the prototype (`GCArenaScopes` in `gc/gcconfig.h`). It is the only
product switch, and it has no `runtimeconfig.json` name yet. A scope does not open when:

- the platform is not Linux x64 with regions (the escape table, the barrier flavour and the close
  check are compiled only for `TARGET_AMD64 && TARGET_UNIX`);
- stack roots are reported conservatively (`DOTNET_gcConservative=1`): the close check could not
  see them;
- `DOTNET_UseGCWriteBarrierCopy=0`: some store paths would record no escape. The runtime prints
  `ARENA SCOPES OFF: <path> does not record arena escapes; no scope opens` (notes (a));
- the escape table could not be allocated at startup: the runtime prints one `ARENA SCOPES OFF`
  line and starts as with the switch off (notes (v));
- a background GC is in progress (below).

Three Checked-only settings are test tools, not product switches: `GCArenaVerifyClose` (an oracle that
re-derives reachability at each close that decided to reset), `GCArenaPoisonReset` (reset memory is
poisoned and quarantined so a stale use faults) and `GCArenaBgcTest` (breaks one background GC rule
on purpose, to show that its fatal check fires). They exist only in Checked and Debug builds.

## Principles

The design is held to four principles, set by the project's owner. The code comments cite them as
P1 to P4. Where a measurement falls short of one, it is listed under the principle as an open item.

- **P1. A reachable object is never freed, and a broken rule stops the process in every build.**
  How it is enforced is the next section. No measurement or test result falls short of it.
- **P2. A declined or wrong hint is an ordinary allocation; a wrong hint costs no more than none.**
  A scope that does not open allocates from gen0 as stock does, and a scope that folds leaves its
  objects in gen0 with their bytes charged. The wrong-hint rule stops a thread whose scopes keep
  escaping from opening more.
  Measured at request size: 100 KB scopes that always escape cost nothing the runs resolve, in both
  GC modes ("Wrong hints" below).
  - *Open, accepted by the owner:* a scope that always outlives a collection is not counted as a
    wrong hint and pays a fold each time, 6 to 9 % on a loop built to hit it ("The wrong-hint rule"
    below).
- **P3. Unused means free.** With the switch off, a stock path pays at most one predictable branch
  on a value that no other thread writes, and requests per second match stock within the run-to-run
  range.
  - *Open:* with the switch on and no scope opened, instructions per request are 4.0 % higher on
    server GC and 2.8 % on workstation GC, because the escape-recording barrier flavour is installed
    at startup. Requests per second, pause and p99 overlap stock's ranges.
  - *Open:* with the switch off, a 1,000-element reference-array copy microbenchmark measured 144 ns
    on stock and 166 to 239 ns on builds of the branch, moving with code layout. Not investigated
    further. Both are under "Unused means free" below.
- **P4. It works or does nothing under workstation and server GC, background GC, and heap-count
  changes.** Under workstation and server GC the same rules apply. During a background GC scopes do
  nothing: none opens, and those open at its start fold. A heap-count change re-homes each thread's
  arena state to a heap in service. The tests are `ArenaBgc`, `ArenaBgcServer` and `ArenaHeapCount`.
  Outside those configurations a scope also does nothing rather than run unchecked: it does not open
  on other platforms, under conservative stack scanning or with the barrier copy off, and a close
  with an interpreter frame on the thread folds.

### How P1 is enforced

Two independent checks must both agree before a reset: the escape barrier (every store path) and the
close check (the closing thread's roots). In addition, the following stop the process in Release and
Checked builds alike:

| Check | Where | What it catches |
|---|---|---|
| `arena_check_cached` | every transition of a thread's cached region: reset, enter, GC start, thread detach, poison mode, heap-count change | a cached region that is not an arena region, is on a free list, is not empty, has a set escape byte, or belongs to another heap (notes (j), I1 to I4) |
| `arena_check_no_context_in` | every release of a region | an allocation context that still points into the region (I5) |
| `arena_check_enter_ok` | every enter that is about to open a scope | a scope opened during a background GC; a scope opened while the escape-recording write barrier is not installed |
| `arena_bgc_fatal` | background GC start and end, region hand-out | an open scope with objects at a background GC's start; the arena barrier still installed after the write-watch switch; the arena barrier not restored at the background GC's end; a region handed out during a background GC |
| enter-quantum settlement | wherever a context leaves the quantum handed out at enter | an unsettled quantum (allocation accounting, notes (o)) |
| `WriteBarrierManager::Validate` | startup | misaligned patch locations in the arena barrier flavour (notes (s)) |

A scope is refused, rather than opened and always folded, wherever escape recording is incomplete
(notes (a)). There is no unchecked mode.

The reset decision does not race another thread. Only the owning thread allocates in the scope's
regions, so every path by which another thread obtains a reference to a scope object starts with a
store by the owning thread (or runtime code on that thread) into memory outside the region; that store
sets the escape byte in the owner's program order, before the owner's close reads it. The argument,
with its `file:line` list and the store-catalogue cases that exercise each hand-off, is notes (l).

### What is outside the contract

For code that uses no `unsafe`, `Unsafe` or raw memory copies, an escape costs that scope its reset
and never correctness. Two things are outside the contract, as they are for the stock GC: a reference
stored into native memory without a handle, and a reference read out of another thread's stack through
a raw pointer. A raw block copy of a reference into an object outside the scope is not seen by the
barrier; the `raw` group of the store catalogue (`ArenaStores`) documents it (notes (c), (l)).

## Design

### Allocation and regions

The thread's allocation context is routed into regions taken from the heap's free-region list. The
first quantum a region hands out is the ordinary allocation quantum; later ones are 32 KB. A scope
that allocates little therefore commits little, and if it folds is charged what an ordinary thread's
quantum would have cost (notes (f)). Regions commit one quantum at a time.

**The first quantum is handed out at enter** (notes (o)). When the thread has a cached region, the
enter hands out the scope's first quantum from it without a lock, so a scope that allocates less than
a quantum takes no allocation slow path. The bytes are carried in the thread's state and join the
per-heap allocation figures (`GCAllocationTick`, allocated bytes) the next time the thread takes the
allocation lock; once 100 KB are waiting the next scope takes the slow path and reports them.

### The cached region

A reset stores the scope's emptied region in the thread's arena state, and the next enter takes it
without a lock. While a state holds a cached region, that region is held by that state alone (on no
free list, on no generation, in no other state), is empty, has a clear escape byte, belongs to the
state's heap under server GC, has no allocation context pointing into it, and is counted in its
heap's committed bytes. The transitions, what serialises each, and why the lock-free enter and reset
cannot race are in notes (j).

The cache was kept on measurement against a variant that enters under the allocation lock and returns
a reset region to the free list (notes (j), measured on the phase 1 design): a 12-thread reset loop
ran 3.5 to 10 times the scopes per second with the cache, and a scoped ASP.NET endpoint at 256 in
flight 4 to 7 % more requests per second. No memory was saved by dropping it.

### The escape barrier

One byte per region records whether a reference to one of its objects was stored outside that region.
Every path that can make a scope object reachable from outside its region sets it:

- the JIT write barrier, a flavour of the region barrier that tests the stored value's region before
  the usual early exit (`vm/amd64/jithelpers_fastwritebarriers.S`);
- the runtime's own barriered reference stores and bulk copies (`ErectWriteBarrier`, the bulk-copy
  card setter), and reference `Interlocked.Exchange` and `CompareExchange`;
- every non-null handle store, whatever the handle type;
- sync block entry creation.

A set byte means "fold", never "free". The barrier flavour is installed at startup when the switch is
on and stays installed while no scope is open; its measured cost is under "Unused means free".

The store catalogue (`ArenaStores`) enumerates every kind of reference store that C# can perform, in
both directions: a young object stored into a scope object, and a scope object stored outside its
region.

### The close check

The close check (`vm/arenaclosecheck.cpp`) looks for references into the scope in the closing thread's
own roots:

1. roots outside the stack frames: explicit GC frames, exceptions in flight, the tail-call argument
   buffer, thread statics and the external-memory-handle list;
2. a conservative scan of the thread's stack, from the exit call's call site to the stack base, for
   words inside the scope's address ranges;
3. on any hit, a precise walk of the thread's frames with the GC's own stack-crawl callback, as a GC
   at that point would report them. The scope resets only if no reported slot refers into it and
   every hit lies in a frame the walk visited or above the outermost managed frame.

Where the runtime does not report a thread's stack precisely the scope may not reset: conservative
scanning makes every enter inert, and a close with an interpreter frame on the thread folds without a
scan.

### Every collection folds every open scope

Every GC, of any generation and however it started, folds every open scope that holds objects into
gen0 before it marks (`gc_heap::arena_on_gc_start`, notes (i)). The scope then allocates from gen0
until it closes. Consequences:

- no arena region with objects exists during a collection, so the mark, plan and relocate phases see
  only ordinary gen0 objects and are stock code;
- nothing allocated in a scope that was open across a collection is reset;
- a scope that holds no object is not folded; it stays open and takes a region at its next
  allocation.

**The rule of folding** (notes (f)). A fold charges what it leaves committed. A region folded while
sparse (allocated under half of its committed bytes) is marked, and its heap's next GC compacts where
the stock decision would sweep. Without this rule, sparse folded regions were promoted in place and
held until a gen2 GC: one test reached 594 MB committed with under 9 MB allocated in gen2.

**Open follow-up.** With one-quantum commits a 48 KB fold is still charged about 78 KB, because a
committed tail under 64 KB is kept (notes (t)). Charging the bytes used, and leaving commit and
decommit to the GC's own policy, is being considered.

### Background GC

Background GC is supported: `DOTNET_gcConcurrent` is honoured with scopes on (notes (q); the `ArenaBgc`
tests). Scopes stand aside while a background GC runs:

- at a background GC's start, with the EE suspended, every open scope that holds objects is folded and
  every cached region is released, like at any other collection;
- from the background GC's confirmation to the end of its concurrent sweep a gate is set: no scope
  opens (the enter is inert), and a scope that was still empty at the start spills at its first
  allocation (it allocates from gen0 from then on) instead of taking a region;
- the write barrier switches from the escape-recording flavour to the write-watch flavour for the
  duration and back at the end; no scope can open before it is back.

So no arena object exists while a background GC marks or sweeps concurrently, and the concurrent code
is stock. Each of these rules has a fatal check in every build (the table above). Checked-only hooks
(`GCArenaBgcTest`) break a rule on purpose, and the test `ArenaBgcHooks` requires the process to stop
with the fatal line for each of the six hooks it drives.

The measurement campaign ran with background GC on (the default). Scoped server runs recorded 0 to 2
background GCs inside the measured window; scoped runs have few because they have few gen2 collections
at all. A stock fix rides along: a background GC that does not start releases the `last_bgc_info`
slot it claimed.

Keeping scopes working during a background GC is future work; a design is sketched under "Future
work".

### The wrong-hint rule

Per thread, the last 16 closes that reset or folded are kept as bits. When more than 2 of them
folded, the thread's next 1,024 enters are inert, and the history starts empty when the pause ends
(`gc_heap::arena_note_close`, notes (g)). A thread whose every scope escapes therefore opens at most
3 scopes per 1,027 enters. There is no switch to turn the rule off.

**Only a fold the scope causes itself counts** (the owner's decision of 12 December, notes (t)): an
escape found at its close, or its own spill at a suspension. A fold at a collection's start, blocking
or background, is not recorded, and the close after one records nothing. Before this rule, collections
that came back to back paused threads whose scopes were all correct, and with background GC on two
background GC starts within 16 recorded closes were enough.

The rule has a measured cost: a thread whose scopes always outlive a collection is no longer paused
and pays a fold per scope. On a loop whose every scope allocates 1 KB, starts a gen0 collection
inside itself and allocates 1 KB more (Release, 10 s, median of 3, thousand iterations per second;
notes (t)):

| | scopes off | scopes on |
|---|--:|--:|
| Workstation GC, 1 thread | 8.06 | 7.37 (−9 %) |
| Workstation GC, 12 threads | 2.55 | 2.38 (−7 %) |
| Server GC, 1 thread | 3.74 | 4.74 (+27 %) |
| Server GC, 12 threads | 2.06 | 1.94 (−6 %) |

That is 6 to 9 % of a loop that is one collection per iteration, about 12 microseconds per scope on
one workstation thread. The server one-thread figure is faster with scopes on and varies more; it is
not explained.

The threshold of 2 in 16 was set from the measured break-even share of folding closes (notes (g)): a
loaded server does no better than without scopes when 11 to 15 % of its scopes of 32 KB or more fold.
The price is that on workstation GC, and on a server that is not loaded, a thread whose scopes fold
19 to 40 % of the time is paused although it would still gain.

### Regions kept committed under server GC

Under server GC each heap counts the basic regions its scopes took since the last GC. At each GC its
demand becomes the larger of that count and half the previous demand, and the demand is added to the
heap's free-region budget, so the GC keeps that many free regions committed instead of decommitting
them (notes (h)). The demand drops to zero under high memory load or near a hard limit. Before the
rule a fold cost 82 microseconds on one thread, in commit and decommit system calls under the
allocation lock; after it, about 5.

### The reset budget

A reset charges nothing to the gen0 budget, so a program that allocates only in resetting scopes would
never start a collection, and finalizers and weak references would wait indefinitely. The rule is a
fixed backstop: a close that brings the bytes reset since the last GC began to 1 GB starts an ordinary
gen0 GC, and at or above the high memory load threshold the figure is one gen0 budget instead
(notes (e)).

A budget tied to the gen0 budget (4 times it) was built and measured, and rejected: on this machine
it started a collection every 11 to 16 MB of resets, which took the scoped endpoint on workstation GC
from 38,313 to 29,394 requests per second and from 2.1 % to 20.5 % paused.

### Ownership and `await`

A scope belongs to the thread that opened it, and an `ArenaScope` value says which scope it is
(notes (p); design note
[`ec-ownership-design.md`](../../../src/tests/GC/Arena/docs/ec-ownership-design.md)).

- **Token.** A successful `Open()` takes a token that no other scope of the process has or will
  have, from a process-wide 64-bit count handed to threads in blocks of 2^20. The value and the
  thread both hold it.
- **`Dispose` closes only its own scope.** It closes the current thread's scope only when its token
  is that thread's. A copy disposed twice, a `Dispose` on another thread, or a `Dispose` after the
  method resumed elsewhere does nothing.
- **A scope spills at a real suspension.** Where the code that opened the scope really suspends (an
  `await` that does not complete synchronously), the opening thread's scope spills: what it allocated
  folds into gen0, or its empty region is given back, and the thread allocates from gen0 again. Under
  runtime async only a suspension in the activation that opened the scope spills it; a call that is
  not awaited leaves the caller's scope alone.
- **An enter recycles** a scope that was spilled or that is open and holds no object, so an abandoned
  scope never makes its thread's later enters inert.

This makes a scope around an `await` safe and bounded. It does not make it profitable: what was
allocated before the suspension is folded, not reset. The profitable shape is a scope opened after
the `await`, around the synchronous work. That shape is measured below ("the await first").

Known costs, each a fold instead of a reset and none a correctness issue: under runtime async a scope
that suspends before it allocated anything folds one region, because the suspension's own continuation
objects are allocated first; under compiler-generated state machines a call that is started without
being awaited and then suspends spills its caller's scope, and an awaiter that completes between the
context capture and the continuation's registration spills the scope although nothing suspended.

**Future work: store and restore.** Carrying a scope's regions across a suspension and restoring them
on the resuming thread was prototyped earlier under a different design ("flows"). It is not in this
branch. Measurements of that prototype are not evidence for this design and are not quoted here.

### Things the runtime allocates inside a scope

Anything the runtime allocates for itself on the scope's thread and keeps is a real escape, and folds
the scope. Two cases were found (notes (p), (t)): a thread's first access to a thread static (the
storage is allocated on the GC heap; `ArenaScope.Open` therefore reads its thread statics before the
enter), and the cast cache, which grows by allocating a larger table and storing it in a static. A
Checked runtime starts that table at 8 entries and shows it; a Release runtime starts at 128. Both are
safe and are bounded by the wrong-hint rule. No product change was made for the cast cache.

## Measurements

### Method

- **Machine:** AMD Ryzen 5 2600X, 6 cores and 12 hardware threads, Linux under WSL2. Server and load
  generator ran on the same machine: the server process pinned to logical CPUs 0 to 7, the load
  generator to 8 to 11.
- **Builds:** Release. Stock is upstream `6d574553e55`. The branch build is `8877dae3d02`.
- **GC modes:** workstation and server GC, each with background GC on (the default).
- **Configurations:** *stock*; *stock, matched* (stock with the gen0 budget, from 4 to 512 MB per
  heap, whose peak resident memory was closest to the scoped run of the same row; set with
  `DOTNET_GCgen0size` and `DOTNET_GCgen0MaxBudget`); *off* (the branch with the switch off); *on* (the
  branch with the switch on and the scoped endpoint or loop).
- **Runs:** 3 repetitions of each row, interleaved; ASP.NET runs are 10 s of warm-up and 20 s
  measured, loops 8 s. Every run had the machine to itself. 240 runs in the first session and 99
  supplementary ones; none excluded. The script is `src/tests/GC/Arena/aspnet/measure/final.py` on
  the measurement branch.
- **Figures:** median, with the minimum and maximum of the 3 repetitions in brackets.
- **Matched budgets that matched poorly.** For three rows the probed budget did not bring stock to
  the scoped run's memory, and a supplementary stock row was added. Workstation GC at 256 in flight:
  the probe chose 4 MB, which behaves like the default; 8 MB gives the same peak memory and is
  faster, so it is the fairer row. Server GC, await-first shape at 256 in flight: the probe chose
  32 MB (193 MB peak against the scoped run's 244 MB); 64 MB gives 232 MB. These rows are marked
  "8 MB" and "64 MB" below.

The matched comparison answers "at the same memory". Stock can also be given more memory. In the
single 10 s probe runs at 256 in flight, stock server GC with a 128 MB gen0 budget per heap reached
29,500 requests per second at 302 MB (the scoped probe run: 38,255 at 226 MB), and stock workstation
GC with 32 MB reached 24,012 at 196 MB (scoped: 38,191 at 175 MB). Memory figures in this document
are in units of 2^20 bytes.

### ASP.NET requests

The request builds an order of small objects, touches every line and writes a summary of about 200
bytes. A request allocates about 145 KB in all (148,700 bytes per request in every run of these
rows, stock and scoped alike; 149,250 with the await first). The scoped endpoint puts the build and
the serialisation inside one scope and writes the response after the scope has closed. "Await
first" is the same request with `await Task.Delay(1)` before the work, so the scope opens after the
resume.

| Row | Configuration | Requests/s | Paused % | p99 ms | Peak resident MB |
|---|---|--:|--:|--:|--:|
| Server, 256 in flight | stock | 23,634 (23,577–23,870) | 21.17 | 24.16 | 241 |
| | stock, matched | 27,131 (26,747–27,264) | 14.74 (14.24–15.10) | 20.27 (20.20–21.40) | 230 (229–231) |
| | scopes | 38,194 (38,083–39,003) | 0.913 (0.815–0.945) | 14.01 (13.66–15.09) | 236 (221–238) |
| Server, 64 in flight | stock | 23,929 (23,851–24,086) | 20.66 | 7.82 | 194 |
| | stock, matched | 26,175 (26,052–26,227) | 11.09 (10.66–11.73) | 7.31 (7.01–7.35) | 228 (226–230) |
| | scopes | 34,998 (34,482–35,676) | 0.577 (0.560–0.585) | 5.19 (5.03–5.28) | 201 (195–224) |
| Workstation, 256 in flight | stock | 13,649 (13,542–13,972) | 48.32 | 46.41 | 181 |
| | stock, matched (8 MB) | 17,325 (16,920–17,387) | 41.65 (41.34–41.66) | 35.61 (34.88–37.44) | 183 (183–183) |
| | scopes | 38,144 (37,990–38,457) | 2.41 (2.37–2.49) | 14.17 (14.11–14.34) | 176 (175–176) |
| Workstation, 64 in flight | stock | 13,814 (13,708–13,886) | 46.16 | 13.52 | 172 |
| | stock, matched | 17,112 (16,948–17,149) | 38.64 (37.90–38.76) | 10.31 (10.25–10.40) | 171 (170–173) |
| | scopes | 34,673 (32,596–34,984) | 1.67 (1.62–1.68) | 5.32 (5.25–6.07) | 174 (171–176) |

Against the matched row: server GC +41 % at 256 in flight and +34 % at 64; workstation GC 2.2 times
at 256 and 2.0 times at 64. Peak committed memory on the server row at 256 was 205 MB with scopes
against 223 MB matched.

**The await first.**

| Row | Configuration | Requests/s | Paused % | p99 ms | Peak resident MB |
|---|---|--:|--:|--:|--:|
| Server, 256 in flight | stock | 21,164 (21,063–21,184) | 21.65 | 20.62 | 227 |
| | stock, matched (64 MB) | 23,726 (23,578–24,049) | 16.67 (16.03–17.59) | 19.33 (19.10–19.51) | 232 (231–232) |
| | scopes | 31,070 (31,035–31,071) | 0.988 (0.973–1.00) | 14.19 (14.15–14.19) | 244 (243–245) |
| Server, 64 in flight | stock | 12,175 (11,897–12,224) | 11.90 | 9.17 | 202 |
| | stock, matched | 13,935 (13,212–13,937) | 5.80 (5.29–5.86) | 8.25 (8.24–10.27) | 227 (226–227) |
| | scopes | 15,839 (13,302–15,851) | 0.549 (0.240–0.797) | 6.12 (6.03–8.67) | 217 (174–219) |
| Workstation, 256 in flight | stock | 11,067 (11,013–11,157) | 52.99 | 40.38 | 181 |
| | stock, matched (8 MB) | 12,255 (12,228–12,698) | 47.62 (47.17–48.16) | 36.28 (35.27–36.65) | 179 (179–184) |
| | scopes | 30,823 (29,993–30,955) | 2.89 (2.86–2.94) | 14.28 (14.16–16.91) | 183 (182–186) |
| Workstation, 64 in flight | stock | 8,536 (8,435–8,561) | 28.24 | 11.44 | 168 |
| | stock, matched | 9,502 (9,437–9,561) | 21.54 (21.32–21.94) | 10.42 (10.42–10.97) | 169 (169–171) |
| | scopes | 15,791 (13,096–15,828) | 0.932 (0.769–0.964) | 6.50 (6.22–8.82) | 169 (167–169) |

Against the matched row: server GC +31 % at 256 in flight and +14 % at 64; workstation GC 2.5 times
at 256 and 1.7 times at 64. At 64 in flight on server GC the ranges overlap: one scoped repetition
ran at 13,302 requests per second, below the matched row's best of 13,937.

### A loop of request-sized scopes

A loop that allocates about 100 KB of small arrays per iteration and drops them, with the allocation
inside a scope ("scopes") or not. Nanoseconds per iteration per thread; lower is better.

| Threads | GC | stock | stock, matched | scopes | scopes against matched |
|---|---|--:|--:|--:|---|
| 1 | workstation | 12,079 (11,936–12,356) | 12,011 (11,987–12,071) | 7,861 (7,861–7,881) | 1.5 times less time |
| 1 | server | 19,278 (18,924–19,345) | 17,589 (16,988–17,610) | 7,919 (7,876–8,105) | 2.2 times less time |
| 12 | workstation | 220,566 (220,419–222,430) | 220,608 (220,394–230,623) | 18,092 (18,077–18,430) | 12 times less time |
| 12 | server | 366,213 (364,212–372,223) | 257,889 (256,558–264,078) | 19,971 (19,650–21,299) | 13 times less time |

### Wrong hints

The same 12-thread loop with every scope keeping one small object in an older array, so every scope
escapes and folds. Compared with stock at default settings (no matched row was run for this loop).

| Scope size | GC | stock, ns | scopes, ns | stock, peak MB | scopes, peak MB |
|---|---|--:|--:|--:|--:|
| 100 KB | workstation | 243,357 (242,332–255,885) | 252,321 (251,527–252,833) | 31 | 33 |
| 100 KB | server | 351,569 (350,334–363,313) | 351,660 (348,553–370,495) | 64 (64–65) | 65 (65–66) |

A 100 KB scope that always escapes costs nothing that these runs resolve: the scoped medians are
inside stock's range in both GC modes.

### Microbenchmark notes: the fixed cost of a scope

The campaign also ran the two loops above with 1 KB per scope. Nobody wraps a 1 KB task in a scope;
these loops are not a usage case and not guidance. They are microbenchmarks of what entering,
checking and resetting a scope costs when the work inside it is almost nothing.

**The reset loop at 1 KB.** Nanoseconds per iteration per thread:

| Threads | GC | stock | stock, matched | scopes |
|---|---|--:|--:|--:|
| 1 | workstation | 312 (310–313) | 311 (311–311) | 626 (624–642) |
| 1 | server | 378 (378–382) | 362 (351–366) | 629 (626–632) |
| 12 | workstation | 2,762 (2,758–2,865) | 2,781 (2,761–2,975) | 3,240 (3,234–3,255) |
| 12 | server | 4,431 (4,427–4,447) | 3,211 (3,189–3,227) | 2,764 (2,749–2,772) |

On one thread the scope adds 315 ns per iteration on workstation GC and 267 ns on server GC over the
matched row: the fixed cost of a scope, about 0.3 microseconds. The scopes remove nearly all
collections (133 against 6,744 in the workstation one-thread run), which at this size is worth less
than the fixed cost. On 12 threads the scoped loop takes 17 % more time on workstation GC and 14 %
less on server GC.

A cycles profile of the 12-thread 1 KB loop shows where the fixed cost is:

| Share of cycles | Server GC | Workstation GC |
|---|--:|--:|
| the enter (`EnterArenaScope`) | 17.7 % | 20.0 % |
| the close check (`ArenaCloseCheck::CheckAndExit`) | 19.6 % | 16.4 % |
| the reset (`arena_reset_scope`) | 11.7 % | 13.4 % |
| the rest of the exit (`arena_exit`) | 8.3 % | 9.9 % |
| allocator lock and shared allocation state | 0.2 % | 0.3 % |
| collections | 0.0 % | 0.0 % |
| the benchmark's own timing and delegate calls | 13.0 % | 10.9 % |

It is the scope's own straight-line work, not locks or collections. The one-thread loop was not
profiled.

**Break-even.** Scopes pay off for request-sized work: the 100 KB loop and the ASP.NET rows. The
fixed cost per scope is what the 1 KB loop shows. Between the two, an earlier measurement on the
phase 1 design put the break-even on one thread at about 16 KB per scope and on a loaded 12-core
server at about 4 KB (notes (h)); it has not been repeated on phase 2.

**The always-escaping loop at 1 KB, 12 threads.** Under server GC there is no difference: 5,496
(5,352–5,801) ns with scopes against 5,526 (5,374–5,819) for stock, at 70 against 71 MB. Under
workstation GC the scoped loop takes 14,163 (14,156–14,336) ns against 7,183 (7,166–7,208), at 55
(53–55) against 33 MB peak resident memory. The wrong-hint rule is active in that run: in one
repetition 6.75 of 6.77 million enters were inert and 20,103 scopes opened. Less of the time is
spent in collections with scopes on (45 % against 72 %), and cycles per iteration grow about twice
as much as instructions (4.4 times against 2.3 times), which is waiting rather than work.

Note on the mechanism, as read in notes (t) and not confirmed by a lock profile: under workstation GC
each of the remaining folds, and the region the thread's next scope then takes, runs under the one
allocation lock that every thread needs to refill its allocation context, so a high rate of folds of
tiny scopes serialises the 12 threads. Server GC has a lock and a free-region list per heap. Committed
memory grows with that region turnover, because workstation GC keeps freed regions committed. The
owner decided not to pursue it (12 December): the loop measures fixed costs, not a placement the
design has to serve.

### Unused means free

**The switch off.** Across the 18 rows that have both, the branch with the switch off is within 4 %
of stock by median in every row, and the two ranges overlap in 15 of them. The three that do not
are all 100 KB loops and go both ways: server 12 threads 1.1 % faster than stock, workstation 1 thread
3.8 % faster, workstation 12 threads 2.8 % slower. On the request rows at 256 in flight: server
23,948 (23,347–24,312) against stock 23,634 (23,577–23,870); workstation 14,172 (13,568–14,253)
against 13,649 (13,542–13,972).

A fixed allocation program run on the branch with the switch off and on stock gives identical
collection counts per generation (`ArenaOffSame.sh`, 3 of 3; notes (t)).

**The switch on, no scope opened.** The ranges of requests per second, pause share and p99 overlap
stock's: server 23,671 (22,950–23,829) requests per second, workstation 13,687 (13,580–13,895). Instructions per request are
higher, by 4.0 % on server GC (1,159,928 against 1,114,993) and 2.8 % on workstation GC (1,260,331
against 1,226,249); cycles per request by 0.9 % and 0.7 %. The escape-recording barrier flavour is
installed whenever the switch is on.

**The API.** Calling `ArenaScope.Open()` and `Dispose()` instead of the raw enter and exit costs 109
to 166 more instructions per scope in six of the eight loop rows (1 KB at 1 and 12 threads, 100 KB at
1 thread, both GC modes). The two 100 KB 12-thread rows give −141 and +740, where one configuration's
own repetitions differ by up to 636. In time it is not measurable: 659 against 669 ns on the server
1 KB one-thread loop, 662 against 650 ns on workstation, and overlapping ranges of requests per
second on every request row.

**Not free in one microbenchmark.** A 1,000-element reference-array copy with the switch off took
144 ns on stock and between 166 and 239 ns on builds of the branch. Two builds that differ only in
per-thread counters in the GC measured 228 to 232 and 176 to 177 ns, so the figure moves with code
layout; it was not investigated further (notes (t)). A single reference store measured 3.7 ns on the
branch against 3.9 ns on stock.

## Verification

### Tests

The tests are ordinary tests of the repository's `GC` tree, in `src/tests/GC/Arena` (41 test
projects). The [README](../../../src/tests/GC/Arena/README.md) lists what each proves. Most rules in
this document have a test that was shown to fail on a build without the rule; where that was done,
the notes section of the rule records it.

### The acceptance campaign

`src/tests/GC/Arena/verify/acceptance.sh` runs one table for a commit and its Release and Checked
builds:

- every arena test under workstation and server GC, with background GC off and on, on Release and
  Checked; every Checked row again with `DOTNET_HeapVerify=1`;
- the store catalogue in both directions, and the outside direction with the barrier copy off;
- three rounds of `ArenaReuse`, `ArenaEscape` and `ArenaCloseCheck` under `DOTNET_GCStress=0xC`
  (safety only: no fatal, the oracle clean, contents intact);
- the repository `GC` test tree in six configurations (scopes off, on, and on with background GC;
  workstation and server GC) and the `JIT` tree in two (scopes off and on), compared test by test
  with a baseline recorded on upstream `6d574553e55`.

**Final result, on `8877dae3d02`** (12 December 2026):

- 539 rows: 502 pass, 12 not applicable, 25 fail.
- The 25 failures are two test expectations, not product behaviour. Twelve `ArenaFoldCharge` rows
  failed, and failed again when each was run alone (24 rows): the test assumed a 48 KB fold is charged
  about 48 KB, which stopped being true when 128 KB commit chunks were withdrawn. One
  `ArenaFoldAtGcServer` row (Release, server GC, background GC on) failed and passed when run alone:
  a background GC had started inside the test's empty scope and spilled it.
- Both tests were corrected, with no change to product code, and the rows of both were run again on
  the same runtime: 64 of 64 pass.
- The 12 rows that are not applicable are `ArenaFullGcNotify` with background GC on. Full-GC
  notification is not supported with concurrent GC in stock .NET; the test's scopes-off control child
  times out in the same way.
- Test trees: no regression. `GC` tree under workstation GC: 112 tests, 112 pass, with scopes off,
  on, and on with background GC. `GC` tree under server GC: 111 of 112 in all three; the one failure,
  `GC/API/GC/GetConfigurationVariables`, asserts in the same way on the upstream Checked build
  (notes (s)). `JIT` tree: 3,907 tests, 3,751 pass, the same set as the baseline, with scopes off and
  on.

So that campaign is green as the sum of the full run and the re-run of two corrected tests. It was
trimmed afterwards by removing rows that repeated others (notes (t)).

**After the cleanup** (13 December 2026, notes (v)): the trimmed campaign, with the rows of one new
project, ran in full on the cleanup branch at `5e03bd2b3c1`: 452 rows, 448 pass, 4 not applicable
(full-GC notification with background GC on), none fail. Test trees: `GC` tree, 153 tests, all pass
under workstation GC and 152 under server GC (the same known stock failure), with no regression in
any of the six configurations; `JIT` tree, 3,907 tests, 3,751 pass, no regression. Two code commits
came after that run (one reverts a removal, one adds a version test) and were not run through a full
campaign; a focused run on the final cleanup commit `57612b33a23` passed 187 of 187 rows.

### Compatibility and reviewable surface

- **No breaking change is known.** The type is new and the feature is off by default.
- **Size.** 47 product files change under `src/coreclr` and `src/libraries`.
- **Version skew with a standalone GC.** The GC interface's minor version goes from 10 to 14. The EE
  tests it before it calls an arena method or touches the arena fields of the write-barrier
  parameters, so a standalone GC built before the arena interface runs with scopes off and the
  stock barrier. No test covers this: it needs an older GC library loaded under this EE
  (notes (v)).
- **Poison mode** (`GCArenaPoisonReset`, Checked and Debug builds only) adds a hook in the PAL's
  SIGSEGV handler and a field in the write-barrier parameters. It is kept by decision, as a detector
  for use after reset.

### Reviews

The code was written with AI coding agents. Two independent reviews, by AI reviewers of a different
model family than the one that wrote the code, read it (notes (n), (s)). The first found
one confirmed defect (the arena pass at a provisional-mode full GC ran on every heap's GC thread
without a join; fixed, test `ArenaPmFullGc`) and one in the no-GC-region path (fixed, test
`ArenaNoGcRegion`). The second found three (a fold's deferred decommit missing from its charge; the
ownership token repeating when a managed thread id is reused; a counter keyed on a collection index),
all fixed.

## Corrections to earlier statements

- **The earlier headline is withdrawn.** The first published version of this work (fork branch
  `arena-scopes`) led with 38,231 requests per second, 2.6 % paused and 192 MB for scopes against
  23,569, 23.2 % and 237 MB for server GC. That compared scopes on workstation GC with stock on
  server GC, and stock at its default gen0 budget. It is not a like-for-like comparison. The figures
  in this document compare the same GC mode on both sides, with stock's gen0 budget matched on
  memory.
- **The machine has 6 cores and 12 hardware threads.** Earlier notes that say "8 cores" refer to the
  8 logical CPUs the server process was pinned to.
- **Phase 1 had a heap-verification bug.** With `DOTNET_HeapVerify=1`, the gen0 span a thread takes
  back after a scope was put back into a context that heap verification had filled with the
  free-object pattern, and only its header was cleared. Checked builds asserted; Release builds
  handed out objects that were not zeroed. It does not occur with heap verification off or with
  scopes off. It is in the published phase 1 commit and is fixed in phase 2 (notes (r)).
- **Background GC.** Phase 1, and the earlier text of this document, forced background GC off when
  scopes were enabled. Phase 2 supports it. The description string of the `GCArenaScopes` switch in
  the published phase 2 commit still says background GC is off; that text is corrected on the working
  branch.
- **Async numbers.** Earlier versions of this document quoted measurements of the "flow" prototype
  (a scope carried across `await`). That is a different design and is not in this branch; the numbers
  have been removed. The async numbers here are the await-first rows above.
- **The wrong-hint rule.** Earlier text said a scope that spans a collection counts as a fold. Since
  12 December it does not.
- **The reset budget.** Earlier text proposed 4 times the gen0 budget. That was measured and
  rejected; the rule is the fixed 1 GB backstop described above.
- **The plan-phase assert is not a stock defect.** A published version of this document said that a
  rare Checked assert (`size (xl) > 0`) was a defect in stock .NET, reproduced on upstream, and was
  being reported upstream. That was wrong. A memory sweep of the test machine found a faulty memory
  cell with the identical one-bit signature; the three crash dumps, two on this change and one on
  upstream, came from that hardware fault. Nothing is reported upstream.

## Known limitations and open items

- **A scope has a fixed cost,** about 0.3 microseconds on one thread, so it is for request-sized
  work. The microbenchmark notes give the 1 KB figures, including a 12-thread always-escaping loop
  that is 2 times slower under workstation GC and was not pursued.
- **Collection-forced folds are not bounded by the wrong-hint rule.** A thread whose scopes always
  outlive a collection pays a fold per scope (6 to 9 % on the loop above). This falls short of P2
  and is accepted by the owner's decision.
- **The switch on with no scope opened** costs 2.8 to 4.0 % more instructions per request, and one
  reference-copy microbenchmark is slower than stock with the switch off. Both fall short of P3; in
  requests per second neither is resolved.
- **The fold charge** counts a kept committed tail (about 78 KB for a 48 KB fold).
- **A rare Checked assert in the plan phase (`size (xl) > 0`, under `find_next_marked`) was a
  faulty memory cell on the test machine.** It was seen rarely in a server-GC heap-count stress
  test: 2 aborts in 237 runs of the final build with scopes on, none in 81 with scopes off, and 1 in
  71 on upstream `6d574553e55`. All three dumps show one bit cleared in an object's method-table
  word, at the same offset within a page. A memory sweep of the machine then reproduced exactly that
  one-bit signature in one faulty cell. It is not a software defect, in this change or in .NET, and
  nothing is reported upstream (notes (t)).
- **GC stress.** The three stress rounds assert safety only. The repository's long GC stress runs
  have not been done.
- **The acceptance campaign.** The last two code commits of the cleanup have had a focused run,
  not a full campaign.
- **Unexplained variation.** The number of scopes that collections catch open in one server test
  varied by a factor of 2.5 between runs of the same build (418, 615 and 1,062; notes (g)).
- **Platforms.** Linux x64 only. ARM64 would need a barrier flavour with escape recording and the
  region-shift patching; fold publication is already ordered correctly for it (notes (m)).
- **Conservative scanning and the interpreter.** Scopes are inert under conservative stack scanning;
  a close with an interpreter frame on the thread folds.
- **Unsafe code.** The two rules under "What is outside the contract". The programs that demonstrate
  both breaks are not on this branch; a claim of safety for unsafe code would need them back as tests.
- **`await` inside a scope** is safe but folds. Store-and-restore is future work.
- **No public API.** The entry point is internal; tests and benchmarks reach it by reflection.
- **Full-GC notification** for a program that allocates mostly inside scopes: the approach check
  runs ahead of the arena branch (test `ArenaFullGcNotify`), but a reset charges nothing, so the
  notification can come later than for the same program without scopes (notes (b)).
- **Measurement.** One machine, with the load generator on the same machine, under WSL2. Three
  repetitions per row.
- **The test machine has an intermittent memory fault.** All measurements and test runs in this
  document come from a machine later found to have one faulty memory cell (the item above). A fault
  of this kind shows in correctness tests as rare spurious failures, not as false passes. The
  benchmark medians repeated across sessions: the four scoped request rows at 256 in flight, run
  again in a second session, were within 1.1 % of the first. The headline benchmark will be repeated
  on sound hardware.

## Alternatives considered

- **JIT escape analysis and object stack allocation.** The JIT removes a heap allocation when it
  can prove at compile time that the object never leaves its method. A scope covers what that proof
  cannot reach: whole call trees, library code, and objects whose lifetime is known only at run
  time, where the reset decision is made at the close from what the program actually did. The two
  compose. An object the JIT allocates on the stack never reaches a scope, and a scope whose
  objects were all stack-allocated closes empty (the tests pass their control objects to a method
  that is not inlined for this reason, notes (g)). The two were not compared by measurement.
- **A larger gen0 budget.** This is the "stock, matched" configuration in the measurements: stock
  tuned to the scoped run's peak memory.
- **Object pooling.** It needs code changes per type, has a manual lifetime that the runtime does not
  check, and does not cover allocations inside libraries. It was not measured here.
- **A region per request without escape tracking.** The prototype had such an unchecked mode and
  removed it (notes (c)): a missed escape there is a use after free.
- **Carrying a scope across `await`**, and **scopes that keep working during a background GC**:
  future work, below.

## Questions for the runtime team

1. Would the GC take a reset-or-fold hint of this kind in principle?
2. Is folding every open scope at every collection acceptable as the permanent rule? It keeps the
   collector stock and gives up resets for scopes that span a collection.
3. With the switch on, code that opens no scope still pays the escape test in the write barrier.
   Is a flavour installed by a switch acceptable, or must it be armed on demand?
4. The close check walks the closing thread's stack with the GC's callback outside a collection. Can
   the VM keep that contract?
5. Across `await` the prototype folds. Is carrying a scope across a suspension wanted?
6. API: name, namespace, a size hint, a way to observe "reset or folded"?
7. Scopes stand aside during a background GC. Keeping them working would change background GC
   marking (a combined barrier; the concurrent mark skips scope regions). Is that acceptable?
8. Which other platforms and configurations would be required first?

## Future work

Neither item is built, measured or reviewed.

### Scopes that keep working during a background GC

Today every open scope folds at a background GC's start and no scope opens until it ends. There are
two reasons: the background GC installs the write-watch barrier flavour, which records no escapes,
and its concurrent mark could trace into a region that a close is resetting. A design that would
remove this fallback:

1. a combined barrier flavour, escape recording and write watch together, installed for the
   background GC's duration;
2. the concurrent mark skips pointers into scope regions. They are private to one thread and are
   gen0, which a background GC does not collect;
3. the background GC's final mark, which runs with the EE suspended and rescans stacks, traces the
   open scopes and then clears the mark bits for their ranges;
4. foreground ephemeral GCs during a background GC still fold every open scope, as every blocking
   collection does today.

**Expected gain:** bounded by the share of time a background GC is running. It has not been
measured. In the server web benchmark the scoped runs recorded 0 to 2 background GCs per 20 s
measured window, a lower bound on the count.

**Risk:** it changes background GC marking, the most safety-critical path in the collector. Today
the concurrent mark and sweep are stock code and never see an arena object; this design gives that
up. It would need its own deliberate-violation tests, like the ones for the current rules, and its
own review.

### Store and restore across `await`

Carrying a scope's regions across a suspension and restoring them on the resuming thread, so that a
scope around an `await` can reset. See "Ownership and `await`".

## Where each headline number comes from

All rows are in the final campaign's table (`artifacts/arena/final/table.md` of the measurement
checkout, with one JSON file per run under `runs/`; not committed). Row names are as in that table.

| Number in this document | Source |
|---|---|
| 38,194 against 27,131 requests/s (+41 %) | `svr-bgc-heavy-c256-on` against `svr-bgc-heavy-c256-stock-gen0`, column req/s |
| paused 0.9 % against 14.7 % | the same rows, column pause share (0.913, 14.74) |
| p99 14.0 against 20.3 ms | the same rows, column p99 (14.01, 20.27) |
| 236 against 230 MB | the same rows, column peak RSS |
| workstation 2.2 times (38,144 against 17,325) | `wks-bgc-heavy-c256-on` against `wks-bgc-heavy-c256-stock-gen0x8` |
| workstation, await first, 2.5 times (30,823 against 12,255) | `wks-bgc-late-c256-on` against `wks-bgc-late-c256-stock-gen0x8` |
| await first, server, +31 % (31,070 against 23,726) | `svr-bgc-late-c256-on` against `svr-bgc-late-c256-stock-gen0x64` |
| await first, server, +14 % (15,839 against 13,935) | `svr-bgc-late-c64-on` against `svr-bgc-late-c64-stock-gen0` |
| fixed cost per scope: 626 against 311 ns and 629 against 362 ns (315 and 267 ns more) | `wks-bgc-reset-b1024-t1-on` and `svr-bgc-reset-b1024-t1-on`, each against its `-stock-gen0` row, column ns/iter/thread |
| about 145 KB allocated per request (148,700 bytes; 149,250 with the await first) | the per-run JSON files of the request rows, field `bytesPerRequest` of the server section: the process's allocated bytes over the requests served, 148,688 to 148,721 in the 77 runs of the heavy rows and 149,240 to 149,266 in the 66 runs of the await-first rows |
| 100 KB loop, 1.5 to 13 times less time | `*-reset-b102400-t1-on` and `-t12-on`, each against its `-stock-gen0` row |
| profile shares of the 1 KB loop | the table's profile sections `loop-svr-bgc-reset-b1024-t12-cycles` and `loop-wks-bgc-reset-b1024-t12-cycles`, top symbols |
| always-escaping 1 KB microbenchmark, 14,163 against 7,183 ns, 55 against 33 MB, 45 % against 72 % paused, cycles 4.4 times and instructions 2.3 times | `wks-bgc-wronghint-b1024-t12-on` against `-stock` (columns ns/iter/thread, peak RSS, pause share, cycles/iter, instr/iter); the inert-enter count is in that row's first per-run JSON; the reading of the mechanism is notes (t) |
| 100 KB wrong hints | `wks-bgc-wronghint-b102400-t12-*`, `svr-bgc-wronghint-b102400-t12-*` |
| switch off and unused figures | rows `-off`, `-off-scoped`, `-on-unscoped` against `-stock` |
| API cost, 109 to 166 instructions | rows `-on-open` against `-on-rerun`, column instr/iter |
| probe figures for stock with more memory | the campaign's probe log (single runs) |
| wrong-hint rule cost, 6 to 9 % | notes (t), the table under "The owner's rule" |
| acceptance counts | the campaign's output for `8877dae3d02` and its re-run; notes (r) to (t) |
| every other number | the notes section cited next to it |
