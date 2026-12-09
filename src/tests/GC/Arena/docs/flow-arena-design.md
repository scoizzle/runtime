# Flow-scoped arena: design study

One arena per request that follows the request's `ExecutionContext` (EC) across `await`s and
thread hops. Code reading at `6b2c339f089` (branch `t3/arena-safe-reset-escape-merge`). Paths are
relative to the repo root. ASP.NET Core sources are not in this repo, so Kestrel and Hosting
behaviour is stated from the shipped assemblies and their known design; it is marked
**(aspnetcore, not verified here)**. Three kinds of number appear and are kept apart: **measured
here** (this branch: `src/tests/GC/Arena/aspnet/results/`), **measured earlier** (existing
artifacts under `$MAIN/artifacts/arena/`, where `$MAIN` is the arena-spike checkout), **estimate**.

## 1. Hook point: where a request's EC lands on a thread

Every EC install is a write of `Thread._executionContext`. The paths a request's code runs through:

| Path | Where the EC is installed / removed | Notification? |
|---|---|---|
| `await` resume, classic state machine | `AsyncStateMachineBox.MoveNext` (`AsyncTaskMethodBuilderT.cs:488-540`) calls `ExecutionContext.RunInternal` (`:529`) or `RunFromThreadPoolDispatchLoop` (`:533`); both go through `RestoreChangedContextToThread` (`ExecutionContext.cs:190,216,275,302,329-342`) | yes |
| first `await` of a classic method returns to its caller | `AsyncMethodBuilderCore.Start` restores the caller's EC in its `finally` (`AsyncMethodBuilderCore.cs:36-52`) | yes |
| runtime-async methods (Kestrel, Hosting, Routing, RDF; see below) | resume: `RestoreExecutionContext` → `RestoreChangedContextToThread` (`AsyncHelpers.CoreCLR.cs:982-984,1105-1107,1401-1406`); suspend/unwind: **direct writes** (`:780-783`, `:1446-1460`, `:1705`, `:1771`) | resume yes, suspend **no** (by design, `:1442-1445`) |
| thread-pool dispatch | the loop starts clean (`ThreadPoolWorkQueue.cs:943`) and resets after each item (`:1015`, `ExecutionContext.cs:346-362`); `QueueUserWorkItemCallback` installs with a direct write (`ExecutionContext.cs:309-327`, from `ThreadPoolWorkQueue.cs:1212,1239`) | reset yes, `RunForThreadPoolUnsafe` only via `OnValuesChanged` |
| box whose flow was suppressed | `Context == DefaultFlowSuppressed` → `StateMachine.MoveNext()` with whatever EC the thread has (`AsyncTaskMethodBuilderT.cs:519-523`) | none |
| `ConfigureAwait(false)` | changes only SynchronizationContext/TaskScheduler capture; the box still captured the EC (`AsyncTaskMethodBuilderT.cs:175`) and restores it on resume | as above |
| `UnsafeQueueUserWorkItem`, `SuppressFlow` | no EC captured (`QueueUserWorkItemCallbackDefaultContext`, `ThreadPoolWorkQueue.cs:1243,1271`; `ExecutionContext.cs:113-137`) | – |
| socket readiness (epoll) | `PollThread.HandleAndDispatchEvents` queues `PollIOEvent` with `UnsafeQueueUserWorkItem` (`PollThread.cs:241-291`, `:287`, `:374-387`), or completes inline on the poll thread (`:257-259`); the awaiting method's own box/continuation restores its EC | – |
| timers (`Task.Delay`) | `DelayPromise` makes its `TimerQueueTimer` with `flowExecutionContext: false` (`Task.cs:5642`); fired on a pool thread (`Timer.cs:268`, `:334`); the completed promise resumes the awaiting box, which installs the EC | – |
| Kestrel | connections run as `IThreadPoolWorkItem`s queued without EC; pipe continuations go through `PipeScheduler.ThreadPool` (`UnsafeQueueUserWorkItem`) **(aspnetcore, not verified here)**; the app's frames resume through their own boxes | – |

**Measured here:** Kestrel.Core has 83 runtime-async methods, Hosting 15, Http.Extensions 41,
Routing 12, CoreLib 101 (`MethodImplAttributes` 0x2000 in the 12.0.0-alpha.1.26557.102 shared
framework); the app (`Server.dll`) is compiled with classic state machines (3 types). So a
request's flow mixes both kinds, and an `AsyncLocal` change-notification hook (the only managed
hook today) misses the runtime-async suspend paths.

