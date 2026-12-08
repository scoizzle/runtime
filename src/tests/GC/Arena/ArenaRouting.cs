// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope routing test (experimental GC prototype).
//
// While a scope is open on a thread, that thread's small-object allocations
// are served from private arena regions; closing the scope folds them into
// gen0. Every sub-test runs whether or not arena scopes are active; when they
// are inactive the scopes are inert and only the data checks apply.
//
// The scope contract, obeyed by everything that runs inside a scope here:
// while a scope is open, and at the moment it closes, no heap object outside
// that scope's arena regions may refer to an object inside them (stack slots
// and GC handles are fine). Finalizable and large objects allocated in the
// scope are outside the arena. Code that runs inside a scope is warmed up
// outside first, does not format strings and does not call Check (checks run
// after the scope closes). '--violate <kind>' breaks the contract on purpose.

using System;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class Node
{
    public long Value;
    public Node Next;
    public Node Left;
    public object Pre;
    public byte[] Data;
}

internal sealed class FinalizableThing
{
    public long Value;

    ~FinalizableThing()
    {
        Interlocked.Increment(ref Program.s_finalized);
    }
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private static readonly MethodInfo s_enterMethod =
        typeof(GC).GetMethod("_EnterArenaScope", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_exitMethod =
        typeof(GC).GetMethod("_ExitArenaScope", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_counterMethod =
        typeof(GC).GetMethod("_GetArenaCounter", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly Func<bool> s_enter =
        (Func<bool>)s_enterMethod.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)s_exitMethod.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)s_counterMethod.CreateDelegate(typeof(Func<int, long>));

    // Counter ids (contract with the GC).
    private const int OpenOnContext = 0;
    private const int ScopesOpened = 1;
    private const int ScopesClosed = 2;
    private const int InertEnters = 3;
    private const int BytesAllocated = 4;
    private const int RegionsAcquired = 5;
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedCap = 7;
    private const int RegionsFoldedGc = 8;
    private const int EphemeralGcsInPlace = 9;
    private const int BytesWalked = 10;
    private const int FinalizableDiverted = 11;
    private const int VerifyChecks = 13;
    private const int GcsPaced = 14;

    private const long MB = 1024 * 1024;
    // Approximate bytes per node built by BuildGraph (node + data array).
    private const long NodeBytes = 120;

    internal static int s_finalized;

    private static bool s_active;
    private static long s_cap;
    private static bool s_capFromEnv;
    private static string s_test = "";
    private static Node s_preObject;
    private static long s_sink;

    private static long C(int id) => s_getCounter(id);

    // The desired allocation budget of a generation, summed over the heaps
    // (CoreLib's internal GC.GetGenerationBudget).
    private static long GenerationBudget(int generation) =>
        (long)typeof(GC).GetMethod("GetGenerationBudget", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { generation });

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
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        s_active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1";

        // This test checks fold-at-close semantics and keeps objects alive
        // after their scope exits on purpose, which the reuse-at-close
        // contract forbids (ArenaReuse covers that mode).
        if (s_active && Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1")
        {
            Console.WriteLine("SKIP reuse-mode");
            return 100;
        }

        s_cap = 0x4000000;
        string capText = Environment.GetEnvironmentVariable("DOTNET_GCArenaMaxSize");
        if (!string.IsNullOrEmpty(capText))
        {
            // GC config integers are hexadecimal.
            if (capText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                capText = capText.Substring(2);
            }
            s_cap = long.Parse(capText, System.Globalization.NumberStyles.HexNumber);
            s_capFromEnv = true;
        }

        (string Name, Action Body)[] tests =
        {
            ("alive-after-exit", TestAliveAfterExit),
            ("accounting", TestAccounting),
            ("gc-in-scope-gen2", TestGcInScopeGen2),
            ("handles", TestHandles),
            ("finalizable-and-large", TestFinalizableAndLarge),
            ("cap", TestCap),
            ("nesting-and-exceptions", TestNestingAndExceptions),
            ("thread-death", TestThreadDeath),
            ("gc-in-scope-ephemeral", TestGcInScopeEphemeral),
            ("stress", TestStress),
            ("pacing", TestPacing),
        };

        bool verifyClose = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose") == "1";
        if (violate != null)
        {
            return Violate(violate);
        }

        long verifyChecksBefore = C(VerifyChecks);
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

            if (s_active && verifyClose)
            {
                s_test = "verify-close";
                Check(C(VerifyChecks) > verifyChecksBefore, "counter 13 did not grow with GCArenaVerifyClose=1");
            }
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            return 1;
        }

        Console.WriteLine("PASS active=" + (s_active ? "True" : "False") + " tests=" + run);
        return 100;
    }

