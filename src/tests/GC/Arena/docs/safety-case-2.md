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

I wrote section 1 before reading `safety-case.md`, so the overlap is real. The
differences that matter:

**Claims I derived that their table does not state:**

- **C8, the scan's upper bound.** They cover the lower bound (the call-site SP)
  in C2 but say nothing about `stackBase = Thread::GetCachedStackBase()`
  (`vm/arenaclosecheck.cpp:954-955`, `vm/threads.h:2394`). A stale or lower
  cached base would leave live frames unscanned, so I made it a claim.
- **C9 and C11, the precise walk's stop rule.** Their C2 covers "the walk
  continues while a caller register is in the scope"; I make explicit that the
  walk's only license to stop is `nextHit == hitCount` *plus* none of the six
  caller callee-saved values in the scope (`vm/arenaclosecheck.cpp:420-435`),
  and that a slot reported as an interior pointer passes through
  `PromoteCarefully`, whose "value is in the crawling thread's stack" filter
  (`vm/siginfo.cpp:5146-5156`) cannot drop a scope reference because arena
  regions are never inside a stack. Their C3 argument is about slots being
  dead; it does not mention the filter.
- **C16 as an obligation per retained object, not a list of first uses.** I
  frame it as: every runtime-retained raw pointer must be paired with either a
  GC-scanned location or a handle, and every handle store must have run after
  the object was in the arena. Their B4 is a list of first uses that were
  tried; that cannot establish the claim.
- **C20, the escape byte lifecycle, as its own claim** (their B7): CLEAN is
  set before any object exists in a newly joined region; reset asserts and
  re-sets CLEAN; release/fold set NONE after the region stops being an arena.
- **C21**: the oracle shares the checked code's view of roots and is not
  evidence; I state this as a claim about the method.

**Claims they have that I did not state:**

- **B0**: no scope resets at all unless the EE's startup check found the
  escape-recording barrier installed (`vm/writebarriermanager.cpp:1236-1257`).
  I had this inside C4, but they are right to make "the fallback is fold"
  explicit.
- **B1's JIT elision rule with citations** (`jit/gcinfo.cpp:227-262`,
  `jit/assertionprop.cpp:5453-5590`). My C3 says "every store path"; theirs
  names the only legal elisions (null, frozen constants, provably non-heap
  targets).
- **B2's C++ store list** (`vm/object.cpp:328-342`,
  `vm/comutilnative.cpp:2041-2067`, `vm/threadstatics.cpp:398`,
  `vm/methodtable.cpp:3477-3499`, `vm/loaderallocator.cpp:970-1000,1022-1037`,
  `vm/object.cpp:1519-1537`).
- **B3's dependent-handle secondaries** (`gc/objecthandle.cpp:816-823`,
  `gc/gchandletable.cpp:106`).
- **G2** (cap/spill) and **C7** (the fold-only failure modes) as claims.

**Their "held" verdicts I do not fully believe:**

1. **B2, "every C++ runtime store and bulk copy records the escape".** The
   evidence is a spot read plus a grep for raw `Object**` stores that found
   only the interpreter. Stores of managed references in the VM are written as
   `OBJECTREF*`, `void*`, `TADDR`, `Object*`, through `memcpy`, or through a
   macro; a grep for one spelling cannot close the class. This is the claim my
   `rt-alc-static-set`, `rt-static-bigstruct` and `rt-static-cctor-new` probe.
2. **B4's `rt-cctor-statics` "reset with statics intact (storage is outside
   the arena)".** The test stores `OutsideMarker`, an object allocated outside
   the scope, into the statics (`redteam/AttacksRuntime.cs:86-93, 95-101`). It
   therefore tests that *the static storage* survives a reset, not that a
   *scope object* stored in a static is kept alive. My `rt-static-cctor-new`
   and `rt-static-bigstruct` put a scope object into fresh and pre-existing
   static storage, including a bulk store of a struct with eight references.
