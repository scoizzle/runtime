# Arena safe reset: how much existing code breaks the two rules

> Stripped on `t3/arena-min`: the search logs and site tables (parts A to C) and the new attacks went; the full record is in tag `arena-save-2026-12-10/candidate`. The three switches written U X S here are now one, `DOTNET_GCArenaScopes=1`; the site frame cache, size hints and the red-team programs are not on this branch.

Safe reset (`GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1 GCArenaSafeReset=1`) holds only if all code that runs while a scope is open follows two rules (`safety-case.md`, claims B1 to B6):

- **Rule 1.** A reference to a scope object is written into GC heap memory outside the scope only through a hooked store: the JIT write barrier, the runtime's barriered copies (`ErectWriteBarrier`, `InlinedSetCardsAfterBulkCopyHelper`), the handle table, or the sync-block table.
- **Rule 2.** No other thread gets such a reference except by reading it from the heap or a handle.

This audit looks for code that breaks either rule in the runtime (`src/coreclr/vm`, `src/coreclr/gc`, both CoreLib trees) and in the libraries (`src/libraries`). Code read: `b8372bf6784` (branch `arena-spike`). Runtimes: the verified `Core_Root_cRelease` and `Core_Root_cChecked` builds of `80d3d5383c1`. Platform: Linux x64, workstation non-concurrent GC. Status: **Reported** (this worker's own runs).

## 1. Result

**No safe code breaks either rule.** None of the runtime or library code found can be reached from safe code to write a scope reference into the heap without a hook, or to hand a stack reference to another thread. Every break needs user code that calls a raw copy API on a reference (rule 1) or reads another thread's stack through a pointer (rule 2).

- **Part A (runtime stores):** 8 unhooked store sites or site groups. **1 can reach a destination outside the arena: raw block copies (`cpblk`, `Unsafe.CopyBlock*`, `Buffer.MemoryCopy`, `NativeMemory.Copy`)**, from unsafe code only. Every runtime path that copies references for safe code (boxing, cloning, array and span copies, reflection, interlocked, delegates) uses a hooked helper.
- **Part B (library raw copies):** 1,804 API call sites and 358 `T*` pointer sites. Class 1 (cannot carry a reference): 1,303 + 355. Class 2 (can carry one, through a barrier): 501 + 3. **Class 3 (can carry one with no barrier): 0.**
- **Part C (rule 2):** no library or runtime site hands the address of a local that holds a reference to another managed thread. The one in-process publisher of such an address (`ThreadBlockingInfo`) has no reader on another thread.
- **New breaks: 4, all unsafe.** Each aims the known `store-cpblk-gen0` break at another destination outside the arena: a finalizable object allocated inside the scope, a pinned object through `Buffer.MemoryCopy`, another thread's object, and an LOH array (the last is a missing-card bug today too). Each breaks 10 of 10 runs on Release and on Checked. **6 safe-code attacks on the same destinations through the runtime's own copies all hold**, 10 of 10 on both builds, each by a recorded store escape (counter 43).

Baseline (U1): the existing 68 attacks on the copied runtimes (`@Commit: 80d3d5383c124b5561c31c395b6f310bd5f10978`) give 66 held or reset-intact and 2 broken (`store-cpblk-gen0`, `xthread-stack-read`) on Release and on Checked, as in `safety-case.md`. With the audit attacks, the program has 78 attacks: on Release, 72 held or reset-intact and 6 broken.

## 6. Not covered

- The interpreter (`interpexec.cpp`), ReadyToRun CoreLib, GC stress and JIT stress.
- Windows-only code: COM interop (A8), `WindowsThreadPool`, varargs.
- Libraries code emitted by source generators (`gen/` directories): it lands in user assemblies.
- `src/libraries` native shims (`src/native`) were not searched; they hold no managed references except through `GCHandle`s (inference).
- Debugger, profiler and EventPipe callbacks into managed code.
- The class 2 counts for inferred `T` in `Unsafe.WriteUnaligned` rely on the JIT barrier for `stobj`, shown by `store-unsafe-write-*`, not re-proved per site.
