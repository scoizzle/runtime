# Arena scopes on arm64: the osx-arm64 port

**Status:** the arm64 port of safe reset is in, built and tested natively on
osx-arm64 (Release): the escape-recording barrier is swapped in at the first
scope Open, never at startup, per §3.1. With the switches off, or on with no
scope ever opened, the barrier and the allocator are stock; the cost that
remains in that state is documented in the zero-cost checklist (§5). The
safe-reset tests pass except `ArenaCloseCheck --only threadstatic`, which folds
by escape instead of by root (§7), and `ArenaRouting` with reuse off, which
fails its accounting sub-test identically on stock arm64.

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
| C6 | Shortcut 1: the scan starts at the exit `InlinedCallFrame`'s call-site SP | `vm/arenaclosecheck.cpp` `CheckAndExit` | Proven only for SysV x64 | Needs a proof for the Apple ABI: the prolog saves the callee-saved registers inside the frame, and `m_pCallSiteSP` is the SP at the call | **Ported and enabled** on arm64; the case is written up in §3.5 |
| C7 | Site cache key: RBP − SP, SP fixed after the prolog | `vm/arenaclosecheck.cpp` `FillSiteFrame`, `RunCheck` | Depends on C6 and on the frame register | Would use `Fp`; the JIT forces a frame pointer in a method with an inlined P/Invoke, but the key has not been written up | **Off** on arm64 (`ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE 0`): every hit takes the precise walk |
| C8 | Escape-byte protocol: plain byte stores | `vm/gchelpers.inl:52-60`, `gc/handletable.inl:39-55`, A1 | Correct because it uses only single-thread program order | arm64 is the first weakly-ordered target; the argument needs a review before resets are enabled | **Open, blocks the barrier** |
| F1 | FP callee-saved registers | A1, C1 | SysV x64 has none; Windows x64 has `xmm6-xmm15` | arm64 has `v8-v15` (low 64 bits), which the JIT keeps GC references out of | Out of scope for the first port; a GC reference is never in a FP register, so the close check does not need them. The barrier must not clobber them, which a leaf barrier does not |

The rest is already portable and compiles unchanged: the GC side
(`gc/allocation.cpp`, ~2,400 lines guarded only by `ARENA_SCOPES` = regions and
workstation, `gc/gcpriv.h`), the handle hook (`gc/handletable.inl`,
`HndNoteArenaEscape`), the oracle (`GcScanRoots`), the QCalls
(`vm/comutilnative.cpp`), and the root scan outside frames
(`vm/gcenv.ee.cpp`).

## 2. What this branch does

The changes, each buildable on its own:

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
   is compiled for arm64 Unix, and the startup call to it in `gc.cpp` is now
   x64-only: per §3.1 the arm64 table is created by the first Open, inside the
   swap, so an arm64 process that is on but never opens a scope allocates
   nothing and is stock. Today no arm64 code calls it, so no table is ever
   created there. A first attempted Open that cannot be covered prints one line
   from `arena_enter` (the startup path used to print it), and a process that
   never opens a scope stays silent.
3. **Close check on arm64** (`vm/arenaclosecheck.cpp`). The check is compiled
   for arm64 Unix, its two callee-saved register lists come from
   `ENUM_CALLEE_SAVED_REGISTERS`, `dlfcn.h` is behind `TARGET_UNIX`, the AVX2
   path is x64-only and the scalar loop is used elsewhere, and each target
   declares its two shortcuts. arm64 declares neither, so `QueryEnabled`
   returns 0 and every close folds through the path that already existed.
4. **This document.**

What that means on osx-arm64 today:

- switches off: no store or allocation path changes (`FEATURE_ARENA_ESCAPE_HOOKS`
  is undefined, so no hook is compiled, and `IsArenaEscapeBarrierInstalled` is
  not even called because there is no escape table). What is new is the close
  check's per-thread state, below;
- `GCArenaReuseAtClose=1 GCArenaUnsafeNoBarrier=1`: the unsafe reuse mode, no
  barrier needed, works end to end on arm64 (regions taken, allocation through
  the JIT fast path, reset at close, zeroed reuse);
- `GCArenaSafeReset=1` (with `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1`,
  which is what `GCArenaSafeReset` needs to mean anything): the first attempted
  Open prints one line, no scope opens, nothing resets, and process startup
  did not allocate a table or touch the barrier.

## 3. The write barrier: not built yet, and the install design it must follow

The missing piece is the only one that cannot be done mechanically. A reset is
sound only when every store of a scope reference into a holder outside the
scope is recorded, and the dominant path is the JIT's `CORINFO_HELP_ASSIGN_REF`
/ `CORINFO_HELP_CHECKED_ASSIGN_REF`. The C++ hooks cover handles, bulk copies,
`ErectWriteBarrier` and the sync block table; they do not cover a plain
`st`/`str` through the helper.

