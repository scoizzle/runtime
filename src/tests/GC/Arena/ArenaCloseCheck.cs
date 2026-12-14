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
// found by the oracle (DOTNET_GCArenaVerifyClose), 54 nanoseconds in the check,
// 58 closes whose stack hits the site frame cache cleared without the precise
// walk (DOTNET_GCArenaCheckSiteCache, on by default), 59 cache fills.
//
// The site-* sub-tests stress that cache: the exit call site is always the
// same (GC._ExitArenaScope), reached from openers with different frame shapes
// (optimized, unoptimized, recursion depths), from many threads, while the
// openers tier up, with a scope reference smeared over the stack where the
// exit frame's never-written words lie, and with scope objects that stay live
// across the exit in the opener (a stack slot, a callee-saved register the
// exit frame saves, an out parameter): those must fold even when the cache
// already cleared hits at the same site.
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
    private const int SiteCached = 58;
    private const int SiteFills = 59;
    private const int SpilledScopes = 67;

    private static bool s_verify;
    private static bool s_siteCache;
    private static string s_test = "";

    private static long C(int id) => s_getCounter(id);

    // --stress (GC stress, JIT stress, tiering modes): a GC inside a scope may
    // spill it, and the JIT may keep more stack slots alive, so a clean close
    // may fold and a keeping close may fold by another route than the check.
    // Under --stress every "must reset" expectation (and the exact counts of
    // which check folded) is relaxed; a close that keeps a reference must
    // still never be reset, and every data check stays.
    private static bool s_stress;
    // --div <n>: divides the long loop counts (stress runs).
    private static int s_div = 1;

    private static int Scale(int n) => Math.Max(1, n / s_div);

    private static void CheckReset(bool condition, string what)
    {
        if (!s_stress)
        {
            Check(condition, what);
        }
    }

    // A close that kept a reference must fold: under --stress only "not reset".
    private static void CheckFold(bool condition, bool notReset, string what)
    {
        Check(s_stress ? notReset : condition, what);
    }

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
            else if (args[i] == "--stress")
            {
                s_stress = true;
            }
            else if (args[i] == "--div" && i + 1 < args.Length)
            {
                s_div = Math.Max(1, int.Parse(args[++i]));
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
        // The per-site frame cache (close-check shortcut 2) is compiled for
        // x64 only; arm64 has no proof for it yet and always walks
        // (docs/design/arena-arm64-port.md), so it is off there whatever the
        // switch says.
        bool arm64Cache = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        s_siteCache = !arm64Cache && Environment.GetEnvironmentVariable("DOTNET_GCArenaCheckSiteCache") != "0";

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
            ("site-cache", TestSiteCache),
            ("site-threads", TestSiteThreads),
            ("site-tier", TestSiteTier),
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
        Console.WriteLine($"counters: closes={closes} reset={C(RegionsResetAtClose)} checkFolds={C(CheckFolds)} stackHits={C(StackHits)} cleared={C(StackCleared)} rootFolds={C(RootFolds)} skipped={C(SkippedChecks)} misses={C(Misses)} checkNs={C(CheckNanos)} siteCached={C(SiteCached)} siteFills={C(SiteFills)}");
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
        public long Reset, Folds, Hits, Cleared, Roots, Skipped, Escaped, Cached, Fills, Spilled;

        public static Snapshot Take() => new Snapshot
        {
            Reset = C(RegionsResetAtClose),
            Folds = C(CheckFolds),
            Hits = C(StackHits),
            Cleared = C(StackCleared),
            Roots = C(RootFolds),
            Skipped = C(SkippedChecks),
            Escaped = C(EscapedCloses),
            Cached = C(SiteCached),
            Fills = C(SiteFills),
            Spilled = C(SpilledScopes),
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
            Cached = Cached - before.Cached,
            Fills = Fills - before.Fills,
            Spilled = Spilled - before.Spilled,
        };

        public override string ToString() =>
            $"reset={Reset} folds={Folds} stackHits={Hits} cleared={Cleared} rootFolds={Roots} skipped={Skipped} escaped={Escaped} spilled={Spilled} siteCached={Cached} siteFills={Fills}";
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
        for (int i = 0; i < Scale(50); i++)
        {
            CleanScope(seed + i, 400);
        }
        GC.Collect();
        GC.Collect();
        for (int i = 0; i < Scale(10); i++)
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
        SiteWarmup();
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
        CheckReset(d.Reset == 20, $"20 clean scopes reset {d.Reset} times (counter 32); {d}");
        CheckReset(d.Folds == 0, $"clean scopes were folded by the check; {d}");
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
        // d includes the churn's clean scopes: under --stress only the data check above.
        CheckReset(d.Folds >= 1 && d.Hits >= 1, $"the scope with a live object was not folded by a stack hit; {d}");

        before = Snapshot.Take();
        Node kept = KeepOpener(31, 4);
        var d2 = Snapshot.Take().Since(before);
        Churn(3100);
        Check(ChainIntact(kept, 31, 4), "the returned scope object was corrupted after later scopes and a GC");
        CheckFold(d2.Folds == 1 && d2.Reset == 0, d2.Reset == 0, $"returning a scope object did not fold; {d2}");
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
        CheckFold(d.Folds == 1 && d.Reset == 0 && d.Hits == 1, d.Reset == 0, $"an object passed out through an out parameter did not fold by a stack hit; {d}");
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
        // On x64 the new thread's thread statics array is small when this scope
        // opens, so the first access to TSLast grows it inside the scope: the
        // new array is in the scope and the close check folds by that root.
        // On arm64 the runtime's first thread-static access on a new thread
        // asks for an index whose allocation (index + 8) already covers TSLast,
        // so no growth happens in the scope: the array stays in gen0 and the
        // store of a scope object into it is a genuine escape, recorded by the
        // write barrier (fold by escape, Escaped == 1, object intact). Both are
        // correct folds; the expectation is gated per target.
        bool arm64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        bool folded = arm64
            ? (d.Escaped == 1 && d.Folds == 0 && d.Roots == 0)
            : (d.Folds == 1 && d.Roots == 1 && d.Escaped == 0);
        CheckFold(folded && d.Reset == 0, d.Reset == 0,
            arm64 ? $"the thread static store did not fold by an escape; {d}" : $"the first thread static store in a scope did not fold by a root; {d}");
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
        CheckFold(d.Folds + d.Escaped == 1 && d.Reset == 0, d.Reset == 0, $"the scope with an exception in flight did not fold; {d}");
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
        CheckFold(d.Folds == 1 && d.Reset == 0, d.Reset == 0, $"an unoptimized opener with a dead scope local did not fold; {d}");
        Churn(7100);
    }

    private static void TestOpenerAggOpt()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        Check(AggOptOpener(81) == 163, "aggopt opener result");
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  opener-aggopt (dead local, AggressiveOptimization): {(d.Folds == 1 ? "folded" : "reset")}; {d}");
        CheckReset(d.Folds == 0 && d.Reset == 1, $"an optimized opener with a dead scope local did not reset; {d}");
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
        CheckFold(d.Folds == Rounds, d.Reset == 0, $"not every close folded; {d}");
        CheckReset(d.Skipped > 0, $"the back-off never skipped the check (counter 51); {d}");
        CheckReset(d.Hits == Rounds - d.Skipped, $"the check ran on a skipped close; {d}");
        // 3 checked folds, then checks at 2, 4, 8, 16 closes apart.
        CheckReset(d.Hits <= 8, $"the check ran {d.Hits} times in {Rounds} closes; {d}");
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
        int Scopes = Scale(2000);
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
        CheckReset(reset > 0, "no scope was reset");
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
                // With few scopes (--div) the last one keeps if none did.
                if ((rnd.Next(100) < 5) || ((i == scopes - 1) && (kept.Count == 0)))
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

    // ---------------------------------------------------------------------
    // Site frame cache.

    // 32 references in one local: forced to the stack (passed by ref), so a
    // call to Smear writes a scope reference over every word of a 256-byte
    // window below its caller, where the exit call's frames go next.
    private struct Refs32
    {
        public Node R00, R01, R02, R03, R04, R05, R06, R07, R08, R09, R10, R11, R12, R13, R14, R15;
        public Node R16, R17, R18, R19, R20, R21, R22, R23, R24, R25, R26, R27, R28, R29, R30, R31;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Touch(ref Refs32 r) => r.R00.Value + r.R31.Value;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Smear(Node n)
    {
        Refs32 r;
        r.R00 = n; r.R01 = n; r.R02 = n; r.R03 = n; r.R04 = n; r.R05 = n; r.R06 = n; r.R07 = n;
        r.R08 = n; r.R09 = n; r.R10 = n; r.R11 = n; r.R12 = n; r.R13 = n; r.R14 = n; r.R15 = n;
        r.R16 = n; r.R17 = n; r.R18 = n; r.R19 = n; r.R20 = n; r.R21 = n; r.R22 = n; r.R23 = n;
        r.R24 = n; r.R25 = n; r.R26 = n; r.R27 = n; r.R28 = n; r.R29 = n; r.R30 = n; r.R31 = n;
        return Touch(ref r);
    }

    // Keeps nothing: the scope reference is only left behind on the stack.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long SmearClean(long seed)
    {
        bool entered = s_enter();
        long sum = Smear(MakeChain(seed, 2)) + Graph(seed, 50);
        if (entered)
        {
            s_exit();
        }
        return sum;
    }

    // The chain stays live across the exit (in a callee-saved register or a
    // stack slot of this frame).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node SmearKeep(long seed)
    {
        bool entered = s_enter();
        Node kept = MakeChain(seed, 3);
        Smear(kept);
        if (entered)
        {
            s_exit();
        }
        return kept;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void SmearOut(long seed, out Node result)
    {
        bool entered = s_enter();
        result = MakeChain(seed, 3);
        Smear(result);
        if (entered)
        {
            s_exit();
        }
    }

    // Unoptimized: the chain lives in a reported stack slot of this frame.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static Node SmearKeepNoOpt(long seed)
    {
        bool entered = s_enter();
        Node kept = MakeChain(seed, 3);
        Smear(kept);
        if (entered)
        {
            s_exit();
        }
        return kept;
    }

    // Changes the call depth (and so where the exit frame lies) by depth frames.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T AtDepth<T>(int depth, Func<T> body)
    {
        if (depth <= 0)
        {
            return body();
        }
        T result = AtDepth(depth - 1, body);
        GC.KeepAlive(body);
        return result;
    }

    private static void SiteWarmup()
    {
        _ = SmearClean(5);
        _ = SmearKeep(5);
        SmearOut(5, out Node unused);
        GC.KeepAlive(unused);
        _ = SmearKeepNoOpt(5);
        _ = AtDepth(3, () => SmearClean(5));
    }

    private static void TestSiteCache()
    {
        int Rounds = Scale(200);
        CleanScope(7, 100);
        long expected = SmearClean(11);

        var before = Snapshot.Take();
        for (int i = 0; i < Rounds; i++)
        {
            Check(SmearClean(11) == expected, "smear clean result");
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-cache: {Rounds} clean closes with smeared stacks: {d}");
        CheckReset(d.Reset == Rounds && d.Folds == 0, $"clean closes did not all reset; {d}");
        CheckReset(d.Hits > 0, $"the smear left no stack hit at the exit (the test does not exercise the cache); {d}");
        if (s_siteCache)
        {
            CheckReset(d.Cached > 0, $"the site frame cache cleared no hit (counter 58); {d}");
            CheckReset(d.Fills <= 4, $"the site frame cache filled {d.Fills} times for one site on one thread; {d}");
        }
        else
        {
            Check(d.Cached == 0 && d.Fills == 0, $"the site frame cache ran while switched off; {d}");
        }
        CheckReset(d.Cleared == d.Hits, $"a hit of a clean close was not cleared; {d}");

        // The cache is warm for the exit site: closes that keep a scope object
        // live across the same exit call must still fold, every time. A clean
        // close follows each keeping one, so no back-off site (exit return
        // address and depth) that a clean close may share sees three folds in
        // a row and skips a clean close's check.
        var kept = new List<(Node Node, long Seed)>();
        Node outNode = null;
        before = Snapshot.Take();
        int keeps = 0;
        for (int i = 0; i < 90; i++)
        {
            long seed = 20000 + i * 10;
            var b = Snapshot.Take();
            switch (i % 6)
            {
                case 0: kept.Add((SmearKeep(seed), seed)); keeps++; break;
                case 2: SmearOut(seed, out outNode); kept.Add((outNode, seed)); keeps++; break;
                case 4: kept.Add((SmearKeepNoOpt(seed), seed)); keeps++; break;
                default: Check(SmearClean(11) == expected, "smear clean result"); break;
            }
            var e = Snapshot.Take().Since(b);
            if ((i % 2) == 0)
            {
                CheckFold(e.Reset == 0 && e.Folds == 1, e.Reset == 0, $"close {i} kept a scope object live across the exit but did not fold; {e}");
            }
            else
            {
                CheckReset(e.Reset == 1 && e.Folds == 0, $"clean close {i} did not reset; {e}");
            }
        }
        d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-cache: {keeps} keeping closes among 90 after the cache was warm: {d}");
        Churn(20000);
        for (int k = 0; k < kept.Count; k++)
        {
            Check(ChainIntact(kept[k].Node, kept[k].Seed, 3), $"kept object {k} (seed {kept[k].Seed}) was corrupted");
        }
    }

    private sealed class SiteState
    {
        public int Failures;
        public string FirstFailure;
        public long Kept;
        public long Clean;
    }

    private static void TestSiteThreads()
    {
        const int Threads = 8;
        int Scopes = Scale(1500);
        var state = new SiteState();
        var before = Snapshot.Take();
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() => SiteThreadsBody(id, Scopes, state));
            threads[t].Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-threads: {Threads}x{Scopes} closes from frames of different shapes and depths, kept={state.Kept}: {d}");
        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");
        Check(state.Kept > 0, $"no keeping close; {d}");
        CheckReset(d.Reset > 0, $"no resetting close; {d}");
        Check(d.Reset <= state.Clean, $"more resets ({d.Reset}) than clean closes ({state.Clean}): a keeping close was reset; {d}");
        if (s_siteCache)
        {
            CheckReset(d.Cached > 0, $"the site frame cache cleared no hit (counter 58); {d}");
        }
    }

    private static void SiteThreadsBody(int id, int scopes, SiteState state)
    {
        try
        {
            var rnd = new Random(4321 + id);
            var kept = new List<(Node Node, long Seed)>();
            long expected = SmearClean(11);
            long clean = 0;
            for (int i = 0; i < scopes; i++)
            {
                long seed = 1000000 + (id * 100000) + (i * 10);
                int depth = rnd.Next(0, 12);
                int kind = rnd.Next(100);
                // With few closes (--div) the last one keeps if none did.
                if ((i == scopes - 1) && (kept.Count == 0))
                {
                    kind = 0;
                }
                if (kind < 4)
                {
                    kept.Add((AtDepth(depth, () => SmearKeep(seed)), seed));
                }
                else if (kind < 6)
                {
                    kept.Add((AtDepth(depth, () => { SmearOut(seed, out Node n); return n; }), seed));
                }
                else if (kind < 8)
                {
                    kept.Add((AtDepth(depth, () => SmearKeepNoOpt(seed)), seed));
                }
                else
                {
                    long got = AtDepth(depth, () => SmearClean(11));
                    clean++;
                    if (got != expected)
                    {
                        throw new TestFailure($"thread {id} scope {i}: clean scope result");
                    }
                }
                if ((i % 400) == 399)
                {
                    GC.Collect(i % 3);
                }
            }
            for (int i = 0; i < 20; i++)
            {
                CleanScope(id * 1000 + i, 400);
                clean++;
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
            Interlocked.Add(ref state.Clean, clean);
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref state.Failures) == 1)
            {
                state.FirstFailure = e.Message;
            }
        }
    }

    // No AggressiveOptimization: this opener starts at Tier0, where the chain
    // local stays reported across the exit (every close folds), and is
    // promoted to Tier1 in the middle of the loop, where the chain is dead at
    // the exit unless kept (clean closes reset), while the exit site's cache
    // entry stays warm.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node TierOpener(long seed, bool keep)
    {
        bool entered = s_enter();
        Node chain = MakeChain(seed, 3);
        Smear(chain);
        Node result = keep ? chain : null;
        if (entered)
        {
            s_exit();
        }
        return result;
    }

    private static void TestSiteTier()
    {
        CleanScope(7, 100);
        var kept = new List<(Node Node, long Seed)>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var before = Snapshot.Take();
        long cleanCloses = 0, keepCloses = 0, badKeeps = 0;
        int i = 0;
        // Long enough for the call counting delay and the background Tier1 JIT.
        while (((sw.ElapsedMilliseconds < 1500) || (i < 400)) && (sw.ElapsedMilliseconds < 5000))
        {
            long seed = 3000000 + i * 10;
            bool keep = (i % 8) == 0;
            var b = Snapshot.Take();
            Node n = TierOpener(seed, keep);
            var e = Snapshot.Take().Since(b);
            if (keep)
            {
                keepCloses++;
                // A scope that spilled into gen0 before closing (a folded
                // region per keeping close exhausts the reserved region range,
                // which is small on machines with less memory) carried the
                // chain in gen0 from the spill on: it closes with no close
                // counter at all. It never reset, which is what this checks.
                if (e.Reset != 0 || (!s_stress && ((e.Folds + e.Escaped) != 1) && (e.Spilled == 0)))
                {
                    badKeeps++;
                }
                if (kept.Count < 200)
                {
                    kept.Add((n, seed));
                }
            }
            else
            {
                cleanCloses++;
            }
            i++;
            if ((i % 64) == 0)
            {
                Thread.Sleep(1);
            }
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-tier: {i} closes over {sw.ElapsedMilliseconds} ms ({keepCloses} keeping): {d}");
        Check(badKeeps == 0, $"{badKeeps} closes that kept the chain were reset; {d}");
        CheckReset(d.Reset > 0, $"no clean close reset; {d}");
        Churn(30000);
        for (int k = 0; k < kept.Count; k++)
        {
            Check(ChainIntact(kept[k].Node, kept[k].Seed, 3), $"kept object {k} (seed {kept[k].Seed}) was corrupted");
        }
    }
}
