// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Benchmark driver for the experimental GC "arena scope" prototype.
//
// One measured run executes a request-like workload on N threads, optionally
// wrapping every iteration in an arena scope (GC._EnterArenaScope /
// GC._ExitArenaScope, bound by reflection; on a runtime without them the
// calls are replaced by inert stubs) and prints one JSON line with GC counts,
// promoted bytes, pause distribution, peak memory and arena counters.
// --scope-size <bytes> (> 0) enters every scope with that size hint
// (GC._EnterArenaScopeSized). With DOTNET_GCArenaReuseAtClose=1 the stricter
// reuse contract applies (no reference of any kind into a scope at close); the
// scoped body below meets it because RunIteration is a NoInlining method that
// returns a primitive, so the scoped loop's frame never holds a scope object.
//
// The arena scope contract: while a scope is open, and at the moment it
// closes, no heap object outside that scope's arena regions may refer to an
// object inside them (stack slots and GC handles are fine); finalizable and
// large objects allocated in the scope count as outside. The code that runs
// inside a scope here (RunIteration and everything it calls) obeys it by
// construction: it allocates only plain object graphs, small arrays and
// strings created with new string(char, n); it reads and writes only objects
// it allocated itself plus primitives in locals; it never writes a static,
// never creates a delegate, never throws, never locks, and only calls methods
// that were JIT-compiled during the unscoped warm-up. Results are returned as
// primitives and checked after the scope is closed.
// The measurement machinery (event listener, heap sampling) runs only on the
// event dispatch thread and the main thread, never inside a scope.

using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

internal sealed class Options
{
    public bool Scope;
    // > 0: scopes are entered with this size hint (GC._EnterArenaScopeSized).
    public int ScopeSize;
    public int Threads = 1;
    public int Iterations = 10000;
    public int Bytes = 100000;
    public int ThinkMs;
    public int Warmup = 100;
    public string Label = "";
}

// A node of the per-iteration object graph.
internal sealed class Node
{
    public Node Next;
    public Node Child;
    public byte[] Data;
    public string Text;
    public long Value;
}

internal static class Workload
{
    // Smallest object sizes on 64-bit, used to account allocated bytes.
    private const int NodeBytes = 56;   // header + MT + 4 refs/long fields
    private const int ArrayOverhead = 24;
    private const int StringOverhead = 22;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Next(ref ulong state)
    {
        // SplitMix64.
        ulong z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public static ulong IterationSeed(int thread, int iteration)
    {
        ulong s = ((ulong)(uint)thread << 32) ^ (uint)iteration ^ 0x5DEECE66DUL;
        return Next(ref s);
    }

    // One request: builds a graph of about `bytes` bytes that stays reachable
    // from locals, optionally sleeps while it is live, then walks it and
    // returns a checksum. Runs inside an arena scope in scope mode, so it must
    // obey the scope contract described at the top of the file.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static long RunIteration(ulong seed, int bytes, int thinkMs)
    {
        ulong s = seed;
        Node head = null;
        long allocated = 0;

        while (allocated < bytes)
        {
            ulong r = Next(ref s);
            Node node = new Node();
            node.Value = (long)(r >> 3);
            allocated += NodeBytes;

            int kind = (int)(r & 15);
            if (kind < 7)
            {
                int len = 64 + (int)((r >> 8) % 961);   // 64..1024
                byte[] data = new byte[len];
                data[0] = (byte)(r >> 16);
                data[len / 2] = (byte)(r >> 24);
                data[len - 1] = (byte)(r >> 32);
                node.Data = data;
                allocated += ArrayOverhead + len;
            }
            else if (kind == 7)
            {
                int len = 8 + (int)((r >> 8) % 120);
                node.Text = new string((char)('a' + (int)((r >> 20) % 26)), len);
                allocated += StringOverhead + 2 * len;
            }
            else if (kind >= 13)
            {
                // A short child chain (tree-ish fan-out from the main list).
                int children = 1 + (int)((r >> 40) & 3);
                Node chain = null;
                for (int c = 0; c < children; c++)
                {
                    Node child = new Node();
                    child.Value = (long)(r >> (c + 1)) + c;
                    child.Next = chain;
                    chain = child;
                    allocated += NodeBytes;
                }
                node.Child = chain;
            }

            node.Next = head;
            head = node;
        }

        if (thinkMs > 0)
        {
            Thread.Sleep(thinkMs);
        }

        long sum = 0;
        for (Node n = head; n != null; n = n.Next)
        {
            sum = sum * 31 + n.Value;
            byte[] d = n.Data;
            if (d != null)
            {
                sum = sum * 31 + d.Length + d[0] + (d[d.Length / 2] << 8) + ((long)d[d.Length - 1] << 16);
            }
            string t = n.Text;
            if (t != null)
            {
                sum = sum * 31 + t.Length + t[0] + t[t.Length - 1];
            }
            for (Node c = n.Child; c != null; c = c.Next)
            {
                sum = sum * 31 + c.Value;
            }
        }
        return sum;
    }
}

// Collects one record per GC from the runtime's GC events, delivered in-process
// on the EventPipe dispatch thread. The callback allocates nothing itself; the
// boxed payload values are allocated by the dispatcher regardless.
internal sealed class GcListener : EventListener
{
    public const int Capacity = 1 << 19;
    private const int Mask = Capacity - 1;

