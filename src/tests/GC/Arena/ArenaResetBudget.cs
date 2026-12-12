// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope reset budget test (experimental GC prototype).
//
// A scope whose objects do not escape is reset at close instead of folded, and
// a reset charges nothing to the gen0 budget. The reset budget
// (gc_heap::arena_update_reset_gc_budget) starts an ordinary gen0 GC once the
// bytes reset since the last GC reach it: a fixed 1 GB backstop, and one gen0
// budget (summed over heaps) at or above the high memory load threshold. Why
// not more often: STRIP-NOTES (e) (a program that allocates mostly inside
// resetting scopes behaves like a program that allocates less; four gen0
// budgets cost the scoped ASP.NET endpoint 23 % of its throughput).
//
// Cases (--case, one per project):
//   backstop   (ArenaResetBudget, ArenaResetBudgetServer) a program that
//              allocates only inside resetting scopes still gets a collection
//              within the backstop: a finalizable object dropped outside the
//              scopes is finalized within 1 GB of resets plus 64 MB of slack
//              for the finalizer thread (counter 33).
//   high-load  (ArenaResetBudgetHighLoad, ArenaResetBudgetHighLoadServer: a
//              256 MB hard limit and GCHighMemPercent=1, so every GC sees high
//              memory load; gen0 fixed at 1 MB per heap) the reset budget is
//              one gen0 budget: the dropped object is finalized within 20 gen0
//              budgets of resets, a bound far below the 1 GB backstop, so a
//              build without the high-load clause fails.
// Both report the finalizer probe as a number, not a bound: bytes reset and
// milliseconds from dropping the object to its finalizer, per trial.
// Runs with scopes inert too, where ordinary gen0 allocation starts the
// collections and the bounds are generous.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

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
    private const int BytesReclaimedAtClose = 33;
    private const int WrongHintInert = 74;

    private const long MB = 1024 * 1024;
    // Reset bytes one clean scope allocates.
    private const long ScopeBytes = 100 * 1024;
    // high-load: at most this many gen0 budgets of scope allocation may pass
    // between dropping a finalizable object and its finalizer running. One
    // budget is the reset budget itself; the rest is slack for the finalizer
    // thread and for the gen0 budget moving between GCs.
    private const long BudgetsAllowed = 20;
    // backstop: the 1 GB reset budget, and slack for the finalizer thread.
    private const long Backstop = 0x40000000;
    private const long BackstopSlack = 64 * MB;

    internal static int s_finalized;
    private static long s_sink;

    private static long C(int id) => s_getCounter(id);

    // The desired allocation budget of a generation, summed over the heaps
    // (CoreLib's internal GC.GetGenerationBudget).
    private static long GenerationBudget(int generation) =>
        (long)typeof(GC).GetMethod("GetGenerationBudget", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { generation })!;

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    // 100 KB of garbage and nothing kept: the scope resets at close. The array
    // is passed to a method that is not inlined so that the JIT cannot put it
    // on the stack (an empty close is not a reset).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void CleanScope()
    {
        bool entered = s_enter();
        for (int i = 0; i < 100; i++)
        {
            Touch(new byte[1024]);
        }
        if (entered)
        {
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
        s_sink++;
    }

    // Outside any scope: this object goes to gen0 as ordinary allocation and
    // becomes unreachable when this method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropFinalizable()
    {
        FinalizableThing thing = new FinalizableThing();
        thing.Value = 1;
    }

    private static int Main(string[] args)
    {
        string kase = "backstop";
        for (int a = 0; a < args.Length; a++)
        {
            if ((args[a] == "--case") && (a + 1 < args.Length))
            {
                kase = args[++a];
            }
        }
        bool active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0";

        try
        {
            // Compile the scope body and the finalizer path outside the test.
            CleanScope();
            DropFinalizable();
            GC.Collect();
            GC.WaitForPendingFinalizers();

            long budget = GenerationBudget(0);
            Check(budget > 0, $"gen0 budget {budget} is not positive after a GC");
            long allowance;
            if (kase == "high-load")
            {
                allowance = BudgetsAllowed * budget;
                // Far below the backstop, so a build that waits for 1 GB under
                // high memory load cannot pass whatever the heap count.
                Check(allowance < Backstop / 4, $"the bound {allowance} is not far below the 1 GB backstop");
            }
            else if (kase == "backstop")
            {
                allowance = Backstop + BackstopSlack;
            }
            else
            {
                throw new TestFailure($"unknown case {kase}");
            }

            for (int trial = 0; trial < 3; trial++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                s_finalized = 0;

                long start = C(BytesReclaimedAtClose);
                int gen0Start = GC.CollectionCount(0);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                DropFinalizable();
                long scopes = 0;
                while (Volatile.Read(ref s_finalized) == 0)
                {
                    long reclaimed = C(BytesReclaimedAtClose) - start;
                    if (reclaimed >= allowance)
                    {
                        break;
                    }
                    CleanScope();
                    scopes++;
                }
                // The finalizer thread may need a moment after the GC that found the object.
                for (int w = 0; (w < 100) && (Volatile.Read(ref s_finalized) == 0); w++)
                {
                    Thread.Sleep(10);
                }

                long bytes = C(BytesReclaimedAtClose) - start;
                string state = $"case={kase} trial {trial}: active={active} finalized={Volatile.Read(ref s_finalized)} scopes={scopes} " +
                    $"resetBytes={bytes} allowance={allowance} gen0Budget={budget} gen0GCs={GC.CollectionCount(0) - gen0Start} " +
                    $"probe: {bytes >> 20} MB reset, {sw.ElapsedMilliseconds} ms to the finalizer";
                Console.WriteLine("STAT " + state);
                Check(Volatile.Read(ref s_finalized) > 0, "the finalizable object was not finalized within the bound; " + state);
                // The close that made it finalizable can be the one that
                // crossed the bound, so allow one more scope.
                Check(bytes <= allowance + ScopeBytes, "the finalizer ran only after the bound; " + state);
            }

            Check(C(WrongHintInert) == 0, $"the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74)");
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + failure.Message);
            return 1;
        }

        Console.WriteLine("PASS");
        return 100;
    }
}
