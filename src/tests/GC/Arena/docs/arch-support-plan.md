# Arena scopes on every CoreCLR architecture and OS: plan

I wrote this plan by reading `arena-spike` at `f1eeae74070`. I made no builds and ran nothing. Paths are under `src/coreclr/` unless they start with `src/`. Line numbers are at that commit. **Inference** marks a claim I did not confirm in the code. Measured numbers come from `TESTING.md` (Linux x64 only). Every other number is an estimate, and is labelled as one.

## 0. Verdict

**Recommended design: an escape-check stub placed in front of the unchanged barrier, plus a close check written only against the runtime's cross-architecture abstractions.**

- **Barrier.** When safe reset is on, the runtime points the JIT's two store helpers, `CORINFO_HELP_ASSIGN_REF` and `CORINFO_HELP_CHECKED_ASSIGN_REF` (`inc/jithelpers.h:183-184`), at a small stub at startup. The stub tests the escape byte of the stored reference's region, records the escape, and sets the destination's card byte to 0xFF. It then tail-jumps to whatever barrier `WriteBarrierManager` installed, through the existing `JIT_WriteBarrier_Loc` (`vm/threads.cpp:1258`). The stub reads C globals, so it needs no patch labels, no barrier-manager code, no patching under W^X, and no new flavour for each GC mode. With the switch off, the helper table is not touched, so the barrier runs **zero extra instructions**. The existing barriers and the C++ store hooks (`vm/gchelpers.inl:38-69`, `142-153`; `gc/handletable.inl:39-61`; `vm/syncblk.cpp:742-745`) stay as they are, minus their x64 guard.
- **Close check.** Name the registers through `ENUM_CALLEE_SAVED_REGISTERS`, which every target defines and the stack walker already uses generically (`vm/stackwalk.cpp:1480-1482`). Keep the scalar scan, and treat SIMD as optional. Each target declares which shortcuts it has proven. Where a target has proven nothing, every close folds, through the paths that already exist.
- **Code per architecture: about 40–60 lines of assembly per assembler syntax** (two entry points, about 30 instructions; **estimate**), **and 0 lines of C++.** The port-the-assembly fallback is a new flavour per GC mode per architecture. On x64 that is 165 lines of `.S` (`vm/amd64/jithelpers_fastwritebarriers.S:372-535`) plus about 95 lines of x64-only patch and validation code in `vm/writebarriermanager.cpp`, all of it repeated in MASM for Windows. On arm64 it is about 40 lines of macros plus table code. Background GC would need a second flavour on every architecture (`docs/server-gc-design.md` §4). riscv64 and loongarch64 have no flavour mechanism at all (§2).
- **No design needs zero assembly and stays sound with ReadyToRun code** (§3). The stub is the smallest piece of assembly that is still sound.

**Cost.** *Measured on Linux x64 with the integrated flavour:* the barrier half costs −10.5% on the synthetic loop at 12 threads (733,948 → 656,900 iterations/s), and both halves together cost −15% to −16%. The close check costs 494–953 ns per close. ASP.NET light requests gain +2.0% to +6.8% in throughput with safe reset. `libcoreclr.so` grows by 55,968 bytes. *Estimated for the stub:* one more well-predicted tail jump and about four global loads per barrier call compared with the integrated flavour. There is no number for this yet; experiment E1 (§7) measures it. *Off cost:* zero by construction for JIT stores. Each C++ store hook and the handle hook keep the null test of the escape table they already have.

**What would change the recommendation:**

- **E1 shows the stub costs more than about 2 points** on top of the measured −10.5%. Then keep an integrated flavour on Linux x64, Windows x64 and arm64, where macros make it cheap (§2), and use the stub elsewhere.
- **E3 finds ReadyToRun code binding the barrier before the GC hands over the escape table.** Then retargeting the helpers does not cover precompiled code, and the integrated flavour is required. This is an **inference** to check.
- **The GC or JIT owners prefer a JIT-side expansion.** Then the cost of ReadyToRun (E3) decides.

