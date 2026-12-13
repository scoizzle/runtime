// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Scopes that fold, on many threads, under server GC and under workstation
// GC, in two workloads.
//
// 1. The wrong hint (--mix all): every scope keeps one object by storing it
// into an older array, so every scope folds. A fold costs more than no scope
// (its regions are relinked into gen0 and their committed bytes charged to
// the gen0 budget), and the product bounds that cost: more than 2 of a
// thread's last 16 closes folded pauses its next 1,024 enters (the wrong-hint
// bound, gc_heap::arena_note_close). The child checks the pause: every
// thread opens at most 3 scopes per 1,027 enters (besides the scopes a
// collection took before their own fold: those are not wrong hints and are
// not recorded), counter 74 counts exactly the enters that did not open, and
// the whole loop finishes. The parent
// checks the agreed bound against the same loop without scopes (the median
// of three runs): at most 2x the gen0 GCs plus 2, 2x the time plus 100 ms,
// and 2x the peak committed bytes plus 32 MB. Before the bound this workload
// was the fold-mechanics test (below); with every scope folding the server
// child ran about 200,000 iterations in its 20 s cap against 480,000 in about
// 0.2 s with scopes off, which is the cost the bound removes.
//
// 2. Fold mechanics (--mix alt): every folding scope is followed by control
// scopes that reset: 31 (one fold per 32 closes; 63 in the oracle child), and
// at least 15 more after any control scope a GC folded. Every GC folds the
// scopes open on every thread, and under server GC two GCs can run back to
// back (see Run), so one fold per 16 closes, the most the bound (more than 2
// of 16 pauses) allows with one GC fold of margin, paused a thread about once
// in 6 runs. Measured
// when the bound was more than 8 of 16 (2026-12-11, Release): with one
// control scope per fold every child paused, 1 to 13 times in the plain
// children and 71 to about 800 times in the oracle children (whose large
// objects start a gen2 GC every few iterations), with 1,871 to 9,444 regions
// folded by GCs (counter 8). A fold threads every region of its scope onto gen0 (a
// basic region each, whatever the scope used), and the GC that gives those
// regions back has to come from the GC's pacing. If a fold charges the gen0
// budget less than it takes from the heap, folds use up the free regions
// before a GC comes: scopes then stop getting regions (they run in gen0), and
// a heap whose regions are all held by folds can fail an allocation the stock
// runtime would serve. Children: scopes on with the oracle
// (DOTNET_GCArenaVerifyClose=1, correctness only), scopes on, and scopes off
// (three runs). Each child runs --threads workers; every iteration opens a
// scope, builds a little garbage (a few hundred bytes: a fold then uses far
// less than a region), allocates (every other iteration, in the oracle child
// only) a byte array at the large object threshold (8 bytes below it to 72
// above: a scope object or a large object), keeps one object by storing it
// into the worker's slice of a shared live set (an older array: the store is
// an escape, so the scope folds), closes the scope, then opens and closes the
// control scopes. The live set grows and shrinks: every --phase iterations a
// worker switches between using its whole slice and a sixteenth of it
// (clearing the rest). Every kept object is checked when it is replaced and
// at the end. Every child runs with the same explicit hard limit
// (DOTNET_GCHeapHardLimit): under server GC, a large object allocation that
// has to retry gives up after a few retries only when there is one, and the
// oracle's suspensions made it retry (an OutOfMemoryException with nothing
// near the limit).
//
// A child fails if an allocation throws, if a kept object is corrupt, if any
// enter opened a scope or was inert against the wrong-hint bound's rule (each
// worker keeps the rule itself from the closes it sees, class Bound; counter
// 74 must equal the rule's total), if the bound made any enter inert in the
// reset-only workload (counter 74), if in the alternating workload a pause
// came on the deliberate folds alone (collections fold control scopes there:
// a pause must have control scopes that did not reset in its window) or more
// than 1 % of the enters were inert, or (with scopes on) if scopes stop
// getting regions: a monitor samples
// the GC's arena counters every 50 ms, and a window whose closes mostly
// folded or reset no region is "starved"; more than --starved-ms of starved
// windows in a row fails, and so do more than MaxNoRegionShare of all closes
// without a region (closes minus regions folded or reset, an upper bound). A
// child with scopes on also fails if a GC left more than
// SparseLeftMaxPerHeapGc regions folded sparse in gen1 or gen2 on one heap
// (counter 81, the rule of folding in gc_heap::arena_fold). The parent fails
// if a child failed, or if in the alternating workload with scopes on (no
// oracle) the gen0 GCs per iteration exceed GcFactor times the scopes-off
// median (plus GcSlack GCs), or the peak committed bytes exceed MemFactor
// times the scopes-off median plus MemSlackMB (workstation GC), or
// MemFactorServer times it plus MemSlackServerMB (server GC).
//
// Args (parent): --seconds N (time cap per child, 20), --threads N (16),
//   --iters N (per worker, 30000), --phase N (2000), --starved-ms N (1000),
//   --only wks|svr, --loh-every N (children: 2 with the oracle, else 0: none),
//   --mix all|alt (children).
// Exit 100 on success.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

internal sealed class Kept
{
    public long Value;
    public int[] Data;

    public static Kept Make(long value)
    {
        var k = new Kept { Value = value, Data = new int[16] };
        for (int i = 0; i < k.Data.Length; i++)
        {
            k.Data[i] = (int)(value * 31 + i);
        }
        return k;
    }

    public bool Check(long value)
    {
        if ((Value != value) || (Data == null) || (Data.Length != 16))
        {
            return false;
        }
        for (int i = 0; i < Data.Length; i++)
        {
            if (Data[i] != (int)(value * 31 + i))
            {
                return false;
            }
        }
        return true;
    }
}

