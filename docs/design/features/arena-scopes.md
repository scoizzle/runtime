# Arena scopes: scope-bounded allocation the GC can reset

**Status:** experimental prototype, off by default, on x64 Linux and arm64 Unix with regions (arm64
is tested on macOS only; Linux arm64 is built by the same code but untested; on Windows it is not
implemented and scopes never open; see [the arm64 port notes](../arena-arm64-port-notes.md)). It is written up here
to support a design discussion with the runtime team, not as a change that is ready to merge.

**Where the code is:** fork `github.com/scoizzle/runtime`, branch `arena-scopes-merged` (the x64
prototype described here with the arm64 port merged; scoped build `3d91900425e` in the latest
measurements), on upstream base
`6d574553e55`. Phase 1 is commit `a942be7812e`, phase 2 is `d87eb5c7d37`. The commits after it are
a cleanup of phase 2 (notes (v)), the December fixes and documentation. The product branch is
`t3/arena-fixes`, head `f9417d166aa`; this document describes phase 2 with the cleanup and those
fixes. The per-call-site size back-off is off by default and opt-in (`GCArenaSiteBackoffBytes`); see
notes (w.3).

**Where the numbers come from:** one measurement campaign, bench3, of 13 and 14 December 2026. Stock
is upstream `6d574553e55`; the scoped build is `c2a2b8e3693`, whose product code is the head of
`t3/arena-fixes` except for the inert-site path, which the default (per-call-site back-off off) does
not execute. The campaign's summary is `src/tests/GC/Arena/aspnet/results/bench3.md` (commit
`e13a762faab`); its per-run records are under `artifacts/arena/bench3/runs/` and exported to
`bench3-runs.json`. Each cited record is `ok`, holds the exclusive machine lock
(`other_lock_holders` empty) and carries the CPU-idle sample (`cpu_idle_pct`, 95 to 100 %). The
closed-loop stock rows were re-measured on 14 December with the full guard; the 48 earlier stock
records that predate the sample are under `invalid-no-idle-sample/` and none is cited. No figure from
bench2 or from the first campaign is used; the withdrawn sets are under "Invalidated sets".
Design findings cite the section of the design record,
[`src/tests/GC/Arena/STRIP-NOTES.md`](../../../src/tests/GC/Arena/STRIP-NOTES.md), as "notes (x)".
The last section maps each headline number to its source row.

**Latest numbers (merged build):** bench3 was re-run on 15 December 2026 against the merged build
`3d91900425e`, with fresh stock `6d574553e55` runs in the same campaign:
[`bench3-merged.md`](../../../src/tests/GC/Arena/aspnet/results/bench3-merged.md). arm64
micro-benchmark results are in
[`arm64-merged.md`](../../../src/tests/GC/Arena/aspnet/results/arm64-merged.md). The bench3 figures
for `c2a2b8e3693` in this document are kept as history; see "Merged build" under "Measurements".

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

Three configurations are compared, in the same GC mode on both sides:

- **Out of the box:** stock .NET at its default GC settings. That is what a service runs without a
  GC configuration change, and it is the headline. Server GC has DATAS on in every run
  (`GCDynamicAdaptationMode=1` in the recorded GC line).
- **Scopes:** the prototype with `DOTNET_GCArenaScopes=1` and the per-call-site back-off off
  (`DOTNET_GCArenaSiteBackoffBytes=0`, its default).
- **Hand-tuned gen0:** stock with a fixed gen0 budget, the smallest and largest set to the same
  power of two and matched per row on the scoped run's peak resident memory. It answers "just give
  the GC more memory"; it is a separate comparison at the end and is not the headline, because few
  production apps tune the GC beyond their host's defaults. Scopes have to win with no configuration
  change.

The tables are medians; ranges are across 64 and 256 requests in flight unless a row names its load.
Heavy is a synthetic endpoint. The full rows for every load and every configuration are under
"Realistic request shapes".

**Closed loop, requests per second and peak memory**

| Shape, in flight | Out of the box: req/s; paused % | Scopes: req/s (min–max; n; change); paused % | Peak RSS / committed, MB: out of the box → scopes |
|---|--:|--:|--:|
| Workstation, heavy, 64 | 13,542 req/s; 45.89 % | 33,790 req/s (33,711–34,397; n=3; +149.5 %); 1.66 % | 175 / 166 → 172 / 162 MB |
| Workstation, heavy, 256 | 13,981 req/s; 46.68 % | 36,821 req/s (36,722–37,616; n=3; +163.4 %); 2.34 % | 181 / 175 → 175 / 165 MB |
| Workstation, api, 64 | 13,638 req/s; 22.35 % | 17,271 req/s (16,804–17,455; n=3; +26.6 %); 1.52 % | 176 / 176 → 179 / 173 MB |
| Workstation, api, 256 | 13,262 req/s; 27.03 % | 17,399 req/s (17,058–17,704; n=3; +31.2 %); 2.13 % | 197 / 205 → 193 / 200 MB |
| Workstation, ingest, 64 | 28,771 req/s; 16.39 % | 31,367 req/s (30,390–31,756; n=4; +9.0 %); 1.82 % | 166 / 157 → 190 / 172 MB |
| Workstation, ingest, 256 | 29,465 req/s; 27.40 % | 35,113 req/s (34,954–35,394; n=3; +19.2 %); 3.02 % | 174 / 164 → 196 / 180 MB |
| Workstation, fortunes, 64 | 62,935 req/s; 15.01 % | 67,295 req/s (66,290–69,307; n=3; +6.9 %); 2.34 % | 160 / 155 → 201 / 176 MB |
| Workstation, fortunes, 256 | 76,270 req/s; 34.08 % | 74,367 req/s (71,979–74,373; n=3; −2.5 %); 3.95 % | 166 / 160 → 200 / 176 MB |
| Server, heavy, 64 | 23,146 req/s; 19.45 % | 34,521 req/s (34,194–34,994; n=3; +49.1 %); 0.52 % | 223 / 217 → 202 / 187 MB |
| Server, heavy, 256 | 23,438 req/s; 21.01 % | 37,559 req/s (36,984–38,125; n=3; +60.2 %); 0.94 % | 232 / 223 → 225 / 201 MB |
| Server, api, 64 | 16,317 req/s; 8.68 % | 17,542 req/s (15,858–17,649; n=4; +7.5 %); 1.12 % | 211 / 209 → 212 / 197 MB |
| Server, api, 256 | 16,350 req/s; 13.05 % | 17,529 req/s (17,443–17,876; n=4; +7.2 %); 1.13 % | 211 / 218 → 246 / 243 MB |
| Server, ingest, 64 | 30,748 req/s; 5.34 % | 31,714 req/s (31,316–31,906; n=4; +3.1 %); 1.42 % | 212 / 202 → 208 / 186 MB |
| Server, ingest, 256 | 35,461 req/s; 7.10 % | 35,461 req/s (35,236–35,627; n=4; −0.0 %); 2.12 % | 210 / 200 → 210 / 186 MB |
| Server, fortunes, 64 | 56,617 req/s; 26.15 % | 65,679 req/s (50,704–67,488; n=3; +16.0 %); 3.54 % | 156 / 150 → 181 / 168 MB |
| Server, fortunes, 256 | 68,533 req/s; 9.65 % | 74,476 req/s (70,909–75,487; n=4; +8.7 %); 2.87 % | 182 / 174 → 189 / 176 MB |

- **Against out of the box, scopes are ahead in 14 of the 16 closed-loop rows,** by 3.1 % to
  163.4 %, and time paused is lower in every row. Server ingest at 256 in flight is level
  (−0.0 %: 35,461 against 35,461 requests per second). The loss is fortunes under workstation GC at
  256 in flight: 74,367 against 76,270, −2.5 %, with a slightly worse p99 (6.98 against 6.90 ms) and
  a lower pause share (3.95 against 34.08 %). Its scopes reset (99.96 %), so this is not a wrong
  hint: the scope's fixed cost is what the shape cannot pay back.
- **Part of the small-shape gain is memory.** Peak resident memory is 22 to 24 MB higher than out of
  the box on workstation ingest, 34 to 41 MB on workstation fortunes, 25 MB on server fortunes at
  64 in flight and 35 MB on the server JSON API page at 256; the heavy rows use 3 to 21 MB less.
  Peak committed memory is lower in 9 of the 16 rows: all four heavy rows, three of the four JSON
  API rows, and both server ingest rows. It is higher on workstation ingest and fortunes (4 rows),
  server fortunes (2) and the server JSON API page at 256.
- **The benefit scales with allocation per request.** On the merged build `3d91900425e` (closed
  loop, 64 / 256 in flight, workstation then server GC; `bench3-merged.md`): at 145 KB per request
  +146.4 %, +163.0 %, +49.9 % and +58.0 %; at 52 KB, +27.3 %, +34.7 %, +8.5 % and +13.3 %; at
  21 KB, +14.8 %, +26.3 %, +2.7 % and +4.9 %; at 11 KB, +12.2 %, +9.4 %, +28.8 % and +2.4 %. On the
  earlier build `c2a2b8e3693` the same rows were 149.5 %, 163.4 %, 49.1 %, 60.2 %; 26.6 %, 31.2 %,
  7.5 %, 7.2 %; 9.0 %, 19.2 %, 3.1 %, −0.0 %; 6.9 %, −2.5 %, 16.0 %, 8.7 %.
- **Time paused is lower with scopes than out of the box in every row.** On the heavy request under
  server GC at 256 in flight: 0.94 % paused with scopes, 21.01 % out of the box; p99 15.1 against
  26.2 ms; peak resident memory 225 against 232 MB.
