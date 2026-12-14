// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: a scope that resets charges nothing to the gen0 budget (experimental GC prototype).
//
// The rule (gc_heap::arena_try_allocate, arena_hand_first_quantum, arena_reset_scope): the quanta a scope
// takes from its region are not charged to gen0's budget, and a reset gives the memory back at once, so a
// thread that allocates only inside resetting scopes starts no collection until the reset budget's 1 GB
// backstop. What a scope is handed is counted (counter 4, bytes in quanta: the 8 KB first quantum and
// then 32 KB at a time, about 41 KB for a 10 KB scope), and that figure was once read as the charge
// (STRIP-NOTES (w)): this test holds the charge itself at zero.
//
// One thread, a fixed gen0 budget of 16 MB a heap. It allocates four budgets' worth with no scope, in
// 10 KB batches, and counts the collections (the control: about four, which shows the budget is the one
// set and the batch is charged when no scope takes it). Then it allocates eight budgets' worth (at most
// 768 MB, under the backstop) in scopes of one batch each, which all reset, and requires:
//   - at most one collection (none is expected; four would come if a scope were charged what it
//     allocates, and sixteen if it were charged what it is handed);
//   - every scope opened and reset, and what the resets reclaimed is what was allocated.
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
    private const int ScopesOpened = 1;
    private const int BytesHandedOut = 4;
    private const int RegionsFoldedGc = 8;
    private const int RegionsResetAtClose = 32;
    private const int BytesReclaimedAtClose = 33;
    private const int WrongHintInert = 74;
    private const int ScopesEnabled = -2;

    // A batch: 100 arrays of 76 bytes (100 bytes each on the heap, rounded up to 104), about 10 KB.
    private const int Arrays = 100;
    private const long BatchBytes = Arrays * 104L;
    private const long Backstop = 768L * 1024 * 1024;

    private static long C(int id) => s_counter(id);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Sink(object o)
    {
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Batch()
    {
        for (int i = 0; i < Arrays; i++)
        {
            Sink(new byte[76]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Scope()
    {
        bool entered = s_enter();
        Batch();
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

        // Compile and warm everything the loops use, then start from a full collection: the gen0 budget is
        // whole and the thread has its cached region back after its next scope.
        for (int i = 0; i < 200; i++)
        {
            Batch();
            Scope();
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Scope();

        long budget = s_generationBudget(0);
        if (budget <= 0)
        {
            Console.WriteLine($"FAIL: the gen0 budget reads {budget}");
            return 1;
        }

        // The control: no scope.
        long controlBatches = (4 * budget) / BatchBytes;
        int gcs = GC.CollectionCount(0);
        for (long i = 0; i < controlBatches; i++)
        {
            Batch();
        }
        int controlGcs = GC.CollectionCount(0) - gcs;

        // The same batches, one scope each.
        long scopes = Math.Min(8 * budget, Backstop) / BatchBytes;
        long opened0 = C(ScopesOpened), handed0 = C(BytesHandedOut), reset0 = C(RegionsResetAtClose);
        long reclaimed0 = C(BytesReclaimedAtClose), inert0 = C(WrongHintInert), foldedGc0 = C(RegionsFoldedGc);
        long notOpened = 0;
        gcs = GC.CollectionCount(0);
        for (long i = 0; i < scopes; i++)
        {
            if (!Scope())
            {
                notOpened++;
            }
        }
        int scopedGcs = GC.CollectionCount(0) - gcs;
        long opened = C(ScopesOpened) - opened0, handed = C(BytesHandedOut) - handed0, reset = C(RegionsResetAtClose) - reset0;
        long reclaimed = C(BytesReclaimedAtClose) - reclaimed0, inert = C(WrongHintInert) - inert0, foldedGc = C(RegionsFoldedGc) - foldedGc0;

        Console.WriteLine($"gen0 budget {budget}; control: {controlBatches} batches of {BatchBytes} bytes with no scope ({controlBatches * BatchBytes / (double)budget:F1} budgets), {controlGcs} gen0 collections; " +
                          $"scoped: {scopes} scopes of one batch ({scopes * BatchBytes / (double)budget:F1} budgets), {scopedGcs} gen0 collections; " +
                          $"per scope: {handed / (double)Math.Max(1, opened):F0} bytes handed out in quanta (counter 4), {reclaimed / (double)Math.Max(1, reset):F0} bytes reclaimed (counter 33); " +
                          $"opened {opened}, reset {reset}, folded by a collection (counter 8) {foldedGc}, wrong-hint inert (counter 74) {inert}");

        string failure =
            (controlGcs < 2) ? $"the control allocated {controlBatches * BatchBytes} bytes with no scope, 4 gen0 budgets, and saw {controlGcs} collections: the budget is not the one the test set" :
            (notOpened != 0 || opened != scopes) ? $"{notOpened} of {scopes} enters did not open a scope (counter 1 moved by {opened})" :
            (inert != 0) ? $"the wrong-hint bound made {inert} enters inert (counter 74)" :
            (scopedGcs > 1) ? $"{scopedGcs} gen0 collections in {scopes} resetting scopes of {BatchBytes} bytes ({scopes * BatchBytes / (double)budget:F1} gen0 budgets allocated, {handed / (double)budget:F1} handed out in quanta): a scope that resets is charged to the gen0 budget" :
            (reset + foldedGc < scopes) ? $"{scopes - reset - foldedGc} of {scopes} scopes did not reset (counter 32) and no collection took them" :
            (reclaimed < reset * BatchBytes) ? $"the resets reclaimed {reclaimed} bytes (counter 33), less than the {reset * BatchBytes} their scopes allocated" :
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
