# Arena scopes: tests and how to run them

`src/tests/GC/Arena` holds the tests of an experimental, off-by-default GC feature: a synchronous,
thread-bound scope whose small-object allocations come from private regions. At close the region is
reset and reused when nothing outside the scope refers to its objects, and folded into ordinary gen0
otherwise. The design is in [`docs/design/features/arena-scopes.md`](../../../../docs/design/features/arena-scopes.md).

The branch is a stripped version of the prototype: one product switch, one design, and only the tests
and measurements that the stripped design needs.

## What exists

- The GC, VM and JIT changes behind `DOTNET_GCArenaScopes=1`, on Linux x64 only.
- One internal entry point on `System.GC` (`_EnterArenaScope`, `_ExitArenaScope`) and an internal
  `System.Runtime.ArenaScope` disposable. There is no public API.
- The tests in this folder. They are ordinary tests of the repository's `GC` tree: each `.csproj`
  sets its own `DOTNET_GCArena*` environment, and each program exits `100` on success.
- `verify/acceptance.sh`: the acceptance run. It compiles these programs against a given Release root,
  runs the table below on that root and the matching Checked root, and compares the repository `GC`
  and `JIT` trees with a recorded baseline. Every command goes through the machine lock.

## How to enable it

Set the one switch:

```
DOTNET_GCArenaScopes=1
```

It is off by default. With it off, the stock write barrier is installed and no scope opens. Nothing in
this folder changes an application; the entry points are internal, so a program that wants a scope
must call them through reflection or be a test.

A scope is opened and closed on one thread. `ArenaScope.Open()` returns an inactive value when the
runtime cannot provide one (another platform, conservative stack scanning, a nested enter, or the
wrong-hint pause); disposing it is then a no-op. A scope must not cross an `await`.

The two Checked-only diagnostics are test tools, not product switches: `DOTNET_GCArenaVerifyClose`
(the oracle: re-derives reachability at close) and `DOTNET_GCArenaPoisonReset` (quarantines reset
memory so a stale use faults). Release builds ignore both.

## The one switch and what it selects

With `DOTNET_GCArenaScopes=1` a scope opens only when every store path records arena escapes into the
GC's escape table. `DOTNET_UseGCWriteBarrierCopy=0` removes the copied write barrier, so stores use
helpers that record no escape; in that configuration no scope opens. This is deliberate: a scope that
could never reset only costs, and opening one without complete escape recording was unsound before
the first collection (see `ArenaBarrierCopyOff`). The runtime prints
`ARENA SCOPES OFF: <path> does not record arena escapes; no scope opens`.

## Known limits

- **Platform.** Linux x64 only. On other targets the code is compiled out and every enter is inert.
- **Background GC.** With `GCArenaScopes=1` the runtime forces background GC off
  (`gc_can_use_concurrent = false`). Setting `DOTNET_gcConcurrent=1` does not override it. Background
  GC support is later work; the acceptance table keeps background-GC-on rows, marked inert, so they
  become real rows when it lands.
- **Conservative stack scanning.** With `DOTNET_gcConservative=1` the GC never turns scopes on; every
  enter is inert. The close check needs precise stack roots.
- **Interpreter.** A close with an interpreter frame on the thread folds instead of resetting, because
  the interpreter's locals are not on the native stack where the close check scans.
- **Async.** A scope is thread-bound. An `await` inside a scope does not carry the scope: the resuming
  thread either closes its own scope or does nothing, and the opener's scope stays open until a
  collection folds it. There is no reclaim across a real suspension. The measurements that decided
  this are summarised in the design document and are to be re-measured on this branch.
- **Scope size.** A reset costs time below roughly 16 KB per scope on one thread, breaks even there,
  and saves from 32 KB; on a loaded 12-core server it saves from roughly 4 KB. Scopes of 1 KB or less
  reduce collections and memory but not wall time (commit `b4dfdb2fdee`, record: strip notes (h)).
  Numbers and their source are in the design document.
- **Wrong hint.** A thread whose scopes mostly fold (more than 2 of its last 16 closes) pauses its next
  1,024 enters (`7886728db6b`, threshold `ff4853fce19`). Such scopes cost more than no scopes; the
  pause makes the damage bounded.
- **No public API, no size hint.** The API is internal and `Open()` takes no size. A size hint and the
  per-call-site back-off were removed with the rest of the prototype.

## The tests

Each project is an ordinary `GC` tree test (`<name>.cs` and `<name>.csproj`). Exit `100` means pass.
"Both GC modes" means the acceptance script runs the program under workstation and server GC; the
parent programs noted below start children in both modes themselves.