- **At fixed load the p99 is lower in 11 of the 16 rows.** It is 174.03 against 3.79 ms at 75 % of
  the JSON API's rate under workstation GC and 1,347.09 against 3.43 ms at 75 % of the heavy
  request's under server GC. Five rows lose: workstation heavy at 50 % (4.93 against 2.24 ms) and
  fortunes at 50 % and 75 % (8.00 against 7.20 ms; 1,365.51 against 841.06 ms), server JSON API at
  50 % (27.44 against 5.60 ms) and ingest at 75 % (325.01 against 154.51 ms). The repetition spread
  is large: on the same rows stock's p99 spans up to 4,773 ms, and one scoped JSON API repetition at
  50 % hit 102.20 ms against a 2.33 ms median.
- **Under a heap hard limit of 16 to 96 MB, taken from stock under a 16 GB, non-binding hard limit
  (the `stock-base` records) and rounded up to 16 MB,** scopes are ahead in 15 of 16 rows, from
  +9.8 % to +177.4 %, and pause less in all 16. The one loss is server fortunes at 256 in flight
  under 48 MB: 74,446 against 74,816 requests per second, −0.5 %, still with less time paused (3.01
  against 19.06 %).
- **Hand-tuned gen0 is a separate comparison, and it works.** Under server GC it raised throughput
  and cut pause share in every row; under workstation GC it raised throughput in 7 of 8 and cut
  pause share in 7 of 8. It has to be chosen per workload and is not a default, which is why the
  headline is out of the box. Against it, scopes are still ahead in 10 of the 16 rows: all four
  heavy rows (for example 25,146 and 25,338 against 34,521 and 37,559 requests per second under
  server GC) and all four JSON API rows; on ingest two rows win by 2.2 % and 0.1 % and two lose by
  1.0 % and 0.5 %; fortunes loses by 2.1 % to 5.8 %.
- **The per-call-site back-off is off by default.** Turned on at its opt-in 32 KB, it makes each
  small shape's single `Open` site inert, and those rows come back to within 1.8 % of a same-session
  stock (the section "The per-call-site back-off"). It is not part of the headline.
- 99.75 to 99.98 % of scopes reset in every scoped row.

Scopes are meant for request-sized work that allocates a lot, and that is where they pay: the heavy
and JSON rows above. What a scope costs:

- **A fixed cost per scope** of about 0.3 microseconds on one thread: 343.7 ns per 1 KB
  open-allocate-close at one call site against 414.5 ns on the runtime without the site check, at a
  site that keeps opening (notes (w.3)). The fixed-load p99 losses on the smallest shapes are where
  it shows.
- **A fold per scope for scopes that always outlive a collection:** the wrong-hint rule does not
  count such a fold, so the thread is not paused, and each such scope pays its fold. This falls
  short of P2 and is accepted by the owner ("The wrong-hint rule").
- **With the switch on and no scope opened,** the escape-recording barrier flavour is installed at
  startup. bench3 did not measure that configuration; the cost is by design a branch in the barrier
  and is listed as an open item under P3.

A scope that does not open costs no more than an ordinary allocation: it allocates from gen0 as
stock does (P2). bench3 did not measure the switch-off or the switch-on-with-no-scope-opened path,
so this document makes no performance claim for either; with the switch off the stock path is
unchanged apart from one predictable branch.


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

`DOTNET_GCArenaScopes=1` enables the prototype (`GCArenaScopes` in `gc/gcconfig.h`). It is the
product switch, and it has no `runtimeconfig.json` name yet. The per-call-site back-off has its own
opt-in, `DOTNET_GCArenaSiteBackoffBytes` (0, off, by default; 32,768 opts in). A scope does not open
when:

- the platform is not x64 or arm64 Unix with regions (the escape table, the barrier flavour and the
  close check are compiled only for `(TARGET_AMD64 || TARGET_ARM64) && TARGET_UNIX`; see
  [the arm64 port notes](../arena-arm64-port-notes.md));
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
  - *Open, accepted by the owner:* a scope that always outlives a collection is not counted as a
    wrong hint and pays a fold each time ("The wrong-hint rule" below). That fold is a shortfall of
    P2; it was measured on the phase-1 design and is not re-quoted here.
- **P3. Unused means free.** With the switch off or on and no scope opened, a stock path pays at
  most one predictable branch on a value that no other thread writes, and requests per second and
  instructions per request match stock within the run-to-run range. The arena barrier, the escape
  table and the armed state are installed at the first `Open` ("Unused means free: armed at the
  first Open" below).
  - *Open:* a 1,000-element reference-array copy measured 165 ns on stock and 169–170 ns on builds of
    the branch (2–3 %), on a helper that moves with code layout; not investigated further.
- **P4. It works or does nothing under workstation and server GC, background GC, and heap-count
  changes.** Under workstation and server GC the same rules apply. During a background GC scopes do
  nothing: none opens, and those open at its start fold. A heap-count change re-homes each thread's
  arena state to a heap in service. The tests are `ArenaBgc`, `ArenaBgcServer` and `ArenaHeapCount`.
  Outside those configurations a scope also does nothing rather than run unchecked: it does not open
  on other platforms, under conservative stack scanning or with the barrier copy off, and a close
  with an interpreter frame on the thread folds.

### Unused means free: armed at the first Open

With the switch on and no `Open`, the runtime is stock: the write barrier is the ordinary region
barrier (no arena flavour is installed), no escape table is allocated, and the GC's arena checks
and the VM's C++ store hooks test one armed flag that is false. The VM hook costs one load and a
branch (`g_arenaArmed`); the bulk-copy helper calls its escape scan out of line only when armed.

The first successful enter arms the arena, once for the process:
1. The GC allocates the escape table (`IGCHeap::ArenaPrepareArm`; a failure turns the feature off
   for the process, as before, and prints the one `ARENA SCOPES OFF` line).
2. The EE publishes the table, suspends the runtime (`SUSPEND_FOR_GC_PREP`), and patches the write
   barrier **copy** at `JIT_WriteBarrier` in place (`WriteBarrierManager::ArmArenaBarrier`: the
   arena assembly, its patched constants, the card table and the escape table). Already-jitted code
   calls that copy, so retargeting the JIT helpers would miss it; this is the mechanism the arm64
   port uses. The flavour is reported to the GC (`ArenaNoteBarrierFlavour`).
3. The GC marks the arena armed (`IGCHeap::ArenaNoteArmed`, release store of `arena_safe_p`) and the
   EE sets `g_arenaArmed`; only then may the enter hand out a region. A Checked assert in
   `arena_get_new_region` and `arena_hand_first_quantum` proves the arena is armed before any
   region exists.

Memory ordering (the contract both ports share; x64 is TSO and needs no barrier instructions, but
the order is kept in the code):
1. **An escape-byte store is release.** An escape is recorded by storing the reference into the
   destination and then storing the escape byte (in the arena barrier, or `VolatileStore` in the
   C++ hooks `ArenaNoteStore`, `ArenaNoteSyncBlockEntry`, `ArenaNoteBulkCopyEscapes` and the GC's
   `HndNoteArenaEscape`). On weakly ordered CPUs the escape-byte store must be a release store
   (arm64: `stlrb` in the barrier; `VolatileStore` is release on arm64). A plain store let GC card
   scans see the reference before the escape byte and faulted intermittently in the arm64 port.
2. **The barrier's escape-byte read is acquire on weak-memory targets** (`ldarb` on arm64), on the
   arena path only, so an unarmed runtime is unaffected (the arena barrier is not installed until
   the first Open).
3. **`arena_fold` publishes the region table before clearing the escape byte.** It sets the
   region's generation to 0 (heap segment and region table) and clears the arena flag, then clears
   the escape byte with `arena_set_escape_byte` (a release `VolatileStore`). A barrier on another
   thread that loads the cleared byte (acquire) then reads the region table and must see gen0, or
   a store into an older object loses its card. On arm64 the barrier's escape-byte load and its
   region-table load can reorder without (2), which lost cards; (1)-(3) close it. x64 keeps the
   order (checked in `arena_fold`).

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
a reset region to the free list (notes (j), measured on the phase 1 design): the cache was worth
several times the scopes per second on a 12-thread reset loop and a few per cent of requests per
second on a scoped ASP.NET endpoint at 256 in flight, and dropping it saved no memory. Those
figures are from the phase 1 design and are not re-quoted here.

### The escape barrier

One byte per region records whether a reference to one of its objects was stored outside that region.
Every path that can make a scope object reachable from outside its region sets it:

- the JIT write barrier, a flavour of the region barrier that tests the stored value's region before
  the usual early exit (`vm/amd64/jithelpers_fastwritebarriers.S`);
- the runtime's own barriered reference stores and bulk copies (`ErectWriteBarrier`, the bulk-copy
  card setter), and reference `Interlocked.Exchange` and `CompareExchange`;
- every non-null handle store, whatever the handle type;
- sync block entry creation.

