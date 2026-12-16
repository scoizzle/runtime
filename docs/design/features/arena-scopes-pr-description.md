# [Research prototype, not for merge] Arena scopes: allocation scopes the GC can reset without a collection

**Research prototype, not for merge.** A measurement vehicle for a design discussion: x64 Linux and
arm64 Unix with regions (arm64 tested on macOS only; Linux arm64 untested; Windows not implemented,
scopes never open), off by default, internal.

## The problem

Much server allocation is dead by the end of a synchronous stretch; the GC finds it one collection
at a time. An arena scope marks such a stretch so the thread allocates from regions of its own. At
close the runtime resets them if nothing outside refers in (no collection, nothing charged to
gen0), else folds them into gen0. It is a hint, like `GC.TryStartNoGCRegion`, not a manual
lifetime: a reachable object is never freed.

## The API

```csharp
using (ArenaScope.Open())
{
    // ordinary allocations; reset at close if nothing escaped
}
```

`DOTNET_GCArenaScopes=1` enables it. `Open()` returns an inactive value when no scope can open;
`Dispose()` closes only its own scope, on its thread.

## What it buys

Four ASP.NET Core endpoints, 11–145 KB per request, against stock .NET (`6d574553e55`, out of the
box, fresh runs in the same session); scopes are the merged build `3d91900425e` with
`DOTNET_GCArenaScopes=1` (15 December 2026, Linux x64). Two repetition sets of the same
configuration were run (the second also sets `DOTNET_GCArenaSiteBackoffBytes=0`, already the
default); the cells below are the first set, the second is in
[bench3-merged.md](../../../src/tests/GC/Arena/aspnet/results/bench3-merged.md). arm64 (macOS,
micro-benchmark): [arm64-merged.md](../../../src/tests/GC/Arena/aspnet/results/arm64-merged.md).
The earlier build `c2a2b8e3693` (13 and 14 December) is in
[bench3.md](../../../src/tests/GC/Arena/aspnet/results/bench3.md).

| Shape, GC | Closed loop, req/s vs stock (64 / 256) | Heap limit, req/s vs stock (64 / 256) | Fixed-load p99 (50 % / 75 %) |
|---|--:|--:|---|
| Heavy, workstation | +146.4 / +163.0 % | +148.3 / +163.8 % | better |
| Heavy, server | +49.9 / +58.0 % | +66.4 / +74.6 % | better |
| JSON API, workstation | +27.3 / +34.7 % | +27.4 / +31.9 % | better |
| JSON API, server | +8.5 / +13.3 % | +16.6 / +17.7 % | better |
| Ingest, workstation | +14.8 / +26.3 % | +23.5 / +38.8 % | worse at 50 % in one set (25.6 vs 8.97 ms; other set 5.19) |
| Ingest, server | +2.7 / +4.9 % | +12.6 / +14.9 % | worse at 75 % (880 vs 122 ms) |
| Fortunes, workstation | +12.2 / +9.4 % | +52.1 / +32.7 % | worse at 75 % (1,414 vs 684 ms) |
| Fortunes, server | +28.8 / +2.4 % | +31.1 / +10.4 % | better |

Heap limit: 16–96 MB from stock at a 16 GB non-binding limit (small catalogues); fixed load:
about 50 %/75 % of stock's best.

On arm64 (Apple M4, macOS, the same matrix with the harness ported; scopes `20cf2422a2f`) scopes are
ahead in every closed-loop and heap-limit row (+4.4 % to +194 %) and every fixed-load p99 row:
[bench3-arm64.md](../../../src/tests/GC/Arena/aspnet/results/bench3-arm64.md). Peak RSS is higher
on the small shapes on both platforms, by tens of MB.

## The losses

Closed loop and heap limit: ahead of stock in all 16 rows of each, in both repetition sets; the
smallest gains are server fortunes at 256 (+2.4 % / +1.7 %) and server ingest at 64 (+2.7 % /
+3.6 %). Fixed load: p99 worse on workstation ingest at 50 % (one set only), workstation fortunes
at 75 % and server ingest at 75 % (both sets). Fixed-load p99 is noisy: the two identical sets
give 294 and 9.10 ms for server JSON API at 75 %, and stock server ingest at 75 % ranges 115 to
778 ms over its three runs.

## What is in the branch

- Scopes: per-thread regions, reset-or-fold, a wrong-hint rule, background-GC stand-aside.
- A close check scanning the closing thread's roots (AVX2 stack scan on x64, NEON on arm64), an oracle in Checked builds,
  fatal checks in every build.
- An opt-in per-call-site back-off, `GCArenaSiteBackoffBytes` (default 0, off): a site averaging
  under 32 KB goes inert. It is off because the inert path broke the no-worse-than-none rule; the
  fix makes it flat at 12 threads (355 to 88 ns), and the opt-in small shapes are within 1.8 % of
  a same-session stock.
- Zero cost when unused: the arena barrier, escape table and checks are armed on the first `Open`.
  With the switch on but no scope opened, instructions per request are +0.1 % against stock (before
  arming: +4.6 %); with the switch off, +0.2 %, within noise.

## How it was tested

Focused run: 240 rows, 0 failures. Trimmed campaign: 457 pass, 0 fail, 4 N/A of 461 (full-GC
notification with background GC on). Numbers and back-off measurements are in notes (w) of
`src/tests/GC/Arena/STRIP-NOTES.md`.

## Open items

- Fixed in this branch after the measurements: the bulk-copy escape scan read a non-reference word
  as a reference into another thread's idle cached region, which stopped the process at that
  thread's next enter (1 of 144 arm64 runs with scopes). It now marks only regions of the copying
  thread's own open scope, for heap, stack and interpreter sources alike; `ArenaBulkForeignWord`
  (heap and stack sources) fails before and passes after.

- Rare Checked plan-phase assert (`size (xl) > 0`, under `find_next_marked`): 2 in 237 runs with
  scopes on, 0 in 81 off, 1 in 71 on unmodified upstream; all three dumps show one cleared
  method-table bit at the same page offset. Cause unknown, under investigation, not attributed to
  this change; nothing reported upstream yet.
- Conservative scanning makes scopes inert; an interpreter frame folds.
- Scopes stand aside during a background GC; keeping them working is future work.

Design: [arena-scopes.md](arena-scopes.md); arm64 port:
[arena-arm64-port-notes.md](../arena-arm64-port-notes.md); results:
[bench3-merged.md](../../../src/tests/GC/Arena/aspnet/results/bench3-merged.md) (merged build),
[arm64-merged.md](../../../src/tests/GC/Arena/aspnet/results/arm64-merged.md),
[bench3.md](../../../src/tests/GC/Arena/aspnet/results/bench3.md) (earlier build), notes (x) of
`STRIP-NOTES.md` and [zero-cost.md](../../../src/tests/GC/Arena/aspnet/results/zero-cost.md).