**Can the allocation context be swapped there, and back at yield?** Yes, if every write of
`Thread._executionContext` goes through one helper that compares an arena slot of the old and new
EC and swaps only when they differ (a pointer compare on the hot path). That needs:

- an `ExecutionContext` field (not an `AsyncLocal` lookup) holding a GC-side arena handle, copied by
  `ShallowClone`/`SetLocalValue` so EC objects derived inside the request keep it;
- the ~10 direct writes listed above routed through the helper (CoreLib only);
- an FCall (not a QCall) that does the swap in cooperative mode.

**What a swap costs.** The thread's allocation state is `ee_alloc_context` (`gcheaputilities.h:22-50`:
`m_CombinedLimit` + `gc_alloc_context`), and `gc_alloc_context` (`gcinterface.h:225-234`) is
`alloc_ptr`, `alloc_limit`, `alloc_bytes`, `alloc_bytes_uoh`, `gc_reserved_1` (the arena state,
`gcpriv.h:1617-1622`), `gc_reserved_2`, `alloc_count`. Today's enter parks the gen0 quantum in
`arena_state::saved_alloc_ptr/limit` and hands the arena quantum to the context
(`allocation.cpp:6183-6198`, `:6105-6133`); exit does the reverse. A flow swap does the same
without opening or closing: retire nothing, exchange two pointer pairs, set `gc_reserved_1` and
`arena_state::owner` (`gcpriv.h:1648`), recompute `m_CombinedLimit`. `alloc_bytes` must stay
per-thread (it feeds `GetAllocatedBytesForCurrentThread`), so the arena keeps its own byte count.
**Estimate:** 10–20 ns per swap as an FCall; today's QCall + `GCX_COOP` enter
(`comutilnative.cpp:724-744`) is several times that. A `/work` request swaps about 4–8 times
(enter, detach at the first suspension, attach on the timer's pool thread, detach at return, plus
runtime-async frames): under 0.2 µs per request.

**Request code that runs without the request's EC** allocates in gen0: timer firing and promise
completion (`Timer.cs:181-334`), poll-thread inline completions, pipe and socket callbacks, Kestrel's
response flush, anything under `SuppressFlow`/`UnsafeQueueUserWorkItem`, and continuations of a box
created under suppressed flow. That is safe (gen0 objects pointing into an open arena are ordinary
escapes, see §3), it only lowers coverage. The reverse is the dangerous case and the reason the
hook must be the EC and not the thread: an inline continuation of request B that runs on request
A's thread would, with a thread-scoped arena, allocate B's objects into A's arena. With the EC hook
B's box installs B's EC and its arena.

## 2. Parked arenas during a GC

**Today** every arena state is on `arena_open_list` (`gcpriv.h:1623-1625`). At GC start
`arena_on_gc_start` (`allocation.cpp:7195-7256`, called from `collect.cpp:812,965`) frees idle cached
regions, folds escaped scopes and, on a blocking gen2, folds every open scope. An ephemeral GC leaves
the other open scopes in place: their regions are encoded gen2, nothing in them is marked, moved or
freed, and `arena_walk_objects` (`:7271-7330`) walks **every object of every open scope** as a root
source for references into the condemned generations, once in mark (`mark_phase.cpp:3139-3141`)
and once in relocate (`relocate_compact.cpp:1534-1536`); handles must be rejuvenated
(`allocation.cpp:7261`). A parked flow arena (attached to no thread) is exactly such an open scope;
nothing new is needed for correctness, but the walk is linear in the parked bytes, every gen0 GC.

**ArenaBench S3** (256 threads, 100 KB per iteration, `Thread.Sleep(10)` inside the scope,
`ArenaBench.cs:143-146`, `run-bench.sh:81-110`) keeps 256 scopes open across collections. **Measured
earlier** (`$MAIN/artifacts/arena/bench-f/table.md`, workstation non-concurrent, 3 reps):

