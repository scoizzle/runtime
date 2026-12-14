# Issue draft (not posted): arena scopes, API proposal

---

**Title:** [API Proposal]: ArenaScope, a scope whose allocations the GC can reset without a collection

### Background and motivation

Much server allocation is dead by the end of a synchronous stretch; the GC finds it one collection
at a time. An arena scope marks such a stretch: the thread allocates from GC regions of
its own, and at close the runtime resets them if nothing outside refers in, else folds them into
gen0. It is a hint: a reachable object is never freed. Four ASP.NET Core endpoints, 11–145 KB per
request, with and without a scope. **Stock:** .NET `6d574553e55`, defaults; server GC has DATAS
on. **Scopes:** `c2a2b8e3693` with `DOTNET_GCArenaScopes=1` and the opt-in back-off off.

| Shape, GC | Closed loop, req/s vs stock, 64 / 256 | Heap limit, req/s vs stock, 64 / 256 | Fixed-load p99 (50 % / 75 %) |
|---|--:|--:|---|
| Heavy, workstation | +149.5 / +163.4 % | +157.7 / +177.4 % | loses at 50 % (4.9 vs 2.2 ms) |
| Heavy, server | +49.1 / +60.2 % | +70.9 / +83.0 % | better |
| JSON API, workstation | +26.6 / +31.2 % | +28.1 / +32.1 % | better |
| JSON API, server | +7.5 / +7.2 % | +18.2 / +15.3 % | loses at 50 % (27.4 vs 5.6 ms) |
| Ingest, workstation | +9.0 / +19.2 % | +20.8 / +39.5 % | better |
| Ingest, server | +3.1 / −0.0 % | +12.5 / +9.8 % | loses at 75 % (325 vs 155 ms) |
| Fortunes, workstation | +6.9 / −2.5 % | +34.5 / +18.4 % | loses at 50 % and 75 % (8.0 vs 7.2; 1,366 vs 841 ms) |
| Fortunes, server | +16.0 / +8.7 % | +19.3 / −0.5 % | better |

Heap limit: 16–96 MB, from stock at a non-binding 16 GB limit (small catalogues). Losses:
workstation fortunes closed loop −2.5 %; server fortunes under 48 MB −0.5 %.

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

### Risks

- Safety: an escape record and a stack scan before any reset, with fatal checks in every build.
- About 0.3 microseconds of fixed cost per scope, so small shapes gain little.
- The opt-in back-off declines scopes at small sites; off by default, unused here.
- x64 Linux with regions only.
- Fewer gen0 collections, so finalizers run later (backstop: 1 GB of resets).

### Open questions

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding open scopes at every collection the permanent rule?

