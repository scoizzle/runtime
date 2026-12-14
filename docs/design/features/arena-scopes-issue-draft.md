# Issue draft (not posted): arena scopes, API proposal

*In dotnet/runtime's API proposal template.*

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

The prototype is one build, Linux x64 with regions. With the per-call-site size back-off off, its
default, that build (`c2a2b8e3693`) is the same code path as the branch head `f9417d166aa`: the
head's only extra work is the back-off's inert-site path, which the default does not execute.

### What it is worth

Four ASP.NET Core endpoints, each run with and without a scope around its synchronous work: a
synthetic heavy order (145 KB allocated per request), a JSON API page (52 KB), an ingest POST
(21 KB) and fortunes (11 KB).

**Out of the box:** stock .NET (`6d574553e55`) at its default GC settings; server GC has DATAS on
(`GCDynamicAdaptationMode=1`). **Scopes:** `c2a2b8e3693` with `DOTNET_GCArenaScopes=1` and the
per-call-site back-off off (`DOTNET_GCArenaSiteBackoffBytes=0`, the default). **Hand-tuned gen0:**
stock with a fixed gen0 budget, a separate comparison at the end.

| Shape, KB allocated per request | Workstation GC, req/s at 64 / 256 in flight | Server GC, req/s at 64 / 256 in flight | Where scopes lose |
|---|--:|--:|---|
| Heavy, 145 | +152.7 % / +163.4 % | +51.2 % / +56.5 % | p99 at 50 % fixed load: 4.9 vs 2.2 ms (workstation) |
| JSON API, 52 | +25.8 % / +27.8 % | +6.5 % / +7.3 % | p99 at 50 % fixed load: 27.4 vs 5.6 ms (server) |
| Ingest, 21 | +7.4 % / +17.0 % | +1.0 % / +3.8 % | p99 at 75 % fixed load: 325 vs 155 ms (server) |
| Fortunes, 11 | +6.2 % / −4.0 % | +15.0 % / +7.8 % | −4.0 % at 256 in flight (workstation); p99 at 50 % and 75 % fixed load (workstation); −0.5 % under a 48 MB heap limit (server) |

Scopes beat out of the box in 15 of the 16 closed-loop rows, by 1.0 % to 163.4 % requests per
second, and pause less in all 16. On the small shapes part of the gain is memory: peak resident
memory is up to 41 MB higher on fortunes and 23 MB on ingest; committed memory is lower than stock
in 10 of the 16 rows. Under a heap hard limit of 16 to 96 MB, taken from stock's own peak committed,
scopes are ahead in 15 of 16 rows (+9.8 % to +177.4 %) and the one loss is −0.5 %. At fixed load the
p99 is lower with scopes in 11 of 16 rows; the five losses are in the table above. The full tables
are at the end.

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
- A larger gen0 budget: that is the hand-tuned baseline at the end.
- Object pooling: code changes per type, and an unchecked lifetime.
- Regions without escape tracking: removed, because a missed escape is a use after free.

### Risks