internal sealed class Junk
{
    public Junk Next;
    public long Value;
    public byte[] Payload;
}

// The wrong-hint bound as the product states it (gc_heap::arena_note_close and
// arena_enter), kept by each worker from what it sees itself: whether each of
// its enters opened a scope, and whether each scope it closed was reset. The
// last 16 closes, one bit each; more than 2 folded makes the next 1,024 enters
// inert, and the history starts empty after the last of them. Every close of
// this test's scopes is recorded by the product (each scope allocates, so none
// closes empty) unless a scope spilled for lack of a region while it held
// nothing (counter 73 counts the spills; none in any recorded run).
internal sealed class Bound
{
    private const int MaxFolds = 2;
    private const int PauseEnters = 1024;
    public const int Noted = 4;

    private ushort _history;
    // Of the folds in _history, those the worker made on purpose (a stored
    // object); the others are control scopes that did not reset.
    private ushort _deliberate;
    private int _pauseLeft;

    public long Enters, Inert, Pauses, ControlFolds, DeliberateOnlyPauses;
    // The first pauses: the iteration and the two histories that tripped.
    public readonly long[] NotedAt = new long[Noted];
    public readonly ushort[] NotedHistory = new ushort[Noted];
    public readonly ushort[] NotedDeliberate = new ushort[Noted];

    // Whether the next enter opens a scope.
    public bool EnterOpens()
    {
        Enters++;
        if (_pauseLeft != 0)
        {
            if (--_pauseLeft == 0)
            {
                _history = 0;
                _deliberate = 0;
            }
            Inert++;
            return false;
        }
        return true;
    }

    // The GC's counts for this thread at the last look: folds and resets recorded in its wrong-hint history
    // (GC_ARENA_NOTED_FOLDS, GC_ARENA_NOTED_RESETS) and scopes a collection took (GC_ARENA_COLLECTION_FOLDS).
    private long _notedFolds, _notedResets, _taken;
    public long CollectionFolds;

    // After the exit of a scope (every scope here allocates). What the worker saw goes into its copy of the
    // rule: a reset, or a fold at the close; a scope a collection took (folded at a collection's start, or
    // spilled at a background GC's gate) records nothing: it is not a wrong hint. The GC's own record of
    // the thread's history must say the same, close by close. Returns what is wrong, or null.
    public string Closed(bool reset, bool deliberate, long at, long notedFolds, long notedResets, long taken)
    {
        long folds = notedFolds - _notedFolds, resets = notedResets - _notedResets, took = taken - _taken;
        _notedFolds = notedFolds;
        _notedResets = notedResets;
        _taken = taken;
        long wantFolds = 0, wantResets = 0;
        if (took != 0)
        {
            CollectionFolds++;
        }
        else
        {
            Close(!reset, deliberate, at);
            wantFolds = reset ? 0 : 1;
            wantResets = reset ? 1 : 0;
        }
        if ((folds != wantFolds) || (resets != wantResets) || (took > 1) || ((took != 0) && reset))
        {
            return $"a scope closed {(reset ? "reset" : "not reset")}, {took} taken by a collection, and the GC recorded {folds} folds and {resets} resets " +
                   $"in the thread's wrong-hint history; expected {wantFolds} and {wantResets}";
        }
        return null;
    }

    public void Close(bool folded, bool deliberate, long at)
    {
        _history = (ushort)((_history << 1) | (folded ? 1 : 0));
        _deliberate = (ushort)((_deliberate << 1) | ((folded && deliberate) ? 1 : 0));
        if (folded && !deliberate)
        {
            ControlFolds++;
        }
        if (System.Numerics.BitOperations.PopCount(_history) > MaxFolds)
        {
            if (Pauses < Noted)
            {
                NotedAt[Pauses] = at;
                NotedHistory[Pauses] = _history;
                NotedDeliberate[Pauses] = _deliberate;
            }
            Pauses++;
            if (_deliberate == _history)
            {
                DeliberateOnlyPauses++;
            }
            _pauseLeft = PauseEnters;
        }
    }

    public string Describe() =>
        $"history {Convert.ToString(_history, 2).PadLeft(16, '0')} ({System.Numerics.BitOperations.PopCount(_history)} folds, " +
        $"{System.Numerics.BitOperations.PopCount(_deliberate)} deliberate), {_pauseLeft} enters of a pause left";
}

internal static class Program
{
    // Scopes-on limits against the same workload with scopes off. A fold
    // holds the pages its scope touched (two or three 4 KB pages here) until
    // the GC that collects it, and is charged for them, against the few
    // hundred bytes the same iteration allocates with scopes off: tens of
    // times as many gen0 GCs are expected (about 55 measured). 100 still fails
    // a fold that holds and charges a whole commit unit (64 KB) or a region.
    private const double GcFactor = 100.0;
    private const int GcSlack = 30;
    private const double MemFactor = 3.0;
    private const long MemSlackMB = 256;
    // Server GC: folds spread over the heaps stayed under each heap's
    // fragmentation limit, the GCs swept, and every folded region was
    // promoted in place to gen2 holding its committed quantum: peak committed
    // 596 MB against 25 MB with scopes off (32 KB first quanta), and still 50
    // to 96 MB against 24 to 38 MB (8 KB first quanta), 2 to 3.5 times scopes
    // off. 3 x off + 256 MB let the second through, so the server bound is
    // tighter. With the rule of folding (sparse folded regions are compacted)
    // the folded regions do not outlive the GC after the fold.
    private const double MemFactorServer = 2.0;
    private const long MemSlackServerMB = 32;
    // A GC compacts a heap that folded sparse regions; the survivors are
    // copied into the condemned regions in order, so of the marked regions
    // only the last one a heap filled can stay behind, partly filled.
    private const long SparseLeftMaxPerHeapGc = 1;
    // About 15.6 GB (GC settings are hexadecimal): the limit the GC sets by
    // itself on a machine whose physical memory is restricted to ~19.5 GB,
    // set explicitly so that the test does not depend on the machine.
    private const string HardLimitHex = "0x3a68e5800";

    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static Func<bool> s_enter;
    private static Action s_exit;
    private static Func<int, long> s_counter;