    // ---------------------------------------------------------------------
    // Deliberate contract violations (--violate <kind>). With
    // DOTNET_GCArenaVerifyClose=1 the GC must report the violation when the
    // scope closes or spills and terminate the process; returning from here is
    // a failure. 'cap' needs a small cap (DOTNET_GCArenaMaxSize <= 0x800000).

    private static object s_staticSlot;

    private static int Violate(string kind)
    {
        // Run the code paths outside a scope first (static base, JIT).
        s_staticSlot = new Node();
        s_staticSlot = null;
        Node older = new Node();
        older.Next = new Node();
        older.Next = null;
        object[] warmHolder = new object[25_000];
        warmHolder[0] = new Node();
        AllocGarbage(64 * 1024);
        GC.KeepAlive(warmHolder);
        warmHolder = null;
        GC.Collect();
        GC.Collect();

        if (kind == "static")
        {
            bool entered = s_enter();
            s_staticSlot = new Node { Value = 1 };
            s_exit();
            Console.WriteLine("FAIL: violate static: no violation reported (enter returned " + entered + ")");
            return 1;
        }

        if (kind == "older")
        {
            int generation = GC.GetGeneration(older);
            if (generation != 2)
            {
                Console.WriteLine("FAIL: violate older: pre-scope object is in generation " + generation + ", expected 2");
                return 1;
            }

            bool entered = s_enter();
            older.Next = new Node { Value = 2 };
            s_exit();
            GC.KeepAlive(older);
            Console.WriteLine("FAIL: violate older: no violation reported (enter returned " + entered + ")");
            return 1;
        }

        if (kind == "cap")
        {
            if (!s_capFromEnv || (s_cap > 8 * MB))
            {
                Console.WriteLine("FAIL: violate cap: needs DOTNET_GCArenaMaxSize <= 0x800000, cap is " + s_cap);
                return 1;
            }

            // A 200,000-byte object[] allocated in the scope is a large object,
            // outside the arena. Filling it with scope objects breaks the
            // contract; the spill at the cap must catch it (the close does not
            // check a spilled scope).
            bool entered = s_enter();
            object[] holder = new object[25_000];
            for (int i = 0; i < holder.Length; i++)
            {
                holder[i] = new Node { Value = i };
            }
            AllocGarbage(s_cap + MB);
            s_exit();
            GC.KeepAlive(holder);
            Console.WriteLine("FAIL: violate cap: no violation reported (enter returned " + entered + ", counter 7 = " + C(RegionsFoldedCap) + ")");
            return 1;
        }

        Console.WriteLine("FAIL: violate: unknown kind " + kind);
        return 1;
    }

    // ---------------------------------------------------------------------
    // Workloads. Everything here may run inside a scope.

    private static long NodeValue(int seed, long i) => (seed * 1_000_003L) + i;