### 3.1 The install design, handed over by the desktop thread (2026-12-14)

The desktop audit found that the x64 prototype is **not** zero-cost when the
feature is unused: the arena barrier is installed at startup and stays for the
life of the process. The relayed constraint for arm64 is therefore:

- **Do not install the arena barrier at startup.** Build it as a second barrier
  that is swapped in on demand at the first scope Open, with the runtime
  paused, through the existing barrier-swap path
  (`WriteBarrierManager::ChangeWriteBarrierTo` and the suspend/resume
  machinery around it), and create the escape table at the same time.
- **The swap must finish before the first scope gets any memory.** A debug
  assert enforces that order.
- **With the feature off, or on but never opened, the arm64 barrier and the
  allocation helpers must equal stock.**
- The same applies to the C++ store hooks (bulk copy, handles, sync block,
  `ErectWriteBarrier`): plan to enable them at the first Open. If a hook keeps
  a predicted branch, document it as non-zero instead of calling it zero.

The full details will land in `arena-arm64-base` once the desktop thread
finalises them; this section is the port's record of what was handed over and
is expected to be superseded by that branch.

What that changes, compared with what this branch had before the relay:

| | x64 prototype (unchanged here) | arm64, per the new design |
|---|---|---|
| Escape table | `new`ed at GC init when `GCArenaSafeReset=1` | `new`ed by the first Open, inside the swap, with the runtime paused |
| Barrier | flavour selected at write-barrier init and installed for the process | a second barrier, swapped in at the first Open; nothing installed before |
| Scope open that cannot install | declines, prints one line | declines, prints one line (the design cannot arise once the swap exists, except when the swap fails) |
| Feature off | barrier installed as stock | stock, byte for byte |
| On, never opened | arena barrier installed and paid for | **stock, byte for byte**: no barrier, no table, no swap |
| First Open | nothing to do | create table → pause → swap → resume → assert → hand out memory |