| S3 | gen0 GCs | gen1 GCs | walked per GC | pause p50 | total pause | elapsed |
|---|---:|---:|---:|---:|---:|---:|
| scopes off | 1 | 93 | – (21.8 MB promoted per GC) | 47.2 ms | 4.06 s | 14.6 s |
| scopes on | 841 | 0 | 21.3 MB (17.9 GB / 841) | 12.5 ms | 11.37 s | 35.5 s |

Walking costs about 0.6 ms/MB against about 2 ms/MB to copy and promote, but scopes on ran 9× as
many GCs: with the survivors hidden in arenas the gen0 budget no longer grows, and every GC walks all
parked bytes again. Net: 2.8× the total pause.

**256 parked arenas of 10–150 KB** = 2.5–38 MB walked per gen0 GC, about 1.5–23 ms at 0.6 ms/MB
(**estimate** scaled from the row above). The `/work` request allocates about 7.5 KB
(**measured here**, configuration F), so 256 parked arenas hold about 1.9 MB: about 1 ms of walk per
gen0 GC, against the promotion it avoids (F at 256: 0.84 MB promoted per ephemeral GC, 3.1 ms p50
pause; §6). Yes: S3 sleeps inside the scope, so all 256 scopes are open at every GC (c9 = every GC).

## 3. Escapes across `await` for one `/work` request

Stores of request-allocated references into objects that outlive the request, with the arena entered
by a middleware after Kestrel has parsed the request and Hosting created the context:

| # | Store | Cleared by request end? | Evidence |
|---|---|---|---|
| 1 | `TimerQueueTimer` linked into the timer list: list head and the neighbour's `_prev` | yes, unlinked when it fires (`Timer.cs:385-410`) | **measured here**: 2 references per pending timer, 0 after it fired |
| 2 | the timer's own `_next`/`_prev` to other requests' timers (arena → other arena) | **no**: a fired timer keeps its stale links (`Timer.cs:413-416` comment) | code reading; harmless once the timer is garbage, fatal to a slot re-check |
| 3 | the state machine box as a continuation of an outside task/promise | yes once it resumes | **measured here**: 1 per parked box, 0 after completion |
| 4 | the box or work item in a pool queue slot (`ConcurrentQueueSegment` slot, work-stealing array) | yes, slots are cleared on dequeue (`ConcurrentQueueSegment.cs:147-149`, `ThreadPoolWorkQueue.cs:295,315,360`) | **measured here**: 1 per queued item, 0 after it ran; once seen on **another thread's stack** (`Dispatch`) at close |
| 5 | `Thread._executionContext` = an EC allocated in the request (any `AsyncLocal` set inside it: `Activity.Current`, `IHttpContextAccessor`) | yes, reset by the dispatch loop / the method boundary (`ExecutionContext.cs:346-362`) | **measured here**: 0 left after set-and-clear |
| 6 | logger queues (console/OTel processors) | no, until the background writer drains | app uses a discarding logger: 0 here |
| 7 | DI scope: `RequestServicesFeature`, its scope and resolved services stored in the pooled `DefaultHttpContext`'s feature cache; dispose registration | yes, `Uninitialize`/feature reset **(aspnetcore, not verified here)** | – |
| 8 | Kestrel's pooled `HttpProtocol`: route values, `Items`, `TraceIdentifier`, response header values, `OnStarting`/`OnCompleted` lists | reset per request; request **header** strings are kept for reuse, but they are parsed before the arena opens **(aspnetcore, not verified here)** | – |
| 9 | the request's top-level `Task` awaited by Hosting/Kestrel frames allocated outside the arena | **no**: the caller still holds it when the middleware closes the arena | code reading (§6 boundary) |
| 10 | first-use caches (`FormattedLogValues` formatter cache, `JsonTypeInfo`, small-number strings, Regex) | no, permanent | **measured here**: configuration D crashes on one (string corruption in `JsonBody`) |

So: the framework's async building blocks leave **nothing** behind once the flow completes
(measured: `delay-done`, `box-done`, `workitem-done`, `asynclocal-set` all 0 references at close,
`aspnet/results/escape-probe.md`). What remains at close is 9 (fixable at the boundary), 2
(stale links from dead objects), 6 (persistent, real escapes) and 10 (one-off).

**Slot-list re-check at close.** Record each escaping slot address in the barrier's escape path;
at close check that none still points into the arena. **Estimate** per `/work` request: 4–8 slots
recorded (2 timer links, 1–2 queue slots, 1–2 continuation slots, 0–3 Kestrel/DI feature fields), of
which 1–3 are stale-but-dead at close (item 2, dead continuation objects). It fails on three counts:

