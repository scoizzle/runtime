# Issue draft (not posted): arena scopes, API proposal

*In dotnet/runtime's API proposal template. Not to be posted as it stands: the numbers are
preliminary.*

---

**Title:** [API Proposal]: ArenaScope, a scope whose allocations the GC can reset without a collection

Prototype and design:
[arena-scopes.md](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md)
on the fork branch `arena-scopes-min`.

### Background and motivation

Much server allocation is dead by the end of a stretch of synchronous code, such as building a
response, and the GC finds that out one gen0 collection at a time. An arena scope marks such a
stretch: the thread allocates from GC regions of its own, and at close the runtime either resets
them (nothing outside refers in: no collection, no charge to the gen0 budget) or folds them into
gen0 as if there had been no scope. It is a hint, not a manual lifetime: a reachable object is never
freed.

**Preliminary** `[numbers to be confirmed on sound hardware]`: requests per second at 256 in
flight, against stock in the same GC mode with a matched gen0 budget.

| GC and shape | stock, matched | scopes | change | time paused |
|---|--:|--:|--:|--:|
| Server, heavy request | 27,131 | 38,194 | +41 % | 14.7 % → 0.9 % |
| Server, `await` first | 23,726 | 31,070 | +31 % | 16.7 % → 1.0 % |
| Workstation, heavy request | 17,325 | 38,144 | 2.2× | 41.7 % → 2.4 % |
| Workstation, `await` first | 12,255 | 30,823 | 2.5× | 47.6 % → 2.9 % |

Peak memory is equal within each GC mode (−4 % to +5 %). About 145 KB allocated per request;
Release, background GC on, medians of 3.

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

- `Open()` returns an inactive value when no scope can open; disposing it does nothing.
- `Dispose()` closes only the scope it opened, on the thread that opened it.
- Switch: `DOTNET_GCArenaScopes=1`, off by default. In the prototype the type is internal.

### API Usage

```csharp
app.MapGet("/orders/{id}", async (int id, OrderStore store, HttpContext ctx) =>
{
    Order order = await store.LoadAsync(id);             // I/O first
    byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
    int length;
    using (ArenaScope.Open())
    {
        length = Render(order, buffer);                  // only bytes leave the scope
    }
    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, length));
    ArrayPool<byte>.Shared.Return(buffer);
});
```

### Alternative Designs

- JIT escape analysis (object stack allocation): it removes allocations the JIT proves never leave
  a method. Scopes cover whole call trees, library code and lifetimes known only at run time. The
  two compose: what the JIT stack-allocates never reaches a scope.
- A larger gen0 budget: that is the matched baseline above.
- Object pooling: code changes per type and a lifetime the runtime does not check.
- Regions without escape tracking: removed from the prototype, because a missed escape is a use
  after free.

### Risks

- Safety: two independent checks before any reset (a write-barrier escape record and a scan of the
  closing thread's roots), with fatal checks in every build.
- A fixed cost of about 0.3 microseconds per scope: for request-sized work.
- x64 Linux with regions only.
- Fewer gen0 collections, so finalizers run later; a backstop collects after 1 GB of resets.

### Open questions

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding every open scope at every collection acceptable as the permanent rule?
3. API name and namespace?

Costs, tests, the `await` and background GC rules, limitations and more questions: the
[design document](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md).