## 1. Inventory: what is architecture-, OS- or ABI-specific today

About 430 of the prototype's 5,406 runtime lines are tied to a target (a count from the cited ranges). The other 92% (the GC side, the C++ hooks, the oracle, the QCalls) is portable C++.

| # | Item | Where | Lines | Kind | What it assumes |
|---|---|---|--:|---|---|
| A1 | Arena barrier flavour `JIT_WriteBarrier_Arena_Region64` | `vm/amd64/jithelpers_fastwritebarriers.S:372-535` (escape path `483-498`, trace call-out `494-534`) | 165 | asm | SysV x64: `rdi`/`rsi` arguments and `rax`–`r11` scratch. The `Bit_Region64` layout. 8-byte-aligned `movabs` immediates. `fxsave64` around the trace call |
| A2 | Barrier buffer grown for A1 | `vm/amd64/patchedcode.S:290-293` | 5 | asm | A1 is the largest flavour |
| I1 | `FEATURE_ARENA_ESCAPE_BARRIER` is defined only for `TARGET_AMD64 && TARGET_UNIX` | `vm/gchelpers.h:91-134` | 45 | `#ifdef` | Disables the C++ hooks everywhere else, although they are portable |
| I2 | The escape table is created only on x64 Unix, **in the GC** | `gc/allocation.cpp:5914-5934` | 21 | `#ifdef` | The GC knows the EE's architecture. With the table missing, safe reset never resets (`6388`) |
| I3 | The close check is compiled only on x64 **Linux** | `vm/arenaclosecheck.cpp:101-122`, `1063-1071` | 25 | `#ifdef` | On macOS x64 the barrier is installed but every close folds |
| M1 | Flavour selection and patching | `vm/writebarriermanager.cpp` (+149: selection `429-440`, `466-476`; patch sites `1057-1089`; alignment `867-879`), `.h` (+16) | 165 | C++ | The x64 immediate-patching model (`WRITE_BARRIER_VARS_INLINE`, `writebarriermanager.h:15-18`). arm64 compiles the same file with a literal table instead (`vm/CMakeLists.txt:857`, `922`) |
| C1 | Callee-saved register list | `vm/arenaclosecheck.cpp:329-341`, `425-434` | 23 | C++, silent | The SysV x64 set (`Rbx Rbp R12–R15`). **Wrong on Windows x64**, which adds `Rsi` and `Rdi` (`vm/amd64/cgencpu.h:156-164`). The site cache and the walk's stop rule would then be unsound |
| C2 | AVX2 stack scan | `vm/arenaclosecheck.cpp:178-190`, `776-808`, `837-839` | 48 | C++, x86 intrinsics, GCC attribute | Has a scalar fallback (`754-774`) |
| C3 | `dlfcn.h` / `dladdr` | `vm/arenaclosecheck.cpp:100` (unconditional), `562-577`; `vm/comutilnative.cpp:36-38`, `1161-1168` | 30 | POSIX | Diagnostics only. The unconditional include at `:100` should break a Windows build of `arenaclosecheck.cpp`, which is always compiled (`vm/CMakeLists.txt:312`) (**inference**: not built) |
| C4 | `__builtin_return_address` | `vm/gchelpers.cpp:1360`, `vm/gchelpers.inl:65` | 2 | GCC/Clang | Trace only. MSVC needs `_ReturnAddress` |
| C5 | 64-bit hash and shift | `vm/arenaclosecheck.cpp:175`, `957-958` | 3 | C++, silent | 64-bit `TADDR`. Harmless, because regions are 64-bit only (§5) |
| C6 | Shortcut 1: the scan starts at the exit `InlinedCallFrame`'s call-site SP | `vm/arenaclosecheck.cpp:20-30`, `953-955` | — | relies on the JIT | §4. Proven only for SysV x64 (`docs/safety-case.md` §4) |
| C7 | Site cache key: RBP − SP, and SP fixed after the prolog | `vm/arenaclosecheck.cpp:59-88`, `857` | — | relies on the JIT | §4 |
| C8 | Escape-byte protocol: plain byte stores | `vm/gchelpers.inl:52-60`, `gc/handletable.inl:39-55`, A1 `493` | — | memory model | Its correctness argument uses only single-thread program order (`gc/allocation.cpp:6381-6386`), so it should hold under weak ordering (**inference**). arm64 is the first weakly ordered target, so it needs a review |