1. **Dead referrers.** A slot in a garbage object (a fired timer's `_next`, a completed outer
   continuation) still points into the arena; the re-check cannot tell dead from live and folds.
   With 256 concurrent timers in one short list, item 2 alone marks most arenas.
2. **Moved slots.** Any GC between the store and the close may compact the referrer, so the
   recorded address is stale; the list must be relocated by the GC or dropped (fold).
3. **Other threads' stacks.** A pool thread can still hold the reference in a frame (seen once in
   the probe); the close check (`vm/arenaclosecheck.cpp:1-40`) scans only the closing thread.

The probe cannot open one scope across an `await` (scopes are per thread), so per-request slot
counts for the real flow need the spike: count barrier escape-path hits per flow arena (one new
counter next to 43) and run `GCArenaVerifyClose=3` at flow close to list what is left.

## 4. Reclaim at the next GC instead of at close

At close the arena cannot be reset immediately: other threads may hold stale references (item 4,
§3) and dead objects may still point in (item 2). The next GC scans every stack and, through the
cards the escape barrier sets (`vm/amd64/jithelpers_fastwritebarriers.S:372-383`), every older referrer. So:

- **Close = retire.** The arena leaves its EC, is marked "closed, pending", keeps its regions, and
  is no longer walked as a root (it is closed: nothing in it needs to keep outside objects alive).
- **At the next GC** (`arena_on_gc_start`), pending regions are condemned as gen0 for marking only.
  After mark, a pending region with no marked object is reset and reused (no plan, no copy); one with
  marked objects is folded into gen0 (its survivors are handled by the normal plan), which is what
  fold already does today (`allocation.cpp:7075`).
- This **replaces** the escape byte at close and the closing-thread check: the GC's mark is the
  exact answer, dead referrers do not count, other threads' stacks are covered. The barrier is still
  needed for its card marks (old → arena references must be found by an ephemeral GC). The existing
  safe-reset path stays for synchronous scopes, where the closing thread's stack is the only one
  that can hold a reference and an immediate reset is the win.
- Cost: pending regions are held until the next GC (memory ≈ in-flight requests × arena size, about
  the gen0 budget), and the GC marks through them like gen0. With no survivors the cost per region
  is a mark-bit check. Pending bytes must not be charged to the gen0 budget, or the GC count rises.

## 5. Fan-out and limits

- **`Task.WhenAll` inside a request.** Two continuations of one flow can run at once on two threads.
  An arena has one owner context (`gcpriv.h:1648`); a second thread that installs the same EC while
  the arena is attached elsewhere must allocate in gen0 (no swap). Its gen0 objects pointing into the
  arena are escapes; with GC-time reclaim (§4) they cost nothing unless they are live at the next GC.
  Supporting two owners needs per-thread blocks carved from a shared region list under
  `more_space_lock_soh`: out of scope for a spike.
- **Server GC.** `ARENA_SCOPES` is only defined without `MULTIPLE_HEAPS` (`gcpriv.h:165-170`), and
  `gc_reserved_1` is the heap pointer there. Configuration E (server GC) is what ASP.NET deployments
  run, so a production flow arena needs a server GC design (per-heap open lists, heap balancing of
  arena regions). The spike stays on workstation non-concurrent GC (concurrent GC is forced off
  whenever the prototype is enabled, `init.cpp:822-828`).
- **Finalizers.** Finalizable objects are already diverted to gen0 (`allocation.cpp:7140-7161`); the
  finalizer thread has no request EC. Nothing new.
- **Requests that never finish** keep a parked arena that is walked at every gen0 GC (§2). Needs a
  GC-count limit: after N GCs parked (say 4), fold the arena (spill) and detach it from its EC.
- **Size cap.** `GCArenaMaxSize` (64 MB, `gcconfig.h:154`) bounds one arena; flow arenas also need a
  cap on total parked bytes (fold the oldest beyond it) so the walk in §2 stays bounded.
- **Continuation after close.** A fire-and-forget task started in the request keeps the request EC
  after close; its later installs must see "closed" and allocate in gen0.

## 6. Verdict

