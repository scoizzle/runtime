// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena safe reset close check test (experimental GC prototype).
//
// With DOTNET_GCArenaSafeReset=1 (with DOTNET_GCArenaReuseAtClose=1 and
// DOTNET_GCArenaUnsafeNoBarrier=1) every close of a scope first checks the
// closing thread's own roots (stack frames and registers, explicit frames,
// exceptions in flight, thread statics) for references into the scope. A
// scope with none is reset and reused (counter 32); a scope with one is folded
// into gen0 instead (counter 47), so the reference stays valid. Counters:
// 47 closes the check folded, 48 closes with a conservative stack hit, 49 of
// those cleared by the precise walk (reset), 50 closes folded by a root outside
// the stack frames, 51 closes the per-site back-off skipped (folded), 52 misses
// found by the oracle (DOTNET_GCArenaVerifyClose), 54 nanoseconds in the check.
//
// Each sub-test runs on its own thread, so the per-thread back-off table starts
// empty. Scope bodies are [MethodImpl(MethodImplOptions.NoInlining)] methods
// that are JIT-compiled outside any scope first; nothing here stores a scope
// object into the heap or a handle (that is escape tracking, not this check).
// Without DOTNET_GCArenaSafeReset=1 (and reuse) the test prints SKIP.

using System;
using System.Collections.Generic;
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

internal sealed class ScopeException : Exception
{
    public long Value;
    public Node Payload;
    public ScopeException(long value, Node payload) : base("scope exception") { Value = value; Payload = payload; }
}

