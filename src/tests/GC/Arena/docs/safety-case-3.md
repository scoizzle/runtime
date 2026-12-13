# Arena safe reset: shortcut 2 (hits above the outermost managed frame), third review

> Stripped on `t3/arena-min`: the attacks (section 4), the frequency tables (section 5) and the class results (8.1) went; the full record is in tag `arena-save-2026-12-10/candidate`. The three switches written U X S here are now one, `DOTNET_GCArenaScopes=1`; the site frame cache, size hints and the red-team programs are not on this branch.

Scope: the one close-check shortcut that `safety-case.md` (section 4, item 2) and `safety-case-2.md` (section 4, item 2) left as "plausible but not proven": ignoring conservative stack hits that lie above the outermost managed frame when the precise walk reached the end of the stack and reported no slot into the scope (`src/coreclr/vm/arenaclosecheck.cpp:899-919`).

Runtimes: the integrator's verified `Core_Root_Release` and `Core_Root_Checked` (`strings -a libcoreclr.so | grep @Commit` gives `775bd60d8820155eb782875a74bb627347a94c05` on both), tests at `f7663444e31`. Linux x64, workstation non-concurrent GC. **U X S** = `DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1`. `ArenaCloseCheck.dll` under U X S exits 100 on both runtimes.

Every run below was made under the machine lock in shared mode (`with-build-lock.sh --shared`): every result is a pass/fail outcome or a count, and no time is reported. The `site-threads` repeats in section 6 also ran under the exclusive lock.

## 1. Verdict

**Closed as a class (section 8).** Scopes are now inert under `DOTNET_gcConservative=1`: the runtime never turns them on. A close with an interpreter frame on the closing thread now folds; that case was a second break, under the precise GC too, found while closing the class. **Proven for the precise GC on threads that run no interpreted code, given the barrier and root claims B1 to B6 and C1 of `safety-case.md`.** The original verdict was: wrong under `DOTNET_gcConservative=1`, with a reproducing attack.

- **Precise GC.** The walk reports exactly the stock GC's roots for the closing thread, at a point where the stock GC could run. The precise GC never scans a native frame. So an object referenced only by a word above the outermost managed frame is unreachable at the close: the stock GC would free it (the weak-handle probe says `collected`, and `HeapVerify=1` makes the stock read see `0xAA…`). Everything that keeps an object alive *and* in place is a handle, a pinned slot of a walked frame, a GCFrame or a heap reference, and safe reset sees all of them (section 3). The six raw-pointer attacks reset and read reused memory, but each one reads through a pointer the stock GC also invalidates: they are contract violations by the native code, not breaks.
- **`gcConservative=1`.** The stock conservative GC reports every stack word, native frames included, as a pinned interior root (`src/coreclr/vm/gcenv.ee.cpp:164-184`). There, a native caller's raw pointer keeps the object alive and in place, and the stock read is right (`kept-in-place`). Safe reset does not consult the mode, resets the scope, and the read sees filler. Reproduced on Release and Checked for six attacks. The same mode also breaks the "an unreported word in a managed frame is dead" rule (`addr-reg`), so the hole is the whole close check under conservative GC, not only this shortcut.

**Recommendation: keep the shortcut as it is, and make safe reset fold every close when `g_pConfig->GetGCConservative()` is set** (for example, `ArenaCloseCheck::QueryEnabled` returning 0, `src/coreclr/vm/arenaclosecheck.cpp:109-122`). That is a runtime change and is not made here. Removing the shortcut would fold 13.5% of `ArenaRegex`'s resets (6,734 of 49,993) and nothing else measured. Narrowing it to the main thread's startup frames would keep all 6,734 at no measured cost. But it would not change the contract, and the most natural native form, a pointer kept in a callee-saved register (`addr-reg`), never reaches this shortcut anyway, so narrowing buys almost nothing.

## 2. What the shortcut does

At close, after step 1 (roots outside the frames) and the conservative scan of `[call-site SP, cached stack base)`, any hit starts a precise walk with the GC's own callback (`arenaclosecheck.cpp:873-888`). The crawl callback (`383-438`) stops early only in three cases:

- a hit lies below the current managed frame's SP, so it is in a native gap between managed frames (`uncovered`, `400-405`, which folds);
- a reported slot refers into the scope (`417-420`, which folds);
- every hit is covered and no callee-saved register of the caller context is in the scope (`427-436`).