    // Event ids of Microsoft-Windows-DotNETRuntime, GC keyword.
    private const int GCStartId = 1;          // GCStart_V2: Count, Depth, ...
    private const int GCEndId = 2;            // GCEnd_V1: Count, Depth
    private const int RestartEEEndId = 3;     // GCRestartEEEnd_V1
    private const int HeapStatsId = 4;        // GCHeapStats_V2: GenerationSizeN, TotalPromotedSizeN at 1,3,5,7 (gen0-3), 15 (gen4)
    private const int SuspendEEBeginId = 9;   // GCSuspendEEBegin_V1: Reason, Count

    // Indexed by GC index & Mask.
    public static readonly long[] Index = new long[Capacity];
    public static readonly byte[] Depth = new byte[Capacity];
    public static readonly long[] PauseTicks = new long[Capacity];   // -1 = not seen
    public static readonly long[] Promoted = new long[Capacity];     // -1 = not seen

    private static long s_suspendTicks;
    private static bool s_startedSinceSuspend;
    private static long s_currentIndex;
    private static int s_currentDepth;

    public static long LastCompleted;          // index of the last GC whose restart was seen
    public static int Sampling;                // 1 while heap sizes are sampled
    public static long MaxHeapSize;
    public static long MaxCommitted;
    public static long HeapSamples;
    public static long LastSampledIndex;
    public static long UnexpectedPayloads;
    public static long MaxHeapAfterGc;         // max over GCs of the GCHeapStats generation sizes (gen0-4)

    private static EventSource s_pending;
    private static bool s_ready;

    static GcListener()
    {
        PauseTicks.AsSpan().Fill(-1);
        Promoted.AsSpan().Fill(-1);
    }

    public GcListener()
    {
        s_ready = true;
        if (s_pending != null)
        {
            Enable(s_pending);
        }
    }

    private void Enable(EventSource source)
    {
        EnableEvents(source, EventLevel.Informational, (EventKeywords)1);
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            if (s_ready)
            {
                Enable(source);
            }
            else
            {
                // Called from the base constructor before ours has run.
                s_pending = source;
            }
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        switch (e.EventId)
        {
            case SuspendEEBeginId:
                s_suspendTicks = e.TimeStamp.Ticks;
                s_startedSinceSuspend = false;
                break;

            case GCStartId:
            {
                if (e.Payload == null || e.Payload.Count < 2 || e.Payload[0] is not uint count || e.Payload[1] is not uint depth)
                {
                    UnexpectedPayloads++;
                    break;
                }
                s_currentIndex = count;
                s_currentDepth = (int)depth;
                s_startedSinceSuspend = true;
                int slot = (int)(count & Mask);
                Index[slot] = count;
                Depth[slot] = (byte)depth;
                PauseTicks[slot] = -1;
                Promoted[slot] = -1;
                break;
            }

            case HeapStatsId:
            {
                if (!s_startedSinceSuspend)
                {
                    break;
                }
                var p = e.Payload;
                if (p == null || p.Count < 16 || p[1] is not ulong p0 || p[3] is not ulong p1 || p[5] is not ulong p2 ||
                    p[7] is not ulong p3 || p[15] is not ulong p4 || p[0] is not ulong s0 || p[2] is not ulong s1 ||
                    p[4] is not ulong s2 || p[6] is not ulong s3 || p[14] is not ulong s4)
                {
                    UnexpectedPayloads++;
                    break;
                }
                // Bytes that survived the condemned generations; equals GCMemoryInfo.PromotedBytes.
                long promoted = (long)p0;
                if (s_currentDepth >= 1) promoted += (long)p1;
                if (s_currentDepth >= 2) promoted += (long)(p2 + p3 + p4);
                Promoted[(int)(s_currentIndex & Mask)] = promoted;
                long heap = (long)(s0 + s1 + s2 + s3 + s4);
                if (Volatile.Read(ref Sampling) != 0 && heap > MaxHeapAfterGc) MaxHeapAfterGc = heap;
                break;
            }

            case RestartEEEndId:
                if (s_startedSinceSuspend)
                {
                    PauseTicks[(int)(s_currentIndex & Mask)] = e.TimeStamp.Ticks - s_suspendTicks;
                    s_startedSinceSuspend = false;
                    Volatile.Write(ref LastCompleted, s_currentIndex);
                    if (Volatile.Read(ref Sampling) != 0)
                    {
                        SampleHeap();
                    }
                }
                break;
        }
    }