// Thread statics whose TLS indices are handed out (on the main thread) after
// everything the runtime touched at startup, so a new thread's first access to
// the last one grows its thread statics array.
internal static class TS00 { [ThreadStatic] public static Node Value; }
internal static class TS01 { [ThreadStatic] public static Node Value; }
internal static class TS02 { [ThreadStatic] public static Node Value; }
internal static class TS03 { [ThreadStatic] public static Node Value; }
internal static class TS04 { [ThreadStatic] public static Node Value; }
internal static class TS05 { [ThreadStatic] public static Node Value; }
internal static class TS06 { [ThreadStatic] public static Node Value; }
internal static class TS07 { [ThreadStatic] public static Node Value; }
internal static class TS08 { [ThreadStatic] public static Node Value; }
internal static class TS09 { [ThreadStatic] public static Node Value; }
internal static class TS10 { [ThreadStatic] public static Node Value; }
internal static class TS11 { [ThreadStatic] public static Node Value; }
internal static class TS12 { [ThreadStatic] public static Node Value; }
internal static class TS13 { [ThreadStatic] public static Node Value; }
internal static class TS14 { [ThreadStatic] public static Node Value; }
internal static class TS15 { [ThreadStatic] public static Node Value; }
internal static class TS16 { [ThreadStatic] public static Node Value; }
internal static class TS17 { [ThreadStatic] public static Node Value; }
internal static class TS18 { [ThreadStatic] public static Node Value; }
internal static class TS19 { [ThreadStatic] public static Node Value; }
internal static class TSLast { [ThreadStatic] public static Node Value; }

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private const int OpenOnContext = 0;
    private const int ScopesClosed = 2;
    private const int RegionsResetAtClose = 32;
    private const int EscapedCloses = 42;
    private const int CheckFolds = 47;
    private const int StackHits = 48;
    private const int StackCleared = 49;
    private const int RootFolds = 50;
    private const int SkippedChecks = 51;
    private const int Misses = 52;
    private const int CheckNanos = 54;

    private static bool s_verify;
    private static string s_test = "";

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

        bool active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1" &&
            !GCSettings.IsServerGC &&
            Environment.GetEnvironmentVariable("DOTNET_gcConcurrent") == "0";
        bool safeReset = active &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1";
        if (!safeReset)
        {
            Console.WriteLine("SKIP: needs DOTNET_GCArenaUnsafeNoBarrier=1, DOTNET_GCArenaReuseAtClose=1 and DOTNET_GCArenaSafeReset=1 (workstation, non-concurrent)");
            return 100;
        }
        string verifyText = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose");
        s_verify = (verifyText == "1" || verifyText == "2");

        (string Name, Action Body)[] tests =
        {
            ("clean", TestClean),
            ("keepalive", TestKeepAlive),
            ("out-param", TestOutParam),
            ("threadstatic", TestThreadStatic),
            ("exception", TestException),
            ("opener-noopt", TestOpenerNoOpt),
            ("opener-aggopt", TestOpenerAggOpt),
            ("backoff", TestBackoff),
            ("threads", TestThreads),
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
                RunOnThread(body);
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);

            s_test = "misses";
            Check(C(Misses) == 0, $"counter 52 (misses) is {C(Misses)}");
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            return 1;
        }

        long closes = C(ScopesClosed);
        Console.WriteLine($"counters: closes={closes} reset={C(RegionsResetAtClose)} checkFolds={C(CheckFolds)} stackHits={C(StackHits)} cleared={C(StackCleared)} rootFolds={C(RootFolds)} skipped={C(SkippedChecks)} misses={C(Misses)} checkNs={C(CheckNanos)}");
        Console.WriteLine("PASS tests=" + run);
        return 100;
    }

    private static void RunOnThread(Action body)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Check(C(OpenOnContext) == 0, "a scope was open before the test started");
                body();
                Check(C(OpenOnContext) == 0, "a scope was left open by the test");
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        thread.Start();
        thread.Join();
        if (failure is TestFailure tf)
        {
            throw tf;
        }
        if (failure != null)
        {
            throw new TestFailure(failure.ToString());
        }
    }

    private struct Snapshot
    {
        // Escaped: closes folded because escape tracking recorded an escape
        // (counter 42; the close check does not run for them).
        public long Reset, Folds, Hits, Cleared, Roots, Skipped, Escaped;

        public static Snapshot Take() => new Snapshot
        {
            Reset = C(RegionsResetAtClose),
            Folds = C(CheckFolds),
            Hits = C(StackHits),
            Cleared = C(StackCleared),
            Roots = C(RootFolds),
            Skipped = C(SkippedChecks),
            Escaped = C(EscapedCloses),
        };

        public Snapshot Since(Snapshot before) => new Snapshot
        {
            Reset = Reset - before.Reset,
            Folds = Folds - before.Folds,
            Hits = Hits - before.Hits,
            Cleared = Cleared - before.Cleared,
            Roots = Roots - before.Roots,
            Skipped = Skipped - before.Skipped,
            Escaped = Escaped - before.Escaped,
        };

        public override string ToString() =>
            $"reset={Reset} folds={Folds} stackHits={Hits} cleared={Cleared} rootFolds={Roots} skipped={Skipped} escaped={Escaped}";
    }

    // ---------------------------------------------------------------------
    // Scope bodies.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node MakeChain(long seed, int length)
    {
        Node head = null;
        for (int i = length - 1; i >= 0; i--)
        {
            var data = new byte[64];
            for (int j = 0; j < data.Length; j++)
            {
                data[j] = (byte)(seed + i + j);
            }
            head = new Node { Value = seed + i, Next = head, Data = data };
        }
        return head;
    }

    private static bool ChainIntact(Node head, long seed, int length)
    {
        Node n = head;
        for (int i = 0; i < length; i++)
        {
            if ((n == null) || (n.Value != seed + i) || (n.Data == null) || (n.Data.Length != 64))
            {
                return false;
            }
            for (int j = 0; j < n.Data.Length; j++)
            {
                if (n.Data[j] != (byte)(seed + i + j))
                {
                    return false;
                }
            }
            n = n.Next;
        }
        return n == null;
    }

    // A scope that keeps nothing: allocates a graph and returns a checksum.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Graph(long seed, int count)
    {
        long sum = 0;
        Node prev = null;
        for (int i = 0; i < count; i++)
        {
            var n = new Node { Value = seed * 31 + i, Next = prev, Data = new byte[48] };
            n.Data[i % 48] = (byte)i;
            sum += n.Value + n.Data[i % 48];
            prev = ((i & 7) == 0) ? null : n;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long CleanScope(long seed, int count)
    {
        bool entered = s_enter();
        long sum = Graph(seed, count);
        if (entered)
        {
            s_exit();
        }
        return sum;
    }

    // Overwrites recycled scope memory and collects, so a scope object that was
    // wrongly reset would be corrupted or freed.
    private static void Churn(long seed)
    {
        for (int i = 0; i < 50; i++)
        {
            CleanScope(seed + i, 400);
        }
        GC.Collect();
        GC.Collect();
        for (int i = 0; i < 10; i++)
        {
            CleanScope(seed + 100 + i, 400);
        }
    }

    private static void Warmup()
    {
        Check(Graph(1, 64) == Graph(1, 64), "warmup graph");
        Check(ChainIntact(MakeChain(3, 4), 3, 4), "warmup chain");
        CleanScope(1, 16);
        KeepOpener(5, 2);
        _ = KeepAliveOpener(5);
        OutOpener(5, out Node unused);
        GC.KeepAlive(unused);
        _ = NoOptOpener(5);
        _ = AggOptOpener(5);
        try { _ = ThrowOpener(5, false); } catch (ScopeException) { }
        // A thread that does what every sub-test thread does before its body,
        // so the thread statics a new thread touches get their indices first.
        RunOnThread(() => { CleanScope(7, 100); _ = Snapshot.Take().Since(Snapshot.Take()).ToString(); });
        // Hand out the thread static indices, in order, on this thread.
        TS00.Value = null; TS01.Value = null; TS02.Value = null; TS03.Value = null; TS04.Value = null;
        TS05.Value = null; TS06.Value = null; TS07.Value = null; TS08.Value = null; TS09.Value = null;
        TS10.Value = null; TS11.Value = null; TS12.Value = null; TS13.Value = null; TS14.Value = null;
        TS15.Value = null; TS16.Value = null; TS17.Value = null; TS18.Value = null; TS19.Value = null;
        TSLast.Value = null;
        _ = C(OpenOnContext);
        GC.Collect();
    }

    // ---------------------------------------------------------------------
    // Sub-tests.

    private static void TestClean()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        long expected = Graph(9, 300);
        for (int i = 0; i < 20; i++)
        {
            Check(CleanScope(9, 300) == expected, "clean scope result");
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  clean: {d}");
        Check(d.Reset == 20, $"20 clean scopes reset {d.Reset} times (counter 32); {d}");
        Check(d.Folds == 0, $"clean scopes were folded by the check; {d}");
    }

    // The scope object is returned, so it is live in the opener across the exit.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node KeepOpener(long seed, int length)
    {
        bool entered = s_enter();
        Node kept = MakeChain(seed, length);
        if (entered)
        {
            s_exit();
        }
        return kept;
    }

    // GC.KeepAlive after the exit.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long KeepAliveOpener(long seed)
    {
        bool entered = s_enter();
        Node kept = MakeChain(seed, 3);
        if (entered)
        {
            s_exit();
        }
        // Scopes and a collection while the object is only on this frame.
        Churn(seed + 1000);
        bool intact = ChainIntact(kept, seed, 3);
        GC.KeepAlive(kept);
        return intact ? 1 : 0;
    }

    private static void TestKeepAlive()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        long intact = KeepAliveOpener(21);
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  keepalive: {d}");
        Check(intact == 1, "the kept scope object was corrupted after later scopes and a GC");
        Check(d.Folds >= 1 && d.Hits >= 1, $"the scope with a live object was not folded by a stack hit; {d}");

        before = Snapshot.Take();
        Node kept = KeepOpener(31, 4);
        var d2 = Snapshot.Take().Since(before);
        Churn(3100);
        Check(ChainIntact(kept, 31, 4), "the returned scope object was corrupted after later scopes and a GC");
        Check(d2.Folds == 1 && d2.Reset == 0, $"returning a scope object did not fold; {d2}");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void OutOpener(long seed, out Node result)
    {
        bool entered = s_enter();
        result = MakeChain(seed, 3);
        if (entered)
        {
            s_exit();
        }
    }

    private static void TestOutParam()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        OutOpener(41, out Node kept);
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  out-param: {d}");
        Check(d.Folds == 1 && d.Reset == 0 && d.Hits == 1, $"an object passed out through an out parameter did not fold by a stack hit; {d}");
        Churn(4100);
        Check(ChainIntact(kept, 41, 3), "the out object was corrupted after later scopes and a GC");
    }

    // First thread static access of this thread to TSLast, inside the scope:
    // the thread statics array grows inside the scope and the runtime keeps it
    // in a native root without a write barrier.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ThreadStaticOpener(long seed)
    {
        bool entered = s_enter();
        StoreThreadStatic(seed);
        if (entered)
        {
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void StoreThreadStatic(long seed)
    {
        TSLast.Value = MakeChain(seed, 3);
    }

    private static void TestThreadStatic()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        ThreadStaticOpener(51);
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  threadstatic: {d}");
        Check(d.Folds == 1 && d.Reset == 0 && d.Roots == 1, $"the first thread static store in a scope did not fold by a root; {d}");
        Churn(5100);
        Check(ChainIntact(TSLast.Value, 51, 3), "the thread static object was corrupted after later scopes and a GC");
        TSLast.Value = null;
    }

    // The exception is allocated in the scope and in flight while the finally
    // closes the scope.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ThrowOpener(long seed, bool scoped)
    {
        bool entered = scoped && s_enter();
        try
        {
            Throw(seed);
            return 0;
        }
        finally
        {
            if (entered)
            {
                s_exit();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(long seed)
    {
        throw new ScopeException(seed, MakeChain(seed, 2));
    }

    private static ScopeException s_caught;

    private static void TestException()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        try
        {
            ThrowOpener(61, true);
        }
        catch (ScopeException e)
        {
            s_caught = e;
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  exception: {d}");
        Check(s_caught != null, "the exception was not caught");
        // Throwing stores the exception in the thread's last-thrown handle,
        // which escape tracking records; the scope folds either way.
        Check(d.Folds + d.Escaped == 1 && d.Reset == 0, $"the scope with an exception in flight did not fold; {d}");
        Churn(6100);
        Check(s_caught.Value == 61 && s_caught.Message == "scope exception" && ChainIntact(s_caught.Payload, 61, 2),
            "the exception object was corrupted after later scopes and a GC");
        s_caught = null;
    }

    // A scope object in a local that is dead at the exit (the JIT reports it
    // until the method returns when it does not optimize).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static long NoOptOpener(long seed)
    {
        bool entered = s_enter();
        Node local = MakeChain(seed, 2);
        // Two uses, so the C# compiler keeps the local in IL.
        long value = local.Value + local.Next.Value;
        if (entered)
        {
            s_exit();
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long AggOptOpener(long seed)
    {
        bool entered = s_enter();
        Node local = MakeChain(seed, 2);
        // Two uses, so the C# compiler keeps the local in IL.
        long value = local.Value + local.Next.Value;
        if (entered)
        {
            s_exit();
        }
        return value;
    }

    private static void TestOpenerNoOpt()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        Check(NoOptOpener(71) == 143, "noopt opener result");
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  opener-noopt (dead local, NoOptimization): {(d.Folds == 1 ? "folded" : "reset")}; {d}");
        Check(d.Folds == 1 && d.Reset == 0, $"an unoptimized opener with a dead scope local did not fold; {d}");
        Churn(7100);
    }

    private static void TestOpenerAggOpt()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        Check(AggOptOpener(81) == 163, "aggopt opener result");
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  opener-aggopt (dead local, AggressiveOptimization): {(d.Folds == 1 ? "folded" : "reset")}; {d}");
        Check(d.Folds == 0 && d.Reset == 1, $"an optimized opener with a dead scope local did not reset; {d}");
        Churn(8100);
    }

    private static void TestBackoff()
    {
        const int Rounds = 40;
        CleanScope(7, 100);
        var kept = new List<Node>();
        var before = Snapshot.Take();
        for (int i = 0; i < Rounds; i++)
        {
            kept.Add(KeepOpener(1000 + i * 10, 2));
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  backoff: {Rounds} closes that keep a reference: {d}");
        Check(d.Reset == 0, $"a close that kept a reference was reset; {d}");
        Check(d.Folds == Rounds, $"not every close folded; {d}");
        Check(d.Skipped > 0, $"the back-off never skipped the check (counter 51); {d}");
        Check(d.Hits == Rounds - d.Skipped, $"the check ran on a skipped close; {d}");
        // 3 checked folds, then checks at 2, 4, 8, 16 closes apart.
        Check(d.Hits <= 8, $"the check ran {d.Hits} times in {Rounds} closes; {d}");
        Churn(9100);
        for (int i = 0; i < Rounds; i++)
        {
            Check(ChainIntact(kept[i], 1000 + i * 10, 2), $"kept object {i} was corrupted");
        }
    }

    private sealed class ThreadsState
    {
        public int Failures;
        public string FirstFailure;
        public long Kept;
    }

    private static void TestThreads()
    {
        const int Threads = 4;
        const int Scopes = 2000;
        var state = new ThreadsState();
        var threads = new Thread[Threads];
        long resetBefore = C(RegionsResetAtClose);
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() => ThreadsBody(id, Scopes, state));
            threads[t].Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        long reset = C(RegionsResetAtClose) - resetBefore;
        Console.WriteLine($"  threads: {Threads}x{Scopes} scopes, kept={state.Kept} reset={reset}");
        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");
        Check(state.Kept > 0, "no scope kept a reference");
        Check(reset > 0, "no scope was reset");
    }

    private static void ThreadsBody(int id, int scopes, ThreadsState state)
    {
        try
        {
            var rnd = new Random(1234 + id);
            var kept = new List<(Node Node, long Seed)>();
            long expected = Graph(77, 200);
            for (int i = 0; i < scopes; i++)
            {
                long seed = (id * 100000) + (i * 10);
                if (rnd.Next(100) < 5)
                {
                    kept.Add((KeepOpener(seed, 3), seed));
                }
                else if (CleanScope(77, 200) != expected)
                {
                    throw new TestFailure($"thread {id} scope {i}: clean scope result");
                }
                if ((i % 500) == 499)
                {
                    GC.Collect(i % 3);
                }
            }
            GC.Collect();
            for (int k = 0; k < kept.Count; k++)
            {
                if (!ChainIntact(kept[k].Node, kept[k].Seed, 3))
                {
                    throw new TestFailure($"thread {id}: kept object {k} (seed {kept[k].Seed}) was corrupted");
                }
            }
            Interlocked.Add(ref state.Kept, kept.Count);
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref state.Failures) == 1)
            {
                state.FirstFailure = e.Message;
            }
        }
    }
}