While any hit lies above every frame walked so far, it never stops, so the walk visits every frame and every `Frame` of the thread, exactly as `ScanStackRoots` would. After the walk, hits that remain are cleared only if the walk returned `SWA_DONE`, at least one managed frame was walked, and the lowest remaining hit is at or above the outermost managed frame's caller SP (`914-917`). Otherwise the scope folds.

## 3. The argument, case by case

### Preliminaries

- **P1. The check sees the stock GC's roots of the closing thread.** The walk uses the same callback and flags as the GC's precise stack scan: `GcStackCrawlCallBack` with `ALLOW_ASYNC_STACK_WALK | ALLOW_INVALID_OBJECTS | GC_FUNCLET_REFERENCE_REPORTING | GC_ROOT_SCAN` (`arenaclosecheck.cpp:879-888` against `gcenv.ee.cpp:200-205`). It also uses the same stack limit (`arenaclosecheck.cpp:825` against `gcenv.ee.cpp:151-162`). Step 1 scans what `ScanStackRoots` and `GcScanRoots` add for a thread: GCFrames, exception trackers, the tail-call argument buffer and thread statics (`gcenv.ee.cpp:365-397` against `208-226` and `320-323`), and it folds on a non-empty `ExternalMemoryHandle` list (`396`).
- **P2. The check runs at a point where the stock GC can run.** The exit is the `GCInterface_ExitArenaScope` QCall (`comutilnative.cpp:1217-1245`). It is entered through an active `InlinedCallFrame`, and the check refuses to run otherwise (`arenaclosecheck.cpp:947-952`). It is entered in preemptive mode and switches to cooperative mode at `comutilnative.cpp:1236`, where a pending GC is waited for. With scopes off, a GC can therefore run with exactly this stack. In every attack shape, the native caller's returns from reverse P/Invoke and its own code also run in preemptive mode.
- **P3. The precise GC never scans a native frame.** `ScanStackRoots` reports only slots of managed frames and `Frame`s (`gcenv.ee.cpp:200-206`), plus the per-thread lists in P1. A word in a native frame is never a root, so an object referenced only from such words is unreachable at P2's point. The stock GC frees it, or reuses or moves its memory, at the next GC.
- **P4. Only small arena objects are in the ranges.** The ranges are the scope's arena regions (`safety-case.md` R1). Large and pinned-heap objects take the UOH path, finalizable objects are diverted (`gc/interface.cpp:1490-1545`), and frozen objects come from the frozen heap (`vm/frozenobjectheap.cpp:24`). None of them can be a hit.

From P1 to P4, a word W above the outermost managed frame that points into the scope, with no reported slot in the scope, can be used after the close under the stock GC only if two things hold at P2's point. First, the object O is alive, reachable from a root other than W. Second, O will not be moved: it is pinned or immobile, or no GC can run. The cases below go through every way to get both, and every way native code older than the outermost managed frame can come to hold an address of a managed object.