The rest is already portable: the GC side (`gc/allocation.cpp` and the others, about 2,400 lines, guarded only by `ARENA_SCOPES` = regions and workstation, `gc/gcpriv.h:165-170`), the handle hook, the oracle (`GcScanRoots`), the QCalls, and the root scan outside frames (`vm/gcenv.ee.cpp:353-391`).

## 2. How each target's write barrier works today

| Target | Entry points the JIT calls | Flavours and patching | Region (generation) check | Calling convention |
|---|---|---|---|---|
| Linux x64 | The copy of `JIT_WriteBarrier` (`vm/threads.cpp:1224-1261`). `JIT_CheckedWriteBarrier` tests the heap range and then `jmp [JIT_WriteBarrier_Loc]` (`vm/amd64/patchedcode.S:80-101`, `vm/threads.cpp:1276`) | `WriteBarrierManager` copies a flavour into the buffer and patches 64-bit immediates (`vm/writebarriermanager.cpp:298-327`, `396-405`). The default is `Bit_Region64` (`gc/gc.cpp:557-566`) | Destination gen0 → return. Reference not in `[Lower, Upper)` → return. Reference gen ≥ destination gen → return. Otherwise set the card | `rdi`, `rsi`. Kills the integer callee-trash registers. **Preserves every SIMD register** (`jit/targetamd64.h:200-225`) |
| Windows x64 | Same | Same manager, MASM flavours (`vm/amd64/JitHelpers_FastWriteBarriers.asm`, `Bit_Region64` at `268-342`) | Same | `rcx`, `rdx`. Callee-saved adds `rsi`, `rdi` and `xmm6–15` (`jit/targetamd64.h:152`) |
| arm64 (Linux, macOS, Windows) | `JIT_CheckedWriteBarrier` and `JIT_WriteBarrier`, both in the copy (`vm/threads.cpp:1268-1271`) | Flavours are composed from macros (`vm/arm64/patchedcode.S:230-410`). Constants live in a patched literal table `JIT_WriteBarrier_Table` (`122-149`), located by `CALC_TABLE_LOCATION` (`vm/writebarriermanager.cpp:364-389`). Windows uses `patchedcode.asm` | Same order (`vm/arm64/patchedcode.S:239-266`). The card is set with LSE `stsetb` (`281-283`) | `x14` = dst, `x15` = ref. Kills **only** `x12`, `x15`, `x16`, `x17` (`jit/targetarm64.h:174-187`) |
| macOS arm64 specifics | — | The whole patched region is one function with `.alt_entry` labels (`vm/arm64/patchedcode.S:8-52`). Every patch goes through `ExecutableWriterHolder` (W^X, `vm/writebarriermanager.cpp:313-317`, `400-401`; `utilcode/executableallocator.cpp:367`) | — | Apple arm64 ABI. `x18` is reserved |
| riscv64, loongarch64 | `JIT_CheckedWriteBarrier` and `JIT_WriteBarrier` in the copy (`vm/riscv64/asmhelpers.S:124-135`, `149-243`) | **A single flavour.** The literal pool is rewritten wholesale by `JIT_UpdateWriteBarrierState` (`76-99`; `vm/riscv64/stubs.cpp:517-534`). The manager is not compiled (`vm/writebarriermanager.h:12`) | **None.** Reference in the ephemeral range → set the card byte unless it is already 0xFF (`vm/riscv64/asmhelpers.S:208-227`). With regions, the range is the whole heap after a GC (`gc/collect.cpp:1349-1369`) | `t3` = dst, `t4` = ref (`jit/targetriscv64.h:148-161`; loongarch `t6`/`t7`, `jit/targetloongarch64.h:153-166`) |
| arm32, x86 | Patched buffers (`vm/arm/patchedcode.S:26-34`; x86 per-register helpers, `inc/jithelpers.h:307-333`) | SP/MP Pre/Post variants (`vm/arm/asmhelpers.S:512-533`) | No regions: 32-bit (`gc/gcpriv.h:150-153`) | — |
| Copy disabled (`UseGCWriteBarrierCopy=0`, the default without dynamic code, `inc/clrconfigvalues.h:243-247`) | `RhpAssignRef`/`RhpCheckedAssignRef` (`inc/jithelpers.h:183-184`) from `runtime/<arch>/WriteBarriers.S`. These read globals and are not patched | — | Ephemeral range and card byte only (`runtime/amd64/WriteBarriers.S:89-142`) | Per architecture. Today this path is reported as uncovered and folds (`vm/writebarriermanager.cpp:1240-1243`) |
| Interpreter | C++: `SetObjectReference(Unchecked)` and the bulk card helper (`vm/interpexec.cpp:2998`, `4282`, `4931`) | — | Already hooked by the C++ paths (B2) | Its operand stack is a separate allocation (`vm/interpexec.cpp:773`) — see §4 |
| Portable helpers (wasm) | `runtime/portable/WriteBarriers.cpp:7-19` is a `PORTABILITY_ASSERT` stub. Wasm uses inline-asm barriers (`runtime/wasm/writebarriers.cpp`), single-threaded | — | 32-bit, no regions | — |
| NativeAOT | `RhpAssignRef` family (`runtime/<arch>/WriteBarriers.S`), not patched. Its own `StompWriteBarrier` (`nativeaot/Runtime/gcenv.ee.cpp`) | — | Range and card only | The arena API exists only in CoreCLR's CoreLib (`System.Private.CoreLib/src/System/Runtime/ArenaScope.CoreCLR.cs`). The GC is shared, but no scope can ever open, so it is **inert** |
| Mono | Out of scope: a different GC (SGen) and barrier, and the API is CoreCLR-only | | | |

