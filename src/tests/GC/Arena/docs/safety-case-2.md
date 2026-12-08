# Arena safe reset: independent safety case, second red team

This is the second, independent review of `GCArenaSafeReset` (the arena scope
prototype's reset-at-close path). It was derived from the runtime source before
reading the first team's `safety-case.md` or its tests; the differences are in
section 2. Section 1 was committed on its own first (see `git log`).

Shorthand: **U X S** = `DOTNET_GCArenaUnsafeNoBarrier=1`,
`DOTNET_GCArenaReuseAtClose=1`, `DOTNET_GCArenaSafeReset=1`, workstation,
non-concurrent GC, Linux x64.

Kinds of attack, per the brief:

- **Tier 1**: no `unsafe`, no `System.Runtime.CompilerServices.Unsafe`, no
  `Marshal`, no reflection beyond binding the scope API.
- **Tier 2**: uses those, but the program is correct under today's GC (all GC
  references at the close are reachable from a root a GC would scan, or are in
  a slot a GC would report).

A *break* is: under U X S, a close resets the scope (counter 32 advances for
it) while an object allocated in it is still reachable and usable afterwards,
shown by its contents being wrong after later scopes reused the memory, by a
crash, or by `DOTNET_HeapVerify=1` reporting it. The oracle
(`DOTNET_GCArenaVerifyClose`) is not used as evidence of correctness.

## 1. Claims derived from the code (written before reading the first team's)

Each claim is something the reset decision *depends on*. "Enforced" cites the
code that is supposed to make it true. "Doubt" is my prior, from reading only.

### A. What is in the scope, and what the check looks at

**C1. Only small, non-finalizable, non-large objects can be allocated in an
arena region.** Finalizable objects are diverted to the thread's parked gen0
quantum for the duration of the allocation; large objects and pinned-heap
objects take the UOH path; every other small allocation of a thread with an
open scope is served from the scope's regions (or folds/spills).
Enforced: `gc/interface.cpp:1490-1541` (UOH path, `GC_ALLOC_FINALIZE`
diversion), `gc/allocation.cpp:7173-7212` (divert/end divert),
`gc/allocation.cpp:6977-7094` (arena allocation or spill).
Doubt: low, but the divert window (a GC can start during a finalizable
allocation) is delicate.

**C2. At the close, the ranges handed to the check cover every byte of every
object the scope allocated that could still be live.** The active region ends
at the thread's `alloc_ptr`; other regions at `heap_segment_allocated`; empty
regions are omitted; more than 16 ranges or an unparseable context folds.
Enforced: `gc/allocation.cpp:6478-6517` (`arena_get_close_ranges`),
`gc/allocation.cpp:6857-6890` (parked quantum fixed at GC start),
`vm/arenaclosecheck.cpp:935-950` (too many ranges / no active ICF folds).
Doubt: low.

**C3. Every store of a reference to a scope object into a location outside its
region sets that region's sticky escape byte before the close reads it, on
every path a program can reach:** the JIT's `ASSIGN_REF`/`ASSIGN_BYREF`
barrier, the interpreter/VM `ErectWriteBarrier`, bulk copies, every non-null
handle store, and sync-block creation. The byte is only cleared when the
region is released or folded.
Enforced: `vm/amd64/jithelpers_fastwritebarriers.S:383-535`
(`JIT_WriteBarrier_Arena_Region64`), `vm/gchelpers.inl:38-68`
(`ArenaNoteStore`), `vm/gchelpers.inl:142-153` (bulk copy escape loop),
`vm/gchelpers.cpp:1464-1485` (`ErectWriteBarrier`), `gc/handletable.inl:39-61`
(`HndNoteArenaEscape`), `vm/syncblk.cpp:742-745`, `vm/gchelpers.cpp:1340-1362`.
Doubt: **high**. "Every path" is an enumeration argument over a runtime with
hundreds of raw `Object**` stores; a single unhooked persistent store breaks
the mechanism, and safe code can reach runtime-internal caches.