The bulk-copy scan reads every word of the copied range, so it also sees the non-reference fields of
value types. It marks a region only if that region belongs to the copying thread's own open scope
(the GC answers through `IGCHeap::ArenaRegionInOpenScope`). Any real reference a thread can copy
into a CLEAN region points into its own scope: another thread's idle cached region holds no live
objects, and another thread's scope objects are reachable only after a recording store has marked
their region. The rule holds for every source: a heap array, a stack local (the JIT lowers a
struct-local store to the bulk-copy helper) and the interpreter's stack slots. A heap source also
keeps its cheaper pre-check: no CLEAN region under the source range, no scan. Before this rule the
scan could mark another thread's idle cached region, and that thread's next enter stopped the
process (`ArenaBulkForeignWord`; see "Corrections to earlier statements").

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
sparse (allocated under half of its committed bytes) is marked and may not be swept into gen2. Its
heap's next ephemeral GC compacts where the stock decision would sweep. A full GC is not compacted for
a marked region in gen0: its sweep promotes the region to gen1 only, where it keeps its mark, and the
heap's next GC that condemns gen1 compacts it. A full GC still compacts when a marked region is
already in gen1. A compaction never uses a marked region as a destination for other survivors, so
the compaction that condemns it empties it and the region is freed. A region with pinned survivors is
the exception: it stays a destination as before. Without this rule, sparse folded regions were promoted
in place and held until a gen2 GC. Compacting full GCs as well made every full GC compact in a server
that keeps scopes open, since every GC folds the scopes open at its start. A compaction deferred to a
later GC runs after the scope's data has died, and then the first marked region of a generation took
every survivor and stayed sparse in gen1 or gen2.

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

The rule has a cost: a thread whose scopes always outlive a collection is no longer paused, and it
pays a fold per scope. That cost was measured on the phase-1 design and is not re-quoted here; it is
the accepted shortfall of P2 under "The wrong-hint rule".

The threshold of 2 in 16 was set from the measured break-even share of folding closes (notes (g)).
The price is that on workstation GC, and on a server that is not loaded, a thread whose scopes fold
more often than that is paused although it would still gain.

### Regions kept committed under server GC

Under server GC each heap counts the basic regions its scopes took since the last GC. At each GC its
demand becomes the larger of that count and half the previous demand, and the demand is added to the
heap's free-region budget, so the GC keeps that many free regions committed instead of decommitting
them (notes (h)). The demand drops to zero under high memory load or near a hard limit. The rule is
what keeps a fold from paying commit and decommit system calls under the allocation lock (notes (h)).

### The reset budget

A reset charges nothing to the gen0 budget, so a program that allocates only in resetting scopes would
never start a collection, and finalizers and weak references would wait indefinitely. The rule is a
fixed backstop: a close that brings the bytes reset since the last GC began to 1 GB starts an ordinary
gen0 GC, and at or above the high memory load threshold the figure is one gen0 budget instead
(notes (e)).

A budget tied to the gen0 budget (4 times it) was built and measured, and rejected because it
started a collection often enough to dominate a scoped endpoint's time. The fixed 1 GB backstop is
the rule; the rejected variant's figures are not re-quoted here.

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
the `await`, around the synchronous work. bench3's endpoints use that shape; it did not measure a
scope that spans a suspension.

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

### Library code that parks the caller's objects

An escape record is never withdrawn: a store of a scope object into another region marks the scope,
even if the slot is cleared again before the scope closes. Library code that briefly parks a
caller's object in a long-lived object therefore folds every scope it runs in, although at close
nothing refers into the scope. `Regex`'s `string` APIs are the case found: they store the input
string into the cached runner (`Regex.cs:578`, `runner.runtext = input`) and, for `Match`, a
`Match` object, and clear them before returning. The span APIs do not store the input.

- On the merged build (`3d91900425e`, Release, workstation and server GC, a probe of 4,000 warm
  iterations per body, each body in its own process): a scope that builds and upper-cases a string
  resets every time (4,000 of 4,000). A scope that calls a `string` API folds every time it opens,
  whether the regex is constructed or source-generated (`[GeneratedRegex]`): `Match(string)` on a
  cached instance and on a generated one, `IsMatch(string)` on a generated one, and static
  `Regex.IsMatch` and `Regex.Replace` all fold 12 of 12 (escapes found at close, counter 42); the
  wrong-hint rule then makes the thread's next enters inert, so only 12 of 4,000 opened. A scope that
  calls a span API of a generated regex resets every time: `IsMatch(ReadOnlySpan<char>)`,
  `EnumerateMatches(ReadOnlySpan<char>)` and `Count(ReadOnlySpan<char>)`, 4,000 of 4,000 each. So the
  allocation-free span APIs work with scopes as they are; the `string` and `Match` APIs lose the
  gain, with the cost bounded by the wrong-hint rule.
- On an earlier build (`6b2c339f089`, the framework body of `ArenaWork`, 4,000 closes) the Regex
  stores caused at least 98.95 % of that body's folds; without its two Regex parts the fold share
  fell from 1.000 to 0.011. The rest: about one fold per gen0 GC per weakly held cache rebuilt inside
  a scope after a collection cleared it (`RuntimeTypeCache`, `RegexReplacement`), which is a genuine
  reference at close, and a thrown exception's transient strong handle
  (`Thread::SafeSetLastThrownObject`, released after the catch), 1 %.
- A prototype change in which `Regex` creates its runner inside the scope removed these folds on an
  earlier branch; it is not in this branch (`src/tests/GC/Arena/STRIP-NOTES.md`). The same pattern is
  likely in other pooled or cached library state (`ArrayPool<T>.Shared` users, `StringBuilderCache`,
  `Utf8JsonWriterCache`); those were not measured. Whether library changes of this kind are
  acceptable is an open question.

## Measurements

### Merged build

