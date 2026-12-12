# Arena scopes: scope-bounded allocation that the GC can reset

**Status:** experimental prototype, off by default, Linux x64 and workstation non-concurrent GC only. This document describes what was built, what was measured, and what is not proven. It is written to support a design discussion, not to claim the work is finished.

**How this was produced:** the prototype, its tests and this document were written with heavy use of AI coding agents, directed and reviewed by a human. Every number in the "verified" tables was reproduced by a second, independent run from a clean build of the stated commit. The safety argument has not yet been reviewed by a GC expert, and that review is the main thing this document asks for.

The full test and measurement record, with commands, is in `src/tests/GC/Arena/docs/TESTING.md`.

## What is proposed: a minimum viable version

The prototype contains more than should be proposed first. The proposal is the smallest version that is useful on a default server configuration, safe, and free when off. Everything else already built or studied is listed under "Beyond the minimum" and is offered as evidence and as later work, not as part of the first change. The list below is our best guess at the minimum; **which items belong in it is the first question for the runtime team.**

| # | The minimum consists of | State in the prototype |
|---|---|---|
| 1 | A synchronous, thread-bound scope. At close: reset if nothing refers into it, fold into gen0 otherwise | Built and verified |
| 2 | The safety mechanism: escape tracking in the write barrier, handle table and sync block table, and the check of the closing thread's roots | Built and verified; needs expert review |
| 3 | One opt-in setting, off by default, and no unchecked mode | **Not done.** The prototype has three stacked settings and two unchecked modes that exist only as measurement baselines |
| 4 | No cost when off, shown by micro-benchmarks and by comparing the generated code with the base | **Not met yet.** Plain reference stores are unchanged and whole-application comparisons show no difference, but a first round of instruction counts shows a few extra instructions on handle creation, reference copies, atomic exchanges and allocation with scopes off (see "Cost when off"). Being measured and removed |
| 5 | Works with the GC modes people run: server GC, and background GC left enabled (scopes may simply do nothing while a background GC is in progress) | **Partly.** Server GC with background GC off is built and verified on the candidate (`e4e9cd2a3a8`) except for the failing stage of its verification (see "Server GC (candidate `e4e9cd2a3a8`, verified)"). With the oracle on, under server GC with a heap hard limit, a large-object allocation can fail with `OutOfMemoryException` (reproducibly only with the oracle; without it, seen twice and not reproduced); until the fix lands do not run the oracle (`GCArenaVerifyClose`) under server GC with a heap hard limit in a program that allocates large objects. Folds are also not charged to the GC's budget, so scopes should not be used there where scopes fold often until the fix in progress (`t3/arena-fold-pacing`) lands. The first fix for these problems is incomplete: under server GC with automatic scopes on Checked, `GC/Regressions/v2.0-rtm/494226` does not finish with it, and it is being corrected (see "Problems of the candidate"). Coexistence with background GC is designed, small, and not built |
| 6 | A gen0 GC still happens when a program allocates only in resetting scopes (reset budget) | Built and verified |
| 7 | Builds on every platform the runtime supports, and does nothing where it is not implemented | **Not done.** Implemented for Linux x64 only, and it probably does not compile on Windows |
| 8 | A public API marked experimental (`[Experimental]`), so it can ship without a compatibility promise | **Not done.** The entry points are internal |
| 9 | Tests in the repository's conventions, and one diagnostic that re-derives reachability at close (the oracle) | Built; the tests are ordinary `GC` tree tests |
| 10 | Evidence: real-request measurements, the safety case with the attacks made on it, the repository's suites, and the repository's 48-hour GC stress run | The fuzzer campaign is done; the 48-hour run is not |
| 11 | A scope that follows an operation across `await` and thread hops (`AsyncAllocationScope`): the arena travels with the `ExecutionContext`, every thread running the operation allocates in it, and its memory is released at the next GC if nothing in it was marked | **Built on a branch, not published:** verified correct under workstation GC; with a larger collection budget 15 and 30 percent faster than off on a 146 KB request (17,684 against 13,613 requests/s at 256 in flight) and, with the original pacing, 10 percent slower on a 7.7 KB request, verified; server GC not yet usable. One arena per logical operation is carried by an `AsyncLocal` across `await` and thread hops; at close it is retired and the next GC's marking decides. Internal API `System.Runtime.ArenaFlowScope.Begin()`/`Dispose()`, switch `GCArenaFlow`; see the async scope section in `TESTING.md` |

**Beyond the minimum** (built or studied, and deliberately not part of the first proposal):

- a size hint at scope entry;
- the per-call-site back-off for scopes that keep folding (built, on a branch);
- library changes that keep the gain, starting with Regex creating its runner inside the scope (built and verified);
- poison mode, the auto-scope stress mode and escape tracing (built; used to produce the evidence);
- resetting or folding scopes while a background GC is in progress, beyond simply standing aside;
- routing by allocation site with dynamic PGO;
- architectures other than x64, Windows and macOS as supported platforms, NativeAOT (where enabling would be a publish-time choice).