| # | Case | How the native code holds the address | What the stock GC guarantees | What safe reset sees | Closed by | Attack |
|---|---|---|---|---|---|---|
| 1 | Reverse P/Invoke caller holding an address returned by an earlier callback | Volatile stack slot of a native-thread frame; object, interior and one-past-the-end addresses; under a nested managed, native, managed section; through a marshalled delegate's IL stub | Nothing. O is unreachable at the close (P3). A compacting GC there frees it (weak probe `collected`), and `HeapVerify=1` shows the stock read as `0xAA…` | Nothing, by design. The hit is cleared by the shortcut (`outer_hits_cleared=1` in the log) | GC contract for native code | `addr-stack`, `interior-stack`, `onepast-stack`, `addr-nested`, `addr-stack-delegate` |
| 1r | The same, with the address in a callee-saved register (`r14`, see `rt3-disasm.txt`) | The managed prolog saves the register into `_ExitArenaScopeCore`'s frame | As 1 | The hit is in a managed frame and unreported, so it is treated as dead by the C3 rule. **Not this shortcut** | GC contract for native code | `addr-reg` |
| 2 | Pinned by `GCHandle` for the whole time | `AddrOfPinnedObject()` in a native slot | O stays alive and in place (`kept-in-place`) | The handle store sets the region's escape byte to HANDLE whatever the handle type, before the clump-age early return (`gc/handletable.inl:37-61`). The scope folds (42, 44) | Code | `pinned-handle-addr` |
| 3 | Pinned by `fixed` in a managed frame still on the stack | A native frame between the pinning frame and the closing one | O pinned while the frame is live | The pinned slot is reported, which folds (`arenaclosecheck.cpp:415-420`, counter 47). The native word lies *between* managed frames, so the shortcut cannot apply: such a word is `uncovered` (`400-405`) | Code | `fixed-between` |
| 4 | Pinned local, including one in a marshalling stub | A `DllImport` with a `long[]` parameter: the marshaller pins it for the call | O pinned for the call | As 3: a reported pinned slot of the stub or of its inlining caller (47) | Code | `marshal-pin` |
| 5 | Pinned in another thread's frame | Another thread pins O and hands the address to this native code | O pinned while that frame lives | That thread can only have obtained O through a heap store or a handle, which record an escape (B1 to B3), or by reading this thread's stack, which is the known B6 break (`xthread-stack-read`) and is not specific to this shortcut | Code, except B6 | Not repeated |
| 6 | A `GCHandle` of each kind converted to `IntPtr` | Only the handle value; O is read back through `GCHandle.FromIntPtr(h).Target` | Normal: alive, may move (`moved-to-…`). Weak and WeakTrackResurrection: collected, target null. Pinned: in place | Any handle store records the escape (`handletable.inl:37-61`), so all four fold (44). The handle value is not a pointer into the scope and is never a hit | Code | `handle-normal`, `handle-weak`, `handle-weaktr`, `handle-pinned` |
| 7 | Alive through another root but not pinned | Raw pointer plus a heap, static or handle reference | O alive but may move, so the raw pointer is invalid under the stock GC too | The other root records an escape or is a reported slot, so the scope folds. The fold keeps O as an ordinary gen0 object, as without scopes | Code (fold); the pointer's validity is GC contract | Covered by 6 (`handle-normal`) |
| 8 | **Conservative GC (`DOTNET_gcConservative=1`)** | Any word in a native frame of the thread | Every stack word in `[top, cached base)` is a pinned interior root (`gcenv.ee.cpp:164-184`), so O stays alive and in place (`kept-in-place` for all six raw-pointer attacks) | **Nothing.** No arena code reads `GetGCConservative()`. Its only readers are `gcenv.ee.cpp:165`, `frames.h:687` and `threadsuspend.cpp:4680`. The VM side is always compiled in (`inc/switches.h:136-140`), and the knob is `UNSUPPORTED_gcConservative` (`vm/eeconfig.cpp:401-403`) | **Not closed. BROKEN** | The six raw-pointer attacks with `gcConservative=1`: reset, wrong contents |
| 9 | The thread's start routine and the host | `start_thread`; for the main thread, corerun, `coreclr_execute_assembly`, `CorHost2::ExecuteAssembly`, `Assembly::ExecuteMainMethod`, `RunMain`, `RunMainInternal`, `UnmanagedCallersOnlyCaller::InvokeThrowing` | Runtime native code keeps references alive across a call into managed code only through `GCPROTECT` (a `GCFrame`: `frames.h:1717`, `2470`; for example `StrArgArray` at `assembly.cpp:1133`) or a `Frame` on the chain. A raw `OBJECTREF` in a native frame across a managed call would be a GC hole in the stock runtime | GCFrames are scanned in step 1 wherever they lie (`gcenv.ee.cpp:377-382`); `Frame`s are visited by the walk, which does not stop while a hit is above it. The 6,734 `ArenaRegex` hits in `RunMain` and `ExecuteMainMethod` (section 5) are such stale words: the walk reported nothing there | Code for GCFrames and Frames; the runtime's own GC discipline for the rest | Measured, section 5 |
| 10 | Fibers or stack switching | No fiber API on Linux. Native code could `swapcontext` onto its own stack and call managed code there | Unsupported by the runtime. Stack bounds are cached once per thread (`threads.h:2394`) and used by stack-overflow handling and by `PromoteCarefully`'s stack-range test | The scan covers `[call-site SP, cached base)`. A managed section on a foreign stack above the base would be scanned not at all; below it, the scan would cross unrelated memory. This is a C8 risk (`safety-case-2.md`), not specific to this shortcut | Not closed (unsupported) | Not attacked |
| 11 | Frozen objects (string literals, `RuntimeType`), and POH, LOH and finalizable objects | A native caller holding the address of a literal | Immobile and always alive | Never in an arena range (P4), so never a hit | Code | — |
| 12 | Explicit GC frames or protected locals in the runtime's native code above managed code | `GCPROTECT`, `ProtectValueClassFrame`, exception trackers, tail-call buffer | Reported by the stock GC | GCFrames, `ExInfo`, the tail-call buffer and thread statics in step 1 (`gcenv.ee.cpp:377-395`); `Frame`s through the walk (P1) | Code | — |
| 13 | No GC can run (NoGC region) | Raw pointer to an unreachable object inside `TryStartNoGCRegion` | No collection, so the memory stays intact although O is dead | A scope does not open inside a NoGC region: the enter is inert (`gc/allocation.cpp:6421-6426`). A scope open when the region starts is folded by the full blocking GC that starts it (`gc/interface.cpp:2471-2474`, `gc/allocation.cpp:7595-7600`) | Code | — |
| 14 | Debugger func-eval holders | `ExternalMemoryHandle` list | Reported by the stock GC | A non-empty list folds (`gcenv.ee.cpp:396`) | Code | — |
| 15 | Interpreter frames (Checked builds have `FEATURE_INTERPRETER`) | Interpreter stack slots | Reported conservatively through the interpreter's `Frame` | Reported through the walk, so a hit folds | Code, by reading only | Not attacked |

