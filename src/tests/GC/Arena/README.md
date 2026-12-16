# Arena scopes: tests and how to run them

`src/tests/GC/Arena` holds the tests of an experimental, off-by-default GC feature: a scope on one
thread whose small-object allocations come from regions of its own. At close the regions are reset
and reused when nothing outside the scope refers to its objects, and folded into ordinary gen0
otherwise. The design, the measurements and the known limitations are in
[`docs/design/features/arena-scopes.md`](../../../../docs/design/features/arena-scopes.md).

## What exists

- The GC, VM and CoreLib changes behind `DOTNET_GCArenaScopes=1`, on Linux x64 with regions only.
- An internal `System.Runtime.ArenaScope` disposable (`ArenaScope.Open()`, `Dispose()`) over internal
  entry points on `System.GC`. There is no public API.
- The tests in this folder. They are ordinary tests of the repository's `GC` tree: each `.csproj`
  sets its own `DOTNET_GCArena*` environment, and each program exits `100` on success.
- `verify/acceptance.sh`: the acceptance run (below).
- Design records: [`STRIP-NOTES.md`](STRIP-NOTES.md) is the record of every rule, finding and
  measurement, by section. [`docs/ec-ownership-design.md`](docs/ec-ownership-design.md) is the design
  note for scope ownership across `await`. The other files under `docs/` (`safety-case*.md`,
  `unsafe-code-audit.md`, `flow-arena-design.md`) were written for earlier versions of the prototype;
  their switch names and line references are those versions', and `flow-arena-design.md` describes a
  design that is not on this branch.

## How to enable it

Set the one switch:

```
DOTNET_GCArenaScopes=1
```

It is off by default. With it off the stock write barrier is installed and no scope opens. The entry
points are internal, so a program that wants a scope must call them through reflection or be a test.

`ArenaScope.Open()` returns an inactive value when the runtime cannot open a scope; disposing it does
nothing. That happens when:

- the switch is off, or the platform is not Linux x64;
- stack roots are reported conservatively (`DOTNET_gcConservative=1`);
- `DOTNET_UseGCWriteBarrierCopy=0`: stores would use helpers that record no escape, so no scope
  opens, and the runtime prints
  `ARENA SCOPES OFF: <path> does not record arena escapes; no scope opens`;
- a scope that holds an object is already open on the thread;
- a background GC is in progress;
- the wrong-hint rule has paused the thread's scopes.

Three Checked-only settings are test tools, not product switches: `DOTNET_GCArenaVerifyClose` (the
oracle: re-derives reachability at each close that decided to reset), `DOTNET_GCArenaPoisonReset`
(quarantines reset memory so a stale use faults) and `DOTNET_GCArenaBgcTest` (breaks one background
GC rule on purpose). Release builds ignore them.

## Behaviour to know about

- **Every collection folds every open scope** that holds objects, so nothing allocated in a scope
  that was open across a collection is reset.
- **Background GC is supported.** Open scopes fold at a background GC's start and no scope opens
  until it has ended.
- **`await`.** `Dispose` closes only its own scope, on the thread that opened it. A scope spills (its
  objects fold into gen0) where the code that opened it really suspends. A scope around an `await` is
  therefore safe but does not reset; open the scope after the `await`, around the synchronous work.
- **Wrong hints.** A thread pauses its next 1,024 enters when more than 2 of its last 16 recorded
  closes folded. Only a fold the scope causes itself is recorded (an escape found at close, or a spill
  at a suspension); a fold forced by a collection is not.
- **Scope size.** Scopes are for request-sized work. Each scope has a fixed cost of about 0.3
  microseconds on one thread (the enter, the close check and the reset); the measurements are in the
  design document.
