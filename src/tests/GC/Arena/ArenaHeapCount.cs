// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes while server GC's dynamic adaptation (DATAS) changes the heap
// count. Worker threads keep scopes opening and closing (some held open across
// other threads' GCs, some escaping) while load threads allocate outside scopes
// in phases that rise and fall, so DATAS grows and shrinks the heap count while
// scopes are open and cached regions sit on heaps being retired (the GC
// re-homes them, counter 15).
//
// Checks: every scope's objects are intact before its close; every escaped
// object (folded into gen0) is intact at every later check; objects of a scope
// held open across other threads' GCs are intact afterwards. The heap count is
// read from the GC's own GCGlobalHeapHistory events (NumHeaps). The test makes
// the count change in both directions itself: DOTNET_GCDTargetTCP (set to 28
// by ArenaHeapCount.csproj) gives DATAS a throughput-cost target that the
// high-load phases exceed (so it adds heaps) and the low-load phases stay far
// below (so it removes them). The run fails unless the heap count both grew
// and shrank and arena states were re-homed (counter 15), so it cannot pass
// vacuously.
//
// Needs DOTNET_gcServer=1 DOTNET_gcConcurrent=0, DOTNET_GCArenaScopes=1 and DOTNET_GCDTargetTCP;
// DATAS on (the default). Run with DOTNET_GCArenaVerifyClose=1 (aborts on a
// miss) or =2 (counters 52 and 53 must stay 0), and DOTNET_HeapVerify=1 on
// Checked.
//
// Args: --seconds N (60), --threads N (12), --phase-ms N (4000).
// Exit 100 on success.

using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class Node
{
    public Node Next;
    public long Value;
    public int[] Data;
}

internal sealed class HeapCountListener : EventListener
{
    private readonly object _lock = new object();
    private int _last = -1;
    public int Changes;
    public int Grew;
    public int Shrank;
    public int Events;
    public int Min = int.MaxValue;
    public int Max;
    public readonly List<string> History = new List<string>();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if ((e.EventName == null) || !e.EventName.StartsWith("GCGlobalHeapHistory", StringComparison.Ordinal) ||
            (e.PayloadNames == null))
        {
            return;
        }

        int index = e.PayloadNames.IndexOf("NumHeaps");
        if (index < 0)
        {
            return;
        }

        int heaps = Convert.ToInt32(e.Payload[index]);
        lock (_lock)
        {
            Events++;
            Min = Math.Min(Min, heaps);
            Max = Math.Max(Max, heaps);
            if ((_last >= 0) && (heaps != _last))
            {
                Changes++;
                if (heaps > _last) Grew++; else Shrank++;
                if (History.Count < 64)
                {
                    History.Add($"{_last}->{heaps}@{Program.ElapsedMs}ms");
                }
            }
            _last = heaps;
        }
    }
}

// The wrong-hint bound's rule (gc_heap::arena_note_close, arena_enter), kept by a worker from what it sees
// itself: whether each of its enters opened, and how each scope it closed ended. A scope that held objects
// ends in one of three ways: it resets, it folds at its close (an escape, or the close check found a root),
// or a collection takes it (it is folded at a collection's start, or spilled at a background GC's gate).
// Only the first two are recorded in the thread's history; a fold a collection forces is not a wrong hint
// and records nothing (owner's decision, 2026-12-12). A scope that allocated nothing records nothing either.
// The rule: the last 16 recorded closes, one bit each; more than 2 folded makes the next 1,024 enters inert,
// and the history starts empty after the last of them.
//
// The worker requires every enter to open, or to be inert by the bound, exactly when its own copy of the
// rule says so. It also holds the GC's record of the thread's history against what it saw, close by close
// (GC_ARENA_NOTED_FOLDS, GC_ARENA_NOTED_RESETS): one reset recorded for a scope it saw reset, one fold for a
// scope that folded at its close, nothing for a scope a collection took and nothing for one in which the
// thread allocated nothing. What the worker sees does not come from those two counts: the reset is
// GC_ARENA_LAST_CLOSE_RESET, the collection is GC_ARENA_COLLECTION_FOLDS, and "allocated nothing" is the
// thread's own allocated bytes. An enter a background GC made inert, or that found a scope open, is not the
// bound's (GC_ARENA_LAST_ENTER; the GC tests both before the pause, which does not advance).
internal sealed class Bound
{
    // GC_ARENA_LAST_ENTER values (gc/gcinterface.h).
    private const long EnterBound = 2;

