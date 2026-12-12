# Scope ownership across `await`: one mechanism for serial and async scopes (revised after review)

Design note, reading only; nothing is built. It is written against the serial branch `t3/arena-min`
at `488a315573c`, which changes no runtime file since `35659b8a19b`. Its reset and fold rules are
unchanged.

Citations:
- A = `src/coreclr/gc/allocation.cpp` at that head.
- At upstream `6d574553e55` (unchanged on the serial branch):
  - AH = `src/coreclr/System.Private.CoreLib/src/System/Runtime/CompilerServices/AsyncHelpers.CoreCLR.cs`;
  - EC = `src/libraries/System.Private.CoreLib/src/System/Threading/ExecutionContext.cs`;
  - ATMB = `.../CompilerServices/AsyncTaskMethodBuilderT.cs`.

## Review answers

All eight holes are accepted. For H3 the code allows a partial cheap fix: it covers runtime async,
and old-style async remains a documented cost.

| # | verdict | answer and change |
|---|---|---|
| H1 | **accepted** | Runtime async's leaf suspension captures through `RuntimeAsyncAwaitState.CaptureContexts()` (AH:251-263), which reads `_executionContext` directly. `CaptureForSuspension` is reached only from the inlined-frame transitions (AH:1628-1640), and the JIT emits those for every frame but the leaf (`jit/async.cpp:3579`, `i + 1 < numFrames`). O3 now runs in `CaptureContexts` too. That method is called at every runtime-async leaf suspension (the `Suspend*`, `TransparentSuspend` and `AwaitAwaiter*` helpers, AH:373 and on, AHL:33 and on). |
| H2 | **accepted** | A GC never spills a scope with no object: it releases the empty region and leaves the scope `active` (A:7997-8015). So an abandoned empty scope was never spilled, and O4 (recycling spilled scopes only) did not recover it. The first version's "active until a GC folds it, then spilled" was wrong. New rule O4b: an enter that finds an active scope holding no object recycles it without a check. |
| H3 | **accepted; runtime async fixed, old-style documented** | O3 looked only at the thread, so another operation's suspension (a fire-and-forget call `Q()` that suspends) spilled the opener's scope. **Runtime async:** the scope records the current activation (`RuntimeAsyncAwaitState.StackState`, the struct each thunk and dispatch pushes, AH:269-283), and O3 spills only when the suspending activation is the recorded one. A call that is not awaited goes through its Task-returning thunk and runs in a new activation, so its suspension no longer spills. **Old-style:** no cheap equivalent (the suspending box is not the opener's identity at `GetStateMachineBox`). The conflation stays as a documented cost: a fold instead of a reset for the scope of an operation that starts an old-style async call without awaiting it. Correctness is unaffected. |
| H4 | **accepted** | The fold was recorded only at close (A:6889-6896). Under O2 the close often runs elsewhere and does nothing, so async scopes never fed the wrong-hint bound. The spill now calls `arena_note_close (arena, true)` when it folds a region. A spilled scope's later close and an O4 recycle record nothing more. An empty spill records nothing, since it is not a fold. |
| H5 | **accepted** | The cited GC-start code runs with the EE suspended and calls `arena_fold (…, true)`. Outside a GC the spill: holds `more_space_lock_soh` (`arena_lock_heap`); retires the arena quantum (`arena_fix_context`); **releases a single empty region** instead of folding it (the A:7997-8015 rule; no charge, no sparse-fold flag); otherwise calls `arena_fold (arena, false)`, which charges the budget; then `arena_take_back_gen0` and `arena_update_busy`, as `arena_exit_locked` does (A:7023-7051). It starts no GC: the charge moves the next allocation's budget check (section 5). |
| H6 | **accepted** | **Token layout:** high 32 bits the managed thread id (never 0); low 32 bits a separate per-thread counter in `Thread._arenaScopeSeq`, incremented at every successful enter and skipping 0 on wrap. It never restarts at a close, so a stale copy cannot match a later scope. **The active bit lives only in the thread field** `Thread._arenaScopeActive` (a separate `bool`). The `ArenaScope` value holds the token only, and O2 compares tokens, never the bit. |
| H7 | **accepted, documented** | Old-style captures in `GetStateMachineBox` (ATMB:170-180) before `awaiter.OnCompleted`. An awaiter that completes in that window runs the continuation inline with no suspension, but the scope was spilled. The cost is a fold instead of a reset, and only on that race. No cheap fix: the capture must precede the registration. |
| H8 | **accepted** | Corrected: the switch costs nothing **once tier-1 has folded the `static readonly`**. `impImportStaticReadOnlyField` bails when optimization is off (`jit/importer.cpp:4024`) and needs the class initialized. Tier0, ReadyToRun code (CoreLib's precompiled bodies included) and the interpreter pay one static load and one branch per suspension. |

**The review's section 5:**
- **Deadlock:** answered in section 5 below.
- **The `ManagedThreadId` cost:** the id is cached in the token's high half at the first enter on the
  thread.
- **The `Thread` layout:** the two new fields are mirrored in `ThreadBaseObject` (`vm/object.h:1153`)
  and declared to the binder (`vm/corelib.h:904-916`, `DEFINE_FIELD_U`), as `_executionContext` is.
- **Custom third-party `AsyncMethodBuilder`s** that do not call `CaptureForSuspension` are outside the
  hook, and their scopes are not spilled. The thread is then **not** wedged: O4b recycles an empty
  scope, and a GC spills one holding objects. The cost is unrelated allocation into the scope until
  that GC.

**The review's section 3:** every missing test it named is added in section 6.

## The problem today

`ArenaScope` holds only a `bool` (`ArenaScope.CoreCLR.cs:8`), and `Dispose` closes whatever scope the
current thread has open (`arena_exit`, A:6746).

After an `await` that resumed elsewhere:
- **The resuming thread:** the `Dispose` closes its scope, or does nothing.
- **The opener's thread** keeps the scope open:
  - holding objects, it stays `active` until a GC spills it;
  - empty, it stays `active` for ever (A:7997-8015).
- **Meanwhile:**
  - unrelated work on the opener's thread allocates into the scope;
  - every enter there is an inert nested enter (A:6611-6616).

It is safe but wrong. The serial safety argument rests on the escape barrier and on the scan of the
closing thread's stack, not on the scope being the right one.

## 1. Ownership

### Rules

**Identity (H6):**
- **The token:** `(managed thread id << 32) | Thread._arenaScopeSeq`. The counter increments at each
  successful enter and is never 0.
- **`ArenaScope`** holds the token. A nested (inert) enter returns token 0, which never matches.
- **The thread** holds the token of its open scope in `Thread._arenaScope`, and whether that scope
  still allocates in its own regions in `Thread._arenaScopeActive`.
- **Runtime async only (H3):** the thread also holds `Thread._arenaScopeActivation`, the
  `RuntimeAsyncStackState*` current at the enter (null outside any runtime-async activation).

**The rules:**
- **O1, open.** A successful enter sets the three fields. The token's low half is the incremented
  counter.
- **O2, close.** `Dispose(token)`: if the token equals `Thread._arenaScope`, the exit runs (today's
  close: a check and a reset for an active scope; no scan and nothing to reset for a spilled one) and
  the fields are cleared. Otherwise nothing: no QCall.
- **O3, spill at a real suspension.**
  - **Where it runs:**
    - in `RuntimeAsyncAwaitState.CaptureContexts()` (AH:251), the runtime-async leaf, only if
      `_arenaScopeActivation` equals the suspending activation (`StackState`) (H1, H3);
    - in `ExecutionContext.CaptureForSuspension` (EC:86), whatever the activation. That is
      old-style through `GetStateMachineBox` (ATMB:175; also the void, `ValueTask`, pooling and
      iterator builders) and runtime async's inlined frames (AH:1628-1640).
  - **When:** only if `_arenaScopeActive`.
  - **What:** the spill QCall (H5). It releases an empty region or folds, records the fold in the
    wrong-hint history (H4), and leaves the GC state `spilled`. Managed code then clears
    `_arenaScopeActive`.
- **O4, recycle a spilled scope.** An enter that finds the thread's scope spilled closes it (nothing
  to check or reset, nothing recorded) and opens a new one.
- **O4b, recycle an empty active scope (H2).** An enter that finds an active scope holding no object
  closes it without a check and opens a new one.
  - **"No object":** no region; or one region whose allocated mark is its start, while the thread's
    context has handed out nothing from it. In code: the context's allocation pointer is null or at
    the region's start, as `arena_get_close_ranges` reads it (A:6955-6995).
  - **The checker** verifies the predicate with `arena_check_region_objects` (fatal).
  - **The semantic change:** a nested enter inside an outer scope that has not allocated yet now
    replaces the outer scope. The outer's `Dispose` then mismatches and does nothing, and its later
    allocations go to gen0. Today the inner enter is inert instead. Both are safe; this one prefers
    the inner scope.
- **O5, thread exit.** Folds or releases as today (`arena_thread_detach`, A:7288-7365). A spilled
  state is handled there already.

### Which thread allocates into the scope's regions

Only the opener's thread, and only until O3 spills the scope or the opener closes it.

The barrier and the closing thread's scan carry safety, as for every serial scope. The spill adds no
safety argument; it limits how long a scope can collect unrelated allocations.

**Where O3 can miss**, so the scope keeps allocating until a GC spills it:
- an old-style builder that a third party wrote;
- the H7 race does not miss: it spills too early.

In both cases nothing unsafe follows, for the same reason as today.

**Two continuations of one operation** (a `WhenAll` started inside the scope):
- The first real suspension in the opener's activation spills the scope (runtime async), or any old-style
  suspension on that thread does.
- No continuation allocates into it afterwards.
- The single `Dispose` closes it on the opener's thread, or does nothing elsewhere; O4 recycles it
  later.

### Why not an `AsyncLocal` (accepted by the review)

The `ArenaScope` value is a local of the async method, so it already travels with the method's
suspended state. An `AsyncLocal` would add an `ExecutionContext` and map allocation per change. Those
objects are scope objects that escape into `Thread._executionContext` unless diverted. Its only gain
is letting a resumed thread allocate into the scope again, which section 2 shows buys nothing
measured. The `AsyncLocal` form is not pursued.

## 2. Reclaim policy

**Fold at the first real suspension, not D (unchanged).**
- **Measurement 1:** an operation that really suspends escapes through its own completer registration
  (the timer, a thread-pool item, a cancellation registration). 0% of suspending flows could reset, so
  the scope would fold at close anyway.
- **D adds only placement:** folded gen0 regions are already freed whole when empty
  (`plan_phase.cpp:5457-5509`).
- **Measurement 3:** placement plus non-promotion did not beat a larger gen0 budget at equal memory,
  except on workstation GC above about 400 MB.
- **D is reconsidered** only if the F experiment fails and the D proxy wins.

**What the review's corrections change.** The spill of a scope that has not allocated yet releases its
region instead of folding it. So `using (ArenaScope.Open()) { await X; }` costs no region.

## 3. Cost, against today's serial path (about 0.6 µs per scope on one thread)

**A serial scope:**
- **Enter:** the counter increment and three field stores on the current `Thread`, already at hand
  in the wrapper: about 1 to 2 ns.
- **`Dispose`:** one load and compare before today's exit: about 1 ns.
- **Execution context:** no work of any kind.
- **Total:** about +0.4%, within noise.
- **O4b** adds nothing to the serial path: the predicate is read only when the thread already has an
  open scope, which today is the inert nested enter.

**Async code that never opens a scope:**
- **Behind the `static readonly` switch:**
  - nothing once tier-1 has folded it;
  - at Tier0, in ReadyToRun bodies and in the interpreter, one static load and one branch per call
    of `CaptureContexts` or `CaptureForSuspension` (H8).
- **With the feature on:** one load of `Thread._arenaScopeActive` and a branch per call. Both methods
  already hold the `Thread` and read a field of it (AH:253-260, EC:86-97), so the line is in L1.
- **Nothing** on a synchronous completion or on any non-async path.

**An async scope:**

| step | cost |
|---|---|
| enter | as serial |
| first real suspension | one spill QCall: a fold, which replaces the fold its close would have made, or a release if it had not allocated |
| later awaits | the check only |
| `Dispose` on the opener's thread | a spilled close: no scan |
| `Dispose` elsewhere | no QCall |

**New code** (estimate, about 120 lines):

| where | what | lines |
|---|---|--:|
| CoreLib | `ArenaScope`, the token, three `Thread` fields | ~30 |
| CoreLib | the two O3 checks | ~15 |
| VM | `ThreadBaseObject` and binder mirror | ~6 |
| VM and GC | the spill QCall, written as `arena_exit_locked`'s fold branch with the empty release, history, take-back and busy update | ~50 |
| GC | O4 and O4b at enter | ~20 |

## 4. What this takes from the flow code (`t3/arena-flow*`), and what it leaves

**Reused, as ideas only:**
- a CoreLib hook on the async suspension path;
- a `static readonly` switch.

The serial `arena_fold` and `arena_exit_locked` are the code used.

**Deliberately not reused:**
- the flow table and its tokens;
- attach and detach on context changes (`OnFlowChanged`, `OnContextStored`, `Switch`);
- the travelling block;
- shared regions;
- the pending budget and lists;
- arenas decided by marking;
- arenas left in place across collections;
- parking;
- the flow background-GC gate.

None is needed when nothing allocates into a scope after it suspends.

## 5. The spill inside an `await`: locks and collections

The spill runs inside `CaptureContexts` or `CaptureForSuspension`, while user code may hold a lock
(a `Monitor`, a `SemaphoreSlim` held across the `await`).

- **The lock it takes is the allocator's.** It takes `more_space_lock_soh` in cooperative mode, as
  every allocation slow path does. Any `new` inside a user lock already takes it, and the suspension
  path itself allocates (the box, the continuation).
- **No new lock order arises.** The GC never waits on a user lock while holding its own, and the
  spill holds the allocator's lock only for the fold.
- **The spill starts no collection** (H5). `arena_exit_locked`'s pacing (`arena_pace_gen0`) is not
  called. The charge only lowers gen0's remaining budget, and the next allocation's own budget check
  starts the GC, at a point where a GC was already possible.
- **The QCall is no new GC point either.** It switches to cooperative mode and back, and it is called
  from managed code that is already at GC-safe points (the surrounding allocations).
- **Where enters are inert, there is no scope to spill:** inside a no-GC region (`pause_no_gc`) and
  under conservative scanning.

## 6. Tests

Each rule is broken by a Checked hook, and the test fails fatally or by assertion.

| rule | test | how it fails |
|---|---|---|
| O1 | a successful enter stores a fresh token and sets the active bit; a nested enter returns token 0 and leaves the fields unchanged | hook reuses the previous token, or a nested enter writes the fields (assertion on the fields) |
| O2: after a resume on another thread | thread B opens S2 and runs inside it an inline continuation of an async method that opened S1 on A, which then disposes S1. S2 must close only at its own `Dispose`, and reset | hook skips the token compare: S2 closes early (reset counter 0; assertion) |
| O2: stale, foreign, token 0 | dispose twice; dispose a copy on another thread; dispose a nested (token 0) scope | hook: any `Dispose` exits; the open scope closes early (assertion) |
| O2: exactly once after a spill | the opener's thread disposes its spilled scope; the GC state must be `closed` (not left `spilled`), and a second `Dispose` does nothing | assertion on the state counter |
| H6: token reuse | open S1 (token t), close, open S2; a saved copy of S1's `ArenaScope` disposed must not close S2 | hook derives the sequence from the field (restarts at 0): S2 closes early (assertion) |
| O3, runtime async (H1) | a runtime-async method with no inlined callee opens a scope and `await Task.Delay(1)`; bytes allocated into the scope after the suspension must be 0, and the opener's thread must open a new scope next | hook removes the `CaptureContexts` check: unrelated allocations land in the scope, counter > 0 (assertion; fails on the first version of this design) |
| O3, old-style | the same with an old-style method | as above, with the `CaptureForSuspension` check removed |
| O3: not on synchronous completion | `await Task.CompletedTask` and a cached `ValueTask` inside a scope: the scope resets at close | hook spills on every capture: the reset counter is 0 (assertion) |
| O3: only the owner's activation (H3) | runtime async: the opener calls `Q()` without awaiting and Q suspends; the opener's scope must still reset at its close | hook drops the activation compare: the scope folds (assertion) |
| O3: an empty scope (H5) | open a scope, `await` before any allocation, close: no region folded, the gen0 budget not charged, `arena_sparse_fold_p` not set | hook folds the empty region: fold counter +1 and budget charged (assertion) |
| H4: fold accounting | a loop whose every scope suspends and is disposed on another thread: within 16 scopes the thread pauses (counter 74 > 0) | hook skips `arena_note_close` in the spill: counter 74 stays 0 (assertion) |
| O4b: an abandoned empty scope (H2) | a thread-pool work item opens a scope, allocates nothing and never disposes; a later work item on the same thread opens a scope | fatal `ARENA SCOPE WEDGED` in the enter if it is inert while the open scope holds no object |
| O4: a never-disposed spilled scope | an async method opens a scope, awaits, never disposes; the same thread's next enter opens a scope | the same fatal check |
| two continuations | `WhenAll` of two async lambdas started inside the scope, resuming on two threads and touching scope objects; then `Dispose` | no allocation into the scope after the first suspension (counter 0); objects read back after `GC.Collect`; oracle on |
| `SuppressFlow`, `ExecutionContext.Run` | an `await` inside a scope under each | the same as the plain case (the mechanism reads no context) |
| O5 | a thread opens a scope, suspends, exits | folded or released, counted; at the next GC no region is marked arena and on no list (fatal) |
| H7 (documented cost) | an awaiter that completes between the capture and `OnCompleted` | the scope folds; the test asserts it folds, so a later fix shows up as a change |
| serial unchanged | the existing suite | as today |

## 7. The kill measurement

| part | measurement | dropped if |
|---|---|---|
| tokens and fields (O1, O2) | the 1 KB serial loop on one thread | the per-scope cost rises more than 1%; then the token moves into the GC state, and only the compare stays managed |
| the hooks (O3) | the async microbenchmark with no scopes (10-deep runtime-async and old-style chains awaiting `Task.Yield`), feature on against off, at tier-1 | suspensions per second fall by more than 0.5% |
| async scopes beyond correctness | the share of scope bytes that reset in the ASP.NET scoped handlers | under 10%: only the correctness part (tokens, spill, recycle) ships, and nothing further (no execution-context carrier, no D) is built |