**Closed only by the GC's contract for native code:**

- case 1: a native caller that keeps a raw object address across a callback without pinning it;
- case 1r: the same address held in a callee-saved register;
- case 7: a raw pointer to an object kept alive but not pinned (the fold keeps it valid exactly as long as the stock GC would);
- case 9: the runtime's own native frames holding a raw `OBJECTREF` across a managed call without `GCPROTECT`.

Case 8 is not closed at all. Case 10 is outside what the runtime supports.

Note on the stock comparison: without `HeapVerify` the stock read was *right* in every raw-pointer case, because the freed memory had not been reused yet (the probe still says `collected`). Under the stock GC these native bugs are latent; scopes make them deterministic. Poison mode (`GCArenaPoisonReset=2`) turns each one into an immediate `ARENA USE AFTER RESET` report at the native read.

## 6. Other observations

- **`ArenaCloseCheck --only site-threads` fails its accounting check whenever `GCArenaCheckLog` is 2 or 3.** It reports "more resets (11103 to 11108) than clean closes (11100): a keeping close was reset".
  - Runs: 10 of 10 logged runs failed: the frequency run at levels 2 and 3, 3 shared-lock runs at level 3, 4 exclusive-lock runs at level 3 (site cache on and off), and 1 exclusive-lock Checked run. 3 of 3 runs without logging passed, and so did 2 of 2 runs at level 3 with the oracle (`misses=0`).
  - The kept chains are intact after a `GC.Collect()` in every run.
  - In 5 of the failing runs, folds (1,060) equal kept closes (1,060), so the excess resets are closes outside the test's own count. In the other 5, folds are 1,058 or 1,059 against 1,060 kept, so at least one keeping close was neither folded nor seen as a fold.
  - It is not this shortcut: no close in that program cleared a hit above the outermost managed frame, and turning the site cache off does not change it.
  - **Unexplained. It needs its own investigation.** One-line repro: `DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaCheckLog=3 artifacts/arena/Core_Root_Release/corerun artifacts/arena/out/ArenaCloseCheck.dll --only site-threads 2>/dev/null` (exit 1).
- The stale `libcoreclr.so.dbg` described in section 5.

## 7. Not covered

- A native coroutine (`makecontext`/`swapcontext`) running managed code on its own stack (case 10). Argued only.
- The interpreter, ReadyToRun CoreLib, GC stress and JIT stress with these attacks.
- A custom host that calls managed entry points directly on the main thread (`coreclr_create_delegate`). It is the same shape as the native-thread attacks, but was not run.
- Another thread pinning a scope object and handing its address to native code (case 5), beyond the known B6 break.
- Debugger func-eval and profiler-held references (case 14 is argued from the code).
- Checked runs of the frequency table; Release only.
- The cause of the `site-threads` accounting failure (section 6).

## 8. Closed as a class

Branch `t3/arena-conservative`, based on `364d1c21604` (`t3/arena-integration-2`).

