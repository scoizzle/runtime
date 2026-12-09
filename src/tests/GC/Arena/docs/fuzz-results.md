# ArenaFuzz: generative fuzzing of arena scopes under safe reset

Fuzzer: `src/tests/GC/Arena/ArenaFuzz.cs`. Base commit `80d3d5383c1` (branch
`arena-spike`), Linux x64, workstation non-concurrent GC. Configurations:
U X = `DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1` (unsafe
reuse, known bad); U X S = U X plus `DOTNET_GCArenaSafeReset=1` (under test);
V = `DOTNET_GCArenaVerifyClose=1`.

## How it works

- A seed plans a sequence of 40 scopes per thread. Each scope is a list of
  operations, planned before it opens against a shadow model, then run inside
  it by an interpreter. Plans depend only on the seed, never on execution, so
  `--no-scopes` runs exactly the same operations.
- Object kinds: class with reference fields (with a byte[] payload), object[]
  (including 96 KB ones), arrays of structs that hold references, boxed
  structs, strings, long[], delegates (lambda closure and bound instance
  method), `List`, `Dictionary`, `ConcurrentQueue`, `Tuple`, `FGen<T>` over 12
  reference and value type arguments, exceptions. Each carries an id and a
  payload.
- Outside places (`--only <kind>`): static, threadstatic, heap (a long-lived
  graph), handle-normal, handle-weak, handle-weaktrack, handle-pinned,
  dependent (`DependentHandle`), cwt, local and out (`ref`/`out` parameters of
  the frames above the scope), return, exception (thrown through the scope's
  exit), exc-field (fields and `Data` of an exception allocated outside),
  closure (a captured variable of a closure stored outside), mailbox (slots
  read by other threads), threadlocal (`ThreadLocal<object>`), lock (lock and
  hash code on scope objects; `Monitor.Wait` inflates a sync block; locks on
  outside objects).
- Operations: allocate, link, append, load from a place, store into a place
  (direct, `Volatile.Write`, `Interlocked.Exchange`, `CompareExchange`,
  through an interface, a virtual, a delegate, reflection), transient store
  then clear, move (copy onward and clear the first), `Array.Copy`,
  `Span.CopyTo`, `List.AddRange`, a manual element loop, `Array.Clone`, unbox
  and struct copies, LINQ, string operations, hash and lock, throw and catch
  inside, throw through the exit, `GC.Collect(0|1|2)` (also forced and
  compacting) inside and between scopes, nested enters, recursion 1 to 6
  frames deep through direct, interface, virtual, delegate, reflection,
  NoOptimization and generic frames, and garbage allocation (up to 5 MB, so a
  scope spans regions).
- Frame shapes around enter and exit: plain, exit in `finally`, exit in
  `catch`, exit in an exception filter (first pass, with a `finally` below
  that reads a scope object after a churn scope reused the memory), enter and
  exit at different call depths, NoOptimization opener, generic opener, 0 to 5
  frames between the caller and the opener.
