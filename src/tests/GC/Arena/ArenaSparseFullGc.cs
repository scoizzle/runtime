// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: the rule of folding does not compact full GCs for gen0 (experimental GC prototype).
//
// The rule (STRIP-NOTES (f), gc_heap::arena_fold): a region folded sparse is not swept into gen2.
// Every GC folds the scopes open at its start, so a process that keeps scopes open has a sparse fold
// before every full GC. Until this test the rule compacted every such GC (counter 79), and a full
// GC's compaction costs much more than an ephemeral one's (the worldsim game server: every gen2 GC
// compacted, p99 from about 72 ms to 107 ms). Now a full GC's sweep promotes a region marked in gen0
// to gen1 only; the region keeps its mark there and the heap's next GC that condemns gen1 compacts it.
// A full GC still compacts when a marked region is already in gen1.
//
// Workers each open a scope, allocate about 1 KB that stays reachable from their frame, and wait;
// the driver then runs a GC, which folds every open scope sparse. Phases:
//   1. 30 pairs of a gen1 GC then a gen2 GC. After the gen1 GC no marked region is in gen1 (it
//      compacted them out), so the rule must not change the gen2 GC: counter 79 unchanged across
//      every gen2 GC of this phase. Precondition: some of these gen2 GCs swept (GCMemoryInfo), and
//      sparse folds happened (counter 78), or the phase proves nothing.
//   2. 10 pairs of gen2 GCs in a row. Where the first swept, its sparse folds are in gen1 with their
//      marks, so the second must compact (it would promote them to gen2).
//   3. A gen1 GC, which compacts what the last full GC left marked in gen1.
// The invariant: no sparse folded region was left in gen1 or gen2 by a compaction or in gen2 by a
// sweep (counter 80 unchanged over the whole run). The data each worker kept reads back intact after
// every GC.
//
// Exits 100 on success, 1 on failure.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class FNode
{
    public long Value;
    public FNode Next;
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
    private const int SparseFolds = 78;
    private const int SparseFoldCompactions = 79;
    private const int SparseLeftOlder = 80;
    private const int Workers = 8;
    private const int Phase1Pairs = 30;
    private const int Phase2Pairs = 10;
    // Every GC the driver runs, in order (phase 3 is the last).
    private static readonly int[] s_gens = BuildPlan();

    private static Barrier s_opened;
    private static Barrier s_collected;
    private static volatile string s_failure;

    private static long C(int id) => s_counter(id);

    private static int[] BuildPlan()
    {
        var gens = new int[(2 * Phase1Pairs) + (2 * Phase2Pairs) + 1];
        int i = 0;
        for (int r = 0; r < Phase1Pairs; r++)
        {
            gens[i++] = 1;
            gens[i++] = 2;
        }
        for (int r = 0; r < Phase2Pairs; r++)
        {
            gens[i++] = 2;
            gens[i++] = 2;
        }
        gens[i] = 1;
        return gens;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static FNode Build(long seed)
    {
        FNode head = null;
        for (int i = 0; i < 12; i++)
        {
            head = new FNode { Value = seed + i, Next = head, Data = new byte[48] };
            head.Data[0] = (byte)(seed + i);
        }
        return head;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Intact(FNode n, long seed)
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Sum(FNode n)
    {
        long s = 0;
        for (; n != null; n = n.Next)
        {
            s += n.Value + 1;
        }
        return s;
    }

    private static void Worker(int id)
    {
        for (int r = 0; r < s_gens.Length; r++)
        {
            long seed = (id * 1_000_000L) + (r * 100);
            bool entered = s_enter();
            FNode kept = Build(seed);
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

    private static int Main()
    {
        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes cannot open in this process: inert control run)");
            return 100;
        }

        GC.Collect();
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

        int p1Full = 0, p1Swept = 0, p1Forced = 0;
        int p2Pairs = 0, p2FirstSwept = 0, p2SecondSwept = 0;
        bool prevSwept = false;
        for (int r = 0; r < s_gens.Length; r++)
        {
            int gen = s_gens[r];
            s_opened.SignalAndWait();
            long before79 = C(SparseFoldCompactions);
            GC.Collect(gen, GCCollectionMode.Forced, blocking: true);
            long forced = C(SparseFoldCompactions) - before79;
            bool compacted = GC.GetGCMemoryInfo(gen == 2 ? GCKind.FullBlocking : GCKind.Ephemeral).Compacted;
            s_collected.SignalAndWait();

            if (r < 2 * Phase1Pairs)
            {
                if (gen == 2)
                {
                    p1Full++;
                    p1Swept += compacted ? 0 : 1;
                    p1Forced += (forced != 0) ? 1 : 0;
                }
            }
            else if (r < 2 * (Phase1Pairs + Phase2Pairs))
            {
                bool second = ((r - (2 * Phase1Pairs)) % 2) == 1;
                if (!second)
                {
                    prevSwept = !compacted;
                    p2FirstSwept += prevSwept ? 1 : 0;
                }
                else
                {
                    p2Pairs++;
                    if (prevSwept && !compacted)
                    {
                        p2SecondSwept++;
                    }
                }
            }
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        long d78 = C(SparseFolds) - c78;
        long d80 = C(SparseLeftOlder) - c80;
        Console.WriteLine($"workers={Workers} phase1: gen2={p1Full} swept={p1Swept} forcedByRule={p1Forced}; " +
            $"phase2: pairs={p2Pairs} firstSwept={p2FirstSwept} secondSweptToo={p2SecondSwept}; " +
            $"sparseFolds(c78)={d78} sparseLeftOlder(c80)={d80}");

        string failure = s_failure;
        if ((failure == null) && (d78 < (Workers * s_gens.Length) / 2))
        {
            failure = $"fewer than {(Workers * s_gens.Length) / 2} regions were folded sparse (the run proves little)";
        }
        if ((failure == null) && (p1Swept == 0))
        {
            failure = "no gen2 GC of phase 1 swept (the run proves little)";
        }
        if ((failure == null) && (p1Forced != 0))
        {
            failure = $"the rule of folding compacted {p1Forced} of {p1Full} gen2 GCs that had no marked region in gen1";
        }
        if ((failure == null) && (p2SecondSwept != 0))
        {
            failure = $"{p2SecondSwept} gen2 GCs swept with sparse folded regions marked in gen1 (they would reach gen2)";
        }
        if ((failure == null) && (d80 != 0))
        {
            failure = $"{d80} sparse folded regions were left in gen1 or gen2 (the rule of folding)";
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
