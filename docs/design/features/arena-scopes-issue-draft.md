# Issue draft (not posted): arena scopes, API proposal

---

**Title:** [API Proposal]: ArenaScope, a scope whose allocations the GC can reset without a collection

### Background and motivation

Much server allocation is dead by the end of a synchronous stretch; the GC finds it one collection
at a time. An arena scope marks such a stretch: the thread allocates from GC regions of
its own, and at close the runtime resets them if nothing outside refers in, else folds them into
gen0. It is a hint: a reachable object is never freed. Four ASP.NET Core endpoints, 11–145 KB per
request, with and without a scope. **Stock:** .NET `6d574553e55`, defaults; server GC has DATAS
on. **Scopes:** `3d91900425e` (branch `arena-scopes-merged`) with `DOTNET_GCArenaScopes=1`; the
opt-in back-off is off by default and was not used. Linux x64, one campaign on 15 December 2026.

The scoped configuration was run as two independent repetition sets, A and B (B also sets
`DOTNET_GCArenaSiteBackoffBytes=0`, which is already the default, so A and B run the same code).
Each cell shows A (B); where they disagree, that is run-to-run spread.

| Shape, GC | Closed loop, req/s vs stock, 64 / 256 | Heap limit, req/s vs stock, 64 / 256 | Fixed-load p99 (50 % / 75 %) |
|---|--:|--:|---|
| Heavy, workstation | +146.4 / +163.0 % (+148.9 / +163.6 %) | +148.3 / +163.8 % (+154.1 / +162.2 %) | better in both sets |
| Heavy, server | +49.9 / +58.0 % (+51.1 / +54.9 %) | +66.4 / +74.6 % (+57.7 / +75.3 %) | better in both sets |
| JSON API, workstation | +27.3 / +34.7 % (+26.4 / +34.0 %) | +27.4 / +31.9 % (+27.2 / +30.1 %) | better in both sets |
| JSON API, server | +8.5 / +13.3 % (+6.3 / +13.6 %) | +16.6 / +17.7 % (+17.5 / +18.1 %) | better in both sets (75 %: 294 and 9.10 vs 374 ms) |
| Ingest, workstation | +14.8 / +26.3 % (+15.5 / +26.8 %) | +23.5 / +38.8 % (+23.7 / +39.0 %) | worse at 50 % in set A only (25.6 vs 8.97 ms; set B 5.19 ms) |
| Ingest, server | +2.7 / +4.9 % (+3.6 / +6.4 %) | +12.6 / +14.9 % (+12.8 / +14.6 %) | worse at 75 % in both sets (880 and 1,143 vs 122 ms) |
| Fortunes, workstation | +12.2 / +9.4 % (+12.8 / +11.4 %) | +52.1 / +32.7 % (+51.9 / +34.4 %) | worse at 75 % in both sets (1,414 and 1,016 vs 684 ms) |
| Fortunes, server | +28.8 / +2.4 % (+28.1 / +1.7 %) | +31.1 / +10.4 % (+29.8 / +11.6 %) | better in both sets |

Closed loop and heap limit: scopes ahead of stock in every row in both sets; the smallest gains are
server fortunes at 256 (+2.4 % / +1.7 %) and server ingest at 64 (+2.7 % / +3.6 %). Heap limit:
16–96 MB, from stock at a non-binding 16 GB limit (small catalogues). Fixed-load p99 is noisy: the
two identical sets give 25.6 and 5.19 ms for workstation ingest at 50 %, and 294 and 9.10 ms for
server JSON API at 75 %; stock server ingest at 75 % ranges from 115 to 778 ms over its three runs.
Read single fixed-load p99 cells as indicative, not as a measured difference.

Memory: peak memory rises on the smaller shapes and stays flat or falls on the heavy one. Closed loop, peak RSS: workstation +28 to +42 MB on
ingest and fortunes, −4 to +7 MB on heavy and JSON API; server −15 to +33 MB. Every heap-limited
row stayed under its limit with no out-of-memory.

The same endpoints on arm64 (Apple M4, macOS; same stock commit; scopes `20cf2422a2f`, the same
runtime as `3d91900425e` plus a test fix; medians of 3; macOS has no CPU pinning, so server and
client share all 10 cores and the figures are not comparable with the x64 ones):

