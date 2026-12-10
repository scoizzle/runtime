// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Flow arena test (experimental GC prototype, DOTNET_GCArenaFlow with the safe
// reset switches): an arena that follows a logical operation's
// ExecutionContext across await and thread hops (System.Runtime.ArenaFlowScope),
// reclaimed at the next GC from its marking.
//
// Every case runs async code inside one or more flows, leaves objects with
// known contents somewhere that outlives the flow (the returned value,
// statics, caches, AsyncLocal, a queue consumed later, handles, a
// ConditionalWeakTable, an exception, a closure, a cancellation callback, a
// pending timer, a task still running), closes the flow, then runs churn
// (other flows that allocate and close, and GCs, so that wrongly released
// memory is reused and overwritten) and checks every surviving object's
// contents. Counters show that the threads really attached (and at the same
// time for fan-out) and that the arena was used.
//
// Run plain, with the oracle (DOTNET_GCArenaVerifyClose=1 or 2: any reachable
// object in a region about to be released is ARENA SAFE RESET MISS) and with
// poison mode (DOTNET_GCArenaPoisonReset=1 or 2: a use of a released region
// faults with ARENA USE AFTER RESET). Exit code 100 is a pass.
//
// --violate <kind> (Checked runtime, DOTNET_GCArenaFlowForceRelease=1, a
// switch compiled only into Checked builds): the GC releases every retired
// region whatever its marking, and the case keeps an object of the flow alive
// the way <kind> says. The oracle must report ARENA SAFE RESET MISS (mode 1
// aborts; mode 2 counts it in counter 53, folds the region and the case
// prints FOLDED and exits 100) and poison mode must report ARENA USE AFTER
// RESET. Kind old-nobarrier needs no forced release (any runtime): the store
// skips the write barrier, so the region has nothing marked, and in counting
// mode the oracle must keep the region and its objects (FOLDED, exit 100).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// A finalizable object larger than any gen0 quantum (review D1).
internal unsafe struct Fixed9K
{
    public fixed byte Bytes[9000];
}

internal sealed class Finalizable9K
{
    public Fixed9K Data;
    ~Finalizable9K() { }
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

// Known contents: a chain of nodes, each with an array, a string and a back
// reference, all derived from (id, n).
internal sealed class Payload
{
    public long Id;
    public long[] Data;
    public string Text;
    public Payload Next;
    public object Back;
    // Links set by the cases (Back must stay the node's own array).
    public object Extra;

    public static Payload Make(long id, int n)
    {
        Payload head = null;
        for (int k = 2; k >= 0; k--)
        {
            var p = new Payload { Id = id * 10 + k, Data = new long[n], Text = "p" + (id * 10 + k).ToString(), Next = head };
            for (int i = 0; i < n; i++)
            {
                p.Data[i] = p.Id * 1000003 + i;
            }
            p.Back = p.Data;
            head = p;
        }
        return head;
    }

    public static void Check(Payload head, long id, int n, string where)
    {
        Payload p = head;
        for (int k = 0; k < 3; k++)
        {
            if (p == null)
            {
                throw new TestFailure(where + ": chain too short at " + k);
            }
            long expect = id * 10 + k;
            if (p.Id != expect || p.Text != "p" + expect.ToString() || p.Data == null || p.Data.Length != n || !ReferenceEquals(p.Back, p.Data))
            {
                throw new TestFailure(where + ": node " + k + " corrupted (id " + p.Id + ", expected " + expect + ")");
            }
            for (int i = 0; i < n; i++)
            {
                if (p.Data[i] != expect * 1000003 + i)
                {
                    throw new TestFailure(where + ": node " + k + " data[" + i + "] corrupted");
                }
            }
            p = p.Next;
        }
        if (p != null)
        {
            throw new TestFailure(where + ": chain too long");
        }
    }
}

// A chain whose every node has a leaf on each side of the next link: marking
// leaves one leaf pending per node whatever order the GC pushes children, so a
// long chain overflows the mark stack.
internal sealed class Comb
{
    public Leaf A;
    public Comb Next;
    public Leaf B;
    public long Id;
    // More references than a small mark stack has room for: marking it
    // overflows (the room check in mark_object_simple1).
    public Leaf[] Wide;
}

internal sealed class Leaf
{
    public long Value;
    // A reference field (null): the GC pushes only children that contain
    // references, so the leaves pile up on the mark stack.
    public object Ref;
}

internal sealed class PayloadException : Exception
{
    public Payload Payload;
    public PayloadException(Payload p) : base("payload") { Payload = p; }
}

// Runs every posted callback on one dedicated thread.
internal sealed class SingleThreadContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback, object)> _queue = new BlockingCollection<(SendOrPostCallback, object)>();
    private readonly Thread _thread;
    public int Posted;

    public SingleThreadContext()
    {
        _thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (d, state) in _queue.GetConsumingEnumerable())
            {
                d(state);
            }
        }) { IsBackground = true, Name = "SingleThreadContext" };
        _thread.Start();
    }

    public override void Post(SendOrPostCallback d, object state)
    {
        Interlocked.Increment(ref Posted);
        _queue.Add((d, state));
    }

    public void Dispose() => _queue.CompleteAdding();
}