- Safety: two independent checks before any reset (a write-barrier escape record, a scan of the
  closing thread's roots), with fatal checks in every build.
- A fixed cost of about 0.3 microseconds per scope, and no gain over hand-tuned gen0 for small
  requests.
- The opt-in per-call-site back-off (`GCArenaSiteBackoffBytes`) makes the small shapes stock-like by
  declining to open scopes; it is off by default, and none of the numbers here use it.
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
<summary>Measurements: throughput, memory, fixed-load latency and a heap limit</summary>

Every row is a median of 3 or 4 repetitions. Cells for scopes and hand-tuned gen0 carry the minimum
and maximum across the repetitions and n; the out-of-the-box cells are the median only. The heap hard
limit is out-of-the-box stock's own peak committed memory under the same harness, rounded up to
16 MB. A fixed-load row is an open loop at 50 % or 75 % of out-of-the-box stock's largest closed-loop
rate; p99 is measured from the scheduled send time. Scopes set the per-call-site back-off off
(`DOTNET_GCArenaSiteBackoffBytes=0`, the default), so these are the branch head's code path.

**Closed loop, workstation GC**

| Shape, in flight | Out of the box, req/s | Scopes, req/s (min–max; n; change) | Peak RSS / committed, MB: out of the box → scopes |
|---|--:|--:|--:|
| Heavy, 64 | 13,372 req/s | 33,790 req/s (33,711–34,397; n=3; +152.7 %) | 176 / 170 → 172 / 162 MB |
| Heavy, 256 | 13,980 req/s | 36,821 req/s (36,722–37,616; n=3; +163.4 %) | 182 / 175 → 175 / 165 MB |
| JSON API, 64 | 13,726 req/s | 17,271 req/s (16,804–17,455; n=3; +25.8 %) | 177 / 177 → 179 / 173 MB |
| JSON API, 256 | 13,610 req/s | 17,399 req/s (17,058–17,704; n=3; +27.8 %) | 196 / 202 → 193 / 200 MB |
| Ingest, 64 | 29,197 req/s | 31,367 req/s (30,390–31,756; n=4; +7.4 %) | 167 / 157 → 190 / 172 MB |
| Ingest, 256 | 30,002 req/s | 35,113 req/s (34,954–35,394; n=3; +17.0 %) | 174 / 163 → 196 / 180 MB |
| Fortunes, 64 | 63,354 req/s | 67,295 req/s (66,290–69,307; n=3; +6.2 %) | 160 / 155 → 201 / 176 MB |
| Fortunes, 256 | 77,480 req/s | 74,367 req/s (71,979–74,373; n=3; −4.0 %) | 166 / 160 → 200 / 176 MB |

**Closed loop, server GC**

| Shape, in flight | Out of the box, req/s | Scopes, req/s (min–max; n; change) | Peak RSS / committed, MB: out of the box → scopes |
|---|--:|--:|--:|
| Heavy, 64 | 22,838 req/s | 34,521 req/s (34,194–34,994; n=3; +51.2 %) | 224 / 217 → 202 / 187 MB |
| Heavy, 256 | 23,994 req/s | 37,559 req/s (36,984–38,125; n=3; +56.5 %) | 233 / 224 → 225 / 201 MB |
| JSON API, 64 | 16,464 req/s | 17,542 req/s (15,858–17,649; n=4; +6.5 %) | 209 / 208 → 212 / 197 MB |
| JSON API, 256 | 16,338 req/s | 17,529 req/s (17,443–17,876; n=4; +7.3 %) | 230 / 234 → 246 / 243 MB |
| Ingest, 64 | 31,395 req/s | 31,714 req/s (31,316–31,906; n=4; +1.0 %) | 202 / 191 → 208 / 186 MB |
| Ingest, 256 | 34,149 req/s | 35,461 req/s (35,236–35,627; n=4; +3.8 %) | 190 / 179 → 210 / 186 MB |
| Fortunes, 64 | 57,121 req/s | 65,679 req/s (50,704–67,488; n=3; +15.0 %) | 156 / 150 → 181 / 168 MB |
| Fortunes, 256 | 69,109 req/s | 74,476 req/s (70,909–75,487; n=4; +7.8 %) | 182 / 174 → 189 / 176 MB |

**Heap hard limit, workstation GC**

| Shape, in flight, heap limit | Out of the box, req/s | Scopes, req/s (min–max; n; change) | Pause share: out of the box → scopes, % |
|---|--:|--:|--:|
| Heavy, 64, 32 MB | 13,349 req/s | 34,401 req/s (33,775–34,579; n=3; +157.7 %) | 46.33 → 1.71 % |
| Heavy, 256, 48 MB | 13,320 req/s | 36,952 req/s (34,388–37,519; n=3; +177.4 %) | 47.71 → 2.31 % |
| JSON API, 64, 48 MB | 13,407 req/s | 17,174 req/s (16,338–17,608; n=3; +28.1 %) | 22.85 → 1.63 % |
| JSON API, 256, 80 MB | 13,143 req/s | 17,357 req/s (17,247–17,486; n=3; +32.1 %) | 26.83 → 2.21 % |
| Ingest, 64, 32 MB | 26,015 req/s | 31,415 req/s (31,391–31,502; n=3; +20.8 %) | 23.34 → 2.68 % |
| Ingest, 256, 32 MB | 25,602 req/s | 35,715 req/s (34,976–35,805; n=3; +39.5 %) | 34.59 → 3.76 % |
| Fortunes, 64, 16 MB | 49,701 req/s | 66,868 req/s (65,953–67,151; n=3; +34.5 %) | 36.94 → 5.19 % |
| Fortunes, 256, 32 MB | 62,347 req/s | 73,838 req/s (71,542–73,882; n=3; +18.4 %) | 41.16 → 5.50 % |

**Heap hard limit, server GC**

| Shape, in flight, heap limit | Out of the box, req/s | Scopes, req/s (min–max; n; change) | Pause share: out of the box → scopes, % |
|---|--:|--:|--:|
| Heavy, 64, 80 MB | 20,012 req/s | 34,202 req/s (33,856–34,356; n=3; +70.9 %) | 25.64 → 0.72 % |
| Heavy, 256, 96 MB | 20,626 req/s | 37,752 req/s (37,005–37,914; n=3; +83.0 %) | 30.08 → 0.95 % |
| JSON API, 64, 64 MB | 14,858 req/s | 17,568 req/s (17,432–17,664; n=3; +18.2 %) | 12.80 → 1.34 % |
| JSON API, 256, 80 MB | 14,848 req/s | 17,117 req/s (17,045–17,447; n=3; +15.3 %) | 14.86 → 1.00 % |
| Ingest, 64, 48 MB | 28,092 req/s | 31,590 req/s (31,223–32,278; n=3; +12.5 %) | 14.51 → 1.99 % |
| Ingest, 256, 48 MB | 32,876 req/s | 36,100 req/s (35,969–36,189; n=3; +9.8 %) | 15.52 → 2.21 % |
| Fortunes, 64, 16 MB | 55,377 req/s | 66,087 req/s (65,419–66,519; n=3; +19.3 %) | 25.91 → 4.43 % |
| Fortunes, 256, 48 MB | 74,816 req/s | 74,446 req/s (74,340–74,862; n=3; −0.5 %) | 19.06 → 3.01 % |

**Fixed load, workstation GC**

| Shape, request rate | Out of the box: p99 ms (min–max; n); pause share, % | Scopes: p99 ms (min–max; n); pause share, % | p99 change |
|---|--:|--:|--:|
| Heavy, 6,990 req/s | 2.24 ms (2.07–2.59; n=3); 16.75 % | 4.93 ms (1.54–11.37; n=3); 0.29 % | +120.0 % |
| Heavy, 10,485 req/s | 3.33 ms (3.29–207.06; n=3); 28.12 % | 2.14 ms (2.14–9.31; n=3); 0.48 % | −35.8 % |
| JSON API, 6,863 req/s | 3.02 ms (2.77–4.45; n=3); 9.26 % | 2.33 ms (2.05–102.20; n=3); 0.54 % | −22.6 % |
| JSON API, 10,294 req/s | 174.03 ms (156.59–682.58; n=3); 15.86 % | 3.79 ms (3.49–3.93; n=3); 0.89 % | −97.8 % |
| Ingest, 15,001 req/s | 4.86 ms (4.07–4.88; n=3); 10.43 % | 4.54 ms (4.50–4.59; n=3); 0.85 % | −6.6 % |
| Ingest, 22,502 req/s | 925.68 ms (361.80–1,402.39; n=3); 20.48 % | 7.92 ms (7.86–24.16; n=3); 1.61 % | −99.1 % |
| Fortunes, 38,740 req/s | 7.20 ms (6.73–43.56; n=3); 13.64 % | 8.00 ms (7.46–10.75; n=3); 1.93 % | +11.1 % |
| Fortunes, 58,110 req/s | 841.06 ms (686.46–1,010.73; n=3); 26.58 % | 1,365.51 ms (1,350.84–1,575.97; n=3); 3.28 % | +62.4 % |

**Fixed load, server GC**

| Shape, request rate | Out of the box: p99 ms (min–max; n); pause share, % | Scopes: p99 ms (min–max; n); pause share, % | p99 change |
|---|--:|--:|--:|
| Heavy, 11,997 req/s | 59.25 ms (8.01–93.62; n=3); 14.02 % | 2.34 ms (2.11–2.42; n=3); 0.20 % | −96.0 % |
| Heavy, 17,996 req/s | 1,347.09 ms (83.05–4,772.78; n=3); 23.53 % | 3.43 ms (3.38–3.87; n=3); 0.33 % | −99.7 % |
| JSON API, 8,246 req/s | 5.60 ms (4.46–23.36; n=3); 5.27 % | 27.44 ms (4.77–38.83; n=3); 0.51 % | +390.0 % |
| JSON API, 12,370 req/s | 586.00 ms (102.96–1,716.75; n=3); 10.42 % | 7.89 ms (7.80–9.80; n=3); 0.83 % | −98.7 % |
| Ingest, 16,927 req/s | 26.59 ms (22.91–32.37; n=3); 5.00 % | 6.18 ms (5.83–44.73; n=3); 0.82 % | −76.7 % |
| Ingest, 25,391 req/s | 154.51 ms (105.40–471.80; n=3); 8.98 % | 325.01 ms (287.15–554.65; n=3); 1.41 % | +110.3 % |
| Fortunes, 34,733 req/s | 40.60 ms (8.28–58.63; n=3); 5.64 % | 6.90 ms (6.08–7.33; n=3); 1.09 % | −83.0 % |
| Fortunes, 52,100 req/s | 576.42 ms (62.76–725.67; n=3); 3.97 % | 175.83 ms (13.46–256.34; n=3); 1.79 % | −69.5 % |

**Side comparison: hand-tuned gen0**

Stock with a fixed gen0 budget (the smallest and largest budget set to the same power of two),
matched per row on the scoped run's peak resident memory. It is not a default and has to be chosen
per workload. Few production services tune the GC beyond their host's defaults, so scopes have to
win with no configuration change; that is why out of the box is the headline above and this is a
separate comparison. Under server GC it raised throughput and cut pause share in every row; under
workstation GC it raised throughput in 6 of 8 rows and cut pause share in 7 of 8.

| GC, shape, in flight | Out of the box: req/s; paused %; peak RSS / committed, MB | Hand-tuned gen0: req/s (min–max; n; change); paused %; budget; peak RSS / committed, MB | Change in req/s |
|---|--:|--:|--:|
| Workstation, Heavy, 64 | 13,372 req/s; 44.62 %; 176 / 170 MB | 16,471 req/s (16,350–16,548; n=3; +23.2 %; 37.07 %; 8 MB; 174 / 167 MB) | +23.2 % |
| Workstation, Heavy, 256 | 13,980 req/s; 46.98 %; 182 / 175 MB | 11,702 req/s (11,175–12,014; n=3; −16.3 %; 52.23 %; 4 MB; 183 / 173 MB) | −16.3 % |
| Workstation, JSON API, 64 | 13,726 req/s; 22.02 %; 177 / 177 MB | 15,101 req/s (14,038–15,373; n=3; +10.0 %; 14.36 %; 8 MB; 178 / 177 MB) | +10.0 % |
| Workstation, JSON API, 256 | 13,610 req/s; 26.78 %; 196 / 202 MB | 14,495 req/s (12,316–14,974; n=3; +6.5 %; 19.61 %; 8 MB; 198 / 205 MB) | +6.5 % |
| Workstation, Ingest, 64 | 29,197 req/s; 16.78 %; 167 / 157 MB | 31,679 req/s (30,923–33,000; n=4; +8.5 %; 3.32 %; 24 MB; 188 / 178 MB) | +8.5 % |
| Workstation, Ingest, 256 | 30,002 req/s; 27.25 %; 174 / 163 MB | 34,368 req/s (34,300–35,407; n=3; +14.6 %; 8.94 %; 16 MB; 187 / 178 MB) | +14.6 % |
| Workstation, Fortunes, 64 | 63,354 req/s; 14.89 %; 160 / 155 MB | 70,606 req/s (61,157–72,038; n=4; +11.4 %; 2.21 %; 32 MB; 187 / 181 MB) | +11.4 % |
| Workstation, Fortunes, 256 | 77,480 req/s; 33.18 %; 166 / 160 MB | 76,731 req/s (75,316–78,897; n=3; −1.0 %; 2.87 %; 48 MB; 210 / 205 MB) | −1.0 % |
| Server, Heavy, 64 | 22,838 req/s; 19.71 %; 224 / 217 MB | 25,146 req/s (24,819–25,693; n=3; +10.1 %; 14.75 %; 48 MB; 211 / 204 MB) | +10.1 % |
| Server, Heavy, 256 | 23,994 req/s; 20.45 %; 233 / 224 MB | 25,338 req/s (25,227–26,451; n=3; +5.6 %; 17.49 %; 64 MB; 230 / 224 MB) | +5.6 % |
| Server, JSON API, 64 | 16,464 req/s; 8.35 %; 209 / 208 MB | 17,259 req/s (17,225–17,646; n=4; +4.8 %; 3.48 %; 48 MB; 222 / 220 MB) | +4.8 % |
| Server, JSON API, 256 | 16,338 req/s; 12.79 %; 230 / 234 MB | 17,432 req/s (17,271–17,664; n=4; +6.7 %; 2.38 %; 64 MB; 291 / 296 MB) | +6.7 % |
| Server, Ingest, 64 | 31,395 req/s; 5.14 %; 202 / 191 MB | 31,675 req/s (31,533–32,596; n=4; +0.9 %; 1.90 %; 48 MB; 218 / 208 MB) | +0.9 % |
| Server, Ingest, 256 | 34,149 req/s; 10.08 %; 190 / 179 MB | 35,636 req/s (33,620–37,550; n=4; +4.4 %; 2.91 %; 48 MB; 217 / 207 MB) | +4.4 % |
| Server, Fortunes, 64 | 57,121 req/s; 25.90 %; 156 / 150 MB | 69,716 req/s (67,213–70,632; n=3; +22.0 %; 3.09 %; 24 MB; 180 / 173 MB) | +22.0 % |
| Server, Fortunes, 256 | 69,109 req/s; 10.05 %; 182 / 174 MB | 76,078 req/s (74,379–78,771; n=4; +10.1 %; 4.42 %; 32 MB; 193 / 185 MB) | +10.1 % |

Every number above comes from a bench3 record that is ok and has no other lock holder; the design
document maps each one to its record names and query.

</details>