    // At most once per GC, on the dispatch thread (never inside a scope).
    private static void SampleHeap()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        if (info.Index == LastSampledIndex)
        {
            return;
        }
        LastSampledIndex = info.Index;
        HeapSamples++;
        if (info.HeapSizeBytes > MaxHeapSize) MaxHeapSize = info.HeapSizeBytes;
        if (info.TotalCommittedBytes > MaxCommitted) MaxCommitted = info.TotalCommittedBytes;
    }
}

internal static class ArenaApi
{
    public static bool Present;
    public static Func<bool> Enter;
    public static Func<nuint, bool> EnterSized;
    public static Action Exit;
    public static Func<int, long> Counter;

    private static bool StubEnter() => false;
    private static bool StubEnterSized(nuint sizeHint) => false;
    private static void StubExit() { }
    private static long StubCounter(int id) => 0;

    public static void Bind()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo enter = typeof(GC).GetMethod("_EnterArenaScope", flags);
        MethodInfo exit = typeof(GC).GetMethod("_ExitArenaScope", flags);
        MethodInfo counter = typeof(GC).GetMethod("_GetArenaCounter", flags);
        MethodInfo enterSized = typeof(GC).GetMethod("_EnterArenaScopeSized", flags);
        if (enterSized != null)
        {
            EnterSized = (Func<nuint, bool>)enterSized.CreateDelegate(typeof(Func<nuint, bool>));
            RuntimeHelpers.PrepareMethod(enterSized.MethodHandle);
        }
        else
        {
            EnterSized = StubEnterSized;
        }

        if (enter != null && exit != null && counter != null)
        {
            Enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
            Exit = (Action)exit.CreateDelegate(typeof(Action));
            Counter = (Func<int, long>)counter.CreateDelegate(typeof(Func<int, long>));
            // Compile the targets now so no JIT work happens inside a scope.
            RuntimeHelpers.PrepareMethod(enter.MethodHandle);
            RuntimeHelpers.PrepareMethod(exit.MethodHandle);
            RuntimeHelpers.PrepareMethod(counter.MethodHandle);
            Present = true;
        }
        else
        {
            Enter = StubEnter;
            Exit = StubExit;
            Counter = StubCounter;
            Present = false;
        }
    }
}

internal sealed class Run
{
    private readonly Options _o;
    private readonly long[][] _expected;      // [thread][warmup iteration] checksum
    private readonly long[] _checksum;        // per thread, combined
    private readonly long[] _mismatches;
    private readonly long[] _enterTrue;
    private readonly long[] _enterFalse;
    private readonly long[] _endTimestamp;
    private readonly string[] _failure;
    private readonly ManualResetEventSlim _start = new ManualResetEventSlim(false);
    private int _ready;

    public Run(Options o)
    {
        _o = o;
        _expected = new long[o.Threads][];
        _checksum = new long[o.Threads];
        _mismatches = new long[o.Threads];
        _enterTrue = new long[o.Threads];
        _enterFalse = new long[o.Threads];
        _endTimestamp = new long[o.Threads];
        _failure = new string[o.Threads];
    }