    private static int DataLength(long i) => 16 + (int)(i % 48);

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node BuildGraph(int seed, int count, object pre)
    {
        Node[] ring = new Node[1024];
        Node prev = null;
        for (int i = 0; i < count; i++)
        {
            Node n = new Node();
            n.Value = NodeValue(seed, i);
            byte[] data = new byte[DataLength(i)];
            for (int j = 0; j < data.Length; j++)
            {
                data[j] = (byte)(seed + i + j);
            }
            n.Data = data;
            n.Next = prev;
            n.Left = ring[(i * 31) & 1023];
            n.Pre = pre;
            ring[i & 1023] = n;
            prev = n;
        }
        return prev;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Checksum(Node root)
    {
        long sum = 0;
        for (Node n = root; n != null; n = n.Next)
        {
            sum = (sum * 31) + n.Value;
            byte[] data = n.Data;
            for (int j = 0; j < data.Length; j++)
            {
                sum += data[j];
            }
            sum += data.Length;
            if (n.Left != null)
            {
                sum += n.Left.Value * 7;
            }
        }
        return sum;
    }

    // What Checksum returns for BuildGraph (seed, count), computed without
    // allocating.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Expected(int seed, int count)
    {
        long sum = 0;
        for (long i = count - 1; i >= 0; i--)
        {
            sum = (sum * 31) + NodeValue(seed, i);
            int length = DataLength(i);
            for (int j = 0; j < length; j++)
            {
                sum += (byte)(seed + i + j);
            }
            sum += length;
            long k = (i * 31) & 1023;
            if (i - 1 >= k)
            {
                long left = k + (((i - 1 - k) / 1024) * 1024);
                sum += NodeValue(seed, left) * 7;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool AllPreAre(Node root, object pre)
    {
        for (Node n = root; n != null; n = n.Next)
        {
            if (!ReferenceEquals(n.Pre, pre))
            {
                return false;
            }
        }
        return true;
    }

    // Allocates about 'bytes' of short-lived small objects.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long AllocGarbage(long bytes)
    {
        long total = 0;
        long sink = 0;
        int i = 0;
        while (total < bytes)
        {
            byte[] b = new byte[1000];
            b[i % 1000] = 1;
            sink += b[i % 1000] + b.Length;
            total += 1024; // 1000 bytes + array header, aligned
            i++;
        }
        s_sink = sink;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void MakeHandles(int seed, out GCHandle strong, out GCHandle weak)
    {
        Node s = BuildGraph(seed, 512, null);
        Node w = BuildGraph(seed + 1, 64, null);
        strong = GCHandle.Alloc(s, GCHandleType.Normal);
        weak = GCHandle.Alloc(w, GCHandleType.Weak);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int MakeFinalizable()
    {
        FinalizableThing f = new FinalizableThing();
        f.Value = 5;
        return GC.GetGeneration(f);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ThrowInScope(bool enter, out long sum)
    {
        bool entered = enter && s_enter();
        try
        {
            Node n = BuildGraph(8, 256, null);
            sum = Checksum(n);
            throw new InvalidOperationException("arena-test");
        }
        finally
        {
            if (entered)
            {
                s_exit();
            }
        }
    }

    private static unsafe nint AddressOf(object o) => *(nint*)Unsafe.AsPointer(ref o);

    private static void Warmup()
    {
        s_preObject = new Node { Value = 42 };
        Node g = BuildGraph(100, 2048, s_preObject);
        Check(Checksum(g) == Expected(100, 2048), "warmup checksum");
        Check(AllPreAre(g, s_preObject), "warmup pre");
        Check(AddressOf(g) != 0, "warmup address");
        AllocGarbage(64 * 1024);

        MakeHandles(100, out GCHandle hs, out GCHandle hw);
        Check(hs.Target != null, "warmup strong handle");
        _ = hw.Target;
        IntPtr p = GCHandle.ToIntPtr(hs);
        GCHandle.FromIntPtr(p).Free();
        hw.Free();

        MakeFinalizable();
        byte[] big = new byte[200_000];
        big[0] = 1;
        Check(GC.GetGeneration(big) >= 0, "warmup large");

        try
        {
            ThrowInScope(false, out long _);
        }
        catch (InvalidOperationException e) when (e.Message == "arena-test")
        {
        }

        Thread t = new Thread(() => DyingThreadBody(false));
        t.Start();
        t.Join();

        Node x = MakeYoungChain(51);
        EphemeralResult r = default;
        EphemeralInScope(ref x, ref r);
        r.WeakA.Free();
        Thread.Yield();
        _ = DateTime.UtcNow;
        Node[] pres = new Node[] { BuildGraph(901, 16, null) };
        Check(StressIteration(1, 64, pres[0]), "warmup stress iteration");

        GC.Collect(0);
        GC.Collect(1);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        _ = GC.GetTotalMemory(false);
        _ = GC.CollectionCount(0);
        _ = GC.GetAllocatedBytesForCurrentThread();
        for (int id = 0; id < 16; id++)
        {
            _ = C(id);
        }
        bool entered = s_enter();
        if (entered)
        {
            s_exit();
        }
        s_exit();
        Thread.Sleep(1);
        GC.KeepAlive(g);
    }

    // ---------------------------------------------------------------------
    // Sub-tests.

    private static void TestAliveAfterExit()
    {
        GC.Collect();
        long c1 = C(ScopesOpened), c2 = C(ScopesClosed), c4 = C(BytesAllocated);
        long c5 = C(RegionsAcquired), c6 = C(RegionsFoldedExit);
        object pre = s_preObject;
        const int Count = 8192;

        bool entered = s_enter();
        long c0In = C(OpenOnContext);
        Node root = BuildGraph(1, Count, pre);
        int genIn = GC.GetGeneration(root);
        long sumIn = Checksum(root);
        s_exit();
        long c0Out = C(OpenOnContext);
        int genOut = GC.GetGeneration(root);

        long expected = Expected(1, Count);
        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(sumIn == expected, $"checksum inside the scope {sumIn} != {expected}");
        Check(c0Out == 0, $"counter 0 after exit was {c0Out}");
        if (s_active)
        {
            Check(c0In == 1, $"counter 0 inside the scope was {c0In}");
            Check(genIn == 0, $"generation inside the scope was {genIn}");
            Check(genOut == 0, $"generation after exit was {genOut}");
            Check(C(ScopesOpened) == c1 + 1, "counter 1 did not grow by 1");
            Check(C(ScopesClosed) == c2 + 1, "counter 2 did not grow by 1");
            Check(C(BytesAllocated) - c4 >= Count * 64, $"counter 4 grew by only {C(BytesAllocated) - c4}");
            Check(C(RegionsAcquired) > c5, "counter 5 did not grow");
            Check(C(RegionsFoldedExit) > c6, "counter 6 did not grow");
        }
        else
        {
            Check(c0In == 0, $"counter 0 inside an inert scope was {c0In}");
            Check(C(ScopesOpened) == c1 && C(ScopesClosed) == c2, "inert scope changed counters 1/2");
            Check(C(BytesAllocated) == c4, "inert scope changed counter 4");
        }

        GC.Collect(0);
        Check(Checksum(root) == expected, "checksum after gen0 GC");
        Check(AllPreAre(root, pre), "pre-scope reference lost after gen0 GC");
        if (s_active)
        {
            Check(GC.GetGeneration(root) == 1, $"generation after gen0 GC was {GC.GetGeneration(root)}");
        }
        GC.Collect();
        Check(Checksum(root) == expected, "checksum after full GC");
        Check(AllPreAre(root, pre), "pre-scope reference lost after full GC");
        GC.KeepAlive(root);
    }

    private static void TestAccounting()
    {
        // 32MB unless a configured cap is too small to hold it, in which case
        // stay well under the cap (test 'cap' covers spilling).
        long scopeBytes = 32 * MB;
        if (s_cap < scopeBytes + (8 * MB))
        {
            scopeBytes = s_cap / 2;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long startMemory = GC.GetTotalMemory(false);
        int cc0 = GC.CollectionCount(0);
        long c4 = C(BytesAllocated), c6 = C(RegionsFoldedExit), c7 = C(RegionsFoldedCap);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        bool entered = s_enter();
        long allocated = AllocGarbage(scopeBytes);
        long memoryIn = GC.GetTotalMemory(false);
        int cc0In = GC.CollectionCount(0);
        long c4In = C(BytesAllocated);
        long allocatedIn = GC.GetAllocatedBytesForCurrentThread();
        long c0In = C(OpenOnContext);
        s_exit();

        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(allocatedIn - allocatedBefore >= allocated,
            $"GetAllocatedBytesForCurrentThread grew by {allocatedIn - allocatedBefore}, expected at least {allocated}");

        long allocatedAfter = 0;
        if (s_active)
        {
            Check(c0In == 1, $"counter 0 inside the scope was {c0In}");
            Check(cc0In == cc0, $"{cc0In - cc0} gen0 GCs happened while allocating {allocated} bytes in the scope");
            Check(c4In - c4 >= allocated, $"counter 4 grew by {c4In - c4}, expected at least {allocated}");
            Check(C(RegionsFoldedExit) > c6, "counter 6 did not grow at exit");
            Check(C(RegionsFoldedCap) == c7, "the scope spilled");
            // Open arenas count toward GetTotalMemory.
            Check(Math.Abs((memoryIn - startMemory) - allocated) <= allocated / 4,
                $"GetTotalMemory inside the scope grew by {memoryIn - startMemory}, expected about {allocated}");

            // The folded bytes are charged to the gen0 budget, so ordinary
            // allocation must trigger a gen0 GC almost immediately. When the
            // fold exhausted the budget, the close itself started that GC
            // (pacing, counter 14), so GCs are counted from before the exit.
            long budget = GenerationBudget(0);
            while ((GC.CollectionCount(0) == cc0In) && (allocatedAfter < 64 * MB))
            {
                allocatedAfter += AllocGarbage(8 * 1024);
            }
            // Server GC charges the fold to the budget of the heap that owns the
            // scope's regions only; ordinary allocation is then balanced to the
            // heaps with the most budget left, and the next GC comes when any
            // heap runs out. A single thread can therefore allocate up to what
            // is left of the total budget (every heap's desired gen0 budget,
            // set by the full GC at the start, minus the fold).
            long bound = GCSettings.IsServerGC ? Math.Max(0, budget - allocated) + (4 * MB) : 4 * MB;
            Check(allocatedAfter <= bound,
                $"no gen0 GC within {allocatedAfter} bytes after exit (bound {bound}, gen0 budget {budget}, folded {allocated}, paced {C(GcsPaced)})");
        }
        else
        {
            Check(c0In == 0, $"counter 0 inside an inert scope was {c0In}");
            Check(c4In == c4, "inert scope changed counter 4");
            GC.Collect(0);
        }

        long endMemory = GC.GetTotalMemory(false);
        Check(endMemory - startMemory < Math.Max(scopeBytes / 4, MB),
            $"GetTotalMemory went from {startMemory} to {endMemory} after the scope's {scopeBytes} bytes should be gone");
    }

    private static void TestGcInScopeGen2()
    {
        GC.Collect();
        long c2 = C(ScopesClosed), c8 = C(RegionsFoldedGc);
        const int Count = 4096;

        bool entered = s_enter();
        Node a = BuildGraph(2, Count, s_preObject);
        long sumA1 = Checksum(a);
        GC.Collect();
        long c8In = C(RegionsFoldedGc);
        long sumA2 = Checksum(a);
        long c4Before = C(BytesAllocated);
        Node b = BuildGraph(3, Count, a);
        long sumB = Checksum(b);
        long c4After = C(BytesAllocated);
        long c0In = C(OpenOnContext);
        s_exit();

        long expectedA = Expected(2, Count);
        long expectedB = Expected(3, Count);
        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(sumA1 == expectedA, "checksum before the GC");
        Check(sumA2 == expectedA, "checksum after the GC in the scope");
        Check(sumB == expectedB, "checksum of data allocated after the GC");
        Check(C(OpenOnContext) == 0, "counter 0 after exit");
        if (s_active)
        {
            Check(c0In == 1, $"counter 0 inside the scope after the GC was {c0In}");
            Check(c8In > c8, "counter 8 did not grow");
            Check(c4After == c4Before, $"counter 4 grew by {c4After - c4Before} after the GC spilled the scope");
            Check(C(ScopesClosed) == c2 + 1, "counter 2 did not grow by 1");
        }
        else
        {
            Check(C(RegionsFoldedGc) == c8, "inert scope changed counter 8");
        }

        GC.Collect();
        Check(Checksum(a) == expectedA && Checksum(b) == expectedB, "checksum after exit and full GC");
        Check(AllPreAre(a, s_preObject) && AllPreAre(b, a), "references lost");
    }

    private static void TestHandles()
    {
        for (int round = 0; round < 2; round++)
        {
            int gcsInScope = (round == 0) ? 0 : 3;
            int seed = 10 + (round * 2);
            GC.Collect();

            bool entered = s_enter();
            MakeHandles(seed, out GCHandle strong, out GCHandle weak);
            for (int i = 0; i < gcsInScope; i++)
            {
                GC.Collect(0);
            }
            long sumIn = Checksum((Node)strong.Target);
            s_exit();

            GC.Collect(0);
            long expected = Expected(seed, 512);
            Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
            Check(sumIn == expected, $"round {round}: checksum inside the scope");
            Check(strong.Target != null, $"round {round}: strong handle target is gone");
            Check(Checksum((Node)strong.Target) == expected, $"round {round}: strong handle target corrupted");
            Check(weak.Target == null, $"round {round}: weak handle target survived a gen0 GC");
            strong.Free();
            weak.Free();
        }
    }

    private static void TestFinalizableAndLarge()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int finalizedBefore = Volatile.Read(ref s_finalized);
        long c11 = C(FinalizableDiverted);

        bool entered = s_enter();
        Node before = BuildGraph(20, 256, null);
        int finGen = MakeFinalizable();
        byte[] big = new byte[200_000];
        big[199_999] = 7;
        int bigGen = GC.GetGeneration(big);
        Node after = BuildGraph(21, 256, before);
        long sumBefore = Checksum(before);
        long sumAfter = Checksum(after);
        long c11In = C(FinalizableDiverted);
        s_exit();

        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(finGen == 0, $"finalizable object generation was {finGen}");
        Check(bigGen == 2, $"200,000-byte array generation was {bigGen}");
        Check(sumBefore == Expected(20, 256) && sumAfter == Expected(21, 256), "checksum around diverted allocations");
        if (s_active)
        {
            Check(c11In > c11, "counter 11 did not grow");
        }
        else
        {
            Check(c11In == c11, "inert scope changed counter 11");
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        Check(Volatile.Read(ref s_finalized) > finalizedBefore, "finalizer did not run");
        Check(big[199_999] == 7, "large array corrupted");
        Check(Checksum(after) == Expected(21, 256), "checksum after full GC");
    }

    private static void TestCap()
    {
        int count = (int)((16 * MB) / NodeBytes);
        GC.Collect();
        long c7 = C(RegionsFoldedCap);

        bool entered = s_enter();
        Node root = BuildGraph(30, count, s_preObject);
        long sumIn = Checksum(root);
        long c7In = C(RegionsFoldedCap);
        long c0In = C(OpenOnContext);
        s_exit();

        long expected = Expected(30, count);
        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(sumIn == expected, "checksum inside the scope");
        if (s_active)
        {
            Check(c0In == 1, $"counter 0 inside the scope was {c0In}");
            if (s_capFromEnv && (s_cap <= 8 * MB))
            {
                Check(c7In > c7, $"16MB in a scope with cap {s_cap} did not spill");
            }
            else if (s_cap >= 32 * MB)
            {
                Check(c7In == c7, $"16MB in a scope with cap {s_cap} spilled");
            }
        }
        else
        {
            Check(c7In == c7, "inert scope changed counter 7");
        }

        GC.Collect(0);
        Check(Checksum(root) == expected, "checksum after gen0 GC");
        GC.Collect();
        Check(Checksum(root) == expected, "checksum after full GC");
        Check(AllPreAre(root, s_preObject), "pre-scope reference lost");
    }

    private static void TestNestingAndExceptions()
    {
        long c2 = C(ScopesClosed), c3 = C(InertEnters);
        bool outer = s_enter();
        bool inner = s_enter();
        long c0Nested = C(OpenOnContext);
        if (inner)
        {
            s_exit();
        }
        long c0AfterInner = C(OpenOnContext);
        if (outer)
        {
            s_exit();
        }
        long c0Out = C(OpenOnContext);

        Check(outer == s_active, $"outer enter returned {outer}, expected {s_active}");
        Check(!inner, "nested enter returned true");
        Check(c0Out == 0, $"counter 0 after exit was {c0Out}");
        if (s_active)
        {
            Check(c0Nested == 1 && c0AfterInner == 1, "nested enter changed counter 0");
            Check(C(InertEnters) == c3 + 1, "counter 3 did not count the nested enter");
            Check(C(ScopesClosed) == c2 + 1, "counter 2 did not grow by 1");
        }
        else
        {
            Check(C(InertEnters) == c3 + 2, "counter 3 did not count two inert enters");
        }

        c2 = C(ScopesClosed);
        long sum = 0;
        bool caught = false;
        try
        {
            ThrowInScope(true, out sum);
        }
        catch (InvalidOperationException e) when (e.Message == "arena-test")
        {
            caught = true;
        }

        Check(caught, "exception was not caught");
        Check(sum == Expected(8, 256), "checksum inside the throwing scope");
        Check(C(OpenOnContext) == 0, "counter 0 after the exception was not 0");
        if (s_active)
        {
            Check(C(ScopesClosed) == c2 + 1, "counter 2 did not grow by 1 for the throwing scope");
        }
        GC.Collect();
    }

    private static bool s_threadEntered;
    private static long s_threadCounter0;
    private static long s_threadSum;
    private static IntPtr s_threadHandle;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DyingThreadBody(bool enter)
    {
        bool entered = enter && s_enter();
        Node root = BuildGraph(40, 4096, null);
        s_threadSum = Checksum(root);
        s_threadHandle = GCHandle.ToIntPtr(GCHandle.Alloc(root, GCHandleType.Normal));
        s_threadCounter0 = C(OpenOnContext);
        s_threadEntered = entered;
        // The thread ends with the scope still open.
    }

    private static void TestThreadDeath()
    {
        GC.Collect();
        long c2 = C(ScopesClosed), c6 = C(RegionsFoldedExit);
        s_threadEntered = false;
        s_threadSum = 0;
        s_threadCounter0 = -1;
        s_threadHandle = IntPtr.Zero;

        Thread t = new Thread(() => DyingThreadBody(true));
        t.Start();
        t.Join();

        long expected = Expected(40, 4096);
        Check(s_threadEntered == s_active, $"enter on the dying thread returned {s_threadEntered}, expected {s_active}");
        Check(s_threadSum == expected, "checksum on the dying thread");
        Check(s_threadCounter0 == (s_active ? 1 : 0), $"counter 0 on the dying thread was {s_threadCounter0}");
        if (s_active)
        {
            // Thread teardown may finish a little after Join returns.
            for (int i = 0; (i < 1000) && (C(ScopesClosed) == c2); i++)
            {
                Thread.Sleep(10);
            }
            Check(C(ScopesClosed) == c2 + 1, "counter 2 did not grow when the thread died");
            Check(C(RegionsFoldedExit) > c6, "counter 6 did not grow when the thread died");
        }

        GCHandle h = GCHandle.FromIntPtr(s_threadHandle);
        Check(Checksum((Node)h.Target) == expected, "checksum after the thread died");
        GC.Collect(0);
        Check(Checksum((Node)h.Target) == expected, "checksum after gen0 GC");
        GC.Collect();
        Check(Checksum((Node)h.Target) == expected, "checksum after full GC");
        h.Free();
    }

    // ---- 0c: sub-test 9 ----

    private struct EphemeralResult
    {
        public nint AddressBefore;
        public nint AddressAfter;
        public int GenA;
        public int GenXBefore;
        public int GenXAfter;
        public long SumX;
        public bool PreIsX;
        public long C4Before;
        public long C4After;
        public long C8;
        public long C9;
        public long C10;
        public long SumMore;
        public GCHandle WeakA;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node MakeYoungChain(int seed) => BuildGraph(seed, 64, null);

    // Runs inside the scope. x is the only strong reference to X when this
    // is called; it is cleared so that X is referenced only from A (and X
    // itself references its young chain).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void EphemeralInScope(ref Node x, ref EphemeralResult r)
    {
        Node a = new Node();
        a.Value = 77;
        a.Pre = x;
        x = null;
        r.AddressBefore = AddressOf(a);
        r.GenXBefore = GC.GetGeneration(a.Pre);
        GC.Collect(0);
        GC.Collect(1);
        r.AddressAfter = AddressOf(a);
        r.GenA = GC.GetGeneration(a);
        r.GenXAfter = GC.GetGeneration(a.Pre);
        r.C8 = C(RegionsFoldedGc);
        r.C9 = C(EphemeralGcsInPlace);
        r.C10 = C(BytesWalked);
        r.SumX = Checksum((Node)a.Pre);
        r.C4Before = C(BytesAllocated);
        Node more = BuildGraph(52, 512, a);
        r.C4After = C(BytesAllocated);
        r.SumMore = Checksum(more);
        r.PreIsX = AllPreAre(more, a);
        r.WeakA = GCHandle.Alloc(a, GCHandleType.Weak);
    }

    private static void TestGcInScopeEphemeral()
    {
        GC.Collect();
        Node x = MakeYoungChain(50);
        int genX0 = GC.GetGeneration(x);
        long c8 = C(RegionsFoldedGc), c9 = C(EphemeralGcsInPlace), c10 = C(BytesWalked);
        EphemeralResult r = default;

        bool entered = s_enter();
        EphemeralInScope(ref x, ref r);
        s_exit();

        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(r.SumX == Expected(50, 64), "X or its young chain corrupted");
        Check(r.SumMore == Expected(52, 512) && r.PreIsX, "data allocated after the GCs corrupted");
        if (s_active)
        {
            Check(genX0 == 0, $"X started in generation {genX0}");
            Check(r.C9 == c9 + 2, $"counter 9 grew by {r.C9 - c9}, expected 2");
            Check(r.C8 == c8, $"counter 8 grew by {r.C8 - c8}");
            Check(r.C10 > c10, "counter 10 did not grow");
            Check(r.AddressBefore == r.AddressAfter, $"A moved from {r.AddressBefore:x} to {r.AddressAfter:x}");
            Check(r.GenA == 0, $"generation of A was {r.GenA}");
            Check(r.GenXAfter > r.GenXBefore, $"generation of X went from {r.GenXBefore} to {r.GenXAfter}");
            Check(r.C4After > r.C4Before, "counter 4 did not grow after the ephemeral GCs");
        }

        GC.Collect(0);
        if (s_active)
        {
            Check(r.WeakA.Target == null, "weak handle to A survived exit and a gen0 GC");
        }
        r.WeakA.Free();
    }

    // ---- 0c: sub-test 10 ----

    // ---------------------------------------------------------------------
    // Gen0 pacing: a program that allocates only inside scopes must still get
    // gen0 GCs at the gen0 budget, started when a fold exhausts it.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void PacingScope()
    {
        bool entered = s_enter();
        AllocGarbage(100 * 1024);
        if (entered)
        {
            s_exit();
        }
    }

    private static void TestPacing()
    {
        bool pacing = s_active && (Environment.GetEnvironmentVariable("DOTNET_GCArenaPaceAtClose") != "0");
        bool smallGen0 =
            (Environment.GetEnvironmentVariable("DOTNET_GCgen0size") == "0x400000") &&
            (Environment.GetEnvironmentVariable("DOTNET_GCgen0MaxBudget") == "0x400000");
        PacingScope();
        GC.Collect();
        long c14 = C(GcsPaced);
        int gen0 = GC.CollectionCount(0);

        // Nothing is allocated outside the scopes in this loop.
        for (int i = 0; i < 2000; i++)
        {
            PacingScope();
        }

        long paced = C(GcsPaced) - c14;
        int gen0Gcs = GC.CollectionCount(0) - gen0;
        if (pacing)
        {
            Check(paced > 0, $"counter 14 did not grow ({gen0Gcs} gen0 GCs over 2000 scopes of 100KB)");
            if (smallGen0)
            {
                Check(gen0Gcs >= 25, $"{gen0Gcs} gen0 GCs over 2000 scopes of 100KB with a 4MB gen0 budget (counter 14 grew by {paced})");
            }
        }
        else
        {
            Check(paced == 0, $"counter 14 grew by {paced} with pacing off");
        }
        GC.Collect();
    }

    private static Node[] s_shared;
    private static int s_stressFailures;
    private static long s_stressIterations;
    private static volatile bool s_stressStop;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool StressIteration(int seed, int count, Node pre)
    {
        bool entered = s_enter();
        Node root = BuildGraph(seed, count, pre);
        bool ok = (Checksum(root) == Expected(seed, count)) && AllPreAre(root, pre);
        Thread.Yield();
        ok &= (Checksum(root) == Expected(seed, count)) && AllPreAre(root, pre);
        if (entered)
        {
            s_exit();
        }
        ok &= (Checksum(root) == Expected(seed, count)) && AllPreAre(root, pre);
        ok &= C(OpenOnContext) == 0;
        return ok;
    }

    private static void StressWorker(int index, DateTime deadline)
    {
        int seed = 1000 + (index * 100_000);
        long iterations = 0;
        while (!s_stressStop && (DateTime.UtcNow < deadline))
        {
            Node pre = s_shared[(int)(iterations % s_shared.Length)];
            if (!StressIteration(seed + (int)(iterations % 50_000), 800, pre))
            {
                Interlocked.Increment(ref s_stressFailures);
            }
            iterations++;
        }
        Interlocked.Add(ref s_stressIterations, iterations);
    }

    private static void StressCollector(DateTime deadline)
    {
        object[] survivors = new object[256];
        int round = 0;
        while (!s_stressStop && (DateTime.UtcNow < deadline))
        {
            for (int i = 0; i < 64; i++)
            {
                survivors[(round * 64 + i) & 255] = new byte[100 + (i * 13)];
            }
            survivors[round & 255] = BuildGraph(7, 32, null);
            round++;
            if ((round % 100) == 0)
            {
                GC.Collect();
            }
            else
            {
                GC.Collect(round & 1);
            }
            Thread.Sleep(2);
        }
        GC.KeepAlive(survivors);
    }

    private static void TestStress()
    {
        GC.Collect();
        s_shared = new Node[16];
        for (int i = 0; i < s_shared.Length; i++)
        {
            s_shared[i] = BuildGraph(900 + i, 16, null);
        }
        GC.Collect();
        GC.Collect();
        long c9 = C(EphemeralGcsInPlace);
        s_stressFailures = 0;
        s_stressIterations = 0;
        s_stressStop = false;

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        Thread[] threads = new Thread[9];
        for (int i = 0; i < 8; i++)
        {
            int index = i;
            threads[i] = new Thread(() => StressWorker(index, deadline));
        }
        threads[8] = new Thread(() => StressCollector(deadline));
        foreach (Thread t in threads)
        {
            t.Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }

        Check(s_stressFailures == 0, $"{s_stressFailures} of {s_stressIterations} iterations saw corrupted data");
        Check(s_stressIterations > 0, "no iterations ran");
        for (int i = 0; i < s_shared.Length; i++)
        {
            Check(Checksum(s_shared[i]) == Expected(900 + i, 16), "shared pre-scope graph corrupted");
        }
        if (s_active)
        {
            Check(C(EphemeralGcsInPlace) > c9, "counter 9 did not grow during the stress run");
        }
        GC.Collect();
    }
}