    // Counter ids (gc/gcpriv.h arena_counter_id).
    private const int ScopesClosed = 2;
    // Per context: 1 if the last scope closed on this thread was reset.
    private const int LastCloseReset = -5;
    private const int FoldedExit = 6;
    private const int FoldedCap = 7;
    private const int FoldedGc = 8;
    private const int ResetAtClose = 32;
    private const int SparseFolds = 78;
    private const int SparseFoldCompactions = 79;
    private const int SparseLeftOlder = 80;
    private const int SparseLeftOlderMax = 81;

    private const int ScopesOpened = 1;
    private const int RegionsKept = 82;

    // Peak resident set (VmHWM) of this process in MB, or -1 if unknown.
    private static long PeakResidentMB()
    {
        try
        {
            foreach (string line in System.IO.File.ReadAllLines("/proc/self/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    return long.Parse(parts[1], CultureInfo.InvariantCulture) / 1024;
                }
            }
        }
        catch (Exception)
        {
        }
        return -1;
    }
    private const int WrongHintInert = 74;

    // The wrong-hint bound (gc_heap::arena_note_close): more than 2 of a
    // thread's last 16 closes folded pauses its next 1,024 enters, so where
    // every scope folds a thread opens at most 3 scopes per 1,027 enters
    // (besides the scopes a collection took: those are not recorded).
    private const int WrongHintOpens = 3;
    private const int WrongHintCycle = 1027;
    // The agreed bound on a wrong hint, against the median of three
    // scopes-off runs of the same loop: at most 2x the gen0 GCs plus 2, 2x
    // the time plus 100 ms, and 2x the peak committed bytes plus 32 MB.
    private const double WrongHintFactor = 2.0;
    private const int WrongHintGcSlack = 2;
    private const int WrongHintMsSlack = 100;
    private const long WrongHintMemSlackMB = 32;

    // --mix alt: every folding scope is followed by --controls control scopes
    // that reset (15 by default: one fold per 16 closes). --mix all: every
    // scope folds (a wrong hint).
    private static bool s_alternate;
    private static int s_controls = 15;
    // --mix reset: only the control scopes (every scope resets; the memory
    // check of the regions kept for scopes).
    private static bool s_resetOnly;
    private static long[] s_enters;
    private static long[] s_opened;
    // Scopes can open in this child: the workers check every enter against
    // the bound's rule (Bound).
    private static bool s_active;
    private static Bound[] s_bounds;
    // --explained-pauses (the alternating children with scopes on): the bound
    // may make enters inert where collections folded control scopes; see Child.
    private static bool s_explainedPauses;
    // With --explained-pauses: the largest share of enters the bound may make
    // inert, so that a run that mostly pauses fails instead of exercising few
    // scopes. One pause is 1,024 of the oracle child's 15 million enters.
    private const double MaxInertShare = 0.01;

    private static volatile bool s_stop;
    private static volatile string s_failure;
    private static Kept[][] s_live;
    private static long[][] s_liveValue;
    private static long s_iterations;
    private static int s_lohMin = 84_976;
    // A large object threshold array every this many iterations (--loh-every).
    private static int s_lohEvery = 16;
    // Closes that had no region, as a share of all closes, above which scopes
    // count as having stopped getting regions.
    private const double MaxNoRegionShare = 0.02;
    private const int SpillsNoRegion = 73;
    private static long s_allocFailures;

    private static void Fail(string what)
    {
        if (s_failure == null)
        {
            s_failure = what;
        }
        s_stop = true;
    }

    private static long C(int id) => (s_counter != null) ? s_counter(id) : 0;

    private static void Bind()
    {
        MethodInfo enter = typeof(GC).GetMethod("_EnterArenaScope", Flags);
        MethodInfo exit = typeof(GC).GetMethod("_ExitArenaScope", Flags);
        MethodInfo counter = typeof(GC).GetMethod("_GetArenaCounter", Flags);
        if ((enter != null) && (exit != null) && (counter != null))
        {
            s_enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
            s_exit = (Action)exit.CreateDelegate(typeof(Action));
            s_counter = (Func<int, long>)counter.CreateDelegate(typeof(Func<int, long>));
        }
    }

    private static Junk Garbage(Random rng, long seed)
    {
        Junk head = null;
        int count = 1 + rng.Next(4);
        for (int i = 0; i < count; i++)
        {
            head = new Junk { Next = head, Value = seed + i, Payload = new byte[16 + rng.Next(48)] };
        }
        return head;
    }

    // A scope whose objects are all dropped before it closes: it resets,
    // unless a GC folded it while it was open (every GC folds every open
    // scope that holds objects). Returns true when it opened and did not
    // reset.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ControlScope(Random rng, long value, Bound bound, int id, long at)
    {
        bool entered = Enter(bound, id, at);
        long v = Churn(rng, value);
        bool reset = entered && Exit(bound, false, at);
        if (v < 0)
        {
            Fail("unreachable");
        }
        return entered && !reset;
    }