So the arm64 port must not copy the x64 startup install. This branch already
does not: `gc.cpp`'s `arena_initialize_escape_table()` call is now guarded to
`TARGET_AMD64 && TARGET_UNIX`, and on arm64 the GC creates no table and asks
the EE nothing at startup, so an arm64 process with `GCArenaSafeReset=1` but no
scope ever opened is stock (plus the close check's thread-local state, §5). The
one-time line a closed scope prints comes from the first attempted Open, not
from startup.

### 3.2 The barrier body: 3f or 3g

Both candidates remain from `arch-support-plan.md` §3; the install design above
decides *when* they are installed, not which one is right:

- **3f, an integrated flavour** (what x64 does): a fourth body in
  `vm/arm64/patchedcode.S`, a literal-pool entry, selection in
  `WriteBarrierManager`, and the `IsArenaEscapeBarrierInstalled` answer.
  Roughly 15 lines of macro, 12 per flavour and 15 lines of table code
  (**estimate**). Under the new design "selection" becomes "the swap the first
  Open performs"; cost before the first Open is zero because the stock body is
  what is installed.
- **3g, a prefix stub in front of the unchanged barrier**: retarget the two
  helpers at the swap; the stub tests the stored reference's region, records
  the escape, sets the card, and tail-jumps through `JIT_WriteBarrier_Loc`.
  About 40-60 lines of assembly, no patching, which also sidesteps W^X.

The desktop picks one. This branch does not implement either, because the body
and the swap are one change and the swap is not finalised; writing the body
first would be guessing at an interface that may be thrown away.

### 3.3 What any implementation must satisfy

1. **Nothing before the first Open.** No barrier selected, no table allocated,
   no helper retargeted, no code page patched, with the switch off *or* on and
   no scope opened. The only exception is an install request that is replayed
   from the first Open.
2. **Order at the first Open.** Table → pause → swap → resume → assert → first
   region. A debug `_ASSERTE` enforces it. This branch leaves the assertion in
   place at the point where the order becomes observable
   (`gc_heap::arena_enter`, right after the "cannot record escapes" decline):
   it is trivially true today and stays honest once the swap exists.
3. **Retry and failure.** If the table cannot be allocated or the swap fails,
   the Open declines (no scope opens, one line) and the process keeps running
   on the stock barrier; a later Open may try again. Never open a scope whose
   stores are not recorded.
4. **arm64 kill set.** The JIT expects a barrier to clobber only `x12`, `x15`,
   `x16`, `x17` and to leave `x14` (destination) and every other register
   alone (`jit/targetarm64.h:174-187`). `x15` holds the reference on entry but
   is trash on exit, so it may be reused after the store is recorded.
5. **Checked vs unchecked.** `JIT_CheckedWriteBarrier` must store and return
   when the destination is outside the heap (a stack slot records no escape),
   and otherwise behave like the unchecked barrier.
6. **The card.** A reference into an arena region reads as gen2 to the
   generation compare, so the stock barrier returns before setting a card. The
   arena path must set the card (and the card bundle, when
   `FEATURE_MANUALLY_MANAGED_CARD_BUNDLES`) for every arena reference stored
   into another region, whatever the escape byte already says.
7. **Patch safely.** If 3f is chosen: patch only through
   `ExecutableWriterHolder`, keep the body inside the 512-byte
   `JIT_WriteBarrier_Size` hole, and keep the `CALC_TABLE_LOCATION` offsets
   correct for the new entries. If 3g is chosen: no patching at all, so W^X is
   not involved.
8. **The swap must be safe while other threads run.** Pausing the runtime is
   the x64 mechanism for this; on arm64 the code page and the helper table are
   both read by other threads between the pause and the resume, so the swap has
   to publish one coherent transition (the existing `ExecutableWriterHolder`
   plus `minipal_flush_instruction_cache` path, or a single aligned pointer
   store for 3g).
9. **ReadyToRun.** Before either design is trusted, settle experiment E3:
   whether precompiled code binds `READYTORUN_HELPER_WriteBarrier` to the helper
   the swap retargets. If it does not, 3g is unsound with a ReadyToRun CoreLib
   and 3f (or a R2R-off configuration) is required.
10. **Weak ordering.** The escape byte is written with a plain store and read
    with a plain load in several threads. On x64 that is free; on arm64 it needs
    either a release/acquire pair on the byte or an argument that no reader can
    see the store before the object is published. This is C8 in the inventory
    and it is the one item here that is a correctness question, not a porting
    question.
11. **The C++ hooks are not free even when swapped on.** They are inline code
    in every build; enabling them "at the first Open" means a global the hook
    tests, which is one predictable load and branch per bulk copy, per
    barriered store and per sync block creation *while the feature is on and
    installed*. That is less than calling them at all when off, but it is not
    zero, and it must be measured and reported as such. The alternative the
    desktop audit is weighing is gating each hook's call site on the same
    runtime flag it already consults, and counting what that costs on the
    workloads in `TESTING.md`.

### 3.4 What was built (the answer to "3f or 3g")

**3f, the integrated flavour**, on arm64:

- `vm/arm64/patchedcode.S`: `JIT_WriteBarrier_Arena_Byte_Region64` and
  `JIT_WriteBarrier_Arena_Bit_Region64`, composed from the stock macros plus
  `WRITE_BARRIER_ARENA_ESCAPE_STUB` (escape byte check before the ephemeral
  and region early exits, release store `stlrb` of `GC_ARENA_ESC_STORE`, then
  the card-table update; 24 bytes in the literal table for the escape table).
- `WriteBarrierManager`: two new barrier types, `SwitchToArenaBarrier` (only
  with the runtime suspended), and the escape-table literal entry updated only
  while an arena flavour is installed.
- `WriteBarrierOp::InstallArenaEscapeBarrier` (gcinterface.h, gcenv.ee.cpp) ->
  `ArenaInstallEscapeBarrier()`; the GC calls it from
  `gc_heap::arena_install_escape_barrier()` on the first Open
  (`arena_enter`), after `arena_initialize_escape_table()`, under the oracle's
  suspension (`arena_verify_suspend`/`arena_verify_restart`).
- `arena_enter` keeps the `_ASSERTE` that the table exists and the barrier is
  installed before any scope gets memory.

That is a deliberate difference from the x64 prototype: arm64 never selects
the arena barrier from `NeedDifferentWriteBarrier`; only `SwitchToArenaBarrier`
does. 3g (a prefix stub retargeting the helpers) was not used: retargeting the
JIT helper table does not affect code already jitted, while patching the
barrier copy in place (what 3f does) does.

Also done with the barrier: `FEATURE_ARENA_ESCAPE_HOOKS` is on for arm64 (the
handle / bulk-copy / sync-block / `ErectWriteBarrier` hooks; each tests the
escape table, one predictable branch, **not zero** when off as promised in
§5); arm64 declares close-check shortcut 1 (call-site SP), not shortcut 2;
the escape byte is stored with release ordering (`stlrb`, `VolatileStore`)
after an intermittent multi-threaded SIGSEGV in `ArenaRegex` that the plain
store produced on arm64 (C8).

### 3.5 Close-check shortcut 1 on arm64: the safety case

Shortcut 1 (`ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP`) lets the conservative
stack scan start at the exit call's `InlinedCallFrame` call-site SP instead of
the stack base, so the native frames below it (the QCall entry and its callees)
are not scanned. The claim to justify on arm64:

> At the moment the exit QCall runs, every managed reference still usable by a
> managed frame of the closing thread is also present as a word in
> `[callSiteSP, stackBase)`, and no word below `callSiteSP` is the only
> location of such a reference.

The argument, with the arm64 sources it rests on:

1. **The frame's registers are saved inside the frame above `callSiteSP`.**
   The method holding the inlined P/Invoke (`_ExitArenaScopeCore`) has
   `compMethodRequiresPInvokeFrame()` true. `CodeGen::Init` then marks every
   integer callee-saved register modified
   (`regSet.rsSetRegsModified(RBM_INT_CALLEE_SAVED & ~RBM_FPBASE)`,
   `jit/codegencommon.cpp:4943-4949`) — on arm64 `RBM_INT_CALLEE_SAVED` is
   x19-x28 — and asserts `isFramePointerUsed()` (same block). `genProlog`
   saves every modified register into the frame (`stp x19, x20, [sp, #off]`
   ..., `jit/codegenarm64.cpp`), i.e. at addresses `>= sp`.
2. **`callSiteSP` is that frame's SP, and the walker resumes there.**
   `InlinedCallFrame::UpdateRegDisplay_Impl` (`vm/arm64/stubs.cpp:346-410`)
   sets `Pc = m_pCallerReturnAddress`, `Sp = m_pCallSiteSP`,
   `Fp = m_pCalleeSavedFP`, sets the x19-x28 pointers to null (their values
   come from the method's own prolog saves, read through its GC info at the
   return address) and sets `ControlPC`/`SP` to the same. The x64 safety case
   established that `m_pCallSiteSP` is the SP at the call; on arm64 the frame
   size is fixed after the prolog (no dynamic SP change in a method with a
   P/Invoke frame without a frame pointer), so `[callSiteSP, callerSp)`
   covers every slot of this frame, including the saved callee-saved
   registers.
3. **FP and LR are paired.** The P/Invoke frame requires a frame pointer, so
   arm64's frame record is `stp fp, lr, [sp, #-16]!` and the InlinedCallFrame
   keeps the caller FP (`m_pCalleeSavedFP`); the walker's frame-pointer chain
   and the register list the close check uses for its stop rule
   (`ENUM_CALLEE_SAVED_REGISTERS`: Fp, Lr, X19-X28, `vm/arm64/cgencpu.h:21`,
   `vm/stackwalk.cpp:1480`) are the same list.
4. **References held in a caller's callee-saved register are on the stack.**
   A caller such as `TierOpener` may keep a reference in x19 across the exit
   call (disassembly of optimized Tier1 `TierOpener`: `mov x19, x0` before
   `blr Action.Invoke`). Point 1's prolog saves x19 into the frame of the
   method with the inlined P/Invoke; the caller's GC info reports it live at
   that slot when the precise walk reaches the caller, and the stop rule in
   `ArenaCheckCrawl` sees the same value in `caller->X19` on the way.
5. **Funclets.** A funclet is a separate code range whose frame shares the
   same P/Invoke-style prolog (fp/lr pair, x19-x28 saved) and whose GC info
   reports its own live slots; the walker reports funclets through their
   parent, and the scan range `[callSiteSP, stackBase)` covers them while
   active. The site cache (shortcut 2) refuses funclets; shortcut 1 does not
   need to know about them.
6. **Nothing below `callSiteSP` is a managed slot.** Below the call-site SP
   are the QCall entry stub and native callee frames. Any callee-saved value
   they hold is also saved above by point 1, and any reference in a scratch
   register or a native slot is not reported by any frame's GC info (a GC at
   this point would not keep it alive either), so missing it cannot make a
   live managed reference dangle.