## Problem space

A request-shaped workload allocates data that lives for the length of one unit of work and then dies. A generational collector handles this well only when the unit of work is short compared with the time between gen0 collections. When many units are in flight at once, each gen0 collection finds all of them alive, copies or promotes their data, and stops every thread to do it.

Measured on a real ASP.NET Core app (Kestrel, 8 server threads, 256 requests in flight, stock runtime):

| Request shape | GC | Time paused in GC | Notes |
|---|---|--:|---|
| 5–6 KB allocated, synchronous | Workstation | 17% | 1,848 gen0 GCs in 20 s |
| 5–6 KB allocated, synchronous | Server | 5.5% | |
| 145 KB allocated, synchronous | Workstation | 42% | |
| 145 KB allocated, synchronous | Server | 23% | 1,106 gen0 and 852 gen1 GCs in 20 s |
| 146 KB held across a 5 ms `await` | Workstation | 44% | |
| 146 KB held across a 5 ms `await` | Server | 53% | about three quarters of allocated bytes are promoted and dead by the next gen1 GC |

The usual remedy is a larger gen0 budget. On the 145 KB synchronous shape a 256 MB gen0 cuts the pause share to 4.6%, at 431 MB peak memory against 237 MB for server GC. On the awaiting shape it does not help (42% paused).

## Design goals

1. Data allocated inside a scope is reclaimed when the scope closes, without a collection, when nothing outside the scope refers to it.
2. **A scope never changes what a correct program computes.** If anything still refers to a scope's objects when it closes, the objects stay alive as ordinary gen0 objects. A scope is a performance hint, in the same way `GC.TryStartNoGCRegion` is, and not a manual-lifetime construct.
3. No cost when the feature is off.
4. No new object model: scope objects are ordinary objects of ordinary types, allocated by ordinary `new`, usable by any existing library code.

Not in the prototype as measured here: scopes that span an `await` (now part of the proposal, being built); background GC; platforms other than Linux x64. Each is discussed under "Limits and open questions".

## Why existing mechanisms do not cover this

- **A larger gen0 budget** trades memory for pauses, about 2x the memory for half the gain in the measurements below, and does not help data held across an `await`.
- **Server GC** shortens each pause by collecting in parallel but does not remove the work: 23% of wall time is still paused on the 145 KB shape.
- **`GC.TryStartNoGCRegion`** is process-wide, sized in advance, and ends at the first collection. It cannot be used per request under concurrency.
- **Object stack allocation by the JIT** applies when the JIT can prove an object does not outlive one method. A scope covers a whole call tree, including library code and objects of unknown size.
- **Pooling and `ArrayPool`** require each library to be written for it, move lifetime bugs into user code, and only cover the types that were pooled.
- **Native memory arenas** cannot hold managed objects with references, so they do not help existing code that allocates ordinary objects.

## Why this needs to be in the GC