    private void ThreadMain(object arg)
    {
        int t = (int)arg;
        try
        {
            // Warm-up, always unscoped: JIT-compiles everything the scoped loop
            // uses and records the reference checksum per iteration.
            long[] expected = new long[_o.Warmup];
            for (int i = 0; i < _o.Warmup; i++)
            {
                expected[i] = Workload.RunIteration(Workload.IterationSeed(t, i), _o.Bytes, i == 0 ? _o.ThinkMs : 0);
            }
            _expected[t] = expected;

            Interlocked.Increment(ref _ready);
            _start.Wait();

            if (_o.Scope)
            {
                MeasuredScoped(t, expected);
            }
            else
            {
                MeasuredPlain(t, expected);
            }
            _endTimestamp[t] = Stopwatch.GetTimestamp();
        }
        catch (Exception ex)
        {
            _failure[t] = ex.ToString();
            _endTimestamp[t] = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _ready);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void MeasuredPlain(int t, long[] expected)
    {
        int iterations = _o.Iterations, bytes = _o.Bytes, think = _o.ThinkMs, period = expected.Length;
        long combined = 0, mismatches = 0;
        for (int i = 0; i < iterations; i++)
        {
            int k = i % period;
            long sum = Workload.RunIteration(Workload.IterationSeed(t, k), bytes, think);
            if (sum != expected[k]) mismatches++;
            combined = combined * 1099511628211L + sum;
        }
        _checksum[t] = combined;
        _mismatches[t] = mismatches;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void MeasuredScoped(int t, long[] expected)
    {
        int iterations = _o.Iterations, bytes = _o.Bytes, think = _o.ThinkMs, period = expected.Length;
        Func<bool> enter = ArenaApi.Enter;
        Func<nuint, bool> enterSized = ArenaApi.EnterSized;
        nuint scopeSize = (nuint)_o.ScopeSize;
        Action exit = ArenaApi.Exit;
        long combined = 0, mismatches = 0, entered = 0, inert = 0;
        for (int i = 0; i < iterations; i++)
        {
            int k = i % period;
            ulong seed = Workload.IterationSeed(t, k);
            long sum;
            bool open = (scopeSize != 0) ? enterSized(scopeSize) : enter();
            try
            {
                sum = Workload.RunIteration(seed, bytes, think);
            }
            finally
            {
                if (open)
                {
                    exit();
                }
            }
            if (open) entered++; else inert++;
            if (sum != expected[k]) mismatches++;
            combined = combined * 1099511628211L + sum;
        }
        _checksum[t] = combined;
        _mismatches[t] = mismatches;
        _enterTrue[t] = entered;
        _enterFalse[t] = inert;
    }

    public string Execute()
    {
        Options o = _o;
        var threads = new Thread[o.Threads];
        for (int t = 0; t < o.Threads; t++)
        {
            threads[t] = new Thread(ThreadMain);
            threads[t].IsBackground = true;
            threads[t].Start(t);
        }
        while (Volatile.Read(ref _ready) < o.Threads)
        {
            Thread.Sleep(1);
        }
        for (int t = 0; t < o.Threads; t++)
        {
            if (_failure[t] != null) throw new InvalidOperationException("warm-up failed on thread " + t + ": " + _failure[t]);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Let the listener catch up so earlier GCs are not attributed to the measured phase.
        long c0 = GC.CollectionCount(0);
        WaitForListener(c0);

        long[] arenaBefore = new long[CounterSlots];
        foreach (int id in s_reportedCounters) arenaBefore[id] = ArenaApi.Counter(id);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        GcListener.MaxHeapSize = 0;
        GcListener.MaxCommitted = 0;
        GcListener.HeapSamples = 0;
        GcListener.MaxHeapAfterGc = 0;
        Volatile.Write(ref GcListener.Sampling, 1);

        long startTs = Stopwatch.GetTimestamp();
        _start.Set();
        for (int t = 0; t < o.Threads; t++) threads[t].Join();
        long lastEnd = 0;
        for (int t = 0; t < o.Threads; t++) lastEnd = Math.Max(lastEnd, _endTimestamp[t]);

        TimeSpan cpuAfter = Environment.CpuUsage.TotalTime;
        TimeSpan pauseAfter = GC.GetTotalPauseDuration();
        long allocAfter = GC.GetTotalAllocatedBytes(true);
        int h0 = GC.CollectionCount(0), h1 = GC.CollectionCount(1), h2 = GC.CollectionCount(2);
        long[] arenaAfter = new long[CounterSlots];
        foreach (int id in s_reportedCounters) arenaAfter[id] = ArenaApi.Counter(id);

        bool listenerCaughtUp = WaitForListener(h0);
        Volatile.Write(ref GcListener.Sampling, 0);

        for (int t = 0; t < o.Threads; t++)
        {
            if (_failure[t] != null) throw new InvalidOperationException("thread " + t + " failed: " + _failure[t]);
        }

        double elapsedMs = (lastEnd - startTs) * 1000.0 / Stopwatch.Frequency;
        long totalIterations = (long)o.Iterations * o.Threads;

        // Per-GC records for the measured window (g0, h0].
        int window = h0 - g0;
        if (window > GcListener.Capacity) throw new InvalidOperationException("more GCs than the record capacity: " + window);
        long seen = 0, withPause = 0, promotedTotal = 0, promotedGen0 = 0, promotedGen1 = 0, promotedGen2 = 0, missingPromoted = 0;
        long listenerGen0 = 0, listenerGen1 = 0, listenerGen2 = 0;
        long[] pauses = new long[window];
        for (long idx = g0 + 1; idx <= h0; idx++)
        {
            int slot = (int)(idx & (GcListener.Capacity - 1));
            if (GcListener.Index[slot] != idx) continue;
            seen++;
            int depth = GcListener.Depth[slot];
            if (depth == 0) listenerGen0++; else if (depth == 1) listenerGen1++; else listenerGen2++;
            long pr = GcListener.Promoted[slot];
            if (pr >= 0)
            {
                promotedTotal += pr;
                if (depth == 0) promotedGen0 += pr; else if (depth == 1) promotedGen1 += pr; else promotedGen2 += pr;
            }
            else
            {
                missingPromoted++;
            }
            long pt = GcListener.PauseTicks[slot];
            if (pt >= 0) pauses[withPause++] = pt;
        }
        Array.Sort(pauses, 0, (int)withPause);
        double pauseSumMs = 0;
        for (int i = 0; i < withPause; i++) pauseSumMs += pauses[i] / 10000.0;

        long mismatches = 0, enterTrue = 0, enterFalse = 0, checksum = 17;
        for (int t = 0; t < o.Threads; t++)
        {
            mismatches += _mismatches[t];
            enterTrue += _enterTrue[t];
            enterFalse += _enterFalse[t];
            checksum = checksum * 1099511628211L + _checksum[t];
        }
        if (mismatches != 0)
        {
            throw new ChecksumException(mismatches + " of " + totalIterations + " iterations had a checksum different from the unscoped warm-up");
        }

        var j = new Json();
        j.Str("label", o.Label);
        j.Str("mode", o.Scope ? "scope" : "plain");
        j.Num("scopeSize", o.ScopeSize);
        j.Num("threads", o.Threads);
        j.Num("iterations", o.Iterations);
        j.Num("bytesPerIteration", o.Bytes);
        j.Num("thinkMs", o.ThinkMs);
        j.Num("warmup", o.Warmup);
        j.Num("inFlightBytes", (long)o.Threads * o.Bytes);
        j.Bool("serverGC", GCSettings.IsServerGC);
        j.Str("latencyMode", GCSettings.LatencyMode.ToString());
        j.Num("processorCount", Environment.ProcessorCount);
        j.Bool("apiPresent", ArenaApi.Present);
        j.Bool("active", o.Scope && enterFalse == 0 && enterTrue == totalIterations);
        j.Num("enterTrue", enterTrue);
        j.Num("enterFalse", enterFalse);
        j.Dbl("elapsedMs", elapsedMs);
        j.Dbl("iterPerSec", totalIterations / (elapsedMs / 1000.0));
        j.Dbl("cpuMs", (cpuAfter - cpuBefore).TotalMilliseconds);
        j.Dbl("avgCoresBusy", (cpuAfter - cpuBefore).TotalMilliseconds / elapsedMs);
        j.Num("allocatedBytes", allocAfter - allocBefore);
        j.Num("gen0Count", h0 - g0);
        j.Num("gen1Count", h1 - g1);
        j.Num("gen2Count", h2 - g2);
        j.Num("gen0OnlyGCs", (h0 - g0) - (h1 - g1));
        j.Num("gen1OnlyGCs", (h1 - g1) - (h2 - g2));
        j.Dbl("totalPauseMs", (pauseAfter - pauseBefore).TotalMilliseconds);
        j.Str("gcRecordSource", "listener");
        j.Bool("listenerCaughtUp", listenerCaughtUp);
        j.Num("listenerGCs", seen);
        j.Num("listenerGen0", listenerGen0);
        j.Num("listenerGen1", listenerGen1);
        j.Num("listenerGen2", listenerGen2);
        j.Num("gcCountMismatch", (h0 - g0) - seen);
        j.Num("gcRecordsWithPause", withPause);
        j.Num("gcRecordsMissingPromoted", missingPromoted);
        j.Num("listenerUnexpectedPayloads", GcListener.UnexpectedPayloads);
        j.Num("promotedBytesTotal", promotedTotal);
        j.Num("promotedBytesGen0", promotedGen0);
        j.Num("promotedBytesGen1", promotedGen1);
        j.Num("promotedBytesGen2", promotedGen2);
        j.Dbl("listenerPauseSumMs", pauseSumMs);
        j.Dbl("pauseP50Ms", Percentile(pauses, withPause, 50));
        j.Dbl("pauseP95Ms", Percentile(pauses, withPause, 95));
        j.Dbl("pauseP99Ms", Percentile(pauses, withPause, 99));
        j.Dbl("pauseMaxMs", withPause > 0 ? pauses[withPause - 1] / 10000.0 : 0);
        j.Num("peakRssBytes", ReadVmHwmBytes());
        j.Num("maxHeapSizeBytes", GcListener.MaxHeapSize);
        j.Num("maxCommittedBytes", GcListener.MaxCommitted);
        j.Num("heapSamples", GcListener.HeapSamples);
        j.Num("maxHeapAfterGcBytes", GcListener.MaxHeapAfterGc);
        foreach (int id in s_reportedCounters) j.Num("arena" + id + "_" + s_counterNames[id], arenaAfter[id] - arenaBefore[id]);
        j.Str("checksum", checksum.ToString("x16", CultureInfo.InvariantCulture));
        j.Num("checksumMismatches", mismatches);
        return j.ToString();
    }

    // Arena counter ids reported as deltas over the measured phase.
    private const int CounterSlots = 42;
    private static readonly int[] s_reportedCounters = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 30, 31, 32, 33, 34, 35, 37, 38, 39, 40, 41 };

    private static readonly string[] s_counterNames = BuildCounterNames();

    private static string[] BuildCounterNames()
    {
        string[] names = new string[CounterSlots];
        string[] low =
        {
            "open", "scopesOpened", "scopesClosed", "inertEnters", "arenaBytes", "regionsAcquired",
            "regionsToGen0OnExit", "regionsToGen0OnCap", "regionsToGen0AtGC", "ephemeralGCsWithArena",
            "arenaBytesWalkedAsRoots", "finalizableDiverted", "cumulativePromotedBytes", "closeChecks",
            "gcsPacedAtClose",
        };
        Array.Copy(low, names, low.Length);
        names[30] = "sizedEnters";
        names[31] = "lockFreeEnters";
        names[32] = "regionsResetAtClose";
        names[33] = "bytesReclaimedAtClose";
        names[34] = "slowPathAllocs";
        names[35] = "bytesClearedAtEnter";
        names[37] = "violatingCloses";
        names[38] = "violationsHeap";
        names[39] = "violationsStack";
        names[40] = "violationsHandle";
        names[41] = "violationsSyncBlock";
        return names;
    }

    private static double Percentile(long[] sorted, long count, int p)
    {
        if (count == 0) return 0;
        // Nearest-rank.
        long rank = (p * count + 99) / 100;
        if (rank < 1) rank = 1;
        return sorted[rank - 1] / 10000.0;
    }

    private static bool WaitForListener(long gcIndex)
    {
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref GcListener.LastCompleted) < gcIndex)
        {
            if (sw.ElapsedMilliseconds > 10000) return false;
            Thread.Sleep(5);
        }
        return true;
    }

