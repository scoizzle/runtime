// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope size hint and reuse-at-close test (experimental GC prototype).
//
// A size hint (GC._EnterArenaScopeSized) reserves the scope's first block at
// entry, so allocations up to the hint take the JIT fast path. With
// DOTNET_GCArenaReuseAtClose=1 (together with DOTNET_GCArenaUnsafeNoBarrier=1)
// closing a scope does not fold its region into gen0: the region is reset to
// empty and handed to the same thread's next scope, with no GC.
//
// The contract in reuse mode, obeyed by everything that runs inside a scope
// here: at close, no reference of any kind to an object allocated in the scope
// may exist anywhere. That includes heap objects, thread stacks (including
// slots the JIT still reports for frames on the stack although the source
// variable is dead), handles of every kind, the sync block table (an object
// whose lock or hash code was inflated into a sync block), statics and thread
// statics, and runtime-internal structures. After the reset such a reference
// dangles. To make that hold by construction, every scope body is a
// [MethodImpl(MethodImplOptions.NoInlining)] method that returns only
// primitives and is called from a frame that holds no object reference from
// the scope; bodies are JIT-compiled outside any scope first, do not format
// strings, throw, lock, hash or touch statics of reference type, and checks run
// after the scope is closed. '--violate <kind>' breaks the contract on purpose
// (needs DOTNET_GCArenaVerifyClose=1, which aborts the process). The
// count-mode sub-test breaks it on purpose too, and runs only under
// DOTNET_GCArenaVerifyClose=2 or 3 (with reuse), which counts violations and
// folds the offending scope instead of aborting (3 also prints each reference
// as an ARENA ESCAPE line). Under 3, '--violate <kind>' prints FOLDED and
// exits 100 once the violation was counted and folded. With
// DOTNET_GCArenaSafeReset=1 (any oracle mode) '--violate <kind>' must be
// folded by safe reset, not reset: it prints FOLDED and exits 100 when the
// scope was not reset and no miss was counted.
//
// Every sub-test runs whether or not arena scopes are active; when they are
// inactive the scopes are inert and only the data checks apply.

