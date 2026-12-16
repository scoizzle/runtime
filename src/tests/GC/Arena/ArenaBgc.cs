// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope test (experimental GC prototype): background GC, stage 2a.
// While a background GC (BGC) is in progress scopes stand aside: every open
// scope is folded (or left empty) and every cached region released at the BGC
// start, the write barrier switches to the write-watch flavour and back, and
// enters are inert until the BGC has fully ended. Every successful enter is
// checked fatally against a BGC in progress and against the installed write
// barrier flavour.
//
// Tests (default run; each fails when its rule is broken):
//   1 concurrent  Scopes on several threads while BGCs are induced: BGCs ran
//                 as background GCs, scopes were folded at BGC starts
//                 (counter 87), enters were made inert by BGCs (85), no miss,
//                 every escaped object intact.
//   2 held        A scope (and a nested enter) held open across a whole BGC,
//                 allocating until the BGC ends: folded at the start (87), the
//                 objects it allocated before and during the BGC intact, its
//                 exit folds and resets nothing, the next scope opens.
//   3 blocking    GC.Collect(2, Forced, blocking: true) while a BGC runs (it
//                 waits for the BGC through background_gc_wait): it returns
//                 within 60 s, after the BGC has completed, a blocking gen2
//                 ran, and a scope opens right after.
//   4 handshake   The arena write barrier flavour is installed before a BGC
//                 (id -7), the write-watch flavour replaces it at the BGC
//                 start (counter 86), an enter during the BGC is inert (85),
//                 and after the BGC the arena flavour is back (id -7), a
//                 scope opens, an escape is recorded.
//   5 hammer      Threads entering and exiting as fast as they can while BGCs
//                 are induced as tightly as possible: the process survives
//                 (the fatal detector stays silent), 85 moves, no miss, data
//                 intact. How many enters the wrong-hint bound made inert is
//                 reported, not limited: this is the race stress test.
//
// The wrong-hint bound in every test: each thread keeps its own copy of the
// bound's rule (Bound) from what the GC recorded for it, every enter must
// open or be inert by the bound exactly as the rule says, and counter 74 must
// equal the rule's total. Tests 1 to 4 also limit the inert enters to 1 % or
// one pause.
//
// Deliberate violations (--hooks): for each hook n of DOTNET_GCArenaBgcTest
// (Checked runtimes) a child process runs a scenario with the hook on and
// must abort with the named "ARENA BGC FATAL: ..." line; the same scenario
// without the hook must exit 100 with no such line. A child whose runtime
// reports the hook not in effect (id -8 reads 0: a Release runtime) makes
// that hook SKIP. Hooks 5, 7 and 8 of the design do not apply on this branch
// (5 is the on-demand arm's refusal; 7 and 8 are flow arenas; neither exists
// here).
//
// Counter ids (contract with the GC): 85 (enters made inert by a BGC), 86
// (BGC starts that replaced the arena barrier flavour), 87 (scopes folded at
// a BGC start); non-counter ids -7 (the EE's write barrier is the arena
// flavour: 1 or 0) and -8 (the GCArenaBgcTest hook in effect, 0 if none).
//
// usage: ArenaBgc.dll [--tests 1,2,3,4,5] [--hooks] [--ballast-mb 192]
//        [--child <scenario>]
// Exit code 100 on success. Without arena scopes it prints SKIP and passes.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

internal sealed class Item
{
    public long Seed;
    public long[] Data;
    public Item Self;
}

