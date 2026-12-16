# Arena scopes: notes for an arm64 port

The port is done and merged with the x64 prototype (branch
`arena-scopes-merged`; see "Merged branch" at the end). Scopes now run on x64
Linux and arm64 Unix with regions; arm64 is tested on macOS only, and Linux
arm64 is built by the same code paths (gate `TARGET_ARM64 && TARGET_UNIX`) but
untested. On every other target, Windows included, the feature compiles to
"scopes never open": `ArenaScope.Open()` is inert and no escape is recorded, so
the runtime behaves like stock. This file lists every x64-specific piece the
port had to replace. Paths are relative to the repository
root. The base is upstream `6d574553e55`; `git diff 6d574553e55 -- src/coreclr`
shows the whole change.

## The gate

- `src/coreclr/vm/gchelpers.h`: `FEATURE_ARENA_ESCAPE_BARRIER` is defined only
  under `TARGET_AMD64 && TARGET_UNIX && !DACCESS_COMPILE`. The VM-side escape
  recording (C++ store paths, the barrier flavour) hangs off this define.
- `src/coreclr/gc/allocation.cpp`, `gc_heap::arena_initialize_escape_table()`:
  the escape table (one byte per basic region of the reserved range,
  `g_gc_arena_escape_table`, skewed like `g_region_to_generation_table`) is
  built only under `TARGET_AMD64 && TARGET_UNIX`. Without it `arena_enabled_p`
  stays false, and every enter is inert.

## Write barrier (the main porting work)

- `src/coreclr/vm/amd64/jithelpers_fastwritebarriers.S`:
  `JIT_WriteBarrier_Arena_Region64`, a copy of `JIT_WriteBarrier_Bit_Region64`
  plus escape recording. If the stored reference is in an arena region (its
  escape-table byte is not 0) and the destination is in another region, the
  byte goes from CLEAN (1) to STORE (3), and the destination's card is set
  whatever its generation. That check comes **before** the "destination is
  gen0" early exit. Patch labels: HeapLow, HeapHigh, RegionShrSrc, EscapeTable,
  RegionToGeneration, RegionShrDest, CardTable, CardBundleTable,
  RegionShrSame.
- `src/coreclr/vm/amd64/patchedcode.S`: 192 bytes reserved (`.skip 192, 0xCC`)
  so the patched-code area fits the largest flavour.
- `src/coreclr/vm/writebarriermanager.cpp` / `.h`: the new flavour, its patch
  labels, selection at startup (installed instead of `Bit_Region64` when the
  GC passes an escape table), `IsArenaEscapeBarrierInstalled`, and the
  version-skew guards. `GCToEEInterface::StompWriteBarrier` in
  `src/coreclr/vm/gcenv.ee.cpp` has the matching guard.
- arm64 equivalent: `src/coreclr/vm/arm64/patchedcode.S` (the
  `JIT_WriteBarrier` area, patched at runtime with one of the
  `JIT_WriteBarrier_*` flavours), `patchedcodeconstants.h`, `asmhelpers.S`,
  and the `TARGET_ARM64` branches of `writebarriermanager.cpp`. A port adds an
  arena flavour beside the region flavour, reserves room for it in the patched
  area, and adds its patch labels to the manager.

## C++ store paths (portable C++, gated by the define above)

- `src/coreclr/vm/gchelpers.inl`: `ArenaNoteStore` (used by
  `ErectWriteBarrier` and the bulk-copy card setter).
- `src/coreclr/vm/gchelpers.cpp`, `src/coreclr/vm/arraynative.inl`: bulk
  reference copies.
- `src/coreclr/vm/syncblk.cpp`: `ArenaNoteSyncBlockEntry`.
- `src/coreclr/gc/handletable.inl`: handle stores.
- `src/coreclr/vm/interpexec.cpp`: interpreter frame copies (scopes are inert
  with the interpreter on).

These need no rewrite for arm64; they need the define enabled and testing.

## Close check (stack scan)

