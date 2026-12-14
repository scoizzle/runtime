# Arena scopes on arm64: the osx-arm64 port

**Status:** in progress. The portable half of the prototype now builds on
osx-arm64. The JIT write barrier, which is what makes safe reset possible, is
not ported yet: it is blocked on the desktop's zero-cost gating design (see
"Blocked"). With `DOTNET_GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1
GCArenaSafeReset=1`, no scope opens and the runtime says so once on stderr;
with the switches off, nothing runs on a store or allocation path that did not
run before (the one always-on item is the close check's thread-local state,
see the zero-cost checklist).

Base: `arena-scopes` @ `04668da72e9` (the head of PR #1). `arena-arm64-base`
had not been pushed when this work started (`git ls-remote --heads
https://github.com/scoizzle/runtime` listed only `arena-scopes` and
`arena-scopes-min`), so this branch starts from the prototype head and will be
rebased onto `arena-arm64-base` when it appears.

Machine: Apple Silicon Mac mini, macOS 27.2.1, Apple clang 21.0.0 (Command Line
Tools, no Xcode app), cmake 4.5.1, ninja 1.13.2, pkgconf 3.0.11, 10 cores,
16 GB. Build: `./build.sh clr+libs -rc Release -lc Release` (Release runtime
and Release libraries), which is what the evidence in this document uses.

The earlier inventory this port follows is
`src/tests/GC/Arena/docs/arch-support-plan.md` (§1 is the item table, §3 the
barrier designs, §4 the close check without architecture knowledge). This
document says what was done for osx-arm64, item by item, and what is left.

## 1. What is x64-only today, and what arm64 needs

Paths are under `src/coreclr/`. "State" is the state on this branch after the
commits described in §2.

| # | Piece | Where | What it assumes about x64 | arm64 counterpart | State |
|---|---|---|---|---|---|
| A1 | Arena write barrier flavour `JIT_WriteBarrier_Arena_Region64` | `vm/amd64/jithelpers_fastwritebarriers.S:372-535` | SysV x64 registers (`rdi`/`rsi`, scratch `rax`-`r11`), 8-byte-aligned `movabs` patch immediates, `fxsave64` around the trace call | A barrier that records the escape before any early exit. arm64 has no `movabs`: constants come from the patched literal table `JIT_WriteBarrier_Table` (`vm/arm64/patchedcode.S:122-149`), located by `CALC_TABLE_LOCATION` (`vm/writebarriermanager.cpp`), and code is patched through `ExecutableWriterHolder` (W^X). Kill set is `x12`, `x15`, `x16`, `x17` only | **Not ported. Blocked** (§3) |
| A2 | Barrier buffer sized for A1 | `vm/amd64/patchedcode.S:290-293` | A1 is the largest flavour | `JIT_WriteBarrier_Size` in `vm/arm64/patchedcodeconstants.h`; the arena body has to fit in the same 512-byte hole | Not ported (blocked with A1) |
| I1 | `FEATURE_ARENA_ESCAPE_BARRIER` defined only for `TARGET_AMD64 && TARGET_UNIX` | `vm/gchelpers.h:91-134` | Disables the C++ store hooks everywhere else, although they are portable | Define the portable half on arm64 too, and a separate `FEATURE_ARENA_ESCAPE_BARRIER_JIT` for "an assembly flavour exists" | **Ported** |
| I2 | The escape table is created only on x64 Unix, in the GC | `gc/allocation.cpp:6171-6200` | The GC knows the EE's architecture; with no table, safe reset never resets | Create the table on arm64 as well and let the EE answer whether every store path records escapes (`arena_note_escape_barrier`) | **Ported** |
| I3 | The close check is compiled only on x64 Linux | `vm/arenaclosecheck.cpp:102,114,124,1312-1337` | On any other target every close folds | Compile on both x64 and arm64 Unix; a target with no proof of its shortcuts declines the check and folds | **Ported** |
| M1 | Flavour selection and patching | `vm/writebarriermanager.cpp` (arena cases at 432-439, 468-482, 640-655, 1057-1089, 867-879) and `.h:34-97` | x64 immediate patching (`WRITE_BARRIER_VARS_INLINE`) | arm64 selects a body from the macro-composed flavours and patches the literal table; the arena body needs its own table entries | Guarded so it does not exist on arm64 (`_JIT`), so arm64 builds the stock flavours only | **Ported (guard only)** |
| C1 | Callee-saved register list in the close check | `vm/arenaclosecheck.cpp` `FillSiteFrame`, `ArenaCheckCrawl` | Hard-coded SysV x64 set `Rbx Rbp R12-R15`; wrong on Windows x64 | `ENUM_CALLEE_SAVED_REGISTERS` (arm64: `Fp`, `Lr`, `X19-X28`), the list the stack walker itself uses (`vm/stackwalk.cpp`) | **Ported** |
| C2 | AVX2 stack scan | `vm/arenaclosecheck.cpp` `ScanStackAvx2` | x86 intrinsics and a GCC `target` attribute; scalar fallback exists | Scalar four-word loop today; NEON is optional and not written | **Ported (scalar only)** |
| C3 | `dlfcn.h` / `dladdr` | `vm/arenaclosecheck.cpp:100`, `vm/comutilnative.cpp` | POSIX include compiled unconditionally | Guarded by `TARGET_UNIX`; diagnostics only | **Ported (include)** |
| C4 | `__builtin_return_address` | `vm/gchelpers.cpp:1360` | GCC/Clang builtin; MSVC needs `_ReturnAddress` | clang on Apple arm64 supports it | No change needed |
| C5 | 64-bit hash and shift | `vm/arenaclosecheck.cpp:177,959-960` | 64-bit `TADDR` | Same on arm64 (regions are 64-bit only) | No change needed |
| C6 | Shortcut 1: the scan starts at the exit `InlinedCallFrame`'s call-site SP | `vm/arenaclosecheck.cpp` `CheckAndExit` | Proven only for SysV x64 | Needs a proof for the Apple ABI: the prolog saves the callee-saved registers inside the frame, and `m_pCallSiteSP` is the SP at the call | Declared **unproven** (`ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP 0`): the check declines and every close folds |
| C7 | Site cache key: RBP − SP, SP fixed after the prolog | `vm/arenaclosecheck.cpp` `FillSiteFrame`, `RunCheck` | Depends on C6 and on the frame register | Should use `Fp`; the JIT forces a frame pointer in a method with an inlined P/Invoke, but the key has not been written up | Declared **unproven** (`ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE 0`): every hit takes the precise walk |
| C8 | Escape-byte protocol: plain byte stores | `vm/gchelpers.inl:52-60`, `gc/handletable.inl:39-55`, A1 | Correct because it uses only single-thread program order | arm64 is the first weakly-ordered target; the argument needs a review before resets are enabled | **Open, blocks the barrier** |
| F1 | FP callee-saved registers | A1, C1 | SysV x64 has none; Windows x64 has `xmm6-xmm15` | arm64 has `v8-v15` (low 64 bits), which the JIT keeps GC references out of | Out of scope for the first port; a GC reference is never in a FP register, so the close check does not need them. The barrier must not clobber them, which a leaf barrier does not |

The rest is already portable and compiles unchanged: the GC side
(`gc/allocation.cpp`, ~2,400 lines guarded only by `ARENA_SCOPES` = regions and
workstation, `gc/gcpriv.h`), the handle hook (`gc/handletable.inl`,
`HndNoteArenaEscape`), the oracle (`GcScanRoots`), the QCalls
(`vm/comutilnative.cpp`), and the root scan outside frames
(`vm/gcenv.ee.cpp`).

## 2. What this branch does

Three commits, the first two buildable and the third the record:

1. **`FEATURE_ARENA_ESCAPE_BARRIER` split** (`vm/gchelpers.h`,
   `vm/writebarriermanager.{h,cpp}`). The feature is now built on x64 Unix
   *and* arm64 Unix, and the x64 assembly flavour, its patch labels and its
   manager state moved behind a new `FEATURE_ARENA_ESCAPE_BARRIER_JIT`,
   defined only for x64. A third macro, `FEATURE_ARENA_ESCAPE_HOOKS`, covers
   the per-store C++ hooks (`gchelpers.inl`, `syncblk.cpp`,
   `ErectWriteBarrier`); it is defined only alongside `_JIT`, because on a
   target with no barrier the hooks would cost a load and a branch per store
   for a feature that can never open a scope. When the arm64 barrier lands,
   `_HOOKS` becomes `FEATURE_ARENA_ESCAPE_BARRIER` and no call site changes.
   On arm64 `IsArenaEscapeBarrierInstalled` answers false with a reason, so the
   GC's `arena_note_escape_barrier` reports "no scope opens" once and
   `arena_enter` declines: the safe, zero-cost state.
2. **Escape table on arm64** (`gc/allocation.cpp`). `arena_initialize_escape_table`
   now runs on arm64 Unix. It still only allocates when
   `GCArenaReuseAtClose` and `GCArenaSafeReset` are both set, so a process with
   the switches off allocates nothing.
3. **Close check on arm64** (`vm/arenaclosecheck.cpp`). The check is compiled
   for arm64 Unix, its two callee-saved register lists come from
   `ENUM_CALLEE_SAVED_REGISTERS`, `dlfcn.h` is behind `TARGET_UNIX`, the AVX2
   path is x64-only and the scalar loop is used elsewhere, and each target
   declares its two shortcuts. arm64 declares neither, so `QueryEnabled`
   returns 0 and every close folds through the path that already existed.
3. **This document.**

What that means on osx-arm64 today:

- switches off: no store or allocation path changes (`FEATURE_ARENA_ESCAPE_HOOKS`
  is undefined, so no hook is compiled, and `IsArenaEscapeBarrierInstalled` is
  not even called because there is no escape table). What is new is the close
  check's per-thread state, below;
- `GCArenaReuseAtClose=1 GCArenaUnsafeNoBarrier=1`: the unsafe reuse mode, no
  barrier needed, works end to end on arm64 (regions taken, allocation through
  the JIT fast path, reset at close, zeroed reuse);
- `GCArenaSafeReset=1` (with `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1`,
  which is what `GCArenaSafeReset` needs to mean anything): one line on stderr,
  no scope opens, nothing resets.

## 3. Blocked: the write barrier, and why it is not guessed

The missing piece is the only one that cannot be done mechanically. A reset is
sound only when every store of a scope reference into a holder outside the
scope is recorded, and the dominant path is the JIT's `CORINFO_HELP_ASSIGN_REF`
/ `CORINFO_HELP_CHECKED_ASSIGN_REF`. The C++ hooks cover handles, bulk copies,
`ErectWriteBarrier` and the sync block table; they do not cover a plain
`st`/`str` through the helper.

Two designs are on the table, both from `arch-support-plan.md` §3:

- **3f, an integrated flavour** (what x64 does): a fourth body in
  `vm/arm64/patchedcode.S`, a literal-pool entry, selection in
  `WriteBarrierManager` when `g_arena_escape_table != nullptr`, and the
  `IsArenaEscapeBarrierInstalled` answer. Roughly 15 lines of macro, 12 per
  flavour and 15 lines of table code (**estimate**). Cost with scopes off is
  zero, because the body is only copied into the patch buffer when it is
  selected. Cost with the switch on and no scope open is the whole check on
  every store.
- **3g, a prefix stub in front of the unchanged barrier**: retarget the two
  helpers at startup when the escape table exists; the stub tests the stored
  reference's region, records the escape, sets the card, and tail-jumps through
  `JIT_WriteBarrier_Loc`. About 40-60 lines of assembly, no patching, which
  also sidesteps W^X.

Both are gated at *startup* by whether the GC handed over an escape table. The
desktop thread is auditing a stronger gate ("install the escape-tracking
barrier only while a scope is open"), and that changes where the barrier is
installed and possibly what it looks like. Writing either body now would be
guessing at a design that may be thrown away, so this branch stops at the
boundary and records what an implementation has to satisfy:

1. **Zero cost with the switches off.** No instruction added to a reference
   store, no extra work at startup, no change to the stock barrier's code.
   Any install point that runs with `GCArenaSafeReset` unset is wrong.
2. **arm64 kill set.** The JIT expects a barrier to clobber only `x12`, `x15`,
   `x16`, `x17` and to leave `x14` (destination) and every other register
   alone (`jit/targetarm64.h:174-187`). `x15` holds the reference on entry but
   is trash on exit, so it may be reused after the store is recorded.
3. **Checked vs unchecked.** `JIT_CheckedWriteBarrier` must store and return
   when the destination is outside the heap (a stack slot records no escape),
   and otherwise behave like the unchecked barrier.
4. **The card.** A reference into an arena region reads as gen2 to the
   generation compare, so the stock barrier returns before setting a card. The
   arena path must set the card (and the card bundle, when
   `FEATURE_MANUALLY_MANAGED_CARD_BUNDLES`) for every arena reference stored
   into another region, whatever the escape byte already says.
5. **Patch safely.** If 3f is chosen: patch only through
   `ExecutableWriterHolder`, keep the body inside the 512-byte
   `JIT_WriteBarrier_Size` hole, and keep the `CALC_TABLE_LOCATION` offsets
   correct for the new entries. If 3g is chosen: no patching at all, so W^X is
   not involved.
6. **ReadyToRun.** Before any design is trusted, settle experiment E3: whether
   precompiled code binds `READYTORUN_HELPER_WriteBarrier` to the helper the
   runtime retargets. If it does not, 3g is unsound with a ReadyToRun CoreLib
   and 3f (or a R2R-off configuration) is required.
7. **Weak ordering.** The escape byte is written with a plain store and read
   with a plain load in several threads. On x64 that is free; on arm64 it needs
   either a release/acquire pair on the byte or an argument that no reader can
   see the store before the object is published. This is C8 in the inventory
   and it is the one item in this document that is a correctness question, not
   a porting question.

## 4. Alloc helpers

Nothing in the prototype's allocation fast path is x64-specific, which is why
this port did not have to touch it:

- the JIT's allocation helpers (`CORINFO_HELP_NEW*`, `JIT_New` and the array
  fast paths) are per-architecture assembly, but they only call the portable
  C++ allocator, and the arena path is chosen inside it
  (`gc/allocation.cpp`, `arena_try_allocate`);
- what the thread allocates in is the ordinary `alloc_context`, whose limit the
  GC sets to a scope region while a scope is open, so arm64's bump-pointer fast
  path is used unchanged;
- `TryAllocate` / `Alloc` on the EE side (`vm/gchelpers.cpp`) take the same
  path on both targets; the arena hooks there are behind
  `FEATURE_ARENA_ESCAPE_BARRIER` and are C++.

If the gating audit lands in a form that needs a per-target allocation helper
(a "scopes off" and a "scope open" entry point), the arm64 side is the same
mechanism as the write barrier: retarget `CORINFO_HELP_NEWARR_1_OBJ`,
`CORINFO_HELP_NEWSFAST` and friends, which already live in the dynamic helper
table (`SetJitHelperFunction`).

## 5. Zero-cost checklist for this port

- No new code on the store path with the switches off: `FEATURE_ARENA_ESCAPE_BARRIER_JIT`
  is undefined on arm64, so no flavour is built, selected or installed.
- No new startup work with the switches off: `arena_initialize_escape_table`
  returns before allocating anything when `GCArenaReuseAtClose` or
  `GCArenaSafeReset` is unset, and no escape table means the EE is never asked
  whether a barrier is installed.
- **The one cost that is always on:** compiling the close check on arm64
  allocates its thread-local tables for every thread even with the switches
  off: the per-site back-off table (32 x 16 bytes) and the site frame cache
  (16 x ~150 bytes), about 3 KB per thread, and the first slow-path allocation
  reads `GCArenaAutoScope` once. Nothing is executed on a store or an
  allocation fast path. If literal zero is required before the barrier lands,
  make `FEATURE_ARENA_CLOSE_CHECK` x64-only again in
  `vm/arenaclosecheck.cpp`: the arm64 code is then compiled out with the stubs
  that were there before, and turns back on with that one line when the
  barrier arrives.
- No per-store hook is added on arm64: `FEATURE_ARENA_ESCAPE_HOOKS` is
  undefined there, so `ArenaNoteStore`, its two call sites, the sync block call
  in `SyncTableEntry::GetSyncTableEntry` and the `ErectWriteBarrier` hook are
  not compiled (they were x64-only before this branch and stay x64-only;
  `ArenaNoteSyncBlockEntry`'s definition in `gchelpers.cpp` is still compiled,
  but nothing calls it).
- The always-on costs that already exist on arm64 are unchanged, and the
  desktop audit removes them on both targets: `HndNoteArenaEscape` in the GC's
  handle path (one load and branch per handle store, gated on the escape table
  being null). arm64 had that before this branch, because it lives in the GC
  and is gated only by `ARENA_SCOPES`.

## 6. How this was verified on osx-arm64

All runs are Release (`artifacts/bin/coreclr/osx.arm64.Release`), workstation
non-concurrent GC, `corerun` from the build, an IL-only `System.Private.CoreLib`
(the prototype's own verification used IL-only too), one test at a time. Exit
code 100 is a pass. "Stock" is `04668da72e9` built and run the same way.

Stock build before any change: `./build.sh clr+libs -rc Release -lc Release`
succeeded (exit 0). Two prerequisites were missing on the machine and were
installed with Homebrew: `cmake`, `ninja`, `pkgconf` (the build stops with
"Please install pkg-config"); `xcodebuild` warns that only the Command Line
Tools are installed, which is not fatal.

The tree with these changes builds with the same command (exit 0), and a
cross-build for x64 (`./build.sh clr -arch x64 -rc Release`) also succeeds
(exit 0), which is what proves the changed x64 paths still compile: the
close-check translation unit, `gchelpers.cpp` and `writebarriermanager.cpp`
all went through it. Nothing was run on x64.

| Run | Stock | With this port |
|---|---|---|
| The seven test programs above, no arena switches | exit 100, 7/7 (scopes inert) | exit 100, 7/7; output **byte-identical** to stock for all seven |
| `ArenaRouting` `ArenaReuse` `ArenaRegex` `ArenaMisuse` with `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1 GCArenaSafeReset=0` (unsafe reuse, no barrier needed) | `ArenaReuse`: `PASS active=True reuse=True tests=12`; `ArenaRouting` exit 100 | same: `PASS active=True reuse=True tests=12`, `ArenaRouting` exit 100 |
| `ArenaReuse`, `ArenaEscape`, `ArenaCloseCheck`, `ArenaRegex`, `ArenaMisuse` with `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1 GCArenaSafeReset=1` (their `.csproj` settings; `ArenaRouting`'s own project sets safe reset to 0 and is in the row above) | four **fail**: "enter returned False", "the scope did not open", "20 clean scopes reset 0 times"; `ArenaMisuse` exits 139 under the unsafe mode it falls back to | **same results**, plus one line on stderr: `ARENA SAFE RESET OFF: JIT_WriteBarrier (this target has no escape-recording write-barrier flavour) does not record arena escapes; no scope opens` |

So the port does not regress anything and does not, on its own, make the
safe-reset tests pass: they need the barrier in §3. The second row is the
evidence that the GC side, the scope bookkeeping, allocation in regions and
reset-at-close all work natively on osx-arm64 (`ArenaReuse` 12/12 with
`active=True reuse=True`), and the third row is the blocked item stated as a
test result rather than a promise.

`ArenaMisuse` fails in the third row for a different reason and the same way on
stock: when the barrier is missing the runtime falls back to the unsafe reuse
mode its contract forbids for a kept object, so a kept object does not survive
the reset. That is the documented contract of the unsafe mode, not a port
defect. `ArenaBarrierCopyOff`/`ArenaBarrierCopyOn` are not in the table: they
test the `DOTNET_UseGCWriteBarrierCopy` fallback, which exists only where a
copied barrier exists, and were not run.

Test programs are built and run by hand with `corerun`, as in
`src/tests/GC/Arena/docs/TESTING.md` §10:

```bash
# stock build, before any change
./build.sh clr+libs -rc Release -lc Release

# with the changes
./build.sh clr+libs -rc Release -lc Release

CRR=artifacts/arena/Core_Root_Release
csc=".dotnet/dotnet $(ls .dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1)"
for t in ArenaPlumbing ArenaRouting ArenaReuse ArenaEscape ArenaCloseCheck ArenaMisuse ArenaRegex; do
  $csc -nologo -nostdlib -noconfig -o+ -unsafe \
    $(for f in $CRR/System.Private.CoreLib.dll $CRR/System.Runtime.dll $CRR/System.*.dll; do echo -r:$f; done | sort -u) \
    -out:out/$t.dll src/tests/GC/Arena/$t.cs
done

# scopes off (control)
$CRR/corerun out/ArenaRouting.dll

# unsafe reuse, no barrier needed: allocation in regions and reset at close
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 \
DOTNET_GCArenaSafeReset=0 $CRR/corerun out/ArenaReuse.dll

# what the safe-reset projects ask for (blocked on the barrier on arm64)
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 \
DOTNET_GCArenaSafeReset=1 $CRR/corerun out/ArenaCloseCheck.dll
```

## 7. Open items

- The write barrier (§3), including the ReadyToRun question and the
  weak-ordering review of the escape byte.
- The two close-check shortcuts on the Apple ABI (C6, C7): with proofs, arm64
  gets resets; without them it folds.
- NEON for the stack scan (an accelerator only; the scalar loop is correct).
- Interpreter and conservative stack scanning: this branch does **not** fold
  in those modes on x64 either (the design doc records both as unsound here
  and fixed only on the candidate `e4e9cd2a3a8`, which is not in this repo).
  The same guards must exist before arm64 resets, because the interpreter is
  built for arm64; they are not part of this port.
- Background GC: scopes stand aside today; nothing arm64-specific.
- Rebase onto `arena-arm64-base` when the desktop pushes it, and adopt that
  branch's gating design in place of the startup gate described here.
- `ArenaEscapeTrace` has no arm64 call-out: the trace is patched into the x64
  flavour only, so on arm64 `g_arena_escape_trace` stays 0 and no store is
  traced. Diagnostics only; the barrier work should add the call-out to the
  arm64 body or stub.
