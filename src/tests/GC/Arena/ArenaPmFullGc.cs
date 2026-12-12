// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: the arena pass at a provisional-mode full GC runs once (experimental GC prototype).
//
// Under provisional mode a gen1 GC can turn into a full blocking GC that runs right after it, in the
// same suspension (garbage_collect_pm_full_gc). Under server GC every heap's GC thread runs that
// path, so the arena pass at its start (fold every open scope that holds objects, release idle
// cached regions) must run once, in a joined section, like the one in garbage_collect. Run by every
// heap thread at once, two threads return the same cached region to the free list or fold the same
// scope twice (independent review of 488a315573c, H1).
//
// The test forces provisional mode (DOTNET_GCProvModeStress=1, set by the project) and drives it:
// full compacting GCs toggle the mode, and gen1 GCs whose index is a multiple of 5 trigger the
// provisional full GC while it is on. Meanwhile worker threads keep resetting scopes (each keeps a
// cached region between scopes) and keep scopes open across GCs (folded at the GC's start). The
// arena's fatal checks (arena_check_cached at every cached-region transition, in every build) and the
// Checked build's asserts catch a double release or a double fold; the workers check their data.
//
// Server GC with DATAS off (set by the project): a heap per core, so every heap thread runs the path.
// At 35659b8a19b (before the fix), Release and Checked, 5 of 6 runs stopped with "ARENA FATAL: cached
// region ... at GC start: it is not an arena region" (another heap thread had already returned it to
// the free list) and the sixth hung; with DATAS on (a few heaps) 6 of 6 passed.
//
// Fails (exit 1) if a worker's checksum is wrong, or if no provisional full GC ran (the run would
// prove nothing: counted as gen2 GCs beyond the ones this test asked for). Exits 100 otherwise.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class PNode
{
    public long Value;
    public PNode Next;
    public int[] Data;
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
    private const int RegionsFoldedGc = 8;
    private const int Workers = 8;
    private const int Rounds = 400;

    private static volatile bool s_stop;
    private static volatile string s_failure;
    private static long s_scopes;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PNode Build(long seed, int count)
    {
        PNode head = null;
        for (int i = 0; i < count; i++)
        {
            head = new PNode { Value = seed + i, Next = head, Data = new int[4 + (i & 7)] };
            head.Data[0] = (int)(seed + i);
        }
        return head;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Sum(PNode n)
    {
        long s = 0;
        for (; n != null; n = n.Next)
        {
            s += n.Value + n.Data[0];
        }
        return s;
    }

    private static long Expected(long seed, int count)
    {
        long s = 0;
        for (int i = 0; i < count; i++)
        {
            s += 2 * (seed + i);
        }
        return s;
    }

    private static void Worker(int id)
    {
        long seed = id * 1_000_000L;
        int i = 0;
        while (!s_stop)
        {
            int count = 8 + (i % 24);
            bool entered = s_enter();
            PNode n = Build(seed + i, count);
            // One scope in eight stays open a little longer, so GCs catch scopes open and fold them.
            if ((i & 7) == 0)
            {
                Thread.SpinWait(2000);
            }
            long sum = Sum(n);
            n = null;
            if (entered)
            {
                s_exit();
            }
            if (sum != Expected(seed + i, count))
            {
                s_failure ??= $"worker {id} scope {i}: checksum {sum}, expected {Expected(seed + i, count)}";
                s_stop = true;
                return;
            }
            i++;
            Interlocked.Increment(ref s_scopes);
        }
    }

    private static int Main()
    {
        if (s_counter(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes cannot open in this process: inert control run)");
            return 100;
        }

        var threads = new Thread[Workers];
        for (int t = 0; t < Workers; t++)
        {
            int id = t;
            threads[t] = new Thread(() => Worker(id));
            threads[t].Start();
        }

        int g2Before = GC.CollectionCount(2);
        int asked2 = 0;
        long c8 = s_counter(RegionsFoldedGc);
        for (int r = 0; (r < Rounds) && !s_stop; r++)
        {
            if ((r % 8) == 0)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                asked2++;
            }
            else
            {
                GC.Collect(1, GCCollectionMode.Forced, blocking: true);
            }
            Thread.Sleep(1);
        }
        s_stop = true;
        foreach (Thread t in threads)
        {
            t.Join();
        }

        int g2 = GC.CollectionCount(2) - g2Before;
        int pmFull = g2 - asked2;
        Console.WriteLine($"rounds={Rounds} scopes={s_scopes} gen2 asked={asked2} gen2 ran={g2} provisional full GCs~={pmFull} foldedGc(c8)={s_counter(RegionsFoldedGc) - c8}");
        if (s_failure != null)
        {
            Console.WriteLine("FAIL: " + s_failure);
            return 1;
        }
        if (pmFull <= 0)
        {
            Console.WriteLine("FAIL: no provisional-mode full GC ran (the run proves nothing)");
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