- `src/coreclr/vm/arenaclosecheck.cpp` / `.h`: the whole close check is under
  `TARGET_AMD64 && TARGET_LINUX`; the `#else` branch returns false (the scope
  folds). It walks the closing thread's frames, then scans the stack words for
  references into the scope's region.
  - The scan has a scalar four-word loop and an AVX2 eight-word loop
    (`immintrin.h`, `_mm256_*`), chosen by a one-time CPU check. arm64 needs
    the scalar loop and optionally a NEON version (two words per 128-bit
    register; measure before keeping it).
  - Frame and register handling (callee-saved registers, red zone, the
    `InlinedCallFrame` caller address) is x64 System V-specific and must be
    redone for the arm64 calling convention (x19–x28, fp/lr, no red zone).

## Call-site back-off

- `src/coreclr/vm/comutilnative.cpp` (regions under `TARGET_AMD64 &&
  TARGET_LINUX`): the per-call-site table (1,024 slots, off by default via
  `GCArenaSiteBackoffBytes`) identifies a site by the return address read from
  the caller's stack, unwound once per code address. The return-address
  location is x64-specific (arm64 keeps it in lr / the frame record).

## Managed side

`src/coreclr/System.Private.CoreLib/src/System/Runtime/ArenaScope.CoreCLR.cs`,
`GC.CoreCLR.cs`, `Thread.CoreCLR.cs`, `AsyncHelpers.CoreCLR.cs` and
`ExecutionContext.cs` are architecture-neutral.

## GC side

The GC changes (`src/coreclr/gc/*.cpp`: regions, plan, mark, background,
dynamic heap count) are architecture-neutral, apart from the escape-table gate
above. The 32 KB quantum and the region sizes assume a 64-bit target.

## What the zero-cost audit is likely to redesign

An audit is under way of every always-on cost in an app that never opens a
scope. Its likely targets, which a port should follow rather than copy as they
stand today:

- **Barrier selection.** Today the arena barrier is installed at startup
  whenever `DOTNET_GCArenaScopes=1`, so every reference store pays the escape
  check even if no scope ever opens. The likely change is to install it on the
  first `Open` through the existing `StompWriteBarrier` path, so an app with no
  scopes runs the stock barrier. An arm64 barrier should be written as a
  swappable second copy from the start.
- **The C++ store paths** (`ArenaNoteStore`, bulk copy, sync block, handles):
  likely to be guarded by one global "any scope ever opened" flag.
- **Startup allocations** (the escape table, the call-site table): likely to
  move to the first `Open`.
- **Per-object or per-region checks in the GC phases:** likely to be skipped
  behind a once-per-GC test of the same flag.

Changes to the barrier or allocation-helper design will be noted in
`src/tests/GC/Arena/STRIP-NOTES.md` as they land.

## Status on osx-arm64 (branch `arena-arm64`)

Ported on top of the zero-cost gating base (`ab6c0f9caba`):

| Commit | Change |
|---|---|
| `7f8479df9b2` | arm64 arena barrier bodies, byte and bitwise cards (`JIT_WriteBarrier_Arena_Byte_Region64`, `JIT_WriteBarrier_Arena_Region64`), escape-table literal slot; `ldarb`/`stlrb` on the arena path only |
| `5db06ed0e9d` | gate on for arm64 Unix; `ArmArenaBarrier` picks the arena flavour of the installed card granularity; the escape-table literal is written only while an arena flavour is installed |
| `04725f87739` | the close check builds on arm64 Unix (`ENUM_CALLEE_SAVED_REGISTERS`); x64 unchanged |
| `c857be4c7fd`, `13f9d5c6f06` | test portability (ArenaCloseCheck, ArenaRegionDemand) |

The instruction-cache flush the arm64 swap needs is the one
`ArenaArmOnFirstEnter` already issues on `SWB_ICACHE_FLUSH`. Without it
(`arena-arm64-pregating`) stale lines of the stock barrier ran interleaved with
the arena body and an R2R CoreLib faulted about 2 runs in 100.

