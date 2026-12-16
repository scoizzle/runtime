// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: the rule of folding covers regions folded at a GC's start (experimental GC prototype).
//
// The rule (STRIP-NOTES (f), gc_heap::arena_fold): a region folded sparse (less than half of its
// committed bytes allocated) is not swept in place into an older generation; the heap that folded it
// compacts at its next GC (decide_on_compacting reads the heap's arena_sparse_fold_p). The independent
// review of 488a315573c (H2) read that a fold made at a GC's start comes after that GC's compaction
// decision and so escapes the rule. In the code the arena pass at a GC's start (garbage_collect,
// arena_on_gc_start, in its joined section; garbage_collect_pm_full_gc likewise) runs before gc1, and
// decide_on_compacting runs in gc1's plan phase; the fold sets the folding heap's own flag
// (arena_sparse_fold_p is per heap). This test checks the outcome with only GC-start sparse folds.
//
// Workers each open a scope, allocate about 1 KB that stays reachable from their frame, and wait;
// the driver then runs a GC, which folds every open scope (sparse: one small quantum in a region
// committed further), and the workers close their spilled scopes (a spilled close folds nothing).
// After 60 such rounds (gen0, gen1 and gen2 GCs in turn):
//   - preconditions: regions were folded sparse at GCs (counter 78 > 0, counter 8 > 0), and no scope
//     folded at its close or at a spill (counters 6 and 7 unchanged), so every sparse fold came from a
//     GC's start;
//   - the rule: no sparse folded region was left in gen1 or gen2 (counter 80 unchanged), checked as
//     below.
// Counter 80 is counted by the check that runs after a heap's plan phase only when that heap's flag
// is set (arena_check_sparse_left); a region whose fold the flag missed would keep its sparse mark in
// gen1 or gen2 unseen. So the test ends with a sweep for such marks: twice as many threads as cores
// each close a scope that folds (its object escapes into a static array), which sets the flag of
// the heap it folded on, and a gen0 GC then runs the check on those heaps over every generation
// (gen1 and gen2 untouched by it): a stale mark on a region still sparse counts in 80. Under
// workstation GC (one heap) the sweep covers every region; under server GC the threads spread over
// the heaps.
// The data each worker kept reads back intact after every GC.
//
// Exits 100 on success, 1 on failure.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class SNode
{
    public long Value;
    public SNode Next;
    public byte[] Data;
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
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedCap = 7;
    private const int RegionsFoldedGc = 8;
    private const int SparseFolds = 78;
    private const int SparseLeftOlder = 80;
    private const int Workers = 8;
    private const int Rounds = 60;

    private static Barrier s_opened;
    private static Barrier s_collected;
    private static volatile string s_failure;

    private static long C(int id) => s_counter(id);

    private static object[] s_escaped;

    // A scope whose object escapes into an older array: it folds at its close.
    private static void FoldOnce(int id)
    {
        bool entered = s_enter();
        SNode n = Build(id);
        s_escaped[id] = n;
        if (entered)
        {
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SNode Build(long seed)
    {
        SNode head = null;
        for (int i = 0; i < 12; i++)
        {
            head = new SNode { Value = seed + i, Next = head, Data = new byte[48] };
            head.Data[0] = (byte)(seed + i);
        }
        return head;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Intact(SNode n, long seed)
    {
        for (int i = 11; i >= 0; i--, n = n.Next)
        {
            if ((n == null) || (n.Value != seed + i) || (n.Data[0] != (byte)(seed + i)))
            {
                return false;
            }
        }
        return n == null;
    }

    private static void Worker(int id)
    {
        for (int r = 0; r < Rounds; r++)
        {
            long seed = (id * 100_000L) + (r * 100);
            bool entered = s_enter();
            SNode kept = Build(seed);
            s_opened.SignalAndWait();       // every worker holds an open scope with objects
            s_collected.SignalAndWait();    // the driver's GC folded them
            if (!Intact(kept, seed))
            {
                s_failure ??= $"worker {id} round {r}: data changed across the GC";
            }
            kept = null;
            if (entered)
            {
                s_exit();
            }
            // Each GC fold counts in the thread's wrong-hint history (more than 2 folds in 16 closes
            // pauses its next 1,024 enters): 15 resetting scopes keep it at one fold per 16.
            for (int k = 0; k < 15; k++)
            {
                bool e = s_enter();
                long v = Sum(Build(seed + 50 + k));
                if (e)
                {
                    s_exit();
                }
                if (v == 0)
                {
                    s_failure ??= "unreachable";
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Sum(SNode n)
    {
        long s = 0;
        for (; n != null; n = n.Next)
        {
            s += n.Value + 1;
        }
        return s;
    }

    private static int Main()
    {
        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes cannot open in this process: inert control run)");
            return 100;
        }

        GC.Collect();
        long c6 = C(RegionsFoldedExit), c7 = C(RegionsFoldedCap), c8 = C(RegionsFoldedGc);
        long c78 = C(SparseFolds), c80 = C(SparseLeftOlder);

        s_opened = new Barrier(Workers + 1);
        s_collected = new Barrier(Workers + 1);
        var threads = new Thread[Workers];
        for (int t = 0; t < Workers; t++)
        {
            int id = t;
            threads[t] = new Thread(() => Worker(id));
            threads[t].Start();
        }
        for (int r = 0; r < Rounds; r++)
        {
            s_opened.SignalAndWait();
            GC.Collect(r % 3, GCCollectionMode.Forced, blocking: true);
            s_collected.SignalAndWait();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        long d6 = C(RegionsFoldedExit) - c6, d7 = C(RegionsFoldedCap) - c7, d8 = C(RegionsFoldedGc) - c8;
        long d78 = C(SparseFolds) - c78;

        // The sweep for unseen sparse marks (see the header).
        int sweepers = 2 * Environment.ProcessorCount;
        s_escaped = new object[sweepers];
        var sweep = new Thread[sweepers];
        long c6Sweep = C(RegionsFoldedExit);
        for (int t = 0; t < sweepers; t++)
        {
            int id = t;
            sweep[t] = new Thread(() => FoldOnce(id));
            sweep[t].Start();
        }
        foreach (Thread t in sweep)
        {
            t.Join();
        }
        long sweepFolds = C(RegionsFoldedExit) - c6Sweep;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        long d80 = C(SparseLeftOlder) - c80;
        GC.KeepAlive(s_escaped);
        Console.WriteLine($"rounds={Rounds} workers={Workers} foldedGc(c8)={d8} sparseFolds(c78)={d78} foldedExit(c6)={d6} foldedCap(c7)={d7} sweepFolds={sweepFolds} sparseLeftOlder(c80)={d80}");

        string failure = s_failure;
        if ((failure == null) && ((d8 < (Workers * Rounds) / 2) || (d78 < (Workers * Rounds) / 2)))
        {
            failure = $"fewer than {(Workers * Rounds) / 2} regions were folded sparse at a GC's start (the run proves little)";
        }
        if ((failure == null) && ((d6 != 0) || (d7 != 0)))
        {
            failure = $"scopes folded at close ({d6}) or at a spill ({d7}): not only GC-start sparse folds";
        }
        if ((failure == null) && (sweepFolds == 0))
        {
            failure = "the final sweep folded nothing (no heap's check ran over its older generations)";
        }
        if ((failure == null) && (d80 != 0))
        {
            failure = $"{d80} sparse regions folded at a GC's start were left in gen1 or gen2 (the rule of folding)";
        }
        if (failure != null)
        {
            Console.WriteLine("FAIL: " + failure);
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