- Checks (contents, never the runtime's opinion): after every close, after
  GCs at random points, and while frames above hold stack outputs across 0 to
  3 later scopes, every object the model reaches from an outside place is
  walked with its model: type, id, payload checksum, every edge, and identity
  (one model object is exactly one actual object). Weakly held objects may be
  gone but, when present, must be intact. Mailbox messages carry a deep hash
  of their frozen graph. `FinallyRead` and `Check` verify objects inside the
  scope. Any mismatch prints the seed, thread, scope, a `--replay` line and
  the trace of the scopes involved.
- `--no-scopes` gives a digest of the final state; it must equal the scoped
  run's digest (differential).
- `--threads N`: N workers, each with its own scopes, sharing statics,
  ConditionalWeakTables, ThreadLocals, lock targets and mailboxes; workers
  receive, check, hold and forward each other's objects.
- `--replay seed:scope` reruns a case up to that scope; `--reduce` (with
  `--replay`) shrinks it by dropping scopes and then operations in child
  processes (it survives runtime asserts and crashes) and prints the reduced
  trace.
- Campaign scripts: `fuzz-campaign.py` (chunks of at most 170 s per lock
  acquisition; every failure is also rerun with `--no-scopes`, so fuzzer bugs
  are told apart from runtime bugs), `fuzz-z3.sh`, `fuzz-z4.sh`,
  `fuzz-replay3.py`, `fuzz-report.py`, `fuzz-final.sh`. Logs:
  `artifacts/arena/fuzz/`. On the integration branch the scripts find the
  repository root from their own path, run `artifacts/arena/Core_Root_<cfg>`
  (`fuzz-run.sh`: or `CORE_ROOT`), and take the machine lock from
  `ARENA_LOCK_SCRIPT` (default `artifacts/arena/with-build-lock.sh` under the
  repository root if it exists; the empty string runs without one), as
  `run-work.sh` does. `fuzz-compile.sh` uses the SDK of `MAIN` (default: this
  checkout). `ArenaFuzz.cs` has no project, so the repository test build
  leaves it out, like `ArenaWork` and `ArenaBench`.

## Failures

### F1: a large object is allocated inside a hinted scope's region

- Replay (Checked, 3 of 3):
  `DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaVerifyClose=1 artifacts/arena/Core_Root_Checked/corerun artifacts/arena/out/ArenaFuzz.dll --replay 35:30`
  (exit 134). The same seed also aborts without VerifyClose, and with only
  `DOTNET_GCArenaUnsafeNoBarrier=1` (no reuse, no safe reset); it passes with
  `--no-scopes`.
- Reduced (`--replay 35:30 --reduce`, 58 child runs; the reduced replay aborts 3 of 3):

  ```
  scope 30: scoped shape=split-frames hint=1048576 depth=1
    [0] Alloc r8 = new Exc(...)
    [1] Alloc r4 = new ObjArr(n=12000)        // object[12000], 96,024 bytes
    [2] Store cwt[1] = r4                     // ConditionalWeakTable.AddOrUpdate
  ```

- Output: `ASSERT FAILED Expression: !CREATE_CHECK_STRING(!GCHeapUtilities::GetGCHeap()->IsLargeObject(this)) Location: src/coreclr/vm/object.cpp:504 Function: ValidateInner`.
  The same cause also shows as `Expression: (size (xl) <= loh_size_threshold)`
  (GC assert) in 2 of the 8-thread seeds (18 and 71).
- What it shows: with a 1 MB size hint, `arena_hand_out_block` gives the
  thread's allocation context a 1 MB block. The JIT array fast path
  (`NEW_ARRAY_FAST`, `src/coreclr/runtime/amd64/AllocFast.S:146`) checks only
  that the object fits below the context's limit, not the LOH threshold (a
  normal gen0 quantum is far smaller than 85,000 bytes, so it never needed
  to). A 96 KB array is therefore bump-allocated in the scope's region as a
  small-heap object of LOH size, and becomes one in gen0 when the scope folds.
  The object validator (a handle store) and the GC's own assert reject it.
  This is not a missed escape: the object stays intact in Release. It breaks
  the heap invariant that every SOH object is below the LOH threshold. Any
  hint larger than about 85 KB exposes it.
- In the campaign it ends 15 of 300 Checked single-threaded seeds and 42 of
  100 Checked 8-thread seeds. Those campaigns were repeated with `--no-loh`
  (arrays of 10,000 elements, 80 KB) so that the VerifyClose oracle gets to
  run: 0 failures.
- **Fixed on the second integration branch** (`t3/arena-integration-2`; see
  `TESTING.md` section 8c): no arena allocation context spans
  `loh_size_threshold` or more (`gc_heap::arena_context_cap`); a hint still
  commits its whole size at enter, and the slow path hands out what the
  first block did not cover in pieces of up to that cap. Regression test:
  `ArenaReuse --only large-objects`.

No failure was found where safe reset (U X S) freed or reused an object that
was still reachable: no content mismatch, no `ARENA SAFE RESET MISS`.

## Acceptance