Tests: the 43 `.csproj` in `src/tests/GC/Arena`, each with its own environment
and arguments, Release, IL CoreLib: 42 pass; R2R CoreLib (crossgen2'd with the
same JIT): 42 pass. The 43rd, `ArenaSiteBackoff`, is marked
`CLRTestTargetUnsupported` outside x64 Linux, the only target the per-site
back-off (`comutilnative.cpp`, opt-in through `GCArenaSiteBackoffBytes`) is
built for. It is not ported: see "The per-site back-off" below.

### Zero cost with no scope

Upstream stock is `6d574553e55` built with the same command. All runs exit 100.

| | port, GCArenaScopes=0 | port, =1, no scope | stock |
|---|---|---|---|
| ArenaStoreBench ns/store (median of 5) | 4.956 | 4.953 | 4.960 |
| ArenaBulkCopyBench ns/copy (median of 5) | 76.31 | 75.66 | 76.14 |
| ArenaOffSame | collection counts identical to stock (script PASS) | | |

Instructions retired (`/usr/bin/time -l`, interleaved runs) show a small
excess for the port: ArenaOffSame +0.16 % (median of 50, Mann-Whitney
p = 0.0002 against the base), an empty program +0.5 to +0.8 M of 316 M. The
same measurement puts the unported base at stock (ArenaOffSame +0.03 %,
p = 0.43). What it is:

- It is a fixed startup amount, not per operation: the empty program shows
  the same excess as ArenaOffSame.
- The C++ store hooks are not it: the port with `ArenaNoteStore` and the bulk
  copy hook compiled out measures the same (+0.27 %, p = 0.07 against the
  port).
- It is binary layout, not executed code: the asm-only commit `7f8479df9b2`,
  whose new code never runs without a scope, already measures +0.44 M over a
  build of the base from the same worktree, and two builds of identical source
  (`04725f87739` twice) differ by 0.23 to 0.4 M. The count correlates only
  weakly with page reclaims (r = 0.23), so the layout effect is not only page
  faults.

So with no scope the port adds no executed path this measurement can resolve;
the residual is inside the build-to-build layout variance of about 0.4 M
instructions (0.1 %) per process. Time per store and per bulk copy is at stock.

### Throughput before the gating base (`arena-arm64-pregating`)

`run-bench.sh`, 14 configurations x 3 shapes x 5 repetitions, no checksum
mismatch and no violating close. Port off-plain against stock: S1 +6.5 %,
S2 -0.6 %, S3 +1.4 %; switch on, no scope: +5.7 %, +2.4 %, +0.3 %. Reset at
close: S1 +33 % (gen0 GCs 9654 to 75), S2 +903 %, S3 +15 %. Folding every
scope to gen0 under 256 threads (S3 on-scope) is -56 % with a 205 ms p99
pause: a policy point, not a port issue.

### Close-check scan with NEON

`ScanStackNeon` (`arenaclosecheck.cpp`) reads eight words a step: four
`vcgtq_u64(word - lo, span)` lane masks, ANDed, and one `uminv` to test that
every lane is outside. A step with a word inside goes through `ScanWords`, so
the hits and their order are the scalar path's. NEON is part of every arm64
CPU, so there is no feature test. Before it, clang auto-vectorized the
four-word `ScanStack` with a horizontal min on every step; `ScanStack` is now
compiled only off arm64.

`ArenaCloseScanBench` (1 KB resetting scope, 256 bytes of locals per frame
below it), the previous build against the NEON build (only
`arenaclosecheck.cpp` differs), five interleaved rounds of 2 s per depth,
medians, every close reset in every run:

| Frames below the scope | four-word loop | NEON | |
|---|--:|--:|--:|
| 0 | 4,872,558 | 5,563,692 | +14.2 % |
| 64 | 2,023,717 | 2,436,648 | +20.4 % |
| 512 | 388,337 | 474,704 | +22.2 % |
| 2,048 | 109,822 | 134,876 | +22.8 % |

Tests: the IL suite on the NEON build is unchanged (42 pass; `ArenaCloseCheck` `PASS tests=14`,
misses=0). Red run (scratch, never committed): the same loop stepping 16 words
(half the lanes never read) fails `ArenaCloseCheck`, the full run and
`--only scan-lanes` both dying with SIGBUS (exit 138); the real build passes
`--only scan-lanes` (exit 100).