    // An enter, checked against the bound's rule: it opens a scope exactly
    // when the rule, applied to this worker's closes so far, says so.
    private static bool Enter(Bound bound, int id, long at)
    {
        bool entered = (s_enter != null) && s_enter();
        if (s_active)
        {
            bool opens = bound.EnterOpens();
            if (entered != opens)
            {
                Fail($"worker {id} iteration {at}: an enter {(entered ? "opened a scope" : "was inert")}, but by the wrong-hint bound's rule it " +
                     $"{(opens ? "opens one" : "is inert")}: {bound.Describe()}; spills for lack of a region (counter 73) {C(SpillsNoRegion)}");
            }
        }
        return entered;
    }

    // An exit; true when the scope was reset. What the product recorded for
    // the bound goes into the worker's model of it.
    private static bool Exit(Bound bound, bool deliberate, long at)
    {
        s_exit();
        bool reset = C(LastCloseReset) == 1;
        string wrong = bound.Closed(reset, deliberate, at, C(-10), C(-11), C(-12));
        if (wrong != null)
        {
            Fail($"iteration {at}: {wrong}");
        }
        return reset;
    }

    // count control scopes, and at least 15 more after any of them that a GC
    // folded: this loop's GCs come every few milliseconds, and two of them
    // catching control scopes next to a deliberate fold put 3 folds in a
    // window of 16 closes (the wrong-hint bound pauses the thread).
    private static void ControlScopes(Random rng, long value, int count, Bound bound, int id, long at)
    {
        int left = count;
        for (int k = 0; left > 0; k++)
        {
            left--;
            if (ControlScope(rng, value + k, bound, id, at))
            {
                left = Math.Max(left, 15);
            }
        }
    }

