# Arena scopes: notes for an arm64 port

The prototype is built and tested only on Linux x64. On every other target the
feature compiles to "scopes never open": `ArenaScope.Open()` is inert and no
escape is recorded, so the runtime behaves like stock. This file lists every
x64-specific piece a port has to replace. Paths are relative to the repository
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
