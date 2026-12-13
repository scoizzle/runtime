# Arena scopes: scope-bounded allocation the GC can reset

**Status:** experimental prototype, off by default, Linux x64 with regions only. It is written up here
to support a design discussion with the runtime team, not as a change that is ready to merge.

**Where the code is:** fork `github.com/scoizzle/runtime`, branch `arena-scopes-min`, on upstream base
`6d574553e55`. Phase 1 is commit `a942be7812e`, phase 2 is `d87eb5c7d37`. The commits after it are
a cleanup of phase 2 (notes (v)) and documentation. This document describes phase 2 with that
cleanup.

**Where the numbers come from:** two measurement campaigns. The first, of 12 December 2026 (runtime
build `8877dae3d02`, whose product code is identical to the published phase 2), gives the loops, the
await-first rows, the unused-means-free figures and the microbenchmarks. The second, of 13 December
2026 (runtime build `57612b33a23`, the published product code after the cleanup), gives the request
shapes, and its figures replace the first campaign's for the heavy request. Other numbers name their
record. Design findings cite the section of the design record,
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

Scopes are compared with two baselines, both stock .NET in the same GC mode.

**Out of the box:** stock .NET at its default GC settings. **Tuned:** stock .NET with its gen0
budget (`DOTNET_GCgen0size`, the only setting changed) set per row to the power-of-two size whose
peak memory is closest to the scoped run, taking stock's better result where two tie. It answers
"just give the GC more memory"; it is not set by default and has to be chosen per workload. That
setting is the smallest gen0 budget; the largest stayed at its default, so the budget was not fixed.
The tuned rows are being rerun with a fixed budget (smallest = largest), and the figures will be
updated.

The tables below are medians; ranges are across 64 and 256 requests in flight, and the rows are in
"Realistic request shapes". Heavy is a synthetic endpoint.

**Requests per second with scopes, change**

Workstation GC:

| Request, KB | req/s vs out of the box | req/s vs tuned |
|---|--:|--:|
| Heavy, 145 | +146 to +168 % | +101 to +126 % |
| JSON API, 52 | +30 to +32 % | +16 to +24 % |
| Ingest, 21 | +14 to +26 % | −2 to +3 % |
| Fortunes, 11 | +10 to +15 % | −1.5 to −2 % |

Server GC:

| Request, KB | req/s vs out of the box | req/s vs tuned |
|---|--:|--:|
| Heavy, 145 | +46 to +64 % | +32 to +43 % |
| JSON API, 52 | +10 % | +0 to +2 % |
| Ingest, 21 | +3 to +5 % | +0 to +1 % |
| Fortunes, 11 | +1 to +30 % | −3 to −4 % |

**Time paused, %**

Workstation GC:

| Request, KB | out of the box, % | tuned, % | scopes, % |
|---|--:|--:|--:|
| Heavy, 145 | 46–47 | 38–41 | 1.6–2.4 |
| JSON API, 52 | 22–27 | 14–19 | 1.6–2.2 |
| Ingest, 21 | 16–27 | 2.6–9.1 | 1.9–3.3 |
| Fortunes, 11 | 17–36 | 2.6–5.3 | 2.7–4.9 |

Server GC:

| Request, KB | out of the box, % | tuned, % | scopes, % |
|---|--:|--:|--:|
| Heavy, 145 | 20 | 10–14 | 0.6–0.8 |
| JSON API, 52 | 9–13 | 2.7–4.5 | 0.9–1.2 |
| Ingest, 21 | 5.5–11 | 2.9–4.2 | 1.4–1.8 |
| Fortunes, 11 | 12–27 | 2.8–5.3 | 4.0–7.7 |

**Peak memory, MB (resident / committed)**

Workstation GC:

| Request KB, in flight | out of the box, MB | tuned, MB | scopes, MB |
|---|--:|--:|--:|
| Heavy 145, 64 | 173 / 167 | 172 / 166 | 174 / 165 |
| Heavy 145, 256 | 180 / 175 | 183 / 177 | 177 / 168 |
| JSON API 52, 64 | 176 / 176 | 177 / 176 | 177 / 173 |
| JSON API 52, 256 | 197 / 206 | 198 / 205 | 196 / 200 |
| Ingest 21, 64 | 167 / 158 | 196 / 186 | 195 / 174 |
| Ingest 21, 256 | 173 / 163 | 187 / 178 | 197 / 178 |
| Fortunes 11, 64 | 160 / 155 | 187 / 181 | 198 / 173 |
| Fortunes 11, 256 | 165 / 160 | 194 / 189 | 200 / 183 |

Server GC:

| Request KB, in flight | out of the box, MB | tuned, MB | scopes, MB |
|---|--:|--:|--:|
| Heavy 145, 64 | 220 / 212 | 227 / 220 | 219 / 197 |
| Heavy 145, 256 | 237 / 228 | 231 / 223 | 210 / 193 |
| JSON API 52, 64 | 194 / 192 | 201 / 199 | 209 / 194 |
| JSON API 52, 256 | 212 / 218 | 291 / 296 | 250 / 239 |
| Ingest 21, 64 | 185 / 174 | 196 / 187 | 208 / 184 |
| Ingest 21, 256 | 192 / 178 | 205 / 195 | 216 / 194 |
| Fortunes 11, 64 | 156 / 150 | 189 / 182 | 186 / 168 |
| Fortunes 11, 256 | 181 / 174 | 196 / 189 | 188 / 173 |

- **Against out of the box, scopes are ahead in every row,** by 1 to 168 %. On the small shapes part
  of that is memory, as the memory tables show: scopes run with 7 to 38 MB more peak resident memory
  than out of the box on fortunes, 23 to 28 MB on ingest, and 15 and 38 MB on the JSON API page
  under server GC. The tuned column is the like-for-like comparison.