    private ushort _history;
    private int _pauseLeft;
    // At the last look: the GC's counts for this thread, and the thread's allocated bytes before the enter.
    private long _folds, _resets, _taken, _bytes;
    public long Enters, Inert, Pauses, OtherInert;
    // What the worker saw of its closes: resets, folds at the close, scopes a collection took, empty ones.
    public long SawReset, OwnFolds, CollectionFolds, EmptyCloses;
    public string Failure;

    // Once, on the thread, before its first enter here: what the GC has recorded for it so far (nothing, for
    // a new thread). The history is taken as empty.
    public void Start(long folds, long resets, long taken)
    {
        _folds = folds;
        _resets = resets;
        _taken = taken;
    }

    // After an enter: whether it opened a scope, the GC's reason (0: the thread has no arena state yet), and
    // the thread's allocated bytes just before the enter.
    public void Enter(bool entered, long reason, long allocatedBefore)
    {
        _bytes = allocatedBefore;
        if (!entered && (reason != EnterBound))
        {
            OtherInert++;
            return;
        }
        Enters++;
        bool opens = true;
        if (_pauseLeft != 0)
        {
            if (--_pauseLeft == 0)
            {
                _history = 0;
            }
            Inert++;
            opens = false;
        }
        if ((entered != opens) && (Failure == null))
        {
            Failure = $"an enter {(entered ? "opened a scope" : "was inert by the wrong-hint bound")}, but by the bound's rule it " +
                      $"{(opens ? "opens one" : "is inert")}: last 16 recorded closes {Convert.ToString(_history, 2).PadLeft(16, '0')}, {_pauseLeft} enters of a pause left";
        }
    }

    // After the exit of a scope that opened: whether it reset (GC_ARENA_LAST_CLOSE_RESET), the thread's
    // allocated bytes now, and the GC's three counts for the thread.
    public void Close(bool reset, long allocatedNow, long folds, long resets, long taken)
    {
        long recordedFolds = folds - _folds, recordedResets = resets - _resets, took = takenCount(taken);
        _folds = folds;
        _resets = resets;
        bool allocated = allocatedNow != _bytes;
        long wantFolds = 0, wantResets = 0;
        string saw;
        if (took != 0)
        {
            CollectionFolds++;
            saw = "was taken by a collection";
            if (reset && (Failure == null))
            {
                Failure = "a scope a collection took (GC_ARENA_COLLECTION_FOLDS) was reset at its close";
            }
        }
        else if (!allocated)
        {
            EmptyCloses++;
            saw = "allocated nothing";
        }
        else if (reset)
        {
            SawReset++;
            wantResets = 1;
            saw = "was reset";
            Record(false);
        }
        else
        {
            OwnFolds++;
            wantFolds = 1;
            saw = "folded at its close";
            Record(true);
        }
        if (((recordedFolds != wantFolds) || (recordedResets != wantResets) || (took > 1)) && (Failure == null))
        {
            Failure = $"a scope {saw}, and the GC recorded {recordedFolds} folds and {recordedResets} resets in the thread's wrong-hint history " +
                      $"(expected {wantFolds} and {wantResets}; {took} scopes taken by a collection)";
        }
    }

    private long takenCount(long taken)
    {
        long d = taken - _taken;
        _taken = taken;
        return d;
    }

    private void Record(bool folded)
    {
        _history = (ushort)((_history << 1) | (folded ? 1 : 0));
        if (System.Numerics.BitOperations.PopCount(_history) > 2)
        {
            Pauses++;
            _pauseLeft = 1024;
        }
    }
}

internal static class Program
{
    // Every worker keeps the wrong-hint bound's rule (Bound) for its own scopes.
    private static Bound[] s_bounds;

    // After every enter and every exit: the thread's arena state is on a heap in service. A heap count
    // change that takes a heap out of service must move every arena state on it to a heap that stays
    // (gc_heap::arena_rehome); a state left behind would be found here by its own thread at its next scope.
    private static void CheckInService(int id, string when)
    {
        if (s_getCounter(-13) != 1)
        {
            Fail($"thread {id}: after {when} its arena state is on a heap that is not in service (GC_ARENA_STATE_HEAP_IN_SERVICE)");
        }
    }

    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private static long C(int id) => s_getCounter(id);

    private static readonly System.Diagnostics.Stopwatch s_clock = System.Diagnostics.Stopwatch.StartNew();
    internal static long ElapsedMs => s_clock.ElapsedMilliseconds;

    private static volatile bool s_stop;
    private static bool s_oracle;
    // DOTNET_HeapVerify: every GC also walks the heap, so the load keeps a
    // smaller heap (a GC's cost must be able to fall below the DATAS target).
    private static bool s_heapVerify;
    private static volatile bool s_high = true;
    private static volatile string s_failure;

