// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: a fold is charged to the gen0 budget, and judged sparse or dense, by what it leaves
// committed (experimental GC prototype).
//
// The rule (gc_heap::arena_fold): a scope that folds threads its regions onto gen0. A region's unused
// committed tail is given back when it is at least 64 KB, and the fold then charges the gen0 budget the
// bytes that stay committed and marks the region sparse only if its objects fill less than half of them
// (a sparse fold makes the heap's next collection compact). When the scope closes, the tail's decommit is
// deferred until the allocation lock is released, so at the time of the charge the region still shows
// its tail as committed. The charge and the sparse rule must go by what the decommit leaves, as they do
// when the decommit runs at once: charging the tail made a 48 KB fold of a region committed to 128 KB
// cost 128 KB of budget (collections came 2.7 times as often as the fold's memory called for) and marked
// every such fold sparse (review of f5a723a910b..a518e9550e1, finding 1).
//
// One thread, workstation GC, a fixed 16 MB gen0 budget. After a full collection it repeats: one scope
// that allocates about 48 KB and stores one object into an older array (it folds: one region, which the
// arena committed 128 KB at a time), then seven scopes that allocate one small object and reset (so the
// wrong-hint bound never pauses the thread: one fold in eight closes). Nothing is allocated outside the
// scopes, and a reset charges nothing, so the folds alone use the budget up. The test counts the folds
// until the first collection and requires:
//   - a fold is charged what it leaves committed (the rule of folding), which is its objects and at most
//     a tail under commit_min_th (64 KB) that is not given back: so the folds before the collection, at
//     48 KB each, come to at least 48/(48+64) = 43 % of the gen0 budget, and at most 125 % (a fold is
//     never charged less than its objects). With the review's defect a 48 KB fold of a region committed
//     to 128 KB was charged 128 KB (34 %). With one-quantum commits a fold is charged about 78 KB (63 %):
//     the kept tail, by the rule;
//   - at most one fold in 20 is counted sparse (counter 78): a dense fold is not, and only a region
//     reused while still committed from its last use can keep a tail over 48 KB (with the defect every
//     fold was sparse);
//   - every folding scope folded exactly one region and no enter was inert.
// With scopes inert (the feature off, or a GC mode in which no scope opens) there is nothing to check.
//
// Exits 100 when the checks passed.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));
    private static readonly Func<int, long> s_generationBudget =
        (Func<int, long>)typeof(GC).GetMethod("GetGenerationBudget", Flags)!.CreateDelegate(typeof(Func<int, long>));

    // GetArenaCounter ids.
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedGc = 8;
    private const int GcsNoRegion = 72;
    private const int WrongHintInert = 74;
    private const int SparseFolds = 78;
    private const int ScopesEnabled = -2;
    private const int LastCloseReset = -5;

    // A folding scope: 48 arrays of 1,000 bytes (1,024 bytes each on the heap), about 48 KB.
    private const int Arrays = 48;
    private const int ArrayBytes = 1000;
    private const long FoldBytes = Arrays * 1024L;
    private const int ControlScopes = 7;
    // commit_min_th: a committed tail at least this long is given back at a fold; a shorter one is kept and
    // charged.
    private const long KeptTailMax = 64 * 1024;

    // An older object: a store of a scope's object into it is an escape, so the scope folds.
    private static readonly byte[][] s_kept = new byte[1][];

    private static long C(int id) => s_counter(id);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FoldingScope(int seed)
    {
        bool entered = s_enter();
        byte[] keep = null;
        for (int i = 0; i < Arrays; i++)
        {
            byte[] a = new byte[ArrayBytes];
            a[0] = (byte)seed;
            a[ArrayBytes - 1] = (byte)i;
            if (i == Arrays / 2)
            {
                keep = a;
            }
        }
        s_kept[0] = keep;
        if (entered)
        {
            s_exit();
        }
        return entered;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ControlScope()
    {
        bool entered = s_enter();
        GC.KeepAlive(new byte[40]);
        if (entered)
        {
            s_exit();
        }
        return entered;
    }

    private static int Main()
    {
        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes inert: nothing to check)");
            return 100;
        }

        // Compile and warm everything the loop uses, then start from a full collection: the kept array
        // is old, the thread has no cached region, and the gen0 budget is whole.
        for (int i = 0; i < 40; i++)
        {
            FoldingScope(i);
            for (int k = 0; k < 15; k++)
            {
                ControlScope();
            }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long budget = s_generationBudget(0);
        long sparse0 = C(SparseFolds), inert0 = C(WrongHintInert), noRegion0 = C(GcsNoRegion), foldedGc0 = C(RegionsFoldedGc);
        int gcs0 = GC.CollectionCount(0);
        long limit = (4 * budget) / FoldBytes;
        long folds = 0, notOpened = 0, wrongRegions = 0, controlNotReset = 0;
        while ((GC.CollectionCount(0) == gcs0) && (folds < limit))
        {
            long folded = C(RegionsFoldedExit);
            bool entered = FoldingScope((int)folds);
            bool reset = C(LastCloseReset) != 0;
            if (GC.CollectionCount(0) != gcs0)
            {
                // The collection came inside this scope (it folded it): not a fold at close.
                break;
            }
            if (!entered)
            {
                notOpened++;
            }
            if (reset || (C(RegionsFoldedExit) - folded != 1))
            {
                wrongRegions++;
            }
            folds++;
            for (int k = 0; (k < ControlScopes) && (GC.CollectionCount(0) == gcs0); k++)
            {
                if (!ControlScope())
                {
                    notOpened++;
                }
                else if ((C(LastCloseReset) == 0) && (GC.CollectionCount(0) == gcs0))
                {
                    controlNotReset++;
                }
            }
        }

        long sparse = C(SparseFolds) - sparse0, inert = C(WrongHintInert) - inert0;
        long charged = folds * FoldBytes;
        Console.WriteLine($"gen0 budget {budget}; {folds} folds of {FoldBytes} bytes before the first collection: {charged} bytes, {100.0 * charged / budget:F0} % of the budget; " +
                          $"sparse folds (counter 78) {sparse}; wrong-hint inert (counter 74) {inert}; collections for a region (counter 72) {C(GcsNoRegion) - noRegion0}; " +
                          $"regions folded by a collection (counter 8) {C(RegionsFoldedGc) - foldedGc0}");

        string failure =
            (budget <= 0) ? $"the gen0 budget reads {budget}" :
            (notOpened != 0) ? $"{notOpened} enters did not open a scope" :
            (inert != 0) ? $"the wrong-hint bound made {inert} enters inert (counter 74)" :
            (wrongRegions != 0) ? $"{wrongRegions} folding scopes reset or did not fold exactly one region at their close (counter 6)" :
            (controlNotReset != 0) ? $"{controlNotReset} control scopes did not reset" :
            (GC.CollectionCount(0) == gcs0) ? $"no collection came in {folds} folds ({charged} bytes, {charged / budget} gen0 budgets): the folds are not charged" :
            (C(GcsNoRegion) != noRegion0) ? "the collection was started for a region (counter 72), not by the budget" :
            (sparse > Math.Max(1, folds / 20)) ? $"{sparse} of {folds} folds of {FoldBytes} bytes were counted sparse (counter 78): the rule read the region's committed bytes before its tail was given back" :
            (charged * (FoldBytes + KeptTailMax) < budget * FoldBytes) ? $"the collection came after {folds} folds, {charged} bytes of objects, {100.0 * charged / budget:F0} % of the {budget}-byte gen0 budget: a fold is charged more than its objects and a kept tail under {KeptTailMax} bytes" :
            (charged * 4 > budget * 5) ? $"the collection came after {folds} folds, {charged} bytes of objects, {100.0 * charged / budget:F0} % of the {budget}-byte gen0 budget: a fold is charged less than it leaves committed" :
            null;
        if (failure != null)
        {
            Console.WriteLine("FAIL: " + failure);
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