| Shape, GC | Closed loop, req/s vs stock, 64 / 256 | Heap limit, req/s vs stock, 64 / 256 | Fixed-load p99 (50 % / 75 %) | Closed loop peak RSS, 64 / 256 |
|---|--:|--:|---|--:|
| Heavy, workstation | +138.8 / +150.1 % | +182.6 / +194.1 % | better | 226 → 240 / 241 → 243 MB |
| Heavy, server | +50.1 / +51.7 % | +65.5 / +63.7 % | better | 257 → 270 / 308 → 278 MB |
| JSON API, workstation | +16.4 / +16.3 % | +19.9 / +18.2 % | better | 226 → 252 / 250 → 272 MB |
| JSON API, server | +6.4 / +14.2 % | +13.8 / +15.1 % | better | 246 → 274 / 267 → 304 MB |
| Ingest, workstation | +7.6 / +18.0 % | +24.6 / +18.9 % | better | 220 → 261 / 227 → 253 MB |
| Ingest, server | +4.4 / +9.1 % | +8.0 / +12.3 % ¹ | better | 242 → 270 / 246 → 288 MB |
| Fortunes, workstation | +12.2 / +10.6 % | +34.5 / +29.3 % | better | 210 → 271 / 216 → 271 MB |
| Fortunes, server | +37.4 / +5.6 % | +37.9 / +11.7 % | better | 205 → 235 / 238 → 248 MB |

Scopes are ahead of stock in every throughput row and every fixed-load p99 row; GC pause share (closed loop and
heap limit) falls from 5.5–54 % to 0.7–6.5 %. Under the heap limit (16–112 MB) peak committed roughly doubles on the
small shapes (workstation fortunes 64: 14 → 28 MB) but stays under the limit. ¹ One of the three
scoped runs of this row stopped on the bulk-copy bug described under Risks (fixed since); the median
is of the other two.

The arm64 micro-benchmark (`ArenaBench`, iterations per second, median of 5):

| Shape | Stock, workstation | Stock, server | Scopes, workstation (vs stock workstation) | Scopes, server (vs stock server) |
|---|--:|--:|--:|--:|
| S1, 1 thread | 183,877 | 120,044 | 222,154 (+20.8 %) | 224,442 (+87.0 %) |
| S2, 12 threads | 125,214 | 251,460 | 771,097 (+515.8 %) | bimodal, about 660 k or 860–913 k: 2.6–3.6× stock server |
| S3, 256 threads | 17,797 | 3,354 | 19,965 (+12.2 %) | 20,414 (+508.7 %; +14.7 % vs stock workstation) |

Stock server GC collapses on S3 (507 gen2 GCs), so most of S3's server gain is stock's loss. With
the switch unset the port is within noise of stock workstation (S1 −1.8 %, S2 −0.4 %, S3 +0.9 %).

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
  One of those checks caught a bug in the arm64 campaign (1 of 144 runs with scopes): the escape scan after a
  bulk copy (`Array.Copy`, `Dictionary` growth) read a non-reference field, here a hash code and
  index, as a reference into another thread's idle region, and that thread's next scope stopped
  the process. Bookkeeping only, no object freed early; it affects x64 too. Fixed: the scan now
  marks only regions of the copying thread's own open scope, the only place a real reference to an
  unescaped region can point, whatever the copy's source (heap array, stack local or interpreter).
  A test covering heap and stack sources fails before the fix and passes after it.
- Memory: peak memory rises by tens of MB on the small shapes (see the tables). The cause is not
  yet measured. The region each thread keeps cached between scopes is probably not it: dropping
  the cache in an earlier design saved no memory, and a cached region commits only what recent
  scopes used.
- About 0.3 microseconds of fixed cost per scope, so small shapes gain little.
- The opt-in back-off declines scopes at small sites; off by default, unused here.
- Platforms: x64 Linux and arm64 Unix, with regions. arm64 is tested on macOS only; Linux arm64
  is built by the same code but untested. Windows is not implemented: scopes never open there.
- Fewer gen0 collections, so finalizers run later (backstop: 1 GB of resets).
- Library code that briefly parks the caller's objects in long-lived state makes every scope fold,
  because an escape record is never withdrawn. `Regex`'s `string` APIs do this (the input goes into
  the cached runner), constructed or source-generated: on this build every scope calling
  `Match(string)` or `IsMatch(string)` folds, and the wrong-hint rule then turns scopes off on that
  thread, so the cost is bounded but the gain is lost. The span APIs (`IsMatch`, `EnumerateMatches`,
  `Count` over `ReadOnlySpan<char>`) reset normally.

### Open questions

