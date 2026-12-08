// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope enter back-off test (experimental GC prototype).
//
// With safe reset (DOTNET_GCArenaSafeReset=1, DOTNET_GCArenaReuseAtClose=1,
// DOTNET_GCArenaUnsafeNoBarrier=1) and the enter back-off on
// (DOTNET_GCArenaEnterBackoff, default 1), an enter that passes a site id
// (GC._EnterArenaScopeAt) to a site whose scopes keep folding returns false
// without opening a scope, and every Kth enter of that site opens a real scope
// as a probe. Sub-tests:
//   always-escape  a site whose every scope escapes (a store into a static):
//                  after warm-up at least 95% of its enters are inert.
//   recover        a site that escapes for its first 500 enters and then
//                  stops: it comes back to resetting, at least 95% of the
//                  last 1000 enters reset, and the test prints after how many
//                  enters past the 500th it came back.
//   interleaved    a clean site and an always-escaping site alternate on one
//                  thread: every enter of the clean site opens a scope that
//                  resets.
//   threads        the always-escaping site on 8 threads: on each thread at
//                  least 95% of the enters after warm-up are inert.
//   cost           prints the time of an inert enter (the site lookup and the
//                  P/Invoke) next to other arena QCalls; no gate.
//
// Scope bodies follow the rules of ArenaReuse.cs: [MethodImpl(NoInlining)],
// return only primitives, are JIT-compiled outside any scope first, and are
// called from a frame that holds no reference from the scope.
//
// Without safe reset, or with DOTNET_GCArenaEnterBackoff=0, the test prints
// SKIP and passes.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class Node
{
    public long Value;
    public Node Next;
    public byte[] Data;
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<nuint, nint, bool> s_enterAt =
        (Func<nuint, nint, bool>)typeof(GC).GetMethod("_EnterArenaScopeAt", Flags)!.CreateDelegate(typeof(Func<nuint, nint, bool>));
    private static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));
    // The managed "in a reuse-mode scope" flag (GC._InArenaScope, set by the
    // enter wrappers): true exactly while a scope opened by an enter is open.
    private static readonly Func<bool> s_inScope =
        (Func<bool>)typeof(GC).GetMethod("_InArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));

    // Counter ids (contract with the GC and the EE; gcinterface.h, gcpriv.h and
    // vm/comutilnative.cpp). The back-off counters are kept by the EE, after
    // the GC's counters (0 to 66).
    private const int OpenOnContext = 0;
    private const int LastCloseReset = -5;
    private const int SafeMisses = 53;
    private const int BackoffInertEnters = 67;
    private const int BackoffProbes = 68;
    private const int BackoffProbeResets = 69;
    private const int BackoffSites = 70;

    private const nuint Hint = 64 * 1024;

    // Site ids, one per call site of the test.
    private const nint SiteAlways = 0x1001;
    private const nint SiteRecover = 0x1002;
    private const nint SiteClean = 0x1003;
    private const nint SiteDirty = 0x1004;
    private const nint SiteThreads = 0x1005;
    private const nint SiteCost = 0x1006;

    private const int Iterations = 5000;
    private const int WarmupEnters = 1000;

    private static string s_test = "";

    // Where escaping bodies store their object (outside every scope).
    private static Node s_sink;

    private static long C(int id) => s_getCounter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    private static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
            }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        bool safe =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1";
        if (!safe)
        {
            Console.WriteLine("SKIP: needs DOTNET_GCArenaSafeReset=1, DOTNET_GCArenaReuseAtClose=1, DOTNET_GCArenaUnsafeNoBarrier=1");
            return 100;
        }
        if (Environment.GetEnvironmentVariable("DOTNET_GCArenaEnterBackoff") == "0")
        {
            Console.WriteLine("SKIP: the enter back-off is off (DOTNET_GCArenaEnterBackoff=0)");
            return 100;
        }

        (string Name, Action Body)[] tests =
        {
            ("always-escape", TestAlwaysEscape),
            ("recover", TestRecover),
            ("interleaved", TestInterleaved),
            ("threads", TestThreads),
            ("cost", TestCost),
        };

        int run = 0;
        try
        {
            s_test = "warmup";
            Warmup();

            foreach ((string name, Action body) in tests)
            {
                if ((only != null) && (name != only))
                {
                    continue;
                }

                s_test = name;
                Check(C(OpenOnContext) == 0, "a scope was open before the test started");
                body();
                Check(C(OpenOnContext) == 0, "a scope was left open by the test");
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);
            s_test = "misses";
            Check(C(SafeMisses) == 0, $"counter 53 (safe-reset misses) is {C(SafeMisses)}");
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            return 1;
        }

        Console.WriteLine("PASS tests=" + run);
        return 100;
    }

    // ---------------------------------------------------------------------
    // Scope plumbing. Scoped enters at a site, runs one body and closes the
    // scope if one opened; its own frame holds no reference from the scope.
    // Returns 0 for an inert enter, 1 for a scope that reset, 2 for one that
    // folded.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Scoped(nint site, bool escape, int seed)
    {
        bool entered = s_enterAt(Hint, site);
        // Reuse mode: the flag follows the enter's result; an enter the
        // back-off made inert leaves it false.
        if (s_inScope() != entered)
        {
            throw new TestFailure($"GC._InArenaScope is {!entered} after an enter that returned {entered}");
        }
        long result = escape ? Escape(seed) : Graph(seed, 100);
        if (!entered)
        {
            return 0;
        }
        s_exit();
        if (s_inScope())
        {
            throw new TestFailure("GC._InArenaScope is true after the exit");
        }
        if (result == long.MinValue)
        {
            throw new TestFailure("unreachable");
        }
        return (C(LastCloseReset) != 0) ? 1 : 2;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Graph(int seed, int count)
    {
        Node prev = null;
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            Node n = new Node();
            n.Value = seed + i;
            n.Data = new byte[16];
            n.Next = prev;
            prev = n;
        }
        for (Node n = prev; n != null; n = n.Next)
        {
            sum += n.Value + n.Data.Length;
        }
        return sum;
    }

    // Allocates a node and stores it into a static: the write barrier records
    // the escape and the scope folds.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Escape(int seed)
    {
        long sum = Graph(seed, 20);
        Node n = new Node();
        n.Value = seed;
        n.Data = new byte[16];
        s_sink = n;
        return sum + n.Value;
    }

    private static void Warmup()
    {
        // JIT everything outside any scope.
        Graph(1, 10);
        Escape(1);
        s_sink = null;
        C(LastCloseReset);
        s_inScope();
        RuntimeHelpers.PrepareMethod(typeof(Program).GetMethod(nameof(Scoped), Flags)!.MethodHandle);
        // One real scope through the sized enter (no site), to JIT the exit.
        if (s_enterSized(Hint))
        {
            s_exit();
        }
    }

    private static string Pct(long part, long whole) => (whole == 0 ? 0.0 : 100.0 * part / whole).ToString("F2");

    // ---------------------------------------------------------------------

    // Runs the always-escaping site for Iterations enters on this thread and
    // returns the inert enters after the warm-up.
    private static int AlwaysEscape(nint site, out int opened)
    {
        int inert = 0;
        opened = 0;
        for (int i = 0; i < Iterations; i++)
        {
            int outcome = Scoped(site, true, i);
            if (outcome == 1)
            {
                throw new TestFailure($"an escaping scope reset at enter {i}");
            }
            if (i >= WarmupEnters)
            {
                if (outcome == 0) inert++; else opened++;
            }
        }
        return inert;
    }

    private static void TestAlwaysEscape()
    {
        long inert0 = C(BackoffInertEnters), probes0 = C(BackoffProbes);
        int inert = AlwaysEscape(SiteAlways, out int opened);
        int measured = Iterations - WarmupEnters;
        Console.WriteLine($"always-escape: {inert} of {measured} enters after warm-up inert ({Pct(inert, measured)}%), {opened} probes; " +
            $"counters inert={C(BackoffInertEnters) - inert0} probes={C(BackoffProbes) - probes0} sites={C(BackoffSites)}");
        Check(inert * 100L >= measured * 95L, $"only {Pct(inert, measured)}% of the enters after warm-up were inert");
        Check(C(BackoffInertEnters) - inert0 >= inert, "counter 67 did not count the inert enters");
        Check(C(BackoffProbes) - probes0 >= opened, "counter 68 did not count the probes");
        Check(C(BackoffSites) >= 1, "counter 70 shows no site backed off");
    }

    private static void TestRecover()
    {
        const int EscapeFor = 500;
        const int Total = EscapeFor + 4000;
        long resets0 = C(BackoffProbeResets);
        int lastNotReset = -1;
        int tailReset = 0;
        for (int i = 0; i < Total; i++)
        {
            int outcome = Scoped(SiteRecover, i < EscapeFor, i);
            if (outcome != 1)
            {
                lastNotReset = i;
                if (i >= EscapeFor)
                {
                    Check(outcome == 0, $"a clean scope folded at enter {i}");
                }
            }
            else if (i < EscapeFor)
            {
                throw new TestFailure($"an escaping scope reset at enter {i}");
            }
            if ((i >= Total - 1000) && (outcome == 1))
            {
                tailReset++;
            }
        }
        int after = lastNotReset + 1 - EscapeFor;
        Console.WriteLine($"recover: every enter from {lastNotReset + 1} on reset ({after} enters after the escapes stopped); " +
            $"last 1000 enters {Pct(tailReset, 1000)}% reset; probe resets={C(BackoffProbeResets) - resets0}");
        Check(tailReset >= 950, $"only {tailReset} of the last 1000 enters reset");
        Check(C(BackoffProbeResets) - resets0 >= 1, "counter 69 counted no resetting probe");
    }

    private static void TestInterleaved()
    {
        int cleanReset = 0, dirtyInert = 0, dirtyMeasured = 0;
        for (int i = 0; i < Iterations; i++)
        {
            int clean = Scoped(SiteClean, false, i);
            Check(clean == 1, $"the clean site's enter {i} {(clean == 0 ? "was inert" : "folded")}");
            cleanReset++;
            int dirty = Scoped(SiteDirty, true, i);
            Check(dirty != 1, $"an escaping scope reset at enter {i}");
            if (i >= WarmupEnters)
            {
                dirtyMeasured++;
                if (dirty == 0) dirtyInert++;
            }
        }
        Console.WriteLine($"interleaved: clean site {cleanReset} of {Iterations} enters reset (100.00%); " +
            $"escaping site {Pct(dirtyInert, dirtyMeasured)}% inert after warm-up");
    }

    private static void TestThreads()
    {
        const int ThreadCount = 8;
        int[] inert = new int[ThreadCount];
        int[] opened = new int[ThreadCount];
        string[] failure = new string[ThreadCount];
        var start = new Barrier(ThreadCount);
        var threads = new Thread[ThreadCount];
        for (int t = 0; t < ThreadCount; t++)
        {
            int index = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    start.SignalAndWait();
                    inert[index] = AlwaysEscape(SiteThreads, out opened[index]);
                }
                catch (Exception ex)
                {
                    failure[index] = ex.Message;
                }
            });
            threads[t].Start();
        }
        foreach (Thread thread in threads)
        {
            thread.Join();
        }
        int measured = Iterations - WarmupEnters;
        int worst = int.MaxValue;
        for (int t = 0; t < ThreadCount; t++)
        {
            Check(failure[t] == null, $"thread {t}: {failure[t]}");
            worst = Math.Min(worst, inert[t]);
        }
        Console.WriteLine($"threads: {ThreadCount} threads, lowest share of inert enters after warm-up {Pct(worst, measured)}%");
        for (int t = 0; t < ThreadCount; t++)
        {
            Check(inert[t] * 100L >= measured * 95L, $"thread {t}: only {Pct(inert[t], measured)}% of the enters after warm-up were inert");
        }
    }

    // Times enters in batches of 256 and keeps only the batches without a
    // probe (a probe is a real scope that folds).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static double InertEnterNs(nint site, int batches)
    {
        const int Batch = 256;
        Func<nuint, nint, bool> enterAt = s_enterAt;
        long ticks = 0, kept = 0;
        for (int b = 0; b < batches; b++)
        {
            int opened = 0;
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < Batch; i++)
            {
                if (enterAt(Hint, site))
                {
                    opened++;
                    s_exit();
                }
            }
            long t1 = Stopwatch.GetTimestamp();
            if (opened == 0)
            {
                ticks += t1 - t0;
                kept++;
            }
        }
        return kept == 0 ? double.NaN : ticks * 1e9 / Stopwatch.Frequency / (kept * Batch);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TestCost()
    {
        const int N = 2_000_000;
        // Back the site off, then grow its probe interval to the cap.
        for (int i = 0; i < 20_000; i++)
        {
            Scoped(SiteCost, true, i);
        }
        double inert = InertEnterNs(SiteCost, N / 256);

        // A nested enter without a site: the P/Invoke, the switch to
        // cooperative mode and the GC's refusal, no site lookup.
        Func<nuint, nint, bool> enterAt = s_enterAt;
        Func<int, long> counter = s_getCounter;
        double nested = double.NaN;
        if (s_enterSized(Hint))
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < N; i++)
            {
                enterAt(Hint, 0);
            }
            long t1 = Stopwatch.GetTimestamp();
            s_exit();
            nested = (t1 - t0) * 1e9 / Stopwatch.Frequency / N;
        }
        long t2 = Stopwatch.GetTimestamp();
        for (int i = 0; i < N; i++)
        {
            counter(OpenOnContext);
        }
        long t3 = Stopwatch.GetTimestamp();
        double counterNs = (t3 - t2) * 1e9 / Stopwatch.Frequency / N;
        Console.WriteLine($"cost: inert enter (P/Invoke + site lookup) {inert:F1} ns; nested enter without a site (P/Invoke + cooperative switch + GC call) {nested:F1} ns; " +
            $"counter QCall (P/Invoke + cooperative switch + GC call) {counterNs:F1} ns");
    }
}