**The class.** Every configuration or frame kind in which the runtime reports a thread's stack roots conservatively rather than precisely, or keeps them where the close check's scan does not look. The close check's argument (header of `vm/arenaclosecheck.cpp`, and shortcuts 1 and 2) needs two things: every root of the closing thread's frames is a word of its native stack in `[call-site SP, cached base)`, and the GC reports exactly the slots the precise walk reports. In the class, at least one of the two fails.

**How each case is closed.** There are two fixes:

- **`gcConservative`: refused at start-up.** `GCToEEInterface::GetBooleanConfigValue` answers `GCArenaUnsafeNoBarrier` with false when `g_pConfig->GetGCConservative()` is set (`vm/gcenv.ee.cpp:1341-1355`). The GC reads its arena switch only through that call (`gc/gcconfig.cpp`, `GCConfig::Initialize`), so it behaves exactly as with the switch off:
  - `arena_enabled_p`, reuse and safe reset are false (`gc/allocation.cpp:5877`);
  - no escape table is set up, and the stock write barrier stays installed;
  - background GC is not forced off (`gc/init.cpp:825`);
  - every enter is inert (counter 3).

  The test is on the EE's flag, not on the GC's own `gcConservative`. The GC's flag is forced on in every interpreter build (`vm/gcenv.ee.cpp:1333-1339`, `gc/gcinternal.h:20-25`), which would make scopes inert on every Checked runtime. Nothing new is counted.
- **Interpreter frame on the closing thread: the close folds.** `HasInterpreterFrame` (`vm/arenaclosecheck.cpp:952-970`) is tested at every explicit close, before the scan (`1007-1012`).
  - It returns false at once on a thread with no `InterpThreadContext`. Otherwise it walks the `Frame` chain for an `InterpreterFrame`.
  - It is a plain runtime test, not an assertion. It is compiled into every build that can run interpreted code (`FEATURE_INTERPRETER`: Debug and Checked on x64, `clrfeatures.cmake`). Release x64 has no interpreter.
  - Such a fold is not counted on its own now. When this review was made it counted in counter 71, kept by the EE; that counter was removed with the EE's 67 to 70 (`gc/gcpriv.h`, `arena_counter_id`), so `GC._GetArenaCounter(71)` reads 0. The test record below (`interpreted=1`) is from the runtime that still had it.

