// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: a fold forced by a collection is not a wrong hint (experimental GC prototype).
//
// The rule (gc_heap::arena_note_close): the wrong-hint bound pauses a thread (its next 1,024 enters are
// inert, counter 74) when more than 2 of its last 16 recorded closes folded. Only a fold the scope causes
// itself is recorded: an escape found at its close, or its own spill. Every collection folds the scopes
// open at its start, and a background GC spills a scope that was still empty when it started; those say
// nothing about the hint. They are not recorded, and the close after one records nothing, neither fold
// nor reset. Before this rule, collections that came back to back paused threads whose scopes were all
// correct.
//
// Each case runs on a thread of its own (a new thread has an empty history):
//   - blocking: 64 scopes in a row, each holding garbage only, each folded by a blocking gen0 collection
//     the thread starts inside it. Every enter opens, every scope was folded by its collection (the GC's
//     per-thread count, GC_ARENA_COLLECTION_FOLDS), the history recorded nothing, counter 74 does not
//     move, and 16 plain scopes afterwards all open and reset.
//   - background (only where background GC is on; otherwise reported as not run): the same with a
//     background GC started inside each scope, over 64 MB of live gen2 objects (with a small gen2 the GC
//     runs every gen2 collection blocking). 12 scopes whose collection really ran in the background are
//     needed, in at most 36 tries (counter 87 moves for each: scopes folded at a background GC's start);
//     a scope whose collection ran blocking must be folded and unrecorded all the same. After each, the
//     thread waits until enters open again (they are inert while a background GC runs, counter 85).
//   - escape: scopes that store an object into an older array fold at their close and are recorded: the
//     thread's fourth enter is inert by the bound, and so are 1,024 enters in all; the next one opens.
// With scopes inert (the feature off, or a GC mode in which no scope opens) there is nothing to check.
//
// Exits 100 when every case passed.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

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

    // GetArenaCounter ids.
    private const int RegionsFoldedGc = 8;
    private const int WrongHintInert = 74;
    private const int BgcInertEnters = 85;
    private const int BgcFoldedScopes = 87;
    private const int ScopesEnabled = -2;
    private const int LastCloseReset = -5;
    private const int LastEnter = -9;           // 1 opened, 2 inert by the bound, 3 inert by a background GC
    private const int NotedFolds = -10;
    private const int NotedResets = -11;
    private const int CollectionFolds = -12;

    private static readonly object[] s_older = new object[4];
    private static string s_case = "";

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(s_case + ": " + what);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Garbage(int seed)
    {
        for (int i = 0; i < 16; i++)
        {
            byte[] a = new byte[100 + ((seed + i) & 31)];
            a[0] = (byte)i;
            Touch(a);
        }
    }

    // A plain scope: garbage only, no collection. Returns whether it opened; reset says how it closed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Plain(int seed, out bool reset)
    {
        bool entered = s_enter();
        Garbage(seed);
        if (entered)
        {
            s_exit();
        }
        reset = entered && (C(LastCloseReset) == 1);
        return entered;
    }

    // A scope that holds garbage when the thread starts a collection inside it: blocking gen0, or a
    // background GC (a gen2 collection that is not asked to block).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CollectedInside(int seed, bool background, out bool reset)
    {
        bool entered = s_enter();
        Garbage(seed);
        if (background)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
        }
        else
        {
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        }
        Garbage(seed + 1);
        if (entered)
        {
            s_exit();
        }
        reset = entered && (C(LastCloseReset) == 1);
        return entered;
    }

    // A scope that stores one of its objects into an older array: an escape, found at its close.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Escaping(int seed, out bool reset)
    {
        bool entered = s_enter();
        Garbage(seed);
        s_older[seed & 3] = new byte[64];
        if (entered)
        {
            s_exit();
        }
        reset = entered && (C(LastCloseReset) == 1);
        return entered;
    }

    // Enters are inert while a background GC runs: wait (at most 60 s) until one opens again. The scope it
    // opens holds nothing and closes empty, which records nothing.
    private static void WaitUntilEntersOpen()
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            bool entered = s_enter();
            if (entered)
            {
                s_exit();
                return;
            }
            Check(C(LastEnter) == 3, $"an enter was inert and not by a background GC (GC_ARENA_LAST_ENTER {C(LastEnter)})");
            Check(sw.ElapsedMilliseconds < 60_000, "enters were still inert 60 s after a background GC started");
            Thread.Sleep(1);
        }
    }

    // 64 MB of live objects in gen2. With a small gen2 the GC finds it fragmented and makes every gen2
    // collection it is asked for a blocking one; with this it runs them as background GCs.
    private sealed class Ballast
    {
        public Ballast Next;
        public long Value;
    }

    private static Ballast[] s_ballast;

    private static void BuildBallast()
    {
        const int Lists = 64;
        long nodes = 64L * 1024 * 1024 / 32;
        s_ballast = new Ballast[Lists];
        for (long n = 0; n < nodes; n++)
        {
            int l = (int)(n % Lists);
            s_ballast[l] = new Ballast { Next = s_ballast[l], Value = n };
        }
        GC.Collect();
        GC.Collect();
    }

    private static void CollectionFoldsCase(bool background, int scopes)
    {
        long inert0 = C(WrongHintInert), foldedGc0 = C(RegionsFoldedGc);
        Check((C(NotedFolds) == 0) && (C(NotedResets) == 0) && (C(CollectionFolds) == 0), "a new thread has recorded closes");
        // A gen2 collection that is not asked to block can still run blocking (the first one after the
        // background GC thread went idle does). The background case needs `scopes` scopes whose collection
        // really was a background GC; every scope, whichever way its collection ran, must be folded by it
        // and must record nothing.
        int done = 0, tries = 0;
        for (; (done < scopes) && (tries < 3 * scopes); tries++)
        {
            int i = tries;
            long taken = C(CollectionFolds), bgcFolded = C(BgcFoldedScopes);
            long fullBlocking = background ? GC.GetGCMemoryInfo(GCKind.FullBlocking).Index : 0;
            int gen2 = GC.CollectionCount(2);
            bool entered = CollectedInside(i, background, out bool reset);
            long reason = C(LastEnter);
            Check((C(NotedFolds) == 0) && (C(NotedResets) == 0),
                  $"scope {i}: the wrong-hint history recorded {C(NotedFolds)} folds and {C(NotedResets)} resets; a fold forced by a collection records nothing");
            Check(entered, $"scope {i} did not open (GC_ARENA_LAST_ENTER {reason}; 2 is the wrong-hint bound): the thread was paused for folds its collections forced; " +
                           $"counter 74 moved by {C(WrongHintInert) - inert0}");
            Check(!reset, $"scope {i} was reset although a collection ran inside it while it held objects");
            Check(C(CollectionFolds) - taken == 1, $"scope {i}: the GC counted {C(CollectionFolds) - taken} scopes of this thread taken by a collection (GC_ARENA_COLLECTION_FOLDS), expected 1");
            if (!background)
            {
                done++;
            }
            else if ((GC.CollectionCount(2) != gen2) && (GC.GetGCMemoryInfo(GCKind.FullBlocking).Index == fullBlocking))
            {
                // A gen2 collection ran and it was not a blocking one: a background GC started in the scope.
                Check(C(BgcFoldedScopes) - bgcFolded >= 1, $"scope {i}: a background GC started inside it, and counter 87 (scopes folded at a background GC's start) did not move");
                done++;
            }
            // A collection asked for in a scope can be, or become, a background GC: enters are inert
            // while it runs.
            WaitUntilEntersOpen();
        }
        Check(done == scopes, $"only {done} of {tries} gen2 collections asked for inside a scope ran as background GCs; {scopes} are needed");
        Check(C(RegionsFoldedGc) - foldedGc0 >= tries, $"collections folded {C(RegionsFoldedGc) - foldedGc0} regions (counter 8), expected at least {tries}");
        for (int i = 0; i < 16; i++)
        {
            bool entered = Plain(i, out bool reset);
            Check(entered && reset, $"plain scope {i} after the folded ones {(entered ? "did not reset" : "did not open")}");
        }
        Check(C(NotedResets) == 16, $"the history recorded {C(NotedResets)} resets for 16 plain scopes");
        Check(C(WrongHintInert) == inert0, $"the wrong-hint bound made {C(WrongHintInert) - inert0} enters inert (counter 74)");
        Console.WriteLine($"  {s_case}: {tries} scopes folded by their collections{(background ? $" ({done} of them background GCs)" : "")}, none recorded, no enter inert by the bound; 16 plain scopes reset");
    }

    private static void EscapeCase()
    {
        long inert0 = C(WrongHintInert);
        for (int i = 0; i < 3; i++)
        {
            bool entered = Escaping(i, out bool reset);
            Check(entered && !reset, $"escaping scope {i} {(entered ? "was reset" : "did not open")}");
            Check(C(NotedFolds) == i + 1, $"after escaping scope {i} the history has {C(NotedFolds)} folds");
        }
        long inert = 0;
        while (inert < 2000)
        {
            bool entered = Plain((int)inert, out _);
            if (entered)
            {
                break;
            }
            Check(C(LastEnter) == 2, $"enter {inert} after three escapes was inert, not by the bound (GC_ARENA_LAST_ENTER {C(LastEnter)})");
            inert++;
        }
        Check(inert == 1024, $"three scopes that escaped at their close paused the thread for {inert} enters, expected 1,024");
        Check(C(WrongHintInert) - inert0 == 1024, $"counter 74 moved by {C(WrongHintInert) - inert0}, expected 1,024");
        Console.WriteLine($"  {s_case}: three folds at close paused the thread for 1,024 enters");
    }

    private static void OnNewThread(string name, Action body)
    {
        Exception failure = null;
        var t = new Thread(() =>
        {
            try
            {
                s_case = name;
                body();
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        t.Start();
        if (!t.Join(300_000))
        {
            throw new TestFailure(name + ": the case did not finish in 300 s");
        }
        if (failure != null)
        {
            throw failure;
        }
    }

    private static int Main()
    {
        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes inert: nothing to check)");
            return 100;
        }
        // The older array really is old before any scope stores into it.
        GC.Collect();
        GC.Collect();
        try
        {
            OnNewThread("blocking", () => CollectionFoldsCase(background: false, scopes: 64));
            if (GCSettings.LatencyMode == GCLatencyMode.Batch)
            {
                Console.WriteLine("  background: not run (background GC is off)");
            }
            else
            {
                BuildBallast();
                OnNewThread("background", () => CollectionFoldsCase(background: true, scopes: 12));
            }
            OnNewThread("escape", EscapeCase);
        }
        catch (TestFailure e)
        {
            Console.WriteLine("FAIL: " + e.Message);
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
