# Arena safe reset: how much existing code breaks the two rules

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

## 2. Part A: the runtime's own stores

### How the sites were found

All counts below are over `src/coreclr/vm/*.{cpp,h,inl}` unless a path is given.

| Search (ripgrep / grep -E) | Hits | What they are |
|---|---|---|
| `VolatileStore\(\(Object\s*\*\*\)\|\*\s*\(\s*Object\s*\*\*\s*\)[^;=]*=[^=]\|InterlockedCompareExchangeT\(\s*\(Object\|InterlockedExchangeT\(\s*\(Object` | 4 | `SetObjectReferenceUnchecked` (`object.cpp:338`, hooked right after), `LoaderAllocator::CompareExchangeValueInHandle` (`loaderallocator.cpp:975`, `ErectWriteBarrier` right after), the interpreter (`interpexec.cpp:1321`), one read (`comutilnative.cpp:2237`) |
| `\bSetObjectReference(Unchecked)?\s*\(` | 111 | hooked (`ErectWriteBarrier`, `gchelpers.cpp:1464-1470`) |
| `\bmemmoveGCRefs\s*\(` callers, `CopyValueClass(Unchecked)?` | 5, 16 | hooked (`InlinedMemmoveGCRefsHelper` then `InlinedSetCardsAfterBulkCopyHelper`, `gchelpers.inl:142-153`); the no-GC-pointer branch of `CopyValueClassUnchecked` (`object.cpp:358-384`) copies no reference |
| `\bmemcpyNoGCRefs\s*\(` | 64 | strings, byte arrays, signatures, contexts, primitive enum values; no reference by contract |
| `\b(memcpy\|memmove\|CopyMemory\|MoveMemory)\s*\(` | 231 | no destination is a GC object: the same search restricted to a destination expression that names object data (`GetDataPtr\|GetBuffer\|UnBox\|GetData\(\)\|GetRawData\|GetAddress\|GetDirectPointer\|OBJECTREFToObject\|ARRAYREF\|STRINGREF\|Object\s*\*`) finds 0. The ones near references: `syncblk.cpp:656,868` (grows or shadows the native sync table, whose entries were hooked by `NewSyncBlockSlot`), `threadstatics.cpp:601` (copies handles), `clrvarargs.cpp:104` (native `va_list` buffer) |
| raw `OBJECTREF` member setters in `object.h` (`^\s+m_WrappedObject\s*=\|^\s+m_array\s*=`) | 7 | 5 COM wrapper types under `FEATURE_COMINTEROP` (`object.h:1434-1711`, not in a Linux build); 2 `StackTraceArray` setters, a `GCPROTECT`ed stack holder |
| `ObjectHandleOnStack\.Create\(ref` in both CoreLib trees | 175 | the QCall out-slot; `ObjectHandleOnStack::Set` (`qcall.h:221-229`) stores raw. Every site passes a local (8 `_this = this` copies, one `out` local's field `result._largeResult`, `MdImport.cs:324`, whose callers all pass locals) |
| JIT: `GTF_IND_TGT_NOT_HEAP\|GTF_IND_TGT_HEAP` in `src/coreclr/jit/*.cpp` | 38 | the barrier elision rules, read in `gcinfo.cpp:227-262`, `assertionprop.cpp:5453-5590`, `importer.cpp:10164-10186,11318,12012`, `morph.cpp:7276-7290`, `async.cpp:4043`, `lower.cpp:5806` |
| JIT: intrinsic expansions that could copy a reference raw (`NI_System_Buffer_Memmove`, `NI_System_Threading_Interlocked_Exchange`) | 2 | `Buffer.Memmove<T>` is expanded only for a primitive `T` (`importercalls.cpp:5529-5545`); `Interlocked.Exchange<T>` only for integral or `TYP_REF` with a null or frozen value (`importercalls.cpp:4566-4592`); a struct `T` is not expanded, and the managed body throws for anything not primitive or enum (`Interlocked.cs:249-252`) |
| Frozen-heap allocation (`TryAllocateObject` callers) | 4 | `TryAllocateFrozenSzArray` and `TryAllocateFrozenObject` refuse types with GC pointers (`gchelpers.cpp:606-609`, `1193-1196`); static boxes go frozen only without GC pointers (`methodtable.cpp:3496`); `RuntimeType` (`typehandle.cpp:354`) whose only reference field, `m_keepalive`, is `readonly` and null for a non-collectible type (`RuntimeType.CoreCLR.cs:2326`) |
| `src/coreclr/gc` | — | the GC writes references into objects only while a GC runs (mark, plan, relocate, compact). G1 in `safety-case.md` folds or roots every open scope first. Handle stores are hooked (`handletable.inl:39-61`) except `HndSetHandleExtraInfo` |

### The table

"Outside the arena" means: can the destination be heap memory outside the scope while the writing thread is in the scope? The kinds checked are a large-object or pinned-heap allocation, a finalizable object (both allocated outside the arena even inside a scope, B5), a frozen object, an object allocated before the scope opened, and an object that belongs to another thread.

| # | Site | Why no hook | Outside the arena? | Test | Result |
|---|---|---|---|---|---|
| A1 | IL `cpblk` (`Unsafe.CopyBlock`, `Unsafe.CopyBlockUnaligned`), and the byte copies it is equivalent to: `Buffer.MemoryCopy`, `NativeMemory.Copy` (public); `SpanHelpers.Memmove`, `Buffer.Memmove(ref byte, ...)`, `Buffer._Memmove` (internal) | Untyped block copy: no GC layout, so the JIT emits a plain copy and the managed helpers move bytes | **Yes, all five kinds.** A gen0 destination is correct under today's GC (no card needed): one allocated before the scope, a finalizable object allocated in the scope, another thread's object. A gen2, LOH or POH destination is already a missing-card bug today | `store-cpblk-gen0` (before the scope); `audit-cpblk-finalizable`; `audit-memorycopy-pinned`; `audit-cpblk-other-thread-dest`; `audit-cpblk-loh` (LOH, not correct today) | **BROKEN**, all five, 10/10 Release and 10/10 Checked |
| A2 | IL `initblk` (`Unsafe.InitBlock*`), `SpanHelpers.ClearWithoutReferences`, `ClearWithReferences` | Fills bytes | Yes, but it writes zeros or a byte pattern: it cannot carry a reference (a non-zero pattern in a reference slot is a bug today) | none needed | — |
| A3 | `JIT_CheckedWriteBarrier` (`amd64/patchedcode.S:80-101`) | Stores raw when the destination is outside `[g_lowest_address, g_highest_address)`, before the arena hook in `JIT_WriteBarrier` | Only a frozen object is heap memory outside that range, and no frozen object has a writable reference field (frozen-heap row above). Writing one anyway is a bug today too: frozen objects are not traced | none (not reachable) | — |
| A4 | JIT barrier elision | Value is null or a frozen-object constant (`gcinfo.cpp:236-240`, `assertionprop.cpp:5543-5558`); target is not heap: a local, a field of a byref-like type, an implicit-byref local, the return buffer (`importer.cpp:12012`, return buffers are never on the heap) | No: the value cannot be a scope reference, or the destination is not heap | covered by `store-*` in `safety-case.md` | held (existing) |
| A5 | `HndSetHandleExtraInfo` (`gc/handletable.cpp:419-432`) | Writes a dependent handle's secondary with no hook | The handle table, not heap. Callers: `SetDependentHandleSecondary` (`objecthandle.cpp:823`), which hooks first (B3), and `GCHandleManager::SetExtraInfoForHandle` (`gchandletable.cpp:168`), which has no caller in `src/coreclr/vm` (search `SetExtraInfoForHandle`) | `dep-secondary-*` (existing) | held (existing) |
| A6 | `QCall::StringHandleOnStack::Set`, `ObjectHandleOnStack::Set`, `ByteRefOnStack::Set` (`qcall.h:170-183`, `221-228`, `260-269`) | Out-slot store | No: the slot is a local of the managed caller. Checked builds assert it (`Thread::IsAddressInCurrentStack`, `qcall.h:181,226,267`); all 175 managed `ObjectHandleOnStack.Create` sites pass locals | none needed | — |
| A7 | Interpreter continuation store (`interpexec.cpp:1321`) and its `SetObjectReferenceUnchecked`/`CopyValueClassUnchecked` calls | Raw store of the continuation argument into the interpreter stack | Interpreter stack, not heap; the interpreter is not used on x64 by default | not run | — |
| A8 | COM wrapper setters (`object.h:1508,1544,1580,1662,1701`) | Raw `OBJECTREF` assignment into a heap object | Would be yes, but `FEATURE_COMINTEROP` only (Windows) | not built here | — |

**Hooked paths that do reach outside destinations (checked, not breaks):** boxing (`CastHelpers.Box`, `CastHelpers.cs:556-560`; `Unbox_Nullable`, `620`; `RuntimeHelpers.Box`, `RuntimeHandles.cs:1263-1267`; `BoxCache`, `RuntimeType.BoxCache.cs:94-98`), cloning (`Object.MemberwiseClone`, `Object.CoreCLR.cs:40-42`, used by `Array.Clone`), array and element copies (`Array.Copy`, `Array.cs:405-498`; `Array.InternalSetValue`, `Array.CoreCLR.cs:244-255`; `Array.Resize` and `Span.CopyTo` via `Buffer.Memmove<T>`, `Buffer.cs:132-150`), reflection field and invoke paths (typed stores and `SetObjectReference`), delegate construction (`SetTarget`/`SetHelperObject` via `SetObjectReference`, `object.h:1724-1728`). Every one picks `BulkMoveWithWriteBarrier` (hooked) when the type has GC pointers and a byte copy only when it has none. Cloning cannot even produce an outside destination from a scope source: the clone has the source's type and size, so it leaves the arena only when the source already did (inference from the B5 allocation rules).

**Part A count:** 8 unhooked store sites or site groups. **1 (A1) can write a scope reference into heap memory outside the arena**, and only through an unsafe API. A3 and A8 could in principle, but A3 has no writable destination and A8 is not built on Linux.

## 3. Part B: raw copies in managed library code

### Searches

Scope: `src/libraries/**` and `src/coreclr/System.Private.CoreLib/**`, `*.cs`, excluding `tests`, `ref` and `gen` directories (source generators run at build time; the code they emit is user code). Comment lines skipped. One record per match.

- API calls: `(Unsafe\.As|Unsafe\.CopyBlockUnaligned|Unsafe\.CopyBlock|Unsafe\.InitBlockUnaligned|Unsafe\.InitBlock|Buffer\.MemoryCopy|NativeMemory\.Copy|Unsafe\.WriteUnaligned|Unsafe\.Write|MemoryMarshal\.Cast|MemoryMarshal\.AsBytes|MemoryMarshal\.CreateSpan|MemoryMarshal\.CreateReadOnlySpan)\b(<type args>)?`, the API definitions themselves excluded. 1,804 sites.
- Pointer stores through `T*`: `\(\s*(T[A-Z]?\w*)\s*\*\s*\)|\b(T[A-Z]?\w*)\s*\*\s+\w+\s*[=;,)]` where the name is a generic parameter of the file. 358 sites. `CS8500` (pointer to a managed type) is suppressed repo-wide (`Directory.Build.props:281`), so the compiler does not keep `T` unmanaged; the two files that also suppress it locally (`IntrinsicInvokeHelper.cs`, 29 regions, reads of `object*` argument slots; `Debugger.FunctionEvaluation.cs:956-958`, a typed `object*` store) were read by hand.
- Byte moves inside CoreLib: `\b(Buffer\.|SpanHelpers\.)?(Memmove|_Memmove|BulkMoveWithWriteBarrier)\b *(<...>)?\(` in both CoreLib trees, 80 sites (including the definitions), read by hand.

### Classes

1. **Cannot carry a reference**: both type arguments unmanaged; or guarded by `RuntimeHelpers.IsReferenceOrContainsReferences`, `IsBitwiseEquatable`, a `typeof(T) ==` test, an `unmanaged` or numeric constraint, or an API that throws for reference-containing types (`MemoryMarshal.Cast`, `AsBytes`, the `Span(void*, int)` constructor, `Vector*<T>`); or bytes only.
2. **Can carry a reference, through a barriered path**: a reference-to-reference reinterpretation (`Unsafe.As<T>(object)`, `Unsafe.As<byte, object>` and the like, whose stores are typed reference stores and get the JIT barrier); `Unsafe.Write*`/`Unsafe.Copy` with a `T` that may be a reference (`stobj` gets the checked barrier, as `store-unsafe-write-*` shows); a span created over `T` that may hold references (its element stores are barriered).
3. **Can carry a reference with no barrier.**

| API | Class 1 | Class 2 | Class 3 |
|---|---|---|---|
| `Unsafe.As` | 938 | 206 | 0 |
| `Unsafe.WriteUnaligned` / `Write` | 107 | 227 | 0 |
| `MemoryMarshal.Cast` | 148 | 0 | 0 |
| `MemoryMarshal.AsBytes` | 73 | 0 | 0 |
| `MemoryMarshal.CreateSpan` / `CreateReadOnlySpan` | 26 | 68 | 0 |
| `Unsafe.CopyBlock*`, `Unsafe.InitBlock*`, `Buffer.MemoryCopy`, `NativeMemory.Copy` | 11 | 0 | 0 |
| **API calls, total (1,804)** | **1,303** | **501** | **0** |
| `T*` pointer sites (358) | 355 | 3 | 0 |
| CoreLib `Memmove`/`BulkMoveWithWriteBarrier` (80) | 80 | — | 0 |

How the API counts were made: a script classified 1,688 sites (unmanaged type arguments, ref-to-ref casts, or a guard within 80 lines above the site). A guard found only as `sizeof(T) ==`, a bare `unmanaged`, or more than 40 lines away (248 sites) was rechecked against a 200-line window for one of the strong guards; the 51 left were read by hand (8 `Interlocked` sites guarded by `IsPrimitive || IsEnum`, `Interlocked.cs:249-252`; 28 `TensorPrimitives` and `Vector64` sites over numeric `T`; 6 `msquic_generated.cs` `CreateSpan(ref this, 1)` over native structs; 9 `StubHelpers.cs` marshaller sites, typed, put in class 2). The 116 sites the script could not decide were read by hand: 61 class 1 (enum underlying types, primitive-only reads, `Vector<T>`, offsets) and 55 class 2 (typed reference reinterpretations, `Interlocked`/`Volatile` for `T : class`, runtime-async result and continuation slots, `FieldAccessor`). Class 2 for `Unsafe.WriteUnaligned` includes every call whose `T` is inferred: the script did not prove those unmanaged, and most are primitives or vectors (inference). Being in class 2 cannot hide a break: `stobj` of a reference type always gets a barrier.

How the `T*` sites were classified: 153 have an `unmanaged` or numeric constraint on the parameter in the file. The other 205, by file: 6 false matches (`TimeSpan.TicksPer*` arithmetic, `XsdDuration.cs:103-104`); 3 native pointer types (`TailCallArgBuffer*`, `TypeDesc*`, `RuntimeHelpers.CoreCLR.cs:563,1285,1382`); 2 `Span`/`ReadOnlySpan(void*, int)` constructors, which throw for reference types; 39 `Vector*<T>` load and store members, `ISimdVector`, `SimdVectorExtensions`, which reject non-primitive `T`; 134 `TensorPrimitives` and `TensorSpan`/`TensorShape` sites over numeric `T` (the constraint is on the operator interface: inference); 15 `Any*SearchValues` reads over value types; `GCHandleExtensions.cs:38`, which returns a pointer and stores nothing; 5 `Unsafe.cs` bodies (`578,629,697,710,723`). Class 2: the three of those that store or return a ref through `T*` (`Unsafe.cs:629,710,723`), typed `stobj`, barriered.

**Class 3 sites: none.** No call site in the libraries or in either CoreLib copies a reference with a raw copy. Every CoreLib byte move that can see GC pointers is guarded: `ContainsGCPointers ? BulkMoveWithWriteBarrier : Memmove` (`Array.cs:405-498,589-595`, `Array.CoreCLR.cs:244-255`, `Object.CoreCLR.cs:40-42`, `CastHelpers.cs:556-560,650-652`, `RuntimeHandles.cs:1263-1267`, `RuntimeType.BoxCache.cs:94-98`), `IsReferenceOrContainsReferences` (`Buffer.cs:132-150`, `SpanHelpers.T.cs:23`), or element types that are primitive by the time it runs (`RuntimeHelpers.CoreCLR.cs:58-65`, `Array.CoreCLR.cs:278`, `StubHelpers.cs`). The only way to make a class 3 copy is for user code to call one of the raw APIs on a reference, which is A1.

## 4. Part C: rule 2

### Searches

- `Unsafe\.AsPointer\(\s*ref` in the libraries and both CoreLib trees (same exclusions as part B): 99 sites; those not taking the address of a buffer, span, array or string element (filter `AsPointer\(ref (MemoryMarshal\.GetReference|MemoryMarshal\.GetArrayDataReference|Unsafe\.Add|[a-z]\w*\[|_?\w*[Bb]uffer|bytes|chars|span|destination|source|src|dst|data)\b` inverted): 43, read by hand.
- Thread hand-off calls that take a pointer: `\b(ThreadPool\.\w*Queue\w*|new Thread|UnsafeStart|QueueUserWorkItem|RegisterWaitForSingleObject|UnsafeQueueNativeOverlapped)\b[^;]*(&\w|AsPointer|\(nint\)|\(IntPtr\))`: 1.
- Callbacks that turn a context pointer back into a managed ref: `Unsafe\.AsRef<[^>]+>\(\s*\(?\s*(void\*|\(void\*\)|ctx|context|state|userData|pContext|arg|param)`: 12.
- `ObjectHandleOnStack` in `src/coreclr/vm` stored anywhere but a QCall parameter: `ObjectHandleOnStack\s+m_|m_ppObject` outside `qcall.h`: 0 stores (2 asserts in `runtimehandles.cpp`).

### Sites

| # | Site | What leaves the stack | Who reads it | Another thread? | Test |
|---|---|---|---|---|---|
| C1 | `ThreadBlockingInfo.Scope` (`ThreadBlockingInfo.cs:59,117`), used by `Lock` and `Condition` waits | The address of a stack slot holding the lock object, published in the `[ThreadStatic]` `t_first` chain | Debuggers, by func-eval on the blocked thread (comments at `ThreadBlockingInfo.cs:16-26`); `LockOwnerManagedThreadId` reads it in-process | No in-process reader on another thread: `t_first` is private and thread-static. A debugger func-eval runs on the owner thread. Also the lock object is the object being waited on, normally allocated outside the scope | none (not reachable) |
| C2 | QCall out-slots (`QCallHandles.cs:18-126`, 175 `ObjectHandleOnStack.Create` sites) | The address of a local | Native code of the QCall, on the calling thread; `Set` asserts the current stack (`qcall.h:226`) | No. `ThreadNative_Start` (`comsynchronizable.cpp:203-263`), the one QCall that starts a thread, hands the new thread its `Thread*`, not a slot | none |
| C3 | `WindowsThreadPool.cs:251` (`UnsafeQueueUserWorkItem(..., (nint)overlapped, ...)`) | A `NativeOverlapped*`: native memory, not a stack slot | the pool thread | Yes, but no managed reference is on a stack | Windows only |
| C4 | `IntrinsicInvokeHelper.cs` (`*(object?*)(void*)args[i]`), reflection invoke | Addresses of the caller's argument slots | The invoked method, on the same thread | No | covered by `store-reflection-invoke-byref` |
| C5 | JS interop (`JSMarshalerArgument.*.cs`, `Unsafe.AsPointer` of roots and pinnable refs) | Addresses of locals and pinned data | The JS host | Browser (wasm) only, single-threaded by default | not built here |
| C6 | Runtime readers of other threads' stacks: GC stack walks, debugger (DAC, func-eval), profiler, EventPipe sample profiler | — | runtime code | Yes, but none keeps a reference it read: the GC reports and updates in place, EventPipe records instruction pointers only | out of scope |

**Part C result: no library or runtime site passes the address of a local that holds a reference to another managed thread.** Rule 2 is broken only by user code that does it with unsafe code (`xthread-stack-read`).

## 5. New attacks

`src/tests/GC/Arena/redteam/AttacksAudit.cs` adds 10 attacks to the red-team program (`--list` shows them with prefix `audit-`). Tiers as in `safety-case.md`: 1 is safe code, 2 is unsafe code that is correct under today's GC, `x` is unsafe code that is already incorrect under today's GC (recorded for the destination table only).

Counters are from the full Release run, for the attack's own scope (32 reset, 42 escaped, 43 store escape). Rates are 10 runs of `--only <id>` per build; every BROKEN run exited 1 and every HELD run exited 100.

| Id | Tier | Uses only safe code | Destination outside the arena | Result | Counters | Rate Release | Rate Checked | What it shows |
|---|---|---|---|---|---|---|---|---|
| `audit-cpblk-finalizable` | 2 | no (`Unsafe.CopyBlockUnaligned`) | a finalizable object allocated **inside** the scope (diverted to gen0) | **BROKEN**, read back `Filler` | 32=1 42=0 | 10/10 | 10/10 | Allocating the destination inside the scope does not help: B5 diverts it out of the arena, and the raw copy records nothing |
| `audit-memorycopy-pinned` | 2 | no (`fixed`, `Buffer.MemoryCopy`) | a gen0 object allocated before the scope, pinned | **BROKEN**, read back `Filler` | 32=1 42=0 | 10/10 | 10/10 | `Buffer.MemoryCopy` (and so `NativeMemory.Copy`, same byte move) is the same hole as `cpblk` |
| `audit-cpblk-other-thread-dest` | 2 | no (`Unsafe.CopyBlockUnaligned`) | a gen0 object another thread allocated | **BROKEN**, read back `Filler` | 32=1 42=0 | 10/10 | 10/10 | Whose allocation context holds the destination makes no difference |
| `audit-cpblk-loh` | x | no | an LOH array allocated before the scope | **BROKEN**, read back `Filler` | 32=1 42=0 | 10/10 | 10/10 | Recorded for completeness: this copy already misses a card under today's GC |
| `audit-safe-array-copy-loh` | 1 | yes | LOH struct array allocated before the scope, filled by `Array.Copy` | held | 42=1 43=1 | 10/10 held | 10/10 held | `BulkMoveWithWriteBarrier` records the escape |
| `audit-safe-array-resize-loh` | 1 | yes | the LOH array `Array.Resize` makes inside the scope | held | 42=1 43=1 | 10/10 held | 10/10 held | `Buffer.Memmove<object>` takes the barriered path |
| `audit-safe-box-large` | 1 | yes | the LOH box of an 88 KB struct holding a scope reference | held | 42=1 43=1 | 10/10 held | 10/10 held | Boxing a large struct records the escape |
| `audit-safe-poh-array` | 1 | yes | a pinned-heap array allocated inside the scope (`GC.AllocateArray(pinned: true)`) | held | 42=1 43=1 | 10/10 held | 10/10 held | JIT barrier on the element store |
| `audit-safe-finalizable-holder` | 1 | yes | a finalizable object allocated inside the scope | held | 42=1 43=1 | 10/10 held | 10/10 held | JIT barrier on the field store |
| `audit-safe-other-threads-scope` | 1 | yes | an object in another thread's open scope | held | 42=1 43=1 | 10/10 held | 10/10 held | A store into another scope's region is an escape (another region) |

Repro for each broken case (from the worktree root; prints `BROKEN <id>` and exits 1):

```bash
MAIN=/home/scot/.t3/worktrees/dotnet-runtime/arena-spike-5a9538b0e66c0b56; CRR=artifacts/arena/Core_Root_cRelease
$MAIN/.dotnet/dotnet $(ls $MAIN/.dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1) -nologo -nostdlib -noconfig -o+ -unsafe $(for f in $CRR/System.Private.CoreLib.dll $CRR/System.Runtime.dll $CRR/System.*.dll; do echo -r:$f; done | sort -u) -out:artifacts/arena/out/RedTeam.dll src/tests/GC/Arena/redteam/*.cs
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 $CRR/corerun artifacts/arena/out/RedTeam.dll --only audit-cpblk-finalizable
# likewise --only audit-memorycopy-pinned, --only audit-cpblk-other-thread-dest, --only audit-cpblk-loh
```

The four breaks are one finding, not four: **safe reset fails for any raw copy of a reference into heap memory outside the arena, whatever the destination.** Under today's GC only the gen0 destinations are correct programs (`store-cpblk-gen0`, `audit-cpblk-finalizable`, `audit-memorycopy-pinned`, `audit-cpblk-other-thread-dest`). The code that makes such a copy has to be user code: part B found none in the libraries.

## 6. Not covered

- The interpreter (`interpexec.cpp`), ReadyToRun CoreLib, GC stress and JIT stress.
- Windows-only code: COM interop (A8), `WindowsThreadPool`, varargs.
- Libraries code emitted by source generators (`gen/` directories): it lands in user assemblies.
- `src/libraries` native shims (`src/native`) were not searched; they hold no managed references except through `GCHandle`s (inference).
- Debugger, profiler and EventPipe callbacks into managed code.
- The class 2 counts for inferred `T` in `Unsafe.WriteUnaligned` rely on the JIT barrier for `stobj`, shown by `store-unsafe-write-*`, not re-proved per site.