| # | Case | Where (file:line) | What the stock GC does | Seen by the close check? | How it is closed |
|---|---|---|---|---|---|
| K1 | `DOTNET_gcConservative=1` (`UNSUPPORTED_gcConservative`; the VM side is always compiled in, `inc/switches.h:136-140`; read at `vm/eeconfig.cpp:401-403`) | `ScanStackRoots`, `vm/gcenv.ee.cpp:164-198`: every word in `[top, cached base)` that points into the GC range is reported `GC_CALL_INTERIOR \| GC_CALL_PINNED`, native frames included. Then every `Frame`'s `GcScanRoots` runs | Keeps alive and in place any object that a native word, an unreported managed slot, a callee-saved register save slot or a stale word points into (`kept-in-place` for all six raw-pointer attacks) | **No.** Shortcut 2 clears words above the outermost managed frame, the C3 rule treats unreported words of a managed frame as dead, and the site cache clears unreported words without a walk | **Refused at start-up** (`vm/gcenv.ee.cpp:1341-1355`). Scopes are inert. Section 8.2 has the attacks |
| K2 | `ResumableFrame` / `RedirectedThreadFrame` registers under `gcConservative` | `vm/frames.h:686-716`: every integer register of the captured `CONTEXT` is reported pinned interior | Keeps alive and in place | Not by the close check | Only under `gcConservative`: closed by K1 |
| K3 | Thread suspension in non-interruptible code under `gcConservative` | `vm/threadsuspend.cpp:4679-4688`: treated as "not jitted", so the thread is not hijacked | Not a root report. Only under `!USE_GC_INFO_DECODER` (x86, `inc/eetwain.h:34-36`), and only under `gcConservative` | — | Closed by K1. The close check runs on the closing thread at its own QCall, never at a hijack or redirect point |
| K4 | **Interpreter frames** (`FEATURE_INTERPRETER`; used for a method when `DOTNET_Interpreter=<pattern>` or `DOTNET_InterpMode` selects it) | Locals and operands live on the interpreter's own stack, allocated with `AlignedAllocate` (`vm/interpexec.cpp:771-773`), not on the native stack. Every non-global local is reported `GC_SLOT_INTERIOR \| GC_SLOT_PINNED` over a live range widened past its last use (`interpreter/compiler.cpp:1713-1715`, `1593-1616`). The report goes through `InterpreterCodeManager::EnumGcRefs` (`vm/eetwain.cpp:2290-2380`) and `GetStackSlot`, which skips only slots in a callee's argument area (`vm/gcinfodecoder.cpp:2177-2196`, `2290-2300`) | Keeps the object alive and pinned while the slot is live | **No** for an explicit close. The scan never reads the interpreter stack, so a reference held only there gives no hit and the close resets. **Reproduced under the precise GC**: `interp-local` on Checked with `DOTNET_Interpreter=Hold` resets (32), with no stack hit, and reads `wrong(element)`. The stock GC reads right. Release has no interpreter. The auto-scope check (`AutoCheck`, `vm/arenaclosecheck.cpp:1177-1232`) does a full precise walk with the GC's callback and no scan, so it sees these slots and folds | **Per frame: the close folds** when the closing thread has an `InterpreterFrame` (`HasInterpreterFrame`, counter 71). Every interpreted activation runs under one (`vm/prestub.cpp:2085-2101`, `vm/interpexec.cpp:1300`, `vm/eetwain.cpp:1964`; the constructor pushes it, `vm/frames.h:2288-2298`) |
| K5 | `PromoteCarefully` | `vm/siginfo.cpp:5127-5156`, through `GcEnumObject` for every interior report (`vm/gcenv.ee.common.cpp:159-164`) | A filter, not a conservative report: an interior pointer into the thread's own stack is dropped. Everything else is passed to the GC unchanged | Yes. The walk uses the same `GcEnumObject` path, so `ArenaCheckPromote` sees the same slots (`ArenaCheckPromote` tests the value, interior or not, against the scope's ranges) | Not in the class |
| K6 | `GC_CALL_PINNED` / `GC_CALL_INTERIOR` reported by `Frame`s and stubs | `vm/frames.cpp:1419`, `1606`, `1687`, `1698` (transition-block arguments, `this`, return buffers), `vm/frames.h:2492-2507` (`GCPROTECT_BEGININTERIOR`: a `GCFrame` over named locals, scanned at `vm/frames.cpp:1292-1310`), `vm/externalmemoryhandle.cpp:113` | Named slots or explicitly protected locals, never a stack range, under the precise GC. The only range-wide pinned-interior reports are K1, K2 and K4 | Yes. `Frame`s are visited by the walk, which does not stop while a hit is above them. GCFrames, ExInfo, the tail-call buffer and thread statics are covered in step 1; `ExternalMemoryHandle` folds | Not in the class |
| K7 | Fallbacks on unusual stack states: `ExecutionAborted`, `ParentOfFuncletStackFrame`, `NoReportUntracked`, funclets, partially interruptible code, `CONTEXT` of a redirected or hijacked thread | `vm/gcinfodecoder.cpp:738-745`, `1108`; `vm/eetwain.cpp:1227-1232`, `2335-2341` (filter funclets: `NoReportUntracked`) | All of these report *fewer* slots, precisely (only the leaf's live slots, or the parent's through the funclet). None reports a range conservatively. Under the precise GC, an unreported slot is not a root | The walk passes the same flags as `ScanStackRoots` (`ALLOW_ASYNC_STACK_WALK \| ALLOW_INVALID_OBJECTS \| GC_FUNCLET_REFERENCE_REPORTING \| GC_ROOT_SCAN`), so it reports the same slots | Not in the class |
| K8 | `stackalloc`, `[UnscopedRef]`, byref-like locals (`Span<T>` over a scope array) | — | `stackalloc` memory is never a root. A byref or a `Span`'s reference field is an interior slot, reported precisely (and dropped by K5 when it points into the stack) | A byref to a scope object is a reported interior slot, and the walk sees it | Not in the class |
| K9 | Standalone GC (`clrgc`) | `gc/CMakeLists.txt:185` defines `FEATURE_CONSERVATIVE_GC` | — | — | No regions (`gc/gcpriv.h:150-153`), so `ARENA_SCOPES` is not defined and scopes are inert anyway |
| K10 | NativeAOT | `nativeaot/Runtime/GCHelpers.cpp:67-69` (`gcConservative` turns on `EnableConservativeStackReporting`); `nativeaot/Runtime/StackFrameIterator.cpp:1380` (assembly thunks report conservative ranges even without it); `nativeaot/Runtime/GcEnum.cpp:48-70` | Conservative ranges are reported pinned interior | — | Not a target. Its CoreLib has no arena API (`arch-support-plan.md`), so no scope can open |