    private static long ReadVmHwmBytes()
    {
        try
        {
            foreach (string line in File.ReadAllLines("/proc/self/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    string v = line.Substring(6).Trim();
                    int sp = v.IndexOf(' ');
                    return long.Parse(sp > 0 ? v.Substring(0, sp) : v, CultureInfo.InvariantCulture) * 1024;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return -1;
    }
}

internal sealed class ChecksumException : Exception
{
    public ChecksumException(string message) : base(message) { }
}

internal sealed class Json
{
    private readonly StringBuilder _sb = new StringBuilder("{");

    private void Key(string k)
    {
        if (_sb.Length > 1) _sb.Append(',');
        _sb.Append('"').Append(k).Append("\":");
    }

    public void Str(string k, string v)
    {
        Key(k);
        _sb.Append('"');
        foreach (char c in v)
        {
            if (c == '"' || c == '\\') _sb.Append('\\').Append(c);
            else if (c < ' ') _sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else _sb.Append(c);
        }
        _sb.Append('"');
    }

    public void Num(string k, long v) { Key(k); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); }
    public void Bool(string k, bool v) { Key(k); _sb.Append(v ? "true" : "false"); }
    public void Dbl(string k, double v) { Key(k); _sb.Append(Math.Round(v, 4).ToString("R", CultureInfo.InvariantCulture)); }
    public override string ToString() => _sb.ToString() + "}";
}

internal static class Program
{
    private static int Main(string[] args)
    {
        Options o;
        try
        {
            o = args.Length == 0 ? null : Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("FAIL: bad arguments: " + ex.Message);
            return 1;
        }

        using var listener = new GcListener();
        ArenaApi.Bind();

        try
        {
            if (o == null)
            {
                return SelfCheck();
            }
            Console.Out.WriteLine(new Run(o).Execute());
            return 100;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + (ex is ChecksumException ? ex.Message : ex.ToString()));
            return 1;
        }
    }

    private static int SelfCheck()
    {
        var cases = new[]
        {
            new Options { Scope = false, Threads = 2, Iterations = 1500, Warmup = 50, Label = "selfcheck-plain" },
            new Options { Scope = true, Threads = 4, Iterations = 600, Warmup = 50, Label = "selfcheck-scope" },
            new Options { Scope = true, Threads = 16, Iterations = 30, ThinkMs = 2, Warmup = 20, Label = "selfcheck-scope-think" },
        };
        foreach (Options c in cases)
        {
            string line = new Run(c).Execute();
            Console.Out.WriteLine(line);
            if (!line.Contains("\"gcCountMismatch\":0,", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("FAIL: self-check " + c.Label + ": listener GC records do not match CollectionCount");
                return 1;
            }
            if (line.Contains("\"gen0Count\":0,", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("FAIL: self-check " + c.Label + ": no GC happened");
                return 1;
            }
        }
        Console.Out.WriteLine("self-check passed");
        return 100;
    }

    private static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string v = i + 1 < args.Length ? args[i + 1] : throw new ArgumentException("missing value for " + a);
            i++;
            switch (a)
            {
                case "--mode":
                    o.Scope = v switch { "plain" => false, "scope" => true, _ => throw new ArgumentException("--mode must be plain or scope") };
                    break;
                case "--threads": o.Threads = Positive(a, v); break;
                case "--iterations": o.Iterations = Positive(a, v); break;
                case "--bytes":
                    o.Bytes = Positive(a, v);
                    break;
                case "--think-ms": o.ThinkMs = NonNegative(a, v); break;
                case "--scope-size": o.ScopeSize = NonNegative(a, v); break;
                case "--warmup": o.Warmup = Positive(a, v); break;
                case "--label": o.Label = v; break;
                default: throw new ArgumentException("unknown option " + a);
            }
        }
        return o;
    }

    private static int Positive(string name, string v)
    {
        int n = NonNegative(name, v);
        return n > 0 ? n : throw new ArgumentException(name + " must be > 0");
    }

    private static int NonNegative(string name, string v)
    {
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0
            ? n
            : throw new ArgumentException(name + " must be a non-negative integer");
    }
}