| Project | What it proves |
|---|---|
| `ArenaPlumbing` | The entry points and counters: enter/exit, nested enters are inert, a scope with no allocation does nothing, and the feature is inert with `DOTNET_GCArenaScopes=0`. The conservative variant (`ArenaPlumbingConservative`) proves inertness under `gcConservative=1`; `ArenaPlumbingNoBarrierCopy` proves inertness with the barrier copy off. |
| `ArenaBarrierCopyOff`, `ArenaBarrierCopyOn` | Scope entry requires complete escape recording. With `DOTNET_UseGCWriteBarrierCopy=0` no scope opens and nothing stored before the first collection is lost; with the copy on every scope opens and nothing is lost. Stores cover fields, array elements, interlocked and volatile writes, by-ref locals, struct copies, `Array.Copy` and `Span.CopyTo`, into gen2, gen1, LOH and POH holders. |
| `ArenaReuse` | Reset at close: a clean scope's region is emptied and taken by the next scope with no collection; the objects read back correctly after later scopes and collections. Deliberate escapes (`--violate`) must fold. Poison mode and the oracle modes are exercised here. |
| `ArenaEscape` | Escape tracking: a reference stored outside its region through the write barrier, a handle of any kind, or a sync block entry folds the scope at close or at the next collection. Escaped objects stay intact. |
| `ArenaCloseCheck` | The close check: stack (conservative scan followed by the precise walk), thread statics, exceptions in flight and explicit frames. A root found in the scope folds it; a clean close resets. The `site-*` sub-tests exercise the same exit call site with different frame shapes and tier-up. |
| `ArenaRouting` | Allocation routing: small objects come from the scope's region; large and finalizable objects stay outside; reset budget and fold pacing run; a collection inside a scope folds it; a stress sub-test runs the loop on several threads. |
| `ArenaFoldAtGc` | Every collection folds every open scope that holds objects, whatever its generation and however it started (including another thread's collection). The scope then allocates from gen0 and its close neither resets nor folds again. A scope that holds nothing stays open and its later allocation comes from an arena. |
| `ArenaFoldPressure` | The wrong-hint bound (`--mix all`: at most 3 opens per 1,027 enters per thread, and collections, time and peak committed within the stated multiple of a scopes-off run; `7886728db6b`, `ff4853fce19`) and fold mechanics (`--mix alt`). It starts its own children in both GC modes, with and without the oracle, under a hard limit. |
| `ArenaFoldPinned` | Folded regions held by pinned objects cannot be freed. Under a small hard limit the free range is used up; the test proves that from then on scopes do not start a GC each, and that the after phase stays within its GC and time bounds. Children run in both GC modes, plain and trickle, with and without the oracle. |
| `ArenaRegionDemand` | Server GC keeps committed the basic regions its scopes took, and the demand decays. After a burst of folds the kept-region count must drop to zero within `log2(burst) + 2` idle collections, and committed and resident memory must stay within the scopes-off bound, with dynamic adaptation on and off. |
| `ArenaHeapCount` | Server GC with dynamic heap-count adaptation: worker threads keep scopes opening, closing, escaping and held across other threads' collections while the heap count grows and shrinks. Every object stays intact; the heap count must change both ways and arena states must be re-homed. Server GC only. |
| `ArenaMisuse` | Misuse and feature interactions: exit without enter, double exit, nesting, exceptions and thread exits that skip the exit, an exit on another thread, enters in finalizers and static constructors, `GC.Collect`, no-GC regions, pinning, finalizable objects, every handle kind, `ConditionalWeakTable`, interning, `Monitor`, `Thread.Start`, `ThreadLocal`, `AsyncLocal`. A reachable object must fold, never reset. |
| `ArenaCollectible` | An object of a collectible type in an open scope keeps its type's loader alive across gen0 and gen1 collections, and the type unloads once nothing refers to it. Every collection folds the open scope, so the object is marked as an ordinary gen0 object. |
| `ArenaStores` | The store catalogue: every kind of reference store real C# can perform, in the young direction (a young object stored into a scope object survives and moves correctly if a collection runs while the scope is open) and the outside direction (a scope object stored outside its region folds at close and the holder reads the right contents). It is also the input for any future card-based scan. `--dir young` and `--dir outside` run one direction; the raw-memory group is outside the safe-reset contract and is not part of a plain run. |

## Running the acceptance table

`verify/acceptance.sh` takes the commit and its two runtime roots:

```
verify/acceptance.sh --commit <sha> \
    --release-root <Core_Root_Release> --checked-root <Core_Root_Checked> \
    [--baseline-gc gc.tsv] [--baseline-jit jit.tsv] [--stress-rounds 3]
```

It compiles each program once against the Release root, then runs:

- every project under workstation and server GC, background GC off and on, on the Release and
  Checked roots; every Checked row again with `DOTNET_HeapVerify=1`;
- the store catalogue with `--dir young` and `--dir outside`, and the outside direction with
  `DOTNET_UseGCWriteBarrierCopy=0`;
- `ArenaReuse`, `ArenaEscape` and `ArenaCloseCheck` for the stated number of stress rounds
  (`DOTNET_GCStress=0xC`, `--stress --div 5`, Checked, workstation GC);
- the repository `GC` and `JIT` trees on the Checked root, with scopes off and on, compared test by
  test with the baseline. A regression is a test that passed in the baseline and does not pass here.

`--dry-run` prints every command without running it. The result is one table,
`<work>/results.tsv`, with the exit code and expected exit code of every row.
