# Flow-scoped arena: design study

One arena per request that follows the request's `ExecutionContext` (EC) across `await`s and
thread hops. Code reading at `6b2c339f089` (branch `t3/arena-safe-reset-escape-merge`). Paths are
relative to the repo root. ASP.NET Core sources are not in this repo, so Kestrel and Hosting
behaviour is stated from the shipped assemblies and their known design; it is marked
**(aspnetcore, not verified here)**. Three kinds of number appear and are kept apart: **measured
here** (this branch: `src/tests/GC/Arena/aspnet/results/`), **measured earlier** (existing
artifacts, path given), **estimate**.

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
(**estimate** scaled from the row above). The `/work` request allocates about 6.5 KB
(`flow-measure` results), so 256 parked arenas hold about 1.7 MB: about 1 ms of walk per gen0 GC,
against the promotion cost it avoids (§6).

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

VERDICT_PLACEHOLDER
