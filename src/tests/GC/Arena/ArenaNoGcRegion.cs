// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: nothing an arena does starts a collection inside a no-GC region or ends it early, and
// an empty scope is never folded (experimental GC prototype).
//
// GC.TryStartNoGCRegion(size, disallowFullBlockingGC: true) takes the minimal path
// (garbage_collect's minimal GC for no-GC regions), which does not run the arena pass at a GC's start:
// a scope open at that moment stays active. Inside the region the scope's next quantum cannot come
// from an arena (arena_try_allocate spills under pause_no_gc). Before the fix (independent review of
// 488a315573c, H3 and its part-5 note) that spill folded the scope's regions and charged their
// committed bytes to gen0's budget, which the no-GC region had set to its own size: a charge larger
// than the region's size made the next allocation start a GC, which ended the region early; and a scope
// that held nothing folded its empty cached region the same way.
//
// Before the fix (90d2061dbcf roots), Release and Checked, workstation and server GC: the empty case
// (verified empty: counter 4 unchanged before the region starts; the no-GC calls are warmed outside any
// scope and no failure message is built inside it) folded its empty region (counter 7 = 1) in every
// run; after it, 4 of 4 passed; the holding case's fold charged its committed
// bytes but did not end the region in this setup (the charge did not exhaust the region's budget
// here), so it guards the rule rather than reproducing an early end.
//
// Each case first warms a cached region committed far beyond the no-GC region's size (one scope
// allocating about 3 MB in small objects, reset), then:
//   holding    a scope holds about 16 KB of reachable objects, the no-GC region starts (1 MB), and the
//              scope allocates about 100 KB more (it spills); then the region ends;
//   empty      a scope that allocated nothing is open when the region starts; its first allocation is
//              an array larger than the quantum handed out at the enter, so it takes the slow path with
//              the scope still empty (it spills); then about 100 KB more; then the region ends.
//   first-quantum  the same with small objects first: they are served from the quantum handed out at the
//              enter, before the region started, so the scope holds objects when it spills.
// Each case requires: the region started; no collection ran between its start and its end (gen0
// collection count unchanged, latency mode still NoGCRegion); EndNoGCRegion did not throw; the scope's
// data read back intact. The empty case also requires that the spill folded nothing (counter 7
// unchanged): an empty scope's region is released, never folded. The first-quantum case requires one
// folded region exactly when the enter handed out a quantum (counter 75), and none otherwise.
//
// Exits 100 when every case passed, 1 otherwise. --only <case> runs one case.

using System;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;