**What every existing barrier has in common, and why it matters:** each one leaves early, on the destination or on the card, before or instead of anything that could record an escape. The region flavours return when the destination is gen0 (`vm/arm64/patchedcode.S:258-260`, x64 the same). They also return when the reference is no younger than the destination, and an arena region reads as gen2 (`gc/gcpriv.h:6588`). The riscv64 and loongarch64 barriers return when the card is already set (`vm/riscv64/asmhelpers.S:225`). None of them has a C++ slow path.

## 3. Designs that minimise per-architecture code

"Sound" means: it records a store of a scope reference into an object in gen0, and into an object in another thread's open scope. The six safe-code attacks on destinations outside the arena all depend on that (`TESTING.md` §7.2).

| Design | Sound? | Code per architecture | Cost with scopes on | Cost with scopes off | What to measure on x64 |
|---|---|---|---|---|---|
| **3a. One C++ check reached from the existing slow or card path** | **No.** There is no slow path, and the card path is skipped for gen0 destinations, for arena references (read as gen2) and for cards already set (§2). Making it reachable means moving a test ahead of those exits, which is design 3g | Would be 0 if it were sound | — | — | — |
| **3b. Encode arena regions in the region table so that the existing checks route them** | **No.** The only path the checks reach sets a card, which records nothing per scope. A destination gen0 byte of 0 returns before the reference is looked at. Any single byte for an arena region is either at least the destination's byte (so a store into another scope is missed) or is 0 (so it returns early as a destination). The byte is also the GC's own `region_info` (`gc/gcpriv.h:1834-1852`; the barrier receives that same table, `gc/gc.cpp:563`) | 0 | — | — | — |
| **3c. A portable C++ barrier selected only while the feature is on** | Yes | x64 SysV and Windows: possibly 0, if the function provably touches no SIMD register (`jit/targetamd64.h:200-225`). That is a compiler guarantee MSVC does not give (**inference**). arm64, riscv64, loongarch64: an assembly thunk that saves every register outside the narrow kill set (`jit/targetarm64.h:180`), **about 30–40 lines plus about 40 memory operations per store** (**estimate**) | A full call per reference store; the thunk on arm64 | 0 (helper chosen at startup) | E4 |
| **3d. Checks emitted by the JIT** | Yes for jitted code. **ReadyToRun code is not covered**, because it calls the helper and was compiled without the check. Block copies call the helper per slot from per-architecture codegen | 0 in the runtime. The JIT expansion is generic only if done in HIR (like `helperexpansion.cpp`); per-slot struct copies are emitted in per-architecture codegen (**inference**) | An inline load and test per store site, plus code size. ReadyToRun has to be off, or compiled with the check always present | 0 for jitted code if gated by a JIT flag at startup. Not 0 for ReadyToRun if the check is always compiled in | E3 (the price of ReadyToRun off), code size |
| **3e. Record somewhere other than the barrier** | **No** at an acceptable cost. Cards are global and never cleared between GCs, carry no owner, and are skipped for gen0 destinations. Write watch records dirty destination pages only during a background GC (`vm/arm64/patchedcode.S:217-228`) and says nothing about what was stored. Page protection can trap only accesses *to* the arena, not references *to* it written elsewhere. Every variant ends in a scan at close of memory written by every thread, which is the rejected slot-log design again (`TESTING.md` §7) | 0 | A heap scan per close | 0 | — |
| **3f. Port the integrated assembly (the fallback)** | Yes (verified on Linux x64) | x64: 165 lines of `.S`, the same again in MASM, plus about 95 lines of x64-only manager code. arm64: about 15 lines for a macro, 12 per flavour, a literal-pool entry, and about 15 lines of table code, all doubled for `.asm`. riscv64 and loongarch64: a new second body plus selection in `stubs.cpp`, about 50 lines each. **Repeated for each GC-mode flavour** (write watch for background GC, `docs/server-gc-design.md` §4) | Measured on x64: −10.5% for the barrier half | 0 (flavour chosen only when the table exists, `vm/writebarriermanager.cpp:429-440`) | Done |
| **3g. Prefix stub (recommended)** | Yes. It tests the reference before any exit, so it catches gen0 destinations and other scopes, exactly like A1 `483-498` | About 40–60 lines per assembler syntax, with no manager code (**estimate**) | 3f plus one jump and global loads (**estimate**) | 0 (helper chosen at startup) | E1, E2 |