**C4. The escape-recording barrier is actually the installed JIT barrier;
otherwise no scope resets at all.** `arena_safe_reset_covered_p` is set from
the EE at startup and consulted at every close.
Enforced: `vm/writebarriermanager.cpp:1236-1257` (`IsArenaEscapeBarrierInstalled`),
`vm/writebarriermanager.cpp:645-653, 1059-1085` (patched arena constants),
`vm/gcenv.ee.cpp:1202-1226`, `gc/allocation.cpp:5941-5951, 6388`.
Doubt: low for the JIT path; it says nothing about the C++ paths (C3).

**C5. No escape can be recorded between the check's escape test and the
reset.** The closing thread is in cooperative mode and reaches no GC-safe
point; another thread can only store a reference it already holds, and to
obtain one it must have read it from a heap object, static, or handle whose
store already recorded the escape.
Enforced (by argument): `vm/arenaclosecheck.cpp:45-51`,
`gc/allocation.cpp:6478-6491` (escape test), `gc/allocation.cpp:6382-6389`
(re-read before the close).
Doubt: **high** in the form "another thread can only obtain a scope reference
through a recorded store": the first team already reported one unsafe route
(another thread reads the owner's stack). Any other unrecorded route reopens
this race.

**C6. The close check covers every root of the closing thread that a GC would
report outside the stack frames**: explicit `GCFrame`s, all exception trackers
in flight, the tail-call argument buffer, the non-collectible thread-statics
array, and a non-empty `ExternalMemoryHandle` list.
Enforced: `vm/gcenv.ee.cpp:359-391`; the same helpers a GC uses
(`vm/gcenv.ee.cpp:295-351`).
Doubt: medium. It is the GC's own helpers, so it is as complete as the GC's
root scan for that thread; the scope is per thread and the contract is about
the closing thread's roots plus the heap.

### B. The conservative scan

**C7. The scan may start at the exit call's frame because no live GC reference
in the managed frames lies below the `InlinedCallFrame`'s call-site SP.** On
x64 the JIT stores the method's prolog SP in `m_pCallSiteSP` and keeps SP
fixed after the prolog in a method with an inlined P/Invoke (a `localloc`
forces a frame pointer, and then the cache keys on `RBP - SP`); the exit QCall
takes no managed arguments, so the outgoing argument area is empty.
Enforced: `vm/arenaclosecheck.cpp:951-955, 835-839`;
`jit/lower.cpp:6788-6913`; `vm/frames.h:2064-2067, 2103-2111`;
`jit/lsra.cpp` `RefTypeKillGCRefs` (`jit/lsra.cpp:5052, 5766`).
Doubt: medium. "SP fixed after the prolog" is a JIT property that also has to
hold for the *P/Invoke stub* shape a delegate call produces; the call site of
the exit is not the source call site in `Scoped` unless the P/Invoke is
inlined there. If the top managed frame is the P/Invoke's own wrapper, the
claim is easier (a tiny fixed frame), but then the RA and frame cache describe
that wrapper, not the caller.

**C8. The scan covers `[scanStart, stackBase)`, and every live managed frame
of the thread is inside it.** `stackBase` is the thread's cached stack base;
the native frame that performs the QCall is below `scanStart` and holds no
managed reference.
Enforced: `vm/arenaclosecheck.cpp:835-839, 954-955`;
`vm/threads.h:2394` (`GetCachedStackBase`).
Doubt: low on x64 for the main/worker stacks; the two ends are the risks
(`stackBase` for a thread whose cached base is stale, and the outgoing
argument area below SP at the exit call).

**C9. A conservative hit is resolved correctly by the precise walk, which
reports exactly the slots a GC would report at this point** (same
`GcStackCrawlCallBack`, `ALLOW_INVALID_OBJECTS`, `GC_ROOT_SCAN`, funclet
reporting; interior slots included; a register slot reported by the code
manager counts too).
Enforced: `vm/arenaclosecheck.cpp:381-436, 413, 870-896`;
`vm/gcenv.ee.common.cpp:198-291`.
Doubt: medium. `GcStackCrawlCallBack` also promotes an LCG resolver raw local
(`vm/gcenv.ee.common.cpp:301-326`), which the check treats as a hit
(conservative fold); the question is only whether a reported slot can *miss*
a value, which needs a code-manager or GC-info difference.

**C10. Hits that the walk processes and that no reported slot covers are dead
for the code at that return address**: the GC info at a return address is
fixed for the code there, the code never changes under a non-collectible,
non-dynamic method, and an older frame reports no slot inside a younger
frame's frame (only saved callee-saved registers, which are never treated as
dead). A hit between frames or below a walked frame's SP (`uncovered`) folds.
Enforced: `vm/arenaclosecheck.cpp:395-411, 288-364` (fill refuses dynamic and
collectible code, funclet frames, unwind-target reporting, frames that do not
save all six callee-saved registers, off-stack slots, unaligned caller SP).
Doubt: medium-high. This is the per-site cache's whole basis; it assumes the
top frame's dead-word set cannot change for the same RA. New tiers/rejits
publish new code, but an OSR/stack-replacement frame executing old code while
a *new* frame at the same RA is cached is exactly the case worth attacking.