- **Against tuned, the benefit that is not just memory scales with what a request allocates:** large
  for allocation-heavy request work, 16 to 24 % for a typical JSON API under workstation GC, and
  none at about 20 KB per request and below.
- **Time paused is lower with scopes than out of the box in every row, and lower than tuned in 13 of
  the 16.** On the heavy request under server GC at 256 in flight: 0.8 % paused with scopes, 14.2 %
  tuned, 19.9 % out of the box; p99 13.7, 22.2 and 26.2 ms; peak resident memory 210, 231 and
  237 MB.
- **The fortunes request is slower with scopes than tuned,** by 1.5 to 4 %, with a worse p99 and, in
  three of its four rows, more time paused. An investigation attributes about 1 % to the scope's
  fixed cost and, under server GC, the rest to a defect in how scopes are charged to an adaptive
  gen0 budget, which a fixed budget does not show ("The tuned budget was not fixed"). The rows are
  being rerun.
- **With an `await` before the scoped work** (first campaign, heavy request, 256 in flight, against
  tuned): server GC +31 %, workstation GC 2.5 times.

Scopes are meant for request-sized work that allocates a lot, and that is where they pay: the heavy
and JSON rows above, and a loop of 100 KB scopes (1.5 to 13 times less time per iteration than
tuned stock). What a scope costs:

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
- **Builds:** Release. Stock is upstream `6d574553e55`. The branch build is `8877dae3d02` in the
  first campaign and `57612b33a23` in the second.
- **GC modes:** workstation and server GC, each with background GC on (the default).
- **Configurations:** *out of the box* (stock at its default settings); *tuned (memory-matched)*
  (stock with the gen0 budget, a power of two from 4 to 512 MB per heap, whose peak resident memory
  was closest to the scoped run of the same row; set with `DOTNET_GCgen0size`, which is the
  smallest gen0 budget, and nothing else; see "The tuned budget was not fixed" under "Realistic
  request shapes"); *off* (the branch with the switch off); *scopes* (the branch with the
  switch on and the scoped endpoint or loop). "Stock" alone names the unmodified runtime.
- **The two baselines.** Out of the box is what services run today. Tuned is chosen per row with
  hindsight, after the scoped run's memory is known; where two budgets tie or nearly tie on memory,
  the one that is better for stock is used. It answers "just give the GC more memory". A gen0
  budget is not set by default and has to be chosen per workload.
- **Runs:** 3 repetitions of each row, interleaved; ASP.NET runs are 10 s of warm-up and 20 s
  measured, loops 8 s. Every run had the machine to itself. 240 runs in the first session and 99
  supplementary ones; none excluded. The script is `src/tests/GC/Arena/aspnet/measure/final.py` on
  the measurement branch.
- **Figures:** median, with the minimum and maximum of the repetitions in brackets.
- **The second campaign** ("Realistic request shapes") used the same harness, pinning and run
  lengths: 281 runs in one session, 3 repetitions of the heavy rows and 4 of the others, with more
  (up to 6) for a row that had an odd repetition. No run is removed.
