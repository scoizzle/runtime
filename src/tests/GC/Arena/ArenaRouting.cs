// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope routing test (experimental GC prototype).
//
// While a scope is open on a thread, that thread's small-object allocations
// are served from private arena regions; closing the scope folds them into
// gen0, or resets them when nothing refers to them any more. Every sub-test
// runs whether or not arena scopes are active; when they are inactive the
// scopes are inert and only the data checks apply. Finalizable and large
// objects allocated in a scope are outside the arena. Code that runs inside a
// scope is warmed up outside first, does not format strings and does not call
// Check (checks run after the scope closes).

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
    // Of the folds in _history, those of the iteration's own scope (it keeps its graph).
    private ushort _deliberate;
    private int _pauseLeft;
    // At the last look: the GC's counts for this thread, and the thread's allocated bytes before the enter.
    private long _folds, _resets, _taken, _bytes;
    public long Enters, Inert, Pauses, OtherInert;
    // What the worker saw of its closes: resets, folds at the close, scopes a collection took, empty ones.
    public long SawReset, OwnFolds, CollectionFolds, EmptyCloses;
    public long DeliberateOnlyPauses;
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
                _deliberate = 0;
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
    public void Close(bool reset, long allocatedNow, long folds, long resets, long taken, bool deliberate = false)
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
            Record(false, false);
        }
        else
        {
            OwnFolds++;
            wantFolds = 1;
            saw = "folded at its close";
            Record(true, deliberate);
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

    private void Record(bool folded, bool deliberate)
    {
        _history = (ushort)((_history << 1) | (folded ? 1 : 0));
        _deliberate = (ushort)((_deliberate << 1) | ((folded && deliberate) ? 1 : 0));
        if (System.Numerics.BitOperations.PopCount(_history) > 2)
        {
            Pauses++;
            if (_deliberate == _history)
            {
                DeliberateOnlyPauses++;
            }
            _pauseLeft = 1024;
        }
    }
}

internal static class Program
{
    // Set by a stress worker: its enters and closes go through the bound's rule.
    [ThreadStatic]
    private static Bound t_bound;
    private static readonly System.Collections.Generic.List<Bound> s_stressBounds = new System.Collections.Generic.List<Bound>();
    // Enters the wrong-hint bound made inert in the current sub-test as its rule says (the stress
    // sub-test, where collections fold open scopes); every other inert enter fails the test.
    private static long s_explainedInert, s_explainedInertTotal;

    private static bool EnterChecked()
    {
        Bound bound = t_bound;
        long allocated = (bound != null) ? GC.GetAllocatedBytesForCurrentThread() : 0;
        bool entered = s_enter();
        if ((bound != null) && s_active)
        {
            bound.Enter(entered, C(LastEnter), allocated);
        }
        return entered;
    }

    private static void ExitChecked(bool deliberate)
    {
        s_exit();
        Bound bound = t_bound;
        if ((bound != null) && s_active)
        {
            bound.Close(C(LastCloseReset) == 1, GC.GetAllocatedBytesForCurrentThread(), C(NotedFolds), C(NotedResets), C(CollectionFolds), deliberate);
        }
    }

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
    private const int LastCloseReset = -5;
    private const int LastEnter = -9;
    private const int NotedFolds = -10;
    private const int NotedResets = -11;
    private const int CollectionFolds = -12;
    private const int InertEnters = 3;
    private const int BytesAllocated = 4;
    private const int RegionsAcquired = 5;
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedCap = 7;
    private const int RegionsFoldedGc = 8;
    private const int FinalizableDiverted = 11;
    private const int VerifyChecks = 13;
    private const int GcsPaced = 14;
    private const int RegionsResetAtClose = 32;
    private const int BytesReclaimedAtClose = 33;
    private const int CachedOnContext = 36;
    private const int CheckFolds = 47;
    private const int WrongHintInert = 74;

    // The reset budget (gc_heap::arena_update_reset_gc_budget): the bytes of
    // scope objects reset since the last GC after which a close starts a gen0
    // GC. A fixed 1 GB backstop (one gen0 budget only at high memory load,
    // which this test does not create).
    private const long ResetBudget = 0x40000000;

    private const long MB = 1024 * 1024;
    // Approximate bytes per node built by BuildGraph (node + data array).
    private const long NodeBytes = 120;