**Measured here** (`aspnet/results/matrix.md`; workstation non-concurrent, server on 8 cores,
client on 4; median of 3 runs). This is the best case for any arena: synchronous handlers, a scope
closed on the opening thread, 100% of scopes reset, no escapes, and V2 counters 52/53 = 0:

| | /json 64 | /json 256 | /sync 64 | /sync 256 |
|---|---|---|---|---|
| req/s, B → C | +0.6% | −1.9% | +3.6% | −1.9% |
| client p99, B → C | +0.1% | −3.4% | −6.2% | −2.1% |
| GC pause share of wall, B → C | 9.1 → 2.2% | 16.3 → 3.9% | 10.8 → 2.9% | 20.2 → 4.7% |
| server CPU per request, B → C | +7.6% | +13.1% | +7.4% | +15.1% |
| close check per close (counter 54) | 4.6 µs | 4.5 µs | 5.0 µs | 5.0 µs |

Scopes cut gen0 collections and pause share by 4×, and p99 by a third at concurrency 8, but
throughput and p99 at 64/256 do not move: the time saved in GC is spent again in the close check
and the enter/exit QCalls (+7–15% CPU per request), and neither server (5–5.6 of 8 cores) nor client
is saturated. Server GC (E, stock, no contract) already reaches the same 4–5% pause share and the
same throughput. Unsafe reuse (D) crashes in every cell on framework caches (`ArrayPool<char>`
return in `DefaultInterpolatedStringHandler`, corrupted strings in `String.Concat`).

**Baseline for `/work`, configuration F** (arena build, switches off): 64 → 15,804 req/s, p99
6.63 ms, pause share 2.8%, 209 gen1 GCs in 20 s; 256 → 46,656 req/s, p99 12.11 ms, pause share
8.2%, 433 gen1 GCs, 0.84 MB promoted per ephemeral GC, about 7.5 KB allocated and 88% thread hops
per request.

**Cost components of a flow arena on `/work` at 256**

| component | value | kind |
|---|---|---|
| GC work it can remove | ≤ 8.2% of wall (F pause share), mostly gen1 promotion of in-flight state | measured here |
| close-time check on a synchronous scope | 4.5–5 µs per close, +7–15% CPU per request | measured here |
| walk of parked arenas per gen0 GC | 0.6 ms/MB; 142–256 in flight × 7.5 KB = 1.1–1.9 MB → 0.6–1.2 ms per GC (F's p50 pause is 3.1 ms) | rate measured earlier (ArenaBench S3), size estimate |
| GC count when survivors are hidden in arenas | 9× more gen0 GCs in ArenaBench S3, 2.8× the total pause | measured earlier |
| EC swap | 10–20 ns × 4–8 per request | estimate |
| references left at close by completed async building blocks | 0 | measured here (probe) |
| references left while pending, incl. other threads' stacks | 1–2 per timer, box or queued item | measured here (probe) |
| deferred reclaim at the next GC (§4) | new GC phase; pending bytes held until the next GC | estimate, not built |

**Verdict: no-go for a spike on `/work` now.** The synchronous measurement is the upper bound
for what an arena buys on these requests, and it buys nothing in throughput or p99 at 64/256
because the safe-reset machinery costs as much CPU as the GC it saves. A flow arena adds to that
cost (EC hook on every install, parked-arena walk at every gen0 GC, deferred reclaim) to win back
at most the 8% pause share F shows, and only on workstation GC, while deployments run server GC
(E), which gets most of that pause share back with no contract. The escape picture is better than
expected (completed flows leave nothing), so the blocker is cost, not correctness.

**Reopen when** (both): the close check is under 1 µs and C beats B by ≥ 5% req/s or ≥ 10% p99 at
64 or 256 on a server-saturated setup (more client cores or a second machine); and server GC
support for arenas is planned.

**Spike plan if reopened**

- Allowed files: `src/libraries/System.Private.CoreLib/src/System/Threading/{ExecutionContext.cs,Thread.cs,ThreadPoolWorkQueue.cs}`,
  `src/coreclr/System.Private.CoreLib/src/System/Runtime/CompilerServices/AsyncHelpers.CoreCLR.cs`,
  `src/coreclr/System.Private.CoreLib/src/System/GC.CoreCLR.cs`, `src/coreclr/vm/{comutilnative.cpp,comutilnative.h,ecalllist.h}`,
  `src/coreclr/gc/{allocation.cpp,gcpriv.h,gcinterface.h,gc.cpp,gcconfig.h,collect.cpp,mark_phase.cpp}`,
  `src/tests/GC/Arena/aspnet/**` (a flow-arena middleware outermost in the pipeline and a `/work-flow`
  endpoint), `src/tests/GC/Arena/ArenaFlow.cs`.
- Shape: an `ExecutionContext` field for the arena handle; one helper for every
  `Thread._executionContext` write (§1 table) that swaps through an FCall; arena states that can be
  parked (owner = null) and closed-pending; reclaim of pending regions at the next GC from mark bits
  (§4); fold after 4 parked GCs and above a total parked-bytes cap; second thread on the same flow
  allocates in gen0. The middleware creates the request's top-level `Task` outside the arena (§3,
  item 9).