    // Escaped objects: stored into this (older) array from inside scopes, so
    // the write barrier records the escape and the scope folds.
    private const int EscapeSlots = 4096;
    private static readonly Node[] s_escaped = new Node[EscapeSlots];
    private static readonly long[] s_escapedSum = new long[EscapeSlots];
    private static readonly object s_escapeLock = new object();

    private static long s_scopes;
    private static long s_held;
    private static long s_escapes;

    private static void Fail(string what)
    {
        if (s_failure == null)
        {
            s_failure = what;
        }
        s_stop = true;
    }

    private static Node Build(int count, long seed)
    {
        Node head = null;
        for (int i = 0; i < count; i++)
        {
            var n = new Node { Next = head, Value = seed + i, Data = new int[8] };
            for (int j = 0; j < n.Data.Length; j++)
            {
                n.Data[j] = (int)(seed + i + j);
            }
            head = n;
        }
        return head;
    }

    private static long Sum(Node n)
    {
        long s = 0;
        for (; n != null; n = n.Next)
        {
            s = (s * 31) + n.Value;
            for (int j = 0; j < n.Data.Length; j++)
            {
                s += n.Data[j];
            }
        }
        return s;
    }

    private static void CheckEscaped(string when)
    {
        lock (s_escapeLock)
        {
            for (int i = 0; i < EscapeSlots; i++)
            {
                Node n = s_escaped[i];
                if ((n != null) && (Sum(n) != s_escapedSum[i]))
                {
                    Fail($"escaped object {i} corrupt ({when})");
                    return;
                }
            }
        }
    }