- **Tuned budgets that matched poorly (first campaign).** For three rows the probed budget did not
  bring stock to the scoped run's memory, and a supplementary stock row was added. Workstation GC at 256 in flight:
  the probe chose 4 MB, which behaves like the default; 8 MB gives the same peak memory and is
  faster, so it is the fairer row. Server GC, await-first shape at 256 in flight: the probe chose
  32 MB (193 MB peak against the scoped run's 244 MB); 64 MB gives 232 MB. These rows are marked
  "8 MB" and "64 MB" below.

The tuned comparison answers "at the same memory". Stock can also be given more memory. In the
single 10 s probe runs at 256 in flight, stock server GC with a 128 MB gen0 budget per heap reached
29,500 requests per second at 302 MB (the scoped probe run: 38,255 at 226 MB), and stock workstation
GC with 32 MB reached 24,012 at 196 MB (scoped: 38,191 at 175 MB). Memory figures in this document
are in units of 2^20 bytes.

### Realistic request shapes

Second campaign, 13 December 2026: stock `6d574553e55` against the published product code
`57612b33a23`, in one session. The question is how much of a real service looks like the 145 KB
endpoint the first campaign used, which is synthetic. Four shapes, each as an unscoped endpoint and a
twin whose synchronous work runs inside one scope and which writes its response after the scope has
closed:

- **heavy:** builds an order of small objects, touches every line and writes a summary of about 200
  bytes. 145.2 KB allocated per request.
- **JSON API page:** a page of 50 to 100 orders serialised with System.Text.Json. 52.3 KB.
- **ingest POST:** a 4 KB JSON body read from the socket, then parsed, validated, priced and
  answered. 20.9 KB.
- **fortunes:** the TechEmpower fortunes shape. 10.9 KB.

"Bytes/request" is the process's allocated bytes over the requests served. Memory is in units of
2^20 bytes, KB in units of 1,024.

**Out of the box:** stock .NET at its default GC settings. **Tuned:** stock .NET with its gen0
budget (`DOTNET_GCgen0size`, the only setting changed) set per row to the power-of-two size whose
peak memory is closest to the scoped run, taking stock's better result where two tie. It answers
"just give the GC more memory"; it is not set by default and has to be chosen per workload. That
setting is the smallest gen0 budget; the largest stayed at its default, so the budget was not fixed.
The tuned rows are being rerun with a fixed budget (smallest = largest), and the figures will be
updated.

| Row | Configuration | n | Requests/s | Paused % | p99 ms | Peak resident MB | Peak committed MB | Bytes/request |
|---|---|--:|--:|--:|--:|--:|--:|--:|
| Workstation, heavy, 64 in flight | out of the box | 3 | 13,399 (12,562–13,438) | 46.43 (46.18–46.73) | 14.17 (14.04–16.05) | 173 (173–176) | 167 (166–170) | 148,716 (148,715–148,718) |
|  | tuned (8 MB) | 3 | 16,354 (15,882–16,702) | 38.32 (37.67–38.70) | 10.52 (10.37–11.09) | 172 (172–174) | 166 (166–167) | 148,714 (148,713–148,714) |
|  | scopes | 3 | 32,951 (32,059–33,096) | 1.60 (1.60–1.63) | 5.62 (5.50–5.93) | 174 (173–176) | 165 (164–167) | 148,703 (148,703–148,703) |
| Workstation, heavy, 256 in flight | out of the box | 3 | 13,554 (13,414–13,785) | 47.28 (47.07–47.55) | 45.19 (42.85–49.38) | 180 (180–182) | 175 (174–175) | 148,717 (148,717–148,718) |
|  | stock, 4 MB (closest in memory, not used as tuned) | 3 | 13,838 (13,482–13,912) | 47.20 (46.78–47.31) | 43.81 (42.69–44.26) | 180 (179–181) | 174 (174–175) | 148,715 (148,714–148,715) |
|  | tuned (8 MB) | 3 | 16,048 (16,002–16,416) | 41.26 (40.56–41.82) | 40.54 (37.31–41.35) | 183 (183–184) | 177 (176–177) | 148,711 (148,711–148,713) |
|  | scopes | 3 | 36,262 (36,083–36,642) | 2.35 (2.30–2.36) | 15.06 (14.90–15.12) | 177 (174–182) | 168 (165–169) | 148,703 (148,702–148,703) |
| Workstation, JSON API page, 64 in flight | out of the box | 4 | 13,122 (12,946–13,354) | 22.06 (21.33–22.37) | 12.20 (11.38–12.99) | 176 (176–177) | 176 (175–178) | 53,597 (53,596–53,602) |
|  | tuned (8 MB) | 4 | 14,649 (14,521–14,722) | 13.87 (13.72–14.24) | 11.30 (10.99–11.76) | 177 (176–178) | 176 (175–177) | 53,598 (53,596–53,603) |
|  | stock, 4 MB (ties on memory, not used as tuned) | 4 | 13,177 (13,092–13,257) | 21.91 (21.76–22.25) | 11.98 (11.54–12.35) | 177 (176–178) | 177 (176–178) | 53,598 (53,597–53,603) |
|  | scopes | 4 | 17,039 (16,022–17,171) | 1.55 (1.52–1.74) | 9.52 (9.38–11.07) | 177 (174–179) | 173 (171–173) | 53,603 (53,598–53,606) |
| Workstation, JSON API page, 256 in flight | out of the box | 4 | 13,018 (12,942–13,092) | 26.89 (26.73–27.30) | 39.69 (39.14–41.09) | 197 (195–198) | 206 (200–206) | 53,604 (53,602–53,610) |
|  | tuned (8 MB) | 4 | 13,824 (13,070–14,342) | 18.93 (18.55–19.30) | 41.10 (38.10–58.39) | 198 (198–200) | 205 (203–205) | 53,604 (53,597–53,607) |
|  | scopes | 4 | 17,179 (17,037–17,296) | 2.18 (2.12–2.19) | 32.47 (32.16–33.23) | 196 (191–197) | 200 (194–202) | 53,604 (53,604–53,606) |
| Workstation, ingest POST, 64 in flight | out of the box | 4 | 27,978 (27,170–28,399) | 16.35 (16.06–17.05) | 6.29 (6.18–6.70) | 167 (165–167) | 158 (156–158) | 21,364 (21,364–21,364) |
|  | tuned (32 MB) | 4 | 32,491 (32,373–32,930) | 2.55 (2.53–2.67) | 4.94 (4.79–5.13) | 196 (195–196) | 186 (186–186) | 21,361 (21,360–21,361) |
|  | scopes | 4 | 31,773 (29,818–32,285) | 1.85 (1.77–1.90) | 5.23 (5.10–6.37) | 195 (194–197) | 174 (170–178) | 21,360 (21,360–21,360) |
| Workstation, ingest POST, 256 in flight | out of the box | 4 | 28,657 (28,281–29,249) | 27.18 (26.71–27.62) | 18.77 (18.14–20.19) | 173 (173–174) | 163 (163–165) | 21,362 (21,362–21,363) |
|  | tuned (16 MB) | 4 | 34,945 (33,893–35,298) | 9.07 (8.86–9.38) | 15.47 (15.17–18.35) | 187 (186–191) | 178 (177–180) | 21,360 (21,360–21,360) |
|  | scopes | 4 | 36,048 (35,631–36,245) | 3.31 (2.94–3.54) | 15.01 (14.78–15.29) | 197 (193–200) | 178 (177–181) | 21,359 (21,359–21,360) |
| Workstation, fortunes, 64 in flight | out of the box | 4 | 68,784 (68,240–69,350) | 17.27 (16.77–17.46) | 2.51 (2.50–2.58) | 160 (160–161) | 155 (155–155) | 11,170 (11,170–11,171) |
|  | tuned (32 MB) | 4 | 80,789 (79,607–81,573) | 2.64 (2.63–2.68) | 2.19 (2.12–2.23) | 187 (185–187) | 181 (181–181) | 11,168 (11,168–11,168) |
|  | scopes | 4 | 79,328 (78,148–80,099) | 2.71 (2.58–2.77) | 2.34 (2.25–2.36) | 198 (196–201) | 173 (169–177) | 11,168 (11,168–11,168) |
| Workstation, fortunes, 256 in flight | out of the box | 4 | 78,875 (77,040–79,225) | 35.52 (35.01–36.00) | 6.68 (6.62–6.85) | 165 (164–166) | 160 (159–160) | 11,170 (11,170–11,170) |
|  | tuned (32 MB) | 4 | 88,172 (87,061–89,208) | 5.25 (5.14–5.32) | 6.08 (5.99–6.21) | 194 (194–196) | 189 (189–189) | 11,168 (11,168–11,168) |
|  | scopes | 4 | 86,875 (81,498–87,376) | 4.86 (4.70–4.92) | 6.47 (6.28–7.96) | 200 (194–204) | 183 (174–184) | 11,168 (11,168–11,168) |
| Server, heavy, 64 in flight | out of the box | 6 | 22,453 (22,157–23,319) | 19.66 (18.88–20.36) | 8.90 (8.19–9.53) | 220 (193–223) | 212 (185–216) | 148,706 (148,705–148,707) |
|  | tuned (64 MB) | 3 | 24,895 (24,514–25,387) | 10.40 (10.38–13.04) | 7.76 (7.72–8.13) | 227 (227–228) | 220 (220–221) | 148,704 (148,704–148,704) |
|  | scopes | 3 | 32,890 (32,865–33,079) | 0.559 (0.507–0.561) | 5.68 (5.49–5.80) | 219 (214–222) | 197 (194–199) | 148,703 (148,703–148,703) |
| Server, heavy, 256 in flight | out of the box | 3 | 22,745 (22,578–22,985) | 19.94 (19.80–22.95) | 26.17 (25.45–27.20) | 237 (233–246) | 228 (226–234) | 148,704 (148,704–148,705) |
|  | tuned (64 MB) | 3 | 26,099 (25,052–26,256) | 14.15 (13.90–14.88) | 22.15 (21.24–23.50) | 231 (230–232) | 223 (223–223) | 148,704 (148,703–148,704) |
|  | scopes | 3 | 37,340 (37,041–37,363) | 0.793 (0.782–0.803) | 13.73 (13.67–14.37) | 210 (207–221) | 193 (191–193) | 148,703 (148,702–148,703) |
| Server, JSON API page, 64 in flight | out of the box | 4 | 15,328 (15,312–15,454) | 9.19 (9.04–9.37) | 11.09 (10.90–11.19) | 194 (192–196) | 192 (186–194) | 53,603 (53,601–53,604) |
|  | tuned (32 MB) | 4 | 16,476 (16,434–16,992) | 4.46 (4.37–4.71) | 9.87 (9.16–9.92) | 201 (200–203) | 199 (199–200) | 53,601 (53,599–53,604) |
|  | scopes | 4 | 16,821 (16,505–17,387) | 0.948 (0.861–1.34) | 9.83 (9.16–10.16) | 209 (199–216) | 194 (190–198) | 53,601 (53,594–53,604) |
| Server, JSON API page, 256 in flight | out of the box | 4 | 15,807 (15,716–15,977) | 13.24 (12.31–13.42) | 35.33 (34.57–35.67) | 212 (207–215) | 218 (209–220) | 53,606 (53,605–53,608) |
|  | tuned (64 MB) | 6 | 17,378 (16,783–17,534) | 2.66 (1.43–4.25) | 32.50 (31.81–33.31) | 291 (254–328) | 296 (259–334) | 53,609 (53,604–53,628) |
|  | scopes | 6 | 17,444 (17,044–17,570) | 1.23 (0.742–1.61) | 32.53 (30.94–34.99) | 250 (245–256) | 239 (233–245) | 53,605 (53,603–53,611) |
| Server, ingest POST, 64 in flight | out of the box | 4 | 31,385 (28,563–31,886) | 5.45 (4.95–7.02) | 5.40 (5.22–6.78) | 185 (177–201) | 174 (166–187) | 21,361 (21,361–21,361) |
|  | tuned (32 MB) | 4 | 32,117 (31,924–32,189) | 2.91 (2.77–3.03) | 5.07 (4.95–5.12) | 196 (196–197) | 187 (187–187) | 21,360 (21,360–21,361) |
|  | scopes | 4 | 32,223 (31,706–32,527) | 1.36 (1.27–1.43) | 5.02 (4.83–5.20) | 208 (206–208) | 184 (182–189) | 21,360 (21,360–21,361) |
| Server, ingest POST, 256 in flight | out of the box | 4 | 34,263 (32,249–35,410) | 10.89 (8.85–14.11) | 15.85 (15.31–23.27) | 192 (187–195) | 178 (176–183) | 21,360 (21,359–21,360) |
|  | tuned (32 MB) | 4 | 35,943 (34,999–36,676) | 4.17 (4.01–4.22) | 14.84 (14.35–15.43) | 205 (204–205) | 195 (194–196) | 21,360 (21,360–21,360) |
|  | scopes | 4 | 36,111 (34,891–36,628) | 1.79 (1.71–1.86) | 15.26 (14.42–17.15) | 216 (214–219) | 194 (190–197) | 21,359 (21,359–21,359) |
| Server, fortunes, 64 in flight | out of the box | 4 | 58,575 (58,064–59,174) | 26.96 (26.74–27.19) | 2.86 (2.84–2.91) | 156 (156–157) | 150 (150–150) | 11,172 (11,172–11,172) |
|  | tuned (32 MB) | 4 | 79,522 (79,169–80,549) | 2.75 (2.71–2.78) | 2.22 (2.19–2.25) | 189 (188–189) | 182 (182–182) | 11,168 (11,168–11,168) |
|  | scopes | 4 | 76,300 (65,398–77,691) | 3.95 (3.61–4.32) | 2.43 (2.34–3.04) | 186 (184–187) | 168 (167–169) | 11,168 (11,168–11,168) |
| Server, fortunes, 256 in flight | out of the box | 4 | 82,940 (71,368–84,419) | 11.83 (11.58–19.14) | 6.91 (6.66–13.77) | 181 (180–182) | 174 (173–174) | 11,168 (11,168–11,168) |
|  | tuned (32 MB) | 4 | 87,014 (86,219–88,589) | 5.29 (5.15–5.56) | 6.16 (5.92–6.45) | 196 (193–197) | 189 (185–189) | 11,168 (11,168–11,168) |
|  | scopes | 4 | 84,080 (83,858–84,947) | 7.66 (7.57–7.74) | 7.25 (7.16–7.89) | 188 (186–192) | 173 (168–173) | 11,168 (11,168–11,169) |

Scopes against out of the box and against tuned (as defined above the first table), from the
medians above. The three-part cells are out of the box / tuned / scopes:

| GC | Request | In flight | KB/request | Requests/s against out of the box | against tuned | Paused % | p99 ms | Peak resident MB | Peak committed MB |
|---|---|--:|--:|--:|--:|--:|--:|--:|--:|
| Workstation | heavy | 64 | 145.2 | +145.9% | +101.5% | 46.43 / 38.32 / 1.60 | 14.17 / 10.52 / 5.62 | 173 / 172 / 174 | 167 / 166 / 165 |
| Workstation | heavy | 256 | 145.2 | +167.5% | +126.0% (8 MB; see the caveats) | 47.28 / 41.26 / 2.35 | 45.19 / 40.54 / 15.06 | 180 / 183 / 177 | 175 / 177 / 168 |
| Workstation | JSON API page | 64 | 52.3 | +29.9% | +16.3% (+29.3% against 4 MB) | 22.06 / 13.87 / 1.55 | 12.20 / 11.30 / 9.52 | 176 / 177 / 177 | 176 / 176 / 173 |
| Workstation | JSON API page | 256 | 52.3 | +32.0% | +24.3% | 26.89 / 18.93 / 2.18 | 39.69 / 41.10 / 32.47 | 197 / 198 / 196 | 206 / 205 / 200 |
| Workstation | ingest POST | 64 | 20.9 | +13.6% | −2.2% | 16.35 / 2.55 / 1.85 | 6.29 / 4.94 / 5.23 | 167 / 196 / 195 | 158 / 186 / 174 |
| Workstation | ingest POST | 256 | 20.9 | +25.8% | +3.2% | 27.18 / 9.07 / 3.31 | 18.77 / 15.47 / 15.01 | 173 / 187 / 197 | 163 / 178 / 178 |
| Workstation | fortunes | 64 | 10.9 | +15.3% | −1.8% | 17.27 / 2.64 / 2.71 | 2.51 / 2.19 / 2.34 | 160 / 187 / 198 | 155 / 181 / 173 |
| Workstation | fortunes | 256 | 10.9 | +10.1% | −1.5% | 35.52 / 5.25 / 4.86 | 6.68 / 6.08 / 6.47 | 165 / 194 / 200 | 160 / 189 / 183 |
| Server | heavy | 64 | 145.2 | +46.5% | +32.1% | 19.66 / 10.40 / 0.56 | 8.90 / 7.76 / 5.68 | 220 / 227 / 219 | 212 / 220 / 197 |
| Server | heavy | 256 | 145.2 | +64.2% | +43.1% | 19.94 / 14.15 / 0.79 | 26.17 / 22.15 / 13.73 | 237 / 231 / 210 | 228 / 223 / 193 |
| Server | JSON API page | 64 | 52.3 | +9.7% | +2.1% | 9.19 / 4.46 / 0.95 | 11.09 / 9.87 / 9.83 | 194 / 201 / 209 | 192 / 199 / 194 |
| Server | JSON API page | 256 | 52.3 | +10.4% | +0.4% | 13.24 / 2.66 / 1.23 | 35.33 / 32.50 / 32.53 | 212 / 291 / 250 | 218 / 296 / 239 |
| Server | ingest POST | 64 | 20.9 | +2.7% | +0.3% | 5.45 / 2.91 / 1.36 | 5.40 / 5.07 / 5.02 | 185 / 196 / 208 | 174 / 187 / 184 |
| Server | ingest POST | 256 | 20.9 | +5.4% | +0.5% | 10.89 / 4.17 / 1.79 | 15.85 / 14.84 / 15.26 | 192 / 205 / 216 | 178 / 195 / 194 |
| Server | fortunes | 64 | 10.9 | +30.3% | −4.1% | 26.96 / 2.75 / 3.95 | 2.86 / 2.22 / 2.43 | 156 / 189 / 186 | 150 / 182 / 168 |
| Server | fortunes | 256 | 10.9 | +1.4% | −3.4% | 11.83 / 5.29 / 7.66 | 6.91 / 6.16 / 7.25 | 181 / 196 / 188 | 174 / 189 / 173 |

**What it shows.**

- **Against out of the box, scopes are ahead in every row,** from +1.4 % to +167.5 %, and time
  paused is lower in every row. For the small shapes most of that is what a larger gen0 budget also
  buys, which is what the tuned rows show.
- **Against out of the box, part of the gain on the small shapes is memory.** Scopes run with more
  peak resident memory than out of the box on fortunes (7 to 38 MB more), on ingest (23 to 28 MB)
  and on the JSON API page under server GC (15 and 38 MB); peak committed memory is up to 23 MB
  higher on those rows. On the heavy request and on the JSON API page under workstation GC, scopes
  are within 3 MB of out of the box or below it (27 MB below on the heavy request under server GC at
  256 in flight). The tuned rows are the like-for-like comparison.
- **Against tuned, the benefit scales with allocation per request.** The heavy request gains +101 %
  and +126 % under workstation GC and +32 % and +43 % under server GC; the JSON API page +16 % and
  +24 % under workstation GC and +2 % and +0 % under server GC; the ingest POST is a tie (−2 % to
  +3 %); fortunes loses 1.5 to 4 %.
- Time paused is lower with scopes than tuned in 13 of the 16 rows. The three where it is not are
  fortunes rows.
- **Fortunes is a regression against tuned:** 1.5 to 4 % fewer requests per second, a worse
  p99 in all four rows (for example 7.25 against 6.16 ms under server GC at 256 in flight), and more
  time paused in three. Its scopes reset (99.80 to 99.97 %), so this is not a wrong hint. It has
  been investigated; see "The tuned budget was not fixed" below.
- 99.76 to 99.97 % of scopes reset in every scoped row.
- The branch with the switch off is within −2.2 % and +0.8 % of out of the box in these rows.

**Caveats.**

- **The memory match is coarse.** The tuned budget is a power of two per heap, so the tuned row
  can sit well off the scoped row's memory. The largest gap is the JSON API page under server GC at
  256 in flight: the tuned row peaks at 291 MB (254 to 328) against 250 MB with scopes. That stock
  row ran in two modes, three runs near 255 MB and three near 325 MB; requests per second were the
  same in both.
- **Two matches were close calls.**
  - JSON API page, workstation GC, 64 in flight: budgets of 4 MB and 8 MB both peak at 177 MB, the
    same as the scoped row. The 8 MB row, the faster, is taken as tuned (+16.3 %); against 4 MB
    it would be +29.3 %.
  - Heavy, workstation GC, 256 in flight: 4 MB is the closest in memory (180 MB against the scoped
    177 MB) and is what the campaign's own table marks as the match. Against that 4 MB match, which
    behaves like out of the box (13,838 against 13,554 requests per second), scopes are +162.0 %.
    This document uses the 8 MB row as tuned instead: it peaks at 183 MB and is faster, and against it
    scopes are +126.0 %. That is the conservative figure, and the one comparable with the first
    campaign's.
- **Scopes cost resident memory on several small-shape rows:** 10 to 12 MB more than tuned on
  four of them (fortunes under workstation GC at 64 in flight, 198 against 187 MB; ingest under
  workstation GC at 256, 197 against 187 MB; ingest under server GC, 208 against 196 MB and 216
  against 205 MB), and 6 and 8 MB on two more. Peak committed memory is equal or lower with scopes
  in each of these rows.
- **Background GC is not exercised by the new shapes.** It is enabled in every row, but the server
  recorded no background GC in the measured windows of the fortunes and ingest rows or of the JSON
  rows in the table (25 in the heavy rows).
- **The unscoped twin is not a weakened baseline.** On stock, the idiomatic handler that returns the
  page and lets the framework serialise it ran at 12,425 and 9,477 requests per second under
  workstation GC (64 and 256 in flight) and 14,503 and 15,060 under server GC, below the unscoped
  twin's 13,122, 13,018, 15,328 and 15,807.
- **The heavy scoped rows use the raw enter and exit calls.** The same rows through
  `ArenaScope.Open()` ran at 33,118 and 36,167 requests per second under workstation GC and 32,470
  and 36,757 under server GC, within 2 % of the rows in the table. The other three shapes use
  `ArenaScope.Open()`.
- **The tuned budget was not fixed.** The benchmark script set `DOTNET_GCgen0size` and
  `DOTNET_GCgen0MaxBudget`. The runtime's name for the second is `GCGen0MaxBudget`, and environment
  names are case-sensitive on Linux, so it was ignored. Every tuned row of both campaigns therefore
  ran with the smallest gen0 budget set to the stated size and the largest at its default (200 MB,
  read back from the GC's configuration in each run), not with a fixed budget. The memory match
  itself is unaffected: it matched peak resident memory. What it matched was an adaptive budget.
  - **The effect on fortunes** (investigation on the same runtime, server GC, 64 in flight; record
    `src/tests/GC/Arena/aspnet/results/fortunes.md` on the investigation branch). At the 32 MB
    setting the probe picked, the scoped run collected gen0 27 % more often than tuned (626 against
    492 collections in 20 s). The record attributes this to the scopes' gen0 bookkeeping, which
    charges about 41 KB per scope of about 10 KB, interacting with the adaptive budget, and calls it
    a defect of the prototype: about 2.5 of the 3 to 4 % lost. With budgets that are really
    fixed and matched on memory (scopes at 32 MB, 234 MB peak resident; stock at 64 MB, 225 MB),
    scopes lose 0.9 % (69,411 against 70,050 requests per second) instead of 3 to 4 %, and pause
    less (0.23 % against 1.17 % of the time) with a slightly better p99 (2.67 against 2.76 ms).
  - **What remains** is the scope's fixed cost: about 2.1 microseconds of CPU per request on this
    shape, 3.1 % of the server's CPU samples, more than half of it the close check's stack scan.
    That is the whole of the workstation loss.
  - **The tuned rows are being rerun** with a fixed budget (smallest = largest), for every shape,
    and the figures in this document will be updated. The out-of-the-box rows are not affected.
- **Odd repetitions.** 15 repetitions were more than 5 % from their row's median. They are kept in
  the medians, and their rows show it in the ranges.
- The machine has an intermittent memory fault (see the limitations); every number here is to be
  repeated on sound hardware.

**These heavy rows replace the first campaign's.** The first campaign measured the same endpoint on
the earlier build: under server GC 38,194 against 27,131 requests per second at 256 in flight
(+41 %) and 34,998 against 26,175 at 64 (+34 %); under workstation GC 38,144 against 17,325 at 256
(8 MB budget; 2.2 times, +120 %) and 34,673 against 17,112 at 64 (2.0 times, +103 %). In the second
session all three configurations ran 1 to 7 % slower and the ratios moved little: +43 % and +32 %
under server GC, +126 % against the same 8 MB budget and +101 % under workstation GC.

### The await first (first campaign)

The heavy request with `await Task.Delay(1)` before the work, so the scope opens after the resume.
First campaign, build `8877dae3d02`; a request allocates 149,250 bytes. The second campaign did not
repeat this shape.

**Out of the box:** stock .NET at its default GC settings. **Tuned:** stock .NET with its gen0
budget (`DOTNET_GCgen0size` only) set per row to the size whose peak memory is closest to the scoped
run.

| Row | Configuration | Requests/s | Paused % | p99 ms | Peak resident MB |
|---|---|--:|--:|--:|--:|
| Server, 256 in flight | out of the box | 21,164 (21,063–21,184) | 21.65 | 20.62 | 227 |
| | tuned (64 MB) | 23,726 (23,578–24,049) | 16.67 (16.03–17.59) | 19.33 (19.10–19.51) | 232 (231–232) |
| | scopes | 31,070 (31,035–31,071) | 0.988 (0.973–1.00) | 14.19 (14.15–14.19) | 244 (243–245) |
| Server, 64 in flight | out of the box | 12,175 (11,897–12,224) | 11.90 | 9.17 | 202 |
| | tuned | 13,935 (13,212–13,937) | 5.80 (5.29–5.86) | 8.25 (8.24–10.27) | 227 (226–227) |
| | scopes | 15,839 (13,302–15,851) | 0.549 (0.240–0.797) | 6.12 (6.03–8.67) | 217 (174–219) |
| Workstation, 256 in flight | out of the box | 11,067 (11,013–11,157) | 52.99 | 40.38 | 181 |
| | tuned (8 MB) | 12,255 (12,228–12,698) | 47.62 (47.17–48.16) | 36.28 (35.27–36.65) | 179 (179–184) |
| | scopes | 30,823 (29,993–30,955) | 2.89 (2.86–2.94) | 14.28 (14.16–16.91) | 183 (182–186) |
| Workstation, 64 in flight | out of the box | 8,536 (8,435–8,561) | 28.24 | 11.44 | 168 |
| | tuned | 9,502 (9,437–9,561) | 21.54 (21.32–21.94) | 10.42 (10.42–10.97) | 169 (169–171) |
| | scopes | 15,791 (13,096–15,828) | 0.932 (0.769–0.964) | 6.50 (6.22–8.82) | 169 (167–169) |

Against the tuned row: server GC +31 % at 256 in flight and +14 % at 64; workstation GC 2.5 times
at 256 and 1.7 times at 64. At 64 in flight on server GC the ranges overlap: one scoped repetition
ran at 13,302 requests per second, below the tuned row's best of 13,937.

### A loop of request-sized scopes

A loop that allocates about 100 KB of small arrays per iteration and drops them, with the allocation
inside a scope ("scopes") or not. Nanoseconds per iteration per thread; lower is better.

**Out of the box:** stock .NET at its default GC settings. **Tuned:** stock .NET with its gen0
budget (`DOTNET_GCgen0size` only) set per row to the size whose peak memory is closest to the scoped
run.

| Threads | GC | out of the box | tuned | scopes | scopes against tuned |
|---|---|--:|--:|--:|---|
| 1 | workstation | 12,079 (11,936–12,356) | 12,011 (11,987–12,071) | 7,861 (7,861–7,881) | 1.5 times less time |
| 1 | server | 19,278 (18,924–19,345) | 17,589 (16,988–17,610) | 7,919 (7,876–8,105) | 2.2 times less time |
| 12 | workstation | 220,566 (220,419–222,430) | 220,608 (220,394–230,623) | 18,092 (18,077–18,430) | 12 times less time |
| 12 | server | 366,213 (364,212–372,223) | 257,889 (256,558–264,078) | 19,971 (19,650–21,299) | 13 times less time |

### Wrong hints

The same 12-thread loop with every scope keeping one small object in an older array, so every scope
escapes and folds. Compared with out of the box (no tuned row was run for this loop).

| Scope size | GC | out of the box, ns | scopes, ns | out of the box, peak MB | scopes, peak MB |
|---|---|--:|--:|--:|--:|
| 100 KB | workstation | 243,357 (242,332–255,885) | 252,321 (251,527–252,833) | 31 | 33 |
| 100 KB | server | 351,569 (350,334–363,313) | 351,660 (348,553–370,495) | 64 (64–65) | 65 (65–66) |

A 100 KB scope that always escapes costs nothing that these runs resolve: the scoped medians are
inside the out-of-the-box range in both GC modes.

### Microbenchmark notes: the fixed cost of a scope

The campaign also ran the two loops above with 1 KB per scope. Nobody wraps a 1 KB task in a scope;
these loops are not a usage case and not guidance. They are microbenchmarks of what entering,
checking and resetting a scope costs when the work inside it is almost nothing.

**The reset loop at 1 KB.** Nanoseconds per iteration per thread, out of the box, tuned and with
scopes as defined above:

| Threads | GC | out of the box | tuned | scopes |
|---|---|--:|--:|--:|
| 1 | workstation | 312 (310–313) | 311 (311–311) | 626 (624–642) |
| 1 | server | 378 (378–382) | 362 (351–366) | 629 (626–632) |
| 12 | workstation | 2,762 (2,758–2,865) | 2,781 (2,761–2,975) | 3,240 (3,234–3,255) |
| 12 | server | 4,431 (4,427–4,447) | 3,211 (3,189–3,227) | 2,764 (2,749–2,772) |

On one thread the scope adds 315 ns per iteration on workstation GC and 267 ns on server GC over the
tuned row: the fixed cost of a scope, about 0.3 microseconds. The scopes remove nearly all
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
(5,352–5,801) ns with scopes against 5,526 (5,374–5,819) out of the box, at 70 against 71 MB. Under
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
  in this document compare the same GC mode on both sides, out of the box and with stock's gen0
  budget tuned to the same memory.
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
- **The tuned rows did not fix the gen0 budget.** Earlier versions of this document said the tuned
  (then "matched") rows set `DOTNET_GCgen0size` and `DOTNET_GCgen0MaxBudget`. Only the first took
  effect; the second was misspelled in the benchmark script and ignored. See "The tuned budget was
  not fixed". The tuned rows of both campaigns are being rerun.
- **The heavy-request figures were replaced.** Earlier versions of this document led with the first
  campaign's figures for the heavy request (server GC +41 % at 256 in flight; workstation GC 2.2
  times). The second campaign measured the same request on the published product code together with
  three other request shapes, and its figures are used now (server GC +43 %; workstation GC +126 %
  against the same budget). The framing changed with them: the earlier text presented the heavy
  request's gain as the result, and it is the top of a range that falls to nothing at about 20 KB
  per request.
- **The plan-phase assert is not a stock defect.** A published version of this document said that a
  rare Checked assert (`size (xl) > 0`) was a defect in stock .NET, reproduced on upstream, and was
  being reported upstream. That was wrong. A memory sweep of the test machine found a faulty memory
  cell with the identical one-bit signature; the three crash dumps, two on this change and one on
  upstream, came from that hardware fault. Nothing is reported upstream.

## Known limitations and open items

- **Small requests do not gain against tuned, and the smallest measured one loses.** Against tuned the
  ingest request (21 KB) is a tie and the fortunes request (11 KB) is 1.5 to 4 % slower, with a
  worse p99. With really fixed budgets the fortunes loss under server GC was 0.9 %; the tuned rows
  are being rerun ("The tuned budget was not fixed").
- **The heavy request is synthetic.** The largest realistic shape measured, a JSON API page of
  52 KB, gains 16 to 24 % under workstation GC and 0 to 2 % under server GC.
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
- **Measurement.** One machine, with the load generator on the same machine, under WSL2. Three to
  six repetitions per row.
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
- **A larger gen0 budget.** This is the "tuned" configuration in the measurements: stock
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
9. Is the gain for allocation-heavy request work worth the mechanism's cost? The gain is large at
   145 KB per request, 16 to 24 % for a JSON API page under workstation GC, and nothing at about
   20 KB and below.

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

The first campaign's rows are in its table (`artifacts/arena/final/table.md` of the measurement
checkout, with one JSON file per run under `runs/`; not committed). Row names are as in that table.
The second campaign's rows are in `src/tests/GC/Arena/aspnet/results/bench2.md` on the measurement
branch; its per-run JSON files are not committed.