**How the stub works, so a port is mechanical:**

1. **Unchecked entry.** Store the reference first, so that a null destination faults at the stub's first instruction like today's barriers. Register that location next to `RhpAssignRefAVLocation` (`vm/excep.cpp:5179-5200`, `5222-5250`).
2. Return if the reference is outside `[g_lowest_address, g_highest_address)`.
3. `b = g_arena_escape_table[ref >> g_region_shr]`. If `b != 0` and `((dst ^ ref) >> g_region_shr) != 0`: set `b` to `STORE` if it is `CLEAN`, and set the card byte and the card-bundle byte to 0xFF. A full byte is always a superset of the bitwise card. If the destination is outside the heap, record the escape but set no card.
4. Tail-jump through `JIT_WriteBarrier_Loc`, which stores again and applies the installed flavour's own logic.
5. **Checked entry.** If the destination is outside the heap, jump to the checked barrier. Otherwise continue as above, so that stack stores record no spurious escapes.
6. **Temporaries.** On arm64 it uses `x12`, `x16` and `x17` (`x15` must survive). On riscv64 it uses `t0`, `t1`, `t2` and `t6`.

Because the stub never patches code, it works the same under macOS W^X. It composes with the write-watch flavours, and it sets the card that those flavours omit for arena references (`docs/server-gc-design.md` §4). It also covers the debug barrier that `HeapVerify` selects. Only `IsArenaEscapeBarrierInstalled` changes: "installed" becomes "the helpers point at the stubs" (`vm/writebarriermanager.cpp:1236-1258`).

