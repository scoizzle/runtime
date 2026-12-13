# Issue draft (not posted): arena scopes, API proposal

*In the form of dotnet/runtime's API proposal template. Not to be posted as it stands: the numbers
are preliminary.*

---

**Title:** [API Proposal]: ArenaScope, a scope whose allocations the GC can reset without a collection

### Background and motivation

Much server allocation is dead by the end of a stretch of synchronous code, such as building a
response. The GC finds that out one gen0 collection at a time, and a larger gen0 budget only trades
the pause for memory.

An arena scope lets code mark such a stretch. While it is open, the thread's small allocations come
from GC regions of its own. At close the runtime either **resets** the scope (nothing outside refers
into it: the regions are emptied and reused, with no collection and no charge to the gen0 budget) or
**folds** it (the regions become ordinary gen0 regions, as if there had been no scope). It is a hint,
not a manual lifetime: a reachable object is never freed.

A prototype exists: https://github.com/scoizzle/runtime/tree/arena-scopes-min, with design, measurements and limitations in
[`docs/design/features/arena-scopes.md`](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md).

**Preliminary measurements.** An ASP.NET Core endpoint that allocates about 145 KB per request, its
synchronous work inside one scope; Release, background GC on, medians of 3. Each row compares with
stock in the same GC mode, its gen0 budget chosen to match the scoped run's peak memory. Requests/s:

| | stock, matched | scopes |
|---|--:|--:|
| Server GC, 256 in flight | 27,131 | 38,194 (+41 %) |
| Workstation GC, 256 in flight | 17,325 | 38,144 (2.2 times) |
| Workstation GC, `await` before the scope | 12,255 | 30,823 (2.5 times) |
| Server GC, `await` before the scope, 256 in flight | 23,726 | 31,070 (+31 %) |
| the same, 64 in flight | 13,935 | 15,839 (+14 %) |

First row: paused 0.9 % against 14.7 %, p99 14.0 against 20.3 ms, peak memory 236
against 230 MB.

`[numbers to be confirmed on sound hardware]` These were measured on one machine (load generator
included) that was later found to have an intermittent memory fault. They will be rerun on sound
hardware before posting.

### API Proposal

```csharp
namespace System.Runtime;

public readonly struct ArenaScope : IDisposable
{
    public static ArenaScope Open();
    public bool IsActive { get; }
    public void Dispose();
}
```

On the prototype branch the type, `Open` and `IsActive` are `internal` to CoreLib, with no reference
assembly entry; the proposal is to make them public as above.

- **`Open()`** opens a scope on the current thread and returns a value holding its token, a 64-bit
  number unique in the process. It returns an inactive value (token 0) when
  no scope can open: the feature is off, the platform is unsupported, a scope holding objects is
  already open on the thread, a background GC is running, or the thread's recent scopes kept
  escaping.
- **`Dispose()`** closes the current thread's scope only when the value's token is that scope's.
  Otherwise it does nothing: an inactive value, a copy disposed twice, a `Dispose` on another thread
  or after the method resumed elsewhere.
- There is no size hint and no way to ask whether a scope reset.
- **Switch:** `DOTNET_GCArenaScopes=1` (GC setting `GCArenaScopes`, off by default; no
  `runtimeconfig.json` name yet). With it off, `Open()` always returns an inactive value.

### API Usage

```csharp
// A handler: I/O first, then the scope around the synchronous work.
app.MapGet("/orders/{id}", async (int id, OrderStore store, HttpContext ctx) =>
{
    Order order = await store.LoadAsync(id);
    byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);   // rented outside the scope
    int length;
    using (ArenaScope.Open())
    {
        length = Render(order, buffer);                  // only bytes leave the scope
    }
    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, length));
    ArrayPool<byte>.Shared.Return(buffer);
});

// A batch loop: one scope per batch, not per item.
foreach (string[] batch in File.ReadLines(path).Chunk(1_000))
{
    using (ArenaScope.Open())
    {
        foreach (string line in batch)
            total += Parse(line).Amount;                 // only values leave the scope
    }
}

// Not this: the work is smaller than the scope's fixed cost, and `key` is still referenced, so it folds.
using (ArenaScope.Open()) { key = id.ToString(); }

// Not this: a scope around an await. It spills at the suspension; nothing resets.
using (ArenaScope.Open())
{
    Order order = await store.LoadAsync(id);
    return Render(order);
}
```

### Alternative Designs

- **A larger gen0 budget.** This is what the "stock, matched" column measures: stock tuned to the
  same peak memory.
- **Object pooling.** Code changes per type, a manual lifetime the runtime does not check, and no
  cover for allocations inside libraries. Not measured.
- **A region per request without escape tracking.** The prototype had such an unchecked mode and
  removed it: a missed escape there is a use after free.
- **Carrying a scope across `await`** (store and restore). Future work.
- **Scopes that keep working during a background GC.** Future work; it would change BGC marking.

### Risks

- **Safety.** A reset needs two independent checks to agree: a write-barrier flavour records any
  store of a scope object outside its region, and at close a check of the closing thread's roots (a
  conservative stack scan, then the GC's precise walk on any hit) must find nothing. Every
  collection folds every open scope before it marks, and no scope is open during a background GC, so
  the collector never sees an arena object.
- **How violations are caught.** The invariants have fatal checks in every build. Checked builds add
  an oracle that re-derives reachability at each reset, a poison mode that makes any use of reset
  memory fault, and hooks that break a rule on purpose to show its check fires. A test catalogue
  covers every kind of reference store C# can perform.
- **Outside the contract**, as for the GC today: references moved by raw memory writes.
- **Costs.** A fixed cost of about 0.3 microseconds per scope on one thread (a 1 KB microbenchmark:
  626 against 311 ns per iteration on workstation GC, 629 against 362 ns on server GC). A scope that
  always outlives a collection folds each time: 6 to 9 % on a loop built for it. With the switch on
  and no scope opened, 2.8 to 4.0 % more instructions per request, with requests per second inside
  stock's range. A thread whose scopes keep escaping stops opening them for its next 1,024 attempts.
- **Fewer collections.** A reset charges nothing to the gen0 budget, so finalizers and weak
  references wait longer; a backstop starts a gen0 GC after 1 GB of resets.
- **Platform scope.** x64 Linux with regions. Elsewhere, and under conservative stack scanning,
  `Open()` returns an inactive value.
- **Reviewable surface.** 47 product files change. The poison mode adds a hook in the PAL's SIGSEGV
  handler, in Checked and Debug builds only.
- **Version skew.** The GC interface's minor version goes from 10 to 14. The EE tests it before it
  calls an arena method or touches an arena field, so an older standalone GC runs with scopes off.
  No test covers that case.
- **Breaking changes.** None known: a new type, off by default.

### Open questions for the runtime team

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding every open scope at every collection acceptable as the permanent rule?
3. With the switch on, code that opens no scope still pays the escape test in the write barrier.
   Must the flavour be armed on demand?
4. The close check walks the closing thread's stack with the GC's callback outside a collection. Can
   the VM keep that contract?
5. Across `await` the prototype folds. Is carrying a scope across a suspension wanted?
6. API: name, namespace, size hint?
7. Scopes stand aside during a background GC. Keeping them working would change BGC marking (a
   combined barrier; the concurrent mark skips scope regions). Acceptable?
