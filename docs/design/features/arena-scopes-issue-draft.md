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
regions of its own, and at close the runtime resets them if nothing outside refers in (no
collection, no gen0 charge) and otherwise folds them into gen0. It is a hint, not a manual lifetime:
a reachable object is never freed.

**Preliminary** `[numbers to be confirmed on sound hardware]`: ASP.NET Core endpoints, requests per
second with scopes, ranges across 64 and 256 in flight.

**Out of the box:** stock .NET at its default GC settings. **Tuned:** stock .NET with its gen0
budget (`DOTNET_GCgen0size` only) set per row to match the scoped run's peak memory.

| Request, KB | workstation GC, req/s vs tuned | server GC, req/s vs tuned |
|---|--:|--:|
| Heavy, 145 | +101 to +126 % | +32 to +43 % |
| JSON API, 52 | +16 to +24 % | +0 to +2 % |
| Ingest, 21 | −2 to +3 % | +0 to +1 % |
| Fortunes, 11 | −1.5 to −2 % | −3 to −4 % |

Scopes beat out of the box in every row (+1 % to +168 % requests per second) and pause less in all
16; on the small shapes part of that is memory. The full tables are at the end. The tuned rows are
being rerun with a fixed gen0 budget (smallest = largest), and the figures will be updated.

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
- A larger gen0 budget: that is the tuned baseline above.
- Object pooling: code changes per type, and an unchecked lifetime.
- Regions without escape tracking: removed, because a missed escape is a use after free.

### Risks

- Safety: two independent checks before any reset (a write-barrier escape record, a scan of the
  closing thread's roots), with fatal checks in every build.
- A fixed cost of about 0.3 microseconds per scope, and no gain over tuned for small requests.
- x64 Linux with regions only.
- Fewer gen0 collections, so finalizers run later (backstop: 1 GB of resets).

### Open questions

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding every open scope at every collection acceptable as the permanent rule?
3. Is the gain for allocation-heavy request work worth the mechanism's cost?
4. API name and namespace?

More in the
[design document](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md).

<details>
<summary>Measurements: throughput, time paused and peak memory</summary>

Preliminary `[numbers to be confirmed on sound hardware]`. Ranges are across 64 and 256 in flight.
Heavy is a synthetic endpoint. Tuned is the power-of-two gen0 budget (`DOTNET_GCgen0size`, the only
setting changed) whose peak memory is closest to the scoped run (stock's better result where two
tie). It answers "just give the GC more memory"; it is not set by default and has to be chosen per
workload. That setting is the smallest gen0 budget, so the budget was not fixed; the tuned rows are
being rerun with a fixed one and the figures will be updated.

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

**Peak memory, MB (RSS / committed)**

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

The memory tables show that scopes use more memory than out of the box on the small shapes: 7 to
38 MB more peak RSS on fortunes, 23 to 28 MB on ingest, and 15 and 38 MB on the JSON API under
server GC. Part of the out-of-the-box gain there is memory; the tuned column is the like-for-like
one.

Fortunes against tuned, where p99 is also worse, is under investigation. Medians of 3 to 6 runs.

</details>