bench3 was run again on 15 December 2026 (11:05 to 15:20) with the same harness, machine, pinning,
`rates.json` and `limits.json`: stock `6d574553e55` out of the box, fresh runs in the same campaign,
against the merged build `3d91900425e` with `DOTNET_GCArenaScopes=1`. The scoped configuration ran
as two independent repetition sets of the same code (the back-off is opt-in and off by default, and
every scoped record's site counters are 0). Closed loop and heap limit: scopes ahead of stock in
every row in both sets. Fixed-load p99 is noisy and worse than stock on workstation ingest at 50 %
(one set only), workstation fortunes at 75 % and server ingest at 75 %. The hand-tuned gen0 side
comparison was not run. Tables:
[`bench3-merged.md`](../../../src/tests/GC/Arena/aspnet/results/bench3-merged.md). arm64 (Apple
M-series, macOS, `ArenaBench` micro-benchmark):
[`arm64-merged.md`](../../../src/tests/GC/Arena/aspnet/results/arm64-merged.md).

The bench3 matrix was also run on arm64 (Apple M4, macOS, 15 and 16 December 2026): the same
endpoints, stock `6d574553e55` against `20cf2422a2f` (the merged runtime plus a test fix), with the
harness ported to macOS (no CPU pinning, no `perf`; limits derived from stock-base runs under the
`limits` path). Scopes are ahead of stock in every closed-loop and heap-limit row (+4.4 % to
+194 %) and in every fixed-load p99 row; peak RSS rises by up to about 60 MB on the small shapes.
One of 144 scoped runs stopped on the bulk-copy bug described under "The escape barrier", since
fixed. Tables:
[`bench3-arm64.md`](../../../src/tests/GC/Arena/aspnet/results/bench3-arm64.md).

The rest of this section is the earlier bench3 campaign against `c2a2b8e3693` (13 and 14 December
2026), kept as history; the number map at the end refers to it.

### Method

- **Machine:** AMD Ryzen 5 2600X, 6 cores and 12 hardware threads, Linux under WSL2. Server and load
  generator ran on the same machine: the server process pinned to logical CPUs 0 to 7, the load
  generator to 8 to 11.
- **Builds:** Release. Stock is upstream `6d574553e55`. The scoped build is `c2a2b8e3693`, which is
  the product code of `t3/arena-fixes`'s head except for the inert-site path; the default,
  back-off off, does not execute that path. The opt-in back-off rows use the head's root
  `33e5d3b7fb4`.
- **GC modes:** workstation and server GC, each with background GC on (the default). Server GC has
  DATAS on (`GCDynamicAdaptationMode=1` in every recorded GC line).
- **Configurations:** *out of the box* (stock at its default settings); *scopes* (the scoped build
  with the switch on, the scoped endpoint and `DOTNET_GCArenaSiteBackoffBytes=0`); *hand-tuned gen0*
  (stock with `DOTNET_GCgen0size` and `DOTNET_GCGen0MaxBudget` set to the same power of two per heap,
  chosen per row on peak resident memory; `gen0Budget` in the record equals that value, so the
  budget was fixed). "Stock" alone names the unmodified runtime.
- **The baselines.** Out of the box is what services run today and is the headline. Hand-tuned gen0
  is chosen per row with hindsight, after the scoped run's memory is known; where two budgets tie or
  nearly tie on memory, the one that is better for stock is used. It answers "just give the GC more
  memory" and has to be chosen per workload, so it is reported separately.
- **Runs:** 3 repetitions of each row, a fourth where the scoped row and a baseline were within 2 %;
  10 s of warm-up and 20 s measured per ASP.NET run, one run at a time under the campaign's
  exclusive machine lock. The fixed-load rate is 50 % or 75 % of out-of-the-box stock's largest
  closed-loop rate, frozen in `rates.json`. The heap hard limit is the peak committed memory of
  stock under a 16 GB, non-binding hard limit (the `stock-base` records, whose small catalogues leave
  11 to 88 MB), rounded up to 16 MB and frozen in `limits.json`; it is not the peak committed of the
  out-of-the-box rows above, which is 150 to 228 MB.
- **Figures:** median, with the minimum and maximum of the repetitions in brackets; n is the number
  of repetitions.
- **Memory:** units of 2^20 bytes. Peak values are the server's `peakRssBytes` and
  `peakCommittedBytes`.
- **Fixed load:** open loop at the stated rate; p99 is measured from the scheduled send time. The
  client's scheduler wake-up lateness p99 has median 1.25 ms over 80 rows, largest 12.35 ms; the
  time from due time to send p99 has median 1.49 ms and largest 1,361.15 ms, the last being requests
  whose connection was still busy.

### Realistic request shapes

bench3, 13 and 14 December 2026: stock `6d574553e55` against the scoped build `c2a2b8e3693`, in one
campaign under the exclusive machine lock. The question is how much of a real service looks like the
145 KB endpoint the prototype was built on, which is synthetic. Four shapes, each as an unscoped
endpoint and a twin whose synchronous work runs inside one scope and which writes its response after
the scope has closed:

- **heavy:** builds an order of small objects, touches every line and writes a summary of about 200
  bytes. 145.2 KB allocated per request.
- **JSON API page:** a page of 50 to 100 orders serialised with System.Text.Json. 52.3 KB.
- **ingest POST:** a 4 KB JSON body read from the socket, then parsed, validated, priced and
  answered. 20.9 KB.
- **fortunes:** the TechEmpower fortunes shape. 10.9 KB.

"Bytes/request" is the process's allocated bytes over the requests served. Memory is in units of
2^20 bytes, KB in units of 1,024.

**Out of the box:** stock .NET at its default GC settings; server GC has DATAS on. **Scopes:** the
scoped build with `DOTNET_GCArenaScopes=1` and `DOTNET_GCArenaSiteBackoffBytes=0`, the default.
**Hand-tuned gen0:** stock with the smallest and largest gen0 budget set to the same power of two
(`DOTNET_GCgen0size` and `DOTNET_GCGen0MaxBudget`), matched per row on the scoped run's peak
resident memory. It is not a default and has to be chosen per workload, so it is reported in its own
section at the end.

#### Closed loop

Workstation GC:

| Shape, in flight | Out of the box: req/s; paused %; p99 ms | Scopes: req/s (min–max; n); change; paused %; p99 ms | Peak RSS / committed, MB: out of the box → scopes |
|---|--:|--:|--:|
| Heavy, 64 | 23,146 req/s; 19.45 %; 9.37 ms | 34,521 req/s (34,194–34,994; n=3); +49.1 %; 0.52 %; 5.57 ms | 223 / 217 → 202 / 187 MB |
| Heavy, 256 | 23,438 req/s; 21.01 %; 26.19 ms | 37,559 req/s (36,984–38,125; n=3); +60.2 %; 0.94 %; 15.06 ms | 232 / 223 → 225 / 201 MB |
| JSON API, 64 | 16,317 req/s; 8.68 %; 10.24 ms | 17,542 req/s (15,858–17,649; n=4); +7.5 %; 1.12 %; 9.57 ms | 211 / 209 → 212 / 197 MB |
| JSON API, 256 | 16,350 req/s; 13.05 %; 33.95 ms | 17,529 req/s (17,443–17,876; n=4); +7.2 %; 1.13 %; 31.87 ms | 211 / 218 → 246 / 243 MB |
| Ingest, 64 | 30,748 req/s; 5.34 %; 6.35 ms | 31,714 req/s (31,316–31,906; n=4); +3.1 %; 1.42 %; 5.90 ms | 212 / 202 → 208 / 186 MB |
| Ingest, 256 | 35,461 req/s; 7.10 %; 14.95 ms | 35,461 req/s (35,236–35,627; n=4); −0.0 %; 2.12 %; 15.87 ms | 210 / 200 → 210 / 186 MB |
| Fortunes, 64 | 56,617 req/s; 26.15 %; 2.90 ms | 65,679 req/s (50,704–67,488; n=3); +16.0 %; 3.54 %; 2.79 ms | 156 / 150 → 181 / 168 MB |
| Fortunes, 256 | 68,533 req/s; 9.65 %; 8.16 ms | 74,476 req/s (70,909–75,487; n=4); +8.7 %; 2.87 %; 7.36 ms | 182 / 174 → 189 / 176 MB |

#### Heap hard limit

The limit is the peak committed memory of stock under a 16 GB, non-binding hard limit (the
`stock-base` records: stock at the same harness but with small catalogues, 11 to 88 MB), rounded up
to 16 MB; it lies between 16 and 96 MB and is not the out-of-the-box rows' 150 to 228 MB. Every
configuration started and completed with no out-of-memory.

Workstation GC:

| Shape, in flight, heap limit | Out of the box: req/s; paused % | Scopes: req/s (min–max; n); change; paused % (min–max) |
|---|--:|--:|
| Heavy, 64, 32 MB | 13,349 req/s; 46.33 % | 34,401 req/s (33,775–34,579; n=3); +157.7 %; 1.71 % (1.69–2.41 %) |
| Heavy, 256, 48 MB | 13,320 req/s; 47.71 % | 36,952 req/s (34,388–37,519; n=3); +177.4 %; 2.31 % (2.31–2.53 %) |
| JSON API, 64, 48 MB | 13,407 req/s; 22.85 % | 17,174 req/s (16,338–17,608; n=3); +28.1 %; 1.63 % (1.63–1.65 %) |
| JSON API, 256, 80 MB | 13,143 req/s; 26.83 % | 17,357 req/s (17,247–17,486; n=3); +32.1 %; 2.21 % (2.16–2.22 %) |
| Ingest, 64, 32 MB | 26,015 req/s; 23.34 % | 31,415 req/s (31,391–31,502; n=3); +20.8 %; 2.68 % (2.64–2.71 %) |
| Ingest, 256, 32 MB | 25,602 req/s; 34.59 % | 35,715 req/s (34,976–35,805; n=3); +39.5 %; 3.76 % (3.57–3.89 %) |
| Fortunes, 64, 16 MB | 49,701 req/s; 36.94 % | 66,868 req/s (65,953–67,151; n=3); +34.5 %; 5.19 % (5.17–5.27 %) |
| Fortunes, 256, 32 MB | 62,347 req/s; 41.16 % | 73,838 req/s (71,542–73,882; n=3); +18.4 %; 5.50 % (5.44–5.56 %) |

Server GC:

| Shape, in flight, heap limit | Out of the box: req/s; paused % | Scopes: req/s (min–max; n); change; paused % (min–max) |
|---|--:|--:|
| Heavy, 64, 80 MB | 20,012 req/s; 25.64 % | 34,202 req/s (33,856–34,356; n=3); +70.9 %; 0.72 % (0.69–1.68 %) |
| Heavy, 256, 96 MB | 20,626 req/s; 30.08 % | 37,752 req/s (37,005–37,914; n=3); +83.0 %; 0.95 % (0.85–0.99 %) |
| JSON API, 64, 64 MB | 14,858 req/s; 12.80 % | 17,568 req/s (17,432–17,664; n=3); +18.2 %; 1.34 % (1.32–1.36 %) |
| JSON API, 256, 80 MB | 14,848 req/s; 14.86 % | 17,117 req/s (17,045–17,447; n=3); +15.3 %; 1.00 % (0.93–2.06 %) |
| Ingest, 64, 48 MB | 28,092 req/s; 14.51 % | 31,590 req/s (31,223–32,278; n=3); +12.5 %; 1.99 % (1.78–2.12 %) |
| Ingest, 256, 48 MB | 32,876 req/s; 15.52 % | 36,100 req/s (35,969–36,189; n=3); +9.8 %; 2.21 % (1.96–2.58 %) |
| Fortunes, 64, 16 MB | 55,377 req/s; 25.91 % | 66,087 req/s (65,419–66,519; n=3); +19.3 %; 4.43 % (4.35–4.75 %) |
| Fortunes, 256, 48 MB | 74,816 req/s; 19.06 % | 74,446 req/s (74,340–74,862; n=3); −0.5 %; 3.01 % (2.72–3.06 %) |

#### Fixed load at 50 % and 75 %

The rate is 50 % or 75 % of out-of-the-box stock's largest closed-loop rate for the shape and GC
mode; the load is open and p99 is measured from the scheduled send time.

Workstation GC:

| Shape, request rate | Out of the box: p99 ms (min–max; n); paused % | Scopes: p99 ms (min–max; n); change; paused % |
|---|--:|--:|
| Heavy, 6,990 req/s | 2.24 ms (2.07–2.59; n=3); 16.75 % | 4.93 ms (1.54–11.37; n=3); +120.0 %; 0.29 % |
| Heavy, 10,485 req/s | 3.33 ms (3.29–207.06; n=3); 28.12 % | 2.14 ms (2.14–9.31; n=3); −35.8 %; 0.48 % |
| JSON API, 6,863 req/s | 3.02 ms (2.77–4.45; n=3); 9.26 % | 2.33 ms (2.05–102.20; n=3); −22.6 %; 0.54 % |
| JSON API, 10,294 req/s | 174.03 ms (156.59–682.58; n=3); 15.86 % | 3.79 ms (3.49–3.93; n=3); −97.8 %; 0.89 % |
| Ingest, 15,001 req/s | 4.86 ms (4.07–4.88; n=3); 10.43 % | 4.54 ms (4.50–4.59; n=3); −6.6 %; 0.85 % |
| Ingest, 22,502 req/s | 925.68 ms (361.80–1,402.39; n=3); 20.48 % | 7.92 ms (7.86–24.16; n=3); −99.1 %; 1.61 % |
| Fortunes, 38,740 req/s | 7.20 ms (6.73–43.56; n=3); 13.64 % | 8.00 ms (7.46–10.75; n=3); +11.1 %; 1.93 % |
| Fortunes, 58,110 req/s | 841.06 ms (686.46–1,010.73; n=3); 26.58 % | 1,365.51 ms (1,350.84–1,575.97; n=3); +62.4 %; 3.28 % |

Server GC:

| Shape, request rate | Out of the box: p99 ms (min–max; n); paused % | Scopes: p99 ms (min–max; n); change; paused % |
|---|--:|--:|
| Heavy, 11,997 req/s | 59.25 ms (8.01–93.62; n=3); 14.02 % | 2.34 ms (2.11–2.42; n=3); −96.0 %; 0.20 % |
| Heavy, 17,996 req/s | 1,347.09 ms (83.05–4,772.78; n=3); 23.53 % | 3.43 ms (3.38–3.87; n=3); −99.7 %; 0.33 % |
| JSON API, 8,246 req/s | 5.60 ms (4.46–23.36; n=3); 5.27 % | 27.44 ms (4.77–38.83; n=3); +390.0 %; 0.51 % |
| JSON API, 12,370 req/s | 586.00 ms (102.96–1,716.75; n=3); 10.42 % | 7.89 ms (7.80–9.80; n=3); −98.7 %; 0.83 % |
| Ingest, 16,927 req/s | 26.59 ms (22.91–32.37; n=3); 5.00 % | 6.18 ms (5.83–44.73; n=3); −76.7 %; 0.82 % |
| Ingest, 25,391 req/s | 154.51 ms (105.40–471.80; n=3); 8.98 % | 325.01 ms (287.15–554.65; n=3); +110.3 %; 1.41 % |
| Fortunes, 34,733 req/s | 40.60 ms (8.28–58.63; n=3); 5.64 % | 6.90 ms (6.08–7.33; n=3); −83.0 %; 1.09 % |
| Fortunes, 52,100 req/s | 576.42 ms (62.76–725.67; n=3); 3.97 % | 175.83 ms (13.46–256.34; n=3); −69.5 %; 1.79 % |

#### Side comparison: hand-tuned gen0

Stock with a fixed gen0 budget, the smallest and largest set to the same power of two, matched per
row on the scoped run's peak resident memory. It answers "just give the GC more memory". It raised
throughput and cut pause share in every server row; under workstation GC it raised throughput in 7
of 8 rows and cut pause share in 7 of 8, and it loses to stock on the heavy request at 256 in flight
(4 MB, 11,702 against 13,981 requests per second). Because it has to be chosen per workload and is
not a default, it is not the headline.

| GC, shape, in flight | Out of the box: req/s; paused %; peak RSS / committed, MB | Hand-tuned gen0: req/s (min–max; n); change; paused %; budget; peak RSS / committed, MB | Change in req/s |
|---|--:|--:|--:|
| Workstation, heavy, 64 | 13,542 req/s; 45.89 %; 175 / 166 MB | 16,471 req/s (16,350–16,548; n=3); +21.6 %; 37.07 %; 8 MB; 174 / 167 MB | +21.6 % |
| Workstation, heavy, 256 | 13,981 req/s; 46.68 %; 181 / 175 MB | 11,702 req/s (11,175–12,014; n=3); −16.3 %; 52.23 %; 4 MB; 183 / 173 MB | −16.3 % |
| Workstation, api, 64 | 13,638 req/s; 22.35 %; 176 / 176 MB | 15,101 req/s (14,038–15,373; n=3); +10.7 %; 14.36 %; 8 MB; 178 / 177 MB | +10.7 % |
| Workstation, api, 256 | 13,262 req/s; 27.03 %; 197 / 205 MB | 14,495 req/s (12,316–14,974; n=3); +9.3 %; 19.61 %; 8 MB; 198 / 205 MB | +9.3 % |
| Workstation, ingest, 64 | 28,771 req/s; 16.39 %; 166 / 157 MB | 31,679 req/s (30,923–33,000; n=4); +10.1 %; 3.32 %; 24 MB; 188 / 178 MB | +10.1 % |
| Workstation, ingest, 256 | 29,465 req/s; 27.40 %; 174 / 164 MB | 34,368 req/s (34,300–35,407; n=3); +16.6 %; 8.94 %; 16 MB; 187 / 178 MB | +16.6 % |
| Workstation, fortunes, 64 | 62,935 req/s; 15.01 %; 160 / 155 MB | 70,606 req/s (61,157–72,038; n=4); +12.2 %; 2.21 %; 32 MB; 187 / 181 MB | +12.2 % |
| Workstation, fortunes, 256 | 76,270 req/s; 34.08 %; 166 / 160 MB | 76,731 req/s (75,316–78,897; n=3); +0.6 %; 2.87 %; 48 MB; 210 / 205 MB | +0.6 % |
| Server, heavy, 64 | 23,146 req/s; 19.45 %; 223 / 217 MB | 25,146 req/s (24,819–25,693; n=3); +8.6 %; 14.75 %; 48 MB; 211 / 204 MB | +8.6 % |
| Server, heavy, 256 | 23,438 req/s; 21.01 %; 232 / 223 MB | 25,338 req/s (25,227–26,451; n=3); +8.1 %; 17.49 %; 64 MB; 230 / 224 MB | +8.1 % |
| Server, api, 64 | 16,317 req/s; 8.68 %; 211 / 209 MB | 17,259 req/s (17,225–17,646; n=4); +5.8 %; 3.48 %; 48 MB; 222 / 220 MB | +5.8 % |
| Server, api, 256 | 16,350 req/s; 13.05 %; 211 / 218 MB | 17,432 req/s (17,271–17,664; n=4); +6.6 %; 2.38 %; 64 MB; 291 / 296 MB | +6.6 % |
| Server, ingest, 64 | 30,748 req/s; 5.34 %; 212 / 202 MB | 31,675 req/s (31,533–32,596; n=4); +3.0 %; 1.90 %; 48 MB; 218 / 208 MB | +3.0 % |
| Server, ingest, 256 | 35,461 req/s; 7.10 %; 210 / 200 MB | 35,636 req/s (33,620–37,550; n=4); +0.5 %; 2.91 %; 48 MB; 217 / 207 MB | +0.5 % |
| Server, fortunes, 64 | 56,617 req/s; 26.15 %; 156 / 150 MB | 69,716 req/s (67,213–70,632; n=3); +23.1 %; 3.09 %; 24 MB; 180 / 173 MB | +23.1 % |
| Server, fortunes, 256 | 68,533 req/s; 9.65 %; 182 / 174 MB | 76,078 req/s (74,379–78,771; n=4); +11.0 %; 4.42 %; 32 MB; 193 / 185 MB | +11.0 % |

Against hand-tuned gen0, scopes still win on the allocation-heavy rows: under server GC at 145 KB,
34,521 and 37,559 against 25,146 and 25,338 requests per second (+37.3 % and +48.2 %); at 52 KB,
+1.6 % and +0.6 %; at 21 KB, +0.1 % and −0.5 %; at 11 KB, −5.8 % and −2.1 %. Under workstation GC,
scopes are +105.1 % and +214.6 % on the heavy request (the 256 in flight tuned row peaks at 183 MB
and loses to stock), +14.4 % and +20.0 % on the JSON API page, −1.0 % and +2.2 % on ingest, and
−4.7 % and −3.1 % on fortunes.

#### The per-call-site back-off

The prototype has an opt-in per-call-site back-off (`GCArenaSiteBackoffBytes`, default 0 = off). At
32,768 bytes it makes a call site whose scopes average under 32 KB inert; every 1,024th inert enter
is a probe, and a probe that allocates at least the threshold re-admits the site. The owner made it
off by default after bench3, because with it on the small shapes' single `Open` site goes inert and
the inert path broke P2: throughput was below stock.

The inert path after the fix (root `33e5d3b7fb4`, the branch head the default does not execute) is
flat across threads: one shared `Open` site, 2 s, five interleaved rounds, ns per open+close
normalised to one thread, 0 bytes allocated in the scope:

| Arm | 1 thread | 2 threads | 4 threads | 8 threads | 12 threads |
|---|--:|--:|--:|--:|--:|
| no `Open` (control) | 3.9 ns | 4.3 ns | 4.8 ns | 6.2 ns | 8.7 ns |
| inert, before the fix | 42.6 ns | 103.2 ns | 179.0 ns | 252.3 ns | 354.9 ns |
| inert, after the fix | 45.3 ns | 52.9 ns | 55.1 ns | 69.4 ns | 88.4 ns |

At 12 threads the inert enter falls from 354.9 to 88.4 ns (4.0 times). At 1 KB the arm is
allocation-bound: the no-`Open` control is 2,020.7 ns at 12 threads, and the inert increment over it
falls from 173.3 to 140.9 ns.

With the back-off opted in at 32,768, the small shapes are within 1.8 % of a same-session stock
(a `recheck-` stock run of the same six rows) where they were up to 6 % below stock before the fix:
workstation ingest −1.1 % at 64 and −1.8 % at 256 in flight; the other unscoped rows within 0.5 % or
above. One limit-on row remains out: server fortunes at 64 in flight under a 16 MB heap hard limit,
−8.9 % against the same-session stock (51,046 against 56,057 requests per second). Its cause is
measured and is not the enter path: the arena's cached regions, kept alive by the probes, count as
committed under the hard limit, so the row runs at a gen0 budget of 1.33 to 1.60 MB against stock's
2.28 to 3.25 MB, with 7,728 to 9,089 gen0 collections against 5,117 to 5,738 and 13 to 16 MB
committed against 11 to 12. It is a property of opting in; a probe that gives its region back is a
possible follow-up. This is why the opt-in is not the default and why the headline uses the default.

**What it shows.**

- **Against out of the box, scopes are ahead in 14 of the 16 closed-loop rows,** from +3.1 % to
  +163.4 %, and pause less in every row. Server ingest at 256 in flight is level (−0.0 %); the loss
  is fortunes under workstation GC at 256 in flight, −2.5 %, with a slightly worse p99 (6.98 against
  6.90 ms); its scopes reset (99.96 %), so it is the fixed cost, not a wrong hint.
- **On the small shapes part of the closed-loop gain is memory.** Peak resident memory is 22 to
  24 MB higher than out of the box on workstation ingest, 34 to 41 MB on workstation fortunes,
  25 MB on server fortunes at 64 in flight and 35 MB on the server JSON API page at 256; the heavy
  rows use 3 to 21 MB less. Peak committed memory is lower in 9 of the 16 rows (all four heavy
  rows, three of the four JSON API rows and both server ingest rows). Hand-tuned gen0 is the
  like-for-like comparison, and the back-off-off scopes are within 1.0 % of it on ingest and lose to
  it on fortunes (−2.1 % to −5.8 %).
- **The benefit scales with allocation per request:** +149.5 % and +163.4 % at 145 KB under
  workstation GC, +49.1 % and +60.2 % under server GC, and no gain above +0.1 % at 21 KB or below
  against a hand-tuned budget.
- **Time paused is lower with scopes than out of the box in every closed-loop and heap-limited row**
  (0.52 to 5.50 % against 5.34 to 47.71 %).
- **Fortunes at 256 in flight under workstation GC is the one closed-loop loss** (−2.5 %). It resets
  almost every scope, so the loss is the fixed cost of the scope on about 11 KB of work.
- **At fixed load, 5 of the 16 p99 rows lose:** workstation heavy at 50 % (+120.0 %), fortunes at
  50 % (+11.1 %) and 75 % (+62.4 %); server JSON API at 50 % (+390.0 %) and ingest at 75 %
  (+110.3 %). Medians elsewhere fall by 6.6 % to 99.7 %. Repetition spread is large: stock's p99 on
  the heavy request at 75 % under server GC spans 83.05 to 4,772.78 ms, and one scoped JSON API
  repetition at 50 % under workstation GC hit 102.20 ms against a 2.33 ms median.
- **Under a heap hard limit of 16 to 96 MB, 15 of 16 rows are ahead,** from +9.8 % to +177.4 %, and
  pause is lower in all 16. The one loss is server fortunes at 256 in flight under 48 MB, −0.5 %,
  still with less time paused (3.01 against 19.06 %).
- 99.75 to 99.98 % of scopes reset in every scoped row.

**Caveats.**

- **The memory match is coarse.** The hand-tuned budget is a power of two per heap, so the tuned row
  can sit well off the scoped row's memory. The largest gap is the JSON API page under server GC at
  256 in flight: 290.6 MB against 245.6 MB with scopes. Memory is not the only difference: the 4 MB
  match on the heavy request under workstation GC at 256 in flight peaks at 183 MB against the
  scoped 175 MB and is slower than stock (11,702 against 13,981 req/s), while the 64-in-flight match
  is 8 MB and +21.6 %.
- **The scoped and unscoped endpoints are the same handler;** the only difference is the scope
  around the synchronous work (the scoped heavy path is `/heavy-sync-open`, stock `/heavy-sync`).
- **Odd repetitions** of requests per second (more than 5 % from their row's median) are listed in
  `bench3.md` and kept in the medians; for example `svr-bgc-fortunes-c64-on-fix-nobackoff-r1` at
  50,704 req/s against a 65,679 median. A p99 outlier is also kept: `wks-bgc-api-l50-on-fix-nobackoff-r0`
  at 102.20 ms against a 2.33 ms median. The full list is in `bench3.md`.
- **The fixed-load p99 includes the client's own scheduler lateness.** The client's wake-up lateness
  p99 is 1.25 ms median over 80 rows (largest 12.35 ms); the time from due time to send p99 is
  1.49 ms median and 1,361.15 ms largest, the last being requests whose connection was still busy,
  which is queueing the latency must include.
- **Background GC is on in every row** (the default); the campaign did not record a per-window count
  for these shapes, so this document makes no claim about how often it ran.

**Invalidated sets.** Five sets from the campaign are excluded, and none of their numbers appears
here:

- `invalid-no-idle-sample/` (48 records, 13 December 16:34-16:59): the first stock closed-loop
  session, before the driver recorded `cpu_idle_pct`. They carry the load average and an empty
  other-lock-holder list but not the sample the owner's rule requires. Kept unmodified, not cited;
  every closed-loop stock row was re-measured on 14 December with the full guard.
- `invalid-contended/` (17 records, 13 December 15:06-15:33): measured beside the fixes worker's
  build and tests, so the machine was not exclusive.
- `invalid-limit-harness/` (258 files): the server's own catalogues consumed part of the
  `GCHeapHardLimit`, so the limits were wrong; every limited row was re-measured with limits derived
  from `stock-base` (stock under a 16 GB, non-binding limit), 16 to 96 MB, and the catalogue sized
  to the window.
- `invalid-ingest-get/` (36 files): the open-loop sender sent every request as a GET with a body, so
  ingest at 50 % and 75 % was answered 405 before commit `3add0291`.
- `invalid-dump-under-limit/` (9 records): the server statistics were lost to an out-of-memory in
  the full dump; they were re-measured with the compact dump.

The first campaign's loop, await-first and microbenchmark figures and the whole of bench2 are also
withdrawn here: they came from other builds and other sessions, and bench3 did not repeat them. The
number map at the end cites bench3 records only.

### Microbenchmarks: what a scope costs

Two microbenchmarks measure the enter path, from the design record (notes (w.3)). The first is one
dynamic-method `Open` site doing open, allocate and close, Release, `TieredCompilation=0`, 2 s, five
interleaved exclusive rounds, medians; the arms are the runtime before the per-call-site check
("no site check"), the same runtime with the check and the back-off off, and the check with the
opt-in 32,768-byte back-off:

| Scope size | Arm | ns per open+allocate+close | Scopes opened |
|---|--:|--:|--:|
| 1 KB | no site check | 414.5 ns (376.4–429.1 ns) | 100 % |
| 1 KB | site check, back-off off | 343.7 ns (339.6–445.4 ns) | 100 % |
| 1 KB | site check, opt-in 32,768 (inert) | 121.7 ns (115.6–125.5 ns) | 0.098 % (1 probe in 1,024) |
| 100 KB | no site check | 2,899.5 ns (2,855.0–3,384.2 ns) | 100 % |
| 100 KB | site check, back-off off | 2,930.7 ns (2,823.0–3,059.0 ns) | 100 % |
| 100 KB | site check, opt-in 32,768 (never inert) | 2,961.2 ns (2,900.9–3,040.5 ns) | 100 % |

With the back-off off the call path costs nothing measurable: 343.7 against 414.5 ns at 1 KB, with
overlapping ranges. At a site that keeps opening, the site lookup is at most about 1 % of a 100 KB
scope. An inert enter costs 121.7 ns, because it allocates in gen0 with no scan, exit or reset. The
12-thread inert-path table is under "The per-call-site back-off".

The fixed cost is why the shape range matters. Against a hand-tuned gen0 budget, scopes tie at
21 KB per request (+0.1 % and −0.5 % under server GC) and win from 52 KB (+1.6 % and +0.6 % under
server GC, +14.4 % and +20.0 % under workstation GC). Against out of the box they win at 21 KB
(+3.1 % to +19.2 %) and lose once at 11 KB (−2.5 %). The break-even against hand-tuned gen0 is
therefore between 21 and 52 KB per request on this machine.

### Wrong hints

The wrong-hint rule is per thread: the last 16 closes that reset or folded are kept as bits, and
when more than 2 folded, the thread's next 1,024 enters are inert ("The wrong-hint rule"). A thread
whose every scope escapes therefore opens at most 3 scopes per 1,027 enters. Only a fold the scope
causes itself counts; a fold at a collection's start does not.

bench3's scoped rows reset 99.75 to 99.98 % of their scopes, so the endpoint shapes are not wrong
hints and the rule is not what any difference in the tables measures. The cost of the accepted
exception, a scope that always outlives a collection and pays a fold per scope, was measured on the
phase-1 design, not on this build; it is not re-quoted here. The owner accepted the shortfall of P2
for that shape on 12 December.

### Unused means free

Measured on 14 December 2026 (`src/tests/GC/Arena/aspnet/results/zero-cost.md`, notes (x)): stock
`6d574553e55`, the prototype with the switch off (A) and with the switch on and no scope opened (B)
(`ARENA_PROBE=0`, plain routes; every A/B record confirms `scopesOpened = 0`). Closed loop, 3
interleaved repetitions per row, instructions per request from hardware counters.

**Before the arming change** (`f9417d166aa`): with the switch on and no scope opened (B), the arena
write barrier was installed at startup. Instructions per request were **+4.65 %** above stock
(median; range +3.08 to +11.00), outside ±0.5 % on **16 of 16** rows; requests per second were down
to −8 % on some rows. With the switch off (A): +0.34 % median. The 1,000-element bulk copy cost
+3.7 % in A and +5.5 % in B.

**After** (`62f98e52b2d`; armed on the first `Open`, section above):

| vs stock, closed loop | A: switch off | B: switch on, no scope |
|---|--:|--:|
| Instructions per request, median (range) | +0.16 % (−0.35 … +6.60) | +0.12 % (−0.86 … +6.05) |
| Rows outside ±0.5 % instructions | 4 of 16 | 6 of 16 |
| Requests per second, median (range) | within noise | −0.1 % (−6.5 … +5.0) |

B against A: instructions per request −0.01 % median (−1.84 … +1.09); requests per second −0.08 %
median (−6.52 … +4.95). The remaining instruction outliers are row-level run noise and the known
server-GC fortunes row at 64 in flight where DATAS's adaptive gen0 budget differs between
repetitions in stock too; A and B match there (+6.6 % and +6.1 % instructions). Microbenchmarks
(5 interleaved rounds): reference store 3.714 / 3.711 / 3.732 ns (stock / A / B); bulk copy
165.3 / 169.8 (+2.7 %) / 169.1 (+2.3 %) ns, a residual of the hot helper's compiled-in form, not the
escape scan.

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

**The December fixes** (14 December, notes (w.4)): a focused run on the inert-path fix `33e5d3b7fb4`
passed 240 rows with 0 fail, and the trimmed campaign with `acceptance.sh --no-trees --jobs 4`
passed 457 with 0 fail and 4 not applicable of 461 (the known full-GC-notification rows with
background GC on).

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

- **"Reading a non-reference word as a reference can only record a spurious escape (a fold instead
  of a reset)"** (the bulk-copy scan's comment) was wrong. When the word points into another
  thread's idle cached region, that thread's next enter fails the cached-region check and stops the
  process. It happened once in the arm64 bench3 campaign (`svr-bgc-ingest-c256-on-merged-lim64-r1`:
  a `Dictionary` entry's hash code and next index read as an address inside the failing region).
  `ArenaBulkForeignWord` reproduces it on x64 and arm64. A first fix limited marking to the regions
  a heap source covers; a review then found that a struct local copied into the heap (a stack
  source) still reached the fatal, and a probe confirmed it on x64. The fix now limits marking to
  the copying thread's open scope for every source. On x64 the test's three cases (struct array,
  `Dictionary` growth, stack struct) fail in all 24 rows before it and pass after it, with
  `ArenaStores`, `ArenaEscape`, `ArenaCloseCheck` and the focused arena set at 196 of 196 rows.
  No object was freed early.

- **The earlier headline is withdrawn.** The first published version of this work (fork branch
  `arena-scopes`) compared scopes on workstation GC with stock on server GC at its default gen0
  budget. That is not a like-for-like comparison, and its figures are not repeated here. Every figure
  in this document compares the same GC mode on both sides, out of the box, and, separately, with
  stock's gen0 budget fixed at the scoped run's memory.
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
- **The wrong-hint rule.** Earlier text said a scope that spans a collection counts as a fold. Since
  12 December it does not.
- **The reset budget.** Earlier text proposed 4 times the gen0 budget. That was measured and
  rejected; the rule is the fixed 1 GB backstop described above.
- **The tuned rows fix the gen0 budget.** An earlier version of this document said the tuned (then
  "matched") rows set `DOTNET_GCgen0size` and `DOTNET_GCGen0MaxBudget`; only the first took effect,
  because the second was misspelled in that campaign's script and ignored. Those rows are withdrawn.
  bench3 sets both, and every hand-tuned record's `gen0Budget` equals the value it set.
- **The heavy-request figures were replaced.** Earlier versions of this document led with the first
  campaign's figures for the heavy request. bench3 measured the same endpoint on the scoped build
  together with three other request shapes: under server GC +49.1 % and +60.2 % against out of the
  box, under workstation GC +149.5 % and +163.4 %. The framing changed with them: the heavy request
  is the top of a range that falls to nothing at about 20 KB per request.
- **The first campaign and bench2 are withdrawn as sources.** Their loops, await-first rows,
  switch-off and microbenchmark figures, and bench2's request shapes came from other builds and
  sessions and were not repeated in bench3. No figure in this document is taken from them; bench3's
  scoped request rows, its heap-limited and fixed-load rows, and the 14 December enter-path
  microbenchmarks replace them. bench3 did not repeat an await-first shape, so none is reported.
- **The plan-phase assert is not attributed to this change.** A rare Checked assert
  (`size (xl) > 0`, under `find_next_marked`) has been seen in a server-GC heap-count stress test:
  2 aborts in 237 runs of the final build with scopes on, none in 81 with scopes off, and 1 in 71 on
  unmodified upstream `6d574553e55`. All three dumps show one bit cleared in an object's method-table
  word at the same page offset. Because it reproduces on unmodified upstream it is not attributed to
  this change. The cause is unknown and under investigation; nothing is reported upstream yet.

## Known limitations and open items

- **Code that calls `Regex`'s `string` APIs inside a scope gets no gain.** Every such scope folds,
  constructed or source-generated, because those APIs park the input in the cached runner and an
  escape record is never withdrawn; the wrong-hint rule then turns scopes off on that thread. The
  span APIs (`IsMatch`, `EnumerateMatches`, `Count` over `ReadOnlySpan<char>`) reset normally. See
  "Library code that parks the caller's objects".
- **Small requests do not gain against hand-tuned gen0, and the smallest measured one loses** (earlier
  build `c2a2b8e3693`; the hand-tuned comparison was not re-run on the merged build). Against
  the hand-tuned budget the ingest request (21 KB) is a tie (−0.5 % to +2.2 %) and the fortunes
  request (11 KB) is 2.1 to 5.8 % slower, with a worse p99.
- **The heavy request is synthetic.** The largest realistic shape measured, a JSON API page of
  52 KB, gains 27.3 % and 34.7 % under workstation GC and 8.5 % and 13.3 % under server GC against out
  of the box on the merged build (26.6 %, 31.2 %, 7.5 % and 7.2 % on the earlier build).
- **A scope has a fixed cost,** about 0.3 microseconds on one thread, so it is for request-sized
  work. The enter-path microbenchmarks give the 1 KB and 100 KB figures.
- **Collection-forced folds are not bounded by the wrong-hint rule.** A thread whose scopes always
  outlive a collection pays a fold per scope. This falls short of P2 and is accepted by the owner's
  decision.
- **The switch on with no scope opened** installs the escape-recording barrier flavour at startup.
  bench3 did not measure it. It falls short of P3 until measured; in requests per second it is
  unresolved.
- **The fold charge** counts a kept committed tail (about 78 KB for a 48 KB fold).
- **A rare Checked assert in the plan phase (`size (xl) > 0`, under `find_next_marked`) has an
  unknown cause and is open.** It was seen rarely in a server-GC heap-count stress test: 2 aborts
  in 237 runs of the final build with scopes on, none in 81 with scopes off, and 1 in 71 on
  unmodified upstream `6d574553e55`. All three dumps show one bit cleared in an object's
  method-table word, at the same offset within a page. Because it reproduces on unmodified upstream
  it is not attributed to this change. The cause is unknown and under investigation; a memory test
  reported a one-bit error, and it is not established as the cause. Nothing is reported upstream
  yet (notes (t)).
- **GC stress.** The three stress rounds assert safety only. The repository's long GC stress runs
  have not been done.
- **The acceptance campaign.** The last two code commits of the cleanup have had a focused run,
  not a full campaign.
- **Unexplained variation.** The number of scopes that collections catch open in one server test
  varies by a factor of 2.5 between runs of the same build (notes (g)); the rule does not depend on
  the count.
- **Peak memory** rises by tens of MB on the small shapes on both platforms (bench3 tables). The
  cause is not measured. The cached region is probably not it: dropping the cache saved no memory
  (see "The cached region"), and a cached region commits only what recent scopes used. Candidates
  are the free regions server GC keeps committed for scopes, less frequent GC trimming, and the
  gen0 budget settling larger.
- **Platforms.** x64 Linux and arm64 Unix, with regions. arm64 is tested on macOS only (42 of 43
  Arena tests pass; `ArenaSiteBackoff` is x64 Linux only); Linux arm64 is built by the same code
  paths but untested. Windows is not implemented: scopes never open there. See
  [the arm64 port notes](../arena-arm64-port-notes.md).
- **Conservative scanning and the interpreter.** Scopes are inert under conservative stack scanning;
  a close with an interpreter frame on the thread folds.
- **Unsafe code.** The two rules under "What is outside the contract". The programs that demonstrate
  both breaks are not on this branch; a claim of safety for unsafe code would need them back as tests.
- **`await` inside a scope** is safe but folds. Store-and-restore is future work.
- **No public API.** The entry point is internal; tests and benchmarks reach it by reflection.
- **Full-GC notification** for a program that allocates mostly inside scopes: the approach check
  runs ahead of the arena branch (test `ArenaFullGcNotify`), but a reset charges nothing, so the
  notification can come later than for the same program without scopes (notes (b)).
- **Measurement.** One machine, with the load generator on the same machine, under WSL2. Three or
  four repetitions per row. The four scoped request rows at 256 in flight, run again in a second
  session, were within 1.1 % of the first.

## Alternatives considered

- **JIT escape analysis and object stack allocation.** The JIT removes a heap allocation when it
  can prove at compile time that the object never leaves its method. A scope covers what that proof
  cannot reach: whole call trees, library code, and objects whose lifetime is known only at run
  time, where the reset decision is made at the close from what the program actually did. The two
  compose. An object the JIT allocates on the stack never reaches a scope, and a scope whose
  objects were all stack-allocated closes empty (the tests pass their control objects to a method
  that is not inlined for this reason, notes (g)). The two were not compared by measurement.
- **A larger gen0 budget.** This is the hand-tuned gen0 configuration in the measurements: stock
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
3. The prototype installs the arena barrier, the escape table and the armed state on the first
   `Open` (patching the barrier copy in place), so code that opens no scope runs the stock barrier;
   with the switch on but unused, instructions per request are +0.1 %. Is on-demand arming the
   right shape for the runtime?
4. The close check walks the closing thread's stack with the GC's callback outside a collection. Can
   the VM keep that contract?
5. Across `await` the prototype folds. Is carrying a scope across a suspension wanted?
6. API: name, namespace, a size hint, a way to observe "reset or folded"?
7. Scopes stand aside during a background GC. Keeping them working would change background GC
   marking (a combined barrier; the concurrent mark skips scope regions). Is that acceptable?
8. Which other platforms and configurations would be required first?
9. Is the gain for allocation-heavy request work worth the mechanism's cost? The gain is large at
   145 KB per request and 27.3 % and 34.7 % for a JSON API page under workstation GC on the merged
   build; at about 21 KB and below it is 2.4 % to 28.8 % in closed loop on the merged build, where
   the earlier build showed nothing, and fixed-load p99 there is noisy and worse on some rows.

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

Every figure in this document comes from the per-run records in
`artifacts/arena/bench3/runs/` of the measurement checkout (commit `e13a762faab`, which also holds
`src/tests/GC/Arena/aspnet/results/bench3.md`). Each record is one run and carries `fl` (GC mode),
`shape`, `load`, `cfg`, `rate`, `limit_mb`, `gen0_mb`, `ok`, `other_lock_holders`, `cpu_idle_pct`,
the client's `rps` and `latP99Us`, the server's `pauseShareWall`, `peakRssBytes` and
`peakCommittedBytes`, and `arena.resetShare`. A figure is the median of the repetitions of one
(row, configuration), with the minimum and maximum across them.

The rows used are the campaign's. Each cited record is `ok`, holds no other lock and carries
`cpu_idle_pct`; the filter drops `probe-` and `check-` records (single-run probes and checks, not
repetitions) and `recheck-` records (a same-session stock control, cited only in "The per-call-site
back-off"). This recomputes any number in this document:

```python
import glob, json, statistics as st
recs = [json.load(open(f)) for f in glob.glob("artifacts/arena/bench3/runs/*.json")
        if not f.endswith(".client.json")]
def usable(d):
    if d["name"].startswith(("probe-", "check-", "recheck-")): return False
    return bool(d["ok"]) and not d["other_lock_holders"] and d.get("cpu_idle_pct") is not None
g = [d for d in recs if usable(d)]
rows = {}
for d in g:
    rows.setdefault((d["fl"], d["cfg"], d["shape"], d["load"], d["rate"], d["limit_mb"]), []).append(d)
for k, xs in sorted(rows.items()):
    med = lambda v: st.median(v)
    print(k, len(xs), round(med([x["client"]["rps"] for x in xs])),
          round(100 * med([x["server"]["pauseShareWall"] for x in xs]), 2),
          round(med([x["client"]["latP99Us"] for x in xs]) / 1000, 2),
          round(med([x["server"]["peakRssBytes"] for x in xs]) / 2**20),
          round(med([x["server"]["peakCommittedBytes"] for x in xs]) / 2**20))
```

A percentage is `100 * (scopes / baseline - 1)` on those medians. `rates.json` freezes the fixed-load
rates (from out-of-the-box stock's largest closed-loop rate) and `limits.json` the per-row heap
limits (from the `stock-base` records' peak committed memory, rounded up to 16 MB). Both are
reproducible from the same records.

| Number in this document | Configuration and rows | Records, or how to get it |
|---|---|---|
| closed loop: every figure of the summary table, of "Closed loop" and of the draft's closed-loop tables (heavy, JSON API, ingest, fortunes; 64 and 256 in flight; both GC modes) | out of the box (`cfg=stock`) and scopes (`cfg=on-fix-nobackoff`), same row | per run: `wks-bgc-<shape>-c64-stock-r<n>` and `…-c256-…` against `wks-bgc-<shape>-c64-on-fix-nobackoff-r<n>` and `…-c256-…` (and `svr-bgc-…`); columns `client.rps`, `server.pauseShareWall`, `client.latP99Us`, `server.peakRssBytes`, `server.peakCommittedBytes` |
| heap hard limit: limits 16 to 96 MB and every figure under "Heap hard limit" | out of the box (`cfg=stock-lim`) and scopes (`cfg=on-fix-nobackoff-lim`), same `limit_mb` | `…-stock-lim<limit>-r<n>` and `…-on-fix-nobackoff-lim<limit>-r<n>`; `limits.json` holds each limit and `stock_peak_committed_mb`, which is the median peak committed of the `…-stock-base-lim16384-r<n>` records |
| fixed load: rates and every p99 under "Fixed load at 50 % and 75 %" | out of the box (`cfg=stock`) and scopes (`cfg=on-fix-nobackoff`) at `rate` 6,990, 10,485, 6,863, 10,294, 15,001, 22,502, 38,740, 58,110 (workstation) and 11,997, 17,996, 8,246, 12,370, 16,927, 25,391, 34,733, 52,100 (server) req/s | `…-l50-stock-r<n>` and `…-l75-…` against `…-l50-on-fix-nobackoff-r<n>` and `…-l75-…`; `rates.json` holds the rate per shape; p99 is `client.latP99Us` |
| hand-tuned gen0: every figure under "Side comparison" | `cfg=tuned`, same row; stock column is `cfg=stock` | `…-tuned<mb>-r<n>`; the budget is the digits after `tuned` and equals `gen0Budget` and `gen0_max_reported` in the record |
| scopes beat out of the box in 14 of 16 closed-loop rows, +3.1 % to +163.4 % (server ingest at 256 is level at −0.0 %); pause lower in all 16; committed lower in 9 of 16 (all four heavy rows, three of the four JSON API rows, both server ingest rows) | the closed-loop rows above | the same 16 pairs |
| 15 of 16 heap-limited rows ahead, +9.8 % to +177.4 %; server fortunes 256 at 48 MB −0.5 % | the heap-limit rows above | `svr-bgc-fortunes-c256-stock-lim48-r*` 74,816 against `svr-bgc-fortunes-c256-on-fix-nobackoff-lim48-r*` 74,446 |
| p99 lower in 11 of 16 fixed-load rows; the five losses (+120.0 %, +11.1 %, +62.4 %, +390.0 %, +110.3 %) | the fixed-load rows above | the same pairs |
| 99.75 to 99.98 % of scopes reset | every scoped row | `arena.resetShare`; the minimum is `svr-bgc-api-c64-on-fix-nobackoff-lim64-r*` at 0.99747, the maximum `wks-bgc-fortunes-l50-on-fix-nobackoff-r*` at 0.99979 |
| 145.2, 52.3, 20.9 and 10.9 KB allocated per request | the four shapes | `server.bytesPerRequest`, median per shape (148,700; 53,600; 21,360; 11,168 bytes) |
| fixed cost of about 0.3 microseconds per scope; 343.7 against 414.5 ns at 1 KB; 2,930.7 against 2,899.5 ns at 100 KB | notes (w.3), `ArenaEnterCostBench`, not a bench3 row | `STRIP-NOTES.md` (w.3) on `t3/arena-fixes`, table "Enter cost" |
| inert enter 354.9 to 88.4 ns at 12 threads; 45.3 to 88.4 ns from 1 to 12 threads; 2,020.7 ns no-`Open` at 1 KB | notes (w.4), `ArenaSiteEnterBench`, not a bench3 row | `STRIP-NOTES.md` (w.4), the 1/2/4/8/12-thread table |
| small shapes within 1.8 % of a same-session stock with the opt-in back-off; ingest −1.1 % and −1.8 %; server fortunes at 16 MB −8.9 % (51,046 against 56,057) | `cfg=on-fixsite` against `recheck-…-stock` | `…-on-fixsite-r*` and `…-on-fixsite-lim16-r*` against `recheck-…-stock-r*`; the cause's counters are in those records (`gen0Budget`, `server.gen0Count`, `peakCommittedBytes`) |
| client scheduler lateness: 1.25 ms median, 12.35 ms largest; due-to-send 1.49 ms median, 1,361.15 ms largest | the 80 fixed-load rows (5 configurations × 4 shapes × 2 rates × 2 GC modes) | median per row of `client.schedLagP99Us` and `client.sendLagP99Us`, then median and maximum of those 80 medians; the largest due-to-send is `wks-bgc-fortunes-l75-on-fix-nobackoff-r*` |
| odd repetitions (for example 50,704 against 65,679 req/s; 102.20 against 2.33 ms) | the rows named in `bench3.md` under "Odd repetitions" | the `-r<n>` records named there; they are kept in the medians |
| invalidated sets (no idle sample, contended, limit harness, ingest GET, dump under limit) | excluded folders, see "Invalidated sets" | `invalid-no-idle-sample/`, `invalid-contended/`, `invalid-limit-harness/`, `invalid-ingest-get/`, `invalid-dump-under-limit/`; no `ok` record from them is cited |
| acceptance counts and test-tree results | the campaign's output, not bench3 | `src/tests/GC/Arena/verify/acceptance.sh` output for `8877dae3d02` and the cleanup commits; notes (r) to (v) |
| every other number | the notes section cited next to it | — |

The draft's figures are this table's rows, rounded as shown there; the draft's record names are not
repeated, and its side-comparison section is the same `cfg=tuned` pairing.