    internal static int s_finalized;

    private static bool s_active;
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

        s_active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0";

        (string Name, Action Body)[] tests =
        {
            ("alive-after-exit", TestAliveAfterExit),
            ("accounting", TestAccounting),
            ("gc-in-scope-gen2", TestGcInScopeGen2),
            ("handles", TestHandles),
            ("finalizable-and-large", TestFinalizableAndLarge),
            ("big-scope", TestBigScope),
            ("nesting-and-exceptions", TestNestingAndExceptions),
            ("thread-death", TestThreadDeath),
            ("gc-in-scope-ephemeral", TestGcInScopeEphemeral),
            ("stress", TestStress),
            ("pacing", TestPacing),
            ("reset-budget", TestResetBudget),
        };

        // The oracle exists only in Checked and Debug runtimes (counter id -6).
        bool verifyClose = (Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose") == "1") && (C(-6) != 0);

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
                long inertBefore = C(WrongHintInert);
                s_explainedInert = 0;
                body();
                Check(C(OpenOnContext) == 0, "a scope was left open by the test");
                // Named here, in the sub-test that did it; the check at the end
                // only says that some sub-test did.
                Check(C(WrongHintInert) - inertBefore == s_explainedInert,
                      $"the wrong-hint bound made {C(WrongHintInert) - inertBefore} enters inert (counter 74) during this sub-test");
                s_explainedInertTotal += s_explainedInert;
                // The sub-tests run one after another on this thread and most
                // fold one or two scopes on purpose. The wrong-hint bound
                // (gc_heap::arena_note_close) pauses a thread more than 2 of
                // whose last 16 closes folded: 15 control scopes after each
                // sub-test keep any 16 closes from holding the folds of two.
                ControlScopes(15);
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);

            if (s_active && verifyClose)
            {
                s_test = "verify-close";
                Check(C(VerifyChecks) > verifyChecksBefore, "counter 13 did not grow with GCArenaVerifyClose=1");
            }

            // The wrong-hint bound (gc_heap::arena_note_close) pauses a thread
            // more than 2 of whose last 16 closes folded; every sub-test keeps at most 2 of 16
            // its closes folding, so no enter may have been made inert, except in the stress
            // sub-test as the bound's own rule says (collections fold open scopes there).
            s_test = "wrong-hint";
            Check(C(WrongHintInert) == s_explainedInertTotal,
                  $"the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74), {s_explainedInertTotal} of them as its rule says in the stress sub-test");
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