3. **M1's `misuse-wrong-thread-exit` reason ("43, the exiting thread's
   closure").** A wrong-thread exit against another thread's open scope should
   be a no-op on the exiting thread, not a fold. The recorded 43 suggests the
   exiting thread had its own closure. My `misuse-two-threads` gives each
   thread its own scope, exits both, and checks the owner's object.
4. **C4 (words above the outermost managed frame) was not attacked.** I run a
   native thread created with `pthread_create` whose first managed frame is an
   `UnmanagedCallersOnly`-style callback; the callback opens and closes a
   scope with a live reference in its own frame (`stack-native-thread`). This
   does not create the adversarial case (native code above holding a raw
   pointer), but it is the closest a program that is sound today can get, and
   it tests the walk's termination on a native-thread stack.
5. **Not attacked by them, attacked here:** a small `GCArenaMaxSize`
   (`close-small-cap-spill`), a thread dying with a scope open
   (`close-thread-dies-open`), thread-static array growth inside a scope
   (`rt-threadstatic-growth`), a collectible ALC static field set inside a
   scope (`rt-alc-static-set`), a `DynamicMethod` that holds the exit and a
   live reference (`rt-dynamic-method-exit`), a POH/LOH destination outside
   the scope (`store-poh-outside`, `store-loh-outside`), a large struct with
   references live across the exit (`stack-struct-return`), and references
   already in a pending call's outgoing argument area when the exit runs
   (`stack-pending-args`).

**Claims of mine I no longer believe after reading their table:**

- None of the code claims. C10's "hits the walk processes and no reported slot
  covers are dead for the code at the return address" is the same rule their
  C3 states, and their longer argument for it (a GC here would not update the
  slot) is the right one.

## 3. Attacks and results

**Setup (RT1).** The two copied runtimes are `80d3d5383c124b5561c31c395b6f310bd5f10978`
(`strings -a .../libcoreclr.so | grep @Commit` on `Core_Root_cRelease` and
`Core_Root_cChecked`). `ArenaEscape.dll` under U X S exits 100 on both: 13 of
13 sub-tests, with `static`, `gen0-object` and `array-copy` folding on 43,
`list-growth` and `same-scope` resetting on 32, and the handle, lock and GC
cases folding on their own counters.

**Program and verdicts.** `redteam2/Rt2.cs` binds `_EnterArenaScopeSized`,
`_ExitArenaScope` and `_GetArenaCounter` by reflection the way
`ArenaWork.cs` does. `redteam2/Attacks.cs` holds one attack per sub-test
(`--list`, `--only <id>`). Each attack snapshots counters 32, 42-51, 52, 53,
58 and 59 around its own scope only (churn scopes are excluded), checks the
object by content immediately and again after eight churn scopes, and reports
HELD (the scope folded), RESETOK (the scope reset and the object is intact
because nothing refers to it) or BROKEN (the scope reset and the object's
contents changed). Exit 100 means nothing broke. The oracle was not used as
evidence.

Run commands (one lock acquisition per config):

```bash
cd <worktree>
MAIN=/home/scot/.t3/worktrees/dotnet-runtime/arena-spike-5a9538b0e66c0b56 \
  src/tests/GC/Arena/redteam2/run.sh release checked nocache cap hv
# one attack:
DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 \
DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 \
  artifacts/arena/Core_Root_cRelease/corerun artifacts/arena/redteam2/Rt2.dll --only <id>
```

**Result: no attack broke safe reset. 15 attack sub-tests (12 Tier 1, 3
Tier 2), on five configurations (Release, Checked,
`GCArenaCheckSiteCache=0`, 4 KB `GCArenaMaxSize`, `HeapVerify=1` on Checked):
75 runs, 0 resets with a live reference.** Every close either folded before
the check (42/43/44/46), folded by the check (47/48), or reset with no
reference (32; not observed in these tests because every victim was kept alive
on purpose). The `nocache` configuration produced exactly the same verdict for
every attack as the cached Release run, so the per-site cache did not change
an outcome in this suite.

