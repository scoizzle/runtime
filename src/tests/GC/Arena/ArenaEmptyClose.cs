// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: a scope that allocated nothing closes empty (experimental GC prototype).
//
// The rule (gc_heap::arena_exit): a scope in which no object was allocated closes empty, whether or not it
// held its thread's cached region. Nothing is folded, nothing is charged to the gen0 budget, the region
// stays cached for the thread's next scope, and the close is not recorded in the wrong-hint bound's history
// (gc_heap::arena_note_close: the last 16 closes that reset or folded). If empty closes were recorded,
// empty scopes would dilute a thread's fold history and a wrong hint could hide behind them (recorded as
// resets), or right hints would be paused for them (recorded as folds).
//
// One thread runs fixed sequences of three kinds of scope: E allocates nothing, R allocates garbage (it
// resets), F stores an object into an older array (it folds). The thread keeps the bound's rule itself,
// fed only with the closes of its R and F scopes (what each did, from GC_ARENA_LAST_CLOSE_RESET; a scope a
// collection took records nothing, GC_ARENA_COLLECTION_FOLDS), and every enter must open a scope or be
// inert exactly as that rule says: the thread pauses as if the empty scopes were absent. Counter 74 must
// equal the rule's inert enters. After every close the GC's own record of the thread's history
// (GC_ARENA_NOTED_FOLDS, GC_ARENA_NOTED_RESETS) must have moved by exactly what the test saw: one reset for
// an R that reset, one fold for an F or an R that folded at its close, nothing for an E or for a scope a
// collection took.
//   - empty-after-reset: (R, E) repeated. No E folds a region (counter 6), the thread's region is still
//     cached after each E (counter 36), and the thread is never paused.
//   - hidden-wrong-hint: (F, R, E x 6) repeated. Without the empty scopes that is one fold per two closes:
//     the thread must be paused after its third F, and again after each pause.
//   - right-hint: (F, R x 7, E x 8) repeated: one fold per eight recorded closes, never paused.
//   - empty-only: E repeated: never paused, nothing folded.
// With scopes inert (the feature off, or a GC mode in which no scope opens) there is nothing to check.
//
// Exits 100 when every case passed.