// An awaiter that completes from the thread pool (UnsafeOnCompleted queues the
// continuation without the context; the async machinery restores it).
internal readonly struct PoolHop : ICriticalNotifyCompletion
{
    public PoolHop GetAwaiter() => this;
    public bool IsCompleted => false;
    public void GetResult() { }
    public void OnCompleted(Action continuation) => ThreadPool.QueueUserWorkItem(_ => continuation());
    public void UnsafeOnCompleted(Action continuation) => ThreadPool.UnsafeQueueUserWorkItem(_ => continuation(), null);
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Type s_flowType = typeof(object).Assembly.GetType("System.Runtime.ArenaFlowScope", throwOnError: true)!;
    private static readonly Func<IDisposable> s_begin =
        (Func<IDisposable>)s_flowType.GetMethod("Begin", Flags)!.CreateDelegate(typeof(Func<IDisposable>));
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));
    private static readonly Func<bool> s_enterSync =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exitSync =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));

    // Counter ids (contract with the GC, gc/gcpriv.h).
    private const int BytesAllocated = 4;
    private const int DivertedCounter = 11;
    private const int RegionsAcquired = 5;
    private const int SafeMisses = 53;
    private const int FlowsBegun = 71;
    private const int FlowsClosed = 72;
    private const int ReclaimedWhole = 73;
    private const int FoldedSurvivors = 74;
    private const int FoldedParkedGcs = 75;
    private const int ClosedParked = 102;
    private const int SharedCheckFolds = 103;
    private const int SharedCondemned = 108;
    private const int SharedFolded = 109;
    private const int SharedRegions = 110;
    private const int SharedBlocks = 111;
    private const int FoldedParkedCap = 76;
    private const int FoldedFullGc = 77;
    private const int FoldedSizeCap = 78;
    private const int Attaches = 79;
    private const int FanoutAttaches = 80;
    private const int FurtherArenas = 81;
    private const int PendingBytes = 86;
    private const int PendingGcs = 87;
    private const int FastCloses = 88;
    private const int RegionsReleased = 90;
    private const int RegionsFolded = 91;
    private const int CloseAttached = 95;
    private const int Detaches = 96;
    private const int VerifyChecks = 97;
    private const int FlowEnabledId = -6;

    private static readonly int[] s_reportIds = { 4, 5, 53, 100, 102, 103, 108, 109, 110, 111, 150, 151, 152, 181, 182, 183, 188, 196, 199, 200, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 96, 97, 98 };

    private static bool s_enabled;
    private static bool s_countMode;

    // Places that outlive the flows.
    private static Payload s_static;
    private static readonly Dictionary<long, Payload> s_cache = new Dictionary<long, Payload>();
    private static readonly AsyncLocal<Payload> s_local = new AsyncLocal<Payload>();
    private static readonly ConcurrentQueue<Payload> s_queue = new ConcurrentQueue<Payload>();
    private static readonly ConditionalWeakTable<object, Payload> s_cwt = new ConditionalWeakTable<object, Payload>();
    private static readonly object s_cwtKey = new object();
    private static readonly ConcurrentBag<(long Id, Payload P)> s_bag = new ConcurrentBag<(long, Payload)>();
    private static Payload[] s_old = new Payload[64];

    private static long C(int id) => s_counter(id);

    private static IDisposable Begin()
    {
        IDisposable scope = s_begin();
        if (s_enabled && scope == null)
        {
            throw new TestFailure("ArenaFlowScope.Begin returned null with flows enabled");
        }
        return scope ?? new NoScope();
    }

    private sealed class NoScope : IDisposable
    {
        public void Dispose() { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailure(message);
        }
    }

    // Allocates and closes other flows and runs GCs, so that memory released
    // by mistake is reused and overwritten.
    private static void Churn(int rounds = 3)
    {
        for (int r = 0; r < rounds; r++)
        {
            Task[] tasks = new Task[8];
            for (int t = 0; t < tasks.Length; t++)
            {
                int seed = r * 100 + t;
                tasks[t] = Task.Run(async () =>
                {
                    using (Begin())
                    {
                        long sum = 0;
                        for (int i = 0; i < 40; i++)
                        {
                            Payload g = Payload.Make(-1000 - seed * 50 - i, 64);
                            sum += g.Id;
                            if ((i & 7) == 0)
                            {
                                await Task.Yield();
                            }
                        }
                        GC.KeepAlive(sum);
                    }
                });
            }
            Task.WaitAll(tasks);
            GC.Collect(0);
            GC.Collect(1);
        }
        GC.Collect(0);
    }

    // --- hops ---------------------------------------------------------------

    private static async Task<Payload> HopYield()
    {
        using (Begin())
        {
            Payload a = Payload.Make(1, 32);
            await Task.Yield();
            Payload b = Payload.Make(2, 32);
            await Task.Yield();
            return new Payload { Id = 12, Next = a, Extra = b };
        }
    }

    private static async Task<Payload> HopDelay(bool configureAwait)
    {
        using (Begin())
        {
            Payload a = Payload.Make(3, 16);
            await Task.Delay(2).ConfigureAwait(configureAwait);
            Payload b = Payload.Make(4, 16);
            await Task.Delay(1).ConfigureAwait(configureAwait);
            return new Payload { Id = 34, Next = a, Extra = b };
        }
    }

    private static async Task<Payload> HopTaskRun()
    {
        using (Begin())
        {
            Payload a = await Task.Run(() => Payload.Make(5, 64));
            Payload b = await Task.Run(async () => { await Task.Yield(); return Payload.Make(6, 64); });
            a.Extra = b;
            return a;
        }
    }

    private static async ValueTask<Payload> ValueTaskInner(long id)
    {
        await Task.Yield();
        return Payload.Make(id, 8);
    }

    private static async Task<Payload> HopValueTask()
    {
        using (Begin())
        {
            Payload a = await ValueTaskInner(7);
            Payload b = await ValueTaskInner(8);
            return new Payload { Id = 78, Next = a, Extra = b };
        }
    }

    private static async IAsyncEnumerable<Payload> Produce(int count)
    {
        for (int i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return Payload.Make(100 + i, 8);
        }
    }

    private static async Task<List<Payload>> HopAsyncEnumerable()
    {
        using (Begin())
        {
            var list = new List<Payload>();
            await foreach (Payload p in Produce(10))
            {
                list.Add(p);
            }
            return list;
        }
    }

    private static async Task<Payload> HopSynchronous()
    {
        using (Begin())
        {
            Payload a = Payload.Make(9, 8);
            await Task.CompletedTask;
            int x = await Task.FromResult(3);
            a.Extra = new long[] { x };
            return a;
        }
    }

    private static async Task<Payload> HopTcsOutside()
    {
        var tcs = new TaskCompletionSource<int>();
        var completer = new Thread(() => { Thread.Sleep(5); tcs.SetResult(1); }) { IsBackground = true };
        using (Begin())
        {
            Payload a = Payload.Make(10, 16);
            completer.UnsafeStart();
            await tcs.Task;
            // Runs on the completer thread (synchronous continuation), which
            // attached to this flow when the continuation installed its context.
            Payload b = Payload.Make(11, 16);
            a.Extra = b;
            return a;
        }
    }

    private static async Task<Payload> HopCustomAwaiter()
    {
        using (Begin())
        {
            Payload a = Payload.Make(12, 16);
            await new PoolHop();
            Payload b = Payload.Make(13, 16);
            a.Extra = b;
            return a;
        }
    }

    private static async Task<Payload> HopSyncContext(SingleThreadContext ctx)
    {
        using (Begin())
        {
            Payload a = Payload.Make(14, 16);
            await Task.Yield();
            Payload b = Payload.Make(15, 16);
            a.Extra = b;
            return a;
        }
    }

    private static Payload RunOnSyncContext()
    {
        using var ctx = new SingleThreadContext();
        var done = new TaskCompletionSource<Payload>();
        ctx.Post(async _ =>
        {
            try
            {
                done.SetResult(await HopSyncContext(ctx));
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        }, null);
        Payload result = done.Task.GetAwaiter().GetResult();
        Require(ctx.Posted >= 2, "sync-context: continuation was not posted to the context");
        return result;
    }

    // --- fan-out -------------------------------------------------------------

    // n children allocate at the same time in the parent's flow: each signals
    // and then keeps allocating until all have signalled.
    private static async Task<Payload[]> FanOut(int n)
    {
        using (Begin())
        {
            var started = new CountdownEvent(n);
            var children = new Task<Payload>[n];
            for (int i = 0; i < n; i++)
            {
                long id = 1000 + i;
                children[i] = Task.Run(() =>
                {
                    Payload p = Payload.Make(id, 16);
                    started.Signal();
                    var spin = new SpinWait();
                    int rounds = 0;
                    while (!started.IsSet && rounds++ < 200000)
                    {
                        GC.KeepAlive(Payload.Make(-id, 4));
                        spin.SpinOnce(-1);
                    }
                    p.Extra = Payload.Make(id + 500000, 8);
                    return p;
                });
            }
            Payload[] results = await Task.WhenAll(children);
            Require(started.IsSet, "fan-out " + n + ": children did not all start");
            return results;
        }
    }

    private static async Task<Payload[]> ParallelForEach()
    {
        using (Begin())
        {
            var results = new Payload[32];
            await Parallel.ForEachAsync(Enumerable.Range(0, results.Length), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, ct) =>
            {
                await Task.Yield();
                results[i] = Payload.Make(2000 + i, 16);
            });
            return results;
        }
    }

    // Children still running when the parent closes its flow.
    private static async Task<Task[]> ChildrenOutliveParent(SemaphoreSlim release)
    {
        Task[] children = new Task[6];
        using (Begin())
        {
            for (int i = 0; i < children.Length; i++)
            {
                long id = 3000 + i;
                children[i] = Task.Run(async () =>
                {
                    Payload early = Payload.Make(id, 8);
                    await release.WaitAsync();
                    Payload late = Payload.Make(id + 100, 8);
                    early.Extra = late;
                    s_bag.Add((id, early));
                });
            }
            await Task.Yield();
        }
        return children;
    }

    // --- outliving places -----------------------------------------------------

    private static Func<Payload> s_closure;
    private static CancellationTokenSource s_cts;
    private static Payload s_cancelSeen;
    private static Timer s_timer;
    private static Payload s_timerSeen;
    private static readonly ManualResetEventSlim s_timerFired = new ManualResetEventSlim();
    private static Task s_fireAndForget;
    private static GCHandle s_handle;

    private static async Task OutlivePlaces()
    {
        s_cts = new CancellationTokenSource();
        using (Begin())
        {
            s_static = Payload.Make(20, 8);
            await Task.Yield();
            lock (s_cache)
            {
                s_cache[21] = Payload.Make(21, 8);
            }
            s_queue.Enqueue(Payload.Make(22, 8));
            await Task.Delay(1);
            s_handle = GCHandle.Alloc(Payload.Make(23, 8));
            s_cwt.AddOrUpdate(s_cwtKey, Payload.Make(24, 8));
            Payload captured = Payload.Make(25, 8);
            s_closure = () => captured;
            Payload forCancel = Payload.Make(26, 8);
            s_cts.Token.Register(() => s_cancelSeen = forCancel);
            Payload forTimer = Payload.Make(27, 8);
            s_timer = new Timer(_ => { s_timerSeen = forTimer; s_timerFired.Set(); }, null, 300, Timeout.Infinite);
            s_fireAndForget = Task.Run(async () =>
            {
                Payload before = Payload.Make(28, 8);
                await Task.Delay(200);
                before.Extra = Payload.Make(29, 8);
                lock (s_cache)
                {
                    s_cache[28] = before;
                }
            });
            for (int i = 0; i < s_old.Length; i++)
            {
                s_old[i] = Payload.Make(40 + i, 4);
            }
        }
    }

    private static async Task<Payload> ThrowOut()
    {
        using (Begin())
        {
            await Task.Yield();
            throw new PayloadException(Payload.Make(30, 8));
        }
    }

    private static void SetLocalInFlow()
    {
        // Synchronous: the AsyncLocal change and the flow stay in the caller's
        // context after Dispose (which only removes the flow).
        IDisposable scope = Begin();
        s_local.Value = Payload.Make(31, 8);
        scope.Dispose();
    }

    // --- flow control ---------------------------------------------------------

    private static async Task<Payload[]> SuppressAndUnsafe()
    {
        var results = new Payload[2];
        var done = new CountdownEvent(2);
        using (Begin())
        {
            Payload mine = Payload.Make(50, 8);
            using (ExecutionContext.SuppressFlow())
            {
                ThreadPool.QueueUserWorkItem(_ => { results[0] = Payload.Make(51, 8); done.Signal(); });
            }
            ThreadPool.UnsafeQueueUserWorkItem(_ => { results[1] = Payload.Make(52, 8); done.Signal(); }, null);
            await Task.Yield();
            done.Wait();
            results[0].Extra = mine;
        }
        return results;
    }

    // ExecutionContext.Run with the captured context of another flow (B) from
    // inside flow A: the code runs in B's flow and comes back to A.
    private static async Task<Payload[]> RunOtherContext()
    {
        ExecutionContext other;
        IDisposable b = Begin();
        other = ExecutionContext.Capture();
        // Leave B's context on this thread before A begins.
        ExecutionContext.Restore(ExecutionContext.Capture() ?? other);
        var results = new Payload[2];
        using (Begin())
        {
            ExecutionContext.Run(other, _ => { results[0] = Payload.Make(60, 8); }, null);
            await Task.Yield();
            results[1] = Payload.Make(61, 8);
        }
        b.Dispose();
        return results;
    }

    private static readonly AsyncLocal<string> s_notified = new AsyncLocal<string>(args => Interlocked.Increment(ref s_notifications));
    private static int s_notifications;

    private static async Task<Payload> AsyncLocalNotifications()
    {
        using (Begin())
        {
            s_notified.Value = "in";
            Payload a = Payload.Make(62, 8);
            await Task.Yield();
            Require(s_notified.Value == "in", "asynclocal-notify: value lost across await");
            await Task.Delay(1);
            s_notified.Value = "in2";
            a.Extra = Payload.Make(63, 8);
            return a;
        }
    }

    // Flow B awaits a TCS that flow A completes: B's continuation runs inline
    // on A's thread and must allocate in B's arena, not A's. A closes while B is
    // still open; at the next GC nothing in A's arena may be alive (B's
    // objects are B's), so A's arena is reclaimed whole.
    private static async Task<Payload> InlineContinuationB(TaskCompletionSource<int> tcs, TaskCompletionSource<Payload> made, SemaphoreSlim hold)
    {
        using (Begin())
        {
            await tcs.Task;
            Payload p = Payload.Make(70, 64);
            made.SetResult(p);
            await hold.WaitAsync();
            return p;
        }
    }

    private static void InlineContinuationA(TaskCompletionSource<int> tcs)
    {
        IDisposable a = Begin();
        GC.KeepAlive(Payload.Make(71, 8));
        tcs.SetResult(1);
        a.Dispose();
    }

    private static async Task<Payload[]> Nested()
    {
        var results = new Payload[3];
        using (Begin())
        {
            results[0] = Payload.Make(80, 8);
            using (Begin())
            {
                await Task.Yield();
                results[1] = Payload.Make(81, 8);
            }
            await Task.Yield();
            results[2] = Payload.Make(82, 8);
        }
        return results;
    }

    private static async Task<Payload> SyncScopeInFlow()
    {
        using (Begin())
        {
            await Task.Yield();
            bool entered = s_enterSync();
            Payload p = Payload.Make(83, 8);
            if (entered)
            {
                s_exitSync();
                if (s_enabled)
                {
                    throw new TestFailure("sync-in-flow: a synchronous scope opened inside a flow");
                }
            }
            return p;
        }
    }

    // --- overflow --------------------------------------------------------------

    private static async Task<List<Payload>> Overflow(int megabytes)
    {
        using (Begin())
        {
            var keep = new List<Payload>();
            long bytes = 0;
            int i = 0;
            while (bytes < (long)megabytes * 1024 * 1024)
            {
                keep.Add(Payload.Make(5000 + i, 120));
                bytes += 3 * (120 * 8 + 128);
                if ((++i % 500) == 0)
                {
                    await Task.Yield();
                }
            }
            return keep;
        }
    }

    private static async Task<Payload> LargeObjects()
    {
        using (Begin())
        {
            Payload p = Payload.Make(90, 16);
            var big = new long[20000];
            for (int i = 0; i < big.Length; i++)
            {
                big[i] = i * 7;
            }
            await Task.Yield();
            var refs = new Payload[20000];
            for (int i = 0; i < 64; i++)
            {
                refs[i * 300] = Payload.Make(9000 + i, 4);
            }
            p.Extra = new object[] { big, refs };
            return p;
        }
    }

    private static Comb s_comb;
    private static object s_sink;

    // A chain of `count` nodes built in a flow (several arenas, retired at the
    // size cap) and kept from a static; the flow closes and the deciding GC
    // must mark all of it through a mark stack overflow.
    private static async Task BuildComb(int count)
    {
        using (Begin())
        {
            Comb head = null;
            for (int i = count - 1; i >= 0; i--)
            {
                var wide = new Leaf[24];
                for (int w = 0; w < wide.Length; w++)
                {
                    wide[w] = new Leaf { Value = i * 100 + w };
                }
                head = new Comb { A = new Leaf { Value = i * 3 + 1 }, B = new Leaf { Value = i * 3 + 2 }, Next = head, Id = i, Wide = wide };
                if ((i % 100000) == 0)
                {
                    await Task.Yield();
                }
            }
            s_comb = head;
        }
    }

    private static void CheckComb(int count, string where)
    {
        Comb c = s_comb;
        for (int i = 0; i < count; i++)
        {
            if (c == null || c.Id != i || c.A == null || c.A.Value != i * 3 + 1 || c.B == null || c.B.Value != i * 3 + 2 ||
                c.Wide == null || c.Wide.Length != 24)
            {
                throw new TestFailure(where + ": comb node " + i + " corrupted or missing");
            }
            for (int w = 0; w < 24; w++)
            {
                if (c.Wide[w] == null || c.Wide[w].Value != i * 100 + w)
                {
                    throw new TestFailure(where + ": comb node " + i + " leaf " + w + " corrupted or missing");
                }
            }
            c = c.Next;
        }
        Require(c == null, where + ": comb too long");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateInFlow()
    {
        using (Begin())
        {
            for (int i = 0; i < 100; i++)
            {
                s_sink = new Leaf { Value = i };
            }
            s_sink = null;
        }
    }

    private static object s_collectible;

    // A collectible type whose loader object is young and reachable only
    // through the type of one instance, allocated in an open flow. Returns a
    // short weak reference to the loader object (RuntimeType.m_keepalive).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MakeCollectible(out IDisposable scope)
    {
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ArenaFlowCollectible"), AssemblyBuilderAccess.RunAndCollect);
        TypeBuilder tb = ab.DefineDynamicModule("m").DefineType("Coll", TypeAttributes.Public | TypeAttributes.Class);
        tb.DefineField("V", typeof(long), FieldAttributes.Public);
        tb.DefineField("R", typeof(object), FieldAttributes.Public);
        tb.DefineDefaultConstructor(MethodAttributes.Public);
        Type t = tb.CreateType();
        Activator.CreateInstance(t);
        object loader = typeof(Type).Assembly.GetType("System.RuntimeType")
            .GetField("m_keepalive", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(t);
        Require(loader != null, "collectible: no loader object on the type");
        var weak = new WeakReference(loader);
        scope = Begin();
        s_collectible = Activator.CreateInstance(t);
        return weak;
    }

    // --- shared regions -------------------------------------------------------

    private static readonly Payload[] s_sharedOld = new Payload[1];

    // Shared regions in place now: created, minus condemned, minus folded.
    private static long SharedInPlace() => C(SharedRegions) - C(SharedCondemned) - C(SharedFolded);

    private static async Task<Payload> SharedWorker(long id, int hops)
    {
        using (Begin())
        {
            Payload p = Payload.Make(id, 4);
            for (int h = 0; h < hops; h++)
            {
                await Task.Yield();
                p = new Payload { Id = p.Id, Data = p.Data, Text = p.Text, Next = p.Next, Back = p.Back, Extra = Payload.Make(id + 1, 2) };
            }
            return p;
        }
    }

    // An object in a shared region (allocated in the flow) whose only referrer
    // is... nothing but its child: the holder is the only referrer of a gen0
    // object created before the flow began.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Leaf HolderInFlow(out IDisposable scope)
    {
        var child = new Leaf { Value = 4242, Ref = new long[] { 4243, 4244 } };
        scope = Begin();
        return new Leaf { Value = 4241, Ref = child };
    }

    private static void CheckHolder(Leaf h, string where)
    {
        if (h.Value != 4241 || !(h.Ref is Leaf c) || c.Value != 4242 || !(c.Ref is long[] a) || a.Length != 2 || a[0] != 4243 || a[1] != 4244)
        {
            throw new TestFailure(where + ": the gen0 child of a shared-region object is corrupted or missing");
        }
    }

    // Violation kinds for the shared-region hooks (GCArenaSharedHook, Checked
    // only): a flow stays attached across GCs while holding a block in a
    // shared region.
    private static void SharedHookBody()
    {
        using var ready = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            using (Begin())
            {
                s_sink = Payload.Make(5150, 4);
                ready.Set();
                go.Wait();
            }
        });
        t.UnsafeStart();
        ready.Wait();
        for (int i = 0; i < 8; i++)
        {
            GC.Collect(0);
        }
        go.Set();
        t.Join();
    }

    private static Leaf s_sharedHolder;

    private static object s_leaked;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeakFlow()
    {
        // Begun and never disposed; the context that carries it is dropped when
        // the thread ends.
        var t = new Thread(() =>
        {
            IDisposable scope = Begin();
            s_leaked = scope;
            Payload.Make(31, 4);
        });
        t.UnsafeStart();
        t.Join();
    }

    // --- lifetime --------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task NeverDisposed()
    {
        Begin();
        await Task.Yield();
        GC.KeepAlive(Payload.Make(95, 8));
    }

    private static async Task<Payload> Parked(TaskCompletionSource<int> gate, long id)
    {
        using (Begin())
        {
            Payload p = Payload.Make(id, 4);
            await gate.Task;
            p.Extra = Payload.Make(id + 1, 4);
            return p;
        }
    }

    private static Payload s_threadResult;

    private static async Task ThreadRetiring()
    {
        using (Begin())
        {
            // A thread started inside the flow runs in it and exits attached.
            var t = new Thread(() => { s_threadResult = Payload.Make(97, 8); }) { IsBackground = true };
            t.Start();
            t.Join();
            await Task.Yield();
        }
    }

    // --- the runner ---------------------------------------------------------------

    // Cases waiting for a fix on the base line (large objects inside scopes):
    // written, run only with --with-waiting.
    private static readonly HashSet<string> s_waiting = new HashSet<string> { "large-objects" };
    private static bool s_withWaiting;

    private static void Run(string name, string only, Action body, ref int failures)
    {
        if (only != null && only != name)
        {
            return;
        }
        if (only == null && !s_withWaiting && s_waiting.Contains(name))
        {
            Console.WriteLine("SKIP " + name + " (waiting for the large-object fix on the base line)");
            return;
        }
        try
        {
            body();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + e);
        }
    }

    private static int Main(string[] args)
    {
        string only = null;
        string violate = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
            }
            else if (args[i] == "--violate" && i + 1 < args.Length)
            {
                violate = args[++i];
            }
            else if (args[i] == "--with-waiting")
            {
                s_withWaiting = true;
            }
            else
            {
                Console.WriteLine("FAIL: unknown argument " + args[i]);
                return 1;
            }
        }

        s_enabled = C(FlowEnabledId) != 0;
        string verify = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose");
        s_countMode = verify == "2" || verify == "3";
        Console.WriteLine("flows enabled: " + s_enabled + ", oracle: " + (verify ?? "off") + ", poison: " + (Environment.GetEnvironmentVariable("DOTNET_GCArenaPoisonReset") ?? "off"));
        ThreadPool.SetMinThreads(80, 80);

        if (violate != null)
        {
            return Violate(violate);
        }

        int failures = 0;

        Run("fallback-context-bounded", only, () =>
        {
            // A thread attached to a flow whose allocation falls back to gen0 (here
            // a no-GC region, where flows take no blocks; in the wild, no free
            // region) gets its parked gen0 quantum back. The quantum still has room:
            // the slow path must allocate there, not hand out a further quantum
            // that extends it (contiguous at the region's end), or 64 fallbacks leave
            // a context of over 85 KB and the JIT fast path then puts a large array
            // in gen0. First in the suite: other threads' allocations in the same
            // region would break the contiguity the defect needs. Flows cannot begin in a no-GC region: 64 are begun first, each
            // in its own context, and the thread runs on each context in turn.
            const int flows = 64;
            var scopes = new IDisposable[flows];
            var contexts = new ExecutionContext[flows];
            for (int i = 0; i < flows; i++)
            {
                int k = i;
                ExecutionContext.Run(ExecutionContext.Capture()!, _ =>
                {
                    scopes[k] = Begin();
                    contexts[k] = ExecutionContext.Capture()!;
                }, null);
            }
            byte[] big;
            long fallbacks = C(188);
            if (!GC.TryStartNoGCRegion(64 * 1024 * 1024))
            {
                throw new TestFailure("fallback-context-bounded: no no-GC region");
            }
            try
            {
                s_sink = new byte[64];
                for (int i = 0; i < flows; i++)
                {
                    ExecutionContext.Run(contexts[i], static _ => { s_sink = new Leaf { Value = 1 }; }, null);
                }
                big = new byte[100_000];
            }
            finally
            {
                if (System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion)
                {
                    GC.EndNoGCRegion();
                }
                foreach (IDisposable scope in scopes)
                {
                    scope.Dispose();
                }
            }
            Console.WriteLine("  fallback-context-bounded: a 100,000-byte array is in generation " + GC.GetGeneration(big) + ", fallbacks " + (C(188) - fallbacks));
            if (s_enabled)
            {
                Require(C(188) - fallbacks >= flows, "fallback-context-bounded: a flow allocation in a no-GC region was not counted as a fallback (188)");
            }
            Require(GC.GetGeneration(big) == GC.MaxGeneration, "fallback-context-bounded: a large array was allocated in a small-object region");
        }, ref failures);

        Run("memory-info-counts-arenas", only, () =>
        {
            // GCMemoryInfo (as of the last GC) and GC.GetTotalMemory(false) count arena
            // memory: a flow holding 6 MB (below GCArenaFlowMaxSize, so one arena), in
            // place across a GC; then closed and waiting for a GC; then released by it.
            // After the release the regions are free (not counted, as stock) or taken
            // by gen0 as its allocation region with their pages committed (counted as
            // gen0, as stock: workstation GC does this), so committed is reported, not
            // checked, after the release; heap size and GetTotalMemory drop back.
            // Second in the suite, after an aggressive collection (which decommits
            // what the GC holds, such as the 64 MB no-GC region of the case before):
            // later, gen0 GCs move several MB of generation regions to the free
            // lists between the readings (noise as large as the flow).
            const long held = 6L * 1024 * 1024;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.Collect(0);
            GCMemoryInfo baseline = GC.GetGCMemoryInfo();
            long baseTotal = GC.GetTotalMemory(false);
            long releasedRegions = C(90);
            IDisposable scope = Begin();
            for (long bytes = 0; bytes < held; bytes += 32_000)
            {
                s_sink = new byte[32_000 - 24];
            }
            s_sink = null;
            GC.Collect(0);
            GCMemoryInfo inPlace = GC.GetGCMemoryInfo();
            Console.WriteLine("  memory-info-counts-arenas: gauge 189 total committed MB " + (C(189) / (1024 * 1024)) + ", in place MB (83) " + (C(83) / (1024 * 1024)) + ", free lists MB (190) " + (C(190) / (1024 * 1024)) +
                ", reported parts MB quarantine/scopes/flows/retired/shared " + (C(202) >> 20) + "/" + (C(203) >> 20) + "/" + (C(204) >> 20) + "/" + (C(205) >> 20) + "/" + (C(206) >> 20));
            long inPlaceTotal = GC.GetTotalMemory(false);
            int gcs = GC.CollectionCount(0);
            scope.Dispose();
            bool noGcSinceClose = GC.CollectionCount(0) == gcs;
            long retiredTotal = GC.GetTotalMemory(false);
            GCMemoryInfo retired = GC.GetGCMemoryInfo();
            GC.Collect(0);
            GCMemoryInfo released = GC.GetGCMemoryInfo();
            long releasedTotal = GC.GetTotalMemory(false);
            const long MB = 1024 * 1024;
            Console.WriteLine("  memory-info-counts-arenas: committed MB " + (baseline.TotalCommittedBytes / MB) + " / " + (inPlace.TotalCommittedBytes / MB) + " / " + (retired.TotalCommittedBytes / MB) + " / " + (released.TotalCommittedBytes / MB) +
                ", heap size MB " + (baseline.HeapSizeBytes / MB) + " / " + (inPlace.HeapSizeBytes / MB) + " / " + (retired.HeapSizeBytes / MB) + " / " + (released.HeapSizeBytes / MB) +
                ", GetTotalMemory MB " + (baseTotal / MB) + " / " + (inPlaceTotal / MB) + " / " + (retiredTotal / MB) + " / " + (releasedTotal / MB) +
                " (baseline / in place / closed, before a GC" + (noGcSinceClose ? "" : " [a GC ran at close]") + " / released); GC index " +
                baseline.Index + "/" + inPlace.Index + "/" + retired.Index + "/" + released.Index + " gen " + baseline.Generation + "/" + inPlace.Generation + "/" + released.Generation);
            if (s_enabled)
            {
                long need = held * 9 / 10;
                Require(inPlace.TotalCommittedBytes - baseline.TotalCommittedBytes >= need, "memory-info-counts-arenas: committed does not count a flow in place");
                Require(inPlace.HeapSizeBytes - baseline.HeapSizeBytes >= need, "memory-info-counts-arenas: heap size does not count a flow in place");
                Require(inPlaceTotal - baseTotal >= need, "memory-info-counts-arenas: GetTotalMemory does not count a flow in place");
                if (noGcSinceClose)
                {
                    Require(retiredTotal - baseTotal >= need, "memory-info-counts-arenas: GetTotalMemory does not count a closed flow waiting for a GC");
                    Require(retired.TotalCommittedBytes == inPlace.TotalCommittedBytes, "memory-info-counts-arenas: the GC info changed without a GC");
                }
                Require(C(90) > releasedRegions, "memory-info-counts-arenas: the flow's regions were not released (counter 90)");
                Require(released.HeapSizeBytes - baseline.HeapSizeBytes < held / 2, "memory-info-counts-arenas: heap size still counts a released flow");
                Require(releasedTotal - baseTotal < held / 2, "memory-info-counts-arenas: GetTotalMemory still counts a released flow");
            }
        }, ref failures);

        foreach (bool flowCase in new[] { true, false })
        {
            bool inFlow = flowCase;
            Run(inFlow ? "divert-context-bounded-flow" : "divert-context-bounded-scope", only, () =>
            {
                // Review D1: a finalizable object is diverted out of the arena and allocated
                // in the thread's parked gen0 quantum; one larger than the room left there
                // takes the gen0 slow path, whose contiguous case may extend the quantum.
                // Entered only with room r below the object s, the extension leaves
                // r + max(s, q) - s of room (below q), so the context stays bounded however
                // often it repeats. 64 of them, then (in gen0 again) a 100,000-byte array
                // must still be in the LOH.
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                long extensions = C(207);
                long diverted = C(DivertedCounter);
                s_sink = new byte[64];
                if (inFlow)
                {
                    using (Begin())
                    {
                        for (int i = 0; i < 64; i++)
                        {
                            s_sink = new Finalizable9K();
                        }
                    }
                }
                else
                {
                    bool entered = s_enterSync();
                    try
                    {
                        for (int i = 0; i < 64; i++)
                        {
                            s_sink = new Finalizable9K();
                        }
                    }
                    finally
                    {
                        if (entered)
                        {
                            s_exitSync();
                        }
                    }
                }
                s_sink = null;
                byte[] big = new byte[100_000];
                Console.WriteLine("  divert-context-bounded-" + (inFlow ? "flow" : "scope") + ": a 100,000-byte array is in generation " + GC.GetGeneration(big) +
                    ", diverted " + (C(DivertedCounter) - diverted) + ", contiguous extensions " + (C(207) - extensions) + ", largest room after a diverted allocation " + C(208) + " bytes");
                Require(GC.GetGeneration(big) == GC.MaxGeneration, "divert-context-bounded: a large array was allocated in a small-object region");
                if (s_enabled)
                {
                    // Every one of the 64 was diverted, and no diverted allocation left more
                    // room than one stock gen0 quantum (CLR_SIZE, 8 KB + 32). Whether the
                    // slow path's contiguous extension ran (counter 207) depends on what else
                    // took space at the region's end meanwhile, which managed code cannot
                    // control: it is printed, not required (the bound is stock arithmetic).
                    Require(C(DivertedCounter) - diverted >= 64, "divert-context-bounded: the finalizable objects were not diverted (counter 11)");
                    Require(C(208) <= 8 * 1024 + 32, "divert-context-bounded: a diverted allocation left more than one gen0 quantum of room (gauge 208)");
                }
            }, ref failures);
        }

        Run("hop-yield", only, () =>
        {
            Payload p = HopYield().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p.Next, 1, 32, "hop-yield a");
            Payload.Check((Payload)p.Extra, 2, 32, "hop-yield b");
        }, ref failures);

        Run("hop-delay", only, () =>
        {
            Payload p = HopDelay(true).GetAwaiter().GetResult();
            Payload q = HopDelay(false).GetAwaiter().GetResult();
            Churn();
            foreach (Payload r in new[] { p, q })
            {
                Require(r.Id == 34, "hop-delay: holder");
                Payload.Check(r.Next, 3, 16, "hop-delay a");
                Payload.Check((Payload)r.Extra, 4, 16, "hop-delay b");
            }
        }, ref failures);

        Run("hop-task-run", only, () =>
        {
            Payload p = HopTaskRun().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 5, 64, "hop-task-run a");
            Payload.Check((Payload)p.Extra, 6, 64, "hop-task-run b");
        }, ref failures);

        Run("hop-valuetask", only, () =>
        {
            Payload p = HopValueTask().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p.Next, 7, 8, "hop-valuetask a");
            Payload.Check((Payload)p.Extra, 8, 8, "hop-valuetask b");
        }, ref failures);

        Run("hop-async-enumerable", only, () =>
        {
            List<Payload> list = HopAsyncEnumerable().GetAwaiter().GetResult();
            Churn();
            Require(list.Count == 10, "hop-async-enumerable: count");
            for (int i = 0; i < list.Count; i++)
            {
                Payload.Check(list[i], 100 + i, 8, "hop-async-enumerable " + i);
            }
        }, ref failures);

        Run("hop-synchronous", only, () =>
        {
            Payload p = HopSynchronous().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 9, 8, "hop-synchronous");
            Require(((long[])p.Extra)[0] == 3, "hop-synchronous: result");
        }, ref failures);

        Run("hop-tcs-outside", only, () =>
        {
            long attaches = C(Attaches);
            Payload p = HopTcsOutside().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 10, 16, "hop-tcs-outside a");
            Payload.Check((Payload)p.Extra, 11, 16, "hop-tcs-outside b");
            Require(!s_enabled || C(Attaches) > attaches, "hop-tcs-outside: no attach counted");
        }, ref failures);

        Run("hop-custom-awaiter", only, () =>
        {
            Payload p = HopCustomAwaiter().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 12, 16, "hop-custom-awaiter a");
            Payload.Check((Payload)p.Extra, 13, 16, "hop-custom-awaiter b");
        }, ref failures);

        Run("hop-sync-context", only, () =>
        {
            Payload p = RunOnSyncContext();
            Churn();
            Payload.Check(p, 14, 16, "hop-sync-context a");
            Payload.Check((Payload)p.Extra, 15, 16, "hop-sync-context b");
        }, ref failures);

        foreach (int n in new[] { 2, 8, 64 })
        {
            int width = n;
            Run("fanout-" + n, only, () =>
            {
                long fanout = C(FanoutAttaches);
                long bytes = C(BytesAllocated);
                Payload[] results = FanOut(width).GetAwaiter().GetResult();
                long fanoutDelta = C(FanoutAttaches) - fanout;
                long bytesDelta = C(BytesAllocated) - bytes;
                Churn();
                for (int i = 0; i < width; i++)
                {
                    Payload.Check(results[i], 1000 + i, 16, "fanout-" + width + " " + i);
                    Payload.Check((Payload)results[i].Extra, 1000 + i + 500000, 8, "fanout-" + width + " late " + i);
                }
                if (s_enabled)
                {
                    Require(fanoutDelta >= 1, "fanout-" + width + ": no thread attached while another was attached");
                    Require(bytesDelta > 0, "fanout-" + width + ": nothing allocated in an arena");
                }
                Console.WriteLine("  fanout-" + width + ": fan-out attaches " + fanoutDelta + ", arena bytes handed out " + bytesDelta);
            }, ref failures);
        }

        Run("parallel-foreachasync", only, () =>
        {
            Payload[] results = ParallelForEach().GetAwaiter().GetResult();
            Churn();
            for (int i = 0; i < results.Length; i++)
            {
                Payload.Check(results[i], 2000 + i, 16, "parallel-foreachasync " + i);
            }
        }, ref failures);

        Run("children-outlive-parent", only, () =>
        {
            var release = new SemaphoreSlim(0);
            Task[] children = ChildrenOutliveParent(release).GetAwaiter().GetResult();
            Churn(1);
            release.Release(children.Length);
            Task.WaitAll(children);
            Churn();
            var found = s_bag.ToArray();
            Require(found.Length == children.Length, "children-outlive-parent: count " + found.Length);
            foreach (var (id, p) in found)
            {
                Payload.Check(p, id, 8, "children-outlive-parent early");
                Payload.Check((Payload)p.Extra, id + 100, 8, "children-outlive-parent late");
            }
        }, ref failures);

        Run("outlive-places", only, () =>
        {
            OutlivePlaces().GetAwaiter().GetResult();
            Churn();
            Payload.Check(s_static, 20, 8, "static");
            lock (s_cache)
            {
                Payload.Check(s_cache[21], 21, 8, "cache");
            }
            Require(s_queue.TryDequeue(out Payload q), "queue: empty");
            Churn(1);
            Payload.Check(q, 22, 8, "queue");
            Payload.Check((Payload)s_handle.Target, 23, 8, "handle");
            s_handle.Free();
            Require(s_cwt.TryGetValue(s_cwtKey, out Payload cwt), "cwt: missing");
            Payload.Check(cwt, 24, 8, "conditional weak table");
            Payload.Check(s_closure(), 25, 8, "closure");
            s_cts.Cancel();
            Payload.Check(s_cancelSeen, 26, 8, "cancellation callback");
            Require(s_timerFired.Wait(10000), "timer: did not fire");
            Churn(1);
            Payload.Check(s_timerSeen, 27, 8, "timer");
            s_fireAndForget.GetAwaiter().GetResult();
            Churn(1);
            lock (s_cache)
            {
                Payload.Check(s_cache[28], 28, 8, "fire-and-forget");
                Payload.Check((Payload)s_cache[28].Extra, 29, 8, "fire-and-forget late");
            }
            // Promoted holders (the static array is old) of flow objects.
            GC.Collect();
            Churn();
            for (int i = 0; i < s_old.Length; i++)
            {
                Payload.Check(s_old[i], 40 + i, 4, "old array " + i);
            }
        }, ref failures);

        Run("exception", only, () =>
        {
            PayloadException caught = null;
            try
            {
                ThrowOut().GetAwaiter().GetResult();
            }
            catch (PayloadException e)
            {
                caught = e;
            }
            Require(caught != null, "exception: not thrown");
            Churn();
            Payload.Check(caught.Payload, 30, 8, "exception");
        }, ref failures);

        Run("asynclocal", only, () =>
        {
            SetLocalInFlow();
            Churn();
            Payload.Check(s_local.Value, 31, 8, "asynclocal");
            s_local.Value = null;
        }, ref failures);

        Run("suppress-unsafe-queue", only, () =>
        {
            Payload[] r = SuppressAndUnsafe().GetAwaiter().GetResult();
            Churn();
            Payload.Check(r[0], 51, 8, "suppress-flow");
            Payload.Check((Payload)r[0].Extra, 50, 8, "suppress-flow owner");
            Payload.Check(r[1], 52, 8, "unsafe-queue");
        }, ref failures);

        Run("run-other-context", only, () =>
        {
            Payload[] r = RunOtherContext().GetAwaiter().GetResult();
            Churn();
            Payload.Check(r[0], 60, 8, "run-other-context B");
            Payload.Check(r[1], 61, 8, "run-other-context A");
        }, ref failures);

        Run("asynclocal-notifications", only, () =>
        {
            int before = s_notifications;
            Payload p = AsyncLocalNotifications().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 62, 8, "asynclocal-notifications a");
            Payload.Check((Payload)p.Extra, 63, 8, "asynclocal-notifications b");
            Require(s_notifications > before, "asynclocal-notifications: no notification");
        }, ref failures);

        // Warmed up first: unoptimized code reports its locals live for the
        // whole method, which can keep A's objects alive at the deciding GC.
        for (int warm = 0; warm < 40; warm++)
        {
            var wt = new TaskCompletionSource<int>();
            var wm = new TaskCompletionSource<Payload>();
            var wh = new SemaphoreSlim(0);
            Task<Payload> wb = InlineContinuationB(wt, wm, wh);
            InlineContinuationA(wt);
            wh.Release();
            wb.GetAwaiter().GetResult();
        }

        Run("inline-continuation", only, () =>
        {
            var tcs = new TaskCompletionSource<int>();
            var made = new TaskCompletionSource<Payload>();
            var hold = new SemaphoreSlim(0);
            Task<Payload> b = InlineContinuationB(tcs, made, hold);
            GC.Collect();
            long whole = C(ReclaimedWhole);
            long folded = C(FoldedSurvivors);
            InlineContinuationA(tcs);
            Require(made.Task.IsCompleted, "inline-continuation: B did not run inline");
            // A is closed and B is open: A's arena must have nothing alive.
            GC.Collect(0);
            long wholeDelta = C(ReclaimedWhole) - whole;
            long foldedDelta = C(FoldedSurvivors) - folded;
            hold.Release();
            Payload p = b.GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 70, 64, "inline-continuation B");
            Console.WriteLine("  inline-continuation: A reclaimed whole " + wholeDelta + ", folded " + foldedDelta);
            if (s_enabled && !s_countMode)
            {
                Require(foldedDelta == 0, "inline-continuation: A's arena held live objects (B's continuation allocated in A's arena)");
            }
        }, ref failures);

        Run("nested", only, () =>
        {
            Payload[] r = Nested().GetAwaiter().GetResult();
            Churn();
            for (int i = 0; i < 3; i++)
            {
                Payload.Check(r[i], 80 + i, 8, "nested " + i);
            }
        }, ref failures);

        Run("sync-in-flow", only, () =>
        {
            Payload p = SyncScopeInFlow().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 83, 8, "sync-in-flow");
        }, ref failures);

        Run("overflow", only, () =>
        {
            long regions = C(RegionsAcquired);
            long further = C(FurtherArenas);
            List<Payload> keep = Overflow(10).GetAwaiter().GetResult();
            long regionsDelta = C(RegionsAcquired) - regions;
            long furtherDelta = C(FurtherArenas) - further;
            Churn();
            for (int i = 0; i < keep.Count; i += 37)
            {
                Payload.Check(keep[i], 5000 + i, 120, "overflow " + i);
            }
            Console.WriteLine("  overflow: regions taken " + regionsDelta + ", further arenas " + furtherDelta);
            if (s_enabled)
            {
                Require(regionsDelta >= 2, "overflow: the flow did not take a second region");
                Require(furtherDelta >= 1, "overflow: the flow did not continue in a further arena (GCArenaFlowMaxSize)");
            }
        }, ref failures);

        Run("mark-overflow-retired", only, () =>
        {
            // GCArenaMarkStackLimit (Checked runtimes only) shrinks the mark
            // stack so that the overflow is certain; otherwise a long chain
            // may or may not overflow it.
            bool forced = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_GCArenaMarkStackLimit"));
            int count = forced ? 20_000 : 300_000;
            long overflow = C(100);
            BuildComb(count).GetAwaiter().GetResult();
            GC.Collect(0);
            long overflowDelta = C(100) - overflow;
            Churn();
            GC.Collect(1);
            Churn(1);
            CheckComb(count, "mark-overflow-retired");
            Console.WriteLine("  mark-overflow-retired: retired-region objects rescanned after overflow " + overflowDelta);
            if (s_enabled && forced)
            {
                Require(overflowDelta > 0, "mark-overflow-retired: no mark stack overflow in a retired region (the case did not test it)");
            }
            s_comb = null;
        }, ref failures);

        Run("collectible-open-flow", only, () =>
        {
            WeakReference loader = MakeCollectible(out IDisposable scope);
            try
            {
                GC.Collect(0);
                GC.Collect(0);
                Require(loader.IsAlive, "collectible-open-flow: the loader of a live instance in an open flow was collected");
                Require(s_collectible.GetType().Name == "Coll", "collectible-open-flow: instance type");
            }
            finally
            {
                scope.Dispose();
            }
            s_collectible = null;
        }, ref failures);

        Run("stale-token", only, () =>
        {
            // A context captured in a closed flow must not attach to the flows
            // that reuse its slot: run on it inside each of 20,000 later flows
            // (one at a time, so the free list is as short as it gets) and
            // count the runs that attached differently from the first.
            ExecutionContext stale;
            using (Begin())
            {
                stale = ExecutionContext.Capture();
            }
            const int flows = 20_000;
            long baseline = -1;
            int matched = 0;
            int firstMatch = -1;
            for (int i = 0; i < flows; i++)
            {
                using (Begin())
                {
                    long before = C(79);
                    ExecutionContext.Run(stale, static _ => { }, null);
                    long delta = C(79) - before;
                    if (baseline < 0)
                    {
                        baseline = delta;
                    }
                    else if (delta != baseline)
                    {
                        matched++;
                        if (firstMatch < 0)
                        {
                            firstMatch = i;
                        }
                    }
                }
            }
            Console.WriteLine("  stale-token: " + matched + " of " + flows + " flows matched the stale context's token (first at " + firstMatch + ")");
            Require(matched == 0, "stale-token: a stale context attached to a later flow");
        }, ref failures);

        Run("mark-list-wide", only, () =>
        {
            // Server GC: the mark list holds the objects marked in retired flow
            // regions next to ordinary gen0 ones; sort_mark_list must sort all
            // of them (above 8,192 items per heap, AVX2 vxsort packs addresses
            // relative to the range it is given). Rounds of plain survivors
            // first let the mark list grow past 8,192 entries per heap. With
            // DATAS at one heap and DOTNET_GCgen0size=0x8000000 the GC keeps
            // the mark list and reaches the AVX2 sort (a Release runtime
            // without the fix in sort_mark_list crashes here).
            const int n = 12_000;
            for (int round = 0; round < 4; round++)
            {
                var warm = new Leaf[n * 2];
                for (int i = 0; i < warm.Length; i++)
                {
                    warm[i] = new Leaf { Value = i };
                }
                GC.Collect(0);
                GC.KeepAlive(warm);
            }
            for (int round = 0; round < 8; round++)
            {
                var inFlow = new Leaf[n];
                var outside = new Leaf[n];
                for (int i = 0; i < n; i++)
                {
                    outside[i] = new Leaf { Value = -i - 1 };
                }
                using (Begin())
                {
                    for (int i = 0; i < n; i++)
                    {
                        inFlow[i] = new Leaf { Value = i + 1 };
                    }
                }
                // Dead gen0 bytes, so that the GC keeps the mark list (it
                // gives up when the list exceeds 1/256 of the ephemeral bytes).
                for (int i = 0; i < 48_000; i++)
                {
                    s_sink = new byte[1000];
                }
                GC.Collect(0);
                Churn();
                GC.Collect(0);
                for (int i = 0; i < n; i++)
                {
                    if (inFlow[i] == null || inFlow[i].Value != i + 1 || outside[i] == null || outside[i].Value != -i - 1)
                    {
                        throw new TestFailure("mark-list-wide: round " + round + " object " + i + " corrupted or missing");
                    }
                }
            }
        }, ref failures);

        Run("outer-context-released", only, () =>
        {
            // After Dispose the context put back on the thread must not refer into the
            // flow's arena (for example through the AsyncLocal's change-notification
            // array): a flow whose objects are all dead is released whole.
            // A fresh context chain (a thread started without the caller's context),
            // which is alive with the context Dispose put back while the GC runs.
            GC.Collect();
            long released = C(90), folded = C(91);
            using var done = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var t = new Thread(() =>
            {
                AllocateInFlow();
                done.Set();
                release.Wait();
            });
            t.UnsafeStart();
            done.Wait();
            GC.Collect(0);
            release.Set();
            t.Join();
            if (s_enabled)
            {
                // The flow's blocks may be in a shared region that another open flow
                // on the same heap still lists: the region is then decided at a later
                // collection (R3). Wait for the decision (counter 90 released, 91
                // folded), at most 8 collections.
                int collections = 0;
                while ((C(90) == released) && (C(91) == folded) && (collections < 8))
                {
                    GC.Collect(0);
                    collections++;
                }
                Require(C(91) == folded, "outer-context-released: the flow's region was folded (something outside refers into it)");
                Require(C(90) > released, "outer-context-released: the flow's region was not decided within 8 collections");
            }
        }, ref failures);

        Run("pending-budget-bounds", only, () =>
        {
            // Review D2: the pending budget (gauges 181-183: last, smallest, largest at a
            // GC start) is at least one allocation quantum, ordered, and under a heap hard
            // limit never above a quarter of the limit (a quarter of the room left).
            long last = C(181), least = C(182), most = C(183);
            Console.WriteLine("  pending-budget-bounds: last " + (last >> 10) + " KB, smallest " + (least >> 10) + " KB, largest " + (most >> 10) + " KB");
            if (s_enabled && most != 0)
            {
                Require(least >= 8 * 1024 && least <= last && last <= most, "pending-budget-bounds: the budget gauges are out of order or below one quantum");
                string? limit = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit");
                if (limit != null)
                {
                    long hard = Convert.ToInt64(limit, 16);
                    Require(most <= hard / 4 + 64 * 1024, "pending-budget-bounds: the budget exceeded a quarter of the hard limit (" + (most >> 20) + " MB of " + (hard >> 20) + " MB)");
                }
            }
        }, ref failures);

        Run("surplus-return", only, () =>
        {
            // Server GC: while flows take regions, the decommit surplus beyond one gradual
            // step goes back to the free lists (counter 200; large regions 209), unless
            // GCArenaFlowReturnSurplus=0. Rounds of 64 flows of 1 MB each (a private region
            // each), with large arrays dropped so that large regions are freed too.
            long returned = C(200), large = C(209);
            for (int round = 0; round < 12; round++)
            {
                var tasks = new Task[64];
                for (int i = 0; i < tasks.Length; i++)
                {
                    tasks[i] = Task.Run(() =>
                    {
                        using (Begin())
                        {
                            for (int b = 0; b < 32; b++)
                            {
                                s_sink = new byte[32_000];
                            }
                        }
                    });
                }
                Task.WaitAll(tasks);
                for (int i = 0; i < 4; i++)
                {
                    s_sink = new byte[3 * 1024 * 1024];
                }
                s_sink = null;
                // The large object heap is collected only by gen2 GCs (its empty regions
                // then become free large regions).
                GC.Collect((round % 3) == 2 ? 2 : 0);
            }
            GC.Collect(1);
            long got = C(200) - returned, gotLarge = C(209) - large;
            bool off = Environment.GetEnvironmentVariable("DOTNET_GCArenaFlowReturnSurplus") == "0";
            Console.WriteLine("  surplus-return: returned to free lists " + (got >> 20) + " MB (large regions " + (gotLarge >> 20) + " MB), server GC " + System.Runtime.GCSettings.IsServerGC + ", switch " + (off ? "off" : "on"));
            // GCArenaPoisonReset quarantines released regions instead of freeing them: no
            // surplus forms, so nothing need be returned (only "none when off" is checked).
            bool poison = Environment.GetEnvironmentVariable("DOTNET_GCArenaPoisonReset") is string pr && pr != "0";
            if (s_enabled && System.Runtime.GCSettings.IsServerGC && !(poison && !off))
            {
                Require(off ? (got == 0) : (got > 0), off ? "surplus-return: regions were returned with GCArenaFlowReturnSurplus=0" : "surplus-return: no region was returned from the decommit list (counter 200)");
            }
            if (!System.Runtime.GCSettings.IsServerGC)
            {
                Require(got == 0, "surplus-return: workstation GC returned regions (server GC only)");
            }
            // Large regions reach the decommit list only by ageing or under memory pressure,
            // and neither is given back.
            Require(gotLarge == 0, "surplus-return: a large region was given back from the decommit list");
        }, ref failures);

        Run("shared-escape-old", only, () =>
        {
            // R1: a flow that holds only shared blocks stores one of its objects into
            // an old array; gen0 and gen1 GCs with the flow open and after it closed;
            // the holder reads the right contents after churn.
            GC.Collect();
            GC.Collect();
            long blocks = C(SharedBlocks), private0 = C(5);
            using (Begin())
            {
                s_sharedOld[0] = Payload.Make(901, 8);
                if (s_enabled)
                {
                    Require(C(SharedBlocks) > blocks, "shared-escape-old: the flow took no shared block");
                }
                GC.Collect(0);
                Churn();
                GC.Collect(1);
                Churn();
                Payload.Check(s_sharedOld[0], 901, 8, "shared-escape-old (open)");
            }
            for (int i = 0; i < 3; i++)
            {
                GC.Collect(0);
                Churn();
                GC.Collect(1);
                Churn();
            }
            Payload.Check(s_sharedOld[0], 901, 8, "shared-escape-old (closed)");
            s_sharedOld[0] = null;
        }, ref failures);

        Run("shared-walk-gen0-child", only, () =>
        {
            // R1 (mark and relocate walks over shared regions): an object in a shared
            // region is the only referrer of a gen0 object across a gen0 GC and a
            // compacting gen0 GC, with the flow open; then after it closed.
            GC.Collect();
            long blocks = C(SharedBlocks);
            Leaf h = HolderInFlow(out IDisposable scope);
            try
            {
                if (s_enabled)
                {
                    Require(C(SharedBlocks) > blocks, "shared-walk-gen0-child: the flow took no shared block");
                }
                GC.Collect(0);
                Churn(1);
                CheckHolder(h, "shared-walk-gen0-child (gen0 GC)");
                GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: true);
                Churn(1);
                CheckHolder(h, "shared-walk-gen0-child (compacting GC)");
            }
            finally
            {
                scope.Dispose();
            }
            GC.Collect(0);
            Churn();
            GC.Collect(1);
            CheckHolder(h, "shared-walk-gen0-child (closed)");
        }, ref failures);

        Run("sized-flow-private", only, () =>
        {
            // (d) A size hint at or above the shared limit: the flow takes private
            // regions from the start, never a shared block, and is not hybrid; the
            // same work without a hint starts shared and becomes hybrid.
            MethodInfo sized = s_flowType.GetMethod("BeginSized", BindingFlags.NonPublic | BindingFlags.Static);
            PropertyInfo bytesProp = s_flowType.GetProperty("BytesAllocated", BindingFlags.NonPublic | BindingFlags.Instance);
            Require(sized != null && bytesProp != null, "sized-flow-private: BeginSized or BytesAllocated not found");
            var kept = new List<Payload>();
            long blocks = C(SharedBlocks), hinted = C(152), hybrid = C(150);
            object scope = sized.Invoke(null, new object[] { 1L << 20 });
            using ((IDisposable)scope ?? new NoScope())
            {
                for (int i = 0; i < 40; i++)
                {
                    kept.Add(Payload.Make(2000 + i * 4, 64));
                }
            }
            long bytes = scope != null ? (long)bytesProp.GetValue(scope) : 0;
            if (s_enabled)
            {
                Require(C(SharedBlocks) == blocks, "sized-flow-private: a hinted flow took a shared block");
                Require(C(152) > hinted, "sized-flow-private: the hinted flow was not counted as private");
                Require(C(150) == hybrid, "sized-flow-private: the hinted flow became hybrid");
                Require(bytes >= 40 * 3 * 64 * 8, "sized-flow-private: BytesAllocated " + bytes + " is less than the flow allocated");
            }
            using (Begin())
            {
                for (int i = 0; i < 40; i++)
                {
                    kept.Add(Payload.Make(3000 + i * 4, 64));
                }
            }
            if (s_enabled)
            {
                Require(C(150) > hybrid, "sized-flow-private: the unhinted flow did not become hybrid");
            }
            GC.Collect(0);
            Churn();
            for (int i = 0; i < 40; i++)
            {
                Payload.Check(kept[i], 2000 + i * 4, 64, "sized-flow-private hinted");
                Payload.Check(kept[40 + i], 3000 + i * 4, 64, "sized-flow-private unhinted");
            }
        }, ref failures);

        Run("shared-many-flows", only, () =>
        {
            // R2/R6: many flows on many threads share regions across GCs; no
            // condemned shared region may have a user (counter 103 stays 0).
            long checkFolds = C(SharedCheckFolds);
            var results = new ConcurrentBag<Payload>();
            for (int round = 0; round < 6; round++)
            {
                Task<Payload>[] tasks = new Task<Payload>[64];
                for (int i = 0; i < tasks.Length; i++)
                {
                    long id = round * 1000 + i * 4;
                    tasks[i] = Task.Run(() => SharedWorker(id, 3));
                }
                GC.Collect(0);
                Task.WaitAll(tasks);
                for (int i = 0; i < tasks.Length; i++)
                {
                    results.Add(tasks[i].Result);
                }
                GC.Collect(0);
            }
            Churn();
            GC.Collect(1);
            foreach (Payload p in results)
            {
                long id = p.Id / 10;
                Payload.Check(p, id, 4, "shared-many-flows");
                Payload.Check((Payload)p.Extra, id + 1, 2, "shared-many-flows extra");
            }
            Require(C(SharedCheckFolds) == checkFolds, "shared-many-flows: a condemned shared region still had a user (R6)");
        }, ref failures);

        Run("shared-parked-fold", only, () =>
        {
            // R3/R4: one flow parked past the limit while others allocate from the same
            // shared regions on several threads across the fold.
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            long folded = C(SharedFolded);
            Task<Payload> parked = Parked(gate, 700);
            var others = new List<Task<Payload>>();
            for (int g = 0; g < 8; g++)
            {
                for (int i = 0; i < 16; i++)
                {
                    long id = 800 + g * 100 + i * 4;
                    others.Add(Task.Run(() => SharedWorker(id, 2)));
                }
                GC.Collect(0);
            }
            gate.SetResult(1);
            Payload p = parked.GetAwaiter().GetResult();
            Task.WaitAll(others.ToArray());
            Churn();
            GC.Collect(1);
            Payload.Check(p, 700, 4, "shared-parked-fold parked");
            Payload.Check((Payload)p.Extra, 701, 4, "shared-parked-fold parked late");
            foreach (Task<Payload> t in others)
            {
                long id = t.Result.Id / 10;
                Payload.Check(t.Result, id, 4, "shared-parked-fold other");
            }
            if (s_enabled)
            {
                Require(C(SharedFolded) > folded, "shared-parked-fold: no shared region was folded at the park limit");
            }
        }, ref failures);

        Run("shared-attached-bounded", only, () =>
        {
            // R3: a flow that never detaches takes a block from each new shared region;
            // regions held by it are folded at the park limit, so the number in place
            // stays bounded.
            GC.Collect();
            long maxInPlace = 0;
            long foldedBefore = C(SharedFolded);
            var kept = new List<Payload>();
            using (Begin())
            {
                for (int i = 0; i < 24; i++)
                {
                    kept.Add(Payload.Make(1200 + i * 4, 2));
                    GC.Collect(0);
                    maxInPlace = Math.Max(maxInPlace, SharedInPlace());
                }
                for (int i = 0; i < kept.Count; i++)
                {
                    Payload.Check(kept[i], 1200 + i * 4, 2, "shared-attached-bounded");
                }
            }
            Console.WriteLine("  shared-attached-bounded: most shared regions in place " + maxInPlace);
            if (s_enabled)
            {
                // The park limit (4 GCs) folds the regions the attached flow holds:
                // at most park limit + 2 in place, and at least one such fold.
                Require(C(SharedFolded) > foldedBefore, "shared-attached-bounded: no shared region held by the attached flow was folded");
                Require(maxInPlace <= 6, "shared-attached-bounded: shared regions in place grew to " + maxInPlace);
            }
        }, ref failures);

        Run("leaked-flow-closed", only, () =>
        {
            // A scope never disposed (no finalizer): the GC closes its flow after the
            // park limit, and a late Dispose is harmless.
            long closed = C(ClosedParked);
            LeakFlow();
            for (int i = 0; i < 8; i++)
            {
                GC.Collect(0);
            }
            if (s_enabled)
            {
                Require(C(ClosedParked) > closed, "leaked-flow-closed: the leaked flow was not closed");
            }
            ((IDisposable)s_leaked)?.Dispose();
            s_leaked = null;
            Churn();
        }, ref failures);

        Run("large-objects", only, () =>
        {
            Payload p = LargeObjects().GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 90, 16, "large-objects");
            object[] pair = (object[])p.Extra;
            long[] big = (long[])pair[0];
            for (int i = 0; i < big.Length; i++)
            {
                Require(big[i] == i * 7, "large-objects: big array");
            }
            Payload[] refs = (Payload[])pair[1];
            for (int i = 0; i < 64; i++)
            {
                Payload.Check(refs[i * 300], 9000 + i, 4, "large-objects ref " + i);
            }
        }, ref failures);

        Run("never-disposed", only, () =>
        {
            long closed = C(FlowsClosed);
            NeverDisposed().GetAwaiter().GetResult();
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Churn(1);
            if (s_enabled)
            {
                Require(C(FlowsClosed) > closed, "never-disposed: the finalizer did not close the flow");
            }
        }, ref failures);

        Run("disposed-twice", only, () =>
        {
            long closed = C(FlowsClosed);
            IDisposable scope = Begin();
            Payload p = Payload.Make(96, 8);
            scope.Dispose();
            scope.Dispose();
            long closedDelta = C(FlowsClosed) - closed;
            Churn(1);
            Payload.Check(p, 96, 8, "disposed-twice");
            if (s_enabled)
            {
                Require(closedDelta == 1, "disposed-twice: closed " + closedDelta + " times");
            }
        }, ref failures);

        Run("parked-10000", only, () =>
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = new Task<Payload>[10000];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Parked(gate, 100000 + i * 2);
            }
            long parkedFolds = C(FoldedParkedGcs) + C(FoldedParkedCap);
            for (int i = 0; i < 6; i++)
            {
                GC.Collect(0);
            }
            Churn(1);
            gate.SetResult(1);
            Payload[] results = Task.WhenAll(tasks).GetAwaiter().GetResult();
            Churn();
            for (int i = 0; i < results.Length; i++)
            {
                Payload.Check(results[i], 100000 + i * 2, 4, "parked-10000 " + i);
                Payload.Check((Payload)results[i].Extra, 100000 + i * 2 + 1, 4, "parked-10000 late " + i);
            }
            Console.WriteLine("  parked-10000: parked folds " + (C(FoldedParkedGcs) + C(FoldedParkedCap) - parkedFolds));
        }, ref failures);

        Run("parked-many-gcs", only, () =>
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            // A small flow lives in shared blocks (GCArenaFlowShared): its region is
            // folded by the shared-region park rule (counter 109) instead.
            long folds = C(FoldedParkedGcs) + C(SharedFolded);
            Task<Payload> t = Parked(gate, 200000);
            for (int i = 0; i < 10; i++)
            {
                GC.Collect(0);
            }
            gate.SetResult(1);
            Payload p = t.GetAwaiter().GetResult();
            Churn();
            Payload.Check(p, 200000, 4, "parked-many-gcs");
            Payload.Check((Payload)p.Extra, 200001, 4, "parked-many-gcs late");
            if (s_enabled)
            {
                Require(C(FoldedParkedGcs) + C(SharedFolded) > folds, "parked-many-gcs: the parked flow was not folded");
            }
        }, ref failures);

        Run("thread-retiring", only, () =>
        {
            ThreadRetiring().GetAwaiter().GetResult();
            Churn();
            Payload.Check(s_threadResult, 97, 8, "thread-retiring");
        }, ref failures);

        Console.WriteLine("GCs: gen0 " + GC.CollectionCount(0) + ", gen1 " + GC.CollectionCount(1) + ", gen2 " + GC.CollectionCount(2));
        Console.Write("counters:");
        foreach (int id in s_reportIds)
        {
            Console.Write(" " + id + "=" + C(id));
        }
        Console.WriteLine();

        if (s_enabled && C(FlowsBegun) == 0)
        {
            Console.WriteLine("FAIL: no flow began");
            failures++;
        }
        if (s_countMode && C(SafeMisses) != 0)
        {
            Console.WriteLine("FAIL: the oracle counted " + C(SafeMisses) + " missed escapes");
            failures++;
        }

        Console.WriteLine(failures == 0 ? "PASSED" : ("FAILED " + failures));
        return failures == 0 ? 100 : 1;
    }

    // --- deliberate violations (Checked runtime, DOTNET_GCArenaFlowForceRelease=1) ---

    private static Payload s_violateStatic;
    private static readonly Payload[] s_violateOld = new Payload[1];
    private static GCHandle s_violateHandle;
    private static Payload s_violateOtherFlow;

    private static async Task ViolateBody(string kind, IDisposable other)
    {
        using (Begin())
        {
            await Task.Yield();
            Payload p = Payload.Make(777, 8);
            switch (kind)
            {
                case "heap":
                    s_violateStatic = p;
                    break;
                case "old":
                    s_violateOld[0] = p;
                    break;
                case "handle":
                    s_violateHandle = GCHandle.Alloc(p);
                    break;
                case "other-flow":
                    s_violateOtherFlow = p;
                    break;
                default:
                    throw new TestFailure("unknown violate kind " + kind);
            }
        }
    }

    // In its own frame, so that no stack slot of Violate (tier 0 keeps
    // temporaries) holds the flow's task across the deciding GC.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunViolateBody(string kind)
    {
        if (kind == "shared-referrer")
        {
            // The oracle's walk of shared regions as referrers (R1): flow B stays
            // attached with a holder in a shared block; flow A, past the shared
            // limit, has its payload in a private region and stores it into B's
            // holder; the forced release of A's region must be reported with a
            // shared-region referrer (counting mode: FOLDED, exit 100).
            using var ready = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var t = new Thread(() =>
            {
                using (Begin())
                {
                    s_sharedHolder = new Leaf { Value = 1 };
                    ready.Set();
                    go.Wait();
                }
            });
            t.UnsafeStart();
            ready.Wait();
            using (Begin())
            {
                for (int i = 0; i < 100; i++)
                {
                    s_sink = new byte[1000];
                }
                s_sink = null;
                s_sharedHolder.Ref = Payload.Make(777, 8);
            }
            long misses = C(SafeMisses);
            GC.Collect(0);
            Churn();
            Payload.Check((Payload)s_sharedHolder.Ref, 777, 8, "violate shared-referrer");
            go.Set();
            t.Join();
            bool counted = C(SafeMisses) > misses;
            Console.WriteLine(counted ? "FOLDED: the oracle counted the reachable object and folded its region" : "INTACT: nothing was counted");
            Environment.Exit(counted ? 100 : 1);
        }
        if (kind == "shared-keep-block" || kind == "shared-unlist")
        {
            // Run with DOTNET_GCArenaSharedHook=1 or 2 (Checked): the process must
            // stop with ARENA SHARED REGION IN USE or ARENA SHARED LIST DANGLING.
            SharedHookBody();
            Console.WriteLine("NOT CAUGHT: the broken shared-region rule went unnoticed");
            Environment.Exit(1);
        }
        if (kind == "old-nobarrier")
        {
            // A missed card, made by hand, in a flow with no await (nothing
            // else of the flow stays reachable): the store into the gen2
            // array skips the write barrier, so marking does not see it and
            // the region has nothing marked; only the oracle (which reads
            // every older object) finds the reference.
            using (Begin())
            {
                Payload p = Payload.Make(777, 8);
                Unsafe.As<Payload[], IntPtr[]>(ref Unsafe.AsRef(in s_violateOld))[0] = Unsafe.As<Payload, IntPtr>(ref p);
            }
            return;
        }
        ViolateBody(kind, null).GetAwaiter().GetResult();
    }

    // A flow begun and closed before the violation: statics created lazily on
    // first use inside a flow (Checked CoreLib's Debug.Assert in
    // ExecutionContext.SetLocalValue creates EqualityComparer<IAsyncLocal>.Default)
    // land in this flow's region, which they keep, and not in the violation's.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WarmFlow()
    {
        using (Begin())
        {
            s_sink = Payload.Make(1, 1);
        }
        s_sink = null;
    }

    private static int Violate(string kind)
    {
        WarmFlow();
        GC.Collect();
        long misses = C(SafeMisses);
        if (Environment.GetEnvironmentVariable("DOTNET_GCArenaFlowFoldDiag") == "1")
        {
            foreach (Type t in new[] { typeof(Payload), typeof(long[]), typeof(string), typeof(Leaf), typeof(ExecutionContext),
                typeof(object).Assembly.GetType("System.Runtime.ArenaFlowScope")!, typeof(object).Assembly.GetType("System.Threading.IAsyncLocal")!.MakeArrayType(),
                typeof(object).Assembly.GetType("System.Threading.AsyncLocalValueMap+OneElementAsyncLocalValueMap")!,
                typeof(object).Assembly.GetType("System.Threading.AsyncLocalValueMap+TwoElementAsyncLocalValueMap")!,
                typeof(object).Assembly.GetType("System.Threading.AsyncLocalValueMap+ThreeElementAsyncLocalValueMap")!,
                typeof(object).Assembly.GetType("System.Threading.AsyncLocalValueMap+FourElementAsyncLocalValueMap")! })
            {
                Console.Error.WriteLine("MT " + t.TypeHandle.Value.ToString("x") + " " + t.FullName);
            }
        }
        RunViolateBody(kind);
        // The GC that decides the retired arena: with the forced release it
        // releases the region although the object is reachable.
        GC.Collect(0);
        if (Environment.GetEnvironmentVariable("DOTNET_GCArenaFlowFoldDiag") == "1" && C(149) != 0)
        {
            Type kept = Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr((IntPtr)C(149)));
            Console.WriteLine("  violate: the folded region was kept by a " + kept);
        }
        Console.WriteLine("  violate: regions released " + C(90) + ", folded " + C(91) + ", oracle checks " + C(97) + ", misses " + (C(SafeMisses) - misses));
        Churn();
        Payload p = kind switch
        {
            "heap" => s_violateStatic,
            "old" or "old-nobarrier" => s_violateOld[0],
            "handle" => (Payload)s_violateHandle.Target,
            _ => s_violateOtherFlow,
        };
        if (s_countMode && C(SafeMisses) > misses)
        {
            Payload.Check(p, 777, 8, "violate " + kind);
            Console.WriteLine("FOLDED: the oracle counted the reachable object and folded its region");
            return 100;
        }
        try
        {
            Payload.Check(p, 777, 8, "violate " + kind);
            Console.WriteLine("INTACT: the object survived (no forced release, or the region was not reused yet)");
            return 1;
        }
        catch (TestFailure e)
        {
            Console.WriteLine("CORRUPTED: " + e.Message);
            return 1;
        }
    }
}