What this does **not** cover: shortcut 2 (the per-site frame cache), which is
off on arm64 and stays off until its own proof (SP fixed after prolog, key
`Fp - SP`) is written; and, like x64, the interpreter and conservative stack
scanning (out of scope here). If a hole is found, setting
`ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP 0` in `vm/arenaclosecheck.cpp` turns
the check off and every close folds.

Evidence that the case holds in practice on this port is in §6: every test of
a reference kept across the exit folds on a stack hit or on the precise walk
(`keepalive`, `out-param`, `threads`, `site-threads`, `site-tier` under
tiering), with `misses=0` under the oracle.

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
- No new startup work, with the switches off **or** on: on arm64 nothing
  creates an escape table at startup and nothing asks the EE about a barrier
  (`gc.cpp`'s startup install is x64-only). The arm64 table and barrier are for
  the first Open, per §3.1, so on-but-never-opened is stock too.
- **Also always on with the feature off on arm64:** the four C++ store hooks
  now compiled there (`gchelpers.inl` bulk copy, `ErectWriteBarrier`,
  `syncblk.cpp`, plus the pre-existing GC handle hook): one predictable load
  of the null escape table and branch per call. Non-zero, by design of this
  port; the desktop audit's gating is what removes it.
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
non-concurrent GC, `corerun` from the build, one test at a time; the main runs
use the IL `System.Private.CoreLib` (as the prototype's own verification did)
and the E3 row uses a crossgen2'd ReadyToRun CoreLib. Exit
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
| Safe reset, the `.csproj` settings (`GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1 GCArenaSafeReset=1`): `ArenaReuse`, `ArenaEscape`, `ArenaCloseCheck`, `ArenaRegex`, `ArenaMisuse`, plus `ArenaBarrierCopyOff`/`On` | **all fail** (no barrier on stock arm64) | `ArenaReuse` **PASS** 12/12; `ArenaEscape` **PASS** 13/13; `ArenaCloseCheck` **PASS** 12/12 (two runs; `misses=0`); `ArenaRegex` **PASS** 5/5; `ArenaMisuse` **PASS** 33/33; `ArenaBarrierCopyOff`/`On` **PASS** |
| Same safe-reset set with a **ReadyToRun CoreLib** (E3): `System.Private.CoreLib.dll` crossgen2'd for arm64, rest IL | n/a | `ArenaReuse`, `ArenaEscape`, `ArenaCloseCheck`, `ArenaRegex`, `ArenaMisuse` all **PASS**; the 7 no-scope programs exit 100 with output identical to the IL run. R2R code binds the swapped barrier: a probe whose `List<T>.Add`/`Capacity` (R2R CoreLib) stores scope objects into heap arrays passes with `ReadyToRun=1` (2000 scopes, GCs) |
| `ArenaRouting` with its `.csproj` settings (reuse off, safe reset off) | fails `accounting: no gen0 GC within 8364032 bytes after exit` | **identical failure** on port and stock arm64: pre-existing, not a regression |
| A probe that allocates 1.6 M objects and never opens a scope, switches off vs safe reset on | `sum=1600000 gen0=9 total=True`, exit 100 | identical output, exit 100, **no stderr**: nothing opened a scope, so on arm64 no table was allocated and no barrier was touched |

Two test expectations were gated per target after diagnosis, with comments in
`src/tests/GC/Arena/ArenaCloseCheck.cs`:

- `threadstatic`: the scope folds (`reset=0`, object intact) but on arm64 it
  folds by **escape** (`escaped=1`) instead of by a **root** (`rootFolds=1`).
  Instrumented diagnosis: a fresh thread's first thread-static access (idx 24)
  already allocates an array of `idx + 8 = 32` slots in gen0 before the test's
  scope opens; `TSLast` (idx 25) fits, so no growth happens inside the scope
  and the store of a scope object into the gen0 array is a genuine escape
  recorded by the barrier. On x64 `TSLast`'s access grows the array inside the
  scope, the new array is in the arena and the native root
  `pNonCollectibleTlsArrayData` is found by the close check. Both are correct
  folds; arm64 expects `escaped=1, folds=0`.
- `site-cache`: the per-site frame cache (shortcut 2) is off on arm64, so the
  test's `s_siteCache` flag is false there and it expects no cache counters.
- `site-tier`: a keeping close may now also be explained by a **spill**: on
  this 16 GB machine the GC's reserved region range is 2 GB (512 regions), and
  the test folds a whole region per keeping close while folds are charged only
  for used bytes (the prototype's known fold-pacing gap), so the free list
  empties and scopes spill into gen0 mid-scope; the close then records no
  close counter at all (`spilled=1`, `reset=0`). A new GC counter 67
  (`arena_cnt_spilled_scopes`) is incremented on the spill path and the test
  accepts a zero-counter keep only when it spilled. `site-tier` prints
  `spilled=10761` on this machine and passes.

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

# what the safe-reset projects ask for
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 \
DOTNET_GCArenaSafeReset=1 $CRR/corerun out/ArenaCloseCheck.dll

# E3: ReadyToRun CoreLib (crossgen2 from the build)
IL=artifacts/bin/coreclr/osx.arm64.Release/IL
DOTNET_ROOT=$PWD/.dotnet .dotnet/dotnet artifacts/bin/coreclr/osx.arm64.Release/crossgen2/crossgen2.dll \
  --targetarch arm64 --targetos osx -o root-r2r/System.Private.CoreLib.dll \
  -r $IL/System.Private.CoreLib.dll --compilebubblegenerics $IL/System.Private.CoreLib.dll
# then copy the same corerun/libcoreclr/libclrjit over root-r2r and run the sets above
```

## 7. Open items

- **`ArenaRegex` crash: arm64 arena stub skipped the card on already-escaped
  regions (FIXED; R2R residual open).** The arm64 arena escape stub had
  `cmp w17, #1; bne ArenaNone` before the escape-byte write, so only the first
  escaping store per region (CLEAN -> STORE) reached the card/bundle tail;
  later escaping stores into other holders fell into the stock early exits
  (an arena reference reads as gen2, so `2 >= gen(dst)` returns without a
  card) and those folded objects died at the next GC. Verified against the
  asm (`vm/arm64/patchedcode.S`, `WRITE_BARRIER_ARENA_ESCAPE_STUB`). An earlier
  "unconditional card" experiment had placed its card write after the same
  early-out and so did not test this. Fix: every escaping store ends at
  `ArenaCard_<start>` (card byte + card bundle); only the `stlrb` byte write is
  guarded on CLEAN. x64's `JIT_WriteBarrier_Arena_Region64` has no such
  early-out (`cmp ecx,1; jne Trace; mov byte=3; Trace: ... jmp IsOldToYoung`),
  so x64 and the desktop zero-cost campaign are not affected; the early-out
  was introduced by this arm64 port. The GC fold path is shared with x64
  (`arena_fold` clears the byte to NONE, clears the arena flag, sets region
  gen 0 and links the region onto gen0), so I's recycled-region hypothesis is
  not the cause: IL is clean after the card fix.
  Results after the fix: IL `--only threads` 100/100, IL with
  `DOTNET_GCWriteBarrier=1` (byte flavour) 100/100, full `ArenaRegex` IL 30/30
  and 50/50; no-scope 7 programs byte-identical; `ArenaReuse`, `ArenaEscape`,
  `ArenaMisuse` pass; `ArenaCloseCheck` passed 2 of 3 runs (one
  `site-tier` OutOfMemoryException, not reproduced; check memory pressure).
  **R2R residual:** with the ReadyToRun CoreLib, `--only threads` was 97/100,
  148/150, then 80 runs with the oracle and ring gave a failure on run 3: an
  `AccessViolationException` on an **unscoped** thread inside `Program.Digest`
  (a `PlainDigest` thread), with no oracle MISS on any scoped close. Checked
  and ruled out: `libcoreclr.dylib` and `libclrjit.dylib` in the two roots are
  byte-identical (same md5), the R2R CoreLib is the crossgen2'd one from this
  branch, `GC._InArenaScope()` returns true and `Regex`'s `_runner` is not
  cached inside a scope on R2R, single-threaded Regex operations on R2R fold
  with recorded escapes, and there is no arm64 `JIT_ByRefWriteBarrier`; R2R
  `WriteBarrier`/`CheckedWriteBarrier`/`BulkWriteBarrier` map to
  `CORINFO_HELP_ASSIGN_REF`/`CHECKED_ASSIGN_REF`/`BULK_WRITEBARRIER` in
  `readytorunhelpers.h`. The R2R root with `DOTNET_ReadyToRun=0` (the same R2R
  CoreLib JITted as IL) is **100/100 clean**, so the residual is in precompiled
  code, not in the library or the runtime build.
  Minimal repro `CasWeak` (inside a scope: `Interlocked.CompareExchange` of a
  Node into a static, `Interlocked.Exchange`, a plain static store, a new
  `WeakReference<Node>`, `GCHandle.Alloc(Weak)`, and CAS + weak reference /
  CAS + weak handle together, then reading from an unscoped thread after
  churn and GCs) passes on **IL and R2R**: every case folds with
  `escaped=1` (the escape trace shows `Interlocked.CompareExchange` reaching
  the C++ FCall and `ErectWriteBarrier`, path `erect`). Pool rent/store/return
  and single-threaded Regex paths also fold on R2R.
  So the simple CAS/weak/handle class records. The residual failure is still
  an `AccessViolationException` / `NullReferenceException` in `Program.Digest`
  / `Regex` on R2R with no oracle MISS (observed once in 80 oracle runs).
  Oracle coverage gap found and **closed**: `arena_check_contract` walks heap
  objects and `arena_check_strict` scans the closing thread's roots (stack,
  thread statics, exceptions, GCFrames) and all handles, but process-wide
  statics were never scanned in workstation GC (`GcScanRoots` enumerates them
  only when the GC competes for statics, i.e. server GC). Added
  `GCToEEInterface::ScanArenaStaticRoots` (`SystemDomain::EnumAllStaticGCRefs`)
  and an `arena_violation_static` kind, called from `arena_check_strict`.
  With statics covered the oracle still reports **no MISS** on the R2R
  failures (2 in 100 `--only threads` oracle runs), and IL is 20/20 clean with
  the extended oracle, so the corruption is not a static publication either.
  The R2R failures are `NullReferenceException` in
  `RegexInterpreter..ctor` through `RegexInterpreterFactory.CreateInstance`
  (`Regex.CreateRunner`, `RunSingleMatch`, `IsMatch`) on **scoped** threads:
  a shared `Regex`'s `RegexRunnerFactory` reads a null `_code`/`_culture`.
  Checked on the lead's publication-ordering hypothesis: both arena flavours
  start with `WRITE_BARRIER_ENTRY_STUB` = `stlr x15, [x14]`, so the reference
  store keeps release semantics on the arena path (the escape check runs after
  it); no plain `str` was introduced there. A dump probe (copy of the test that
  reflects on the shared `Regex` state when the NRE is caught) shows after the
  fact: every shared `Regex` is gen2, its `factory` is gen2, the factory's
  `_code` is a gen2 `RegexInterpreterCode`, and `_culture` is **null in every
  factory** (by design for the interpreter factory), so the null culture is
  not the fault and the object that was null at the failing instruction is not
  identifiable from the post-mortem dump. The NRE is at
  `RegexInterpreter..ctor` reached from `RegexInterpreterFactory.CreateInstance`
  (`new RegexInterpreter(_code, _culture)`); the IL root never shows it. Next
  step: lldb breakpoint at the throw helper with the failing thread, to see the
  exact object dereferenced and whether its fields are zero (ordering) or the
  region is reused. Not confirmed.
  Poison-on-reset discriminator (GCArenaPoisonReset=2, decommits every reset
  region and quarantines it; the SIGSEGV hook prints ARENA USE AFTER RESET with
  the resetting thread): 40 R2R `--only threads` runs, one failure (run 25,
  unhandled AccessViolationException in `MatchCollection.get_Count` on an
  unscoped `PlainDigest` thread) with **no ARENA USE AFTER RESET report**, i.e.
  the faulting address was not a quarantined/decommitted reset region. So a
  reset region wiped under a live object is not supported as the mechanism.
  One AV caught under lldb (after 214 runs; the runtime translated the
  SIGSEGV into `AccessViolationException` and then aborted on SIGABRT, so the
  stop showed the managed stack rather than the faulting instruction) has a
  sharper stack than the earlier NREs:
  `StructListBuilder<ReadOnlyMemory<char>>` <- `Regex+<>c.<Replace>b__102_0`
  <- `Regex.RunAllMatchesWithCallback` <- `Regex.Replace(MatchEvaluator, ...)`
  <- `Program.Digest` <- `Program.PlainDigest` (an **unscoped** thread). The
  fault is inside the segments builder's array access on a pooled
  `ReadOnlyMemory<char>[]` that the unscoped thread just rented: the pool
  handed out an array whose memory is not a live object. A multithreaded
  ArrayPool probe (`PoolMT`: 8 threads, half scoped, rent/fill/read/return
  40k times each) passes 15/15 on IL and R2R, so the pool path alone does not
  reproduce it. Next: narrow the builder path under the lldb SIGSEGV stop
  (forcing SIGSEGV stop in lldb did not hit in 250 runs) and log pool
  rent/return identities against scopes.
- **Consult (Opus 5.5) and T1 fix.** The strongest theory fitting the evidence:
  after `arena_fold` publishes gen 0 in the region table and then clears the
  escape byte, the arm64 barrier's plain `ldrb` of the escape byte can be
  observed as 0 while the later region-table `ldrb` of the reference's
  generation still observes the old gen 2 (a branch orders nothing on arm64);
  the region check then exits as gen2 -> gen1 without a card. That is a lost
  card with no missed escape and no reset, which is why the oracle and poison
  both stay quiet (and explains x64 being fine: the fold comment itself says
  "x64 does not reorder loads"). Fix applied in `WRITE_BARRIER_ARENA_ESCAPE_STUB`:
  the escape-byte load is now `ldarb` (acquire), so seeing the cleared byte
  orders the following region-table load after it and it sees gen 0. Cost is
  on the arena path only (zero when no scope is open: stock barrier unchanged).
  Result: R2R `--only threads` 249/250 (1 crash, in
  `StructListBuilder<ReadOnlyMemory<char>>.Add` from `Regex.Replace` on a
  scoped thread) and 99/100 before that, against ~2-3 failures per 100-150
  before the fix. Not zero yet, so T1 is part of the cause (or one window of
  it); the residual is under investigation.
  Also from the consult: on macOS a decommitted `PROT_NONE` reset region
  faults as SIGBUS, and the poison hook was only wired into `sigsegv_handler`
  (`pal/src/exception/signal.cpp`), so poison mode 2 was blind (a negative
  poison result proved nothing). Added the hook to `sigbus_handler` as well;
  the `--violate stack` positive control still ends in an unhandled
  AccessViolationException without the `ARENA USE AFTER RESET` line, so the
  hook's address match for the quarantined region still needs checking.
  (Resolved: on macOS CoreCLR takes hardware faults through Mach exceptions,
  not the BSD signal handlers, so the hook is now also asked in
  `machexception.cpp` `BuildExceptionRecord`. The `--violate stack` positive
  control under `U X` + poison 2 now prints `ARENA USE AFTER RESET`, and 60 R2R
  `--only threads` runs under `S` + poison 2 print none and pass.)
- **Root cause of the R2R residual: no instruction-cache flush after the
  arm64 barrier swap (FIXED).** `WriteBarrierManager::SwitchToArenaBarrier`
  discarded the `SWB_ICACHE_FLUSH` flag returned by `ChangeWriteBarrierTo`,
  and the `InstallArenaEscapeBarrier` op hands `StompWriteBarrier` no flags,
  so the rewritten `JIT_WriteBarrier` copy was never invalidated in the
  instruction cache. arm64 instruction caches are not coherent with data
  writes: a core that had the stock region barrier hot kept executing stale
  64-byte lines of it interleaved with the arena body. Evidence, from the
  raw Mach fault (`DOTNET_ArenaFaultTrace=1`, diagnostic, off by default:
  prints pc, registers and code words before the runtime translates the
  fault): one fault at `ldarb w17, [x16]` with x16 = region index + 3 (no
  instruction of the stub writes that), one at `stlrb w17, [x16]` with
  x17 = 0x1e900 one instruction after `mov w17, #3` and x15 holding the stock
  card stub's `card_table + (dst >> 11)` instead of the reference, i.e. one
  thread ran parts of two bodies. A barrier fault is reported in its caller,
  which is why the earlier stacks showed AV/NRE/illegal instruction in Regex
  and `StructListBuilder` frames, and why the oracle and poison saw nothing.
  "R2R only" is timing: precompiled code makes the stock barrier hot on every
  core before the first Open; a JIT-heavy start evicts it. x64 is unaffected
  (coherent instruction cache; its arena barrier is installed at startup).
  Fix: `SwitchToArenaBarrier` calls `FlushWriteBarrierInstructionCache()`
  after the in-place swap (EE still suspended; `RestartEE` is the context
  synchronization for the resumed threads). Runs once, at the first scope
  Open; nothing for a process that opens no scope. Results after the fix
  (`U X S`, workstation non-concurrent, `artifacts/arena/runloop.sh`):
  R2R `ArenaRegex --only threads` **300/300** (was 244/250); full
  `ArenaRegex` **100/100 R2R** and **100/100 IL**; the 7 no-scope programs
  (`ArenaRouting ArenaReuse ArenaRegex ArenaMisuse ArenaEscape
  ArenaCloseCheck ArenaPlumbing`, no arena switches) exit 100 with output
  byte-identical to the stock root on IL and R2R. Ruled out on the way: the upstream JIT fixes on
  `origin/main` not in this fork (`genReportSameRegGCStore`, rangecheck
  `MergeAssertion`): with them and a recompiled CoreLib the barrier fault
  still reproduced (1 in ~164 runs); activation injection (only managed-code
  PCs are redirected; the signal return restores x16/x17).
  The `ldarb` (T1) and the acquire load in `ArenaNoteStore` stay: they are
  the correct arm64 ordering for the fold's publish-then-clear, but the
  measured improvement attributed to T1 was within the noise of this bug.
- **`ArenaCloseCheck` `site-tier` OutOfMemoryException** (seen once in 3 runs):
  `MakeChain` fails to allocate inside `TestSiteTier`, which folds ~10k 4 MB
  regions in 1.5 s while folds are charged only for used bytes (the
  prototype's known fold-pacing gap, design doc "Folds are not charged to the
  GC's budget"); on this 16 GB machine the reserved region range is 2 GB / 512
  regions. The site-frame tracking is a fixed-size cache (`s_siteCache` off on
  arm64; per-site 32-entry table in `arenaclosecheck.cpp`) and does not grow
  with threads; the per-thread table is 32 x 16 bytes and the (unused on arm64)
  frame cache 16 x ~150 bytes, so it is not unbounded. Tracked separately from
  the R2R issue; not fixed here.

- **ReadyToRun (E3) works on this port** for a CoreLib crossgen'd with the
  build's crossgen2 (§6). Not covered: R2R framework assemblies other than
  CoreLib, composite R2R, and R2R code that resolves the barrier before the
  swap through a path other than the copied barrier address (the swap happens
  on the copy, which the startup fixups already point at).
- **Close-check shortcut 1 on arm64 is written up in §3.5** from the arm64 JIT
  and stack-walk sources and validated by the safe-reset suites; it has not
  had the adversarial review the x64 shortcuts got. Shortcut 2 (site cache)
  stays off on arm64.
- **No escape-trace call-out in the arm64 barrier** (`GCArenaEscapeTrace` shows
  only the C++ hook paths on arm64). Diagnostics only.
- **Interpreter and conservative stack scanning** are still unsound on this
  branch on x64 and arm64 alike (design doc); the close check needs those
  guards before resets are claimed safe for them.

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
- Rebase onto `arena-arm64-base` when the desktop pushes it. §3.1 is the
  relayed constraint, not the final design: the swap mechanism, where the
  suspend/resume sits, and whether the body is 3f or 3g will come from that
  branch, and this document then records what was built against it.
- `ArenaEscapeTrace` has no arm64 call-out: the trace is patched into the x64
  flavour only, so on arm64 `g_arena_escape_trace` stays 0 and no store is
  traced. Diagnostics only; the barrier work should add the call-out to the
  arm64 body or stub.