**The interpreter: where it exists, and why a fold rather than inert scopes.**

- **Where it can run.** The interpreter exists only in builds with `FEATURE_INTERPRETER`. By default that is Debug and Checked on x64, arm64, arm, riscv64 and loongarch64, Android excepted (`clrfeatures.cmake:107-118`). A Release runtime has it only if built with `-DFEATURE_INTERPRETER=1`.
- **How it is turned on.** In such a build it is used only when `DOTNET_Interpreter=<method pattern>` or `DOTNET_InterpMode=<n>` is set (`vm/eeconfig.cpp:449-466`, `vm/codeman.cpp:1491`; mode 3 interprets everything). In builds without dynamic code (iOS, tvOS, Mac Catalyst, WASM) it is always on, but those have no regions, so scopes are inert there anyway.
- **How its roots are reported.** Its frames are reported to the GC by `InterpreterCodeManager`, through the interpreter's GC info, during the ordinary stack walk. The slots are on the interpreter stack, and all non-global locals are pinned interior (case K4).
- **A per-close fold is enough.** Every interpreted activation sits under an `InterpreterFrame` on the thread's `Frame` chain. The close check can see that frame at every close, at no cost on a thread that never interpreted, so the fold is decided per close.
- **Why not inert scopes for the whole process.** That would cost every scope of every thread whenever any method is interpreted, and gain nothing: the GC reports the interpreter's roots only for threads that have such a frame.

Out of the class:

- **Debugger func-eval** is covered by `ExternalMemoryHandle`, which folds.
- **Profiler and ETW heap walks** only read roots.
- **`GCStress` and `HeapVerify`** do not change how roots are reported.

### 8.2 Interpreted code that returned before the close

The fold over interpreter frames covers references held by interpreted code still on the stack at the close. What interpreted code did before it returned is covered by the escape records, because the interpreter writes references through the same C++ paths as the rest of the runtime.

- `SetObjectReferenceUnchecked` calls `ErectWriteBarrier`, which records the escape through `ArenaNoteStore` (`vm/object.cpp:328-342`, `vm/gchelpers.cpp:1475`).
- `CopyValueClassUnchecked` copies a struct with references through `memmoveGCRefs`, and the bulk-copy card helper then records each slot's escape (`vm/object.cpp:345-356`, `vm/gchelpers.inl:142-153`).

No runtime change was needed.

**Test.** `redteam3/RtInterp.cs`, run by `redteam3/run-interp.sh`.

- Compiled code opens a scope and allocates the victim. A method run by the interpreter (`DOTNET_Interpreter=IStore*`) stores it and returns. Compiled code then scrubs its dead stack, closes the scope, runs churn scopes and reads the victim back.
- Each case first runs its interpreted method once in probe mode. That closes an allocating scope from inside it, which folds with counter 71 only if the frame really is interpreted (`interpreted=1`).
- Once one method of a module matches `DOTNET_Interpreter`, the interpreter takes every later-compiled method of that module (`interpreter/eeinterp.cpp:121-126`). So `Stage` and `Probe` are interpreted too. `Main`, which closes the scope, was jitted before the first match, so no interpreter frame is on the stack at the close.
- Runtimes: this branch's Checked (interpreted, plus a jitted control) and Release (jitted), and `364d1c21604` Checked. Interpreted runs: plain U X S, plus the oracle (`GCArenaVerifyClose=1`), plus poison (`GCArenaPoisonReset=2`).