    // Control scopes that reset (small arrays passed to a method that is not
    // inlined, so the JIT cannot allocate them on the stack: an empty close is
    // not a reset). They keep a thread's folds within the wrong-hint bound
    // (gc_heap::arena_note_close: more than 2 of the last 16 closes folded
    // pauses the thread).
    private static void ControlScopes(int count, Bound bound, int id)
    {
        for (int i = 0; i < count; i++)
        {
            ControlScope(i, bound, id);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlScope(int i, Bound bound, int id)
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        bool entered = s_enter();
        bound.Enter(entered, s_getCounter(-9), allocated);
        CheckInService(id, "an enter");
        for (int k = 0; k < 4; k++)
        {
            ControlTouch(new byte[64 + ((i + k) & 15)]);
        }
        if (entered)
        {
            s_exit();
            bound.Close(s_getCounter(-5) == 1, GC.GetAllocatedBytesForCurrentThread(), s_getCounter(-10), s_getCounter(-11), s_getCounter(-12));
            CheckInService(id, "an exit");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlTouch(object o)
    {
    }

    private static void Worker(int id)
    {
        var bound = new Bound();
        bound.Start(s_getCounter(-10), s_getCounter(-11), s_getCounter(-12));
        s_bounds[id] = bound;
        var rng = new Random(1000 + id);
        var keep = new object[64];
        int keepIndex = 0;
        long iteration = 0;

        while (!s_stop)
        {

            iteration++;
            long seed = (id * 1_000_000_000L) + iteration;
            int count = 200 + rng.Next(400);
            bool hold = rng.Next(64) == 0;
            bool escape = rng.Next(100) == 0;

            long allocated = GC.GetAllocatedBytesForCurrentThread();
            bool entered = s_enter();
            bound.Enter(entered, s_getCounter(-9), allocated);
            CheckInService(id, "an enter");
            Node graph = Build(count, seed);
            long expected = Sum(graph);
            if (hold)
            {
                // Held open while other threads allocate and collect.
                Thread.Sleep(2);
                Interlocked.Increment(ref s_held);
            }
            if (escape)
            {
                int slot = rng.Next(EscapeSlots);
                lock (s_escapeLock)
                {
                    s_escaped[slot] = graph;
                    s_escapedSum[slot] = expected;
                }
                Interlocked.Increment(ref s_escapes);
            }
            if (Sum(graph) != expected)
            {
                Fail($"thread {id}: scope graph corrupt before close (hold={hold})");
            }
            graph = null;
            if (entered)
            {
                s_exit();
                bool reset = s_getCounter(-5) == 1;
                bound.Close(reset, GC.GetAllocatedBytesForCurrentThread(), s_getCounter(-10), s_getCounter(-11), s_getCounter(-12));
                CheckInService(id, "an exit");
                // A close that did not reset (an escape, a scope held across a
                // GC, a stack hit) is followed by 15 control scopes: one fold
                // per 16 closes at most.
                if (!reset)
                {
                    ControlScopes(15, bound, id);
                }
            }
            Interlocked.Increment(ref s_scopes);

            // A little ordinary allocation outside scopes (the load threads
            // below make the GC cost that drives the heap count).
            int outside = 2;
            for (int k = 0; k < outside; k++)
            {
                var a = new byte[1024 + rng.Next(8192)];
                if ((k & 7) == 0)
                {
                    keep[keepIndex++ & (keep.Length - 1)] = a;
                }
            }

            if (!s_high)
            {
                // Low phase: scopes keep opening and closing on every thread
                // (so arena states sit on heaps that are about to be retired),
                // slowly.
                Thread.Sleep(5);
            }
            else if (s_oracle)
            {
                // The oracle suspends the runtime and walks the heap at every
                // close; unpaced, those suspensions would leave the load threads
                // no time to make the GC cost that drives the heap count (and
                // the load threads keep fewer survivors, so each walk is short).
                // About 60 checked closes a second leave most of the time to them.
                Thread.Sleep(200);
            }
        }
        GC.KeepAlive(keep);
    }

    // Load outside scopes, independent of how fast scopes run: in a high phase
    // each load thread allocates arrays of 1 to 32 KB as fast as it can and
    // keeps a quarter of them in a ring of survivors, so gen0 GCs are frequent
    // and promote a lot (GC cost above the DATAS target: it adds heaps). In a low
    // phase it drops its survivors and allocates only short-lived garbage, at
    // about a tenth of the rate: GCs keep coming, so DATAS keeps deciding, but
    // each is cheap (cost far below the target: it removes heaps).
    private static void LoadWorker(int id)
    {
        var rng = new Random(5000 + id);
        var ring = new object[(s_oracle || s_heapVerify) ? 512 : 2048];
        int index = 0;
        long sink = 0;
        while (!s_stop)
        {
            if (!s_high)
            {
                if (index != 0)
                {
                    Array.Clear(ring);
                    index = 0;
                }
                for (int k = 0; k < 64; k++)
                {
                    sink += new byte[1024 + rng.Next(7 * 1024)].Length;
                }
                Thread.Sleep(10);
                continue;
            }
            for (int k = 0; k < 256; k++)
            {
                var a = new byte[1024 + rng.Next(31 * 1024)];
                if ((k & 3) == 0)
                {
                    ring[index++ & (ring.Length - 1)] = a;
                }
            }
        }
        GC.KeepAlive(ring);
        GC.KeepAlive(sink);
    }

    private static int Main(string[] args)
    {
        int seconds = 60;
        int threads = 12;
        int phaseMs = 4000;
        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--seconds") && (i + 1 < args.Length))
            {
                seconds = int.Parse(args[++i]);
            }
            else if ((args[i] == "--threads") && (i + 1 < args.Length))
            {
                threads = int.Parse(args[++i]);
            }
            else if ((args[i] == "--phase-ms") && (i + 1 < args.Length))
            {
                phaseMs = int.Parse(args[++i]);
            }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        bool safe =
            GCSettings.IsServerGC &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1";
        if (!safe)
        {
            Console.WriteLine("FAIL: needs DOTNET_gcServer=1 and DOTNET_GCArenaScopes=1");
            return 1;
        }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_GCDTargetTCP")))
        {
            // Without a target DATAS may only ever grow the count on an idle
            // machine, and then no arena state is ever re-homed.
            Console.WriteLine("FAIL: needs DOTNET_GCDTargetTCP (ArenaHeapCount.csproj sets 28) so that the heap count also shrinks");
            return 1;
        }

        string verify = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose");
        // The oracle exists only in Checked and Debug runtimes (counter id -6).
        s_oracle = !string.IsNullOrEmpty(verify) && (verify != "0") && (C(-6) != 0);
        string heapVerify = Environment.GetEnvironmentVariable("DOTNET_HeapVerify");
        s_heapVerify = !string.IsNullOrEmpty(heapVerify) && (heapVerify != "0");

        using var listener = new HeapCountListener();
        long gcBefore = GC.CollectionCount(0);
        long c15 = C(15), c32 = C(32), c42 = C(42), c46 = C(46), c9 = C(9), c52 = C(52), c53 = C(53), c37 = C(37);

        s_bounds = new Bound[threads];
        var workers = new Thread[2 * threads];
        for (int t = 0; t < threads; t++)
        {
            int id = t;
            workers[t] = new Thread(() => Worker(id)) { IsBackground = true };
            workers[t].Start();
            workers[threads + t] = new Thread(() => LoadWorker(id)) { IsBackground = true };
            workers[threads + t].Start();
        }

        long end = ElapsedMs + (seconds * 1000L);
        long nextPhase = ElapsedMs + phaseMs;
        int phases = 0;
        // The run is its stated length, and longer (up to three times) while no arena state has been
        // re-homed yet: a shrink re-homes only the states on the heaps going idle, and about one shrink in
        // 17 finds none there (2 of 34 measured), so a short run with two shrinks can end with nothing
        // exercised.
        while (!s_stop && ((ElapsedMs < end) || ((C(15) == c15) && (ElapsedMs < end + (2 * seconds * 1000L)))))
        {
            Thread.Sleep(50);
            if (ElapsedMs >= nextPhase)
            {
                s_high = !s_high;
                phases++;
                nextPhase = ElapsedMs + (s_high ? phaseMs : 2 * phaseMs);
                CheckEscaped($"phase {phases}");
            }
        }

        s_stop = true;
        foreach (Thread w in workers)
        {
            w.Join();
        }
        GC.Collect();
        CheckEscaped("end");

        Console.WriteLine(
            $"scopes={s_scopes} held={s_held} escapes={s_escapes} phases={phases} gen0GCs={GC.CollectionCount(0) - gcBefore} " +
            $"heapCountEvents={listener.Events} heapCountChanges={listener.Changes} grew={listener.Grew} shrank={listener.Shrank} " +
            $"minHeaps={listener.Min} maxHeaps={listener.Max}");
        Console.WriteLine($"history: {string.Join(" ", listener.History)}");
        Console.WriteLine(
            $"counters: 15(rehomed)={C(15) - c15} 32(reset)={C(32) - c32} 42(escapedCloses)={C(42) - c42} " +
            $"46(escapedGcFolds)={C(46) - c46} 9(gcsInPlace)={C(9) - c9} 37(violations)={C(37) - c37} 52={C(52) - c52} 53={C(53) - c53}");

        if (s_failure != null)
        {
            Console.WriteLine("FAIL: " + s_failure);
            return 1;
        }
        if ((C(52) != c52) || (C(53) != c53))
        {
            Console.WriteLine("FAIL: the oracle counted misses (counters 52/53)");
            return 1;
        }
        if ((listener.Grew == 0) || (listener.Shrank == 0))
        {
            Console.WriteLine($"FAIL: the heap count grew {listener.Grew} and shrank {listener.Shrank} times; both must happen");
            return 3;
        }
        if (C(15) == c15)
        {
            Console.WriteLine("FAIL: not exercised: no arena state was re-homed (counter 15) in a run three times its stated length; no heap count change idled a heap that held an arena state");
            return 3;
        }
        // The wrong-hint bound (gc_heap::arena_note_close) pauses a thread more than 2 of whose last 16
        // recorded closes folded. Every worker kept the rule for its own scopes (Bound): every enter opened
        // or was inert by the bound exactly as the rule says, the GC's record of each thread's history
        // agrees with what the thread saw, counter 74 equals the rule's total, and at most 1 % of the
        // enters, or one pause, were inert.
        long ruleEnters = 0, ruleInert = 0, rulePauses = 0, otherInert = 0, sawReset = 0, ownFolds = 0, collectionFolds = 0;
        string ruleFailure = null;
        foreach (Bound b in s_bounds)
        {
            ruleEnters += b.Enters;
            ruleInert += b.Inert;
            rulePauses += b.Pauses;
            otherInert += b.OtherInert;
            sawReset += b.SawReset;
            ownFolds += b.OwnFolds;
            collectionFolds += b.CollectionFolds;
            ruleFailure ??= b.Failure;
        }
        Console.WriteLine($"the bound's rule: {ruleEnters} enters, {rulePauses} pauses, {ruleInert} inert; {otherInert} enters inert for another reason (a background GC); " +
                          $"the workers saw {sawReset} scopes reset and {ownFolds} fold at their close, each recorded so by the GC, and {collectionFolds} taken by a collection, recorded as nothing");
        if (ruleFailure != null)
        {
            Console.WriteLine("FAIL: " + ruleFailure);
            return 1;
        }
        if (C(74) != ruleInert)
        {
            Console.WriteLine($"FAIL: the wrong-hint bound made {C(74)} enters inert (counter 74); its rule applied to the closes the workers saw gives {ruleInert}");
            return 1;
        }
        if (ruleInert > Math.Max(ruleEnters / 100, 1024))
        {
            Console.WriteLine($"FAIL: the wrong-hint bound made {ruleInert} of {ruleEnters} enters inert, more than 1 % and more than one pause: too few scopes exercised");
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