- **Interpreter.** A close with an interpreter frame on the thread folds instead of resetting.
- **The runtime's own allocations.** Something the runtime allocates for itself inside a scope and
  keeps (a thread's first thread-static storage, a grown cast cache) is an escape and folds the scope.

## The tests

Each project is an ordinary `GC` tree test. Exit `100` means pass. Several programs start their own
child processes in both GC modes.

**The contract**

| Project | What it proves |
|---|---|
| `ArenaPlumbing`, `ArenaPlumbingScopesOn` | The entry points and counters: enter and exit, nested enters, a scope with no allocation, and inertness with the switch off. `ArenaPlumbingConservative` proves inertness under conservative scanning; `ArenaPlumbingNoBarrierCopy` with the barrier copy off; `ArenaPlumbingNoEscapeTable` when the GC could not allocate the escape table at its start (a Checked runtime's test hook; the process must start and run with scopes off). |
| `ArenaBarrierCopyOff`, `ArenaBarrierCopyOn` | Scope entry requires complete escape recording. With `DOTNET_UseGCWriteBarrierCopy=0` no scope opens and nothing stored before the first collection is lost; with the copy on every scope opens and nothing is lost. |
| `ArenaReuse` | Reset at close: a clean scope's region is emptied and taken by the next scope with no collection, and objects read back correctly afterwards. Deliberate escapes must fold. Exercises poison mode and the oracle. |
| `ArenaEscape` | Escape tracking: a reference stored outside its region through the write barrier, a handle of any kind, or a sync block entry folds the scope. Escaped objects stay intact. |
| `ArenaCloseCheck` | The close check: stack (conservative scan, then the precise walk), thread statics, exceptions in flight and explicit frames. A root in the scope folds it; a clean close resets. |
| `ArenaStores` | The store catalogue: every kind of reference store C# can perform, in the young direction (a young object stored into a scope object) and the outside direction (a scope object stored outside its region). The raw-memory group is outside the contract and is not part of a plain run. |
| `ArenaMisuse` | Misuse and feature interactions: exit without enter, double exit, nesting, exceptions and thread exits that skip the exit, an exit on another thread, enters in finalizers and static constructors, no-GC regions, pinning, finalizable objects, every handle kind, `ConditionalWeakTable`, interning, `Monitor`, `Thread.Start`, `ThreadLocal`, `AsyncLocal`. A reachable object must fold, never reset. |
| `ArenaRouting` | Allocation routing: small objects come from the scope's region; large and finalizable objects stay outside; a collection inside a scope folds it; a stress sub-test on several threads. |
| `ArenaCollectible` | An object of a collectible type in an open scope keeps its loader alive across collections, and the type unloads once nothing refers to it. |

**Collections**

| Project | What it proves |
|---|---|
| `ArenaFoldAtGc` (and `...Server`) | Every collection folds every open scope that holds objects, whatever its generation and whichever thread started it. A scope that holds nothing stays open. |
| `ArenaBgc`, `ArenaBgcServer` | Background GC: scopes fold at a background GC's start, enters are inert while it runs, a scope held open across a whole background GC keeps its objects intact, and a blocking gen2 collection requested during one waits for it and completes. |
| `ArenaBgcHooks` | Each of the background GC hooks it drives (Checked builds) stops the process with its `ARENA BGC FATAL` line. |
| `ArenaPmFullGc` | The arena pass at a provisional-mode full GC runs once, in a joined section, under server GC. |
| `ArenaSparseGcStart` | A region folded sparse at a collection's start is not left in an older generation. |
| `ArenaSparseFullGc` | The rule of folding does not compact a full collection for regions marked in gen0 (they wait in gen1 for the next gen1 collection), still compacts one that would sweep a marked region from gen1 into gen2, and leaves no sparse folded region in gen1 or gen2. |
| `ArenaNoGcRegion` | Nothing a scope does starts a collection inside a no-GC region or ends it early. |
| `ArenaFullGcNotify` (and `...Server`) | `GC.RegisterForFullGCNotification` reports the approach at the same point with scopes on as off, within a stated tolerance. Not applicable with background GC on (stock does not support it there). |
| `ArenaHeapCount` | Server GC with dynamic heap-count changes: scopes keep opening, closing and escaping while the heap count grows and shrinks; arena states are re-homed. Server GC only. |

**Folding, accounting and bounds**

| Project | What it proves |
|---|---|
| `ArenaFoldPressure` | The wrong-hint rule (at most 3 opens per 1,027 enters for a thread whose every scope escapes; collections, time and peak memory within a stated multiple of a scopes-off run) and fold mechanics. Every worker keeps its own copy of the rule and requires each enter to open or be inert exactly as the rule says. |
| `ArenaCollectionFolds` | A fold forced by a collection, blocking or background, is not recorded as a wrong hint; three scopes that escape at close still pause the thread for exactly 1,024 enters. |
| `ArenaEmptyClose` | A scope that allocated nothing closes empty: nothing folded, charged or recorded. |
| `ArenaFoldCharge` | A fold is charged to the gen0 budget, and judged sparse, by what it leaves committed. |
| `ArenaFoldPinned` | Folded regions held by pinned objects under a small hard limit: scopes do not start a collection each once the free range is used up. |
| `ArenaRegionDemand` | Server GC keeps committed the regions its scopes took, and the demand decays to zero within `log2(burst) + 2` idle collections. |
| `ArenaResetBudget` (and `...Server`, `...HighLoad`, `...HighLoadServer`) | A program that allocates only in resetting scopes still gets a collection within 1 GB of resets, and within one gen0 budget under high memory load; a dropped finalizable object is finalized. |
| `ArenaEnterQuantum` | The first quantum is handed out at enter: scopes under a quantum take no allocation slow path, and the memory they see is zeroed. |
| `ArenaAllocTick` | The allocation tick still covers what small scopes allocate. |

**Ownership**

| Project | What it proves |
|---|---|
| `ArenaOwnership`, `ArenaOwnershipRuntimeAsync` | The ownership rules: tokens are unique in the process, `Dispose` closes only its own scope, an enter recycles an empty or spilled scope, and a scope spills at a real suspension in the activation that opened it. Compiler state machines and runtime async. |
| `ArenaAbandonedScope` (and `...Server`) | A scope that is never disposed, or disposed on another thread, does not make its thread's later enters inert. |

**Not tests of the tree:** `ArenaOffSame.sh` (the branch with the switch off against a stock build:
identical collection counts for a fixed program), `ArenaOffCost.sh` with `ArenaBulkCopyBench` and
`ArenaStoreBench` (the cost of a reference copy and a reference store with no scope open, in three
configurations).

## Running the acceptance table

`verify/acceptance.sh` takes the commit and its two runtime roots. It requires a machine lock script
in `ARENA_LOCK`, so that timing-sensitive rows run alone:

```
ARENA_LOCK=<lock script> verify/acceptance.sh --commit <sha> \
    --release-root <Core_Root_Release> --checked-root <Core_Root_Checked> \
    [--baseline-gc gc.tsv] [--baseline-jit jit.tsv] [--stress-rounds 3] [--jobs N]
```

It compiles each program once against the Release root, then runs:

- the arena projects under workstation and server GC, background GC off and on, on the Release and
  Checked roots; every Checked row again with `DOTNET_HeapVerify=1`. Projects whose children set their
  own GC mode run one row per build;
- the store catalogue with `--dir young` and `--dir outside`, and the outside direction with
  `DOTNET_UseGCWriteBarrierCopy=0` (that row proves inertness);
- `ArenaReuse`, `ArenaEscape` and `ArenaCloseCheck` for the stated number of stress rounds
  (`DOTNET_GCStress=0xC`, Checked, workstation GC; safety only);
- the repository `GC` tree on the Checked root in six configurations and the `JIT` tree in two,
  compared test by test with a baseline recorded on upstream. A regression is a test that passed in
  the baseline and does not pass here. Tests that fail in the same way on upstream are listed in the
  script as known stock failures, with the evidence in `STRIP-NOTES.md`.

Verdicts are `PASS`, `FAIL` and `N/A` (a row that cannot apply in its configuration, decided from the
row's own log). `--dry-run` prints every command without running it. `--only REGEX` re-runs selected
rows and is not an acceptance run. The result is one table, `<work>/results.tsv`.

The result of the last full run is in the design document, under "The acceptance campaign".