An earlier proposal for an in-GC feature was declined with the guidance that work which can live outside the GC should (dotnet/coreclr#15135). Three parts of this design cannot live outside it:

1. **Where `new` allocates.** Routing a thread's allocation context to a private region is a GC decision.
2. **What an ephemeral GC does with an open scope.** The GC leaves open scopes in place, walks them for outgoing references, and neither marks nor compacts them. This is where the pause reduction comes from.
3. **Knowing that nothing refers into a scope.** That needs the write barrier, the handle table and the stack walker.

Policy is kept out of the GC where possible: the GC does not decide where scopes go. The caller opens and closes them.

## Design outline

### Scopes

The prototype exposes internal entry points on `System.GC` (`_EnterArenaScope`, `_EnterArenaScopeSized(nuint)`, `_ExitArenaScope`) and an internal `System.Runtime.ArenaScope` disposable. A scope is opened and closed on one thread and may not span an `await`.

### Allocation

While a scope is open, the thread's allocation context points into regions taken from the heap's free region list. Allocation uses the JIT's normal bump-pointer fast path. Large objects and finalizable objects are allocated outside the scope as today. A scope that passes a size cap spills: its regions join gen0 and it continues there.

### Collections while a scope is open

Arena regions are encoded in the region table so that an ephemeral GC treats them as not condemned. The GC walks the objects of open scopes as roots, as it would walk an older generation through cards, and leaves the regions in place. A gen2 GC folds every open scope into gen0 first and then proceeds as today.

### Closing: reset or fold

At close the runtime either

- **resets** the scope: the region is emptied and kept for the thread's next scope, with no collection and nothing charged to the gen0 budget; or
- **folds** it: the region is threaded onto gen0 as it stands and its bytes are charged to the gen0 budget. This is always safe, because it is what would have happened without the scope.

### Safe reset: deciding that nothing refers into the scope

A scope is reset only when both of the following find nothing.

1. **Escape tracking.** A byte per region records whether a reference to one of its objects was ever stored outside that region. It is set by the JIT write barrier (a variant of the region barrier that tests the stored value's region before the usual early exit), by the runtime's barriered copy helpers and interlocked operations, by the handle table on any handle store, and by the sync block table. An escaped scope folds at close, or at the start of the next GC.
2. **The close check.** The closing thread's own roots are checked: thread statics, exceptions in flight, explicit GC frames, and its stack. The stack is first scanned conservatively for words that point into the scope; where there are any, the frames are walked precisely with the GC's own stack-crawl callback, and the scope is reset only if no reported slot refers into it. A per-call-site cache remembers which words of the exit call's own frame are never reported by that frame's GC info.

The argument in one sentence: at close, the objects of a scope are unreachable if no heap object, handle or sync block refers to them (escape tracking), and no root of the closing thread refers to them (close check), and no other thread can hold a reference that it did not read from the heap or a handle (so escape tracking saw it first).

### What this guarantees, and what it does not

- **For code that does not use `unsafe`, `Unsafe` or raw memory copies:** an escape costs the gain for that scope, never correctness. No attack written in safe code has broken this (see "Safety evidence").
- **For unsafe code, two rules must hold while a scope is open**, or a reset can leave a dangling reference:
  1. A reference to a scope object must reach heap memory through a write barrier. A raw block copy (`Unsafe.CopyBlock`, `Buffer.MemoryCopy`, `NativeMemory.Copy`) of a reference into an object outside the scope is not seen. Today's GC tolerates such a copy only when the destination is in gen0; under scopes it is wrong for every destination.
  2. A thread must not read a reference out of another thread's stack through a pointer.

  An audit of the runtime and libraries found no code that breaks either rule (1,804 raw-copy call sites classified; none carries a reference without a barrier). Third-party code has not been surveyed. Both breaks are demonstrated by tests in `src/tests/GC/Arena/redteam/` and both are caught by the diagnostic oracle. `ArenaStores` (commit `19b88f8979c` on `t3/arena-store-cases`, not in this branch) shows `Unsafe.CopyBlock`, `Buffer.MemoryCopy` and `NativeMemory.Copy` over an array of references ending in `AccessViolationException` after the scope resets (exit 134, Release and Checked), while writing a reference's bits through a pinned pointer folds and reads correctly; this is the reproducible demonstration of the rule.

### Diagnostics built with the prototype

- **Oracle** (`DOTNET_GCArenaVerifyClose`): at each close, suspends the runtime and looks for any reference into the scope the way a GC would. It can abort, count, or print what holds the reference.
- **Poison and quarantine mode** (`DOTNET_GCArenaPoisonReset`): reset memory is made inaccessible and not reused for thousands of closes; any later use faults and is reported with the address and the resetting thread.
- **Auto-scope stress mode** (`DOTNET_GCArenaAutoScope`): every managed thread runs inside scopes that close at allocation points the program does not choose, so existing test suites exercise the feature unchanged.
- **Escape tracing** (`DOTNET_GCArenaEscapeTrace`): prints the code address and types of escaping stores.

## Measurements

Machine: AMD Ryzen 5 2600X (6 cores, 12 threads), Linux under WSL2, one machine for server and load generator. The sessions ran inside a control group with a memory limit of 20,905,664,512 bytes (19,937 MB) on a machine with 24 GB, so the runtime sets a heap hard limit of 15,679,248,384 bytes (75 percent) in every run unless a run says otherwise. The limit was read on 9 December 2026; runs before that date are assumed, not shown, to have had the same one. "12 threads" means 12 threads on 6 physical cores. Medians of 3 runs. All "verified" rows were reproduced by an independent run.

### Real ASP.NET Core requests, 256 in flight (verified)

Arena scopes run on workstation non-concurrent GC with safe reset. The scoped endpoints do the same work as the unscoped ones, serialise the response into a pooled byte buffer inside the scope, close the scope, and then write asynchronously.

| Request shape | Configuration | Requests/s | p99 | Time paused | Peak memory |
|---|---|--:|--:|--:|--:|
| 145 KB, synchronous | Workstation GC | 16,148 | 41.1 ms | 42.2% | 220 MB |
| | Server GC | 23,569 | 29.1 ms | 23.2% | 237 MB |
| | Workstation GC, 256 MB gen0 | 31,650 | 17.3 ms | 4.6% | 431 MB |
| | **Arena scopes** | **38,231** | **14.5 ms** | **2.6%** | **192 MB** |
| 147 KB, JSON serialisation | Workstation GC | 7,373 | 77.5 ms | 27.3% | 256 MB |
| | Server GC | 9,560 | 64.2 ms | 11.7% | 279 MB |
| | Workstation GC, 256 MB gen0 | 10,538 | 54.2 ms | 2.0% | 469 MB |
| | **Arena scopes** | **10,465** | **55.4 ms** | **2.1%** | **234 MB** |
| 5–6 KB, JSON | Workstation GC | 72,239 | 7.26 ms | 16.8% | 185 MB |
| | Server GC | 72,515 | 7.40 ms | 5.5% | 178 MB |
| | **Arena scopes** | **74,278** | **6.83 ms** | **3.9%** | **187 MB** |

Every scope reset in every scoped cell. The close check costs 0.9–1.5 µs per request. Against server GC the gain on the 145 KB synchronous shape was +35% at 64 in flight and +62% at 256.

A sweep of request size (one run set, not independently repeated) puts the gain against server GC at +4–6% for 10 KB per request, +19–25% for 35 KB and +28–43% for 68 KB.

### Synthetic and library workloads, 12 threads (verified unless marked)

| Workload | No scopes | Arena scopes, safe reset | Scopes reset |
|---|--:|--:|--:|
| Allocation loop, 100 KB per iteration | 59,281 /s | 660,903 /s | 100% |
| Framework mix without Regex (LINQ, formatting, reflection, JSON, exceptions) | 33,977 /s | 55,415 /s | 99% |
| Framework mix with Regex, stock Regex | 16,576 /s | 16,986 /s | 0% |
| Framework mix with Regex, Regex creating its runner inside the scope | 14,654 /s | 23,481 /s | 98.9% |

### Server GC (candidate `e4e9cd2a3a8`, verified)

Candidate commit `e4e9cd2a3a8`, three repeats, medians, background GC off.

Real ASP.NET Core requests, heavy synchronous (about 145 KB allocated), server GC, requests per second:

| In flight | Stock | Candidate, scopes off | Candidate, scopes on |
|---|--:|--:|--:|
| 64 | 25,930 | 25,553 | 36,290 |
| 256 | 25,489 | 25,478 | 39,678 |

At 256 in flight, stock against scopes on: p99 latency 23.4 ms against 12.9 ms; time paused in GC 20.3% against 2.4%; gen1 collections in 20 s 925 against 0; peak memory 237 MB against 171 MB.

Heavy JSON request, requests per second:

| In flight | Stock | Candidate, scopes off | Candidate, scopes on |
|---|--:|--:|--:|
| 64 | 8,961 | 9,397 | 10,532 |
| 256 | 9,336 | 9,310 | 10,659 |

Scopes were reset in all but at most 5 of the 200,000 to 800,000 opened per run; the close check cost 845 to 1,463 ns per close.

Synthetic workloads, 12 threads, iterations per second:

| Workload | Workstation, no scopes | Workstation, scopes | Server, no scopes | Server, scopes |
|---|--:|--:|--:|--:|
| Allocation loop | 59,274 | 580,339 | 76,322 | 591,635 |
| JSON | 20,469 | 45,763 | 34,391 | 41,425 |
| Framework mix | 18,159 | 42,254 | 29,097 | 41,288 |

Time paused in GC with scopes: 0.25% to 4.3%, against 21% to 50% without. Peak memory with scopes is at or below the same GC mode without them.

### What safety costs

Against the same design with no checking at all (which is not memory safe and crashes on ordinary framework code), on the allocation loop at 12 threads: escape tracking in the barrier costs about 10%, and both checks together cost 15–16% as measured before the per-call-site cache, which has since roughly halved the close check's cost. On the JSON, text and compute bodies the total was 1–4% (one run set, not independently repeated).

### Cost when off

With no switch set, the stock write barrier is installed, so ordinary reference stores run the same code as on the base runtime. **Other paths are not yet free.** Several runtime helpers test a global before taking the stock path even when scopes are off: handle creation (`gc/handletable.inl`) and bulk reference copies (`vm/gchelpers.inl`) by reading the code, and more by measurement.

Interim, reported, not verified, from 15 rounds of micro-benchmarks counting instructions. With every scope setting off, against the base: plain reference stores are unchanged; `GC.GetTotalAllocatedBytes` +121%; `Interlocked` exchange +7% and compare-and-swap +17% on references (about 15 instructions per call); small bulk reference copies +7% to +14%; creating a `WeakReference` +6% and a dependent handle +7%; `Regex` +2% to +4%. Micro-benchmarks of a collection show +42% (gen0), +54% (gen1) and +8% (gen2) instructions per collection; **the integrator's whole-workload runs show no difference in pause time or collection count with scopes off, and the discrepancy is not explained yet.** With scopes switched on but none open, reference stores through the barrier were 40% to 70% slower in micro-benchmarks and bulk copies up to 450% slower. Changes that remove these (among them installing the escape-tracking barrier only while a scope is open) are built and being measured. Item 4 of the minimum stays "Not met yet".

What whole-program runs show: the repository's `GC` and `JIT` test trees (4,019 tests, priority 0, Checked runtime) give identical results on the base runtime, on the prototype with switches off, and on the prototype with the escape-tracking barrier installed and no scope opened. On the ASP.NET matrix the prototype with switches off is within run-to-run spread of the stock runtime. `libcoreclr.so` (Release, x64) grows by 63,408 bytes, 1.3%, including the diagnostics.

## Safety evidence

No testing proves the absence of a memory-safety bug. This section lists what was tried.

**Known breaks and open questions in the published branch** (each is also in `src/tests/GC/Arena/README.md`):

- *Conservative stack scanning.* With `DOTNET_gcConservative=1` safe reset is unsound: the stock GC then keeps an object alive and in place for a native stack word or an unreported register, and the close check ignores those. Six native-code attacks reproduce it. For the precise GC the same review proved the shortcut in question case by case (`src/tests/GC/Arena/docs/safety-case-3.md`, on `t3/arena-shortcut2`). Fixed on the candidate (`e4e9cd2a3a8`) by making scopes inert there, verified there; still present in this branch.
- *A large object in a scope region* when a size hint above about 85 KB is passed (found by the fuzzer). Fixed on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch; a Checked-build assert at exactly the threshold boundary is open (see the candidate's known problems).
- *Unsound with the interpreter enabled.* With `DOTNET_Interpreter` a reference held in an interpreted method's local is not on the thread's stack where the close check looks, so the scope is reset while the reference is live. Fixed on the candidate (`e4e9cd2a3a8`) by folding when an interpreter frame is on the closing thread's stack, verified there on a Checked build; still present in this branch. A follow-up check found that stores made by interpreted code that has already returned do record the escape (reported: seven kinds of store, handles, sync blocks and thread statics, each folds with correct contents).
- *A test result that looked like a wrongly reset scope, now explained*: one multi-threaded close-check test sometimes counted a few more resets than clean closes. The test's own count was 8 too low (one uncounted clean scope per thread). Checked close by close, no scope holding a live reference was reset in about 148,000 such closes; the integrator reproduced the failure with the original test (11 of 12 runs with logging, 3 of 12 without) and 28 of 28 passes with the corrected one.

**Problems of the candidate, not in this branch.** The first needs the oracle diagnostic to be on to make a correct program fail; none has produced wrong contents.

- *With the oracle on, under server GC with a heap hard limit, a large-object allocation can fail with `OutOfMemoryException`.* The cause is reported by the fix in progress (`t3/arena-fold-pacing`, from a diagnostic build): under server GC with a heap hard limit, the stock allocator gives up on a large-object allocation after two 'retry' results and returns null (`allocate_more_space`, large-object branch, `UOH_ALLOCATION_RETRY_MAX_COUNT` = 2), which surfaces as `OutOfMemoryException`. 'Retry' is returned whenever a GC is marked as started. The oracle (`GCArenaVerifyClose`) suspends the runtime at every scope close and marks itself as a GC while it does (about 100 times a second with 24 threads), so a large allocation that meets three of those in a row fails with almost nothing allocated (at the failure: 40 MB committed, 261 regions in use of a 74,764 MB reserved range, no commit failure). Neither the large-size-hint fix nor fold charging is involved. Independent re-run on the unmodified candidate build (`e4e9cd2a3a8`, Release, server GC, 12 heaps, the review's `loh-hints` case, 10 runs of about 4 s each per configuration), verified:

  | Configuration | Runs failing with `OutOfMemoryException` |
  |---|---|
  | Memory-limited control group (heap hard limit set by the runtime), oracle on | 2 of 10 |
  | Memory-limited control group, oracle off | 0 of 10 |
  | No memory limit, oracle on | 0 of 10 |
  | No memory limit from the system, `DOTNET_GCHeapHardLimit=0x3a68e5800` set explicitly, oracle on | 2 of 10 |

  Reported by the fix in progress, not re-run: 8 of 18 failing with the oracle and the limit on its diagnostic build; 0 of 40 without the oracle; 0 of 10 with the oracle and no limit. The one failure in 4 runs without the oracle by the server GC review has not been reproduced. So the failure is reproducible only with the oracle and a heap hard limit (which the runtime sets by itself in a memory-limited container or control group); without the oracle it has been seen twice and not reproduced (see "A rare out-of-memory without the oracle stays open" under "Limits and open questions"). Until the fix lands, do not run the oracle (`GCArenaVerifyClose`) under server GC with a heap hard limit in a program that allocates large objects. The fix is in progress on `t3/arena-fold-pacing`.
- *Folds are not charged to the GC's budget.* A fold puts a whole 4 MB region on gen0's list but charges the GC's budget only for the bytes used, so folds do not start the collection that would free those regions. The review measured 18,463 folds with 12 heaps (no collection in that time), 55,959 with 2 heaps and 93,360 under workstation GC before scopes stopped getting regions; after that every scope runs as ordinary gen0 allocation until a collection happens. No failure of a program has been tied to this. Scopes under server GC should not be used where scopes fold often until the fix in progress (`t3/arena-fold-pacing`) lands.
- *A slow warm-up makes a call site fold.* While the method that opens a scope still runs unoptimised (tier 0) code, its locals are reported live for the whole method, so every close folds (correctly), and after three folds in a row the close check backs that site off. The site recovers within about half a second of the optimised code arriving. A method called fewer than 30 times is never optimised, so its scopes never reset. A load-free reproduction exists (delaying tier-up); the proposed change is not to count folds from unoptimised code towards the back-off. Not started.
- *A Checked-build assert at the large-object threshold boundary.* In Checked builds the assert the large-size-hint fix added, `(limit - pad) < loh_size_threshold` (`gc/allocation.cpp`, in `arena_try_allocate`), fires when an object of 84,993 to 84,999 bytes (aligned size exactly 85,000) is allocated inside a scope, in safe code, under both GC modes (reported by the server GC review: all 16 of its Checked runs of the two cases that allocate at that boundary). In Release builds no large object was placed in a scope region over 1,600 such boundary scopes, so it is either the assert that is one alignment unit too strict or an off-by-one in the cap; being settled on `t3/arena-fold-pacing`.

| Evidence | Result | Status |
|---|---|---|
| Functional suites (`ArenaRouting`, `ArenaReuse`, `ArenaEscape`, `ArenaCloseCheck`, `ArenaRegex`): each escape kind stored, read back after later scopes and GCs | Pass on Release and Checked, with `HeapVerify` | Verified |
| Oracle on six workload bodies, cold and warm, 1–12 threads, and on real ASP.NET requests | 0 misses | Verified |
| Red team 1: 68 attack programs against every claim the reset decision depends on; a later audit added 10 | 72 held. 6 broke, all variants of the two unsafe-code rules above | Verified |
| Red team 2 (a different model family, deriving its own claims first): 15 further attacks, 12 in safe code | None broke | Verified |
| Audit of unbarriered reference stores in the runtime and libraries | No break reachable from safe code; 0 of 1,804 library call sites carries a reference without a barrier | Reported; counts spot-checked |
| Repository `GC` and `JIT` trees with every thread inside automatic scopes, oracle on | JIT: 3,907 tests identical to base. GC: 119 of 119 (the 112 repository tests and the 7 arena tests) after fixing the three things the first run found (see "What the repository's suites found") | Verified: test tree rebuilt from scratch; `GC` tree 119 of 119 with no setting, with the barrier active, and under auto-scope with the oracle; `JIT` tree under auto-scope with the oracle identical, test by test, to a run of the base runtime; no detector report and no assert in any log |
| Poison mode: each of nine deliberate escapes under the unchecked design must fault | 9 of 9 fault with exactly one use-after-reset report, on Release and Checked; under safe reset the same 9 fold. The six known unsafe-code breaks also fault under it | Verified |
| Stress matrix on Checked: tiering off, PGO off, MinOpts, forced OSR, JitStress 1 and 2, JitStressRegs, ReadyToRun off and a precompiled CoreLib, HeapVerify, GCStress 0x3 and 0xC; three suites and six workloads, each plain, with the oracle and with poison mode | No miss, no use after reset, no assert. One accounting sub-test fails under GCStress with or without any arena switch | Full matrix reported; a sample (tiering off, MinOpts, JitStress 2, JitStressRegs, GCStress 0xC; plain and poison) verified, 30 of 30 cells clean |
| 33 misuse and interaction cases (unbalanced and wrong-thread exits, exceptions through a scope, finalizers, pinning, weak and dependent handles, `ConditionalWeakTable`, interning, size hints up to `nuint.MaxValue`) | Reachable objects always fold; passes plain, with the oracle, with poison mode and with HeapVerify | Verified |
| Generative fuzzer with a shadow model of reachability: random object graphs stored into 19 kinds of place outside the scope, contents checked after later scopes and GCs, same seed compared with scopes off | 2,500 seeds on Release (1 and 8 threads), 600 on other JIT modes, 400 on Checked with the oracle: no reachable object freed or reused; 54–62% of scopes reset. Under the unchecked design every kind is detected at the first seed. **It found one runtime bug** (below) | Campaign reported; verified on 400 fresh seeds (300 at 1 thread and 60 at 8 threads on Release, 40 on Checked with the oracle): no failure, 57–61% of scopes reset, final digests identical with scopes off; the bug reproduces 3 of 3 |

Three shortcuts in the close check carry the most risk, because each skips work on the strength of an argument:

1. *Starting the scan at the exit call's frame.* Two independent reviews traced this to the JIT sources: a method with an inlined P/Invoke frame saves all callee-saved registers and keeps no GC reference in one across the call.
2. *The per-call-site cache.* Traced to the code for today's shape: the cache holds only words that the frame's GC info never reports, for code that is never replaced in place.
3. *Ignoring conservative hits above the outermost managed frame when the precise walk reported nothing.* This follows from the same argument as the rest of the check (a word no GC would report cannot keep an object alive, and any other root would have been found), but it has not been attacked with native code holding a raw pointer. It should be treated as unproven.

## A bug the fuzzer found

With a size hint above the large-object threshold (about 85 KB), the scope's first block is handed to the thread's allocation context whole, and the JIT's array fast path, which relies on an allocation context never being large enough for a large object, bump-allocates a large array into the scope's region as a small-heap object. Checked builds assert; Release builds keep going with an object the GC does not expect in gen0. It is not a wrong reset, and the size hint is outside the proposed minimum, but it is a real bug in this branch and in the measurements' configuration (they used a 128 KB hint; none of the measured workloads allocates a large object inside a scope). The fix, to never expose a context that could hold a large object, is on the candidate (`e4e9cd2a3a8`), verified there; still present in this branch; a Checked-build assert at exactly the threshold boundary is open (see the candidate's known problems).

## What the repository's suites found

Running the repository's own `GC` tree with every thread inside automatic scopes found three things, all since fixed in this branch:

1. `GC.GetTotalAllocatedBytes(precise: true)` could go backwards: an accounting race at thread exit, and unused bytes of a parked allocation context counted as allocated.
2. `GC/API/GC/GetGCMemoryInfo` never finished, because resetting scopes never triggered a collection (see the reset budget under "Limits").
3. The `GC` test tree did not build with the arena tests present. They are now ordinary repository tests with their own project files.

## Limits and open questions

- **`await`.** A scope is bound to one thread. In the measurements 71–90% of awaiting requests finish on a different thread, and the awaiting shape is where promotion is worst (53% of wall time paused under server GC). A design study of a scope that follows the `ExecutionContext` (`src/tests/GC/Arena/docs/flow-arena-design.md`) found that completed async building blocks leave no reference behind, rejected one mechanism (re-checking recorded slots at close needs a stop-the-world pause to be sound) and proposed another: retire the arena at close and let the next GC's marking decide, releasing regions with nothing marked. It judged the cost too high at the time; the close check has since dropped below 1 µs and server GC support exists. The async scope is now item 11 of the minimum and is being built. Its open risks are cost, not yet measured (parked arenas are walked at every gen0 GC, and an earlier benchmark with 256 scopes held open across collections ran 9 times as many GCs), and the hook on every `ExecutionContext` install, which must cost nothing when the feature is off.
- **Server GC and background GC.** Not supported in this branch; with either, scopes do nothing. A design study (`src/tests/GC/Arena/docs/server-gc-design.md`) found no fundamental obstacle to server GC. Server GC with background GC off is built and verified on the candidate (`e4e9cd2a3a8`) except for the failing stage of its verification (see "Server GC (candidate `e4e9cd2a3a8`, verified)"); with the oracle on, under server GC with a heap hard limit, a large-object allocation can fail with `OutOfMemoryException`, and folds are not charged to the GC's budget (see "Problems of the candidate, not in this branch"). Background GC matters more than it may seem: enabling scopes currently turns it off, which is the wrong trade for an application with a large long-lived heap. Resetting a scope while a background GC is marking is the hard part.
- **What a fold costs now (reported, the fix's author; a property of the fix, not a defect).** A scope that folds is charged its committed pages, about 8.5 KB however little it used; one gen0 collection is started per about 520 small folds under workstation GC (480,000 folds, 918 to 926 collections) and per 330 to 500 under server GC. While the method that opens a scope runs unoptimised code every close folds, so the warm-up of a scope-opening method now causes collections it did not cause before: on Release 0 to about 43 gen0 collections before the first reset under workstation GC (180 to 197 ms) and 0 to about 10 under server GC (219 to 302 ms); on Checked the first reset comes about twice as late (581 to 1,129 ms under workstation GC with heap verification; 1,661 to 3,069 ms under server GC). Medians of 5 runs, unfixed against fixed.
- **A rare out-of-memory without the oracle stays open.** Seen twice and never reproduced: once in 4 runs by the server GC review on the unfixed candidate, once on an intermediate build of the fix (`R12 plain hc-loh-hints`); not seen in 57 later runs by the fix's author nor in any lane of the integrator's run. It is unexplained.
- **Pooled objects in libraries.** A long-lived pooled object that temporarily holds the caller's data makes the scope fold. Regex's cached runner did this on every call; creating the runner inside the scope fixed it. The same pattern exists in `ArrayPool<T>.Shared` users, `StringBuilderCache`, `Utf8JsonWriterCache` and others. Folding is safe; the open question is how much library change is acceptable to keep the gain.
- **Card-based scan of open scopes.** A collectible-type check found no defect: the walk of open scopes reports the loader of each object of a collectible type before the object's fields (`gc/allocation.cpp`, `arena_walk_objects`, the `COLLECTIBLE_CLASS` block), as the normal mark code does, and `ArenaCollectible` (commit `8074d8c7ed9` on `t3/arena-collectible`, on top of the candidate; not in this branch) verified that the type stays alive with the scope open and is unloaded at the end. The walk finds this reference by visiting every object; a card scan would not see it, because no store sets a card for it, so a card-based scan must keep handling it explicitly. The `ArenaStores` catalogue (commit `19b88f8979c` on `t3/arena-store-cases`, not in this branch) is the input for a card verifier that is not built: with today's full walk the young direction passes however the store was made, and each path must be shown to set its card before a card-driven scan is used. In the async scope work, a card scan missed the loader of a collectible type until the fix (`d24b4ef834e`), and every arena region carries a card because the operation's own context object and the scope object are allocated outside the arena.
- **A scope that keeps folding is pure overhead** (p99 about a third worse than no scopes on the Regex-heavy workload with the stock Regex). A per-call-site back-off that stops opening scopes at such sites, and probes now and then, has been built on a separate branch: with it that workload is within 2% of no scopes on throughput and level on p99 (one run set, not independently repeated). It needs the caller to identify the site.
- **A scope that resets does not advance the gen0 budget.** Without a remedy, a program that allocates only inside resetting scopes gets no gen0 collections, which delays anything driven by them (weak caches, pool trimming, finalization). The prototype now starts an ordinary gen0 GC after 1 GiB of reset allocation (`DOTNET_GCArenaResetGCBudget`). Measured cost at 12 threads: throughput within 3% on the allocation, JSON and framework workloads, with a higher p99.9 on the allocation loop (685 against 240 µs). The default comes from a small sweep and is not tuned.
- **Unsafe code** must follow the two rules above. Whether that contract is acceptable is a question for the runtime team.
- **Platforms.** Linux x64 only. A plan for other architectures (`src/tests/GC/Arena/docs/arch-support-plan.md`) recommends replacing the per-flavour barrier assembly with one small escape-check stub in front of the unchanged barrier. NativeAOT, 32-bit targets, the standalone GC, the interpreter and Mono are not covered. Diagnostics (DAC/cDAC, SOS, EventPipe, profiler heap walks) have not been looked at.
- **Switches.** The prototype has many `DOTNET_GCArena*` settings for experiments. A product would need one opt-in and the diagnostics.
- **The repository's 48-hour GC stress run** required for changes to `gc_heap` has not been done.

## Possible public API

Not proposed for approval yet; included so the discussion has something concrete.

```csharp
namespace System.Runtime;

public ref struct AllocationScope
{
    public static AllocationScope Begin();
    public static AllocationScope Begin(nuint sizeHint);
    public bool IsActive { get; }   // false when the runtime does not support scopes or declined this one
    public void Dispose();
}
```

```csharp
using (AllocationScope.Begin())
{
    Order order = BuildOrder(request);          // ordinary allocations
    bytesWritten = Serialize(order, buffer);    // result leaves as bytes
}                                               // reset if nothing refers to the scope's objects, fold otherwise
```

A `ref struct` cannot be held across an `await`, which matches the synchronous restriction. Enabling would be a runtime setting (`System.GC.ArenaScopes` / `DOTNET_GCArenaScopes`), off by default; with it off, `Begin` returns an inactive scope.

## Earlier proposals

- dotnet/runtime#5633 (custom allocator with explicit delete), #7175 (custom allocator to lower GC frequency), #57291 (`GC.MarkAsTemporary`/`CollectTemporary`): explicit or manual lifetime. This design frees nothing that is reachable.
- dotnet/runtime#135986 (`NativeArena`): native memory, which cannot hold managed objects.
- dotnet/coreclr#15135: declined as work that did not need to be in the GC; see "Why this needs to be in the GC".

## Future work

- Scopes that follow a request across `await`: implementation, safety case and measurements (item 11 of the minimum).
- Server GC, then background GC, in the stages of the design study.
- Routing by allocation site: allocation sites whose objects keep escaping could allocate outside the scope, learned by dynamic PGO.
- Other architectures through the escape-check stub.