- Switches: `DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1
  DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1` (barrier and cards) plus a new
  `DOTNET_GCArenaFlow=1`; `DOTNET_GCArenaVerifyClose=2` for the safety run.
- Acceptance against F (same pinning, 10 s warm-up, 20 s, 3 reps, concurrency 64 and 256):
  1. switch off: req/s and p99 within ±3% of F;
  2. safety run with V2 at 64: counters 52 and 53 are 0, no crash;
  3. at least 80% of flow arenas reclaimed without fold;
  4. at 256: gen1 GCs ≤ 216 (half of F's 433), pause share ≤ 4%, p99 ≤ 12.11 ms, server CPU per
     request ≤ F's 92 µs, peak RSS ≤ F's 194 MB + 25%; at 64: p99 ≤ 6.63 ms;
  5. req/s at 256 ≥ 48,990 (F + 5%), reported with server and client core use so a client limit
     is visible.

## Addendum (2026-12-08): fan-out shares the arena

Direction set after this study: when two continuations of one flow run at the same time, **both
threads allocate in the flow's arena**; the second does not fall back to gen0. §5 named this
("per-thread blocks carved from a shared region list") and left it out of the spike only for size.

- **Why it is the better rule.** With the fallback, the second thread's gen0 objects that point at
  the request's arena objects are escapes of that arena, so the requests that fan out, which are
  the ones doing the most work, are the ones most likely to lose the arena. With a shared arena
  those references stay inside it.
- **Why it fits the GC.** This is how a generation already works: many threads, each with its own
  allocation context (a block it bumps through without a lock), refilled from shared regions under
  a lock. Server GC support (built since this study) already gives an arena an owning heap and
  takes that heap's lock on the arena's slow path.
- **What it needs.** (1) An attach count per arena instead of one owner: attach when a thread
  installs the flow's `ExecutionContext`, detach when it removes it. (2) The flow's current block
  travels with the flow, so the usual single thread resumes where the last one stopped; only a
  thread that attaches while another is attached takes a fresh block. Otherwise every resume
  abandons most of a block (requests here allocate about 7.5 KB over 4 to 8 resumes). (3) Reclaim
  when no thread is attached and the flow has closed, decided at the next GC from its marking (§4),
  where every thread's allocation context is retired anyway. A reset at close cannot be made safe
  with a second thread mid-allocation without stopping it. (4) A thread that attaches after the
  flow has closed allocates in gen0, as in §5.
- **Overflow** (decided the same day): every attached thread takes its blocks from the arena as a
  thread in a synchronous scope does; when the arena's region is used up it takes another, and when
  the arena reaches its size cap the flow continues in a further arena. It does not fall back to
  gen0 while the flow is open.
- **Scope of the proposal** (decided the same day): the async scope is part of the core proposal,
  not a follow-up. Task brief: build and prove it on `t3/arena-flow`.
- **Arenas left out of ephemeral GCs** (decided the same day): open and parked arenas are to be
  scanned through cards, as gen2 is, instead of object by object at every ephemeral GC (§2). The
  arena barrier already sets a card when a younger reference is stored into an arena object,
  because an arena reads as gen2 to its generation compare. The risk is a path that skips the
  barrier because a new object is assumed to be gen0; the full walk is kept as a Checked-build
  cross-check.
- **Open.** An arena whose threads are homed on different server GC heaps; a cap on threads per
  arena.