## 4. The close check without architecture knowledge

**Already portable:**

- The root scan outside frames (`vm/gcenv.ee.cpp:353-391`).
- The scalar scan (`vm/arenaclosecheck.cpp:733-774`).
- The precise walk with the GC's own callback (`381-436`, `870-887`).
- GC info enumeration (`343-344`).
- The `InlinedCallFrame` fields (`vm/frames.h:2067-2085`).
- The ranges, which come from the GC.

**Mechanical changes:**

- Build both register lists (`329-341`, `425-434`) from `ENUM_CALLEE_SAVED_REGISTERS`. It is defined for amd64 (both ABIs, `vm/amd64/cgencpu.h:131-139`, `156-164`), arm64 (`vm/arm64/cgencpu.h:21-33`, including `Fp` and `Lr`), riscv64 and loongarch64 (`cgencpu.h:19`), arm and i386. It names fields of both `CONTEXT` and the context-pointer struct (`vm/stackwalk.cpp:1480-1482`). On Windows x64 this fixes C1.
- Guard `dlfcn.h`.
- Keep AVX2 as an optional per-target accelerator; NEON is optional too (E5).

**Facts that need a proof for each ABI, and how to degrade without one:**

| Shortcut | Generic evidence | Per-target part | Without a proof |
|---|---|---|---|
| 1. Scan from the call-site SP | The JIT marks every integer callee-saved register modified in a method with a P/Invoke frame, on every target (`jit/codegencommon.cpp:4944-4948`, outside any `#if`). GC references in registers are killed across unmanaged calls, on every target (`jit/compiler.cpp:10320-10342`; `jit/lsrabuild.cpp:1135-1139`) | That the prolog saves those registers inside the frame. That `m_pCallSiteSP` is the SP at the call: on arm32 it is not, which is why `m_pSPAfterProlog` exists (`vm/frames.h:2087-2092`). Windows x64 home-area words written by the callee lie above the call-site SP: harmless, because an unreported word is dead (C3), but the attack should exist | `QueryEnabled` returns 0, so every close folds through the existing path (`vm/comutilnative.cpp:1237-1239` → `gc/allocation.cpp:6388`) |
| Site cache | "Code at a return address never changes" is a target-independent property of the code manager | "SP fixed after the prolog" and the FP − SP key (`vm/arenaclosecheck.cpp:66-69`). arm64 methods with a P/Invoke always have a frame pointer (`jit/codegencommon.cpp:4946`); the layout is **inference** | Cache off: every hit takes the walk. Sound; costs the measured 1,128 vs 494 ns |
| 2. Words above the outermost managed frame | Unproven on x64 too (`docs/safety-case.md` §4) | — | **Turn it off everywhere unless E7 shows it matters** (fold instead, `vm/arenaclosecheck.cpp:897-917`) |
| No `InlinedCallFrame` | Already folds (`945-950`) | — | — |

**One gap that is not an architecture at all: the interpreter.** Interpreted code holds references in a separately allocated operand stack (`vm/interpexec.cpp:773`). The conservative scan covers only `[call-site SP, stack base)` of the native stack (`vm/arenaclosecheck.cpp:835-839`). Interpreted calls run through an `InlinedCallFrame` (`vm/interpexec.cpp:268-272`). If an interpreted method reaches `_ExitArenaScope` with that frame active, the scan sees no hit and the scope resets. The interpreter is compiled into Debug and Checked builds on amd64, arm64, arm, riscv64 and loongarch64 (`clrfeatures.cmake:107-117`). **Inference, to check with E8.** The fix is target-independent: fold whenever the thread has an `InterpreterFrame` (`vm/frames.h:2278`) or the frame `IsInInterpreter()` (`2053-2054`).