Positive control (the setup does detect a break): the first team's two known
Tier 2 breaks, rebuilt from `redteam/*.cs` with the same command, reproduce
under U X S on `Core_Root_cRelease`. `store-cpblk-gen0` prints
`BROKEN store-cpblk-gen0 tier=2 claim=B1 32=1 ... read back Filler` and exits
1; `xthread-stack-read` prints `BROKEN xthread-stack-read tier=2 claim=B6
32=1 ...` and exits 1. So the runtimes, switches and compile line can show a
reset with a surviving reference when one exists; the 75 runs above showing
none is not the setup failing to reset.

| Claim | Enforced at | Attacks (tier) | Result | Residual risk |
|---|---|---|---|---|
| C1 scope holds only small, non-finalizable, non-large objects | `gc/interface.cpp:1490-1541`, `gc/allocation.cpp:7173-7212` | `close-small-cap-spill` (1), `gc-gen0-after-escape` (1) | Held: the cap spill folded on 43; no reset with a live object | The finalizable/large exclusions are the first team's B5 and were not re-attacked |
| C2 close ranges cover every live object | `gc/allocation.cpp:6478-6517` | `stack-struct-return` (1), `stack-pending-args` (1), `rt-threadstatic-growth` (1), `stack-native-thread` (2) | Held: 47/48 on every close with a live reference | None found |
| C3 every store of an arena reference outside its region records an escape | `vm/amd64/jithelpers_fastwritebarriers.S:383-535`; `vm/gchelpers.inl:38-68,142-153`; `vm/gchelpers.cpp:1464-1485` | `rt-static-cctor-new` (1), `rt-static-preexisting` (1), `rt-static-bigstruct` (1), `rt-threadstatic-growth` (1), `rt-alc-static-set` (2), `store-poh-outside` (1), `store-loh-outside` (1), `gc-gen0-after-escape` (1) | Held: all folded on 42/43, including a reflection static store, a bulk store of an eight-reference struct, TLS growth and a POH/LOH destination | The first team's `store-cpblk-gen0` raw-copy class remains open; not repeated |
| C4 no reset unless the escape barrier is installed | `vm/writebarriermanager.cpp:1236-1257`; `gc/allocation.cpp:6388` | none new; every clean close in `ArenaEscape` reset on both runtimes | Held by construction and by the RT1 run | None |
| C5 no escape can appear between the check and the reset | `vm/arenaclosecheck.cpp:45-51`; `gc/allocation.cpp:6382-6389` | `gc-gen0-after-escape` (1), `misuse-two-threads` (1) | Held: 43/46; both thread scopes folded (42=2, 43=2) | No GC-stress race; the first team's C6 covers the race only with a GC loop |
| C6 roots outside the frames are scanned | `vm/gcenv.ee.cpp:359-391` | `rt-threadstatic-growth` (1), `stack-native-thread` (2), `close-thread-dies-open` (1) | Held: TLS growth 42/43, callback 47, detach 43 | Collectible thread statics not separately attacked (their element is a handle) |
| C7 the scan may start at the exit call's frame | `jit/lower.cpp:6788-6913`; `jit/codegencommon.cpp:4944-4947`; `jit/lsrabuild.cpp:1135-1139` | `stack-struct-return` (1), `stack-pending-args` (1), `stack-native-thread` (2), `rt-dynamic-method-exit` (2) | Held: 47/48; the dynamic method folded by the walk | A `localloc` + P/Invoke method could hide only values a GC does not report; those are already outside today's contract |
| C8 the scan's upper bound (`stackBase`) covers every live frame | `vm/arenaclosecheck.cpp:954-955`; `vm/threads.h:2394` | `stack-native-thread` (2) | Held: 47/48 on a native-created thread | Only one stack shape was used; not alternate signal stacks |
| C9 the precise walk reports every slot a GC would | `vm/arenaclosecheck.cpp:413`; `vm/gcenv.ee.common.cpp:198-291` | `stack-struct-return` (1), `stack-pending-args` (1), `rt-dynamic-method-exit` (2) | Held: 47/48 | None found |
| C10 words the walk reports as dead are dead for this RA | `vm/arenaclosecheck.cpp:288-379, 395-418` | `rt-dynamic-method-exit` (2), `stack-struct-return` (1) | Held | JIT tiers beyond `AggressiveOptimization` were not varied (the first team's `site-tier` did) |
| C11 the walk may stop when all hits are covered and no caller register is in scope | `vm/arenaclosecheck.cpp:420-435` | `stack-pending-args` (1), `stack-struct-return` (1) | Held: 47/48 with the references in the caller frame | None found |
| C12 hits above the outermost managed frame are dead | `vm/arenaclosecheck.cpp:897-918` | `stack-native-thread` (2) | Held, but the adversarial native raw pointer was not built | Still plausible-not-proven (shortcut 2) |
| C13 the per-site frame cache is exactly the walk's outcome | `vm/arenaclosecheck.cpp:288-379, 853-868` | every attack; `nocache` configuration comparison | Held: identical verdicts with the cache off; 59 (a fill) in release, cap, and the stack/dynamic tests | A user-inlined exit is not reachable from C#; the general rule is the GC's own liveness invariant |
| C14 back-off only folds | `vm/arenaclosecheck.cpp:967-970, 1039-1054` | implicitly; none of the suite's attack scopes reported 51 | Held | Not directly attacked |
| C15 no GC and no reference change between the check and the close | `vm/arenaclosecheck.cpp:922-1060`; `gc/allocation.cpp:6410-6456` | `gc-gen0-after-escape` (1), `misuse-two-threads` (1) | Held | No GC stress |
| C16 runtime-created objects are remembered through a hooked store or live outside the arena | audit: `vm/typehandle.cpp:325-373`, `vm/loaderallocator.cpp:2428-2469`, `vm/threads.cpp:3168-3228`, `vm/assembly.cpp:1486-1552` | `rt-static-cctor-new` (1), `rt-threadstatic-growth` (1), `rt-alc-static-set` (2), `rt-dynamic-method-exit` (2) | Held: every one folded on 42/43. Bonus: invoking a `DynamicMethod` by reflection inside a scope allocates its `DynamicResolver` and IL `byte[]` in the arena and stores them into a gen0 object; the barrier recorded it and the scope folded | An audit, not a proof; the new `DynamicResolver` path is evidence of coverage, not a closure |
| C17 a reference held only in a callee-saved register across the exit is found | `vm/frames.h:2076-2080`; `jit/lsrabuild.cpp:5052, 5766`; `vm/arenaclosecheck.cpp:329-341, 425-434` | `stack-struct-return` (1), `stack-pending-args` (1) | Held: 47/48 | No MinOpts variant here (the first team's `stack-regs-across-exit-minopts` did) |
| C18 misuse is inert or folds | `gc/allocation.cpp:6090-6095, 6368-6372, 6712-6781`; `vm/arenaclosecheck.cpp:944-950` | `close-thread-dies-open` (1), `misuse-two-threads` (1) | Held: detach folded on 43; both threads' scopes folded on 42/43 | Nested enter and exit-with-nothing-open were not repeated (first team) |
| C19 a GC while a scope is open is safe | `gc/allocation.cpp:7223-7283, 7299-7359`; `gc/mark_phase.cpp:3139-3141`; `gc/relocate_compact.cpp:1534-1536` | `gc-gen0-after-escape` (1), `close-small-cap-spill` (1) | Held: 43/46; cap 43 | gen1/gen2 in-scope were covered by the first team |
| C20 the escape byte lifecycle is safe | `gc/allocation.cpp:6119-6121, 6152-6154, 6675-6680, 6702-6705, 7128-7136` | every fold test, and the reset tests in `ArenaEscape` | Held | Not separately instrumented |
| C21 the oracle is not evidence | method | none | Used as a diagnostic only; no verdict rests on it | n/a |

## 4. The three close-check shortcuts

### 1. The scan starts at the exit call's frame (the `InlinedCallFrame` call-site SP)

**Verdict: proven by the cited code, for the code shape that exists today
(JIT and crossgen-compiled managed code with an inlined P/Invoke).**

- The exit is `GC._ExitArenaScope`, a `LibraryImport(QCall)` method
  (`src/coreclr/System.Private.CoreLib/src/System/GC.CoreCLR.cs:115-116`). The
  tests reach it through a delegate; the top managed frame is the generated
  `_ExitArenaScope` wrapper (`GCArenaCheckLog=4` prints `method=_ExitArenaScope`,
  18 words, no frame register).
- `jit/lower.cpp:6800-6913` stores `m_pCallSiteSP = RSP` in the method's first
  block (the prolog). The comment at `lower.cpp:6806-6808` states SP remains
  constant after the prolog in a method with a P/Invoke; `codegencommon.cpp:4944-4947`
  asserts a frame pointer (`noway_assert(isFramePointerUsed())`) and marks every
  integer callee-saved register modified for a method with a P/Invoke frame.
- `jit/lsrabuild.cpp:1135-1139` inserts `RefTypeKillGCRefs` kills, so the
  method that calls out cannot keep a live GC reference in a callee-saved
  register across the unmanaged call; the caller's values are in the caller's
  frame or in the callee's save slots, both scanned.
- The GC itself starts its stack scan at the same SP when the top frame is an
  active `InlinedCallFrame` (`vm/gcenv.ee.cpp:146-152`), so the check and a GC
  have the same lower bound for this frame.
- Caveat: with `localloc` in the same method the prolog SP is above the
  current SP at the call. The range the check misses then holds the localloc
  buffer and the exit call's own outgoing arguments, neither of which the JIT
  reports as a managed reference. Safe C# cannot put a reference in either;
  `Unsafe` can, and that program is already outside today's GC contract.
- Not covered by this proof: the interpreter (not enabled by default),
  ReadyToRun CoreLib (a different code shape; every run here used IL-only
  CoreLib), and a P/Invoke shape that is not inlined at all. In the last case
  the top managed frame is the IL stub; the cache refuses it (a dynamic
  method), and the JIT rule above applies to its managed caller.

### 2. Words above the outermost managed frame may be ignored

**Verdict: plausible but not proven. The residual risk is bounded to native
code that holds a raw pointer into an arena object, which is already outside
today's GC contract unless something keeps the object alive.**

- The crawl callback never aborts while hits remain
  (`vm/arenaclosecheck.cpp:395-411`), so a walk that reaches `SWA_DONE` has
  visited every managed frame and every explicit `Frame` of the thread, and a
  reported slot that refers into the scope sets `check->hit` and folds
  (`415-418`). The remaining hits are above the outermost managed frame only
  if no such slot was reported (`897-918`).
- Native code above the outermost managed frame can keep a managed object
  alive and up to date only through a `GCFrame` (scanned in step 1,
  `vm/gcenv.ee.cpp:371-376`), a handle (hooked, B3), a pinned slot of a
  managed frame (walked), or the tail-call argument buffer (scanned,
  `vm/gcenv.ee.cpp:385`). All are covered.
- What is not proven is that no native caller holds a raw pointer to an object
  that is immobile for another reason and uses it after the close. Nothing
  enforces that; a native frame holding a bare object pointer is not a root
  under today's GC either, unless the object is kept alive by a handle, and
  the handle store records the escape.
- Empirical attempt: `stack-native-thread` (Tier 2) creates a native thread
  with `pthread_create` and a managed callback; the callback's first managed
  frame opens and closes a scope with a live reference in its own frame and
  uses the reference after the exit. This exercises the walk's termination on
  a native-thread stack (the outer frames are `start_thread`, not managed
  code). Result: see section 3. It cannot plant a raw pointer in those native
  frames, which is the adversarial case the shortcut is really about.

### 3. The per-site frame cache

**Verdict: proven by the cited code for the code shape that exists today; the
general argument also holds for any non-dynamic, non-collectible top frame,
but that shape is not reachable from C# and has not been run.**

- Key: the exit call's return address plus `RBP - call-site SP` when the frame
  has a frame register (`vm/arenaclosecheck.cpp:148-155, 172-176, 857`). In
  today's shape the return address is inside `_ExitArenaScope`, so the bitmap
  always describes the same 18-word frame, whichever caller is above it.
  Callers are deliberately not in the key, so "same site, different caller"
  is not a hazard: the caller cannot be inside the top frame's frame.
- The fill only happens when `sp == scanStart` and `PC == RA`
  (`arenaclosecheck.cpp:298-303`), the frame is not a funclet, does not use
  unwind-target GC reporting, is not a dynamic method, is not collectible
  (`304-314`), its caller SP is aligned and at most `stackBase` (`315-319`),
  all six callee-saved save slots lie inside the frame and are marked live
  (`329-341`), and no reported slot is a register (`345-348`).
- The dead set is "not a slot the GC info reports at this RA, whatever its
  value" and "not a save slot" (`343-344, 350-361`). `SiteFrameClears` only
  clears hits inside the bitmap (`367-379`), and `FillSiteFrame` refuses
  frames larger than 128 words (`350`) and off-stack register slots (`270`).
- Older frames cannot report a slot inside the top frame: a managed frame's
  slots lie in `[sp, callerSp)`, and an older frame's range starts at its own
  SP, above the top frame's caller SP. The only older-frame report that can
  land below its own SP is a callee-saved register save slot, and the fill
  excludes those from the dead set.
- Code at a cached address is immutable: only non-collectible, non-dynamic
  methods are cached, and a new tier or rejit publishes new code at a new
  address (the RA key changes), so the address can never hold other code
  while an entry exists (`309-314`).
- Residual: the dead-word rule is exactly the GC's "liveness at a return
  address is complete and fixed for the code" invariant, which the GC itself
  relies on. If user code ever calls the exit directly in a method with live
  GC references (a non-dynamic, non-collectible method such as a future
  `ArenaScope.Dispose` that the JIT inlines), the cache would become
  load-bearing for arbitrary user frames. The argument still applies, but it
  deserves a fresh review then. `rt-dynamic-method-exit` shows the walk
  covering a dynamic method that holds a live reference across the exit: in
  the Release run the cache filled for the `_ExitArenaScope` wrapper (59), in
  the Checked run it did not fill, and both folded on the walk (47). The
  `nocache` and `release` runs of this suite are the equivalence evidence for
  the current shape.

## 5. Not done

- The adversarial form of shortcut 2 (native code above the outermost managed
  frame holding a raw pointer to an arena object and using it after the
  callback): needs a native library, and it is not sound under today's GC
  unless the object is kept alive by a handle, which the hook would see.
- Explicit `tail.` calls with a reference in the portable tail-call argument
  buffer. C# cannot emit them.
- A user-code shape in which `_ExitArenaScope` is inlined into a
  non-dynamic, non-collectible method with a live reference (needs an IL
  assembly or a CoreLib change); the dynamic-method case is the closest.
- GC stress, JIT stress, ReadyToRun CoreLib, the interpreter, arm64 and
  Windows.
- A close racing with a GC or with another thread's stores under stress; the
  race was exercised only with a gen0 collection inside the scope and with two
  threads' scopes.
- Collectible thread statics across many generic instantiations and an actual
  `AssemblyLoadContext.Unload`; one collectible static field was tested.
- A scope over a cap small enough to need more than 16 regions (the
  too-many-ranges fold is then untested), and a small cap combined with a
  multi-region scope.
- Debugger, profiler, EventPipe and cDAC.