| Number in this document | Source |
|---|---|
| request shapes: every figure of the summary table, of "Realistic request shapes" and of its two tables (heavy, JSON API page, ingest POST, fortunes) | second campaign: `src/tests/GC/Arena/aspnet/results/bench2.md` on the measurement branch (commit `47f373d2875`), its two tables; rows `wks-bgc` and `svr-bgc` × `api`, `fortunes`, `ingest`, `heavy` × 64 and 256 in flight, configurations stock (out of the box here), the gen0 budget rows (tuned here) and on (scopes here); the changes against out of the box are the file's "on vs stock" column |
| heavy, server GC, 256 in flight: +43 %, paused 0.8 % against 14.2 %, p99 13.7 against 22.2 ms, 210 against 231 MB | the same file, row `svr-bgc`, `heavy`, 256: on 37,340 against tuned 26,099 requests/s; 0.793 against 14.15; 13.73 against 22.15; peak RSS 210 against 231 |
| heavy, workstation GC: +101 % and +126 % (+162 % against the 4 MB row) | the same file, rows `wks-bgc`, `heavy`, 64 and 256: on 32,951 against 16,354; on 36,262 against 16,048 (8 MB, used as the match here; the file marks it "not the match") and against 13,838 (4 MB, the file's match) |
| fortunes with fixed budgets: 69,411 against 70,050 requests/s (−0.9 %), paused 0.23 % against 1.17 %, p99 2.67 against 2.76 ms, 234 against 225 MB; 626 against 492 gen0 collections; about 41 KB charged per 10 KB scope; 2.1 microseconds and 3.1 % of CPU | `src/tests/GC/Arena/aspnet/results/fortunes.md` on the investigation branch, sections 0 to 2 |
| time paused lower in 13 of 16 rows; switch off within −2.2 % and +0.8 % of stock; 99.76 to 99.97 % of scopes reset | the same file, second table (pause share, req/s off vs stock) and first table (scopes reset %) |
| first campaign's heavy rows, now replaced (38,194 against 27,131, +41 %, and the others quoted with them) | first campaign's table, rows `svr-bgc-heavy-c256-on` and `-stock-gen0`, `svr-bgc-heavy-c64-*`, `wks-bgc-heavy-c256-on` and `-stock-gen0x8`, `wks-bgc-heavy-c64-*` |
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
