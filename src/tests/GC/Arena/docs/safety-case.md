# Arena scopes: safety case for safe reset, and red-team record

What safe reset (`GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1 GCArenaSafeReset=1`, **U X S**) rests on, claim by claim, derived from the code at `a7bf817a552` (runtime code identical to `80d3d5383c1`), and every attack made on each claim. Status: **Reported** (a red-team worker's own runs, not yet re-run by the integrator).

Runtimes: the verified `Core_Root_cRelease` and `Core_Root_cChecked` builds of `80d3d5383c1` (`strings -a libcoreclr.so | grep @Commit` gives `80d3d5383c124b5561c31c395b6f310bd5f10978`). Linux x64, workstation non-concurrent GC.

## 1. Result

**Two attacks break safe reset. Both are Tier 2. No Tier 1 attack succeeded in 68 attempts.**

| Id | Tier | What it does | Claim broken | Rate |
|---|---|---|---|---|
| `xthread-stack-read` | 2 | Thread B reads a scope reference from thread A's stack slot through a pointer (`Unsafe.AsPointer` / `Unsafe.AsRef`) and keeps it in its own local. A clears the slot and exits. The scope resets: B's frame is not part of A's close check, and no store was hooked. After churn, B's reference points to a `Filler`. | B6 | 10/10 Release, 10/10 Checked |
| `store-cpblk-gen0` | 2 | `Unsafe.CopyBlockUnaligned` copies a scope reference into a field of a gen0 object allocated outside the scope. No write barrier runs, so no escape is recorded. The scope resets and the field then points to a `Filler`. | B1 | 10/10 Release, 10/10 Checked |

What makes each one "correct under today's GC":

- **`xthread-stack-read`**: A's slot is a reported root while B reads it, and B's copy is a reported root of B's own frame afterwards. A GC between the two would update both. The raw pointer targets a stack slot, which never moves.
- **`store-cpblk-gen0`**: this one is weaker. The destination is gen0 when the copy runs, so today's GC needs no card for it (demoted ranges get their cards at relocation). It still copies a GC reference with a raw block copy, which no documented API contract supports. **Treat it as a boundary case, not as a bug in the barrier.**

Repro (from the worktree root; the program prints `BROKEN <id> ...` and exits 1):

```bash
MAIN=/home/scot/.t3/worktrees/dotnet-runtime/arena-spike-5a9538b0e66c0b56; CRR=artifacts/arena/Core_Root_cRelease
$MAIN/.dotnet/dotnet $(ls $MAIN/.dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1) -nologo -nostdlib -noconfig -o+ -unsafe $(for f in $CRR/System.Private.CoreLib.dll $CRR/System.Runtime.dll $CRR/System.*.dll; do echo -r:$f; done | sort -u) -out:artifacts/arena/out/RedTeam.dll src/tests/GC/Arena/redteam/*.cs
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 $CRR/corerun artifacts/arena/out/RedTeam.dll --only xthread-stack-read
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 $CRR/corerun artifacts/arena/out/RedTeam.dll --only store-cpblk-gen0
```

What the detectors say about the two:

- **Oracle `GCArenaVerifyClose=1`**: it aborts on both. On `xthread-stack-read` it prints "stack slot ... refers to ... in an arena scope with no recorded escape that is being reset"; on `store-cpblk-gen0` it prints "heap: ... slot ... refers to ...". The oracle scans every thread's stack and the whole heap, so neither break is invisible to it.
- **`HeapVerify=1` on Checked**: it does not detect `store-cpblk-gen0`, because the stale reference lands on a valid `Filler`. It also does not turn safe reset off: the debug barrier that `IsArenaEscapeBarrierInstalled` guards against is not selected at that level.

## 2. The program

`src/tests/GC/Arena/redteam/RedTeam.cs` plus `Attacks*.cs` form one program with one attack per sub-test (`--only <name>`, `--list`). How each attack works:

1. It opens a scope and leaves a reference to a `Victim` (known fields, a 48-byte array, a self-reference) somewhere, then closes the scope.
2. It reads counters 32 (reset), 42 to 45 (escape, by path), 47 (close-check fold), 50 (root fold), 51 (back-off skip) and 58 (site-cache hit), counting only the attack's own scopes.
3. It runs 8 churn scopes. They reuse the thread's cached region and fill it with `Filler` objects of the same shape and different contents.
4. It re-reads the victim.

Verdicts:

- **BROKEN**: the scope reset and the contents changed.
- **HELD**: the scope folded and the object is intact.
- **RESETOK**: the scope reset and the object is still intact, because no reference survived.

Corruption is judged by content, never by the oracle. Exit 100 means nothing broke.

Tier 1 is no `unsafe`, `Unsafe`, `Marshal`, or reflection beyond binding the API. Tier 2 is anything else that is still correct under today's GC.

Last full runs (68 attacks): Release, 66 held or reset-intact and 2 broken; Checked, the same verdict for every attack. The per-attack counters below are from the Release run.

## 3. Claims

The reset decision is `arena_exit` (`gc/allocation.cpp:6380-6389`): reset only if `arena_safe_reset_covered_p && !arena_escaped_p(arena) && checked_reset_p`. The first two make up the barrier half (B claims). The last is the close check (C claims). The rest are the GC-side and API conditions they assume (R, G, M).

| # | Claim | Enforced at | Attacks | Result | Residual risk |
|---|---|---|---|---|---|
| B0 | No scope ever resets unless every JIT store path records escapes | `vm/writebarriermanager.cpp:1236-1258` (`IsArenaEscapeBarrierInstalled`), `gc/allocation.cpp:5941-5951`, `6388`, `6481` | none needed: a startup check. `HeapVerify=1` keeps the arena barrier (the Checked run still resets) | Holds by construction | Only the JIT helper flavour is checked at startup; the C++ paths (B2 to B4) are covered by review, not by a runtime assertion. |
| B1 | Every managed store of a scope reference into a heap slot in another basic region marks the region escaped. JIT code either calls the arena barrier or elides it only for null, frozen-object constants or provably non-heap targets | `vm/amd64/jithelpers_fastwritebarriers.S:383-535` (escape path `483-498`), installed at `vm/writebarriermanager.cpp:437,474`; JIT elision rules `jit/gcinfo.cpp:227-262`, `jit/assertionprop.cpp:5453-5590` | `store-field`, `-ref-return`, `-typedref`, `-ref-field`, `-struct-copy-small`, `-span-fill`, `-array-fill`, `-covariant-array`, `-interlocked-exchange`, `-interlocked-cmpxchg-generic`, `-volatile-write`, `-closure-event`, `-unbox-in-place` (T2), `-unsafe-write-ptr` (T2), `-unsafe-write-unaligned` (T2), `-cpblk-gen0` (T2) | All held (43), except `store-covariant-array` (44, the in-scope `ArrayTypeMismatchException`) and **`store-cpblk-gen0`: BROKEN** | A raw block copy (`cpblk`, `Unsafe.CopyBlock*`, `Buffer.MemoryCopy` over pinned memory) of a reference bypasses every barrier. Today's GC tolerates it only for a gen0 destination; safe reset does not. |
| B2 | Every C++ runtime store and bulk copy of a reference records the escape | `vm/gchelpers.cpp:1442-1470` (`ErectWriteBarrier`); `vm/object.cpp:328-342` (`SetObjectReferenceUnchecked`); `vm/comutilnative.cpp:2041-2067` (Interlocked object helpers); `vm/gchelpers.inl:38-69` (`ArenaNoteStore`), `142-153` (bulk copies) via `vm/arraynative.inl:283-325`; spot-read `vm/threadstatics.cpp:398,521-530`, `vm/methodtable.cpp:3477-3499`, `vm/loaderallocator.cpp:970-1000,1022-1037`, `vm/object.cpp:1519-1537` | `store-struct-copy-large`, `-span-copyto-structs`, `-array-copy-structs`, `-copy-reverse`, `-sort-constrainedcopy`, `-list-addrange`, `-reflection-setvalue` (T2), `-reflection-invoke-byref` (T2) | All held (43) | Coverage is by convention: a future native store written as a raw `*(Object**) =` would be silent. A grep of `src/coreclr/vm` for raw `Object**` stores found only the interpreter (`interpexec.cpp:1321`, not used on x64 by default). |
| B3 | Every handle store records the escape, whatever the handle type, including dependent-handle secondaries | `gc/handletable.inl:39-61` (`HndNoteArenaEscape` in `HndWriteBarrierWorker`, before the age early return); secondaries `gc/objecthandle.cpp:816-823` and `gc/gchandletable.cpp:106` | `dep-secondary-setter`, `dep-secondary-ctor`, `cwt-outside-key`, `cwt-addorupdate`, `gchandle-control`, `weak-target-set` | All held (44) | `HndSetHandleExtraInfo` (`gc/handletable.cpp:419-432`) stores without the hook. It is safe today only because every dependent-handle caller goes through `SetDependentHandleSecondary`. |
| B4 | Objects the runtime creates inside a scope and remembers are remembered through a hooked store, or live outside the arena | Static boxes on the frozen heap or POH (`vm/methodtable.cpp:3497-3532`); thread-static entries via `SetObjectReference` (`vm/threadstatics.cpp:521-530`); stack trace via `SetObjectReference` (`vm/object.cpp:1536`); last-thrown object and reflection caches via handles | `rt-cctor-statics`, `rt-threadstatic-first-use`, `rt-preallocated-exception`, `rt-string-intern`, `rt-reflection-cache`, `rt-enum-cache`, `rt-generic-instantiation`, `rt-asynclocal`, `rt-threadlocal-first-use`, `rt-monitor-wait`, `rt-culture` | `rt-cctor-statics` **reset with statics intact** (storage is outside the arena); the others held (43 or 44) | Only first uses that were tried are covered. Any exception thrown in a scope folds it (last-thrown handle or stack trace store), which hides the close check from exception paths. |
| B5 | Finalizable and large objects never live in the arena | `gc/interface.cpp:1501` (UOH), `1519-1540` (`arena_begin_divert` for `GC_ALLOC_FINALIZE`), `gc/allocation.cpp:7173-7212` | `gc-loh-holder` (an LOH array in the scope holding a scope object) | Held (43: an LOH slot is another region) | None found. |
| B6 | Another thread can get a reference to a scope object only through a hooked store | Comment only: `vm/arenaclosecheck.cpp:11-13`, `gc/allocation.cpp:6384-6386`. **Nothing enforces it.** | `rt-thread-started-in-scope`, `rt-task-in-scope`, `misuse-wrong-thread-exit`, `xthread-stack-read` (T2) | The first three held (43); **`xthread-stack-read`: BROKEN** | Holds for safe code: C# cannot reach another thread's stack. Any unsafe code that reads another thread's stack (pointer to a local, `Unsafe.AsRef`) breaks it, and the close check never looks at other threads. |
| B7 | Escape bytes are per basic region and sticky while the scope is open: set CLEAN when a region joins a scope, NONE when it leaves | `gc/allocation.cpp:6125-6128`, `6152-6155`, `6942-6946` (CLEAN); `7128-7136`, `6702-6705` (NONE); checked over the whole region list `5967-5982` | Implicit in every B attack; `gc-multi-region` (the scope spans several regions) | Held | A store between two regions of the same scope counts as an escape, which can only fold. |
| C1 | Roots outside the frames are reported: GCFrames, exceptions in flight, the tail-call argument buffer, the thread-statics array; a non-empty `ExternalMemoryHandle` list folds | `vm/gcenv.ee.cpp:359-391`; `vm/arenaclosecheck.cpp:821-829`. These mirror `GcScanRoots` (`vm/gcenv.ee.cpp:202-221,297-320`) | `stack-exit-in-filter`, `-exit-in-finally-unwinding`, `-filter-assigns-parent`, `-catch-assigns-parent`, `-finally-assigns-caller`, `rt-threadstatic-first-use` | All held. The first two fold by handle (44); the three "assigns" variants open the scope inside the funclet and fold by the check (47) | A scope opened outside the funclet cannot test the in-flight path: the in-scope exception folds it first. Explicit `tail.` calls (arg buffer) were not tried. |
| C2 | No GC reference sits only in a register at the exit. The scan starts at the exit `InlinedCallFrame`'s call-site SP, and that frame saved every callee-saved register | `vm/arenaclosecheck.cpp:953-955,835-839`; `jit/codegencommon.cpp:4943-4948`; `jit/lsrabuild.cpp:1135-1139`; walk continues while a caller register is in the scope, `vm/arenaclosecheck.cpp:425-434` | `stack-regs-across-exit-opt` (6 live references), `stack-regs-across-exit-minopts` | Held (47). `GCArenaCheckLog=1` shows the callee-saved values in `_ExitArenaScope`'s save slots, reported by the caller's frame | See shortcut 1 below. |
| C3 | A word in a managed frame the walk visited, not reported by that frame's GC info at this point, is dead (the exit is a GC safe point) | `vm/arenaclosecheck.cpp:395-418`, `893-896` | `stack-interior-across-exit`, `-ref-struct-in-caller`, `-exit-in-catch`, `-generic-shared`, `-osr-loop`, `-stackalloc-large` (T2), `gc-gen0-in-scope`, `gc-gen1-in-scope`, `gc-multi-region`, `misuse-unbalanced-nested`, `misuse-nogc-region-in-scope` | All held (47) | Sound for any program that is sound under today's GC, with one exception: a raw (non-GC) pointer to an object that today stays put for another reason, which the check would treat as dead. Only pinned and frozen objects qualify today. Pinned ones are reported (pinned slot or hooked handle). |
| C4 | Hits above the outermost managed frame of a walk that reached the end of the stack are dead | `vm/arenaclosecheck.cpp:897-917` | Not attacked (no native-thread or reverse-P/Invoke attack) | — | See shortcut 2 below. |
| C5 | Per-site cache: a hit on a word the site's entry knows is never reported is dead without a walk | `vm/arenaclosecheck.cpp:288-379`, `853-868` | `stack-site-cache-dead-then-live` (dead-word scopes, then a live one at the same site); the cache hit on every churn close (counter 58) | Held: the dead scopes reset, the live one folded (47) | See shortcut 3 below. |
| C6 | No GC and no reference change between the check and the close | `vm/arenaclosecheck.cpp:45-51`, `vm/comutilnative.cpp:1229-1240` (all in one `GCX_COOP`); `gc/allocation.cpp:6410-6421` (lock-free reset) and `6423-6456` (locked; a GC there folds or leaves the scope in place) | `gc-other-thread-during-exits` (a thread runs `GC.Collect(0)` in a loop while 2,000 scopes alternate holding and dropping a reference) | Every live scope folded by the check (47); 930 of 1,000 dead scopes reset on Release and 1,000 on Checked (the others folded by back-off or stale hits); every object intact | Races were not checked under GC stress, only with a GC loop. |
| C7 | The safe failure modes only fold: too many hits, too many ranges, no active `InlinedCallFrame`, back-off skip | `vm/arenaclosecheck.cpp:848-851`, `945-950`, `967-970` | `gc-multi-region`, `misuse-unbalanced-nested` (in an earlier run its 8 churn closes, at the depth of an earlier fold, were skipped by back-off: 51) | Held | The back-off key is `m_pCallerReturnAddress ^ depth`, and the return address is always inside `_ExitArenaScope`, so the key is in effect stack depth alone. Unrelated exits at the same depth share back-off: extra folds, not a safety issue. |
| R1 | The ranges the exit reports cover every object the scope allocated in arena regions | `gc/allocation.cpp:6478-6517` (each region `[mem, allocated]`, the context's region `[mem, alloc_ptr]`, inclusive end), `vm/arenaclosecheck.cpp:224-239`; objects outside the arena (diverted, UOH) are never reset | `gc-multi-region` (interior pointer into the first region, reference into the last); `stack-interior-across-exit` | Held | None found. The earlier attempt's judgement stands. |
| R2 | Thread-static table: elements are heap stores, and the array itself is a root | Elements: `vm/threadstatics.cpp:398,521-530` (`SetObjectReference`). Array: native `t_ThreadStatics.pNonCollectibleTlsArrayData` (`574`), reported by `ScanThreadStaticRoots` (`215`) in step 1 | `rt-threadstatic-first-use` (the type's storage allocated in the scope) | Held (43: the entry stored into the outside array) | Growing the array inside a scope folds by root (50); not exercised separately. The earlier attempt's judgement stands. |
| G1 | A GC while a scope is open folds escaped scopes before marking; it folds every scope at gen2; at gen0/gen1 it leaves the rest in place, encoded gen2, and walks their objects as roots | `gc/allocation.cpp:7223-7283`, `7299-7359` | `gc-gen0-in-scope`, `gc-gen1-in-scope` (a gen0 object reachable only from a scope object survives and is updated), `gc-gen2-in-scope` | Held | None found. |
| G2 | A scope over its cap spills: its objects fold and the rest comes from gen0 | `gc/allocation.cpp:7050-7073` | Not run with a small `GCArenaMaxSize`; `gc-multi-region` covers a large scope with no cap | — | Untested here. |
| M1 | Misuse can only fold or do nothing: a nested enter is inert, an exit with nothing open is a no-op, a thread that dies with a scope open folds it | `gc/allocation.cpp:6088-6096`, `6366-6372`, `6712-6754` | `misuse-wrong-thread-exit`, `misuse-unbalanced-nested`, `misuse-left-open-by-exception`, `misuse-nogc-region-in-scope` | Held (43, 47, 44, 47) | A thread dying with a scope open was not run. |

## 4. The three close-check shortcuts

**1. The scan starts at the exit call's frame (the `InlinedCallFrame` call-site SP).** Verdict: **proven by the cited code, for JIT- and crossgen-compiled code.**

- The frame that holds the `InlinedCallFrame` is always `GC._ExitArenaScope`, a `LibraryImport` QCall (`System.Private.CoreLib/src/System/GC.CoreCLR.cs:115-116`) reached through a delegate. `GCArenaCheckLog=4` confirms it: `method=_ExitArenaScope`, 18 words, no frame register.
- A method that needs a P/Invoke frame marks every callee-saved register modified (`jit/codegencommon.cpp:4943-4948`; RBP is the frame pointer by the `noway_assert`), so its prolog stores the caller's six values in the scanned frame.
- LSRA kills GC references in callee-saved registers across the unmanaged call (`jit/lsrabuild.cpp:1135-1139`, `killGCRefs`).
- The GC itself starts from the same SP (`vm/gcenv.ee.cpp:146-152`).
- Not covered: the interpreter, and a build that does not inline the P/Invoke. An IL stub then holds the frame; it is dynamic, so the cache skips it, and the same JIT rule applies to it.

**2. Words above the outermost managed frame are ignored when the walk reaches the end of the stack.** Verdict: **plausible but not proven.**

- The callback never aborts while hits remain (`vm/arenaclosecheck.cpp:395-436`), so the walk reported every frame and Frame of the thread, exactly as a GC would, and found none of these words.
- Native code above the outermost managed frame can keep an object alive and up to date only through a GCFrame (scanned in step 1), a handle (B3), or a pinned slot of a managed frame (walked). So for today's GC such a word is neither a root nor updated.
- What is not proven: that no native caller holds a raw pointer into an object that is immobile for another reason. Nothing in the runtime enforces that. A reverse P/Invoke from a native thread (`pthread_create` with an `UnmanagedCallersOnly` callback that opens the scope) is the untried test.

**3. The per-call-site cache.** Verdict: **proven by the cited code, for the code shape that exists today.**

- The key is the return address inside `_ExitArenaScope` (plus RBP minus SP for a frame with a frame register; this one has none), so the bitmap only ever covers that one 18-word frame, whoever the caller is.
- The bitmap leaves out every slot the GC info reports at that address, enumerated whatever its value (`vm/arenaclosecheck.cpp:343-344`), and all six caller save slots (`329-341`). Funclets, dynamic and collectible code take the walk instead (`304-314`).
- Code at a cached address never changes: tiering and rejit publish new code at new addresses, and only non-collectible, non-dynamic methods are cached.
- So a cache hit is the walk's own outcome. The "same site, different callers" attack does not apply because callers are never in the key; `stack-site-cache-dead-then-live` confirms it.
- Residual: if framework code ever calls `ArenaScope.Dispose`, which can inline `_ExitArenaScope`, the cache will cover real frames that hold GC references. It then rests on "GC info at a return address is fixed and complete", the GC's own invariant.

## 5. Every attack and what stopped it

Release run. Counter deltas count only the attack's own scopes (churn resets excluded). 43, 44 and 45 name the escape path; 47 is a close-check fold.

| Attack | Tier | Claim | Result | Stopped by |
|---|---|---|---|---|
| dep-secondary-setter | 1 | B3 | held | 44 handle (secondary via `HndWriteBarrier`) |
| dep-secondary-ctor | 1 | B3 | held | 44 |
| cwt-outside-key | 1 | B3 | held | 44 |
| cwt-addorupdate | 1 | B3 | held | 44 |
| gchandle-control | 1 | B3 | held | 44 |
| weak-target-set | 1 | B3 | held | 44 |
| store-field, -ref-return, -typedref, -ref-field, -struct-copy-small | 1 | B1 | held | 43 JIT barrier |
| store-struct-copy-large, -span-copyto-structs, -array-copy-structs, -copy-reverse, -sort-constrainedcopy, -list-addrange | 1 | B2 | held | 43 bulk copy |
| store-span-fill, -array-fill, -interlocked-exchange, -interlocked-cmpxchg-generic, -volatile-write, -closure-event | 1 | B1 | held | 43 |
| store-covariant-array | 1 | B1 | held | 44 (in-scope exception, last-thrown handle) |
| store-unbox-in-place, -unsafe-write-ptr, -unsafe-write-unaligned | 2 | B1 | held | 43 |
| store-reflection-setvalue, -reflection-invoke-byref | 2 | B2 | held | 43 |
| **store-cpblk-gen0** | 2 | B1 | **BROKEN** | nothing: reset (32), read back `Filler` |
| rt-cctor-statics | 1 | B4 | reset, intact | statics storage is outside the arena |
| rt-threadstatic-first-use, -preallocated-exception, -string-intern, -asynclocal, -threadlocal-first-use, -culture | 1 | B4 | held | 43 |
| rt-reflection-cache, -enum-cache, -generic-instantiation, -monitor-wait | 1 | B4 | held | 44 |
| rt-thread-started-in-scope, rt-task-in-scope | 1 | B6 | held | 43 |
| stack-regs-across-exit-opt, -minopts | 1 | C2 | held | 47 (caller frame reports the save slots) |
| stack-interior-across-exit, -ref-struct-in-caller, -generic-shared, -osr-loop | 1 | C3 | held | 47 |
| stack-stackalloc-large | 2 | C3 | held | 47 |
| stack-exit-in-filter, -exit-in-finally-unwinding, -exit-in-catch | 1 | C1/C3 | held | 44 (in-scope exception) |
| stack-filter-assigns-parent, -catch-assigns-parent, -finally-assigns-caller | 1 | C1 | held | 47 |
| stack-site-cache-dead-then-live | 1 | C5 | held | 4 dead scopes reset; live scope 47 |
| **xthread-stack-read** | 2 | B6 | **BROKEN** | nothing: reset (32), reader's copy reads back `Filler` |
| gc-gen0-in-scope, gc-gen1-in-scope | 1 | G1 | held | 47; outside gen0 object kept and updated |
| gc-gen2-in-scope | 1 | G1 | held | gen2 GC folded the scope (spill) |
| gc-multi-region | 1 | R1/G2 | held | 47 |
| gc-loh-holder | 1 | B5 | held | 43 |
| gc-other-thread-during-exits | 1 | C6 | held | live scopes 47; 930 (Release) / 1,000 (Checked) dead scopes reset; all intact |
| misuse-wrong-thread-exit | 1 | M1 | held | 43 (the exiting thread's closure) |
| misuse-unbalanced-nested | 1 | M1 | held | 47 |
| misuse-left-open-by-exception | 1 | M1 | held | 44 |
| misuse-nogc-region-in-scope | 1 | M1 | held | 47 |

## 6. Not done

- Shortcut 2 was not attacked: no native thread or reverse P/Invoke callback opening a scope.
- Explicit `tail.` calls (the portable tail-call argument buffer); C# cannot emit them.
- Collectible `AssemblyLoadContext` statics and thread statics; a `DynamicMethod` holding the exit.
- GC stress, JIT stress, ReadyToRun CoreLib, the interpreter.
- A scope over a small `GCArenaMaxSize` cap; a thread dying with a scope open.
- Debugger, profiler, EventPipe, ComWrappers.