**So yes, the check can be phrased entirely in cross-architecture terms.** Each target declares two compile-time capabilities, "shortcut 1 proven" and "site cache proven". Without the first, every close folds. Without the second, every hit is walked. An unproven target therefore degrades to "always fold" or "always walk", never to an unsound reset. The barrier side already behaves this way: with no stub, `arena_escape_barrier_installed` is false and every scope folds (`gc/allocation.cpp:5941-5951`, `vm/gcenv.ee.cpp:1219-1227`). Remove the GC's own architecture guard (I2) and let the EE's answer decide.

## 5. Support matrix and order

| Target | Today | With the plan | What it needs |
|---|---|---|---|
| Linux x64 | **Full gain** (verified) | Full gain | The refactors in §4; the stub replaces A1/A2/M1 if E1 allows |
| macOS x64 | Always folds (I3) | Full gain | Nothing architecture-specific; low priority |
| Windows x64 | Inert, and probably does not build (C3, **inference**) | Full gain | MASM stub (about 50 lines); C1 fixed by the macro; C3 and C4 portability; Windows-only stores (COM interop and the others listed in `TESTING.md` §7.2) audited |
| Linux arm64 | Safe reset folds (I2); unsafe reuse would run | Full gain | `.S` stub (about 50 lines); weak-memory review of C8 and the lock-free reset (`gc/allocation.cpp:6410-6421`) (**inference** that nothing more is needed) |
| macOS arm64 | Same | Full gain | Same stub with Apple directives (outside the `.alt_entry` region); W^X is irrelevant because the stub never patches |
| Windows arm64 | Inert | Full gain | `.asm` stub (about 50 lines) |
| Android arm64/x64 | Same as Linux (**inference**) | Full gain after Linux | Nothing beyond Linux (**inference**) |
| riscv64, loongarch64 | Folds | **Always folds** until someone owns them | Stub (about 50 lines each) and RVWMO/LoongArch memory-model review; needs hardware |
| arm32, x86, wasm, iOS/tvOS/Mac Catalyst | Inert: no regions (`gc/gcpriv.h:150-153`) | Inert | — |
| Standalone GC (`clrgc`) | Inert: segments (`!BUILD_AS_STANDALONE`, `gc/gcpriv.h:150-153`) | Inert | — |
| Copy disabled (`UseGCWriteBarrierCopy=0`) | Folds (`vm/writebarriermanager.cpp:1240-1243`) | Full gain: the stub tail-jumps to `RhpAssignRef` instead | — |
| Interpreter (any target) | **Possible hole** (§4) | Folds | Target-independent guard |
| NativeAOT | Inert | Inert | Out of scope: no API in its CoreLib; stubs would go in `runtime/<arch>` |
| Mono | Out of scope | | |

**Order:**

1. **Linux x64 refactor** (no new target): remove I2 and I3; build the register lists from the macro; move to the stub if E1 allows; add the interpreter guard. This is where E1–E8 run.
2. **Linux arm64**, in a Linux VM on Apple Silicon hardware. It is the first weakly ordered target and the first with the narrow barrier convention, so it carries most of the unknown risk.
3. **Windows x64**, which can start now on the Windows host under this WSL2 machine. It is mostly portability, MASM and the ABI register set.
4. **macOS arm64**.
5. **Windows arm64**.
6. riscv64 and loongarch64 stay at always fold.

The brief's default of Linux arm64 and Windows x64 first stands. The evidence only says to start Windows x64 earlier, because its hardware already exists.

## 6. Testing per architecture

**Carry over unchanged:**

- Every C# program in `src/tests/GC/Arena` (`TESTING.md` §3).
- The 78 red-team attacks (`redteam/`).
- The oracle V1, V2 and V3. It is GC-side C++ built on `GcScanRoots`, so it is target-independent. The heap-0 limit matters only for server GC.
- `HeapVerify`, the fuzzer, auto-scope stress, and the repo GC and JIT suites.

**Adapt or add:**

- `stack-regs-across-exit-opt/-minopts` must hold live references in **every** callee-saved register of the target: 6 on SysV x64, 8 on Windows x64, 10 plus FP on arm64, 11 on riscv64.
- New attacks:
  - Windows home-area words.
  - The arm64 frame record.
  - An interpreted scope (E8).
  - A null-destination store inside a scope, through the stub.
  - Checked stores to stack locations, which must record no escape.
  - On arm64, cross-thread publication of a scope object under contention.
