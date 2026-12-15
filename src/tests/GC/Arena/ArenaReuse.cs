// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope reset-at-close test (experimental GC prototype).
//
// With DOTNET_GCArenaScopes=1 closing a scope with no escape and no root of the
// closing thread into it does not fold its region into gen0: the region is
// reset to empty and handed to the same thread's next scope, with no GC.
//
// For the reset tests to hold, everything that runs inside a scope here keeps
// this rule: at close, no reference of any kind to an object allocated in the
// scope may exist anywhere. That includes heap objects, thread stacks (including
// slots the JIT still reports for frames on the stack although the source
// variable is dead), handles of every kind, the sync block table (an object
// whose lock or hash code was inflated into a sync block), statics and thread
// statics, and runtime-internal structures. After the reset such a reference
// dangles. To make that hold by construction, every scope body is a
// [MethodImpl(MethodImplOptions.NoInlining)] method that returns only
// primitives and is called from a frame that holds no object reference from
// the scope; bodies are JIT-compiled outside any scope first, do not format
// strings, throw, lock, hash or touch statics of reference type, and checks run
// after the scope is closed. '--violate <kind>' breaks the rule on purpose: the
// scope must be folded, not reset (any oracle mode); it prints FOLDED and exits
// 100 when the scope was not reset and no miss was counted. The count-mode
// sub-test breaks it on purpose too, and runs only under
// DOTNET_GCArenaVerifyClose=2, which counts violations and folds the
// offending scope instead of aborting.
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
    private const int RegionsFoldedGc = 8;
    private const int WrongHintInert = 74;
    private const int VerifyChecks = 13;
    private const int LockFreeEnters = 31;
    private const int RegionsResetAtClose = 32;
    private const int BytesReclaimedAtClose = 33;
    private const int SlowPathAllocs = 34;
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
    // Scopes on: every clean close must reset. The run ends with a SAFE line
    // of the close check's counters.
    private static bool s_safe;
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
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0";
        s_reuse = s_active;
        s_safe = s_active;
        string poisonText = Environment.GetEnvironmentVariable("DOTNET_GCArenaPoisonReset");
        // The oracle and poison mode exist only in Checked and Debug runtimes
        // (counter id -6); elsewhere their switches do nothing.
        bool checker = C(-6) != 0;
        s_poison = s_reuse && checker && !string.IsNullOrEmpty(poisonText) && poisonText != "0";
        string verifyText = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose");
        s_verify = s_active && checker && (verifyText == "1" || verifyText == "2");
        s_countMode = s_verify && (verifyText == "2");

        (string Name, Action Body)[] tests =
        {
            ("overflow", TestOverflow),
            ("large-objects", TestLargeObjects),
            ("reuse", TestReuse),
            ("zeroed", TestZeroed),
            ("gc-mid-scope", TestGcMidScope),
            ("threads", TestThreads),
            ("full-gc-before-alloc", TestFullGcBeforeAlloc),
            ("zeroed-multi", TestZeroedMulti),
            ("accounting", TestAccounting),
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
                // The sub-tests share this thread and several fold a few scopes
                // on purpose; 15 small resetting scopes after each keep two
                // sub-tests' folds out of one window of 16 closes (the
                // wrong-hint bound).
                Check(SmallZeroScopes(15) == 0, "small scopes after the sub-test saw non-zero memory");
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);

            // The wrong-hint bound (gc_heap::arena_note_close) pauses a thread
            // more than 2 of whose last 16 closes folded; every sub-test keeps at most 2 of 16
            // its closes folding, so no enter may have been made inert.
            s_test = "wrong-hint";
            if (s_stress)
            {
                // --stress (GC stress): a collection can run at any instruction and every collection folds
                // the open scope if it holds objects, so the wrong-hint bound pauses the thread as a matter
                // of course; how many scopes opened or reset says nothing there. Reported, not required.
                Console.WriteLine($"STRESS: counter 74 (enters the wrong-hint bound made inert) {C(WrongHintInert)}, counter 85 (inert by a background GC) {C(85)}, " +
                                  $"scopes opened (1) {C(ScopesOpened)}, closed (2) {C(ScopesClosed)}, reset (32) {C(RegionsResetAtClose)}, folded by a GC (8) {C(8)}");
            }
            else
            {
                Check(C(WrongHintInert) == 0, $"the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74)");
            }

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
    private static bool Enter() => s_enter();

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Scoped(Body body, int seed, int count, Node[] pres)
    {
        bool entered = Enter();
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

    // Large objects inside a scope (F1 of the fuzzer campaign): an arena
    // context must never span the large-object threshold, because the
    // allocation fast paths, which never check it, would put large objects
    // into the scope's region as small objects. Allocates an object[],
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
        for (int h = 0; h < 4; h++)
        {
            for (int round = 0; round < 3; round++)
            {
                int seed = 10 + (h * 3) + round;
                long expected = Graph(seed, 100) + Graph(seed + 1, 100) + Graph(seed + 2, 100) + Graph(seed + 3, 100);
                Array.Clear(s_largeKept);
                Array.Fill(s_largeGens, -1);
                long sum = Scoped(Body.Large, seed, 100, pres);
                string where = $"pass {h} round {round}";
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

        // Objects at the large object threshold, every size from 8 bytes below
        // it to 64 above, one per scope, after a little small-object
        // allocation and followed by more: below the threshold they are scope
        // objects (an aligned size equal to the threshold gets a context of
        // exactly its own size, the largest an arena hands out), at or above
        // it they go to the large object heap. Each large one is kept and
        // checked after the close and after a GC.
        int lohMin = LohMinLength();
        const int BoundaryPasses = 3;
        // Allocated before any scope: nothing may be allocated in a scope to
        // keep them (without safe reset a list's grown array would be reset).
        var kept = new byte[BoundaryPasses * 73][];
        int keptCount = 0;
        for (int h = 0; h < BoundaryPasses; h++)
        {
            for (int length = lohMin - 8; length <= lohMin + 64; length++)
            {
                string where = $"pass {h} byte[{length}]";
                bool entered = Enter();
                long sum = Graph(length, 20);
                int gcs0 = GC.CollectionCount(0), gcs1 = GC.CollectionCount(1);
                byte[] b = new byte[length];
                int gen = GC.GetGeneration(b);
                int during0 = GC.CollectionCount(0) - gcs0, during1 = GC.CollectionCount(1) - gcs1;
                b[0] = (byte)length;
                b[length - 1] = (byte)(length >> 8);
                sum += Graph(length + 1, 20);
                if ((gen == 2) && (length >= lohMin))
                {
                    kept[keptCount++] = b;
                }
                b = null;
                if (entered)
                {
                    s_exit();
                }
                Check(sum == Graph(length, 20) + Graph(length + 1, 20), $"{where}: small-object checksum");
                if (length >= lohMin)
                {
                    Check(gen == 2, $"{where}: a large object was allocated in generation {gen}");
                }
                else
                {
                    // Under --stress (GC stress) collections run between the allocation and the look at
                    // its generation the first time this code runs, and two of them, the second of gen1
                    // or higher, promote a small object to generation 2 (seen: 17 collections, one of
                    // them gen2, in between; never with fewer than two in 301 looks). Only then.
                    Check((gen != 2) || (s_stress && (during0 >= 2) && (during1 >= 1)),
                          $"{where}: a small object was allocated on the large object heap ({during0} collections, {during1} of gen1 or higher, between the allocation and the look)");
                }
            }
        }
        for (int pass = 0; pass < 2; pass++)
        {
            Check(keptCount == BoundaryPasses * 65, $"boundary: {keptCount} large objects kept, expected {BoundaryPasses * 65}");
            for (int k = 0; k < keptCount; k++)
            {
                byte[] b = kept[k];
                Check((b[0] == (byte)b.Length) && (b[b.Length - 1] == (byte)(b.Length >> 8)), $"boundary: byte[{b.Length}] changed (pass {pass})");
            }
            GC.Collect();
        }
        GC.KeepAlive(pres);
    }

    // The smallest byte[] length the runtime allocates on the large object heap.
    private static int LohMinLength()
    {
        for (int length = 84_900; length < 86_000; length++)
        {
            // Only a look with no collection between the allocation and it counts: collections in
            // between can promote a small array to generation 2 (GC stress: this returned 84,908 once,
            // and the boundary test then took small arrays for large ones).
            while (true)
            {
                int gcs = GC.CollectionCount(0);
                int gen = GC.GetGeneration(new byte[length]);
                if (GC.CollectionCount(0) != gcs)
                {
                    continue;
                }
                if (gen == 2)
                {
                    return length;
                }
                break;
            }
        }
        return 84_976;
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

        Scoped(Body.Graph, 1, 4, null);
        Scoped(Body.Graph, 1, 4, null);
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

    private static void TestOverflow()
    {
        // About 100 KB (more than one quantum), then about 10 MB (more than two
        // regions).
        long expectedGraph = Graph(4, GraphCount);
        int chainCount = Math.Max(100, Scale(10_000));
        long expectedChain = Chain(5, chainCount);
        for (int round = 0; round < 3; round++)
        {
            long c34 = C(SlowPathAllocs);
            long sum = Scoped(Body.Graph, 4, GraphCount, null);
            Check(sum == expectedGraph, $"round {round}: graph checksum {sum} != {expectedGraph}");
            if (s_active)
            {
                CheckReset(C(SlowPathAllocs) > c34, $"round {round}: counter 34 did not grow beyond the first quantum");
            }
            // The scopes of this sub-test fold (references across quanta and
            // regions are escapes); seven small resetting scopes after each keep
            // at most 2 of any 16 closes folding (the wrong-hint bound).
            Check(SmallZeroScopes(7) == 0, $"round {round}: small scopes saw non-zero memory");

            long c5 = C(RegionsAcquired), c7 = C(RegionsFoldedCap);
            sum = Scoped(Body.Chain, 5, chainCount, null);
            Check(sum == expectedChain, $"round {round}: chain checksum {sum} != {expectedChain}");
            if (s_active && (C(RegionsFoldedCap) == c7))
            {
                // Not spilled at a small cap: the scope spans several regions.
                CheckReset(C(RegionsAcquired) - c5 >= 2, $"round {round}: a 10 MB scope acquired {C(RegionsAcquired) - c5} regions");
            }
            Check(SmallZeroScopes(7) == 0, $"round {round}: small scopes saw non-zero memory");

            // The next scope on the thread still works.
            sum = Scoped(Body.Graph, 4, GraphCount, null);
            Check(sum == expectedGraph, $"round {round}: graph checksum after overflow {sum} != {expectedGraph}");
            Check(SmallZeroScopes(7) == 0, $"round {round}: small scopes saw non-zero memory");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ReuseLoop(int scopes, long[] expected, out long mismatches)
    {
        long bad = 0, combined = 0;
        for (int i = 0; i < scopes; i++)
        {
            int k = i & 15;
            long sum = Scoped(Body.Graph, 100 + k, GraphCount, null);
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
            // Under --stress the wrong-hint bound may have made enters inert (see the end of Main):
            // every scope that opened must still have closed.
            long opened = C(ScopesOpened) - c1, closed = C(ScopesClosed) - c2;
            Check(s_stress ? ((opened == closed) && (opened <= Scopes)) : ((opened == Scopes) && (closed == Scopes)),
                  $"counters 1/2 did not grow by the scope count: {opened} opened, {closed} closed, {Scopes} scopes");
            // A ~100 KB scope takes about four 32 KB arena quanta
            // (the arena quantum) through the slow path.
            CheckReset(d34 <= Scopes * 5, $"counter 34 grew by {d34} over {Scopes} scopes");
        }
        if (s_reuse)
        {
            CheckReset(d5 == 1, $"{d5} regions acquired for {Scopes} reused scopes, expected 1");
            CheckReset(d31 == Scopes - 1, $"counter 31 grew by {d31}, expected {Scopes - 1}");
            CheckReset(d32 == Scopes, $"counter 32 grew by {d32}, expected {Scopes}");
            CheckReset(d33 >= Scopes * 80_000L, $"counter 33 grew by only {d33}");
            CheckReset(d6 == 0, $"counter 6 grew by {d6} in reuse mode");
            // The reset budget starts ordinary gen0 GCs during a long reset
            // loop (gc_heap::arena_update_reset_gc_budget: four gen0 budgets,
            // clamped to at most 1 GB). They must not cost the cached region,
            // which the region count above checks. A GC never folds these
            // clean scopes (counter 6 above), so the count can only come from
            // the budget; allow the rounding of a budget that moves at each GC.
            long genBudget = (long)typeof(GC).GetMethod("GetGenerationBudget", Flags)!
                .Invoke(null, new object[] { 0 })!;
            long resetBudget = Math.Min(Math.Max(4 * genBudget, genBudget), 0x40000000);
            long expectedGcs = resetBudget > 0 ? d33 / resetBudget : 0;
            CheckReset(cc0After - cc0 <= expectedGcs + 2,
                $"{cc0After - cc0} gen0 GCs during {Scopes} reused scopes, expected at most {expectedGcs + 2} from the reset budget of {resetBudget}");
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
        // first (beyond the dirty part).
        long expectedFill = Fill(7, 150);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int round = 0; round < 4; round++)
            {
                long sum = Scoped(Body.Fill, 7, 150, null);
                Check(sum == expectedFill, $"pass {pass} round {round}: fill checksum {sum} != {expectedFill}");

                if (round == 2)
                {
                    // An ephemeral GC while the region is idle in the cache.
                    GC.Collect(0);
                    GC.Collect(1);
                }

                long bad = Scoped(Body.CheckZero, 0, 60, null);
                Check(bad == 0, $"pass {pass} round {round}: smaller scope saw {bad} non-zero elements");

                sum = Scoped(Body.Fill, 7, 150, null);
                Check(sum == expectedFill, $"pass {pass} round {round}: second fill checksum {sum} != {expectedFill}");

                bad = Scoped(Body.CheckZero, 0, 400, null);
                Check(bad == 0, $"pass {pass} round {round}: larger scope saw {bad} non-zero elements");
            }
        }
    }

    private static void TestGcMidScope()
    {
        int Count = Math.Max(50, Scale(4000));
        for (int round = 0; round < 3; round++)
        {
            Node[] pres = MakePres(16);
            long expected = GcMid(300 + round, Count, pres);
            Check(expected != long.MinValue, "unscoped run changed across GCs");

            // Enters are inert while a background GC runs (counter 85): with
            // background GC on, one the GCs above or another sub-test started
            // can still be running here, and then no scope opens, nothing is
            // folded and nothing is reset. That attempt checks the body and
            // runs again; the fold below must still be seen in a scope that
            // opened.
            for (int attempt = 0; ; attempt++)
            {
                pres = MakePres(16);   // fresh gen0 objects for the scope to refer to
                long c1 = C(ScopesOpened), c8 = C(8), c32 = C(RegionsResetAtClose), c85 = C(85);
                long sum = Scoped(Body.GcMid, 300 + round, Count, pres);
                Check(sum == expected, $"round {round}: checksum {sum} != {expected} (MinValue = changed across GCs in the scope)");
                for (int i = 0; i < pres.Length; i++)
                {
                    Check(pres[i].Value == 5000 + (i * 17), $"round {round}: pre-scope object {i} corrupted");
                }
                if (!s_active)
                {
                    break;
                }

                string deltas = $"opened (1) {C(ScopesOpened) - c1}, folded by a GC (8) {C(8) - c8}, " +
                                $"reset (32) {C(RegionsResetAtClose) - c32}, inert by a background GC (85) {C(85) - c85}";
                if ((C(ScopesOpened) == c1) && (C(85) > c85))
                {
                    Check(C(RegionsResetAtClose) == c32, $"round {round}: a scope whose enter a background GC made inert was reset; {deltas}");
                    Check(attempt < 50, $"round {round}: 50 enters in a row were inert by a background GC; {deltas}");
                    Console.WriteLine($"gc-mid-scope: round {round} attempt {attempt}: enter inert by a background GC, again; {deltas}");
                    Thread.Sleep(10);
                    continue;
                }

                // Under GC stress every stress GC may be a blocking gen2 GC that
                // spills the scope before its first allocation (0 regions folded,
                // counter 8 unchanged): there the scope must still not be reset.
                Check((C(8) > c8) || (s_stress && (C(RegionsResetAtClose) == c32)),
                    $"round {round}: the gen2 GC in the scope did not fold it (counter 8); {deltas}");
                break;
            }

            // Later scopes on the thread work.
            long g = Scoped(Body.Graph, 9, GraphCount, null);
            Check(g == Graph(9, GraphCount), $"round {round}: scope after a GC in a scope");
            // Each round folds one scope at its GC; seven small resetting
            // scopes keep at most 2 of any 16 closes folding (the wrong-hint
            // bound).
            Check(SmallZeroScopes(7) == 0, $"round {round}: small scopes saw non-zero memory");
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
        long g = Scoped(Body.Graph, 200, GraphCount / 2, null);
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
            long sum = Scoped(Body.Graph, 200 + k, GraphCount / 2, null);
            if (sum != expected[k]) bad++;
            // The collector thread's gen2 GCs fold whatever scope is open: a
            // close that did not reset is followed by 15 small resetting
            // scopes (the wrong-hint bound: more than 2 of 16 folded pauses).
            if (s_lastEntered && (C(-5) == 0))
            {
                if (SmallZeroScopes(15) != 0) bad++;
            }
            if ((i % 50) == 7)
            {
                long z = Scoped(Body.CheckZero, 0, 100, null);
                if (z != 0) bad++;
            }
        }
        return bad;
    }

    // A blocking gen2 GC while scopes are open on several threads and none of
    // them has allocated yet must not spill them: such a scope holds no object
    // (no region on its first round; on later rounds its thread's cached
    // region, still empty), so there is nothing to fold. Each scope then
    // allocates, closes and resets. The second pass also allocates an object
    // at the large object threshold first in every other round, which is
    // what showed it (ArenaFoldPressure's oracle child, where every GC is a
    // gen2 GC started by the large object budget, spilled about 1.8 of 16
    // scopes per GC before their first allocation); every thread finishes
    // that step before any allocates small objects, so a GC it starts also
    // finds the scopes empty.
    private static int s_fgRound;
    private static int s_fgEntered;
    private static int s_fgLohDone;

    private static void TestFullGcBeforeAlloc()
    {
        const int Threads = 8;
        int rounds = Math.Max(2, Scale(s_verify ? 10 : 40));
        int lohLength = LohMinLength();
        long[] expected = new long[8];
        for (int k = 0; k < expected.Length; k++)
        {
            expected[k] = Graph(300 + k, GraphCount / 4);
        }
        // Everything the scopes call, compiled outside any scope.
        LohTouch(lohLength);
        Thread.Yield();
        Interlocked.Increment(ref s_fgLohDone);
        _ = Volatile.Read(ref s_fgRound);

        for (int pass = 0; pass < 2; pass++)
        {
            bool loh = (pass == 1);
            Volatile.Write(ref s_fgRound, 0);
            Volatile.Write(ref s_fgEntered, 0);
            Volatile.Write(ref s_fgLohDone, 0);
            long resets0 = C(RegionsResetAtClose);
            long foldedGc0 = C(RegionsFoldedGc);
            long foldedExit0 = C(RegionsFoldedExit);
            long foldedCap0 = C(RegionsFoldedCap);
            var state = new ThreadsState();
            state.Running = Threads;
            var threads = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                int id = t;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        long bad = FullGcLoop(id, rounds, Threads, loh, lohLength, expected);
                        if (bad != 0)
                        {
                            Interlocked.Add(ref state.Failures, bad);
                            Interlocked.CompareExchange(ref state.FirstFailure, "thread " + id + ": checksum mismatch", null);
                        }
                        Interlocked.Add(ref state.Scopes, rounds);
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
                });
                threads[t].Start();
            }

            for (int round = 0; round < rounds; round++)
            {
                // Every thread is inside its scope and has not allocated.
                while ((Volatile.Read(ref s_fgEntered) < Threads * (round + 1)) && (Volatile.Read(ref state.Running) > 0))
                {
                    Thread.Yield();
                }
                int gen2 = GC.CollectionCount(2);
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                Check(GC.CollectionCount(2) > gen2, $"pass {pass} round {round}: no gen2 GC");
                Volatile.Write(ref s_fgRound, round + 1);
            }
            foreach (Thread t in threads)
            {
                t.Join();
            }

            Check(state.Failures == 0, $"pass {pass}: {state.Failures} failures; first: {state.FirstFailure}");
            Check(state.Scopes == (long)Threads * rounds, $"pass {pass}: {state.Scopes} scopes ran, expected {Threads * rounds}");
            if (s_reuse)
            {
                long resets = C(RegionsResetAtClose) - resets0;
                long foldedGc = C(RegionsFoldedGc) - foldedGc0;
                long folded = (C(RegionsFoldedExit) - foldedExit0) + (C(RegionsFoldedCap) - foldedCap0);
                CheckReset(foldedGc == 0, $"pass {pass} (large objects: {loh}): a gen2 GC folded {foldedGc} regions of scopes that held no object");
                CheckReset(resets == (long)Threads * rounds,
                    $"pass {pass} (large objects: {loh}): {resets} of {Threads * rounds} scopes reset (folded at close or spill: {folded})");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long FullGcLoop(int id, int rounds, int threads, bool loh, int lohLength, long[] expected)
    {
        long bad = 0;
        for (int round = 0; round < rounds; round++)
        {
            int k = (id + round) & 7;
            long sum = ScopedAfterFullGc(round, threads, loh && ((round & 1) == 0), lohLength, 300 + k);
            if (sum != expected[k]) bad++;
        }
        return bad;
    }

    // One scope: enter, wait (allocating nothing) for the round's gen2 GC,
    // optionally allocate a large-object-threshold array and wait for every
    // thread to have done so, then the scope's objects, then close. The frame
    // holds no reference from the scope.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ScopedAfterFullGc(int round, int threads, bool loh, int lohLength, int seed)
    {
        bool entered = Enter();
        Interlocked.Increment(ref s_fgEntered);
        while (Volatile.Read(ref s_fgRound) == round)
        {
            Thread.Yield();
        }
        if (loh)
        {
            // Large-object rounds are the even ones: after round r, every
            // thread has done (r / 2) + 1 of them.
            LohTouch(lohLength);
            Interlocked.Increment(ref s_fgLohDone);
            int target = threads * ((round / 2) + 1);
            while (Volatile.Read(ref s_fgLohDone) < target)
            {
                Thread.Yield();
            }
        }
        long result = Run(Body.Graph, seed, GraphCount / 4, null);
        if (entered)
        {
            s_exit();
        }
        s_lastEntered = entered;
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LohTouch(int length)
    {
        byte[] b = new byte[length];
        b[length - 1] = 1;
        return b[length - 1];
    }

    private static void TestZeroedMulti()
    {
        // Fill(5000) writes about 6.5 MB, more than one 4 MB region, so the
        // scope spans regions. Its object arrays in one region refer to arrays
        // in another, which escape tracking records as escapes, so it folds
        // (and so does the CheckZero scope spanning regions). The scopes after
        // it (one spanning regions, small ones) must see zeroed memory
        // everywhere. Seven small scopes follow each scope spanning regions and
        // reset, reusing (and checking) the region the reset cleared: the
        // wrong-hint bound pauses a thread more than 2 of whose last 16 closes
        // folded, so at most 2 of any 16 closes here fold (2 of 16 per round).
        // --div makes the scopes smaller than a region (single-region resets).
        int fillCount = Math.Max(60, Scale(5000));
        int zeroCount = Math.Max(60, Scale(4000));
        long expectedFill = Fill(9, fillCount);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int round = 0; round < 3; round++)
            {
                long c5 = C(RegionsAcquired), c7 = C(RegionsFoldedCap);
                long sum = Scoped(Body.Fill, 9, fillCount, null);
                Check(sum == expectedFill, $"pass {pass} round {round}: fill checksum {sum} != {expectedFill}");
                if (s_active && (C(RegionsFoldedCap) == c7))
                {
                    CheckReset(C(RegionsAcquired) - c5 >= 1, $"pass {pass} round {round}: a 6.5 MB scope acquired {C(RegionsAcquired) - c5} regions");
                }

                long bad = SmallZeroScopes(7);
                Check(bad == 0, $"pass {pass} round {round}: small scopes after the multi-region fill saw {bad} non-zero elements");

                bad = Scoped(Body.CheckZero, 0, zeroCount, null);
                Check(bad == 0, $"pass {pass} round {round}: multi-region scope after a multi-region reset saw {bad} non-zero elements");

                bad = SmallZeroScopes(7);
                Check(bad == 0, $"pass {pass} round {round}: small scopes after a multi-region scope saw {bad} non-zero elements");
            }
        }
    }

    // 'count' small CheckZero scopes (they reset); returns the non-zero count.
    private static long SmallZeroScopes(int count)
    {
        long bad = 0;
        for (int i = 0; i < count; i++)
        {
            bad += Scoped(Body.CheckZero, 0, 60, null);
        }
        return bad;
    }

    private static void TestAccounting()
    {
        // About 7 KB per scope. Inside the scope and after its close (a reset)
        // the heap size and the allocated byte counts must reflect what was
        // allocated, not the parked gen0 quantum or the arena quantum.
        const int Count = 100;
        const long Slack = 256 * 1024;
        for (int round = 0; round < 5; round++)
        {
            long memoryBefore = GC.GetTotalMemory(false);
            long totalBefore = GC.GetTotalAllocatedBytes(false);
            long preciseBefore = GC.GetTotalAllocatedBytes(true);
            long threadBefore = GC.GetAllocatedBytesForCurrentThread();

            long n = Scoped(Body.Account, 0, Count, null);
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

        // Many scopes: the approximate total must not run ahead of
        // what the thread allocated.
        long total0 = GC.GetTotalAllocatedBytes(false);
        long thread0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            Scoped(Body.Account, 0, Count, null);
        }
        long thread1 = GC.GetAllocatedBytesForCurrentThread();
        long total1 = GC.GetTotalAllocatedBytes(false);
        Check(total1 - total0 <= (thread1 - thread0) + Slack,
            $"GetTotalAllocatedBytes(false) grew by {total1 - total0} over 20 scopes that allocated {thread1 - thread0} bytes");
    }

    private static void TestIdleRelease()
    {
        long expected = Graph(41, 85);
        long sum = Scoped(Body.Graph, 41, 85, null);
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
                sum = Scoped(Body.Graph, 41, 85, null);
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
            sum = Scoped(Body.Graph, 41, 85, null);
            Check(sum == expected, $"gen {gen}: checksum after the release {sum} != {expected}");
            Check(C(LockFreeEnters) == c31, $"gen {gen}: a scope after the release entered a cached region (counter 31)");
            Check(C(RegionsAcquired) - c5 == 1, $"gen {gen}: a scope after the release acquired {C(RegionsAcquired) - c5} regions");
        }

        // A blocking gen2 GC releases it even right after a scope.
        Scoped(Body.Graph, 41, 85, null);
        Check(C(CachedOnContext) == 1, "gen 2: no cached region after a reset");
        GC.Collect();
        Check(C(CachedOnContext) == 0, "gen 2: a blocking gen2 GC kept the cached region");
    }

    private static void TestCountMode()
    {
        if (!(s_countMode && s_reuse))
        {
            Console.WriteLine("SKIP count-mode (needs DOTNET_GCArenaVerifyClose=2 and DOTNET_GCArenaScopes=1)");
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
                Scoped(Body.Escape, 1000 + slot, slot, null);
                slot++;
            }
            else
            {
                if (Scoped(Body.Graph, 51, 85, null) != expected) bad++;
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
                if (Scoped(Body.Graph, 51, 85, null) != expected) bad++;
                if (Scoped(Body.Fill, 7, 50, null) == 0) bad++;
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
        bool entered = s_enter();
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
                    bool e = s_enter();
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
                bool e = s_enter();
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

        bool entered = s_enter();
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
        bool e0 = s_enter();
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
        if (s_reuse)
        {
            // The close must fold the violating scope (a reset would be a
            // miss: mode 1 aborts on it, mode 2 counts it).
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
        Console.WriteLine("FAIL: violate " + kind + ": no violation reported (entered=" + r + ", reuse=" + s_reuse + ", verify=" + s_verify + ")");
        return 1;
    }
}