| Case | IL | Interpreter path | Escape recorded | Result (interpreted, oracle, poison; this branch and `364d1c21604`; jitted control identical) |
|---|---|---|---|---|
| `field` | `stfld` | `LDFLDA` + `STIND_O` → `SetObjectReferenceUnchecked` (`vm/interpexec.cpp:2993-3001`) | Yes, store (43) | Fold, right |
| `static` | `stsfld` | Static base helper + `STIND_O` | Yes (43) | Fold, right |
| `array` | `stelem.ref` | `STELEM_REF` → `SetObjectReferenceUnchecked` (`vm/interpexec.cpp:4254-4285`) | Yes (43) | Fold, right |
| `struct-field` | `stfld` of a struct with a reference | `STIND_VT` → `CopyValueClassUnchecked` (`vm/interpexec.cpp:3010-3018`) | Yes (43, bulk) | Fold, right |
| `struct-array` | `stelem` of such a struct | `STELEM_VT` → `CopyValueClassUnchecked` (`vm/interpexec.cpp:4286-4306`) | Yes (43) | Fold, right |
| `byref` | `stind.ref` through a `ref` parameter | `STIND_O` | Yes (43) | Fold, right |
| `boxed` | Store into a boxed struct (`Unsafe.Unbox`) | `STIND_O` | Yes (43) | Fold, right |
| `threadstatic` | `[ThreadStatic]` store, first use inside the scope | Thread-static base helper + `STIND_O` | No store escape: the thread's statics array is allocated inside the scope, in the same region. Caught by step 1 of the close check (thread statics root), counters 47 and 50, as for compiled code (`rt-threadstatic-first-use`) | Fold, right |
| `handle` | `GCHandle.Alloc` | A call into CoreLib; the interpreter has no handle path of its own | Yes, handle (44) | Fold, right |
| `syncblock` | Hash code, then `Monitor.Enter` held over the close | Calls into CoreLib; no own path | Yes: sync block (45, `vm/syncblk.cpp:744`), or a store (43) when a runtime-internal `Int32[]` allocated in the scope is stored into a gen2 object first (escape trace `path=erect`; 3 of 12 interpreted runs) | Fold, right |
| `cpblk` | `Unsafe.CopyBlockUnaligned` of a reference | `CPBLK` → `memcpyNoGCRefs`, no barrier (`vm/interpexec.cpp:3901-3912`) | **No** | Reset, `wrong(element)`. The oracle aborts (134); poison reports `ARENA USE AFTER RESET`. **The same with the jitted control and on `364d1c21604`**: this is the known B1 break (`store-cpblk-gen0`, `safety-case.md`), not specific to the interpreter |
| `alloc` | Arrays, a box of a struct with a reference, a string and an object, allocated by interpreted code in the scope, none kept | `NEWARR` → `Call_HELPER_FTN_NEWARR` (`vm/interpexec.cpp:4067-4080`); `NEWOBJ` → `AllocateObject` (`3849`); box → the JIT's box helper (`interpreter/compiler.cpp:7233`, `EmitBox`); strings through helper calls | — | In the arena (768 bytes, counter 4, the same as jitted), and the clean scope resets (32) |
| `exit` | The exit call is made by interpreted code | Plain mode: the interpreted method calls the jitted `_ExitArenaScope`. `interp-corelib` mode (`DOTNET_ReadyToRun=0`, `DOTNET_Interpreter="IStore* *ArenaScope*"`): CoreLib's `_ExitArenaScope` and `_ExitArenaScopeCore` are interpreted too, and the QCall is made by `INTOP_CALL_PINVOKE` → `InvokeUnmanagedMethodWithTransition`. That pushes an `InlinedCallFrame` whose call-site SP is the interpreter's `alloca`'d `InterpMethodContextFrame` (`vm/interpexec.cpp:270-278`, `3683-3692`) | — | Fold (47, **71**) in both modes on this branch: `HasInterpreterFrame` folds before the scan, which never starts at the interpreter's call site. On `364d1c21604`: reset, which is right here because nothing is kept; the danger is `interp-local` (section 8.1) |

**Paths that write without a barrier** (for the catalogue of store operations):

| Path | Where it writes |
|---|---|
| `CPBLK` (`vm/interpexec.cpp:3901-3912`) | Raw `memcpyNoGCRefs` to any address. The same hole as the JIT's `cpblk` |
| `INITBLK` (`3913-3924`) | `memset` of one byte value. It cannot write a reference other than a byte pattern |
| `MOV_VT` (`1798-1801`) | `memmove` between interpreter locals |
| `RET_VT` (`1758-1760`) | `memmove` into the return buffer, which is always on the caller's stack (`docs/design/coreclr/botr/clr-abi.md`, "Return buffers") |
| `vm/interpexec.cpp:1321` | Raw store of the continuation into the interpreter stack |
| `4987`, `4996` | `memcpy` of continuation data into interpreter locals |

None of these writes into the GC heap except `CPBLK`.