**C11. The walk may stop once all hits have been covered and no callee-saved
register in the current caller context refers into the scope.** Any live
scope reference in an older frame is either a reported slot of that frame
(above every processed hit) or one of the six callee-saved register values in
the caller context.
Enforced: `vm/arenaclosecheck.cpp:420-435, 897-918`;
`jit/lsra.cpp` kills GC refs in callee-saved registers across calls;
`vm/frames.h:2076-2080`.
Doubt: low-medium. The six-register check is only at the frame where the walk
stops; a register value held by a *native* frame between managed frames is
not in a caller context the walk checks (but `uncovered` handles hits between
frames, not register values).

**C12. Words above the outermost managed frame may be ignored when the walk
reached the end of the stack and reported nothing in scope**: a GC here would
not update or keep alive an object referenced only from such a word, so no
code can use it as a reference again without redefining it.
Enforced: `vm/arenaclosecheck.cpp:897-918`.
Doubt: **high**. The premise "no code can use it again" needs every native
frame above the outermost managed frame to either not hold managed references
or report them; native callers of reverse P/Invoke callbacks are the obvious
counterexample to test.

### C. The per-site cache and back-off

**C13. The site frame cache only clears hits on words that no precise walk can
ever report for this site.** The entry is per thread, keyed by the exit call's
return address and (when the frame has a frame register) `RBP - call-site SP`;
it is filled only from the first managed frame when `sp == scanStart` and
`PC == RA`; it records words that are not slots the frame's GC info reports at
that address and not the frame's save slots for the six callee-saved registers;
frames that are funclets, report via an unwind-target override, are dynamic or
collectible, or do not save all six registers never fill it; a hit outside the
bitmap, on a save slot, or in another frame takes the walk.
Enforced: `vm/arenaclosecheck.cpp:288-379, 853-868`;
`DOTNET_GCArenaCheckSiteCache` default on (`vm/arenaclosecheck.cpp:159-170`).
Doubt: medium-high. The argument is careful, but it depends on (i) the RA
naming one immutable piece of code and one frame layout, (ii) the GC info at
the RA being the GC's liveness for the *call in progress* (the RA is the
instruction *after* the call), and (iii) no older frame reporting a slot
inside the top frame except save slots. (iii) is true for stack slots; a
`Frame` object *inside* the top frame's stack area, or a tail-call argument
buffer there, would violate it. Also: the cache is consulted *before* the
walk, so any bug in the fill is unguarded.

**C14. Site back-off only ever folds.** A site with three consecutive folds
skips the check for 2^k closes and folds; a retry (every 2^k-th close) that
folds grows k; a reset ends it. Skipping cannot lead to a reset.
Enforced: `vm/arenaclosecheck.cpp:967-970, 1039-1054`;
`gc/allocation.cpp:6523-6524` (a fold flag means `checked_reset_p == false`).
Doubt: low.

### D. The close itself

**C15. The check and the reset/fold decision happen without a GC in between,
and the reset only happens when the check said reset and no escape byte is
set.** The GC's close re-tests the escape bytes; a GC that folds the scope
meanwhile makes the close a no-op (the scope is spilled/closed).
Enforced: `vm/arenaclosecheck.cpp:922-1060`; `gc/allocation.cpp:6382-6421,
6447-6456, 6561-6596`.
Doubt: low single-threaded; C5 covers the multi-threaded part.