    // A 32 MB scope of garbage (nothing outside it refers to its objects,
    // and the closing frame holds none of them): it spans several regions,
    // is served without a GC, and resets at close. A reset keeps the
    // allocation counts (the bytes were allocated) but gives the memory back
    // at once, with no GC and nothing charged to the gen0 budget, and keeps
    // the first region cached for the thread's next scope.
    private static void TestAccounting()
    {
        long scopeBytes = 32 * MB;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long startMemory = GC.GetTotalMemory(false);
        int cc0 = GC.CollectionCount(0);
        long c4 = C(BytesAllocated), c5 = C(RegionsAcquired), c6 = C(RegionsFoldedExit), c7 = C(RegionsFoldedCap);
        long c14 = C(GcsPaced), c32 = C(RegionsResetAtClose), c33 = C(BytesReclaimedAtClose), c47 = C(CheckFolds);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        long resetBudget0 = ResetBudget;

        bool entered = s_enter();
        long allocated = AllocGarbage(scopeBytes);
        long memoryIn = GC.GetTotalMemory(false);
        int cc0In = GC.CollectionCount(0);
        long c4In = C(BytesAllocated);
        long allocatedIn = GC.GetAllocatedBytesForCurrentThread();
        long c0In = C(OpenOnContext);
        s_exit();

        // Read before anything else allocates.
        int cc0Exit = GC.CollectionCount(0);
        long memoryExit = GC.GetTotalMemory(false);
        long allocatedExit = GC.GetAllocatedBytesForCurrentThread();
        long cachedExit = C(CachedOnContext);

        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        Check(allocatedIn - allocatedBefore >= allocated,
            $"GetAllocatedBytesForCurrentThread grew by {allocatedIn - allocatedBefore}, expected at least {allocated}");
        // Allocation counts are never taken back, by a reset or otherwise.
        Check(allocatedExit >= allocatedIn,
            $"GetAllocatedBytesForCurrentThread went back from {allocatedIn} to {allocatedExit} at the close");

        if (s_active)
        {
            string counters = $"counters 5={C(RegionsAcquired) - c5} 6={C(RegionsFoldedExit) - c6} 7={C(RegionsFoldedCap) - c7} " +
                $"32={C(RegionsResetAtClose) - c32} 33={C(BytesReclaimedAtClose) - c33} 47={C(CheckFolds) - c47}";
            Check(c0In == 1, $"counter 0 inside the scope was {c0In}");
            Check(cc0In == cc0, $"{cc0In - cc0} gen0 GCs happened while allocating {allocated} bytes in the scope");
            Check(c4In - c4 >= allocated, $"counter 4 grew by {c4In - c4}, expected at least {allocated}");
            Check(C(RegionsAcquired) - c5 >= 2, $"a {allocated}-byte scope did not span regions; {counters}");
            Check(C(RegionsFoldedCap) == c7, $"the scope spilled; {counters}");
            // Open arenas count toward GetTotalMemory.
            Check(Math.Abs((memoryIn - startMemory) - allocated) <= allocated / 4,
                $"GetTotalMemory inside the scope grew by {memoryIn - startMemory}, expected about {allocated}");

            // The close reset the scope: no fold, every byte reclaimed.
            Check(C(RegionsFoldedExit) == c6 && C(CheckFolds) == c47, $"a garbage-only scope folded at close; {counters}");
            Check(C(RegionsResetAtClose) - c32 == 1, $"the close did not reset the scope; {counters}");
            Check(C(BytesReclaimedAtClose) - c33 >= allocated, $"the reset reclaimed fewer bytes than the scope allocated; {counters}");
            // A reset charges nothing to the gen0 budget, so it paces nothing
            // (counter 14). The close can still start one gen0 GC through the
            // reset budget when the scope's bytes reach it: the rule that gives
            // a reset-only program its collections. That GC is expected here
            // when the scope reaches the budget; never more than one.
            int gcsAtClose = cc0Exit - cc0;
            Check(gcsAtClose <= 1, $"{gcsAtClose} gen0 GCs ran by the end of the close");
            if (gcsAtClose != 0)
            {
                Check(C(BytesReclaimedAtClose) - c33 >= resetBudget0,
                    $"a gen0 GC ran at the close without the reset budget ({resetBudget0} bytes)");
            }
            Check(C(GcsPaced) == c14, $"counter 14 grew by {C(GcsPaced) - c14} at a reset");
            // The memory is back at once, without a GC.
            Check(memoryExit - startMemory < Math.Max(scopeBytes / 4, MB),
                $"GetTotalMemory went from {startMemory} to {memoryExit} right after the reset of a {scopeBytes}-byte scope");
            Check(cachedExit == 1, $"no cached region after the reset (counter 36 = {cachedExit})");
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

    // A 16 MB scope spans several regions and does not spill (no size cap).
    private static void TestBigScope()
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
            Check(c7In == c7, "16MB in a scope spilled");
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
        // The outer scope holds an object: an enter inside an outer scope that
        // holds none replaces it (ownership rule O4b).
        Touch(new byte[32]);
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
        r.SumX = Checksum((Node)a.Pre);
        r.C4Before = C(BytesAllocated);
        Node more = BuildGraph(52, 512, a);
        r.C4After = C(BytesAllocated);
        r.SumMore = Checksum(more);
        r.PreIsX = AllPreAre(more, a);
        r.WeakA = GCHandle.Alloc(a, GCHandleType.Weak);
    }

    // A gen0 and a gen1 GC while a scope is open: the first folds the scope
    // (every GC folds every open scope that holds objects), so A is an
    // ordinary object from then on and is promoted like one, X (reachable
    // only from A) is promoted too, and the scope, now spilled, takes nothing
    // more from an arena. Before every GC folded the open scopes, an ephemeral
    // GC left the scope in place and walked it (counters 9 and 10, removed).
    private static void TestGcInScopeEphemeral()
    {
        GC.Collect();
        Node x = MakeYoungChain(50);
        int genX0 = GC.GetGeneration(x);
        long c8 = C(RegionsFoldedGc);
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
            Check(r.C8 > c8, $"the GCs did not fold the open scope (counter 8 grew by {r.C8 - c8})");
            Check(r.GenA > 0, $"A was not promoted by the GCs (generation {r.GenA})");
            Check(r.GenXAfter > r.GenXBefore, $"generation of X went from {r.GenXBefore} to {r.GenXAfter}");
            Check(r.C4After == r.C4Before, "the spilled scope took memory from an arena after the GCs (counter 4)");
        }

        // A was promoted out of gen0: a full GC collects it.
        GC.Collect();
        if (s_active)
        {
            Check(r.WeakA.Target == null, "weak handle to A survived exit and a full GC");
        }
        r.WeakA.Free();
    }