internal sealed class Node
{
    public Node Next;
    public long Value;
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
    private int _pauseLeft;
    // At the last look: the GC's counts for this thread, and the thread's allocated bytes before the enter.
    private long _folds, _resets, _taken, _bytes;
    public long Enters, Inert, Pauses, OtherInert;
    // What the worker saw of its closes: resets, folds at the close, scopes a collection took, empty ones.
    public long SawReset, OwnFolds, CollectionFolds, EmptyCloses;
    public string Failure;
    // The thread this record is for (managed thread ids are reused).
    public Thread Owner;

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
    public void Close(bool reset, long allocatedNow, long folds, long resets, long taken)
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
            Record(false);
        }
        else
        {
            OwnFolds++;
            wantFolds = 1;
            saw = "folded at its close";
            Record(true);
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

    private void Record(bool folded)
    {
        _history = (ushort)((_history << 1) | (folded ? 1 : 0));
        if (System.Numerics.BitOperations.PopCount(_history) > 2)
        {
            Pauses++;
            _pauseLeft = 1024;
        }
    }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    // Counter ids.
    private const int RegionsFoldedExit = 6;
    private const int RegionsResetAtClose = 32;
    private const int EscapedCloses = 42;
    private const int SafeMisses = 53;
    private const int WrongHintInert = 74;
    private const int BgcInertEnters = 85;
    private const int LastEnter = -9;
    private const int NotedFolds = -10;
    private const int NotedResets = -11;
    private const int CollectionFolds = -12;
    private const int LastCloseReset = -5;
    private const int BgcBarrierSwitches = 86;
    private const int BgcFoldedScopes = 87;
    private const int ScopesEnabledId = -2;
    private const int ArenaFlavourInstalledId = -7;
    private const int BgcTestHookId = -8;

    // The fatal lines the BGC build prints before FATAL_GC_ERROR.
    private const string FatalPrefix = "ARENA BGC FATAL: ";
    private const string FatalEnterInBgc = FatalPrefix + "scope entered during a background GC";
    private const string FatalStillInstalled = FatalPrefix + "arena write barrier still installed at a background GC start";
    private const string FatalOpenAtStart = FatalPrefix + "open arena at a background GC start";
    private const string FatalFlagWithoutBgc = FatalPrefix + "background GC flag set with no background GC running";

    private static int s_failures;
    private static int s_ballastMb = 192;
    private static Node[] s_ballast;

    private static long C(int id) => s_getCounter(id);

    private static void Fail(string message)
    {
        Interlocked.Increment(ref s_failures);
        Console.WriteLine("FAIL: " + message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            Fail(message);
        }
    }

    // Every thread's enters and exits go through its own copy of the wrong-hint bound's rule (Bound), found
    // by managed thread id. Not a thread static of this class: the first access to one on a thread makes
    // the runtime allocate storage, which must not happen inside a scope.
    private static readonly Bound[] s_boundOfThread = new Bound[4096];
    private static readonly List<Bound> s_bounds = new List<Bound>();
    private static long s_checkedEnters, s_checkedInert;

    private static Bound BoundOfThread()
    {
        Thread me = Thread.CurrentThread;
        int slot = me.ManagedThreadId & 4095;
        Bound bound = s_boundOfThread[slot];
        if ((bound == null) || (bound.Owner != me))
        {
            // A new thread (one that reuses an id too) has a new allocation context: nothing recorded yet.
            bound = new Bound { Owner = me };
            bound.Start(C(NotedFolds), C(NotedResets), C(CollectionFolds));
            s_boundOfThread[slot] = bound;
            lock (s_bounds)
            {
                s_bounds.Add(bound);
            }
        }
        return bound;
    }

    // The enter. The record is found (or made) before the scope opens, so nothing is allocated in it here.
    private static bool Enter()
    {
        Bound bound = BoundOfThread();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        bool entered = s_enter();
        bound.Enter(entered, C(LastEnter), allocated);
        return entered;
    }

    private static void Exit()
    {
        Bound bound = BoundOfThread();
        s_exit();
        bound.Close(C(LastCloseReset) == 1, GC.GetAllocatedBytesForCurrentThread(), C(NotedFolds), C(NotedResets), C(CollectionFolds));
    }

    // The wrong-hint bound against its rule. Background GCs fold the scopes open at their starts, and a
    // foreground GC during one can fold more, so the bound may pause a thread in these tests (once in
    // about 25 runs of test 1 before this check). It must do exactly what its rule says: every enter opened
    // or was inert by the bound as the thread's own copy of the rule says, counter 74 (the process-wide sum)
    // equals the rule's total, and since the last check at most 1 % of the enters, or one pause, were inert.
    // An enter a background GC made inert is not the bound's (counter 85).
    private static void CheckWrongHint(string name, bool limit = true)
    {
        long enters = 0, ruleInert = 0, pauses = 0, otherInert = 0, sawReset = 0, ownFolds = 0, collectionFolds = 0, emptyCloses = 0;
        string failure = null;
        lock (s_bounds)
        {
            foreach (Bound b in s_bounds)
            {
                enters += b.Enters;
                ruleInert += b.Inert;
                pauses += b.Pauses;
                otherInert += b.OtherInert;
                sawReset += b.SawReset;
                ownFolds += b.OwnFolds;
                collectionFolds += b.CollectionFolds;
                emptyCloses += b.EmptyCloses;
                failure ??= b.Failure;
            }
        }
        long inert = C(WrongHintInert);
        long testEnters = enters - s_checkedEnters, testInert = ruleInert - s_checkedInert;
        s_checkedEnters = enters;
        s_checkedInert = ruleInert;
        Console.WriteLine($"{name}: wrong-hint inert (counter 74) {inert}; the rule: {testInert} of {testEnters} enters inert in this test, {pauses} pauses in all, {otherInert} enters inert for another reason");
        Console.WriteLine($"{name}: so far the threads saw {sawReset} scopes reset and {ownFolds} fold at their close, each recorded so by the GC; {collectionFolds} taken by a collection and {emptyCloses} empty, recorded as nothing");
        Check(failure == null, $"{name}: {failure}");
        Check(inert == ruleInert, $"{name}: the wrong-hint bound made {inert} enters inert (counter 74); its rule applied to the closes each thread saw gives {ruleInert}");
        Check(!limit || (testInert <= Math.Max(testEnters / 100, 1024)), $"{name}: the wrong-hint bound made {testInert} of {testEnters} enters inert, more than 1 % and more than one pause: too few scopes exercised");
    }

    // ---- helpers ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Item NewItem(long seed)
    {
        var p = new Item { Seed = seed, Data = new long[8] };
        for (int i = 0; i < p.Data.Length; i++)
        {
            p.Data[i] = seed + i;
        }
        p.Self = p;
        return p;
    }

    private static bool Intact(Item p, long seed)
    {
        if (p == null || p.Seed != seed || p.Self != p || p.Data == null || p.Data.Length != 8)
        {
            return false;
        }
        for (int i = 0; i < 8; i++)
        {
            if (p.Data[i] != seed + i)
            {
                return false;
            }
        }
        return true;
    }

    // A gen2 heap large enough that a BGC's mark and sweep take a while.
    private static void BuildBallast()
    {
        int lists = 64;
        long nodes = (long)s_ballastMb * 1024 * 1024 / 48;
        s_ballast = new Node[lists];
        for (long n = 0; n < nodes; n++)
        {
            int l = (int)(n % lists);
            s_ballast[l] = new Node { Next = s_ballast[l], Value = n };
        }
        GC.Collect();
        GC.Collect();
    }

    private static long BackgroundIndex() => GC.GetGCMemoryInfo(GCKind.Background).Index;
    private static long FullBlockingIndex() => GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;

    // Starts a BGC; returns the background index to wait past, or -1 when it
    // could not start one. The workstation BGC thread exits after a long idle
    // period and the next non-blocking gen2 falls back to a blocking one;
    // retry so a test that runs after a long earlier test does not fail on
    // that first fallback. A real gen2 collection must have run
    // (GC.CollectionCount(2) moved) and it must not be a blocking one
    // (the full-blocking index unchanged): only then did a background GC
    // start. A gen2 requested while another background GC runs is demoted to
    // gen1 and the count does not move; that attempt is retried too.
    private static long StartBgc()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long bg = BackgroundIndex();
            long fb = FullBlockingIndex();
            long gen2 = GC.CollectionCount(2);
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
            if (GC.CollectionCount(2) == gen2)
            {
                continue;
            }
            if (FullBlockingIndex() != fb)
            {
                continue;
            }
            return bg;
        }
        return -1;
    }

    private static bool BgcInProgress(long startIndex) => startIndex >= 0 && BackgroundIndex() == startIndex;

    private static bool WaitBgcEnd(long startIndex, int timeoutMs = 60_000)
    {
        var sw = Stopwatch.StartNew();
        while (BgcInProgress(startIndex))
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                return false;
            }
            Thread.Sleep(1);
        }
        return true;
    }

    // ---- escaping scopes shared by tests 1 and 5 ----

    private const int Slots = 512;
    private static object[] s_old = new object[Slots];
    private static long[] s_expected = new long[Slots];
    private static long s_seed = 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ScopeBody(int slot, bool escape, long seed)
    {
        Item p = NewItem(seed);
        long sum = p.Data[3];
        for (int i = 0; i < 8; i++)
        {
            sum += NewItem(seed + 100 + i).Data[1];
        }
        if (escape)
        {
            s_old[slot] = p;
        }
        return sum;
    }

    // A close that folded counts toward the wrong-hint bound (gc_heap::
    // arena_note_close): more than 2 folds in the last 16 closes pauses the
    // thread for 1,024 enters. These control scopes allocate and reset, and
    // one that is itself folded extends the run, so after a fold at a BGC
    // start the window is pushed back under the bound and counter 74 stays 0.
    private static void Controls(int count)
    {
        int left = count;
        while (left > 0)
        {
            bool e = Enter();
            if (!e)
            {
                // An inert enter closes nothing (the BGC gate is set, or a
                // wrong-hint pause is draining). Retry instead of counting
                // it: a control scope must really reset to push a fold out
                // of the window.
                Thread.Sleep(1);
                continue;
            }
            left--;
            long seed = Interlocked.Add(ref s_seed, 1);
            ScopeBody(Slots - 1, false, seed);
            Exit();
            if (C(-5) == 0)
            {
                left = Math.Max(left, 15);
            }
        }
    }

    private static void RunScope(int thread, int k, ref long entered)
    {
        int slot = (thread * 64 + (k % 64)) % Slots;
        bool escape = (k % 3) == 0;
        long seed = Interlocked.Add(ref s_seed, 1000);
        bool e = Enter();
        long r = ScopeBody(slot, escape, seed);
        if (e)
        {
            Exit();
            entered++;
            // One fold at most per 33 closes whatever folded the scope, so
            // the wrong-hint bound (counter 74) never pauses the thread.
            Controls(32);
        }
        if (escape)
        {
            Volatile.Write(ref s_expected[slot], seed);
        }
        if (r == 0)
        {
            Fail("a scope body returned 0");
        }
    }

    private static void VerifyEscapes(string when)
    {
        for (int slot = 0; slot < Slots; slot++)
        {
            long seed = Volatile.Read(ref s_expected[slot]);
            if (seed == 0)
            {
                continue;
            }
            var p = (Item)s_old[slot];
            if (p == null || p.Seed < seed || !Intact(p, p.Seed))
            {
                Fail($"{when}: slot {slot} lost or corrupt (expected seed at least {seed})");
                return;
            }
        }
    }

    // Runs `threads` scoping threads while `bgcs` BGCs are induced one after
    // the other; returns the number of BGCs that ran as background GCs. The
    // inducing thread holds a scope with objects open across each gen2
    // request, so the BGC's triggering collection folds a scope at its start
    // (counter 87) and the predictions are deterministic.
    private static int ScopesWhileBgcs(string name, int threads, int bgcs, bool tight)
    {
        var stop = false;
        var workers = new Thread[threads];
        long[] entered = new long[workers.Length];
        for (int t = 0; t < workers.Length; t++)
        {
            int thread = t;
            workers[t] = new Thread(() =>
            {
                int k = 0;
                long e = 0;
                while (!Volatile.Read(ref stop))
                {
                    RunScope(thread, k++, ref e);
                    if (!tight && (k % 16) == 0)
                    {
                        Thread.Yield();
                    }
                }
                entered[thread] = e;
            });
            workers[t].Start();
        }

        int background = 0;
        for (int i = 0; i < bgcs && s_failures == 0; i++)
        {
            Thread.Sleep(5);
            bool held = Enter();
            Item[] keep = null;
            if (held)
            {
                keep = new Item[16];
                for (int k = 0; k < keep.Length; k++)
                {
                    keep[k] = NewItem(8_000_000 + i * 100 + k);
                }
            }
            long start = StartBgc();
            bool ended = start >= 0 && WaitBgcEnd(start);
            if (held)
            {
                Exit();
            }
            GC.KeepAlive(keep);
            if (held)
            {
                Controls(32);
            }
            if (start < 0)
            {
                Fail($"{name}: GC.Collect(2, Forced, blocking: false) ran a blocking gen2 (background GC is off)");
                break;
            }
            if (!ended)
            {
                Fail($"{name}: a background GC did not end within 60 s");
                break;
            }
            Thread.Sleep(10);
            background++;
        }
        Volatile.Write(ref stop, true);
        foreach (Thread w in workers)
        {
            w.Join();
        }
        long total = 0;
        foreach (long e in entered)
        {
            total += e;
        }
        Console.WriteLine($"{name}: {background} background GCs, {total} scopes entered");
        Check(total > 0, $"{name}: no scope was entered");
        return background;
    }

    // ---- test 1 ----

    private static void TestConcurrent()
    {
        long inert0 = C(BgcInertEnters), folded0 = C(BgcFoldedScopes), misses0 = C(SafeMisses);
        int background = ScopesWhileBgcs("concurrent", 4, 20, tight: false);
        GC.Collect(0);
        VerifyEscapes("concurrent");
        GC.Collect();
        VerifyEscapes("concurrent, after a blocking gen2");
        long inert = C(BgcInertEnters) - inert0, folded = C(BgcFoldedScopes) - folded0;
        Console.WriteLine($"concurrent: enters inert by a BGC {inert}, scopes folded at BGC starts {folded}");
        Check(background == 20, $"concurrent: {background} of 20 induced gen2 GCs ran as background GCs");
        Check(inert > 0, "concurrent: no enter was made inert by a background GC (counter 85)");
        Check(folded > 0, "concurrent: no scope was folded at a background GC start (counter 87)");
        Check(C(SafeMisses) == misses0, "concurrent: the oracle counted a missed escape");
        CheckWrongHint("concurrent");
    }

    // ---- test 2 ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void HeldAcrossBgc(bool nested)
    {
        string name = nested ? "held (nested)" : "held";
        long folded0 = C(BgcFoldedScopes);
        Item[] ring = new Item[256];      // allocated before the scope: not an arena object
        long seedBase = Interlocked.Add(ref s_seed, 1_000_000);

        // Keep the wrong-hint window clean: resetting control scopes before the
        // held scope (a fold at the BGC start counts as a fold).
        Controls(16);

        bool entered = Enter();
        Check(entered, $"{name}: the scope did not open");
        bool inner = false;
        if (nested)
        {
            inner = Enter();
            Check(!inner, $"{name}: a nested enter opened a scope");
        }
        int n = 0;
        for (; n < ring.Length / 2; n++)
        {
            ring[n] = NewItem(seedBase + n * 16L);
        }
        long start = StartBgc();
        if (start < 0)
        {
            Fail($"{name}: the induced gen2 ran blocking (background GC is off)");
        }
        // Allocates until the BGC ends: a scope wrongly left active would take
        // the arena slow path during the BGC (fatal in the BGC build).
        long allocatedDuring = 0;
        var sw = Stopwatch.StartNew();
        while (BgcInProgress(start) && sw.ElapsedMilliseconds < 60_000)
        {
            ring[ring.Length / 2 + (int)(allocatedDuring % (ring.Length / 2))] = NewItem(seedBase + (ring.Length / 2 + allocatedDuring % (ring.Length / 2)) * 16L);
            allocatedDuring++;
        }
        Check(!BgcInProgress(start), $"{name}: the background GC did not end within 60 s");

        long reset0 = C(RegionsResetAtClose), foldedExit0 = C(RegionsFoldedExit);
        if (inner)
        {
            Exit();
        }
        if (entered)
        {
            Exit();
        }
        Check(C(RegionsResetAtClose) == reset0, $"{name}: the exit of a scope folded at the BGC start reset a region");
        Check(C(RegionsFoldedExit) == foldedExit0, $"{name}: the exit of a scope folded at the BGC start folded a region");
        Check(C(BgcFoldedScopes) - folded0 >= 1, $"{name}: the open scope was not folded at the BGC start (counter 87)");
        Controls(32);
        Console.WriteLine($"{name}: {allocatedDuring} allocations during the BGC");
        Check(allocatedDuring > 0, $"{name}: nothing was allocated during the BGC (it ended at once; raise --ballast-mb)");

        GC.Collect(0);
        for (int i = 0; i < ring.Length; i++)
        {
            if (ring[i] != null && !Intact(ring[i], ring[i].Seed))
            {
                Fail($"{name}: object {i} allocated in the scope is corrupt after the BGC");
                break;
            }
        }
        bool next = Enter();
        if (next)
        {
            Exit();
        }
        Check(next, $"{name}: a scope did not open after the BGC");
        CheckWrongHint(name);
    }

    // ---- test 3 ----

    private static void TestBlockingDuringBgc()
    {
        var stop = false;
        long enteredAfter = 0;
        bool blockingReturned = false;
        var worker = new Thread(() =>
        {
            int k = 0;
            long e = 0;
            while (!Volatile.Read(ref stop))
            {
                long before = e;
                RunScope(5, k++, ref e);
                if (Volatile.Read(ref blockingReturned) && e > before)
                {
                    Interlocked.Increment(ref enteredAfter);
                }
            }
        });
        worker.Start();

        var done = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            if (!done.Wait(60_000))
            {
                Console.WriteLine("FAIL: blocking: GC.Collect(2, blocking) during a background GC did not return within 60 s (deadlock?)");
                Environment.Exit(1);
            }
        }) { IsBackground = true };
        watchdog.Start();

        long fb0 = FullBlockingIndex();
        long start = StartBgc();
        if (start < 0)
        {
            Fail("blocking: the induced gen2 ran blocking (background GC is off)");
        }
        bool wasRunning = BgcInProgress(start);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Volatile.Write(ref blockingReturned, true);
        done.Set();
        bool bgcDone = !BgcInProgress(start);
        bool blockingRan = FullBlockingIndex() != fb0;

        bool next = Enter();
        if (next)
        {
            Exit();
        }
        Thread.Sleep(50);
        Volatile.Write(ref stop, true);
        worker.Join();

        Console.WriteLine($"blocking: BGC running when the blocking collect was called {wasRunning}, BGC done when it returned {bgcDone}, blocking gen2 ran {blockingRan}, worker scopes entered after {Interlocked.Read(ref enteredAfter)}");
        Check(wasRunning, "blocking: the background GC had already ended before the blocking collect (raise --ballast-mb)");
        Check(bgcDone, "blocking: GC.Collect(2, blocking) returned before the background GC completed");
        Check(blockingRan, "blocking: no blocking gen2 ran");
        Check(next, "blocking: a scope did not open right after the blocking gen2");
        VerifyEscapes("blocking");
        CheckWrongHint("blocking");
    }

    // ---- test 4 ----

    private static object s_handshakeSlot;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EscapeOne(long seed) => s_handshakeSlot = NewItem(seed);

    private static void TestHandshake()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            // The arena flavour is installed and a scope opens before the BGC.
            bool e0 = Enter();
            if (e0)
            {
                Exit();
            }
            Check(e0, "handshake: a scope did not open before the BGC");
            Check(C(ArenaFlavourInstalledId) == 1, "handshake: the arena write barrier is not installed after a scope opened (id -7)");

            long switches0 = C(BgcBarrierSwitches), inert0 = C(BgcInertEnters);
            long start = StartBgc();
            if (start < 0)
            {
                Fail("handshake: the induced gen2 ran blocking (background GC is off)");
                return;
            }
            long installedDuring = C(ArenaFlavourInstalledId);
            bool during = Enter();
            if (during)
            {
                Exit();
            }
            long switchesDuring = C(BgcBarrierSwitches) - switches0;
            long inertDuring = C(BgcInertEnters) - inert0;
            bool stillRunning = BgcInProgress(start);
            if (!WaitBgcEnd(start))
            {
                Fail("handshake: the background GC did not end within 60 s");
                return;
            }
            if (!stillRunning)
            {
                Console.WriteLine($"handshake: attempt {attempt}: the BGC ended before the checks; again with a larger heap");
                s_ballastMb *= 2;
                BuildBallast();
                continue;
            }

            Check(switchesDuring == 1, $"handshake: the arena flavour was replaced {switchesDuring} times at the BGC start (counter 86, expected 1)");
            Check(installedDuring == 0, "handshake: the arena write barrier was installed during the BGC (id -7)");
            Check(!during, "handshake: a scope opened during the BGC");
            Check(inertDuring == 1, $"handshake: {inertDuring} enters counted inert by the BGC (counter 85, expected 1)");

            long escaped0 = C(EscapedCloses);
            bool after = Enter();
            EscapeOne(77_000_000);
            if (after)
            {
                Exit();
            }
            Check(after, "handshake: the first scope after the BGC did not open");
            Check(C(ArenaFlavourInstalledId) == 1, "handshake: the arena write barrier is not installed after the BGC (id -7)");
            Check(C(EscapedCloses) - escaped0 >= 1, "handshake: the escape after the BGC was not recorded");
            GC.Collect(0);
            Check(Intact((Item)s_handshakeSlot, 77_000_000), "handshake: the escaped object is corrupt");
            CheckWrongHint("handshake");
            return;
        }
        Fail("handshake: every BGC ended before an enter could be made during it");
    }

    // ---- test 5 ----

    private static void TestHammer()
    {
        long inert0 = C(BgcInertEnters), misses0 = C(SafeMisses);
        int background = ScopesWhileBgcs("hammer", Math.Max(2, Math.Min(8, Environment.ProcessorCount - 1)), 20, tight: true);
        VerifyEscapes("hammer");
        long inert = C(BgcInertEnters) - inert0;
        Console.WriteLine($"hammer: enters inert by a BGC {inert}");
        Check(background == 20, $"hammer: {background} of 20 induced gen2 GCs ran as background GCs");
        Check(inert > 0, "hammer: no enter was made inert by a background GC (counter 85)");
        Check(C(SafeMisses) == misses0, "hammer: the oracle counted a missed escape");
        // The hammer races enters against BGC starts as tightly as it can, so
        // its workers can fold often enough for the wrong-hint bound to pause
        // them: how many enters it made inert is reported, not limited. That
        // it paused exactly as its rule says is required here too.
        CheckWrongHint("hammer", limit: false);
    }

    // ---- deliberate violations ----

    private sealed record Hook(int Number, string Scenario, string Expected, string What, string[] ExtraEnv);

    private static readonly Hook[] s_hooks =
    {
        new(1, "hammer", FatalEnterInBgc, "the gate in arena_enter skipped: a scope opens during a BGC", Array.Empty<string>()),
        new(2, "lockbgc", FatalEnterInBgc, "the gate's re-check after arena_lock_heap skipped; a BGC starts while the enter waits for the lock", new[] { "DOTNET_GCArenaTestGCsBeforeEnterLock=-1" }),
        new(3, "armedstart", FatalStillInstalled, "the BGC-start ARENA -> WRITE_WATCH switch skipped", Array.Empty<string>()),
        new(4, "hammer", FatalEnterInBgc, "the gate cleared at the final mark instead of the BGC end", Array.Empty<string>()),
        new(6, "openatstart", FatalOpenAtStart, "arena_on_gc_start skipped for a would-be BGC", Array.Empty<string>()),
        new(9, "gen1", FatalFlagWithoutBgc, "the gate set at a gen1 GC with no BGC", Array.Empty<string>()),
    };

    private static readonly string[] s_childEnv =
    {
        "DOTNET_gcConcurrent=1",
        "DOTNET_GCArenaScopes=1",
    };

    private static (int exit, string output) RunChild(string args, IEnumerable<string> env, int timeoutMs)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, "\"" + typeof(Program).Assembly.Location + "\" " + args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string kv in env)
        {
            int eq = kv.IndexOf('=');
            psi.Environment[kv.Substring(0, eq)] = kv.Substring(eq + 1);
        }
        using Process p = Process.Start(psi)!;
        var sb = new StringBuilder();
        var lk = new object();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (lk) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (lk) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            p.WaitForExit();
            lock (lk) return (-999, sb.ToString());
        }
        p.WaitForExit();
        lock (lk) return (p.ExitCode, sb.ToString());
    }

    private static string Tail(string output)
    {
        string[] lines = output.TrimEnd().Split('\n');
        return string.Join("\n", lines, Math.Max(0, lines.Length - 5), Math.Min(5, lines.Length));
    }

    private static void RunHooks()
    {
        // The hooks exist only where ARENA_BGC_HOOK does (Checked/Debug).
        // Check that in the parent, not by a child's first line: a hook that
        // aborts very early can lose the child's buffered output.
        if (C(-6) == 0)
        {
            Console.WriteLine("SKIP hooks: GCArenaBgcTest exists only in a Checked runtime");
            return;
        }

        string gcServer = Environment.GetEnvironmentVariable("DOTNET_gcServer") ?? "0";
        var controls = new Dictionary<string, bool>();
        foreach (Hook h in s_hooks)
        {
            var env = new List<string>(s_childEnv) { "DOTNET_gcServer=" + gcServer, "DOTNET_GCArenaBgcTest=" + h.Number };
            env.AddRange(h.ExtraEnv);
            (int exit, string output) = RunChild($"--child {h.Scenario} --ballast-mb {s_ballastMb}", env, 180_000);
            if (output.Contains("SKIP-SCENARIO"))
            {
                Console.WriteLine($"SKIP hook {h.Number}: scenario {h.Scenario} is not available on this runtime");
                continue;
            }
            bool caught = exit != 100 && exit != -999 && output.Contains(h.Expected);
            Console.WriteLine($"hook {h.Number} ({h.What}): exit {exit}, {(caught ? "caught: " + h.Expected : "NOT caught")}");
            Check(caught, $"hook {h.Number} ({h.What}) was not caught: expected an abort with \"{h.Expected}\", got exit {exit}:\n{Tail(output)}");

            // The same scenario without the hook must pass cleanly.
            if (!controls.ContainsKey(h.Scenario + string.Join(",", h.ExtraEnv)))
            {
                var cenv = new List<string>(s_childEnv) { "DOTNET_gcServer=" + gcServer };
                cenv.AddRange(h.ExtraEnv);
                (int cexit, string coutput) = RunChild($"--child {h.Scenario} --ballast-mb {s_ballastMb}", cenv, 180_000);
                bool clean = cexit == 100 && !coutput.Contains(FatalPrefix);
                controls[h.Scenario + string.Join(",", h.ExtraEnv)] = clean;
                Check(clean, $"control for scenario {h.Scenario} (no hook) did not pass cleanly: exit {cexit}:\n{Tail(coutput)}");
            }
        }
    }

    // ---- child scenarios (run with a hook or as its control) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunScenario(string scenario)
    {
        Console.WriteLine("HOOK " + C(BgcTestHookId));
        // A hook that aborts the process must still have told the parent which
        // hook was in effect (hook 3 and 9 abort on the first BGC/gen1).
        Console.Out.Flush();
        switch (scenario)
        {
            case "hammer":
                ScopesWhileBgcs("child hammer", 4, 10, tight: true);
                break;
            case "lockbgc":
                // The first enter is locked; with the test hook in BGC mode a
                // BGC starts while the enter waits for the lock.
                for (int i = 0; i < 10; i++)
                {
                    long e = 0;
                    RunScope(0, i, ref e);
                    GC.Collect(0);
                }
                break;
            case "armedstart":
                for (int i = 0; i < 5; i++)
                {
                    bool e = Enter();
                    if (e)
                    {
                        Exit();
                    }
                    long start = StartBgc();
                    WaitBgcEnd(start);
                }
                break;
            case "openatstart":
            {
                bool e = Enter();
                Item[] keep = new Item[64];
                for (int i = 0; i < keep.Length; i++)
                {
                    keep[i] = NewItem(i);
                }
                // No GetGCMemoryInfo(GCKind.Background) before this collect:
                // on a Checked build its assert needs a completed background
                // GC, and this scenario exists to abort inside the collect
                // anyway (hook 6, at the BGC confirmation).
                GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
                Thread.Sleep(100);
                long n = 0;
                while (n < 1000)
                {
                    keep[n++ % keep.Length] = NewItem(n);
                }
                if (e)
                {
                    Exit();
                }
                break;
            }
            case "gen1":
                for (int i = 0; i < 3; i++)
                {
                    bool e = Enter();
                    if (e)
                    {
                        Exit();
                    }
                    GC.Collect(1);
                }
                break;
            default:
                Console.WriteLine("unknown scenario " + scenario);
                return 1;
        }
        Console.WriteLine(s_failures == 0 ? "PASS" : "FAILED");
        return s_failures == 0 ? 100 : 1;
    }

    private static int Main(string[] args)
    {
        var tests = new HashSet<int> { 1, 2, 3, 4, 5 };
        bool hooks = false;
        string child = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tests":
                    tests.Clear();
                    foreach (string t in args[++i].Split(','))
                    {
                        tests.Add(int.Parse(t));
                    }
                    break;
                case "--hooks":
                    hooks = true;
                    tests.Clear();
                    break;
                case "--ballast-mb":
                    s_ballastMb = int.Parse(args[++i]);
                    break;
                case "--child":
                    child = args[++i];
                    break;
                default:
                    Console.WriteLine("unknown option " + args[i]);
                    return 1;
            }
        }

        // With scopes off every enter is inert and there is nothing to test.
        if (C(ScopesEnabledId) == 0)
        {
            Console.WriteLine("SKIP: arena scopes (DOTNET_GCArenaScopes=1 and complete escape tracking) are not in effect");
            return 100;
        }

        if (hooks)
        {
            RunHooks();
        }
        else
        {
            // Batch is the pause mode when the GC cannot use background GC.
            if (GCSettings.LatencyMode == GCLatencyMode.Batch)
            {
                Fail("background GC is off (GCSettings.LatencyMode is Batch): this test needs DOTNET_gcConcurrent=1");
            }
            // JIT-compile what the scopes run, outside any scope; old destinations.
            Intact(NewItem(1), 1);
            ScopeBody(Slots - 1, false, 1);
            EscapeOne(1);
            BuildBallast();

            if (child != null)
            {
                return RunScenario(child);
            }

            if (tests.Contains(1)) { int f = s_failures; TestConcurrent(); Console.WriteLine($"test 1 concurrent: {(s_failures == f ? "pass" : "FAIL")}"); }
            if (tests.Contains(2)) { int f = s_failures; HeldAcrossBgc(false); HeldAcrossBgc(true); Console.WriteLine($"test 2 held: {(s_failures == f ? "pass" : "FAIL")}"); }
            if (tests.Contains(3)) { int f = s_failures; TestBlockingDuringBgc(); Console.WriteLine($"test 3 blocking: {(s_failures == f ? "pass" : "FAIL")}"); }
            if (tests.Contains(4)) { int f = s_failures; TestHandshake(); Console.WriteLine($"test 4 handshake: {(s_failures == f ? "pass" : "FAIL")}"); }
            if (tests.Contains(5)) { int f = s_failures; TestHammer(); Console.WriteLine($"test 5 hammer: {(s_failures == f ? "pass" : "FAIL")}"); }
        }

        if (s_failures != 0)
        {
            Console.WriteLine($"FAILED ({s_failures})");
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