internal sealed class NNode
{
    public long Value;
    public NNode Next;
    public byte[] Data;
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private const int ScopesEnabled = -2;
    private const int EnterQuanta = 75;
    private const int RegionsFoldedCap = 7;
    private const long NoGcSize = 1L << 20;

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NNode Build(long seed, int count, int bytes)
    {
        NNode head = null;
        for (int i = 0; i < count; i++)
        {
            head = new NNode { Value = seed + i, Next = head, Data = new byte[bytes] };
            head.Data[0] = (byte)(seed + i);
        }
        return head;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Intact(NNode n, long seed, int count)
    {
        for (int i = count - 1; i >= 0; i--, n = n.Next)
        {
            if ((n == null) || (n.Value != seed + i) || (n.Data[0] != (byte)(seed + i)))
            {
                return false;
            }
        }
        return n == null;
    }

    // A scope that allocates about 3 MB and resets: its region stays cached, committed that far.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WarmCachedRegion()
    {
        bool e = s_enter();
        long s = 0;
        for (int i = 0; i < 3000; i++)
        {
            s += Build(i, 1, 1000).Value;
        }
        if (e)
        {
            s_exit();
        }
        GC.KeepAlive(s);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Big()
    {
        // Larger than any first quantum (at most 8 KB), smaller than a large object.
        byte[] big = new byte[40_000];
        big[0] = 1;
        big[big.Length - 1] = 2;
        return big;
    }

    private static void RunCase(string name, bool holding, bool bigFirst)
    {
        GC.Collect();
        WarmCachedRegion();
        WarmCachedRegion();

        long c7 = C(RegionsFoldedCap);
        // What the thread allocated, not what the arena handed out: the scope's first quantum is handed
        // out at the enter (counter 4 moves there), and an empty scope is one that allocated no object.
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long quanta = C(EnterQuanta);
        bool entered = s_enter();
        long enterQuanta = C(EnterQuanta) - quanta;
        if (!entered)
        {
            // No message string is built inside the scope (it would be a scope object).
            throw new TestFailure(name + ": the scope did not open");
        }
        NNode before = holding ? Build(1000, 64, 200) : null;

        long arenaBytesBefore = GC.GetAllocatedBytesForCurrentThread() - allocated;
        bool started = GC.TryStartNoGCRegion(NoGcSize, disallowFullBlockingGC: true);
        int gcs = GC.CollectionCount(0);
        byte[] big = bigFirst ? Big() : null;
        NNode after = Build(2000, 400, 200);
        bool stillNoGc = (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion);
        int gcsInside = GC.CollectionCount(0) - gcs;
        string ended = "ok";
        if (started && stillNoGc)
        {
            try
            {
                GC.EndNoGCRegion();
            }
            catch (InvalidOperationException e)
            {
                ended = "threw " + e.Message;
            }
        }
        bool intact = Intact(after, 2000, 400) && (!holding || Intact(before, 1000, 64)) &&
                      ((big == null) || ((big[0] == 1) && (big[big.Length - 1] == 2)));
        long folded = C(RegionsFoldedCap) - c7;
        s_exit();

        Console.WriteLine($"  {name}: allocatedBeforeRegion={arenaBytesBefore} started={started} gcsInside={gcsInside} stillNoGc={stillNoGc} end={ended} foldedAtSpill(c7)={folded}");
        Check(started, $"{name}: TryStartNoGCRegion returned false");
        Check(gcsInside == 0, $"{name}: {gcsInside} collections ran inside the no-GC region");
        Check(stillNoGc, $"{name}: the no-GC region ended early (latency mode {GCSettings.LatencyMode})");
        Check(ended == "ok", $"{name}: EndNoGCRegion {ended}");
        Check(intact, $"{name}: the scope's data changed");
        if (!holding)
        {
            Check(arenaBytesBefore == 0, $"{name}: the scope allocated {arenaBytesBefore} bytes before the region started (not empty: the case proves nothing)");
            if (bigFirst)
            {
                Check(folded == 0, $"{name}: the spill of an empty scope folded {folded} regions (counter 7)");
            }
            else
            {
                Check(folded == enterQuanta,
                      $"{name}: the spill folded {folded} regions (counter 7); the enter handed out {enterQuanta} quanta (counter 75), whose objects are the scope's");
            }
        }
    }

    private static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--only") && (i + 1 < args.Length))
            {
                only = args[++i];
            }
        }

        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes cannot open in this process: inert control run)");
            return 100;
        }

        // The no-GC calls, once outside any scope: their first use allocates (code, statics), and an
        // allocation inside the empty case's scope would make it hold an object.
        if (GC.TryStartNoGCRegion(NoGcSize, disallowFullBlockingGC: true))
        {
            Console.WriteLine($"  warm-up: latency mode {GCSettings.LatencyMode}, gen0 count {GC.CollectionCount(0)}");
            GC.EndNoGCRegion();
        }
        Intact(Build(0, 1, 8), 0, 1);

        int failed = 0, ran = 0;
        foreach (var (name, holding, bigFirst) in new[] { ("holding", true, false), ("empty", false, true), ("first-quantum", false, false) })
        {
            if ((only != null) && (only != name))
            {
                continue;
            }
            ran++;
            try
            {
                RunCase(name, holding, bigFirst);
            }
            catch (TestFailure e)
            {
                failed++;
                Console.WriteLine($"  {name}: FAIL: {e.Message}");
            }
        }
        Console.WriteLine(failed == 0 ? $"PASS cases={ran}" : $"FAIL {failed} of {ran}");
        return (failed == 0) ? 100 : 1;
    }
}