using System;
using System.Buffers;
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
    public Node Pre;
    public byte[] Data;
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class LazyStatics
{
    // Initialized by the class constructor, which first runs inside a scope in
    // --violate cctor. The explicit constructor keeps the type from being
    // beforefieldinit, so it does not run early.
    public static readonly Node Instance;

    static LazyStatics()
    {
        Instance = new Node { Value = 77 };
    }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    // Counter ids (contract with the GC).
    private const int OpenOnContext = 0;
    private const int ScopesOpened = 1;
    private const int ScopesClosed = 2;
    private const int BytesAllocated = 4;
    private const int RegionsAcquired = 5;
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedCap = 7;
    private const int VerifyChecks = 13;
    private const int SizedEnters = 30;
    private const int LockFreeEnters = 31;
    private const int RegionsResetAtClose = 32;
    private const int BytesReclaimedAtClose = 33;
    private const int SlowPathAllocs = 34;
    private const int BytesClearedAtEnter = 35;
    private const int CachedOnContext = 36;
    private const int ViolatingCloses = 37;
    private const int EscapedCloses = 42;
    private const int CheckFolds = 47;
    private const int CheckStackHits = 48;
    private const int CheckStackCleared = 49;
    private const int CheckMisses = 52;
    private const int SafeMisses = 53;
    private const int ViolationsHeap = 38;

    private const long MB = 1024 * 1024;
    // Graph(seed, GraphCount) allocates about 100 KB.
    private const int GraphCount = 850;

    private static bool s_active;
    private static bool s_reuse;
    private static bool s_verify;
    private static bool s_countMode;
    // DOTNET_GCArenaSafeReset=1 with reuse: every clean close must reset, so
    // the tests that expect a reset hold as without safe reset. The run ends
    // with a SAFE line of the close check's counters.
    private static bool s_safe;
    private static long s_cap;
    private static string s_test = "";
    // Set by Scoped: whether the last enter returned true. A primitive, so
    // writing it inside a scope is allowed.
    private static bool s_lastEntered;

    // --stress (GC stress, JIT stress, tiering modes): a scope may fold where
    // a default run expects a reset (a GC inside it spills it, a stack slot
    // the JIT keeps makes the close check fold). Only the "must reset"
    // expectations (resets, cached regions, lock-free enters, regions
    // acquired, no slow-path allocation, no GC) are relaxed; every "must
    // fold" expectation, data check and safety check stays.
    private static bool s_stress;
    // --div <n>: divides the long loop counts (stress runs).
    private static int s_div = 1;

    private static int Scale(int n) => Math.Max(1, n / s_div);

    // DOTNET_GCArenaPoisonReset (1 or 2): a reset quarantines the scope's
    // region and caches a fresh one from the free list instead of reusing it,
    // so expectations about what reusing the same region costs do not apply.
    private static bool s_poison;

    // A "must reset" expectation: relaxed under --stress.
    private static void CheckReset(bool condition, string what)
    {
        if (!s_stress)
        {
            Check(condition, what);
        }
    }

    private static long C(int id) => s_getCounter(id);

    private static void PrintSafeCounters()
    {
        if (s_safe)
        {
            Console.WriteLine("SAFE escapedCloses=" + C(EscapedCloses) + " checkFolds=" + C(CheckFolds) +
                " checkStackHits=" + C(CheckStackHits) + " checkStackCleared=" + C(CheckStackCleared));
        }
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

        s_active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1";
        s_reuse = s_active && Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1";
        s_safe = s_reuse && Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1";
        string poisonText = Environment.GetEnvironmentVariable("DOTNET_GCArenaPoisonReset");
        s_poison = s_reuse && !string.IsNullOrEmpty(poisonText) && poisonText != "0";
        string verifyText = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose");
        s_verify = s_active && (verifyText == "1" || verifyText == "2" || verifyText == "3");
        s_countMode = s_active && (verifyText == "2" || verifyText == "3");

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
        }

        (string Name, Action Body)[] tests =
        {
            ("sized-fastpath", TestSizedFastPath),
            ("overflow", TestOverflow),
            ("large-objects", TestLargeObjects),
            ("reuse", TestReuse),
            ("zeroed", TestZeroed),
            ("gc-mid-scope", TestGcMidScope),
            ("threads", TestThreads),
            ("spill", TestSpill),
            ("zeroed-multi", TestZeroedMulti),
            ("accounting", TestAccounting),
            ("enter-clear", TestEnterClear),
            ("idle-release", TestIdleRelease),
            ("count-mode", TestCountMode),
        };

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

            if (s_verify)
            {
                s_test = "verify-close";
                // Under safe reset the oracle checks only closes that reset; under
                // --stress a run may reset none (every scope spilled at a GC).
                if (!(s_safe && s_stress))
                {
                    Check(C(VerifyChecks) > verifyChecksBefore, "counter 13 did not grow with GCArenaVerifyClose=" + verifyText);
                }
            }
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            PrintSafeCounters();
            return 1;
        }

        PrintSafeCounters();
        Console.WriteLine("PASS active=" + (s_active ? "True" : "False") + " reuse=" + (s_reuse ? "True" : "False") + " tests=" + run);
        return 100;
    }

    // ---------------------------------------------------------------------
    // Scope plumbing. Scoped opens a scope, runs one body and closes the
    // scope; its own frame holds no reference from the scope.

    private enum Body
    {
        Graph,
        Fill,
        CheckZero,
        Chain,
        GcMid,
        Account,
        Escape,
        Large,
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool Enter(nuint hint) => (hint == 0) ? s_enter() : s_enterSized(hint);

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Scoped(nuint hint, Body body, int seed, int count, Node[] pres)
    {
        bool entered = Enter(hint);
        long result = Run(body, seed, count, pres);
        if (entered)
        {
            s_exit();
        }
        s_lastEntered = entered;
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Run(Body body, int seed, int count, Node[] pres)
    {
        switch (body)
        {
            case Body.Graph: return Graph(seed, count);
            case Body.Fill: return Fill(seed, count);
            case Body.CheckZero: return CheckZero(count);
            case Body.Chain: return Chain(seed, count);
            case Body.GcMid: return GcMid(seed, count, pres);
            case Body.Account: return Account(count);
            case Body.Escape: return Escape(seed, count);
            case Body.Large: return Large(seed, count, pres);
            default: return long.MinValue;
        }
    }

    // ---------------------------------------------------------------------
    // Bodies. Everything here may run inside a scope.

    private static int DataLength(long i) => 16 + (int)(i % 48);

    // Builds a graph of 'count' nodes (about 120 bytes each with their data)
    // and returns its checksum.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Graph(int seed, int count)
    {
        Node[] ring = new Node[64];
        Node prev = null;
        for (int i = 0; i < count; i++)
        {
            Node n = new Node();
            n.Value = (seed * 1_000_003L) + i;
            byte[] data = new byte[DataLength(i)];
            for (int j = 0; j < data.Length; j++)
            {
                data[j] = (byte)(seed + i + j);
            }
            n.Data = data;
            n.Next = prev;
            n.Left = ring[(i * 31) & 63];
            ring[i & 63] = n;
            prev = n;
        }
        return Checksum(prev);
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

    // Fills 'count' groups of arrays (about 1.3 KB per group) with non-zero
    // data and references; returns a checksum of what it wrote.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Fill(int seed, int count)
    {
        object[] keep = new object[count];
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            byte[] b = new byte[400];
            b.AsSpan().Fill((byte)(0x80 | seed));
            long[] l = new long[50];
            l.AsSpan().Fill(-1L - seed);
            object[] o = new object[50];
            for (int j = 0; j < o.Length; j++)
            {
                o[j] = b;
            }
            o[0] = l;
            keep[i] = o;
            sum += b[i % 400] + l[i % 50];
        }
        for (int i = 0; i < count; i++)
        {
            object[] o = (object[])keep[i];
            sum += ((long[])o[0])[i % 50] + ((byte[])o[1])[i % 400];
        }
        return sum;
    }

    // Allocates 'count' groups of byte, long and object arrays of the same
    // shapes as Fill and returns how many elements are not zero or null.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long CheckZero(int count)
    {
        object[] keep = new object[count];
        long bad = 0;
        for (int i = 0; i < count; i++)
        {
            byte[] b = new byte[400];
            long[] l = new long[50];
            object[] o = new object[50];
            for (int j = 0; j < b.Length; j++)
            {
                if (b[j] != 0) bad++;
            }
            for (int j = 0; j < l.Length; j++)
            {
                if (l[j] != 0) bad++;
            }
            for (int j = 0; j < o.Length; j++)
            {
                if (o[j] != null) bad++;
            }
            o[0] = b;
            o[1] = l;
            keep[i] = o;
        }
        for (int i = 0; i < count; i++)
        {
            if (keep[i] == null) bad++;
        }
        return bad;
    }

    // A reachable chain of 'count' 1000-byte arrays; returns its checksum.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Chain(int seed, int count)
    {
        Node head = null;
        for (int i = 0; i < count; i++)
        {
            Node n = new Node();
            n.Value = seed + i;
            byte[] data = new byte[1000];
            data[i % 1000] = (byte)(seed + i);
            data[999] = 1;
            n.Data = data;
            n.Next = head;
            head = n;
        }
        long sum = 0;
        for (Node n = head; n != null; n = n.Next)
        {
            sum = (sum * 31) + n.Value + n.Data[(int)((n.Value - seed) % 1000)] + n.Data[999];
        }
        return sum;
    }

    // Graph whose nodes refer to ordinary objects allocated before the scope,
    // checked across gen0, gen1 and blocking gen2 GCs inside the scope.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long GcMid(int seed, int count, Node[] pres)
    {
        Node prev = null;
        for (int i = 0; i < count; i++)
        {
            Node n = new Node();
            n.Value = seed + i;
            n.Data = new byte[24];
            n.Data[i % 24] = (byte)i;
            n.Pre = pres[i % pres.Length];
            n.Next = prev;
            prev = n;
        }

        long s0 = WalkWithPre(prev);
        GC.Collect(0);
        long s1 = WalkWithPre(prev);
        GC.Collect(1);
        long s2 = WalkWithPre(prev);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long s3 = WalkWithPre(prev);

        // Allocation after the gen2 GC (the scope has spilled into gen0).
        Node more = null;
        for (int i = 0; i < count; i++)
        {
            Node n = new Node();
            n.Value = seed - i;
            n.Pre = prev;
            n.Next = more;
            more = n;
        }
        GC.Collect(0);
        long s4 = 0;
        for (Node n = more; n != null; n = n.Next)
        {
            s4 = (s4 * 31) + n.Value + (ReferenceEquals(n.Pre, prev) ? 1 : 1000);
        }

        bool same = (s0 == s1) && (s1 == s2) && (s2 == s3);
        return same ? (s0 ^ s4) : long.MinValue;
    }

    // Readings taken inside the scope by Account (primitives only).
    private static long s_inTotalMemory;
    private static long s_inTotalAllocated;
    private static long s_inTotalAllocatedPrecise;
    private static long s_inThreadAllocated;

    // Allocates 'count' 64-byte arrays and reads the allocation and heap size
    // APIs before returning.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Account(int count)
    {
        object[] keep = new object[count];
        for (int i = 0; i < count; i++)
        {
            keep[i] = new byte[64];
        }
        s_inThreadAllocated = GC.GetAllocatedBytesForCurrentThread();
        s_inTotalAllocated = GC.GetTotalAllocatedBytes(false);
        s_inTotalAllocatedPrecise = GC.GetTotalAllocatedBytes(true);
        s_inTotalMemory = GC.GetTotalMemory(false);
        GC.KeepAlive(keep);
        return keep.Length;
    }

    // Slots that count-mode scopes store into on purpose (allocated outside
    // any scope).
    private static Node[] s_escaped = new Node[64];

    // A small graph, then a node stored into a static array that outlives the
    // scope: a heap reference into the scope at close (a violation).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Escape(int seed, int slot)
    {
        long sum = Graph(seed, 40);
        Node n = new Node();
        n.Value = seed;
        n.Data = new byte[32];
        n.Data[seed % 32] = (byte)seed;
        s_escaped[slot] = n;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long WalkWithPre(Node root)
    {
        long sum = 0;
        for (Node n = root; n != null; n = n.Next)
        {
            sum = (sum * 31) + n.Value + n.Pre.Value + n.Data[(int)(n.Value % 24)] + n.Data.Length;
        }
        return sum;
    }

    // Large objects inside a scope (F1 of the fuzzer campaign): with a size hint
    // above the large-object threshold the context once spanned the whole hint,
    // and the allocation fast paths, which never check the threshold, put large
    // objects into the scope's region as small objects. Allocates an object[],
    // a string and a byte[] of large-object size among small objects, records
    // each one's generation right after its allocation (s_largeGens; 2 is the
    // large object heap, an arena object reports 0) and keeps them in
    // s_largeKept, which is outside every scope: a large object is not in the
    // scope, so the stores record no escape. The object[] refers only to
    // objects from before the scope (pres).
    private const int LargeArrayLength = 12000;      // 96,024 bytes
    private const int LargeStringLength = 100_000;   // about 200 KB
    private const int LargeBytesLength = 200_000;
    private static readonly object[] s_largeKept = new object[3];
    private static readonly int[] s_largeGens = new int[3];

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Large(int seed, int count, Node[] pres)
    {
        long sum = Graph(seed, count);

        object[] refs = new object[LargeArrayLength];
        s_largeGens[0] = GC.GetGeneration(refs);
        for (int i = 0; i < refs.Length; i++)
        {
            refs[i] = pres[i % pres.Length];
        }
        s_largeKept[0] = refs;
        sum += Graph(seed + 1, count);

        string text = new string((char)('a' + (seed % 26)), LargeStringLength);
        s_largeGens[1] = GC.GetGeneration(text);
        s_largeKept[1] = text;
        sum += Graph(seed + 2, count);

        byte[] bytes = new byte[LargeBytesLength];
        s_largeGens[2] = GC.GetGeneration(bytes);
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(seed + (i * 7));
        }
        s_largeKept[2] = bytes;
        return sum + Graph(seed + 3, count);
    }

    // The three objects Large kept are intact; null when they are, else what is wrong.
    private static string LargeIntact(int seed, Node[] pres)
    {
        if (!(s_largeKept[0] is object[] refs) || (refs.Length != LargeArrayLength))
        {
            return "object[] missing or resized";
        }
        for (int i = 0; i < refs.Length; i++)
        {
            if (!ReferenceEquals(refs[i], pres[i % pres.Length]))
            {
                return $"object[] element {i} changed";
            }
        }
        if (!(s_largeKept[1] is string text) || (text.Length != LargeStringLength))
        {
            return "string missing or resized";
        }
        char c = (char)('a' + (seed % 26));
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != c)
            {
                return $"string character {i} changed";
            }
        }
        if (!(s_largeKept[2] is byte[] bytes) || (bytes.Length != LargeBytesLength))
        {
            return "byte[] missing or resized";
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != (byte)(seed + (i * 7)))
            {
                return $"byte[] element {i} changed";
            }
        }
        for (int k = 0; k < 3; k++)
        {
            if (GC.GetGeneration(s_largeKept[k]) != 2)
            {
                return $"large object {k} is in generation {GC.GetGeneration(s_largeKept[k])}";
            }
        }
        return null;
    }

    private static void TestLargeObjects()
    {
        Node[] pres = MakePres(8);
        string[] names = { "object[12000]", "string(100000)", "byte[200000]" };
        long[] hints = { 86 * 1024, 128 * 1024, MB, s_cap };
        for (int h = 0; h < hints.Length; h++)
        {
            for (int round = 0; round < 3; round++)
            {
                int seed = 10 + (h * 3) + round;
                long expected = Graph(seed, 100) + Graph(seed + 1, 100) + Graph(seed + 2, 100) + Graph(seed + 3, 100);
                Array.Clear(s_largeKept);
                Array.Fill(s_largeGens, -1);
                long sum = Scoped((nuint)hints[h], Body.Large, seed, 100, pres);
                string where = $"hint {hints[h]} round {round}";
                Check(sum == expected, $"{where}: small-object checksum {sum} != {expected}");
                for (int k = 0; k < 3; k++)
                {
                    Check(s_largeGens[k] == 2, $"{where}: {names[k]} was allocated in generation {s_largeGens[k]}, not on the large object heap");
                }
                string bad = LargeIntact(seed, pres);
                Check(bad == null, $"{where}: after the close: {bad}");
                GC.Collect();
                bad = LargeIntact(seed, pres);
                Check(bad == null, $"{where}: after a GC: {bad}");
            }
        }
        Array.Clear(s_largeKept);
        GC.KeepAlive(pres);
    }

    // ---------------------------------------------------------------------

    private static void Warmup()
    {
        Node[] pres = MakePres(4);
        Check(Graph(1, 64) == Graph(1, 64), "warmup graph");
        Check(Fill(1, 4) != 0, "warmup fill");
        Check(CheckZero(4) == 0, "warmup zero");
        Check(Chain(1, 16) != 0, "warmup chain");
        Check(GcMid(1, 16, pres) != long.MinValue, "warmup gc-mid");
        Check(Account(4) == 4, "warmup account");
        for (Body b = Body.Graph; b <= Body.Chain; b++)
        {
            Run(b, 1, 4, pres);
        }
        Check(Large(1, 4, pres) != long.MinValue, "warmup large");
        Check(LargeIntact(1, pres) == null, "warmup large intact");
        Array.Clear(s_largeKept);

        Scoped(0, Body.Graph, 1, 4, null);
        Scoped(64 * 1024, Body.Graph, 1, 4, null);
        _ = C(OpenOnContext);
        _ = GC.CollectionCount(0);
        GC.Collect();
        GC.KeepAlive(pres);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node[] MakePres(int count)
    {
        Node[] pres = new Node[count];
        for (int i = 0; i < count; i++)
        {
            pres[i] = new Node { Value = 5000 + (i * 17) };
        }
        return pres;
    }

    // ---------------------------------------------------------------------
    // Sub-tests.

    private static void TestSizedFastPath()
    {
        long expected = Graph(3, GraphCount);
        for (int round = 0; round < 3; round++)
        {
            long c5 = C(RegionsAcquired), c30 = C(SizedEnters), c31 = C(LockFreeEnters), c34 = C(SlowPathAllocs);
            long sum = Scoped(256 * 1024, Body.Graph, 3, GraphCount, null);
            Check(sum == expected, $"round {round}: checksum {sum} != {expected}");
            Check(s_lastEntered == s_active, $"round {round}: enter returned {s_lastEntered}, expected {s_active}");
            if (s_active)
            {
                Check(C(SizedEnters) - c30 == 1, $"round {round}: counter 30 grew by {C(SizedEnters) - c30}");
                // The hint covers the scope, but no context may hold a large
                // object: the first block stops below loh_size_threshold and the
                // slow path hands out the rest of the hint, once for this ~100 KB scope.
                CheckReset(C(SlowPathAllocs) - c34 <= 1, $"round {round}: counter 34 grew by {C(SlowPathAllocs) - c34} with a hint that covers the scope");
                long acquired = C(RegionsAcquired) - c5;
                long fromCache = C(LockFreeEnters) - c31;
                CheckReset(acquired + fromCache == 1, $"round {round}: {acquired} regions acquired and {fromCache} cached enters, expected one region in all");
                if (!s_reuse)
                {
                    CheckReset(acquired == 1, $"round {round}: {acquired} regions acquired without reuse");
                }
            }
            else
            {
                Check(C(SizedEnters) == c30, "inert scope changed counter 30");
            }
        }
    }

    private static void TestOverflow()
    {
        // About 100 KB with a 16 KB hint, then about 10 MB (more than two
        // regions) with a 64 KB hint.
        long expectedGraph = Graph(4, GraphCount);
        int chainCount = Math.Max(100, Scale(10_000));
        long expectedChain = Chain(5, chainCount);
        for (int round = 0; round < 3; round++)
        {
            long c34 = C(SlowPathAllocs);
            long sum = Scoped(16 * 1024, Body.Graph, 4, GraphCount, null);
            Check(sum == expectedGraph, $"round {round}: graph checksum {sum} != {expectedGraph}");
            if (s_active)
            {
                CheckReset(C(SlowPathAllocs) > c34, $"round {round}: counter 34 did not grow beyond the hint");
            }

            long c5 = C(RegionsAcquired), c7 = C(RegionsFoldedCap);
            sum = Scoped(64 * 1024, Body.Chain, 5, chainCount, null);
            Check(sum == expectedChain, $"round {round}: chain checksum {sum} != {expectedChain}");
            if (s_active && (C(RegionsFoldedCap) == c7))
            {
                // Not spilled at a small cap: the scope spans several regions.
                CheckReset(C(RegionsAcquired) - c5 >= 2, $"round {round}: a 10 MB scope acquired {C(RegionsAcquired) - c5} regions");
            }

            // The next scope on the thread still works.
            sum = Scoped(128 * 1024, Body.Graph, 4, GraphCount, null);
            Check(sum == expectedGraph, $"round {round}: graph checksum after overflow {sum} != {expectedGraph}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ReuseLoop(int scopes, long[] expected, out long mismatches)
    {
        long bad = 0, combined = 0;
        for (int i = 0; i < scopes; i++)
        {
            int k = i & 15;
            long sum = Scoped(128 * 1024, Body.Graph, 100 + k, GraphCount, null);
            if (sum != expected[k]) bad++;
            combined = (combined * 31) + sum;
        }
        mismatches = bad;
        return combined;
    }

    private static void TestReuse()
    {
        int Scopes = Scale(10_000);
        long[] expected = new long[16];
        for (int k = 0; k < 16; k++)
        {
            expected[k] = Graph(100 + k, GraphCount);
        }
        ReuseLoop(16, expected, out long warmBad);
        Check(warmBad == 0, "warm-up loop mismatches");

        // A blocking gen2 GC releases any cached region, so the first scope
        // below acquires the one region the rest reuse.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int cc0 = GC.CollectionCount(0);
        long c5 = C(RegionsAcquired), c6 = C(RegionsFoldedExit), c31 = C(LockFreeEnters);
        long c32 = C(RegionsResetAtClose), c33 = C(BytesReclaimedAtClose), c34 = C(SlowPathAllocs);
        long c1 = C(ScopesOpened), c2 = C(ScopesClosed);

        ReuseLoop(Scopes, expected, out long mismatches);

        int cc0After = GC.CollectionCount(0);
        long d5 = C(RegionsAcquired) - c5, d6 = C(RegionsFoldedExit) - c6, d31 = C(LockFreeEnters) - c31;
        long d32 = C(RegionsResetAtClose) - c32, d33 = C(BytesReclaimedAtClose) - c33, d34 = C(SlowPathAllocs) - c34;

        Check(mismatches == 0, $"{mismatches} of {Scopes} scopes had a wrong checksum");
        if (s_active)
        {
            Check(C(ScopesOpened) - c1 == Scopes && C(ScopesClosed) - c2 == Scopes, "counters 1/2 did not grow by the scope count");
            // One hand-out of the rest of the 128 KB hint per ~100 KB scope (the
            // first block stops below loh_size_threshold).
            CheckReset(d34 <= Scopes, $"counter 34 grew by {d34} over {Scopes} scopes");
        }
        if (s_reuse)
        {
            CheckReset(d5 == 1, $"{d5} regions acquired for {Scopes} reused scopes, expected 1");
            CheckReset(d31 == Scopes - 1, $"counter 31 grew by {d31}, expected {Scopes - 1}");
            CheckReset(d32 == Scopes, $"counter 32 grew by {d32}, expected {Scopes}");
            CheckReset(d33 >= Scopes * 80_000L, $"counter 33 grew by only {d33}");
            CheckReset(d6 == 0, $"counter 6 grew by {d6} in reuse mode");
            CheckReset(cc0After == cc0, $"{cc0After - cc0} gen0 GCs during {Scopes} reused scopes");
        }
        else if (s_active)
        {
            Check(d31 == 0 && d32 == 0, "counters 31/32 moved without reuse");
        }
    }

    private static void TestZeroed()
    {
        // Fill(count) writes about 1.3 KB per group; CheckZero allocates the
        // same shapes. The second scope is smaller, the third larger than the
        // first (beyond the dirty part and beyond the 128 KB hint).
        long expectedFill = Fill(7, 150);
        foreach (nuint hint in new nuint[] { 128 * 1024, 0 })
        {
            for (int round = 0; round < 4; round++)
            {
                long sum = Scoped(hint, Body.Fill, 7, 150, null);
                Check(sum == expectedFill, $"hint {hint} round {round}: fill checksum {sum} != {expectedFill}");

                if (round == 2)
                {
                    // An ephemeral GC while the region is idle in the cache.
                    GC.Collect(0);
                    GC.Collect(1);
                }

                long bad = Scoped(hint, Body.CheckZero, 0, 60, null);
                Check(bad == 0, $"hint {hint} round {round}: smaller scope saw {bad} non-zero elements");

                sum = Scoped(hint, Body.Fill, 7, 150, null);
                Check(sum == expectedFill, $"hint {hint} round {round}: second fill checksum {sum} != {expectedFill}");

                bad = Scoped(hint, Body.CheckZero, 0, 400, null);
                Check(bad == 0, $"hint {hint} round {round}: larger scope saw {bad} non-zero elements");
            }
        }
    }

    private static void TestGcMidScope()
    {
        int Count = Math.Max(50, Scale(4000));
        for (int round = 0; round < 3; round++)
        {
            nuint hint = (round == 1) ? 0 : (nuint)(256 * 1024);
            Node[] pres = MakePres(16);
            long expected = GcMid(300 + round, Count, pres);
            Check(expected != long.MinValue, "unscoped run changed across GCs");

            pres = MakePres(16);   // fresh gen0 objects for the scope to refer to
            long c8 = C(8), c32 = C(RegionsResetAtClose);
            long sum = Scoped(hint, Body.GcMid, 300 + round, Count, pres);
            Check(sum == expected, $"round {round}: checksum {sum} != {expected} (MinValue = changed across GCs in the scope)");
            for (int i = 0; i < pres.Length; i++)
            {
                Check(pres[i].Value == 5000 + (i * 17), $"round {round}: pre-scope object {i} corrupted");
            }
            if (s_active)
            {
                // Under GC stress every stress GC may be a blocking gen2 GC that
                // spills the scope before its first allocation (0 regions folded,
                // counter 8 unchanged): there the scope must still not be reset.
                Check((C(8) > c8) || (s_stress && (C(RegionsResetAtClose) == c32)),
                    $"round {round}: the gen2 GC in the scope did not fold it (counter 8)");
            }

            // Later scopes on the thread work.
            long g = Scoped(128 * 1024, Body.Graph, 9, GraphCount, null);
            Check(g == Graph(9, GraphCount), $"round {round}: scope after a GC in a scope");
            GC.KeepAlive(pres);
        }
    }

    private sealed class ThreadsState
    {
        public long Failures;
        public long Scopes;
        public int Running;
        public int ExitedWithCache;
        public string FirstFailure;
    }

    private static void TestThreads()
    {
        const int Threads = 16;
        int baseScopes = Math.Max(2, (s_verify ? 60 : 400) / s_div) & ~1;
        long[] expected = new long[8];
        for (int k = 0; k < expected.Length; k++)
        {
            expected[k] = Graph(200 + k, GraphCount / 2);
        }

        var state = new ThreadsState();
        state.Running = Threads;
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            // Odd threads stop early and exit holding a cached region.
            int scopes = ((id & 1) != 0) ? baseScopes / 2 : baseScopes;
            threads[t] = new Thread(() => ThreadBody(id, scopes, expected, state));
            threads[t].Start();
        }

        var collector = new Thread(() =>
        {
            int n = 0;
            while (Volatile.Read(ref state.Running) > 0)
            {
                GC.Collect(n % 3, GCCollectionMode.Forced, blocking: true);
                n++;
                Thread.Sleep(2);
            }
        });
        collector.Start();

        foreach (Thread t in threads)
        {
            t.Join();
        }
        collector.Join();

        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");
        long expectedScopes = (Threads / 2) * (baseScopes + (baseScopes / 2));
        Check(state.Scopes == expectedScopes, $"{state.Scopes} scopes ran, expected {expectedScopes}");
        if (s_reuse)
        {
            CheckReset(state.ExitedWithCache > 0, "no thread exited while holding a cached region");
        }

        // The exited threads' arena state is gone; this thread still works.
        long g = Scoped(128 * 1024, Body.Graph, 200, GraphCount / 2, null);
        Check(g == expected[0], "scope after the threads finished");
    }

    private static void ThreadBody(int id, int scopes, long[] expected, ThreadsState state)
    {
        try
        {
            long failures = ThreadLoop(id, scopes, expected);
            // The thread exits right after this, holding its cached region if it has one.
            if (C(CachedOnContext) == 1)
            {
                Interlocked.Increment(ref state.ExitedWithCache);
            }
            if (failures != 0)
            {
                Interlocked.Add(ref state.Failures, failures);
                Interlocked.CompareExchange(ref state.FirstFailure, "thread " + id + ": checksum mismatch", null);
            }
            Interlocked.Add(ref state.Scopes, scopes);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref state.Failures);
            Interlocked.CompareExchange(ref state.FirstFailure, "thread " + id + ": " + e, null);
        }
        finally
        {
            Interlocked.Decrement(ref state.Running);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ThreadLoop(int id, int scopes, long[] expected)
    {
        long bad = 0;
        for (int i = 0; i < scopes; i++)
        {
            int k = (id + i) & 7;
            // Alternate hinted and unhinted scopes, and some larger than the hint.
            nuint hint = ((i % 3) == 0) ? 0 : (nuint)(64 * 1024);
            long sum = Scoped(hint, Body.Graph, 200 + k, GraphCount / 2, null);
            if (sum != expected[k]) bad++;
            if ((i % 50) == 7)
            {
                long z = Scoped(hint, Body.CheckZero, 0, 100, null);
                if (z != 0) bad++;
            }
        }
        return bad;
    }

    private static void TestSpill()
    {
        // A chain node takes about 1.07 KB with its data: a scope of this many
        // allocates about a quarter more than the cap (64 MB by default,
        // DOTNET_GCArenaMaxSize otherwise) and spills into gen0.
        int count = (int)Math.Min((s_cap + (s_cap / 4)) / 1000, 400_000);
        bool spills = (count * 1000L) > s_cap;
        long expectedChain = Chain(11, count);
        long expectedGraph = Graph(12, GraphCount);
        for (int round = 0; round < 2; round++)
        {
            long c7 = C(RegionsFoldedCap), c8 = C(8);
            long sum = Scoped(128 * 1024, Body.Chain, 11, count, null);
            Check(sum == expectedChain, $"round {round}: chain checksum {sum} != {expectedChain}");
            if (s_active && spills)
            {
                // Under stress a GC may fold the scope before the cap does (counter 8).
                bool folded = (C(RegionsFoldedCap) > c7) || (s_stress && (C(8) > c8));
                Check(folded, $"round {round}: a {count}-node scope did not spill at the cap {s_cap} (counter 7)");
            }

            for (int i = 0; i < Scale(20); i++)
            {
                long g = Scoped((i & 1) == 0 ? (nuint)(128 * 1024) : 0, Body.Graph, 12, GraphCount, null);
                Check(g == expectedGraph, $"round {round}: scope {i} after the spill: checksum {g} != {expectedGraph}");
            }
        }
    }

    private static void TestZeroedMulti()
    {
        // Fill(5000) writes about 6.5 MB, more than one 4 MB region, so the
        // scope spans regions; the reset keeps the first and releases the rest.
        // The next scopes (one spanning regions, one small) must see zeroed
        // memory everywhere.
        // --div makes the scopes smaller than a region (single-region resets).
        int fillCount = Math.Max(60, Scale(5000));
        int zeroCount = Math.Max(60, Scale(4000));
        long expectedFill = Fill(9, fillCount);
        foreach (nuint hint in new nuint[] { 128 * 1024, 0 })
        {
            for (int round = 0; round < 3; round++)
            {
                long c5 = C(RegionsAcquired), c7 = C(RegionsFoldedCap);
                long sum = Scoped(hint, Body.Fill, 9, fillCount, null);
                Check(sum == expectedFill, $"hint {hint} round {round}: fill checksum {sum} != {expectedFill}");
                if (s_active && (C(RegionsFoldedCap) == c7))
                {
                    CheckReset(C(RegionsAcquired) - c5 >= 1, $"hint {hint} round {round}: a 6.5 MB scope acquired {C(RegionsAcquired) - c5} regions");
                }

                long bad = Scoped(hint, Body.CheckZero, 0, zeroCount, null);
                Check(bad == 0, $"hint {hint} round {round}: multi-region scope after a multi-region reset saw {bad} non-zero elements");

                bad = Scoped(hint, Body.CheckZero, 0, 60, null);
                Check(bad == 0, $"hint {hint} round {round}: small scope after a multi-region reset saw {bad} non-zero elements");
            }
        }
    }

    private static void TestAccounting()
    {
        // A 4 MB hint of which about 7 KB is used. Inside the scope and after
        // its close (a reset in reuse mode) the heap size and the allocated
        // byte counts must reflect what was allocated, not the block.
        const nuint Hint = 4 * 1024 * 1024;
        const int Count = 100;
        const long Slack = 256 * 1024;
        for (int round = 0; round < 5; round++)
        {
            long memoryBefore = GC.GetTotalMemory(false);
            long totalBefore = GC.GetTotalAllocatedBytes(false);
            long preciseBefore = GC.GetTotalAllocatedBytes(true);
            long threadBefore = GC.GetAllocatedBytesForCurrentThread();

            long n = Scoped(Hint, Body.Account, 0, Count, null);
            Check(n == Count, $"round {round}: body returned {n}");

            long threadAfter = GC.GetAllocatedBytesForCurrentThread();
            long totalAfter = GC.GetTotalAllocatedBytes(false);
            long memoryAfter = GC.GetTotalMemory(false);

            // What the scope allocated: the thread's precise count across it.
            // (Inside the scope that count also includes the unused part of
            // the parked gen0 quantum, so it is only bounded.)
            long used = threadAfter - threadBefore;
            long threadDelta = used;
            Check(used >= Count * 64 && used < 64 * 1024,
                $"round {round}: GetAllocatedBytesForCurrentThread grew by {used} across the scope");
            Check(s_inThreadAllocated - threadBefore <= used + (64 * 1024),
                $"round {round}: GetAllocatedBytesForCurrentThread grew by {s_inThreadAllocated - threadBefore} inside a scope that used {used} bytes");
            Check(s_inTotalMemory - memoryBefore <= MB,
                $"round {round}: GetTotalMemory grew by {s_inTotalMemory - memoryBefore} inside a scope that used {used} bytes");
            Check(s_inTotalAllocated - totalBefore <= used + Slack,
                $"round {round}: GetTotalAllocatedBytes(false) grew by {s_inTotalAllocated - totalBefore} inside a scope that used {used} bytes");
            long preciseInside = s_inTotalAllocatedPrecise - preciseBefore;
            Check(preciseInside >= used - Slack && preciseInside <= used + Slack,
                $"round {round}: GetTotalAllocatedBytes(true) grew by {preciseInside} inside a scope that used {used} bytes");

            Check(totalAfter - totalBefore <= threadDelta + Slack,
                $"round {round}: GetTotalAllocatedBytes(false) grew by {totalAfter - totalBefore} across a scope that used {used} bytes");
            Check(memoryAfter - memoryBefore <= MB,
                $"round {round}: GetTotalMemory grew by {memoryAfter - memoryBefore} across a scope that used {used} bytes");
        }

        // Many hinted scopes: the approximate total must not run ahead of
        // what the thread allocated.
        long total0 = GC.GetTotalAllocatedBytes(false);
        long thread0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            Scoped(Hint, Body.Account, 0, Count, null);
        }
        long thread1 = GC.GetAllocatedBytesForCurrentThread();
        long total1 = GC.GetTotalAllocatedBytes(false);
        Check(total1 - total0 <= (thread1 - thread0) + Slack,
            $"GetTotalAllocatedBytes(false) grew by {total1 - total0} over 20 hinted scopes that allocated {thread1 - thread0} bytes");
    }

    private static void TestEnterClear()
    {
        // A 4 MB hint, about 10 KB used per scope. After the first scope in a
        // region, an enter clears only what the earlier scopes dirtied.
        const nuint Hint = 4 * 1024 * 1024;
        const int Nodes = 85;   // about 10 KB
        int scopes = Math.Max(2, s_reuse ? Scale(1000) : 20);   // without reuse every scope takes (and commits) a fresh region
        long expected = Graph(31, Nodes);

        long c30 = C(SizedEnters);
        long sum = Scoped(Hint, Body.Graph, 31, Nodes, null);
        Check(sum == expected, $"first scope: checksum {sum} != {expected}");

        long maxCleared = 0, totalCleared = 0;
        long bad = 0;
        for (int i = 1; i < scopes; i++)
        {
            long before = C(BytesClearedAtEnter);
            sum = Scoped(Hint, Body.Graph, 31, Nodes, null);
            long cleared = C(BytesClearedAtEnter) - before;
            if (sum != expected) bad++;
            maxCleared = Math.Max(maxCleared, cleared);
            totalCleared += cleared;
        }

        Check(bad == 0, $"{bad} of {scopes - 1} scopes had a wrong checksum");
        if (s_active)
        {
            Check(C(SizedEnters) - c30 == scopes, $"counter 30 grew by {C(SizedEnters) - c30}, expected {scopes}");
        }
        if (s_reuse && !s_poison)
        {
            CheckReset(maxCleared < 64 * 1024,
                $"an enter after the first cleared {maxCleared} bytes (counter 35; {totalCleared} over {scopes - 1} scopes)");
        }
    }

    private static void TestIdleRelease()
    {
        long expected = Graph(41, 85);
        long sum = Scoped(64 * 1024, Body.Graph, 41, 85, null);
        Check(sum == expected, $"checksum {sum} != {expected}");
        if (!s_reuse)
        {
            Check(C(CachedOnContext) == 0, "counter 36 is set without reuse");
            return;
        }
        if (s_stress)
        {
            // Every check below is about the idle cached region.
            return;
        }

        // An induced gen0 or gen1 GC can be escalated to gen2 (which releases
        // the region regardless); retry when that happens.
        GC.Collect();
        foreach (int gen in new[] { 0, 1 })
        {
            bool done = false;
            for (int attempt = 0; attempt < 5 && !done; attempt++)
            {
                sum = Scoped(64 * 1024, Body.Graph, 41, 85, null);
                Check(sum == expected, $"gen {gen}: checksum {sum} != {expected}");
                Check(C(CachedOnContext) == 1, $"gen {gen}: no cached region after a reset");

                // The thread entered a scope since the previous GC: kept.
                int g2 = GC.CollectionCount(2);
                GC.Collect(gen, GCCollectionMode.Forced, blocking: true);
                bool kept = C(CachedOnContext) == 1;

                // No scope since the previous GC: released.
                GC.Collect(gen, GCCollectionMode.Forced, blocking: true);
                bool released = C(CachedOnContext) == 0;
                if (GC.CollectionCount(2) != g2)
                {
                    continue;
                }
                Check(kept, $"gen {gen}: the first GC after a scope released the cached region");
                Check(released, $"gen {gen}: an idle cached region survived a second GC with no scope in between");
                done = true;
            }
            Check(done, $"gen {gen}: every attempt was escalated to a gen2 GC");

            long c5 = C(RegionsAcquired), c31 = C(LockFreeEnters);
            sum = Scoped(64 * 1024, Body.Graph, 41, 85, null);
            Check(sum == expected, $"gen {gen}: checksum after the release {sum} != {expected}");
            Check(C(LockFreeEnters) == c31, $"gen {gen}: a scope after the release entered a cached region (counter 31)");
            Check(C(RegionsAcquired) - c5 == 1, $"gen {gen}: a scope after the release acquired {C(RegionsAcquired) - c5} regions");
        }

        // A blocking gen2 GC releases it even right after a scope.
        Scoped(64 * 1024, Body.Graph, 41, 85, null);
        Check(C(CachedOnContext) == 1, "gen 2: no cached region after a reset");
        GC.Collect();
        Check(C(CachedOnContext) == 0, "gen 2: a blocking gen2 GC kept the cached region");
    }

    private static void TestCountMode()
    {
        if (!(s_countMode && s_reuse))
        {
            Console.WriteLine("SKIP count-mode (needs DOTNET_GCArenaVerifyClose=2 or 3 and DOTNET_GCArenaReuseAtClose=1)");
            return;
        }

        const int Scopes = 200;
        const int Escapes = 50;
        long expected = Graph(51, 85);
        Array.Clear(s_escaped);
        GC.Collect();

        long c32 = C(RegionsResetAtClose), c37 = C(ViolatingCloses), c38 = C(ViolationsHeap);
        long bad = 0;
        int slot = 0;
        for (int i = 0; i < Scopes; i++)
        {
            if ((i % 4) == 3)
            {
                // Leaves a reference to the scope's node in a static array.
                Scoped(64 * 1024, Body.Escape, 1000 + slot, slot, null);
                slot++;
            }
            else
            {
                if (Scoped(64 * 1024, Body.Graph, 51, 85, null) != expected) bad++;
            }
        }
        long d32 = C(RegionsResetAtClose) - c32, d37 = C(ViolatingCloses) - c37, d38 = C(ViolationsHeap) - c38;

        Check(slot == Escapes, $"{slot} escaping scopes ran");
        Check(bad == 0, $"{bad} clean scopes had a wrong checksum");
        Check(d37 == Escapes, $"counter 37 grew by {d37}, expected {Escapes}");
        Check(d38 == Escapes, $"counter 38 (heap) grew by {d38}, expected {Escapes}");
        CheckReset(d32 == Scopes - Escapes, $"counter 32 grew by {d32}, expected {Scopes - Escapes}");
        Check(d32 <= Scopes - Escapes, $"counter 32 grew by {d32}, more than the {Scopes - Escapes} clean scopes");

        // The escaped objects were folded, not reset: they survive later
        // scopes on the thread and GCs of every generation.
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 50; i++)
            {
                if (Scoped(64 * 1024, Body.Graph, 51, 85, null) != expected) bad++;
                if (Scoped(0, Body.Fill, 7, 50, null) == 0) bad++;
            }
            GC.Collect(round, GCCollectionMode.Forced, blocking: true);
            Check(bad == 0, $"round {round}: a later scope had a wrong checksum");
            for (int j = 0; j < Escapes; j++)
            {
                Node n = s_escaped[j];
                int seed = 1000 + j;
                Check(n != null && n.Value == seed && n.Data != null && n.Data.Length == 32 && n.Data[seed % 32] == (byte)seed,
                    $"round {round}: escaped object {j} is not intact");
            }
        }
        Array.Clear(s_escaped);
        Console.WriteLine($"RUN count-mode violations={d37} heap={d38} resets={d32}");
    }

    // ---------------------------------------------------------------------
    // Deliberate contract violations (--violate <kind>). With
    // DOTNET_GCArenaVerifyClose=1 and reuse on, the GC must report the
    // violation when the scope closes and terminate the process; returning
    // from here is a failure.
    //
    // After the close each kind uses the escaped object: it reads it back
    // (checking its contents) and writes it, through the same path it escaped
    // by. With DOTNET_GCArenaPoisonReset=2 and an unsafe reset (no safe
    // reset, no oracle) that use must die with ARENA USE AFTER RESET. A
    // folded scope (safe reset) keeps the object valid, so the use must
    // succeed and see the contents. The sync block kind keeps no reference
    // the test can read: its use is a blocking GC, in which the runtime
    // reads the object through the sync block table.

    // False once a use after the close saw wrong contents.
    private static bool s_useOk = true;

    private static void UseCheck(bool ok, string what)
    {
        if (!ok)
        {
            s_useOk = false;
            Console.WriteLine("USE FAIL: " + what);
        }
    }

    private static object s_staticSlot;
    private static nint s_handle;
    [ThreadStatic] private static object t_slot;
    private static object s_lockTarget = new object();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node MakeNode(long value) => new Node { Value = value };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long UseNode(Node n) => n.Value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ViolateStack()
    {
        // n stays live across the exit: a stack root into the scope. (Made and
        // used through non-inlined calls so the JIT cannot allocate it on the
        // stack.)
        bool entered = s_enterSized(64 * 1024);
        Node n = MakeNode(1);
        s_exit();
        UseCheck(UseNode(n) == 1, "stack: the node read back wrong");
        n.Value = 11;
        UseCheck(UseNode(n) == 11, "stack: the node did not keep a write");
        return entered ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int HandleBody()
    {
        // A weak handle: it keeps nothing alive but still refers into the scope.
        s_handle = GCHandle.ToIntPtr(GCHandle.Alloc(new Node { Value = 2 }, GCHandleType.Weak));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StaticBody()
    {
        s_staticSlot = new Node { Value = 3 };
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SyncBlockBody()
    {
        // Taking the hash code while the object is thin-locked inflates its
        // header into a sync block.
        object o = new Node { Value = 4 };
        int h;
        lock (o)
        {
            h = o.GetHashCode();
        }
        return h;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThreadStaticBody()
    {
        // First touch of a thread static on this thread allocates its storage.
        t_slot = null;
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CctorBody()
    {
        return LazyStatics.Instance.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LockBody()
    {
        // The target was hashed outside the scope; locking it inflates its
        // header into a sync block from inside the scope.
        int r;
        lock (s_lockTarget)
        {
            r = 1;
        }
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThrowBody()
    {
        throw new InvalidOperationException("escapes the scope");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ArrayPoolBody()
    {
        byte[] a = ArrayPool<byte>.Shared.Rent(3000);
        a[0] = 1;
        ArrayPool<byte>.Shared.Return(a);
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunViolation(string kind)
    {
        int result = RunViolationCore(kind);
        if (kind == "stack" || kind == "threadstatic" || kind == "exception")
        {
            Console.WriteLine("USED " + kind + " ok=" + (s_useOk ? "True" : "False"));
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunViolationCore(string kind)
    {
        switch (kind)
        {
            case "stack":
                return ViolateStack();
            case "threadstatic":
            {
                // A fresh thread, so that the touch inside the scope is its first.
                int result = -1;
                var t = new Thread(() =>
                {
                    bool e = s_enterSized(64 * 1024);
                    ThreadStaticBody();
                    if (e) s_exit();
                    // The thread static storage was allocated in the scope.
                    t_slot = new Node { Value = 6 };
                    UseCheck(t_slot is Node { Value: 6 }, "threadstatic: the slot read back wrong");
                    result = e ? 1 : 0;
                });
                t.Start();
                t.Join();
                return result;
            }
            case "exception":
            {
                bool e = s_enterSized(64 * 1024);
                try
                {
                    try
                    {
                        return ThrowBody();
                    }
                    finally
                    {
                        if (e) s_exit();
                    }
                }
                catch (InvalidOperationException ex)
                {
                    // The exception object was allocated in the scope.
                    UseCheck(ex.Message == "escapes the scope", "exception: the message read back wrong");
                    ex.Source = "use after close";
                    UseCheck(ex.Source == "use after close", "exception: the object did not keep a write");
                    return e ? 1 : 0;
                }
            }
        }

        bool entered = s_enterSized(64 * 1024);
        switch (kind)
        {
            case "handle": HandleBody(); break;
            case "static": StaticBody(); break;
            case "syncblock": SyncBlockBody(); break;
            case "cctor": CctorBody(); break;
            case "lock": LockBody(); break;
            case "arraypool": ArrayPoolBody(); break;
            default:
                if (entered) s_exit();
                return -2;
        }
        if (entered) s_exit();
        UseAfterClose(kind);
        return entered ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseAfterClose(string kind)
    {
        switch (kind)
        {
            case "handle":
            {
                // Weak: null only if a GC ran and the (folded) object died.
                object t = GCHandle.FromIntPtr(s_handle).Target;
                if (t != null)
                {
                    Node n = (Node)t;
                    UseCheck(n.Value == 2, "handle: the node read back wrong");
                    n.Value = 20;
                }
                break;
            }
            case "static":
            {
                Node n = (Node)s_staticSlot;
                UseCheck(n.Value == 3, "static: the node read back wrong");
                n.Value = 30;
                break;
            }
            case "syncblock":
                GC.Collect();
                break;
            case "cctor":
            {
                Node n = LazyStatics.Instance;
                UseCheck(n.Value == 77, "cctor: the static read back wrong");
                n.Value = 78;
                break;
            }
            case "lock":
            {
                int r = 0;
                lock (s_lockTarget)
                {
                    r = 2;
                }
                UseCheck(r == 2, "lock: the lock did not run");
                break;
            }
            case "arraypool":
            {
                byte[] a = ArrayPool<byte>.Shared.Rent(3000);
                UseCheck(a.Length >= 3000, "arraypool: the rented array is too short");
                a[0] = 7;
                ArrayPool<byte>.Shared.Return(a);
                break;
            }
        }
        Console.WriteLine("USED " + kind + " ok=" + (s_useOk ? "True" : "False"));
    }

    private static int Violate(string kind)
    {
        // Run the code paths outside a scope first (static bases, JIT, pools).
        s_staticSlot = new Node();
        s_staticSlot = null;
        _ = s_lockTarget.GetHashCode();
        object warmLock = new object();
        _ = warmLock.GetHashCode();
        lock (warmLock) { }
        byte[] warm = ArrayPool<byte>.Shared.Rent(100);
        ArrayPool<byte>.Shared.Return(warm);
        GCHandle.FromIntPtr(GCHandle.ToIntPtr(GCHandle.Alloc(new Node(), GCHandleType.Weak))).Free();
        SyncBlockBody();
        try { ThrowBody(); } catch (InvalidOperationException) { }
        RuntimeHelpers.PrepareMethod(typeof(Program).GetMethod(nameof(CctorBody), Flags)!.MethodHandle);
        bool e0 = s_enterSized(64 * 1024);
        if (e0) s_exit();
        GC.Collect();
        GC.Collect();

        long violationsBefore = C(ViolatingCloses);
        long resetsBefore = C(RegionsResetAtClose);
        long closesBefore = C(ScopesClosed);
        long missesBefore = C(CheckMisses) + C(SafeMisses);
        int r = RunViolation(kind);
        if (r == -2)
        {
            Console.WriteLine("FAIL: violate: unknown kind " + kind);
            return 1;
        }
        if (s_reuse && Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1")
        {
            // Safe reset must fold the violating scope (a reset would be a
            // miss: mode 1 aborts on it, modes 2 and 3 count it).
            long resets = C(RegionsResetAtClose) - resetsBefore;
            long closes = C(ScopesClosed) - closesBefore;
            long misses = C(CheckMisses) + C(SafeMisses) - missesBefore;
            if ((r == 1) && (closes > 0) && (resets == 0) && (misses == 0) && s_useOk)
            {
                Console.WriteLine("FOLDED violate " + kind + " violations=" + (C(ViolatingCloses) - violationsBefore));
                return 100;
            }
            Console.WriteLine("FAIL: violate " + kind + ": safe reset did not fold (entered=" + r + ", closes=" + closes + ", resets=" + resets + ", misses=" + misses + ", useOk=" + s_useOk + ")");
            return 1;
        }
        if (s_countMode && s_reuse && Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose") == "3")
        {
            // Attribution mode folds the violating scope instead of aborting.
            long d37 = C(ViolatingCloses) - violationsBefore;
            if ((d37 > 0) && s_useOk)
            {
                Console.WriteLine("FOLDED violate " + kind + " violations=" + d37);
                return 100;
            }
        }
        Console.WriteLine("FAIL: violate " + kind + ": no violation reported (entered=" + r + ", reuse=" + s_reuse + ", verify=" + s_verify + ")");
        return 1;
    }
}
