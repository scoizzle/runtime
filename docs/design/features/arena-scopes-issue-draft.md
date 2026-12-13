# Issue draft (not posted): arena scopes, API proposal

*In dotnet/runtime's API proposal template. Not to be posted as it stands: the numbers are
preliminary.*

---

**Title:** [API Proposal]: ArenaScope, a scope whose allocations the GC can reset without a collection

Prototype and design:
[arena-scopes.md](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md)
on the fork branch `arena-scopes-min`.

### Background and motivation

Much server allocation is dead by the end of a stretch of synchronous code, and the GC finds that
out one gen0 collection at a time. An arena scope marks such a stretch: the thread allocates from GC
regions of its own, and at close the runtime either resets them (nothing outside refers in: no
collection, no gen0 charge) or folds them into gen0 as if there had been no scope. It is a hint, not
a manual lifetime: a reachable object is never freed.

The benefit scales with what a request allocates: large for allocation-heavy request work, 16 to
24 % for a typical JSON API under workstation GC, none below about 20 KB per request. Time paused
drops in 13 of the 16 rows.

**Preliminary** `[numbers to be confirmed on sound hardware]`: ASP.NET Core endpoints against stock
in the same GC mode with a matched gen0 budget, at 64 and 256 in flight.

| Request, KB allocated | GC | requests/s, % | paused %, matched → scopes |
|---|---|--:|--:|
| Heavy (synthetic), 145 | workstation | +101 to +126 | 38–41 → 1.6–2.4 |
| | server | +32 to +43 | 10–14 → 0.6–0.8 |
| JSON API page, 52 | workstation | +16 to +24 | 14–19 → 1.6–2.2 |
| | server | +0 to +2 | 2.7–4.5 → 0.9–1.2 |
| Ingest POST, 21 | workstation | −2 to +3 | 2.6–9.1 → 1.9–3.3 |
| | server | +0 to +1 | 2.9–4.2 → 1.4–1.8 |
| Fortunes, 11 | workstation | −1.5 to −2 | 2.6–5.3 → 2.7–4.9 |
| | server | −3 to −4, worse p99 | 2.8–5.3 → 4.0–7.7 |

Fortunes is under investigation. Release, background GC on, medians of 3 to 6 runs.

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

- `Open()` returns an inactive value when no scope can open.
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

- JIT escape analysis: it removes allocations the JIT proves never leave a method; scopes cover
  whole call trees, library code and run-time lifetimes, and the two compose.
- A larger gen0 budget: that is the matched baseline above.
- Object pooling: code changes per type, and an unchecked lifetime.
- Regions without escape tracking: removed, because a missed escape is a use after free.

### Risks

- Safety: two independent checks before any reset (a write-barrier escape record, a scan of the
  closing thread's roots), with fatal checks in every build.
- A fixed cost of about 0.3 microseconds per scope, and no gain for small requests.
- x64 Linux with regions only.
- Fewer gen0 collections, so finalizers run later (backstop: 1 GB of resets).

### Open questions

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding every open scope at every collection acceptable as the permanent rule?
3. Is the gain for allocation-heavy request work worth the mechanism's cost?
4. API name and namespace?

Costs, tests, limitations and more questions: the
[design document](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md).