### The per-site back-off

Not ported, by decision. Per STRIP-NOTES (w.3), with the back-off on, the
shapes whose site went inert (fortunes 11 KB, ingest 21 KB) ran 2-6 % below
stock, while with it off the same shapes beat stock; it has been off by default
since then, and the (w.4) fixes for the multi-threaded cost are unmeasured. An
arm64 port would carry a feature with no measured win.

Two designs were costed:
- Frame-pointer chain. The arm64 JIT gives every method a frame pointer
  (`jit/regalloc.cpp`, `rpMustCreateEBPFrame`), and `fp` always points at the
  saved `{fp, lr}` pair (`jit/codegenarm64.cpp`), so the site is
  `[fp + 8]` one or two links up from the `InlinedCallFrame`'s frame pointer.
  That is about 15-20 instructions.
- The x64 design with a saved-LR offset: about 40-45 instructions.

x64 cannot use the chain, because "on amd64 there is no requirement to chain
frame pointers" (`jit/codegencommon.cpp`).

Neither design makes the back-off cheap. Measured on arm64 with
`ArenaEnterCostBench` (1 KB, `TieredCompilation=0`; instructions per call from
two run lengths, so startup cancels):

| Per call | instructions | ns |
|---|--:|--:|
| no `Open` | 361 | 20.7 |
| `Open`, scopes off | 726 | 35 |
| scope opens | 4,691 | 160 |

`Open` calls `GC._EnterArenaScopeFromOpen` even with the switch off
(`ArenaScope.CoreCLR.cs`): about 365 instructions and 14 ns, the floor of an
inert enter. The site lookup is at most about 10 % of an inert enter's
overhead. A back-off that could stay on would have to decide in managed code,
before that call, and that needs a per-site handle: a JIT intrinsic or an API
change. Both are design decisions, not port work.

Suggestions for the x64 design (not changed here):
- Measure (w.4). If the back-off still loses, remove it with its test and its
  knob rather than keeping it off by default.
- A cached managed check of `GCArenaScopes` before the QCall would make `Open`
  free with the switch off. A process that never calls `Open` already pays
  nothing; this would extend that to code that is written against scopes.

## Merged branch

Merged with the x64 prototype on `arena-scopes-merged`, built clean on
osx-arm64 (Apple M-series Mac mini, macOS); 42 of 43 Arena tests pass
(`ArenaSiteBackoff` is unsupported off x64 Linux). `ArenaBench`, iterations per
second, median of 5; every run exited 100, checksums matched, 0 violating
closes. Stock is `6d574553e55`.

| Shape | Stock wks | Stock server | Scopes wks (vs stock wks) | Scopes server (vs stock server) |
|---|--:|--:|--:|--:|
| S1, 1 thread | 183,877 | 120,044 | 222,154 (+20.8 %) | 224,442 (+87.0 %) |
| S2, 12 threads | 125,214 | 251,460 | 771,097 (+515.8 %) | 657,380 (+161.4 %), bimodal |
| S3, 256 threads | 17,797 | 3,354 | 19,965 (+12.2 %) | 20,414 (+508.7 %) |

- S2 re-run (5 repetitions each): stock wks 125,183; scopes wks 768,538; stock
  server 249,367; scopes server 903,607 / 657,833 / 665,496 / 859,080 /
  913,252 (median 859,080). Scopes server on S2 is bimodal, about 660 k or
  860 to 913 k: about 2.6 to 3.6 times stock server.
- Stock server GC is slower than stock workstation on S1 and S3 (S3: 507 gen2
  GCs, p99 pause about 500 ms in the earlier run), so S3's +508.7 % mostly
  reflects stock server GC's collapse; against stock workstation, scopes server
  on S3 is +14.7 %.
- Switch unset, against stock wks: S1 −1.8 %, S2 −0.4 %, S3 +0.9 %.
- Background GC on, S3: stock wks 4,705 (very noisy; earlier repetitions 3,791
  to 6,074) against scopes 19,980.
- Linux arm64: not tested.

Details: `src/tests/GC/Arena/aspnet/results/arm64-merged.md`.
