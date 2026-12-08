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

| Build | Exit | Seconds |
|---|--:|--:|
| Base runtime `6d574553e55`, `clr.runtime+clr.corelib` Checked | 0 | 626 |
| Arena runtime `ff39550e5fa`, `clr.runtime+clr.corelib` Checked | 0 | 401 |
| Arena runtime `ff39550e5fa`, `clr+libs` Release | 0 | 1,548 |
| Test trees GC + JIT, priority 0, Release | 0 | 1,005 |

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
  removed. The arena branch changes no JIT file, so this is expected to be a Release-runtime
  property of the base as well; base Release comparison: **pending** (see the update below).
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

What part 1 shows: with no switch set, and with the arena write barrier and the escape hooks
active for all code (C), the prototype changes no outcome of the repo's GC and JIT priority-0 tests,
and trips no Checked assert in them. It says nothing about scopes, which no repo test opens; that is
part 2.