using System;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal sealed class Junk
{
    public Junk Next;
    public long Value;
    public byte[] Payload;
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

    private const int ScopesOpened = 1;
    private const int RegionsFoldedExit = 6;
    private const int RegionsResetAtClose = 32;
    private const int CachedOnContext = 36;
    private const int WrongHintInert = 74;
    private const int SparseFolds = 78;
    private const int LastCloseReset = -5;
    private const int NotedFolds = -10;
    private const int NotedResets = -11;
    private const int CollectionFolds = -12;

    // The wrong-hint bound's rule (gc_heap::arena_note_close, arena_enter).
    private const int MaxFolds = 2;
    private const int PauseEnters = 1024;
    private static ushort s_history;
    private static int s_pauseLeft;
    private static long s_ruleInert, s_rulePauses;

    private static readonly Junk[] s_older = new Junk[64];
    private static long s_step;
    private static string s_case;

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure($"{s_case}, step {s_step}: {what}");
        }
    }

    private static string History() =>
        $"last 16 recorded closes {Convert.ToString(s_history, 2).PadLeft(16, '0')}, {s_pauseLeft} enters of a pause left";

    // An enter: it opens a scope exactly when the rule says so.
    private static bool Enter(char kind)
    {
        s_step++;
        bool opens = true;
        if (s_pauseLeft != 0)
        {
            if (--s_pauseLeft == 0)
            {
                s_history = 0;
            }
            s_ruleInert++;
            opens = false;
        }
        bool entered = s_enter();
        // The message is built only on failure: built here every time, it would
        // be an allocation inside the scope, and no scope would be empty.
        if (entered != opens)
        {
            Check(false, $"the enter of an {kind} scope {(entered ? "opened a scope" : "was inert")}, but by the rule it " +
                         $"{(opens ? "opens one" : "is inert")} ({History()})");
        }
        return entered;
    }

    // The GC's counts for this thread at the last look: folds and resets recorded in its wrong-hint history,
    // and scopes a collection took.
    private static long s_notedFolds, s_notedResets, s_taken;

    private static void Look()
    {
        s_notedFolds = C(NotedFolds);
        s_notedResets = C(NotedResets);
        s_taken = C(CollectionFolds);
    }

    // After a close. What the test saw goes into its copy of the rule: a reset or a fold at the close; a
    // scope a collection took (GC_ARENA_COLLECTION_FOLDS) records nothing, and neither does an empty one. The
    // GC's own record of the thread's history must say the same, close by close.
    private static void Closed(char kind, bool reset, bool empty)
    {
        long folds = C(NotedFolds) - s_notedFolds, resets = C(NotedResets) - s_notedResets, taken = C(CollectionFolds) - s_taken;
        Look();
        long wantFolds = 0, wantResets = 0;
        if (!empty && (taken == 0))
        {
            Record(!reset);
            wantFolds = reset ? 0 : 1;
            wantResets = reset ? 1 : 0;
        }
        if ((folds != wantFolds) || (resets != wantResets) || (taken > 1) || ((taken != 0) && reset))
        {
            Check(false, $"an {kind} scope closed {(reset ? "reset" : "not reset")}, {taken} taken by a collection, and the GC recorded {folds} folds and {resets} resets " +
                         $"in the thread's wrong-hint history; expected {wantFolds} and {wantResets}");
        }
    }

    private static void Record(bool folded)
    {
        s_history = (ushort)((s_history << 1) | (folded ? 1 : 0));
        if (BitOperations.PopCount(s_history) > MaxFolds)
        {
            s_pauseLeft = PauseEnters;
            s_rulePauses++;
        }
    }

    // The objects are passed to a method that is not inlined, so the JIT cannot allocate them on the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Junk Garbage(long seed)
    {
        Junk head = null;
        for (int i = 0; i < 4; i++)
        {
            head = new Junk { Next = head, Value = seed + i, Payload = new byte[24 + i] };
        }
        Touch(head);
        return head;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Churn(long seed)
    {
        Check(Garbage(seed).Value == seed + 3, "garbage corrupt");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Keep(long seed)
    {
        s_older[(int)(seed & 63)] = Garbage(seed);
    }

    // E: nothing is allocated between the enter and the exit.
    private static void E()
    {
        long folded = C(RegionsFoldedExit), sparse = C(SparseFolds), allocated = GC.GetAllocatedBytesForCurrentThread();
        bool cached = C(CachedOnContext) == 1;
        if (Enter('E'))
        {
            s_exit();
            Check(GC.GetAllocatedBytesForCurrentThread() == allocated, "the test allocated inside a scope meant to be empty");
            Check(C(RegionsFoldedExit) == folded, "an empty scope folded a region at its close (counter 6)");
            Check(C(SparseFolds) == sparse, "an empty scope's close folded a sparse region (counter 78)");
            Check(!cached || (C(CachedOnContext) == 1), "the thread's cached region did not survive an empty scope (counter 36)");
            Closed('E', C(LastCloseReset) == 1, empty: true);
        }
    }

    // R: garbage only. It resets unless a collection folded it while it was open.
    private static void R()
    {
        if (Enter('R'))
        {
            Churn(s_step);
            s_exit();
            Closed('R', C(LastCloseReset) == 1, empty: false);
        }
    }

    // F: an object stored into an older array; the scope folds.
    private static void F()
    {
        if (Enter('F'))
        {
            Keep(s_step);
            s_exit();
            Check(C(LastCloseReset) == 0, "a scope that stored its object into an older array was reset");
            Closed('F', false, empty: false);
        }
    }

    private static void Run(string name, string pattern, int repeats, bool pauses)
    {
        s_case = name;
        s_step = 0;
        // The cases are independent: each starts with a clean history (any pause over, then 16 resets).
        int clean = 0;
        for (int i = 0; (i < 4 * PauseEnters) && (clean < 16); i++)
        {
            R();
            clean = ((s_pauseLeft == 0) && ((s_history & 1) == 0)) ? clean + 1 : 0;
        }
        Check((s_history == 0) && (s_pauseLeft == 0), "the case did not start with a clean history");
        long pauses0 = s_rulePauses, inert0 = C(WrongHintInert), opened0 = C(ScopesOpened);
        for (int r = 0; r < repeats; r++)
        {
            foreach (char kind in pattern)
            {
                switch (kind)
                {
                    case 'E': E(); break;
                    case 'R': R(); break;
                    default: F(); break;
                }
            }
        }
        long rulePauses = s_rulePauses - pauses0;
        Console.WriteLine($"{name}: pattern {pattern} x {repeats}: {s_step} enters, {C(ScopesOpened) - opened0} opened, " +
                          $"{C(WrongHintInert) - inert0} inert (counter 74), {rulePauses} pauses by the rule");
        Check(pauses == (rulePauses != 0), pauses ? "the thread was never paused" : $"the thread was paused {rulePauses} times");
    }

    private static int Main()
    {
        bool active = s_enter();
        if (active)
        {
            s_exit();
        }
        if (!active)
        {
            Console.WriteLine("scopes are inert here: nothing to check");
            return 100;
        }

        long inert0 = C(WrongHintInert);
        Look();
        try
        {
            Run("empty-after-reset", "RE", 400, pauses: false);
            Run("hidden-wrong-hint", "FREEEEEE", 400, pauses: true);
            Run("right-hint", "FRRRRRRREEEEEEEE", 100, pauses: false);
            Run("empty-only", "E", 400, pauses: false);
            s_case = "total";
            Check(C(WrongHintInert) - inert0 == s_ruleInert,
                  $"the bound made {C(WrongHintInert) - inert0} enters inert (counter 74); the rule without the empty closes gives {s_ruleInert}");
        }
        catch (TestFailure e)
        {
            Console.WriteLine("FAIL: " + e.Message);
            return 1;
        }

        GC.KeepAlive(s_older);
        Console.WriteLine("PASS");
        return 100;
    }
}