1. Would the GC take a reset-or-fold hint in principle?
2. Is folding open scopes at every collection the permanent rule?
3. Are library changes acceptable where library code parks the caller's objects (`Regex`'s `string`
   APIs first), so that scopes keep their gain, or is "use the span APIs inside a scope" guidance
   enough?

More in the
[design document](https://github.com/scoizzle/runtime/blob/arena-scopes-merged/docs/design/features/arena-scopes.md).

<details>
<summary>Measurements</summary>

Linux x64, AMD Ryzen 5 2600X under WSL2, load generator on the same machine. Medians of 3 or 4
runs. Stock `6d574553e55` out of the box; scopes `3d91900425e` in two independent repetition sets
of the same configuration, A and B (see above). The hand-tuned gen0 side comparison was not run on
this build and is not shown. Full tables:
[bench3-merged.md](https://github.com/scoizzle/runtime/blob/arena-scopes-merged/src/tests/GC/Arena/aspnet/results/bench3-merged.md);
arm64 ASP.NET:
[bench3-arm64.md](https://github.com/scoizzle/runtime/blob/arena-scopes-merged/src/tests/GC/Arena/aspnet/results/bench3-arm64.md);
arm64 micro-benchmark:
[arm64-merged.md](https://github.com/scoizzle/runtime/blob/arena-scopes-merged/src/tests/GC/Arena/aspnet/results/arm64-merged.md).

**Closed loop, workstation GC**

| Shape, in flight | Stock, req/s | Scopes A, req/s (change) | Scopes B, req/s (change) |
|---|--:|--:|--:|
| Heavy, 64 | 13,357 | 32,914 (+146.4 %) | 33,247 (+148.9 %) |
| Heavy, 256 | 13,716 | 36,068 (+163.0 %) | 36,153 (+163.6 %) |
| JSON API, 64 | 13,264 | 16,881 (+27.3 %) | 16,768 (+26.4 %) |
| JSON API, 256 | 12,778 | 17,207 (+34.7 %) | 17,128 (+34.0 %) |
| Ingest, 64 | 27,927 | 32,049 (+14.8 %) | 32,268 (+15.5 %) |
| Ingest, 256 | 28,936 | 36,551 (+26.3 %) | 36,701 (+26.8 %) |
| Fortunes, 64 | 69,076 | 77,498 (+12.2 %) | 77,921 (+12.8 %) |
| Fortunes, 256 | 78,025 | 85,335 (+9.4 %) | 86,930 (+11.4 %) |

**Closed loop, server GC**

| Shape, in flight | Stock, req/s | Scopes A, req/s (change) | Scopes B, req/s (change) |
|---|--:|--:|--:|
| Heavy, 64 | 22,002 | 32,976 (+49.9 %) | 33,237 (+51.1 %) |
| Heavy, 256 | 23,264 | 36,762 (+58.0 %) | 36,046 (+54.9 %) |
| JSON API, 64 | 15,681 | 17,009 (+8.5 %) | 16,663 (+6.3 %) |
| JSON API, 256 | 15,331 | 17,375 (+13.3 %) | 17,416 (+13.6 %) |
| Ingest, 64 | 31,154 | 31,984 (+2.7 %) | 32,267 (+3.6 %) |
| Ingest, 256 | 34,649 | 36,351 (+4.9 %) | 36,865 (+6.4 %) |
| Fortunes, 64 | 59,616 | 76,780 (+28.8 %) | 76,384 (+28.1 %) |
| Fortunes, 256 | 83,654 | 85,671 (+2.4 %) | 85,062 (+1.7 %) |

Scopes pause less in every heap-limited row (0.95–6.65 % vs 12.7–47.5 %).

**Heap limit, workstation GC**

| Shape, in flight, limit | Stock, req/s | Scopes A, req/s (change) | Scopes B, req/s (change) |
|---|--:|--:|--:|
| Heavy, 64, 32 MB | 13,207 | 32,798 (+148.3 %) | 33,557 (+154.1 %) |
| Heavy, 256, 48 MB | 13,825 | 36,473 (+163.8 %) | 36,248 (+162.2 %) |
| JSON API, 64, 48 MB | 13,288 | 16,933 (+27.4 %) | 16,897 (+27.2 %) |
| JSON API, 256, 80 MB | 12,981 | 17,121 (+31.9 %) | 16,888 (+30.1 %) |
| Ingest, 64, 32 MB | 25,680 | 31,727 (+23.5 %) | 31,763 (+23.7 %) |
| Ingest, 256, 32 MB | 25,894 | 35,930 (+38.8 %) | 36,003 (+39.0 %) |
| Fortunes, 64, 16 MB | 50,557 | 76,885 (+52.1 %) | 76,815 (+51.9 %) |
| Fortunes, 256, 32 MB | 65,215 | 86,548 (+32.7 %) | 87,630 (+34.4 %) |

**Heap limit, server GC**

| Shape, in flight, limit | Stock, req/s | Scopes A, req/s (change) | Scopes B, req/s (change) |
|---|--:|--:|--:|
| Heavy, 64, 80 MB | 19,946 | 33,193 (+66.4 %) | 31,460 (+57.7 %) |
| Heavy, 256, 96 MB | 20,912 | 36,503 (+74.6 %) | 36,666 (+75.3 %) |
| JSON API, 64, 64 MB | 14,440 | 16,841 (+16.6 %) | 16,968 (+17.5 %) |
| JSON API, 256, 80 MB | 14,667 | 17,260 (+17.7 %) | 17,324 (+18.1 %) |
| Ingest, 64, 48 MB | 28,228 | 31,784 (+12.6 %) | 31,839 (+12.8 %) |
| Ingest, 256, 48 MB | 31,659 | 36,373 (+14.9 %) | 36,297 (+14.6 %) |
| Fortunes, 64, 16 MB | 58,480 | 76,683 (+31.1 %) | 75,882 (+29.8 %) |
| Fortunes, 256, 48 MB | 78,790 | 87,012 (+10.4 %) | 87,939 (+11.6 %) |

**Fixed load, workstation GC** (p99 from the scheduled send time, ms, median (min–max) of 3 runs)

| Shape, rate | Stock p99 | Scopes A p99 | Scopes B p99 |
|---|--:|--:|--:|
| Heavy, 6,990 req/s | 2.25 (2.16–2.46) | 1.80 (1.57–2.09) | 1.67 (1.58–1.76) |
| Heavy, 10,485 req/s | 19.7 (8.14–45.3) | 2.31 (2.24–3.18) | 2.37 (2.11–4.00) |
| JSON API, 6,863 req/s | 13.9 (2.76–63.1) | 2.84 (2.66–2.84) | 2.31 (2.27–3.64) |
| JSON API, 10,294 req/s | 320 (71.1–733) | 4.47 (4.23–4.79) | 5.20 (4.65–65.0) |
| Ingest, 15,001 req/s | 8.97 (4.19–26.9) | 25.6 (3.55–26.8) | 5.19 (3.46–8.26) |
| Ingest, 22,502 req/s | 537 (463–663) | 368 (6.83–555) | 438 (8.86–444) |
| Fortunes, 38,740 req/s | 5.74 (5.27–31.9) | 5.28 (5.20–10.2) | 5.66 (5.33–6.05) |
| Fortunes, 58,110 req/s | 684 (260–736) | 1,414 (1,194–1,447) | 1,016 (928–1,285) |

**Fixed load, server GC** (same units)

| Shape, rate | Stock p99 | Scopes A p99 | Scopes B p99 |
|---|--:|--:|--:|
| Heavy, 11,997 req/s | 17.4 (4.57–71.3) | 2.28 (2.26–2.54) | 2.39 (2.20–2.42) |
| Heavy, 17,996 req/s | 16.3 (15.8–17.9) | 4.53 (3.32–17.2) | 2.91 (2.86–3.23) |
| JSON API, 8,246 req/s | 21.1 (4.73–632) | 3.62 (2.69–26.6) | 2.86 (2.64–2.95) |
| JSON API, 12,370 req/s | 374 (14.1–488) | 294 (6.87–295) | 9.10 (6.17–387) |
| Ingest, 16,927 req/s | 11.0 (5.78–283) | 3.82 (3.72–28.1) | 4.38 (3.57–4.93) |
| Ingest, 25,391 req/s | 122 (115–778) | 880 (816–1,141) | 1,143 (673–1,182) |
| Fortunes, 34,733 req/s | 49.0 (9.26–638) | 6.11 (5.24–9.82) | 5.46 (5.14–134) |
| Fortunes, 52,100 req/s | 657 (543–2,543) | 401 (26.5–629) | 274 (33.1–305) |

Many fixed-load ranges span an order of magnitude within one configuration; the A and B columns run
the same code. Scopes' p99 is worse than stock's on workstation ingest at 50 % (set A only),
workstation fortunes at 75 % (both sets) and server ingest at 75 % (both sets).

All numbers: the bench3-merged records, tabulated by the bench3 table generator.
</details>