- The oracle needs nothing new.

**Cross-building and emulation.** A cross build of Linux arm64 on this x64 machine proves only that it compiles and links. qemu-user can run the functional suites slowly, but on an x64 host it does not reproduce arm64's weak ordering, and it says nothing about timing (**inference**). Treat qemu results as compile-plus-smoke only.

**An Apple Silicon Mac:**

- **Natively on macOS arm64:** the Apple ABI and assembler, W^X and MAP_JIT, real weak ordering, and timed runs.
- **In a Linux arm64 VM** (Virtualization.framework): Linux arm64 at near-native speed, with real weak ordering. Timings are good for comparisons within the VM; pin vCPUs and compare relatively.
- **Possibly Windows arm64** in a VM (**inference**: needs a Windows-on-Arm image and a hypervisor that supports it).
- It cannot test riscv64 or loongarch64, which need boards, or x64 timing.

## 7. What to measure on x64 now, before any port

| # | Experiment | Decides | Effort (estimate) |
|---|---|---|---|
| E1 | Stub that reads globals and tail-jumps to the stock `Bit_Region64`, against the integrated A1. `ArenaBench` at 1 and 12 threads, `ArenaWork` alloc and json, ASP.NET `/json` at 256 in flight, plus a microbenchmark of reference stores (gen0→gen0, gen0→gen2, arena→gen0, arena→arena) | 3g vs 3f on the targets that matter | 1–2 days |
| E2 | Stub compiled in, switches off, against the base `6d574553e55` on the same microbenchmark and on alloc | That the off cost is zero | 0.5 day |
| E3 | Today's runtime with a **ReadyToRun CoreLib** (every run so far used IL-only, `TESTING.md` §9): the escape tests pass with precompiled stores; startup and steady state with `DOTNET_ReadyToRun=0` | Whether retargeting the helpers covers precompiled code; the price of 3d | 1 day |
| E4 | A C++ barrier (store, escape and card), compiled not to touch SIMD, as the helper | The floor for 3c before arm64's register-saving thunk | 1 day |
| E5 | Close cost with the scalar scan forced (no AVX2) on alloc, json and ASP.NET | Whether arm64 needs a NEON scan | 0.5 day |
| E6 | Register lists from `ENUM_CALLEE_SAVED_REGISTERS`; `ArenaCloseCheck` and the red team give identical counters | That the portable form changes nothing | 0.5 day |
| E7 | Count `outerHits` (`vm/arenaclosecheck.cpp:916`) over all bodies and ASP.NET | Whether shortcut 2 can be deleted everywhere | 0.5 day |
| E8 | Checked build, interpreter enabled for one test method that holds a scope reference in a local across `Dispose` | Whether the interpreter hole in §4 is real today | 0.5 day |

## 8. What reading could not settle

- **When ReadyToRun code resolves `READYTORUN_HELPER_WriteBarrier`** (`inc/readytorun.h:405-406`) relative to GC initialization, and whether any code calls a barrier other than through the helper table (E3). The stub design depends on retargeting before the first resolution.
- **The stub's real cost** (E1), and every line count above. The counts are estimates from the shape of the existing code.
- **Whether `arenaclosecheck.cpp` and the rest of the prototype compile on Windows** at all (C3).
- **Whether arm64's JIT frames meet the site cache's conditions** in practice (all saved-register slots inside `[SP, caller SP)`, a fixed SP after the prolog). The cache's own checks fall back to the walk if they do not.
- **Whether the GC-side lock-free paths and the escape-byte protocol need barriers under weak ordering.** The argument uses only single-thread order (C8), but it has not been reviewed for arm64.
- **Whether the interpreter path can reach the exit through an active `InlinedCallFrame`** (E8).
- **Whether qemu-user's thread suspension and memory model** make functional arm64 runs meaningful on this machine.