More in the
[design document](https://github.com/scoizzle/runtime/blob/arena-scopes-min/docs/design/features/arena-scopes.md).

<details>
<summary>Measurements</summary>

Medians of 3 or 4 runs; scopes use the default back-off off.

**Closed loop, workstation GC**

| Shape, in flight | Stock, req/s | Scopes, req/s (change) |
|---|--:|--:|
| Heavy, 64 | 13,542 | 33,790 (+149.5 %) |
| Heavy, 256 | 13,981 | 36,821 (+163.4 %) |
| JSON API, 64 | 13,638 | 17,271 (+26.6 %) |
| JSON API, 256 | 13,262 | 17,399 (+31.2 %) |
| Ingest, 64 | 28,771 | 31,367 (+9.0 %) |
| Ingest, 256 | 29,465 | 35,113 (+19.2 %) |
| Fortunes, 64 | 62,935 | 67,295 (+6.9 %) |
| Fortunes, 256 | 76,270 | 74,367 (−2.5 %) |

**Closed loop, server GC**

| Shape, in flight | Stock, req/s | Scopes, req/s (change) |
|---|--:|--:|
| Heavy, 64 | 23,146 | 34,521 (+49.1 %) |
| Heavy, 256 | 23,438 | 37,559 (+60.2 %) |
| JSON API, 64 | 16,317 | 17,542 (+7.5 %) |
| JSON API, 256 | 16,350 | 17,529 (+7.2 %) |
| Ingest, 64 | 30,748 | 31,714 (+3.1 %) |
| Ingest, 256 | 35,461 | 35,461 (−0.0 %) |
| Fortunes, 64 | 56,617 | 65,679 (+16.0 %) |
| Fortunes, 256 | 68,533 | 74,476 (+8.7 %) |

Scopes pause less in every heap-limited row (0.72–5.50 % vs 12.80–47.71 %).

**Heap limit, workstation GC**

| Shape, in flight, limit | Stock, req/s | Scopes, req/s (change) |
|---|--:|--:|
| Heavy, 64, 32 MB | 13,349 | 34,401 (+157.7 %) |
| Heavy, 256, 48 MB | 13,320 | 36,952 (+177.4 %) |
| JSON API, 64, 48 MB | 13,407 | 17,174 (+28.1 %) |
| JSON API, 256, 80 MB | 13,143 | 17,357 (+32.1 %) |
| Ingest, 64, 32 MB | 26,015 | 31,415 (+20.8 %) |
| Ingest, 256, 32 MB | 25,602 | 35,715 (+39.5 %) |
| Fortunes, 64, 16 MB | 49,701 | 66,868 (+34.5 %) |
| Fortunes, 256, 32 MB | 62,347 | 73,838 (+18.4 %) |

**Heap limit, server GC**

| Shape, in flight, limit | Stock, req/s | Scopes, req/s (change) |
|---|--:|--:|
| Heavy, 64, 80 MB | 20,012 | 34,202 (+70.9 %) |
| Heavy, 256, 96 MB | 20,626 | 37,752 (+83.0 %) |
| JSON API, 64, 64 MB | 14,858 | 17,568 (+18.2 %) |
| JSON API, 256, 80 MB | 14,848 | 17,117 (+15.3 %) |
| Ingest, 64, 48 MB | 28,092 | 31,590 (+12.5 %) |
| Ingest, 256, 48 MB | 32,876 | 36,100 (+9.8 %) |
| Fortunes, 64, 16 MB | 55,377 | 66,087 (+19.3 %) |
| Fortunes, 256, 48 MB | 74,816 | 74,446 (−0.5 %) |

**Fixed load, workstation GC**

| Shape, rate | Stock p99, ms (min–max) | Scopes p99, ms (min–max; change) |
|---|--:|--:|
| Heavy, 6,990 req/s | 2.24 (2.07–2.59) | 4.93 (1.54–11.37); +120.0 % |
| Heavy, 10,485 req/s | 3.33 (3.29–207.06) | 2.14 (2.14–9.31); −35.8 % |
| JSON API, 6,863 req/s | 3.02 (2.77–4.45) | 2.33 (2.05–102.20); −22.6 % |
| JSON API, 10,294 req/s | 174.03 (156.59–682.58) | 3.79 (3.49–3.93); −97.8 % |
| Ingest, 15,001 req/s | 4.86 (4.07–4.88) | 4.54 (4.50–4.59); −6.6 % |
| Ingest, 22,502 req/s | 925.68 (361.80–1,402.39) | 7.92 (7.86–24.16); −99.1 % |
| Fortunes, 38,740 req/s | 7.20 (6.73–43.56) | 8.00 (7.46–10.75); +11.1 % |
| Fortunes, 58,110 req/s | 841.06 (686.46–1,010.73) | 1,365.51 (1,350.84–1,575.97); +62.4 % |

**Fixed load, server GC**

| Shape, rate | Stock p99, ms (min–max) | Scopes p99, ms (min–max; change) |
|---|--:|--:|
| Heavy, 11,997 req/s | 59.25 (8.01–93.62) | 2.34 (2.11–2.42); −96.0 % |
| Heavy, 17,996 req/s | 1,347.09 (83.05–4,772.78) | 3.43 (3.38–3.87); −99.7 % |
| JSON API, 8,246 req/s | 5.60 (4.46–23.36) | 27.44 (4.77–38.83); +390.0 % |
| JSON API, 12,370 req/s | 586.00 (102.96–1,716.75) | 7.89 (7.80–9.80); −98.7 % |
| Ingest, 16,927 req/s | 26.59 (22.91–32.37) | 6.18 (5.83–44.73); −76.7 % |
| Ingest, 25,391 req/s | 154.51 (105.40–471.80) | 325.01 (287.15–554.65); +110.3 % |
| Fortunes, 34,733 req/s | 40.60 (8.28–58.63) | 6.90 (6.08–7.33); −83.0 % |
| Fortunes, 52,100 req/s | 576.42 (62.76–725.67) | 175.83 (13.46–256.34); −69.5 % |

**Side comparison: hand-tuned gen0**

It raised throughput and cut pause share in 7 of 8 workstation and 8 of 8 server rows.

| Shape | Workstation: stock → hand-tuned gen0, req/s (change; budget) | Server: stock → hand-tuned gen0, req/s (change; budget) |
|---|--:|--:|
| Heavy, 64 | 13,542 → 16,471 (+21.6 %; 8 MB) | 23,146 → 25,146 (+8.6 %; 48 MB) |
| Heavy, 256 | 13,981 → 11,702 (−16.3 %; 4 MB) | 23,438 → 25,338 (+8.1 %; 64 MB) |
| JSON API, 64 | 13,638 → 15,101 (+10.7 %; 8 MB) | 16,317 → 17,259 (+5.8 %; 48 MB) |
| JSON API, 256 | 13,262 → 14,495 (+9.3 %; 8 MB) | 16,350 → 17,432 (+6.6 %; 64 MB) |
| Ingest, 64 | 28,771 → 31,679 (+10.1 %; 24 MB) | 30,748 → 31,675 (+3.0 %; 48 MB) |
| Ingest, 256 | 29,465 → 34,368 (+16.6 %; 16 MB) | 35,461 → 35,636 (+0.5 %; 48 MB) |
| Fortunes, 64 | 62,935 → 70,606 (+12.2 %; 32 MB) | 56,617 → 69,716 (+23.1 %; 24 MB) |
| Fortunes, 256 | 76,270 → 76,731 (+0.6 %; 48 MB) | 68,533 → 76,078 (+11.0 %; 32 MB) |

All numbers: bench3 records that are ok, idle-guarded and hold no other lock.
</details>
