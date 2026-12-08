# Escape probe (attribution oracle)

`escape-probe/Program.cs`, run on `dotnet-arena` (Release build of `6b2c339f089`) with
`DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1
DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaVerifyClose=3`, under the measurement lock. Exit code 100.
Each case: 10 scopes on the main thread after an unscoped warm-up of every path. A line is one
reference into the closing scope that the oracle found at close (heap slot, handle, or a stack
root of another thread).

| case | what is inside the scope | references found at close (10 scopes) | holders |
|---|---|---:|---|
| empty | `new object()` | 0 | – |
| delay-pending | `Task.Delay(1000)`, not yet fired | 19 | `TimerQueue` list head (10), previous timer's `_prev` (9) |
| delay-done | `Task.Delay(1)`, waited until it completed | 0 | – |
| box-parked | async method awaiting a task that never completes | 11 | the box in the outside task's continuation array (`Object[]`, 8); in the other 2 scopes the list grew inside the scope, so the new array (holding the box) is referenced by the outside `List<object>` (2); a lazily cached static `Predicate<object>` in `Task+<>c` (1, one-off) |
| box-done | async method: `await Task.Delay(1)` then return, waited until complete (resumes on a pool thread) | 0 | – |
| workitem-queued | `UnsafeQueueUserWorkItem(item)`, closed right away | 5 | pool queue `ConcurrentQueueSegment` slot (4), **stack of another thread** in `ThreadPoolWorkQueue.Dispatch` (1) |
| workitem-done | the same, waited until the item ran | 0 | – |
| asynclocal-set | `AsyncLocal` set to a new object, then to null | 0 | – |

Reading: the framework's async building blocks hold references into the request only while the
operation is pending; once it completes, nothing is left. A close while something is pending (or
while a pool thread still has the item in a frame) finds references, and one of them was on
another thread's stack, which the safe-reset close check (closing thread only) would not see.