    // The objects are passed to a method that is not inlined, so the JIT
    // cannot allocate them on the stack: a scope that allocates nothing on
    // the heap closes empty, and an empty close does not count as a reset.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Churn(Random rng, long value)
    {
        Junk junk = Garbage(rng, value);
        Touch(junk);
        return junk.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    private static void Worker(int id, int iters, int phase, long deadline)
    {
        var rng = new Random(7100 + id);
        Bound bound = s_bounds[id];
        Kept[] slice = s_live[id];
        long[] values = s_liveValue[id];
        int full = slice.Length;
        int small = Math.Max(1, full / 16);
        bool shrunk = false;
        try
        {
            for (int i = 0; (i < iters) && !s_stop; i++)
            {
                if ((i % phase) == 0)
                {
                    shrunk = ((i / phase) % 2) == 1;
                    if (shrunk)
                    {
                        for (int k = small; k < full; k++)
                        {
                            if ((slice[k] != null) && !slice[k].Check(values[k]))
                            {
                                Fail($"worker {id}: kept object {k} corrupt at shrink");
                                return;
                            }
                            slice[k] = null;
                        }
                    }
                }
                if (((i & 63) == 0) && (Stopwatch.GetTimestamp() > deadline))
                {
                    break;
                }

                int slot = rng.Next(shrunk ? small : full);
                long value = ((long)id << 40) + i;
                if ((slice[slot] != null) && !slice[slot].Check(values[slot]))
                {
                    Fail($"worker {id}: kept object {slot} corrupt");
                    return;
                }

                if (s_resetOnly)
                {
                    ControlScopes(rng, value, s_controls, bound, id, i);
                    if ((i & 7) == 0)
                    {
                        GC.KeepAlive(new byte[64 + rng.Next(512)]);
                    }
                    Interlocked.Increment(ref s_iterations);
                    continue;
                }

                bool entered = Enter(bound, id, i);
                s_enters[id]++;
                if (entered)
                {
                    s_opened[id]++;
                }
                Junk junk = Garbage(rng, value);
                if ((s_lohEvery > 0) && ((i % s_lohEvery) == 0))
                {
                    // An object at the large object threshold (just below:
                    // a scope object; at or above: the large object heap).
                    byte[] edge = new byte[s_lohMin - 8 + rng.Next(80)];
                    edge[edge.Length - 1] = 1;
                }
                Kept kept = Kept.Make(value);
                // An older array: the store is an escape, and the scope folds.
                slice[slot] = kept;
                values[slot] = value;
                if (junk.Value < 0)
                {
                    Fail("unreachable");
                }
                junk = null;
                if (entered && Exit(bound, true, i))
                {
                    Fail($"worker {id} iteration {i}: a scope that stored its object into an older array was reset");
                    return;
                }
                if (s_alternate)
                {
                    ControlScopes(rng, value, s_controls, bound, id, i);
                }

                // A little ordinary allocation outside scopes.
                if ((i & 7) == 0)
                {
                    GC.KeepAlive(new byte[64 + rng.Next(512)]);
                }
                Interlocked.Increment(ref s_iterations);
            }
        }
        catch (OutOfMemoryException e)
        {
            Interlocked.Increment(ref s_allocFailures);
            Fail($"worker {id}: allocation threw {e.GetType().Name}");
        }
    }

    private static int Child(int threads, int iters, int phase, int seconds, int starvedMs)
    {
        Bind();
        for (int length = 84_900; length < 86_000; length++)
        {
            if (GC.GetGeneration(new byte[length]) == 2)
            {
                s_lohMin = length;
                break;
            }
        }
        bool active = (s_enter != null) && s_enter();
        if (active)
        {
            s_exit();
        }

        s_active = active;
        s_bounds = new Bound[threads];
        for (int t = 0; t < threads; t++)
        {
            s_bounds[t] = new Bound();
        }
        s_enters = new long[threads];
        s_opened = new long[threads];
        long inert0 = C(WrongHintInert);
        s_live = new Kept[threads][];
        s_liveValue = new long[threads][];
        for (int t = 0; t < threads; t++)
        {
            s_live[t] = new Kept[2048];
            s_liveValue[t] = new long[2048];
        }

        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long closes0 = C(ScopesClosed);
        long withRegion0 = C(FoldedExit) + C(FoldedCap) + C(FoldedGc) + C(ResetAtClose);
        long deadline = Stopwatch.GetTimestamp() + (long)seconds * Stopwatch.Frequency;
        var sw = Stopwatch.StartNew();

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int id = t;
            workers[t] = new Thread(() => Worker(id, iters, phase, deadline));
            workers[t].Start();
        }

        // Monitor: peak committed bytes, and stretches of windows in which
        // scopes closed without having had a region.
        long peakCommitted = 0;
        long lastCloses = closes0, lastWithRegion = withRegion0;
        long starvedRun = 0, starvedMax = 0, starvedWindows = 0, windows = 0;
        long noRegionTotal = 0;
        long lastTick = sw.ElapsedMilliseconds;
        while (true)
        {
            bool alive = false;
            foreach (Thread w in workers)
            {
                if (w.Join(0) == false)
                {
                    alive = true;
                    break;
                }
            }
            peakCommitted = Math.Max(peakCommitted, GC.GetGCMemoryInfo().TotalCommittedBytes);
            if (active)
            {
                long closes = C(ScopesClosed);
                long withRegion = C(FoldedExit) + C(FoldedCap) + C(FoldedGc) + C(ResetAtClose);
                long dc = closes - lastCloses;
                long dr = withRegion - lastWithRegion;
                long noRegion = Math.Max(0, dc - dr);
                noRegionTotal += noRegion;
                long now = sw.ElapsedMilliseconds;
                windows++;
                if ((dc >= 16) && (noRegion * 2 > dc))
                {
                    starvedWindows++;
                    starvedRun += now - lastTick;
                    starvedMax = Math.Max(starvedMax, starvedRun);
                }
                else if (dc > 0)
                {
                    starvedRun = 0;
                }
                lastTick = now;
                lastCloses = closes;
                lastWithRegion = withRegion;
            }
            if (!alive)
            {
                break;
            }
            Thread.Sleep(50);
        }

        // GCMemoryInfo describes the last GC: a child whose workers start
        // none (the pure-reset child) would report 0 committed bytes. One gen0
        // GC at the end makes the last sample real.
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        peakCommitted = Math.Max(peakCommitted, GC.GetGCMemoryInfo().TotalCommittedBytes);
        long iterations = Interlocked.Read(ref s_iterations);
        for (int t = 0; (t < threads) && (s_failure == null); t++)
        {
            for (int k = 0; k < s_live[t].Length; k++)
            {
                if ((s_live[t][k] != null) && !s_live[t][k].Check(s_liveValue[t][k]))
                {
                    Fail($"worker {t}: kept object {k} corrupt at the end");
                    break;
                }
            }
        }
        if (active && (starvedMax > starvedMs))
        {
            Fail($"scopes got no region for {starvedMax} ms in a row (limit {starvedMs} ms)");
        }
        long allCloses = C(ScopesClosed) - closes0;
        if (active && (allCloses > 0) && (noRegionTotal > MaxNoRegionShare * allCloses))
        {
            Fail($"{noRegionTotal} of {allCloses} closes had no region (limit {MaxNoRegionShare:P0})");
        }
        long enters = s_enters.Sum(), opened = s_opened.Sum(), inert = C(WrongHintInert) - inert0;
        // The bound against its rule, in every child with scopes on: each
        // worker checked each of its enters (Enter); here the total.
        long ruleEnters = s_bounds.Sum(b => b.Enters), ruleInert = s_bounds.Sum(b => b.Inert), pauses = s_bounds.Sum(b => b.Pauses);
        long controlFolds = s_bounds.Sum(b => b.ControlFolds), deliberateOnly = s_bounds.Sum(b => b.DeliberateOnlyPauses);
        if (active && (s_failure == null) && (inert != ruleInert))
        {
            Fail($"the wrong-hint bound made {inert} enters inert (counter 74); its rule applied to the closes the workers saw gives {ruleInert}");
        }
        // Where every scope folds the pauses are the expected outcome; elsewhere
        // each one is worth a line.
        for (int t = 0; active && (s_alternate || s_resetOnly) && (t < threads); t++)
        {
            Bound b = s_bounds[t];
            for (int k = 0; k < Math.Min(b.Pauses, Bound.Noted); k++)
            {
                int folds = System.Numerics.BitOperations.PopCount(b.NotedHistory[k]);
                int deliberate = System.Numerics.BitOperations.PopCount(b.NotedDeliberate[k]);
                Console.WriteLine($"PAUSE worker {t} iteration {b.NotedAt[k]}: last 16 closes {Convert.ToString(b.NotedHistory[k], 2).PadLeft(16, '0')}: " +
                                  $"{folds} folds, {deliberate} deliberate, {folds - deliberate} control scopes that did not reset");
            }
        }
        if (active && s_alternate && (inert != 0))
        {
            if (!s_explainedPauses)
            {
                Fail($"one fold and {s_controls} resets per iteration, yet the wrong-hint bound made {inert} enters inert");
            }
            // The alternating children with scopes on: every GC folds the
            // control scopes open on every thread, and those folds count for
            // the bound like any other (STRIP-NOTES (g)). The oracle child's
            // large objects start a gen2 GC every few iterations; under
            // server GC fold pacing starts collections back to back. So the
            // bound may pause a worker here, but only as its rule says
            // (checked at every enter and in total above), never on the
            // deliberate folds alone (one per s_controls + 1 closes), and not
            // for much of the run.
            else if (deliberateOnly != 0)
            {
                Fail($"{deliberateOnly} pauses on deliberate folds alone, at one fold per {s_controls + 1} closes");
            }
            else if (ruleInert > MaxInertShare * ruleEnters)
            {
                Fail($"the wrong-hint bound made {ruleInert} of {ruleEnters} enters inert ({pauses} pauses), more than {MaxInertShare:P0}: too few scopes exercised");
            }
        }
        if (active && s_resetOnly && (inert != 0))
        {
            Fail($"every scope resets, yet the wrong-hint bound made {inert} enters inert");
        }
        if (active && !s_alternate && !s_resetOnly)
        {
            if (iterations != (long)threads * iters)
            {
                Fail($"the loop did not finish in {seconds} s ({iterations} of {(long)threads * iters} iterations)");
            }
            if (inert != enters - opened)
            {
                Fail($"{enters - opened} enters did not open a scope, but the wrong-hint bound made {inert} inert");
            }
            for (int t = 0; t < threads; t++)
            {
                // A scope a collection took before its own fold is not recorded (it is not a wrong hint),
                // so the thread opens one more scope for each of those.
                long cycles = (s_enters[t] + WrongHintCycle - 1) / WrongHintCycle;
                long taken = s_bounds[t].CollectionFolds;
                if (s_opened[t] - taken > WrongHintOpens * cycles)
                {
                    Fail($"worker {t} opened {s_opened[t]} scopes in {s_enters[t]} enters, {taken} of them taken by a collection (at most {WrongHintOpens} per {WrongHintCycle} besides those)");
                }
            }
        }
        if (active && (C(SparseLeftOlderMax) > SparseLeftMaxPerHeapGc))
        {
            Fail($"a GC left {C(SparseLeftOlderMax)} sparse folded regions in gen1 or gen2 on one heap (limit {SparseLeftMaxPerHeapGc}); {C(SparseLeftOlder)} in all");
        }

        var info = GC.GetGCMemoryInfo();
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "STAT active={0} server={1} iters={2} ms={3} gc0={4} gc1={5} gc2={6} peakCommittedMB={7} " +
            "closes={8} noRegion={9} starvedWindows={10}/{11} starvedMaxMs={12} heaps={13} allocFailures={14} spillsNoRegion(c73)={15} " +
            "sparseFolds(c78)={16} sparseCompactions(c79)={17} sparseLeftOlder(c80)={18} sparseLeftMax(c81)={19} " +
            "mix={20} enters={21} opened={22} wrongHintInert(c74)={23} foldedExit(c6)={24} foldedGc(c8)={25} resets(c32)={26} controls={27} " +
            "peakResidentMB={28} regionsKept(c82)={29} datas={30} allEnters={31} ruleInert={32} pauses={33} controlFolds={34}",
            active ? 1 : 0, System.Runtime.GCSettings.IsServerGC ? 1 : 0, iterations, sw.ElapsedMilliseconds,
            GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2,
            peakCommitted >> 20, C(ScopesClosed) - closes0, noRegionTotal, starvedWindows, windows, starvedMax,
            Environment.ProcessorCount, Interlocked.Read(ref s_allocFailures), C(SpillsNoRegion),
            C(SparseFolds), C(SparseFoldCompactions), C(SparseLeftOlder), C(SparseLeftOlderMax),
            s_alternate ? "alt" : (s_resetOnly ? "reset" : "all"), enters, opened, inert, C(FoldedExit), C(FoldedGc), C(ResetAtClose),
            (s_alternate || s_resetOnly) ? s_controls : 0, PeakResidentMB(), C(RegionsKept),
            Environment.GetEnvironmentVariable("DOTNET_GCDynamicAdaptationMode") == "0" ? 0 : 1,
            ruleEnters, ruleInert, pauses, controlFolds));
        GC.KeepAlive(info);

        if (s_failure != null)
        {
            Console.WriteLine("FAIL: " + s_failure);
            return 1;
        }
        return 100;
    }

    private static (int exit, string output) RunChild(string args, IDictionary<string, string> env, int timeoutMs)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, "\"" + typeof(Program).Assembly.Location + "\" " + args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var kv in env)
        {
            if (kv.Value == null)
            {
                psi.Environment.Remove(kv.Key);
            }
            else
            {
                psi.Environment[kv.Key] = kv.Value;
            }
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

    private static Dictionary<string, long> ParseStat(string output)
    {
        var d = new Dictionary<string, long>();
        foreach (string line in output.Split('\n'))
        {
            if (!line.StartsWith("STAT ", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (string part in line.Substring(5).Trim().Split(' '))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                string value = part.Substring(eq + 1);
                int slash = value.IndexOf('/');
                if (slash > 0)
                {
                    value = value.Substring(0, slash);
                }
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                {
                    d[part.Substring(0, eq)] = v;
                }
            }
        }
        return d;
    }

    private static int Main(string[] args)
    {
        int seconds = 20, threads = 16, iters = 30000, phase = 2000, starvedMs = 1000;
        bool child = false;
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if ((a == "--child")) { child = true; }
            else if ((a == "--seconds") && (i + 1 < args.Length)) { seconds = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--threads") && (i + 1 < args.Length)) { threads = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--iters") && (i + 1 < args.Length)) { iters = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--phase") && (i + 1 < args.Length)) { phase = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--starved-ms") && (i + 1 < args.Length)) { starvedMs = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--only") && (i + 1 < args.Length)) { only = args[++i]; }
            else if ((a == "--loh-every") && (i + 1 < args.Length)) { s_lohEvery = Math.Max(0, int.Parse(args[++i], CultureInfo.InvariantCulture)); }
            else if ((a == "--mix") && (i + 1 < args.Length)) { string m = args[++i]; s_alternate = (m == "alt"); s_resetOnly = (m == "reset"); }
            else if ((a == "--controls") && (i + 1 < args.Length)) { s_controls = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if (a == "--explained-pauses") { s_explainedPauses = true; }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + a);
                return 1;
            }
        }

        if (child)
        {
            return Child(threads, iters, phase, seconds, starvedMs);
        }

        string childArgs = string.Format(CultureInfo.InvariantCulture,
            "--child --seconds {0} --threads {1} --iters {2} --phase {3} --starved-ms {4}", seconds, threads, iters, phase, starvedMs);
        string[] arenaVars =
        {
            "DOTNET_GCArenaScopes", "DOTNET_GCArenaVerifyClose", "DOTNET_GCArenaPoisonReset",
        };
        int result = 100;
        // Server GC with DATAS on (the default) and off: the regions kept for
        // scopes (compute_basic_region_budgets) must stay within the memory
        // bound in both.
        foreach (string gc in new[] { "svr", "svr-nodatas", "wks" })
        {
            if ((only != null) && (only != gc))
            {
                continue;
            }

            bool server = gc.StartsWith("svr", StringComparison.Ordinal);
            // One child. on: 2 scopes on with the oracle (correctness only),
            // 1 scopes on, 0 scopes off.
            Dictionary<string, long> Run(string mix, int on, int run)
            {
                var env = new Dictionary<string, string>
                {
                    ["DOTNET_gcServer"] = server ? "1" : "0",
                    ["DOTNET_gcConcurrent"] = "0",
                    ["DOTNET_GCDynamicAdaptationMode"] = (gc == "svr-nodatas") ? "0" : null,
                    // The same hard limit on every machine: under server GC a
                    // large object allocation that has to retry gives up after
                    // a few retries only when there is a hard limit (set by
                    // default when physical memory is restricted, as in a
                    // container), and oracle suspensions caused such retries.
                    ["DOTNET_GCHeapHardLimit"] = HardLimitHex,
                };
                if (on >= 1)
                {
                    env["DOTNET_GCArenaScopes"] = "1";
                    env["DOTNET_GCArenaVerifyClose"] = (on == 2) ? "1" : "0";
                }
                else
                {
                    foreach (string v in arenaVars)
                    {
                        env[v] = null;
                    }
                }
                // Only the oracle child allocates at the threshold: its
                // suspensions are what made large object allocations retry.
                // Elsewhere large objects would start gen2 GCs that give the
                // folded regions back and hide a fold that charges too little.
                // The oracle child's large objects start a gen2 GC every few
                // iterations (about 5,800 in a run), and each folds whatever
                // control scope is open: one fold per 64 closes there
                // (measured, Release: at one per 16 it paused 3 times a run,
                // at one per 32 once in 3 runs, at one per 64 not in 3 runs).
                // The other alternating children (scopes on, and their
                // scopes-off baselines, which must do the same work): one fold
                // per 32 closes. Under server GC a thread's fold pacing request
                // can start a GC right after another ends, and two GCs in a row
                // each caught one of the two control scopes after a deliberate
                // fold: 3 folds in 16 closes, about once in 6 runs at one per
                // 16 (traced at 35659b8a19b).
                // At one per 64 the oracle child still paused a worker in 2 of
                // 11 Release runs (f5a723a910b, workstation GC), and at one per
                // 32 both server alternating children were paused in one run
                // of three (9cac76d7bbd). The mixes stay; the check of every
                // alternating scopes-on child is exact instead
                // (--explained-pauses, see Child).
                // The oracle child's real limit is not --seconds: its workers check the deadline once
                // every 64 iterations (Worker), and with the oracle an iteration takes about half a
                // second in Checked, so each worker runs exactly 64 iterations (1,024 in all) in about
                // 36 to 45 s (final campaign, 8877dae3d02). The (seconds + 120) s child timeout covers it.
                string controls = (mix == "alt") ? ((on == 2) ? " --controls 63" : " --controls 31") + ((on >= 1) ? " --explained-pauses" : "") : "";
                string args1 = childArgs + $" --mix {mix}" + controls + ((on == 2) ? " --loh-every 2" : " --loh-every 0");
                var (exit, output) = RunChild(args1, env, (seconds + 120) * 1000);
                string label = $"{gc} {mix} scopes-{(on == 2 ? "on-oracle" : (on == 1 ? "on" : "off"))}" + ((on == 0) ? $" #{run}" : "");
                foreach (string line in output.Split('\n'))
                {
                    if (line.StartsWith("STAT ", StringComparison.Ordinal) || line.StartsWith("FAIL", StringComparison.Ordinal) ||
                        line.StartsWith("PAUSE ", StringComparison.Ordinal))
                    {
                        Console.WriteLine($"  {label}: {line.Trim()}");
                    }
                }
                if (exit != 100)
                {
                    Console.WriteLine($"FAIL: {label}: child exit {exit}");
                    string tail = output.Length > 2000 ? output.Substring(output.Length - 2000) : output;
                    Console.WriteLine(tail);
                    result = 1;
                }
                Dictionary<string, long> stat = ParseStat(output);
                if (!stat.ContainsKey("iters") || (stat["iters"] == 0))
                {
                    Console.WriteLine($"FAIL: {label}: no iterations");
                    result = 1;
                    return null;
                }
                if ((on >= 1) && (stat.GetValueOrDefault("active") != 1))
                {
                    Console.WriteLine($"FAIL: {label}: scopes did not enter with scopes on (an inert run proves nothing)");
                    result = 1;
                    return null;
                }
                return stat;
            }

            // The scopes-off baseline: the median of three runs, so that one
            // unusual run can neither fail nor pass the test.
            Dictionary<string, long>[] Off(string mix) => new[] { Run(mix, 0, 1), Run(mix, 0, 2), Run(mix, 0, 3) };
            static double Median(IEnumerable<double> values)
            {
                double[] v = values.OrderBy(x => x).ToArray();
                return v[v.Length / 2];
            }

            // Peak committed and peak resident against the median of the
            // scopes-off runs: at most factor x off + slack MB.
            void CheckMemory(string what, Dictionary<string, long> on, Dictionary<string, long>[] offs, double factor, long slack)
            {
                foreach (string key in new[] { "peakCommittedMB", "peakResidentMB" })
                {
                    long valueOn = on.GetValueOrDefault(key, -1);
                    if (valueOn < 0)
                    {
                        continue;
                    }
                    double valueOff = Median(offs.Select(x => (double)x.GetValueOrDefault(key, 0)));
                    double limit = (factor * valueOff) + slack;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{0} {1}: {2} on={3} off(median)={4} (limit {5:F0})", gc, what, key, valueOn, valueOff, limit));
                    if (valueOn > limit)
                    {
                        Console.WriteLine($"FAIL: {gc} {what}: {key} {valueOn} with scopes on, more than {factor} x scopes off + {slack} MB");
                        result = 1;
                    }
                }
            }

            // 1. Fold mechanics at the worst mix the product sustains (one
            // fold, one reset): fold charging, the rule of folding (sparse
            // folded regions compact) and the memory bound. The oracle child
            // checks correctness only.
            Run("alt", 2, 0);
            Dictionary<string, long> altOn = Run("alt", 1, 0);
            Dictionary<string, long>[] altOff = Off("alt");
            if ((altOn != null) && altOff.All(x => x != null))
            {
                long gcsOn = altOn["gc0"];
                // gen0 GCs per iteration of the scopes-off runs, scaled to
                // the scopes-on run's iterations.
                double gcsOffScaled = Median(altOff.Select(x => x["gc0"] * (double)altOn["iters"] / x["iters"]));
                double gcLimit = (GcFactor * gcsOffScaled) + GcSlack;
                long memOn = altOn["peakCommittedMB"];
                double memOff = Median(altOff.Select(x => (double)x["peakCommittedMB"]));
                double memFactor = server ? MemFactorServer : MemFactor;
                long memSlack = server ? MemSlackServerMB : MemSlackMB;
                double memLimit = (memFactor * memOff) + memSlack;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0} alt: GCs on={1} off(median, scaled)={2:F1} (limit {3:F1}); peak committed MB on={4} off(median)={5} (limit {6:F0})",
                    gc, gcsOn, gcsOffScaled, gcLimit, memOn, memOff, memLimit));
                if (gcsOn > gcLimit)
                {
                    Console.WriteLine($"FAIL: {gc} alt: {gcsOn} GCs with scopes on, more than {GcFactor} x scopes off + {GcSlack}");
                    result = 1;
                }
                CheckMemory("alt", altOn, altOff, memFactor, memSlack);
            }

            // 2. The wrong hint: every scope folds. The child checks the pause
            // itself (at most 3 scopes per 1,027 enters per thread, counter 74
            // = every enter that did not open, the whole loop done); here the
            // cost against the same loop without scopes.
            Dictionary<string, long> allOn = Run("all", 1, 0);
            Dictionary<string, long>[] allOff = Off("all");
            if ((allOn != null) && allOff.All(x => x != null))
            {
                double gcsOff = Median(allOff.Select(x => (double)x["gc0"]));
                double msOff = Median(allOff.Select(x => (double)x["ms"]));
                double memOff = Median(allOff.Select(x => (double)x["peakCommittedMB"]));
                double gcLimit = (WrongHintFactor * gcsOff) + WrongHintGcSlack;
                double msLimit = (WrongHintFactor * msOff) + WrongHintMsSlack;
                double memLimit = (WrongHintFactor * memOff) + WrongHintMemSlackMB;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0} all (wrong hint): GCs on={1} off(median)={2} (limit {3:F0}); ms on={4} off(median)={5} (limit {6:F0}); " +
                    "peak committed MB on={7} off(median)={8} (limit {9:F0}); opened {10} of {11} enters, inert (c74) {12}",
                    gc, allOn["gc0"], gcsOff, gcLimit, allOn["ms"], msOff, msLimit, allOn["peakCommittedMB"], memOff, memLimit,
                    allOn.GetValueOrDefault("opened"), allOn.GetValueOrDefault("enters"), allOn.GetValueOrDefault("wrongHintInert(c74)")));
                if (allOn["gc0"] > gcLimit)
                {
                    Console.WriteLine($"FAIL: {gc} all: {allOn["gc0"]} gen0 GCs, more than {WrongHintFactor} x scopes off + {WrongHintGcSlack}");
                    result = 1;
                }
                if (allOn["ms"] > msLimit)
                {
                    Console.WriteLine($"FAIL: {gc} all: {allOn["ms"]} ms, more than {WrongHintFactor} x scopes off + {WrongHintMsSlack} ms");
                    result = 1;
                }
                CheckMemory("all", allOn, allOff, WrongHintFactor, WrongHintMemSlackMB);
                if (allOn.GetValueOrDefault("wrongHintInert(c74)") == 0)
                {
                    Console.WriteLine($"FAIL: {gc} all: every scope folds and the wrong-hint bound made no enter inert");
                    result = 1;
                }
            }

            // 3. Every scope resets: memory only (the regions kept committed
            // for scopes under server GC must not grow the process).
            Dictionary<string, long> resetOn = Run("reset", 1, 0);
            Dictionary<string, long>[] resetOff = Off("reset");
            if ((resetOn != null) && resetOff.All(x => x != null))
            {
                CheckMemory("reset", resetOn, resetOff, server ? MemFactorServer : MemFactor, server ? MemSlackServerMB : MemSlackMB);
            }
        }

        Console.WriteLine(result == 100 ? "PASS" : "FAIL");
        return result;
    }
}
