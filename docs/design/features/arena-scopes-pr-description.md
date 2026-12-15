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

Four ASP.NET Core endpoints, 11–145 KB per request, against stock .NET (`6d574553e55`); scopes are
`c2a2b8e3693`, back-off off. This table and "The losses" are from that earlier build (bench3, 13 and
14 December 2026). The merged build `3d91900425e` was measured again on 15 December 2026, with fresh
stock runs: scopes are ahead of stock in every closed-loop and heap-limit row, and fixed-load p99 is
noisy and worse on three rows; see
[bench3-merged.md](../../../src/tests/GC/Arena/aspnet/results/bench3-merged.md). arm64 (macOS,
micro-benchmark): [arm64-merged.md](../../../src/tests/GC/Arena/aspnet/results/arm64-merged.md).

| Shape, GC | Closed loop, req/s vs stock (64 / 256) | Heap limit, req/s vs stock (64 / 256) | Fixed-load p99 |
|---|--:|--:|---|
| Heavy, workstation | +149.5 / +163.4 % | +157.7 / +177.4 % | loses at 50 % (4.9 vs 2.2 ms) |
| Heavy, server | +49.1 / +60.2 % | +70.9 / +83.0 % | better |
| JSON API, workstation | +26.6 / +31.2 % | +28.1 / +32.1 % | better |
| JSON API, server | +7.5 / +7.2 % | +18.2 / +15.3 % | loses at 50 % (27.4 vs 5.6 ms) |
| Ingest, workstation | +9.0 / +19.2 % | +20.8 / +39.5 % | better |
| Ingest, server | +3.1 / −0.0 % | +12.5 / +9.8 % | loses at 75 % (325 vs 155 ms) |
| Fortunes, workstation | +6.9 / −2.5 % | +34.5 / +18.4 % | loses at 50 % and 75 % (8.0 vs 7.2; 1,366 vs 841 ms) |
| Fortunes, server | +16.0 / +8.7 % | +19.3 / −0.5 % | better |

Heap limit: 16–96 MB from stock at a 16 GB non-binding limit (small catalogues); fixed load:
about 50 %/75 % of stock's best (46–51 % and 69–76 % by row).

## The losses

Closed loop: ahead in 14 of 16, +3.1 % to +163.4 %; server ingest at 256 is level (−0.0 %) and
workstation fortunes at 256 is 2.5 % slower. Heap limit: ahead in 15 of 16, +9.8 % to +177.4 %;
server fortunes at 256 under 48 MB is 0.5 % below stock. Fixed load: p99 worse on five rows
(workstation heavy 50 %, workstation fortunes 50 %/75 %, server JSON API 50 %, server ingest 75 %).
Part of the small-shape gain is memory: 22–41 MB more peak RSS on workstation ingest and fortunes.

## What is in the branch

- Scopes: per-thread regions, reset-or-fold, a wrong-hint rule, background-GC stand-aside.
- A close check scanning the closing thread's roots (AVX2 stack scan), an oracle in Checked builds,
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
