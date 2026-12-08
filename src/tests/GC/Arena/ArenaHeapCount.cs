// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes while server GC's dynamic adaptation (DATAS) changes the heap
// count. Worker threads keep scopes opening and closing (some held open across
// other threads' GCs, some escaping) under a load that rises and falls, so DATAS
// grows and shrinks the heap count while scopes are open and cached regions sit
// on heaps being retired (the GC re-homes them, counter 15).
//
// Checks: every scope's objects are intact before its close; every escaped
// object (folded into gen0) is intact at every later check; objects of a scope
// held open across other threads' GCs are intact afterwards. The heap count is
// read from the GC's own GCGlobalHeapHistory events (NumHeaps); the run fails
// if the heap count never changed, so the test cannot pass vacuously.
//
// Needs DOTNET_gcServer=1 DOTNET_gcConcurrent=0 and U X S; DATAS on (the
// default). Run with DOTNET_GCArenaVerifyClose=1 (aborts on a miss) or =2
// (counters 52 and 53 must stay 0), and DOTNET_HeapVerify=1 on Checked.
//
// Args: --seconds N (60), --threads N (12), --phase-ms N (4000).
// Exit 100 on success.

using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime;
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
                if (History.Count < 64)
                {
                    History.Add($"{_last}->{heaps}@{Program.ElapsedMs}ms");
                }
            }
            _last = heaps;
        }
    }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private static long C(int id) => s_getCounter(id);

    private static readonly System.Diagnostics.Stopwatch s_clock = System.Diagnostics.Stopwatch.StartNew();
    internal static long ElapsedMs => s_clock.ElapsedMilliseconds;

    private static volatile bool s_stop;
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

    private static void Worker(int id)
    {
        var rng = new Random(1000 + id);
        var keep = new object[64];
        int keepIndex = 0;
        long iteration = 0;

        while (!s_stop)
        {
            if (!s_high && (id != 0))
            {
                Thread.Sleep(20);
                continue;
            }

            iteration++;
            long seed = (id * 1_000_000_000L) + iteration;
            int count = 200 + rng.Next(400);
            bool hold = rng.Next(64) == 0;
            bool escape = rng.Next(100) == 0;

            bool entered = s_enterSized(128 * 1024);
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
            }
            Interlocked.Increment(ref s_scopes);

            // Ordinary allocation outside scopes, some of it surviving, so
            // GCs cost something and DATAS has a reason to change the count.
            int outside = s_high ? 24 : 2;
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
                Thread.Sleep(5);
            }
        }
        GC.KeepAlive(keep);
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
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1";
        if (!safe)
        {
            Console.WriteLine("FAIL: needs DOTNET_gcServer=1 and U X S");
            return 1;
        }

        using var listener = new HeapCountListener();
        long gcBefore = GC.CollectionCount(0);
        long c15 = C(15), c32 = C(32), c42 = C(42), c46 = C(46), c9 = C(9), c52 = C(52), c53 = C(53), c37 = C(37);

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int id = t;
            workers[t] = new Thread(() => Worker(id)) { IsBackground = true };
            workers[t].Start();
        }

        long end = ElapsedMs + (seconds * 1000L);
        long nextPhase = ElapsedMs + phaseMs;
        int phases = 0;
        while (!s_stop && (ElapsedMs < end))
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
            $"heapCountEvents={listener.Events} heapCountChanges={listener.Changes} minHeaps={listener.Min} maxHeaps={listener.Max}");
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
        if (listener.Changes == 0)
        {
            Console.WriteLine("FAIL: the heap count never changed; nothing was tested");
            return 3;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