    // ---- 0c: sub-test 10 ----

    // ---------------------------------------------------------------------
    // Pacing. A program that allocates only inside scopes must still get gen0
    // GCs. Scopes that fold charge their regions to the gen0 budget, and the
    // close that exhausts it starts the GC (counter 14). Scopes that reset
    // charge nothing; for them the reset budget is the rule (TestResetBudget).

    private static byte[] s_escapeSlot;

    // 100 KB of garbage, one array of it stored into a static: an escape, so
    // the scope folds at close.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void EscapingScope()
    {
        bool entered = s_enter();
        AllocGarbage(100 * 1024);
        s_escapeSlot = new byte[100];
        if (entered)
        {
            s_exit();
        }
    }

    // 'count' small scopes that reset (four 64-byte arrays each, passed to a
    // method that is not inlined so that the JIT cannot allocate them on the
    // stack: an empty close is not a reset). The control scopes that keep the
    // wrong-hint bound's window below 3 folds in 16.
    private static void ControlScopes(int count)
    {
        for (int i = 0; i < count; i++)
        {
            ControlScope(i);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ControlScope(int i)
    {
        bool entered = EnterChecked();
        for (int k = 0; k < 4; k++)
        {
            Touch(new byte[64 + ((i + k) & 15)]);
        }
        if (entered)
        {
            ExitChecked(false);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    // 100 KB of garbage and nothing kept: the scope resets at close.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void CleanScope()
    {
        bool entered = s_enter();
        AllocGarbage(100 * 1024);
        if (entered)
        {
            s_exit();
        }
    }

    // Afterwards: 2,000 escaping scopes of 100 KB fold (counter 6 grows) and
    // their closes start gen0 GCs (counter 14 grows, by at least one GC per
    // gen0 budget folded); with a 4 MB gen0 budget that is at least 25 GCs.
    // Each escaping scope is followed by seven small control scopes that
    // reset (the wrong-hint bound pauses a thread more than 2 of whose last 16
    // closes folded): the resets are exactly the control scopes, and they
    // reclaim a few MB, far below one reset budget, so every pacing GC still
    // comes from the folds.
    private static void TestPacing()
    {
        bool smallGen0 =
            (Environment.GetEnvironmentVariable("DOTNET_GCgen0size") == "0x400000") &&
            (Environment.GetEnvironmentVariable("DOTNET_GCgen0MaxBudget") == "0x400000");
        const int Scopes = 2000;
        EscapingScope();
        // The warm-up fold, then the loop's folds: one per 8 closes.
        ControlScopes(7);
        GC.Collect();
        long c6 = C(RegionsFoldedExit), c14 = C(GcsPaced), c32 = C(RegionsResetAtClose);
        int gen0 = GC.CollectionCount(0);
        long budget = GenerationBudget(0);

        // Nothing is allocated outside the scopes in this loop but the one
        // escaping array each.
        for (int i = 0; i < Scopes; i++)
        {
            EscapingScope();
            ControlScopes(7);
        }

        long paced = C(GcsPaced) - c14;
        int gen0Gcs = GC.CollectionCount(0) - gen0;
        long folded = Scopes * 100L * 1024;
        string counters = $"counters 6={C(RegionsFoldedExit) - c6} 14={paced} 32={C(RegionsResetAtClose) - c32}, {gen0Gcs} gen0 GCs, gen0 budget {budget}";
        if (s_active)
        {
            Check(C(RegionsFoldedExit) - c6 >= Scopes, $"escaping scopes did not all fold; {counters}");
            Check(C(RegionsResetAtClose) - c32 == Scopes * 7L, $"the resets are not exactly the control scopes (an escaping scope reset, or a control did not); {counters}");
            Check(paced > 0, $"no close started a gen0 GC over {Scopes} folded scopes of 100 KB; {counters}");
            if (budget > 0)
            {
                Check(gen0Gcs >= (folded / budget) / 2, $"fewer than half a gen0 GC per gen0 budget folded; {counters}");
            }
            if (smallGen0)
            {
                Check(gen0Gcs >= 25, $"{gen0Gcs} gen0 GCs over {Scopes} folded scopes of 100 KB with a 4 MB gen0 budget; {counters}");
            }
        }
        else
        {
            Check(paced == 0, $"counter 14 grew with scopes inert; {counters}");
        }
        s_escapeSlot = null;
        GC.Collect();
    }

    // Afterwards: clean scopes all reset (counter 32 grows by one per scope,
    // nothing folds, counter 14 does not move), and a program that allocates
    // only inside them still gets gen0 GCs: at least one per reset budget (the
    // 1 GB backstop) of bytes reset (counter 33), started by the closes.
    private static void TestResetBudget()
    {
        // About 1.17 GB in all, past one reset budget (1 GB).
        const int Scopes = 12000;
        CleanScope();
        GC.Collect();
        long c6 = C(RegionsFoldedExit), c14 = C(GcsPaced), c32 = C(RegionsResetAtClose), c33 = C(BytesReclaimedAtClose);
        int gen0 = GC.CollectionCount(0);
        long generationBudget = GenerationBudget(0);
        long resetBudget = ResetBudget;

        for (int i = 0; i < Scopes; i++)
        {
            CleanScope();
        }

        long reclaimed = C(BytesReclaimedAtClose) - c33;
        int gen0Gcs = GC.CollectionCount(0) - gen0;
        string counters = $"counters 6={C(RegionsFoldedExit) - c6} 14={C(GcsPaced) - c14} 32={C(RegionsResetAtClose) - c32} 33={reclaimed}, {gen0Gcs} gen0 GCs, gen0 budget {generationBudget}, reset budget {resetBudget}";
        if (s_active)
        {
            Check(C(RegionsResetAtClose) - c32 == Scopes, $"clean scopes did not all reset; {counters}");
            Check(C(RegionsFoldedExit) == c6, $"a clean scope folded; {counters}");
            Check(C(GcsPaced) == c14, $"fold pacing ran with no fold; {counters}");
            Check(reclaimed >= Scopes * 100L * 1024, $"the resets reclaimed less than was allocated; {counters}");
            Check(gen0Gcs >= reclaimed / resetBudget, $"fewer gen0 GCs than reset budgets reclaimed; {counters}");
            Check(gen0Gcs >= 1, $"no gen0 GC over {reclaimed} bytes reset; {counters}");
        }
        else
        {
            Check(C(RegionsResetAtClose) == c32 && C(GcsPaced) == c14, $"inert scopes changed counters; {counters}");
            Check(gen0Gcs >= 1, $"no gen0 GC over {Scopes} inert scopes of 100 KB; {counters}");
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
        bool entered = EnterChecked();
        Node root = BuildGraph(seed, count, pre);
        bool ok = (Checksum(root) == Expected(seed, count)) && AllPreAre(root, pre);
        Thread.Yield();
        ok &= (Checksum(root) == Expected(seed, count)) && AllPreAre(root, pre);
        if (entered)
        {
            ExitChecked(true);
        }
        ok &= (Checksum(root) == Expected(seed, count)) && AllPreAre(root, pre);
        ok &= C(OpenOnContext) == 0;
        return ok;
    }

    private static void StressWorker(int index, DateTime deadline)
    {
        int seed = 1000 + (index * 100_000);
        long iterations = 0;
        var bound = new Bound();
        bound.Start(C(NotedFolds), C(NotedResets), C(CollectionFolds));
        t_bound = bound;
        while (!s_stressStop && (DateTime.UtcNow < deadline))
        {
            Node pre = s_shared[(int)(iterations % s_shared.Length)];
            if (!StressIteration(seed + (int)(iterations % 50_000), 800, pre))
            {
                Interlocked.Increment(ref s_stressFailures);
            }
            // A stress iteration's scope folds (it refers to the shared
            // graph). The wrong-hint bound pauses a thread more than 2 of
            // whose last 16 closes folded, and the collector's GCs fold
            // whatever scope is open (measured with one fold per reset: 600
            // folds at a GC, 100,576 inert enters), so 15 control scopes follow
            // each iteration: one fold per 16 closes, one GC fold of margin.
            // That margin is not always enough (about one pause in a run of
            // 2.3 million closes, on every build measured), so the worker keeps
            // the bound's rule itself and TestStress checks the bound against
            // it instead of requiring that it never pauses.
            ControlScopes(15);
            iterations++;
        }
        t_bound = null;
        lock (s_stressBounds)
        {
            s_stressBounds.Add(bound);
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
        long c8Stress = C(RegionsFoldedGc);
        long closedStress = C(ScopesClosed), inertStress = C(WrongHintInert), exitFoldsStress = C(6);
        int gen0Stress = GC.CollectionCount(0), gen2Stress = GC.CollectionCount(2);
        s_stressFailures = 0;
        s_stressIterations = 0;
        s_stressStop = false;
        s_stressBounds.Clear();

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

        // What a failure of the wrong-hint check needs to be read: how many closes a collection caught open.
        Console.WriteLine($"  stress: iterations={s_stressIterations} closes={C(ScopesClosed) - closedStress} " +
                          $"foldedAtClose(c6)={C(6) - exitFoldsStress} foldedByGc(c8)={C(RegionsFoldedGc) - c8Stress} " +
                          $"collections={GC.CollectionCount(0) - gen0Stress} gen2={GC.CollectionCount(2) - gen2Stress} " +
                          $"wrongHintInert(c74)={C(WrongHintInert) - inertStress}");
        // The wrong-hint bound against its rule: every worker checked every one of its enters; a pause may
        // come only as the rule says, never on the iterations' own folds alone (one per 16 closes), and not
        // for more than 1 % of the enters (or one pause).
        long ruleEnters = 0, ruleInert = 0, rulePauses = 0, otherInert = 0, deliberateOnly = 0;
        long sawReset = 0, ownFolds = 0, collectionFolds = 0, emptyCloses = 0;
        string ruleFailure = null;
        foreach (Bound b in s_stressBounds)
        {
            ruleEnters += b.Enters;
            ruleInert += b.Inert;
            rulePauses += b.Pauses;
            otherInert += b.OtherInert;
            deliberateOnly += b.DeliberateOnlyPauses;
            sawReset += b.SawReset;
            ownFolds += b.OwnFolds;
            collectionFolds += b.CollectionFolds;
            emptyCloses += b.EmptyCloses;
            ruleFailure ??= b.Failure;
        }
        if (s_active)
        {
            Console.WriteLine($"  stress: the bound's rule: {ruleEnters} enters, {rulePauses} pauses, {ruleInert} inert; {otherInert} enters inert for another reason (a background GC)");
            Console.WriteLine($"  stress: the workers saw {sawReset} scopes reset and {ownFolds} fold at their close, each recorded so by the GC; " +
                              $"{collectionFolds} taken by a collection and {emptyCloses} empty, recorded as nothing");
            Check(ruleFailure == null, ruleFailure);
            Check(C(WrongHintInert) - inertStress == ruleInert,
                  $"the wrong-hint bound made {C(WrongHintInert) - inertStress} enters inert (counter 74); its rule applied to the closes the workers saw gives {ruleInert}");
            Check(deliberateOnly == 0, $"{deliberateOnly} pauses on the iterations' own folds alone, at one per 16 closes");
            Check(ruleInert <= Math.Max(ruleEnters / 100, 1024),
                  $"the wrong-hint bound made {ruleInert} of {ruleEnters} enters inert, more than 1 % and more than one pause: too few scopes exercised");
            s_explainedInert = ruleInert;
        }
        Check(s_stressFailures == 0, $"{s_stressFailures} of {s_stressIterations} iterations saw corrupted data");
        Check(s_stressIterations > 0, "no iterations ran");
        for (int i = 0; i < s_shared.Length; i++)
        {
            Check(Checksum(s_shared[i]) == Expected(900 + i, 16), "shared pre-scope graph corrupted");
        }
        if (s_active)
        {
            Check(C(RegionsFoldedGc) > c8Stress, "no GC folded an open scope during the stress run (counter 8)");
        }
        GC.Collect();
    }
}
