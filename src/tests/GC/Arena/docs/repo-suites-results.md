# Arena scopes: the repo's JIT and GC test suites

Status: **Reported** (a worker's own runs, see `TESTING.md` for what that means).
Raw output is in the worker's checkout under `artifacts/arena/repo-suites/` (git-ignored):
`runs/<config>/` holds each run's `run.log`, the merged runners' `testRun.xml` and output logs,
`results.tsv` (one line per test) and `summary.txt`.

## Setup

| | |
|---|---|
| Arena runtime | `arena-spike` at `ff39550e5fa` |
| Base runtime | `6d574553e55` (the commit `arena-spike` forks from), built in a separate worktree |
| Test trees | `src/tests/GC` and `src/tests/JIT`, priority 0, Release tests (`src/tests/build.sh x64 Release -tree:GC -tree:JIT -ninja`). Priority 1 was not run |
| Runtimes | Checked for every configuration; one Release pass of B |
| Core_Root | `Core_Root_0a`'s libraries plus the runtime's `libcoreclr`, `libclrjit`, `corerun`, `System.Private.CoreLib`, `libclrgc*`, `libclrinterpreter` (Checked), DAC/DBI |
| GC mode | `DOTNET_gcServer=0 DOTNET_gcConcurrent=0` for every test (forwarded by `src/tests/run.sh`) |
| Runner | `src/tests/run.sh x64 release --coreRootDir=… --tree=<GC\|JIT> --logsDir=…`, one chunk per tree, each chunk under its own `with-build-lock.sh` acquisition |

Configurations:

- **A**: base runtime, run twice (A1, A2) to find tests that are flaky or fail on this machine.
- **B**: arena runtime, no arena switch set.
- **C**: arena runtime with `GCArenaUnsafeNoBarrier=1 GCArenaReuseAtClose=1 GCArenaSafeReset=1`
  (U X S): the escape-recording write barrier and the handle and sync-block hooks are installed for
  all code, but no test opens a scope.

### Build-time exclusion (deviation)

At `ff39550e5fa` the GC test tree does not build: `ArenaReuse`, `ArenaRouting` and `ArenaBench`
(like `ArenaPlumbing` before them) have a `Main` inside the GC merged test group (error XUW1001), and
the `aspnet/` projects need their own NuGet restore (NETSDK1004). The existing build-time exclusion
(`exclude-arena.targets`, injected with `CustomAfterMicrosoftCommonTargets`) was widened from
`ArenaPlumbing` to every project under `src/tests/GC/Arena/`. These are the prototype's own programs,
run directly with `corerun` (part 2, step 7); no repo test is excluded. See finding F0.

## Part 1 results

Build and size (T1):

| Build | Exit | Seconds, including lock wait |
|---|--:|--:|
| Base runtime `6d574553e55`, `clr.runtime+clr.corelib` Checked | 0 | 626 |
| Base runtime `6d574553e55`, `clr.runtime+clr.corelib` Release (for F1) | 0 | 857 |
| Arena runtime `ff39550e5fa`, `clr.runtime+clr.corelib` Checked | 0 | 401 |
| Arena runtime `ff39550e5fa`, `clr+libs` Release | 0 | 1,548 |
| Test trees GC + JIT, priority 0, Release | 0 | 1,005 |
| Auto-scope runtime (final), `clr.runtime+clr.corelib` Checked / Release | 0 / 0 | 1,512 / 809 |

| Tree | Tests | Merged runners | One run, Checked (test time, without lock wait) |
|---|--:|--:|--:|
| GC | 112 | 4 | 306–327 s (Release B: 187 s) |
| JIT | 3,907 | 61 | 261–262 s (Release B: 207 s) |

The GC count matches the earlier smoke runs (112).

Per configuration (T2):

| Tree | Config | Runtime | Total | Pass | Fail | Skip |
|---|---|---|--:|--:|--:|--:|
| GC | A1 | base Checked | 112 | 112 | 0 | 0 |
| GC | A2 | base Checked | 112 | 112 | 0 | 0 |
| GC | B | arena Checked | 112 | 112 | 0 | 0 |
| GC | C | arena Checked, U X S | 112 | 112 | 0 | 0 |
| GC | B | arena Release | 112 | 112 | 0 | 0 |
| JIT | A1 | base Checked | 3,907 | 3,751 | 0 | 156 |
| JIT | A2 | base Checked | 3,907 | 3,751 | 0 | 156 |
| JIT | B | arena Checked | 3,907 | 3,751 | 0 | 156 |
| JIT | C | arena Checked, U X S | 3,907 | 3,751 | 0 | 156 |
| JIT | B | arena Release | 3,907 | 3,750 | **1** | 156 |

Tests that differ from A:

- Checked (A1, A2, B, C): **none**. They give the same result for every one of the 4,019 tests
  (identical `results.tsv` name and result columns); the 156 skips are the same tests in every run
  (tests marked for other platforms or modes). No test was flaky on this machine across A1 and A2.
- Release B: one, **F1** below.

### F1: `JIT/opt/AssertionPropagation/UnpromotedSpanLength` fails on the arena Release runtime

- Repro: `PATH=$PWD/.dotnet:$PATH DOTNET_gcServer=0 DOTNET_gcConcurrent=0 bash artifacts/tests/coreclr/linux.x64.Release/JIT/opt/AssertionPropagation/UnpromotedSpanLength/UnpromotedSpanLength.sh -coreroot=$PWD/artifacts/arena/Core_Root_B_Release`
  (run from the test's directory). Fails 3 of 3 on arena Release; passes 3 of 3 on arena Checked and base Checked.
- What it shows: a FileCheck disassembly test. With the Release runtime the JIT keeps the bounds
  check (`call ThrowArgumentOutOfRangeException`) in `GuardExposedSpan` that the test expects to be
  removed. **Also fails on the base**: built `6d574553e55` Release (`Core_Root_A_Release`), the same
  command fails 3 of 3 with the same FileCheck error. A Release-runtime property of the base, not of
  the arena change (the arena branch changes no JIT file). Open, not ours.
- Last lines of output:

```
         35:  cmp ebx, dword ptr [rbp-0x10]
         36:  jbe SHORT G_M000_IG06
         37:  call [UnpromotedSpanLength:ThrowArgumentOutOfRangeException()]
not:19'1                                 !~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~      error: no match expected
         38:
         39: G_M000_IG06:
         40:  mov eax, ebx
         ...
         47:  ; END METHOD UnpromotedSpanLength:GuardExposedSpan(System.ReadOnlySpan`1[byte],int):int
         49: ; Total bytes of code 68 for method UnpromotedSpanLength:GuardExposedSpan(System.ReadOnlySpan`1[byte],int):int (FullOpts)
EXECUTION OF FILECHECK - FAILED 1
```

### F0: the GC test tree does not build at `ff39550e5fa`

- Repro: `src/tests/build.sh x64 Release -tree:GC` with only the original `ArenaPlumbing` exclusion.
- What it shows: `src/tests/GC/Arena/{ArenaReuse,ArenaRouting,ArenaBench}.csproj` have a `Main` in the
  GC merged test group (`error XUW1001: Projects in merged tests group should not have entry points`),
  and `src/tests/GC/Arena/aspnet/*/*.csproj` are picked up by the tree build without a restore
  (`NETSDK1004`, then "assembly name identical to another project" once skipped). Not in A (the base
  has no `Arena` directory). Open: worked around at build time only (see above); a fix in the tree
  would move the programs out of the merged group or give them their own `Directory.Build.props`.
- **Update, integration branch (`t3/arena-integration`): fixed.** `src/tests/build.sh x64 Release
  -tree:GC` exits 0 with no exclusion file. `ArenaPlumbing`, `ArenaRouting`, `ArenaReuse`,
  `ArenaEscape`, `ArenaCloseCheck`, `ArenaMisuse` and `ArenaRegex` are repo tests: each project keeps
  its own `Main` (`ReferenceXUnitWrapperGenerator=false`), sets `RequiresProcessIsolation` and its
  arena switches as `CLRTestEnvironmentVariable` (the generated script exports them), priority 0
  (the default; each runs in seconds). `ArenaBench.csproj` is removed: the benchmark is compiled with
  `csc` and driven by `run-bench.sh` as before. The `aspnet/` projects, which need their own SDK
  restore, are left out by one line each in `src/tests/Common/dirs.proj` (`DisabledProjects`, as for
  `GCPerfTestFramework.csproj`) and `src/tests/GC/GC.csproj` (`MergedWrapperProjectReference Remove`);
  they still build with `dotnet build` from `aspnet/` as in its README. The red-team programs and
  `ArenaWork` have no project and are not picked up.

What part 1 shows: with no switch set, and with the arena write barrier and the escape hooks
active for all code (C), the prototype changes no outcome of the repo's GC and JIT priority-0 tests,
and trips no Checked assert in them. It says nothing about scopes, which no repo test opens; that is
part 2.

## Part 2: auto-scope stress mode

### The mode (`DOTNET_GCArenaAutoScope=N`)

Off by default; inert unless safe reset is in effect (U X S); x64 Linux only. With N > 0 every
managed thread that allocates runs inside arena scopes it never asked for:

- **Open**: `ArenaCloseCheck::AutoScopeOnAlloc` (`vm/arenaclosecheck.cpp`), called from
  `Alloc(size, flags)` (`vm/gchelpers.cpp`) for every allocation that reaches the allocation slow
  path (the JIT helpers' fallback `RhpGcAlloc` and every allocation the runtime makes itself), when
  the thread has no scope open: `IGCHeap::EnterArenaScopeAuto` (counter 60).
- **Close**: at the same call on the N-th slow-path allocation after the open (then reopen at
  once), before an explicit scope is entered (`GCInterface_EnterArenaScopeSized`; no auto scope opens
  while an explicit one is open, so explicit scopes behave as today), and at thread exit
  (`Thread::CooperativeCleanup`, before the thread statics are freed).
- **Decision**: as a normal close. `GetArenaScopeRanges` returns nothing for a scope with a recorded
  escape (the GC folds it: escape record first); otherwise the closing thread's roots are checked
  exactly: the roots outside the frames (`ArenaCloseCheckScanThreadRoots`: GCFrames, exceptions in
  flight, tail-call buffer, thread statics) and then a precise walk of every frame from the thread's
  top Frame with the GC's own `GcStackCrawlCallBack`, as `ScanStackRoots` does in a GC. No
  conservative pre-scan, no per-site cache, no back-off. Any reported slot into the scope folds it;
  otherwise `ExitArenaScopeChecked(..., GC_ARENA_CLOSE_AUTO)` resets it. Counters 61 to 63 count the
  auto closes that reset, folded, or had nothing to reset or fold.
- **Why the roots are complete there**: `Alloc` is a GC-safe point (GC_TRIGGERS; a GC can start in
  it, and GCStress forces one at the same line), so a GC there sees exactly what the walk sees. The
  managed caller's callee-saved registers are reported through the transition Frame the allocation
  helper pushed (`RhpGcAlloc`'s `DynamicHelperFrame` over the `TransitionBlock` that saved them); no
  GC reference is live in a caller-saved register across a helper call; native runtime frames
  protect their references with GCFrames. A slot no GC would report is dead (the argument of the
  explicit close check). At the explicit enter the top Frame is the QCall's `InlinedCallFrame`, which
  a GC walks the same way; at thread exit there are no managed frames left.
- `DOTNET_GCArenaAutoScopeLog=<path>` appends one line per process at exit with counters 60 to 63;
  `ArenaWork` reports them when `DOTNET_GCArenaAutoScope` is set.

N = 1 was used for every run below: an auto scope closes at the next slow-path allocation after
the one that opened it, so a scope holds about one allocation quantum (32 KB by default).

### Does the mode do anything? (T4)

Reset share = reset / (reset + folded) of the auto closes, `ArenaWork --mode plain --threads 1
--iterations 500 --warmup 50`, Checked, U X S + `GCArenaAutoScope=N`:

| Body | N | Oracle | Auto scopes opened | Reset | Folded (escape / root) | Empty | Reset share | Exit |
|---|--:|---|--:|--:|--:|--:|--:|--:|
| alloc | 1 | – | 1,561 | 2 | 1,556 (1,197 / 359) | 4 | 0.13% | 100 |
| json | 1 | – | 1,603 | 4 | 1,588 (1,498 / 90) | 12 | 0.25% | 100 |
| framework | 1 | – | 2,729 | 8 | 2,709 (2,165 / 544) | 13 | 0.29% | 100 |
| alloc | 1 | V1 | 1,562 | 0 | 1,557 (1,197 / 360) | 6 | 0.00% | 100 |
| json | 1 | V1 | 1,604 | 5 | 1,591 (1,501 / 90) | 9 | 0.31% | 100 |
| framework | 1 | V1 | 2,729 | 9 | 2,711 (2,171 / 540) | 10 | 0.33% | 100 |
| alloc / json / framework | 16 | – | 70 / 72 / 121 | 0 / 0 / 0 | 70 / 71 / 120 | 1 / 2 / 2 | 0% | 100 |
| alloc / json / framework | 256 | – | 3 / 3 / 5 | 0 | 3 / 3 / 5 | 1 | 0% | 100 |

N = 1 rows: final commit, `part2/t4/`. N = 16 and 256: the auto-scope commit before the F3 fix (which
changes only the precise allocated-bytes total), 1 thread, same options. The oracle rows found no
miss (counters 52 and 53 are 0, no `ARENA SAFE RESET MISS`).

Almost every auto scope folds on these bodies. Why, from the counters and a probe
(`AutoProbe`, loops of known shape, N = 1, 7,500 scopes each):

| Loop | Reset share | What folds them |
|---|--:|---|
| allocate and drop (nothing outlives the next allocation) | 100.0% | — |
| the same, last object kept in a local across the slow path | 0.0% | the closing thread's root |
| a `List<object>` of 64 per batch, dropped after the batch | 0.0% | escape record |
| a `List<object>` of 4,096 per batch | 0.1% | escape record |
| string concatenation | 74.0% | the closing thread's root (26%) |

An auto scope opens and closes at points the code did not choose, almost always in the middle of
building something. About 80% of the folds on the bodies are escape folds (counter 42): a structure
started before the open (a `List`, a builder, the iteration's result object, now in gen0 or in a
folded scope) is given a reference to an object of the new scope (its new backing array, the next
element), which the barrier records as an escape. The rest are root folds: at the close the code is
still using what it just allocated. Only scopes that open and close while the thread holds nothing
of the scope reset, which happens in garbage-heavy code (allocation loops, temporary strings). This
is inherent to closing at allocation points, not a defect of the check. What the suites therefore
test: the fold path at arbitrary points of arbitrary code (millions of times), the barrier and hooks
under scopes for all code, arena allocation routing for all threads, and safe reset itself in the
garbage-heavy tests, which the GC tree is full of (below).

How much reset the suites did (AUTO1, counters summed over the 405 runtime processes of one full GC +
JIT pass): 8,822,899 auto scopes opened, **952,734 reset**, 5,845,180 folded, 2,024,322 empty (reset
share 14% overall; median per process 4.9%).

### Part 2 results (T5)

Runs on the auto-scope runtime, Checked, U X S + `GCArenaAutoScope=1`; compared test by test with A.
AUTO1 is the auto-scope commit without the F3 fix; AUTO2 and AUTO_V1 include it. Under auto-scope the
GC/GC merged runner overruns the harness's 30-minute runner limit (F2), so in AUTO2 and AUTO_V1 it ran
in 4 stripes (`TEST_HARNESS_STRIPE_TO_EXECUTE`), and the tests the killed stripe never reached were
run directly from their own scripts.

| Tree | Run | Runtime | Total | Pass | Fail | Skip | Differs from A |
|---|---|---|--:|--:|--:|--:|---|
| GC | AUTO1 | auto-scope, without the F3 fix | 112 | 110 | 2 | 0 | F2, F3 |
| GC | AUTO2 | final | 112 | 111 | 1 | 0 | F2 |
| GC | AUTO_V1 | final, `GCArenaVerifyClose=1` | 112 | 110 | 2 | 0 | F2, F4 |
| JIT | AUTO1 | auto-scope, without the F3 fix | 3,907 | 3,751 | 0 | 156 | none |
| JIT | AUTO2 | final | 3,907 | 3,751 | 0 | 156 | none |
| JIT | AUTO_V1 | final, `GCArenaVerifyClose=1` | 3,907 | 3,751 | 0 | 156 | none |

GC counts in AUTO2 and AUTO_V1 combine three sources for the GC/GC runner's fourth stripe, whose runner
was killed at 30 minutes and wrote no results: 8 tests that its log shows passing before
`GetGCMemoryInfo` started, `GetGCMemoryInfo` itself (F2), and the 4 out-of-process tests it never
reached, run directly from their own scripts (`NoGC`, `multipleWRs_1`, `gettotalmemory`, `460373`:
all exit 0; `NoGC` skips itself as it does in A, where it counts as a pass).

**No `ARENA SAFE RESET MISS`, no `ARENA CONTRACT VIOLATION` and no Checked assert in any run**
(searched in every run log, runner log and direct-run log of part 2; under V1 a miss aborts the
process, so it would also show as a failure). AUTO_V1's oracle checked
140,527 auto resets (404 processes; 8,802,254 auto scopes opened, 6,813,473 folded) and found no miss.

Chunk times (test time, without lock wait): AUTO1 GC 1,541 s, JIT 819 s. AUTO2 GC/GC stripes 17, 11,
461 and 1,805 s (killed), GC/Features 134 s, GC/Scenarios 147 s, JIT 835 s. AUTO_V1 GC/GC stripes 17,
11, 541 and 1,804 s (killed), GC/Features 1,192 s, GC/Scenarios 457 s, JIT 1,104 s.

### F2: `GC/API/GC/GetGCMemoryInfo` never ends under auto-scope (open, design)

- Repro: `cd artifacts/tests/coreclr/linux.x64.Release/GC/API/GC/GetGCMemoryInfo && DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaAutoScope=1 timeout 60 <Core_Root_auto2_Checked>/corerun GetGCMemoryInfo.dll`
  exits 124 (killed at 60 s, 100% CPU); with `GCArenaAutoScope=0` it exits 100 in 1 s. Passes in A, B, C.
- What it shows: the test waits for the first GC with
  `while (GC.CollectionCount(0) == 0) MakeTemporarySOHAllocations();`. Under auto-scope that garbage
  is allocated in auto scopes that reset, and a reset charges nothing to the gen0 budget (only folds
  are paced, `GCArenaPaceAtClose`), so no GC ever starts. Code that waits for a GC by allocating
  garbage inside scopes that reset (explicit scopes included) never sees one. Not fixable in about
  30 lines without deciding whether reset bytes should count toward the GC trigger; reported, not fixed.
- Last lines of output (AUTO1, where the harness killed it after 965 s):

```
BGC index is 0
caught arg exception as expected: System.ArgumentOutOfRangeException: Argument must be between Any and Background. (Parameter 'kind')
   at System.GC.GetGCMemoryInfo(GCKind kind)
   at Test_GetGCMemoryInfo.TestEntryPoint() in src/tests/GC/API/GC/GetGCMemoryInfo.cs:line 110
Expected: 100
Actual: 143
END EXECUTION - FAILED
Terminated                 $LAUNCHER $ExePath "${CLRTestExecutionArguments[@]}"
```

  It also makes the GC/GC merged runner overrun the harness's 30-minute runner limit under
  auto-scope; that runner was therefore run in stripes, and the stripe that holds this test always
  ends killed.
- **Update, integration branch (`t3/arena-integration`): fixed with a reset budget.** Bytes of scope
  objects reset at close are added up from the start of the last GC; a close that brings them to
  `GCArenaResetGCBudget` (default 1 GiB, 0 = off) starts an ordinary gen0 GC through the fold-pacing
  path (`arena_trigger_gen0`), after the scope was reset or folded, never under the oracle's
  suspension, so the budget never takes part in the reset-or-fold decision. Counter 66 counts these
  GCs. `GetGCMemoryInfo` under U X S + `GCArenaAutoScope=1`: with the budget off it still hangs
  (exit 124 at 120 s, Release and Checked); at 256 MiB, 1 GiB and 4 GiB it exits 100 in 0.4, 0.5 and
  0.8 s (Release) and 1.3, 1.5 and 2.2 s (Checked). The default comes from a sweep of `ArenaWork`
  at 12 threads under U X S (one run each; iterations/s, budget GCs): `alloc` 614,629 with the
  budget off, 553,852 at 256 MiB (314 GCs), 607,827 at 1 GiB (78), 561,098 at 4 GiB (19); `json`
  46,154 off, 43,433 at 256 MiB (95), 45,857 at 1 GiB (23), 46,612 at 4 GiB (5). 256 MiB costs
  6-10%; 1 GiB is within run-to-run noise and still ends the wait for a GC within a second. The
  GC/GC runner then completes under auto-scope (598 s, every test passing).

### F3: `GetTotalAllocatedBytes(precise: true)` goes backwards while scopes open and close (fixed)

- Repro: `DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaAutoScope=1 bash artifacts/tests/coreclr/linux.x64.Release/GC/GC/GC.sh -coreroot=<Core_Root> 'FullyQualifiedName~Test_GetTotalAllocatedBytes'`.
  Before the fix 5 of 5 runs fail (`TestEntryPoint` and `TestMultithreaded`); with it 5 of 5 pass,
  and 20 of 20 more. Passes in A, B, C.
- What it shows: a bug in the arena accounting, not in the test. While a scope is open, its
  thread's gen0 quantum is parked in the arena state, out of the allocation context.
  `GCInterface_GetTotalAllocatedBytesPrecise` subtracts every context's unused bytes but not the
  parked quantum's, so the total includes them while the scope is open and drops by that much when the
  scope closes and the quantum returns to the context. Any explicit scope on another thread
  shows it too; auto-scope makes every thread do it.
- Fix (commit "GetTotalAllocatedBytes(precise) leaves out a parked quantum's unused bytes", 22
  lines): `GetArenaCounter(GC_ARENA_PARKED_UNUSED_BYTES)` returns the parked quantum's unused bytes (0
  for a parked hinted block, which is not charged yet), and the precise total subtracts it like a
  context's own. Right because those bytes were charged to the total when the quantum was handed out
  (`adjust_limit_clr`) and are not allocated, exactly like a context's unused tail.
- Last lines of output before the fix:

```
System.Exception: Expected more memory to be allocated. previous.precise = 12973440064, precise = 12973435392, difference = 4672
   at Test_GetTotalAllocatedBytes.CallGetTotalAllocatedBytes(Counts previous, Int64& differenceBetweenPreciseAndImprecise) in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 66
   at Test_GetTotalAllocatedBytes.CallGetTotalAllocatedBytes(Counts previous) in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 81
   at Test_GetTotalAllocatedBytes.TestAnotherThread() in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 142
   at Test_GetTotalAllocatedBytes.TestMultithreaded() in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 198
```

### F4: with the oracle, `GetTotalAllocatedBytes(precise: true)` still goes backwards sometimes (open)

- Repro: the F3 command with `DOTNET_GCArenaVerifyClose=1` added, on the final runtime: 4 of 15 runs
  show a decrease of 6,048 to 6,768 bytes (in AUTO_V1: `TestMultithreaded`, 7,248 bytes); 0 of 20
  without the oracle. Passes in A, B, C.
- What it shows: a remaining accounting gap that only the oracle's path reaches. The size is about
  the unused part of a gen0 quantum. The oracle suspends the EE inside the close and fixes and later
  repairs every parked quantum (`arena_fix_saved_contexts` / `arena_repair_saved_contexts`,
  `gc/allocation.cpp`), which the precise total does not see consistently. Cause not traced; affects a
  diagnostic mode only. Open.
- Last lines of output:

```
Unhandled exception. System.Exception: Expected more memory to be allocated. previous.precise = 191296336, precise = 191290328, difference = 6008
   at Test_GetTotalAllocatedBytes.CallGetTotalAllocatedBytes(Counts previous, Int64& differenceBetweenPreciseAndImprecise) in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 66
   at Test_GetTotalAllocatedBytes.CallGetTotalAllocatedBytes(Counts previous) in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 81
   at Test_GetTotalAllocatedBytes.<>c__DisplayClass15_0.<TestLohSohConcurrently>b__0() in src/tests/GC/API/GC/GetTotalAllocatedBytes.cs:line 171
```

- **Update, integration branch (`t3/arena-integration`): cause found and fixed; not confined to the
  oracle.** At thread exit the EE adds the context's unused bytes to
  `Thread::dead_threads_non_alloc_bytes` and then calls `FixAllocContext`, which for a thread with
  arena state reaches `gc_heap::arena_thread_detach`. That function waited for
  `more_space_lock_soh` (preemptively) with the context still set. A `GetTotalAllocatedBytes(true)`
  that suspended the EE in that window subtracted the dying thread's unused bytes twice: once as dead
  bytes, once from its still-listed context. The size matches: the unused tail of the dying thread's
  quantum. The oracle holds that lock across a full EE suspension at every close, which made the
  window wide; without it the same window exists but is rarely hit. Fix: `arena_thread_detach`
  retires the context first, in cooperative mode and without charging anything (an arena quantum is
  trimmed; a gen0 quantum's unused part becomes a free object, as the EE's own fix of a dying
  thread's context does), and only then waits for the lock. A standalone copy of the test's
  `TestEntryPoint` and `TestMultithreaded` under U X S + `GCArenaAutoScope=1` +
  `GCArenaVerifyClose=1` (Checked) failed 2 of 15 runs before the fix (decreases of 6,256 and 6,680
  bytes) and passed 45 of 45 after it; the repo test itself (`GC/GC/GC.sh
  'FullyQualifiedName~Test_GetTotalAllocatedBytes'`, same switches, Checked) passed 20 of 20.

### Integration branch: the suites again (`t3/arena-integration`, Checked)

Same harness as above, priority 0, on the integration branch's Checked runtime; the GC tree now
holds the seven arena tests too (119 tests). Base: `6d574553e55` Checked, run once on the same test
build (the seven arena tests fail there: the base runtime has no scope API). JIT base: run A1 above
(the JIT tests are unchanged since).

| Tree | Run | Total | Pass | Fail | Skip | Base test not passing |
|---|---|--:|--:|--:|--:|--:|
| GC | base | 119 | 112 | 7 (the arena tests) | 0 | - |
| GC | no arena switch | 119 | 119 | 0 | 0 | 0 |
| GC | U X S, no scope opened by non-arena tests | 119 | 119 | 0 | 0 | 0 |
| GC | U X S + `GCArenaAutoScope=1` | 119 | 119 | 0 | 0 | 0 |
| GC | U X S + `GCArenaAutoScope=1` + `GCArenaVerifyClose=1` | 119 | 119 | 0 | 0 | 0 |
| JIT | U X S + `GCArenaAutoScope=1` + `GCArenaVerifyClose=1` | 3,907 | 3,751 | 0 | 156 | 0 (results identical to A1) |

No `ARENA SAFE RESET MISS`, `ARENA CONTRACT VIOLATION`, `ARENA USE AFTER RESET` or Checked assert
in any log. Under auto-scope the GC/GC runner ran whole (598 s; 1,214 s with the oracle), no longer
striped. The arena tests set their own switches and pin `GCArenaAutoScope=0`: they check counters
around scopes they open, which auto scopes would also move.

### The arena tests with auto-scope off (T3)

On the final auto-scope runtimes (Checked and Release builds both exit 0), with
`GCArenaAutoScope` unset: `ArenaReuse`, `ArenaEscape`, `ArenaCloseCheck` under U X S and
`ArenaRouting` under U all exit 100, Checked and Release (8 of 8).

### Not covered

- Priority 1 tests; server and concurrent GC; arm64.
- The poison mode (`GCArenaPoisonReset`, `t3/arena-poison-stress` at `b8a18f56adc`) existed by the
  time of the part 2 runs but was not used, as the brief asked: a reset whose memory is used again
  shows here only if a test re-reads the data, an assert fires, or the oracle sees the reference.