- Z1: Release and Checked builds exit 0 (`artifacts/arena/fuzz/build-*.exit`); `ArenaFuzz.dll` compiles with no errors.
- Z2: `--no-scopes` and U X S give identical digests for seeds 1 to 20 (`artifacts/arena/fuzz/z2-*.log`). A further 2,000 seeds (1 thread) and 500 seeds (8 threads) all pass with `--no-scopes` (model check, `sweep-noscopes-*`).
- Z5: all 57 failing campaign seeds (all F1) were replayed 3 times: 53 reproduce 3 of 3, and 4 reproduce 2 of 3 (8-thread seeds 24, 41, 70 and 71). Overall 167 of 171 runs fail. The reduced single-scope replay reproduces 3 of 3.

### Z3: unsafe reuse (U X), seeds to first failure

| --only | seeds to first failure | first failure |
|---|---|---|
| all | 1 | scope 1: after the close of scope 1: cwt[1]: wrong type System.Object[]; model: uid 5 Exc cid=1099511627781 pay=14872345551144 born in scope |
| static | 1 | scope 1: after the close of scope 1: static[4]: reading the objects threw NullReferenceException: Object reference not set to an instance of |
| threadstatic | 1 | scope 1: after the close of scope 1: threadstatic[0]: reading the objects threw NullReferenceException: Object reference not set to an insta |
| heap | 1 | scope 1: after the close of scope 1: heap[4]: reading the objects threw NullReferenceException: Object reference not set to an instance of a |
| handle-normal | 1 | scope 1: after the close of scope 1: handle-normal[0]: reading the objects threw NullReferenceException: Object reference not set to an inst |
| handle-weak | 1 | scope 1: after the close of scope 1: handle-weak[0]: reading the objects threw NullReferenceException: Object reference not set to an instan |
| handle-weaktrack | 1 | scope 1: after the close of scope 1: handle-weaktrack[0]: reading the objects threw NullReferenceException: Object reference not set to an i |
| handle-pinned | 1 | src/tests/GC/Arena/fuzz-run.sh: line 17: 2652348 Segmentation fault         env "${envs[@]}" artifacts/arena/Core_Root_$cfg/corerun artifact |
| dependent | 1 | scope 1: after the close of scope 1: dependent[0]: wrong type FNode; model: uid 5 Exc cid=1099511627781 pay=11980060557383 born in scope 0 |
| cwt | 1 | scope 1: after the close of scope 1: cwt[0]: reading the objects threw NullReferenceException: Object reference not set to an instance of an |
| local | 1 | scope 15: local0 (ref) of scope 15, held by the frame above, after 2 more scopes: reading it threw NullReferenceException: Object reference  |
| out | 1 | System.AccessViolationException: Attempted to read or write protected memory. This is often an indication that other memory is corrupt. |
| return | 1 | System.AccessViolationException: Attempted to read or write protected memory. This is often an indication that other memory is corrupt. |
| exception | 1 | scope 2: in-scope check failed at op -2 (code 1: got -2146233080, want 0) System.IndexOutOfRangeException: Index was outside the bounds of t |
| exc-field | 1 | scope 2: after the close of scope 2: outside exception [2].0: wrong type System.Collections.Generic.Dictionary`2[System.Int64,System.Object] |
| closure | 1 | scope 1: after the close of scope 1: closure[0]: reading the objects threw NullReferenceException: Object reference not set to an instance o |
| mailbox | 1 | src/tests/GC/Arena/fuzz-run.sh: line 17: 2653489 Segmentation fault         env "${envs[@]}" artifacts/arena/Core_Root_$cfg/corerun artifact |
| threadlocal | 1 | scope 1: after the close of scope 1: threadlocal[0]: reading the objects threw NullReferenceException: Object reference not set to an instan |
| lock | 1 | scope 9: in-scope check failed at op -2 (code 1: got -2147467262, want 0) System.InvalidCastException: Unable to cast object of type 'System |

### Z4: safe reset campaign

| configuration | seeds run | scopes opened | resets (32) | folds 42 / 46 / 47 | reset share | failures (seeds) | fuzzer bugs among them |
|---|---|---|---|---|---|---|---|
| Release, U X S, 1 thread | 2000 | 71120 | 43134 | 18641 / 2439 / 3401 | 61% | 0 | 0 |
| Release, U X S, 8 threads | 500 | 142350 | 81297 | 31214 / 9644 / 6470 | 57% | 0 | 0 |
| Checked, U X S + VerifyClose=1, 1 thread | 300 | 73 | 42 | 14 / 5 / 8 | 58% | 15 | 0 |
| Checked, U X S + VerifyClose=1, 8 threads | 100 | 274 | 149 | 66 / 18 / 16 | 54% | 42 | 0 |
| Checked, U X S + VerifyClose=1, 1 thread, --no-loh | 300 | 10693 | 6584 | 2736 / 343 / 510 | 62% | 0 | 0 |
| Checked, U X S + VerifyClose=1, 8 threads, --no-loh | 100 | 28462 | 16214 | 5689 / 2294 / 1328 | 57% | 0 | 0 |
| Release, U X S, TieredCompilation=0 | 200 | 7117 | 4368 | 1866 / 216 / 336 | 61% | 0 | 0 |
| Release, U X S, JitMinOpts=1 | 200 | 7117 | 4368 | 1867 / 216 / 335 | 61% | 0 | 0 |
| Release, U X S, TieredPGO=0 | 200 | 7117 | 4372 | 1866 / 216 / 332 | 61% | 0 | 0 |

### Failures by signature

- `Expression: !CREATE_CHECK_STRING(!GCHeapUtilities::GetGCHeap()->IsLargeObject(this))`: 55 seeds (z4-checked-1t:35, z4-checked-1t:42, z4-checked-1t:53, z4-checked-1t:55, z4-checked-1t:135, z4-checked-1t:136, z4-checked-1t:144, z4-checked-1t:161, z4-checked-1t:215, z4-checked-1t:217, z4-checked-1t:229, z4-checked-1t:233 ...)
- `Expression: (size (xl) <= loh_size_threshold)`: 2 seeds (z4-checked-8t:18, z4-checked-8t:71)


Counter notes: 32 resets, 42 folds at close for a recorded escape, 46 folds at
a GC start, 47 folds by the close check. Counters of chunks that ended in a
crash are lost, so the scope counts of the two Checked rows without
`--no-loh` cover only the chunks that completed. In every configuration
54–62% of the opened scopes reset and the rest folded.

## What the fuzzer does not cover

- async/await, server GC and concurrent GC (out of scope).
- Unsafe stores (`Unsafe.As`, raw pointers, `Unsafe.CopyBlock` over structs with references), native code and P/Invoke marshalling.
- Finalizable objects (the runtime diverts them out of the arena; none are generated).
- Nested scopes beyond the enter that returns false (a nested enter is inert in this runtime).
- Pinned handles on non-blittable objects (pinning needs blittable data, so only strings and long[] are pinned).
- `stackalloc`, `ref struct` and `Span<object>` locals living across the exit; explicit tail calls.
- Runtime caches as places (ArrayPool, string interning, reflection caches) other than incidentally (string interpolation, LINQ).
- Thread pool, timers, `Task`, `ManualResetEvent` hand-offs (threads exchange objects only through mailboxes).
- Generic statics, collectible assemblies, `MemberwiseClone` (only `Array.Clone`).
- Under U X, `--only handle-pinned`, `out`, `return` and `mailbox` are detected by a crash (segmentation fault or access violation while reading the corrupt object), not by a content mismatch.

## Deviations

- `--only <kind>` other than heap does not plan operations that mutate outside objects in ways that allocate inside the scope (append to an outside List or ConcurrentQueue, `AddRange` into one, string interpolation through ArrayPool), so each kind is tested alone.
- `--no-loh` (opt-in, used only for the two added Checked rows) caps the big `object[]` at 10,000 elements so that F1 does not end the seed. The original Checked rows were run and are reported without it.
- Three fuzzer bugs found by the campaign and fixed: overlapping same-array manual copies (the model used memmove semantics), and string identity in the walk and in the deep hash (string operations may return an existing instance). All 25 seeds affected before the fixes failed with `--no-scopes` too, and pass after them (`artifacts/arena/fuzz/pre-fix/`).
- Z3 was rerun with the final binary; every kind still fails at seed 1.
- The poison branch `t3/arena-poison-stress` exists (at `1a03c373b82`); this work does not depend on it.