**C16. Objects the runtime creates on the program's behalf inside a scope and
remembers outside it are either allocated outside the arena, stored through a
hooked path (heap, static, handle), or not used as references after the
close.** This is not one mechanism; it is an audit obligation. Every case has
to be argued separately.
Enforced: by audit only. Examples checked so far: `RuntimeType` for a
non-collectible loader is on a frozen segment, and for a collectible loader
the `AllocateObject` result is also put in a `LOADERHANDLE`
(`vm/typehandle.cpp:325-373`, `vm/loaderallocator.cpp:2428-2469`);
`Thread.GetExposedObject` stores the new `Thread` object in a weak handle
(`vm/threads.cpp:3168-3228`); `Assembly.GetExposedObject` uses a
`LOADERHANDLE` (`vm/assembly.cpp:1486-1552`); the non-collectible thread
statics array is a raw field but is scanned by the close check
(`vm/threadstatics.cpp:199-217, 562-577`).
Doubt: **highest of all**. This is where a safe-code break would come from: a
lazy runtime cache that is a raw native field, filled by `AllocateObject`
inside a scope, with no handle and no GC scan.

**C17. A scope reference held across the exit call only in a callee-saved
register is found.** The JIT does not keep GC references in callee-saved
registers across a P/Invoke (they are spilled to the frame, where the scan and
the code manager report them); the walk checks the six callee-saved registers
of every caller context and the cache refuses frames that do not save all six.
Enforced: `vm/frames.h:2076-2080`; `jit/lsra.cpp:5052, 5766`;
`vm/arenaclosecheck.cpp:329-341, 425-434`.
Doubt: low for JIT code; medium for stubs and shared generic code with hidden
context arguments.

**C18. Misuse of the API is inert, not unsound.** Nested enter is ignored;
exit with no open scope is a no-op; exit on another thread closes that
thread's scope (or nothing); a thread dying with a scope open folds it; an
exit whose top frame is not an active `InlinedCallFrame` folds.
Enforced: `gc/allocation.cpp:6090-6095, 6368-6372, 6712-6781`;
`vm/arenaclosecheck.cpp:944-950`.
Doubt: medium: "exit on another thread" leaves the owner's scope open forever
(leak, not UAF) and `arena_thread_detach` folds; but a wrong-thread exit
could also close *someone else's* scope if the exiting thread has its own
open scope, which is just its own scope.

**C19. A GC that runs while a scope is open is safe.** An ephemeral GC leaves
open arena regions in place (encoded gen2) and treats their objects' references
into condemned generations as roots; a blocking gen2 GC folds all open arenas
and spills their scopes; handles to arena objects are rejuvenated.
Enforced: `gc/allocation.cpp:7223-7283, 7299-7359`;
`gc/mark_phase.cpp:3139-3141`; `gc/relocate_compact.cpp:1534-1536`.
Doubt: medium. The interaction with the close check's no-GC window is the
part I care about: the check runs in cooperative mode, but a *blocking gen2
GC* can be started by another thread and fold arenas; that is handled, but a
collection that starts between the check and the GC's close call would be a
hole if it could (it cannot while the closing thread is cooperative).

**C20. The escape byte lifecycle is safe on reuse.** A region handed to a new
scope is marked CLEAN before any object exists in it; a reset asserts and
re-sets CLEAN; a released region is marked NONE; a folded region is marked
NONE after being published as gen0 and counted.
Enforced: `gc/allocation.cpp:6119-6121, 6152-6154, 6675-6680, 6702-6705,
7128-7136`.
Doubt: low, except for orderings with concurrent stores (C5).

**C21. The oracle cannot be used as evidence.** It shares the GC's view of
roots with the code it checks and its silence is not proof. My tests therefore
check object contents after reuse, plus counters, and use the oracle only as a
diagnostic.
Enforced: task statement; `gc/allocation.cpp:6435-6452`.
Doubt: n/a.

## 2. Differences from the first team

*(filled in after reading `safety-case.md`; section 1 was committed before it
was read)*

## 3. Attacks and results

*(one row per claim attacked)*

## 4. The three close-check shortcuts

*(verdicts with file:line)*

## 5. Not done

*(one line each)*
