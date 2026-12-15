// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena safe reset close check test (experimental GC prototype).
//
// With DOTNET_GCArenaScopes=1 every close of a scope first checks the
// closing thread's own roots (stack frames and registers, explicit frames,
// exceptions in flight, thread statics) for references into the scope. A
// scope with none is reset and reused (counter 32); a scope with one is folded
// into gen0 instead (counter 47), so the reference stays valid. Counters:
// 47 closes the check folded, 48 closes with a conservative stack hit, 49 of
// those cleared by the precise walk (reset), 50 closes folded by a root outside
// the stack frames, 52 misses found by the oracle (DOTNET_GCArenaVerifyClose).
// The check runs on every close that can reset (the per-site back-off that
// skipped it is gone). A thread more than 2 of whose last 16 closes folded stops opening them
// for a while (the GC's wrong-hint bound, counter 74): the sub-tests whose
// scopes fold pair them with clean scopes that reset, and the test fails if
// any enter was made inert by that bound.
//
// The site-* sub-tests stress the precise walk at one exit call site: it is always the
// same (GC._ExitArenaScope), reached from openers with different frame shapes
// (optimized, unoptimized, recursion depths), from many threads, while the
// openers tier up, with a scope reference smeared over the stack where the
// exit frame's never-written words lie, and with scope objects that stay live
// across the exit in the opener (a stack slot, a callee-saved register the
// exit frame saves, an out parameter): those must fold even when the walk
// cleared hits at the same site just before.
//
// scan-lanes holds the conservative scan to every lane of its step: a
// reference into the scope at any of the 32 words of a window in the opener's
// frame must be found (the precise walk keeps it and the scope folds), and a
// close whose window holds only references to objects outside the scope must
// reset. The window's 32 slots cover every lane of the eight-word step whoever
// its start is aligned to, and each fold is followed by 15 resets so the
// wrong-hint bound does not pause the thread.
//
// Each sub-test runs on its own thread, so its wrong-hint history starts
// empty. Scope bodies are [MethodImpl(MethodImplOptions.NoInlining)] methods
// that are JIT-compiled outside any scope first; nothing here stores a scope
// object into the heap or a handle (that is escape tracking, not this check).
// Without DOTNET_GCArenaScopes=1 the test prints SKIP.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class Node
{
    public long Value;
    public Node Next;
    public byte[] Data;
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal sealed class ScopeException : Exception
{
    public long Value;
    public Node Payload;
    public ScopeException(long value, Node payload) : base("scope exception") { Value = value; Payload = payload; }
}

// Thread statics whose TLS indices are handed out (on the main thread) after
// everything the runtime touched at startup, so a new thread's first access to
// the last one grows its thread statics array.
internal static class TS00 { [ThreadStatic] public static Node Value; }
internal static class TS01 { [ThreadStatic] public static Node Value; }
internal static class TS02 { [ThreadStatic] public static Node Value; }
internal static class TS03 { [ThreadStatic] public static Node Value; }
internal static class TS04 { [ThreadStatic] public static Node Value; }
internal static class TS05 { [ThreadStatic] public static Node Value; }
internal static class TS06 { [ThreadStatic] public static Node Value; }
internal static class TS07 { [ThreadStatic] public static Node Value; }
internal static class TS08 { [ThreadStatic] public static Node Value; }
internal static class TS09 { [ThreadStatic] public static Node Value; }
internal static class TS10 { [ThreadStatic] public static Node Value; }
internal static class TS11 { [ThreadStatic] public static Node Value; }
internal static class TS12 { [ThreadStatic] public static Node Value; }
internal static class TS13 { [ThreadStatic] public static Node Value; }
internal static class TS14 { [ThreadStatic] public static Node Value; }
internal static class TS15 { [ThreadStatic] public static Node Value; }
internal static class TS16 { [ThreadStatic] public static Node Value; }
internal static class TS17 { [ThreadStatic] public static Node Value; }
internal static class TS18 { [ThreadStatic] public static Node Value; }
internal static class TS19 { [ThreadStatic] public static Node Value; }
internal static class TSLast { [ThreadStatic] public static Node Value; }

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
    // A worker thread of a multi-thread sub-test has a Bound here (WithBound), by its managed thread id:
    // its enters and closes go through the bound's rule. Not a thread static of this class: the first
    // access to one on a thread makes the runtime allocate storage, and the threadstatic sub-test is about
    // exactly that happening inside a scope. Every other thread finds null and does nothing more.
    private static readonly Bound[] s_boundOfThread = new Bound[4096];
    private static readonly List<Bound> s_bounds = new List<Bound>();
    private static long s_explainedInertTotal;

    // The enter, noted for the bound's rule. The lookup comes before the enter, so nothing it touches is
    // touched for the first time inside the scope. Inlined: the frame that opens the scope stays the
    // caller's.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Enter()
    {
        Bound bound = s_boundOfThread[Environment.CurrentManagedThreadId & 4095];
        long allocated = (bound != null) ? GC.GetAllocatedBytesForCurrentThread() : 0;
        bool entered = s_enter();
        if (bound != null)
        {
            bound.Enter(entered, C(-9), allocated);
        }
        return entered;
    }

    // After an exit (the exit call itself stays in the frame under test): what the close did.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Closed()
    {
        Bound bound = s_boundOfThread[Environment.CurrentManagedThreadId & 4095];
        if (bound != null)
        {
            bound.Close(C(LastCloseReset) == 1, GC.GetAllocatedBytesForCurrentThread(), C(-10), C(-11), C(-12));
        }
    }

    private static void WithBound(Action body)
    {
        // Where no scope can open (the feature off, conservative GC) there is no bound to check.
        if (C(-2) == 0)
        {
            body();
            return;
        }
        var bound = new Bound();
        bound.Start(C(-10), C(-11), C(-12));
        int slot = Environment.CurrentManagedThreadId & 4095;
        s_boundOfThread[slot] = bound;
        try
        {
            body();
        }
        finally
        {
            s_boundOfThread[slot] = null;
            lock (s_bounds)
            {
                s_bounds.Add(bound);
            }
        }
    }

    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private const int OpenOnContext = 0;
    private const int ScopesClosed = 2;
    private const int RegionsResetAtClose = 32;
    private const int EscapedCloses = 42;
    private const int CheckFolds = 47;
    private const int StackHits = 48;
    private const int StackCleared = 49;
    private const int RootFolds = 50;
    private const int WrongHintInert = 74;
    private const int Misses = 52;

    private static bool s_verify;
    private static string s_test = "";

    private static long C(int id) => s_getCounter(id);

    // --stress (GC stress, JIT stress, tiering modes): a GC inside a scope may
    // spill it, and the JIT may keep more stack slots alive, so a clean close
    // may fold and a keeping close may fold by another route than the check.
    // Under --stress every "must reset" expectation (and the exact counts of
    // which check folded) is relaxed; a close that keeps a reference must
    // still never be reset, and every data check stays.
    private static bool s_stress;
    // --div <n>: divides the long loop counts (stress runs).
    private static int s_div = 1;

    private static int Scale(int n) => Math.Max(1, n / s_div);

    private static void CheckReset(bool condition, string what)
    {
        if (!s_stress)
        {
            Check(condition, what);
        }
    }

    // A close that kept a reference must fold: under --stress only "not reset".
    private static void CheckFold(bool condition, bool notReset, string what)
    {
        Check(s_stress ? notReset : condition, what);
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    private static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
            }
            else if (args[i] == "--stress")
            {
                s_stress = true;
            }
            else if (args[i] == "--div" && i + 1 < args.Length)
            {
                s_div = Math.Max(1, int.Parse(args[++i]));
            }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        bool active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0" &&
            Environment.GetEnvironmentVariable("DOTNET_gcConcurrent") == "0";
        bool safeReset = active;
        if (!safeReset)
        {
            Console.WriteLine("SKIP: needs DOTNET_GCArenaScopes=1 (non-concurrent)");
            return 100;
        }
        string verifyText = Environment.GetEnvironmentVariable("DOTNET_GCArenaVerifyClose");
        // The oracle exists only in Checked and Debug runtimes (counter id -6).
        s_verify = (verifyText == "1" || verifyText == "2") && (C(-6) != 0);

        (string Name, Action Body)[] tests =
        {
            ("clean", TestClean),
            ("keepalive", TestKeepAlive),
            ("out-param", TestOutParam),
            ("threadstatic", TestThreadStatic),
            ("exception", TestException),
            ("opener-noopt", TestOpenerNoOpt),
            ("opener-aggopt", TestOpenerAggOpt),
            ("every-close-checked", TestEveryCloseChecked),
            ("scan-lanes", TestScanLanes),
            ("threads", TestThreads),
            ("site-cache", TestSiteCache),
            ("site-threads", TestSiteThreads),
            ("site-threads-trace", TestSiteThreadsTrace),
            ("site-tier", TestSiteTier),
        };

        int run = 0;
        try
        {
            s_test = "warmup";
            Warmup();

            foreach ((string name, Action body) in tests)
            {
                if ((only != null) && (name != only))
                {
                    continue;
                }

                s_test = name;
                long inertBefore = C(WrongHintInert);
                s_bounds.Clear();
                RunOnThread(body);
                // The multi-thread sub-tests' workers keep the bound's rule themselves (WithBound):
                // collections fold the scopes open on every thread, and a keeping close with two such
                // folds in one window of 16 closes pauses a worker now and then (once in 10 runs of
                // site-threads on 520b9e196e1). There the bound must do exactly what its rule says, for
                // at most 1 % of the enters. Everywhere else no enter may be made inert.
                long ruleEnters = 0, ruleInert = 0, rulePauses = 0;
                string ruleFailure = null;
                foreach (Bound b in s_bounds)
                {
                    ruleEnters += b.Enters;
                    ruleInert += b.Inert;
                    rulePauses += b.Pauses;
                    ruleFailure ??= b.Failure;
                }
                Check(ruleFailure == null, ruleFailure);
                if (s_stress)
                {
                    // --stress (GC stress): a collection can run at any instruction and every collection
                    // folds the open scope if it holds objects, so the bound pauses threads as a matter of
                    // course and how many enters it makes inert says nothing. Reported, not limited; the
                    // workers that keep the rule still require every enter to be as the rule says.
                    if (C(WrongHintInert) != inertBefore)
                    {
                        Console.WriteLine($"  {name}: STRESS: the wrong-hint bound made {C(WrongHintInert) - inertBefore} enters inert (counter 74) in this sub-test" +
                                          ((s_bounds.Count == 0) ? "" : $"; the workers' rule gives {ruleInert} of {ruleEnters} enters"));
                    }
                    s_explainedInertTotal += ruleInert;
                    run++;
                    continue;
                }
                Check(C(WrongHintInert) - inertBefore == ruleInert,
                    $"the wrong-hint bound made {C(WrongHintInert) - inertBefore} enters inert (counter 74) in this sub-test; " +
                    ((s_bounds.Count == 0) ? "none may be" : $"its rule applied to the closes the workers saw gives {ruleInert}"));
                // One pause (1,024 enters) is always allowed: the smaller sub-tests make about 10,000 enters,
                // so a single explained pause is already 10 % of them (seen once: 'threads', 1,024 of 10,130).
                Check(ruleInert <= Math.Max(ruleEnters / 100, 1024),
                    $"the wrong-hint bound made {ruleInert} of {ruleEnters} enters inert, more than 1 % and more than one pause: too few scopes exercised");
                if (rulePauses != 0)
                {
                    Console.WriteLine($"  {name}: the wrong-hint bound paused workers {rulePauses} times ({ruleInert} of {ruleEnters} enters inert), as its rule says");
                }
                s_explainedInertTotal += ruleInert;
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);

            s_test = "misses";
            Check(C(Misses) == 0, $"counter 52 (misses) is {C(Misses)}");

            s_test = "wrong-hint";
            if (s_stress)
            {
                Console.WriteLine($"STRESS: counter 74 (enters the wrong-hint bound made inert) {C(WrongHintInert)}, {s_explainedInertTotal} of them in the multi-thread sub-tests as the workers' rule says; " +
                                  $"counter 85 (inert by a background GC) {C(85)}, scopes opened (1) {C(1)}, reset (32) {C(32)}, folded by a GC (8) {C(8)}, misses (52) {C(Misses)}");
            }
            Check(s_stress || (C(WrongHintInert) == s_explainedInertTotal),
                $"the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74), {s_explainedInertTotal} of them as its rule says in the multi-thread sub-tests");
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            return 1;
        }

        long closes = C(ScopesClosed);
        Console.WriteLine($"counters: closes={closes} reset={C(RegionsResetAtClose)} checkFolds={C(CheckFolds)} stackHits={C(StackHits)} cleared={C(StackCleared)} rootFolds={C(RootFolds)} misses={C(Misses)} wrongHintInert={C(WrongHintInert)}");
        Console.WriteLine("PASS tests=" + run);
        return 100;
    }

    private static void RunOnThread(Action body)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Check(C(OpenOnContext) == 0, "a scope was open before the test started");
                body();
                Check(C(OpenOnContext) == 0, "a scope was left open by the test");
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        thread.Start();
        thread.Join();
        if (failure is TestFailure tf)
        {
            throw tf;
        }
        if (failure != null)
        {
            throw new TestFailure(failure.ToString());
        }
    }

    private struct Snapshot
    {
        // Escaped: closes folded because escape tracking recorded an escape
        // (counter 42; the close check does not run for them).
        public long Reset, Folds, Hits, Cleared, Roots, Escaped;

        public static Snapshot Take() => new Snapshot
        {
            Reset = C(RegionsResetAtClose),
            Folds = C(CheckFolds),
            Hits = C(StackHits),
            Cleared = C(StackCleared),
            Roots = C(RootFolds),
            Escaped = C(EscapedCloses),
        };

        public Snapshot Since(Snapshot before) => new Snapshot
        {
            Reset = Reset - before.Reset,
            Folds = Folds - before.Folds,
            Hits = Hits - before.Hits,
            Cleared = Cleared - before.Cleared,
            Roots = Roots - before.Roots,
            Escaped = Escaped - before.Escaped,
        };

        public override string ToString() =>
            $"reset={Reset} folds={Folds} stackHits={Hits} cleared={Cleared} rootFolds={Roots} escaped={Escaped}";
    }

    // ---------------------------------------------------------------------
    // Scope bodies.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node MakeChain(long seed, int length)
    {
        Node head = null;
        for (int i = length - 1; i >= 0; i--)
        {
            var data = new byte[64];
            for (int j = 0; j < data.Length; j++)
            {
                data[j] = (byte)(seed + i + j);
            }
            head = new Node { Value = seed + i, Next = head, Data = data };
        }
        return head;
    }

    private static bool ChainIntact(Node head, long seed, int length)
    {
        Node n = head;
        for (int i = 0; i < length; i++)
        {
            if ((n == null) || (n.Value != seed + i) || (n.Data == null) || (n.Data.Length != 64))
            {
                return false;
            }
            for (int j = 0; j < n.Data.Length; j++)
            {
                if (n.Data[j] != (byte)(seed + i + j))
                {
                    return false;
                }
            }
            n = n.Next;
        }
        return n == null;
    }

    // A scope that keeps nothing: allocates a graph and returns a checksum.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Graph(long seed, int count)
    {
        long sum = 0;
        Node prev = null;
        for (int i = 0; i < count; i++)
        {
            var n = new Node { Value = seed * 31 + i, Next = prev, Data = new byte[48] };
            n.Data[i % 48] = (byte)i;
            sum += n.Value + n.Data[i % 48];
            prev = ((i & 7) == 0) ? null : n;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long CleanScope(long seed, int count)
    {
        bool entered = Enter();
        long sum = Graph(seed, count);
        if (entered)
        {
            s_exit(); Closed();
        }
        return sum;
    }

    // Overwrites recycled scope memory and collects, so a scope object that was
    // wrongly reset would be corrupted or freed.
    private static void Churn(long seed)
    {
        for (int i = 0; i < Scale(50); i++)
        {
            CleanScope(seed + i, 400);
        }
        GC.Collect();
        GC.Collect();
        for (int i = 0; i < Scale(10); i++)
        {
            CleanScope(seed + 100 + i, 400);
        }
    }

    private static void Warmup()
    {
        Check(Graph(1, 64) == Graph(1, 64), "warmup graph");
        Check(ChainIntact(MakeChain(3, 4), 3, 4), "warmup chain");
        CleanScope(1, 16);
        // The keeping openers fold; seven clean scopes after each keep at most
        // 2 of any 16 closes on this thread folding (the wrong-hint bound).
        KeepOpener(5, 2);
        WarmCleans();
        _ = KeepAliveOpener(5);
        WarmCleans();
        OutOpener(5, out Node unused);
        GC.KeepAlive(unused);
        WarmCleans();
        _ = NoOptOpener(5);
        WarmCleans();
        _ = AggOptOpener(5);
        try { _ = ThrowOpener(5, false); } catch (ScopeException) { }
        WarmCleans();
        SiteWarmup();
        // A thread that does what every sub-test thread does before its body,
        // so the thread statics a new thread touches get their indices first.
        RunOnThread(() => { CleanScope(7, 100); _ = Snapshot.Take().Since(Snapshot.Take()).ToString(); });
        // Hand out the thread static indices, in order, on this thread.
        TS00.Value = null; TS01.Value = null; TS02.Value = null; TS03.Value = null; TS04.Value = null;
        TS05.Value = null; TS06.Value = null; TS07.Value = null; TS08.Value = null; TS09.Value = null;
        TS10.Value = null; TS11.Value = null; TS12.Value = null; TS13.Value = null; TS14.Value = null;
        TS15.Value = null; TS16.Value = null; TS17.Value = null; TS18.Value = null; TS19.Value = null;
        TSLast.Value = null;
        _ = C(OpenOnContext);
        GC.Collect();
    }

    // ---------------------------------------------------------------------
    // Sub-tests.

    private static void TestClean()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        long expected = Graph(9, 300);
        for (int i = 0; i < 20; i++)
        {
            Check(CleanScope(9, 300) == expected, "clean scope result");
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  clean: {d}");
        CheckReset(d.Reset == 20, $"20 clean scopes reset {d.Reset} times (counter 32); {d}");
        CheckReset(d.Folds == 0, $"clean scopes were folded by the check; {d}");
    }

    // The scope object is returned, so it is live in the opener across the exit.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node KeepOpener(long seed, int length)
    {
        bool entered = Enter();
        Node kept = MakeChain(seed, length);
        if (entered)
        {
            s_exit(); Closed();
        }
        return kept;
    }

    // GC.KeepAlive after the exit.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long KeepAliveOpener(long seed)
    {
        bool entered = Enter();
        Node kept = MakeChain(seed, 3);
        if (entered)
        {
            s_exit(); Closed();
        }
        // Scopes and a collection while the object is only on this frame.
        Churn(seed + 1000);
        bool intact = ChainIntact(kept, seed, 3);
        GC.KeepAlive(kept);
        return intact ? 1 : 0;
    }

    private static void TestKeepAlive()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        long intact = KeepAliveOpener(21);
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  keepalive: {d}");
        Check(intact == 1, "the kept scope object was corrupted after later scopes and a GC");
        // d includes the churn's clean scopes: under --stress only the data check above.
        CheckReset(d.Folds >= 1 && d.Hits >= 1, $"the scope with a live object was not folded by a stack hit; {d}");

        before = Snapshot.Take();
        Node kept = KeepOpener(31, 4);
        var d2 = Snapshot.Take().Since(before);
        Churn(3100);
        Check(ChainIntact(kept, 31, 4), "the returned scope object was corrupted after later scopes and a GC");
        CheckFold(d2.Folds == 1 && d2.Reset == 0, d2.Reset == 0, $"returning a scope object did not fold; {d2}");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void OutOpener(long seed, out Node result)
    {
        bool entered = Enter();
        result = MakeChain(seed, 3);
        if (entered)
        {
            s_exit(); Closed();
        }
    }

    private static void TestOutParam()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        OutOpener(41, out Node kept);
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  out-param: {d}");
        CheckFold(d.Folds == 1 && d.Reset == 0 && d.Hits == 1, d.Reset == 0, $"an object passed out through an out parameter did not fold by a stack hit; {d}");
        Churn(4100);
        Check(ChainIntact(kept, 41, 3), "the out object was corrupted after later scopes and a GC");
    }

    // First thread static access of this thread to TSLast, inside the scope:
    // the thread statics array grows inside the scope and the runtime keeps it
    // in a native root without a write barrier.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ThreadStaticOpener(long seed)
    {
        bool entered = Enter();
        StoreThreadStatic(seed);
        if (entered)
        {
            s_exit(); Closed();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void StoreThreadStatic(long seed)
    {
        TSLast.Value = MakeChain(seed, 3);
    }

    private static void TestThreadStatic()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        ThreadStaticOpener(51);
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  threadstatic: {d}");
        // On x64 the new thread's thread statics array is small when this scope
        // opens, so the first access to TSLast grows it inside the scope: the
        // new array is in the scope and the close check folds by that root.
        // On arm64 the runtime's first thread-static access on a new thread
        // asks for an index whose allocation (index + 8) already covers TSLast,
        // so no growth happens in the scope: the array stays in gen0 and the
        // store of a scope object into it is a genuine escape, recorded by the
        // write barrier (fold by escape, Escaped == 1, object intact). Both are
        // correct folds; the expectation is gated per target. The safety
        // checks (no reset, the chain intact after churn and a GC) are shared.
        bool arm64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        bool folded = arm64
            ? (d.Escaped == 1 && d.Folds == 0 && d.Roots == 0)
            : (d.Folds == 1 && d.Roots == 1);
        CheckFold(folded && d.Reset == 0, d.Reset == 0,
            arm64 ? $"the thread static store did not fold by an escape; {d}" : $"the first thread static store in a scope did not fold by a root; {d}");
        Churn(5100);
        Check(ChainIntact(TSLast.Value, 51, 3), "the thread static object was corrupted after later scopes and a GC");
        TSLast.Value = null;
    }

    // The exception is allocated in the scope and in flight while the finally
    // closes the scope.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ThrowOpener(long seed, bool scoped)
    {
        bool entered = scoped && Enter();
        try
        {
            Throw(seed);
            return 0;
        }
        finally
        {
            if (entered)
            {
                s_exit(); Closed();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(long seed)
    {
        throw new ScopeException(seed, MakeChain(seed, 2));
    }

    private static ScopeException s_caught;

    private static void TestException()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        try
        {
            ThrowOpener(61, true);
        }
        catch (ScopeException e)
        {
            s_caught = e;
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  exception: {d}");
        Check(s_caught != null, "the exception was not caught");
        // Throwing stores the exception in the thread's last-thrown handle,
        // which escape tracking records; the scope folds either way.
        CheckFold(d.Folds + d.Escaped == 1 && d.Reset == 0, d.Reset == 0, $"the scope with an exception in flight did not fold; {d}");
        Churn(6100);
        Check(s_caught.Value == 61 && s_caught.Message == "scope exception" && ChainIntact(s_caught.Payload, 61, 2),
            "the exception object was corrupted after later scopes and a GC");
        s_caught = null;
    }

    // A scope object in a local that is dead at the exit (the JIT reports it
    // until the method returns when it does not optimize).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static long NoOptOpener(long seed)
    {
        bool entered = Enter();
        Node local = MakeChain(seed, 2);
        // Two uses, so the C# compiler keeps the local in IL.
        long value = local.Value + local.Next.Value;
        if (entered)
        {
            s_exit(); Closed();
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long AggOptOpener(long seed)
    {
        bool entered = Enter();
        Node local = MakeChain(seed, 2);
        // Two uses, so the C# compiler keeps the local in IL.
        long value = local.Value + local.Next.Value;
        if (entered)
        {
            s_exit(); Closed();
        }
        return value;
    }

    private static void TestOpenerNoOpt()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        Check(NoOptOpener(71) == 143, "noopt opener result");
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  opener-noopt (dead local, NoOptimization): {(d.Folds == 1 ? "folded" : "reset")}; {d}");
        CheckFold(d.Folds == 1 && d.Reset == 0, d.Reset == 0, $"an unoptimized opener with a dead scope local did not fold; {d}");
        Churn(7100);
    }

    private static void TestOpenerAggOpt()
    {
        CleanScope(7, 100);
        var before = Snapshot.Take();
        Check(AggOptOpener(81) == 163, "aggopt opener result");
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  opener-aggopt (dead local, AggressiveOptimization): {(d.Folds == 1 ? "folded" : "reset")}; {d}");
        CheckReset(d.Folds == 0 && d.Reset == 1, $"an optimized opener with a dead scope local did not reset; {d}");
        Churn(8100);
    }

    // Was "backoff" (the per-site back-off skipped the check after three folds
    // in a row; at most 8 checks in 40 keeping closes). The back-off is gone:
    // the check runs on every close. 40 closes that keep a reference, each
    // followed by seven clean closes (the wrong-hint bound pauses a thread
    // more than 2 of whose last 16 closes folded): every keeping close is
    // checked and folds, every clean close resets, and the bound makes no
    // enter inert.
    private static void TestEveryCloseChecked()
    {
        const int Rounds = 40;
        CleanScope(7, 100);
        var kept = new List<Node>();
        long inert0 = C(WrongHintInert);
        var before = Snapshot.Take();
        for (int i = 0; i < Rounds; i++)
        {
            kept.Add(KeepOpener(1000 + i * 10, 2));
            for (int k = 0; k < 7; k++)
            {
                CleanScope(7 + i, 100);
            }
        }
        var d = Snapshot.Take().Since(before);
        long inert = C(WrongHintInert) - inert0;
        Console.WriteLine($"  every-close-checked: {Rounds} closes that keep a reference, {Rounds} clean: {d} inert={inert}");
        Check(s_stress || (inert == 0), $"the wrong-hint bound made {inert} enters inert; {d}");
        // Under --stress only "no keeping close was reset" (the resets are the clean closes').
        CheckFold(d.Folds == Rounds, d.Reset <= Rounds * 7, $"not every keeping close folded; {d}");
        CheckReset(d.Reset == Rounds * 7, $"not every clean close reset; {d}");
        CheckReset(d.Hits >= Rounds, $"the check found {d.Hits} stack hits in {Rounds} keeping closes (it must run on every close); {d}");
        Churn(9100);
        for (int i = 0; i < Rounds; i++)
        {
            Check(ChainIntact(kept[i], 1000 + i * 10, 2), $"kept object {i} was corrupted");
        }
    }

    // ---------------------------------------------------------------------
    // The conservative scan, lane by lane (scan-lanes).

    // 32 reference slots in one local, forced to the stack (passed by ref): a 256-byte window of the
    // opener's frame, which the scan of a close in that frame reads. Kept alive to after the close
    // (Touch), so every slot is reported to the GC at the close: a reference to a scope object in one is
    // a hit the precise walk keeps (the scope folds), and a slot that holds a reference to an object
    // outside the scope (or nothing) is not.
    private struct Window32
    {
        public object W00, W01, W02, W03, W04, W05, W06, W07, W08, W09, W10, W11, W12, W13, W14, W15;
        public object W16, W17, W18, W19, W20, W21, W22, W23, W24, W25, W26, W27, W28, W29, W30, W31;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(ref Window32 w) => _ = w.W00;

    // An object allocated before any scope: its address is outside every scope (the one reference a
    // window can hold that is not a hit).
    private static readonly Node s_outside = new Node();

    // Allocates the scope's two Nodes in this frame, which is gone before the close, so the opener keeps
    // no reference to them. With index >= 0, stores one of them (which 0: the first object, 1: the last)
    // or the outside object (2) in slot index of the window.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PlantWindow(ref Window32 w, int index, int which)
    {
        Node first = new Node();
        Node last = new Node();
        if (index < 0)
        {
            return;
        }
        object o = (which == 2) ? s_outside : ((which == 1) ? last : first);
        Unsafe.Add(ref Unsafe.As<Window32, object>(ref w), index) = o;
    }

    // A scope of two Nodes (its first and its last object), with at most one reference to the scope in
    // the window. Nothing else refers to it at its close.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void LaneScope(int index, int which)
    {
        Window32 w = default;
        bool entered = Enter();
        PlantWindow(ref w, index, which);
        if (entered)
        {
            s_exit(); Closed();
        }
        Touch(ref w);
    }

    // The scan must find a reference into the scope wherever it lies in a step of the loop (eight words
    // where the CPU has AVX2, four otherwise), and a close with none must reset. A missed lane would let
    // the precise walk skip the slot, so the scope would reset instead of folding.
    private static void TestScanLanes()
    {
        // Warm up on scopes that reset: the thread's wrong-hint history starts with resets and the first
        // measured fold is not the first close of the kind.
        for (int i = 0; i < 64; i++)
        {
            LaneScope(-1, 0);
        }

        void Expect(int index, int which, bool fold, string what)
        {
            var before = Snapshot.Take();
            LaneScope(index, which);
            var d = Snapshot.Take().Since(before);
            if (!s_stress)
            {
                if (fold)
                {
                    Check(d.Folds == 1 && d.Hits == 1 && d.Reset == 0, $"{what}: the scan missed a reference into the scope; {d}");
                }
                else
                {
                    // A stale word in the thread's startup frames can point into the scope's region (the
                    // runtime's own comment in arenaclosecheck.cpp); the hit it makes is cleared, and
                    // what matters is that no reference kept the scope from resetting.
                    Check(d.Reset == 1 && d.Folds == 0, $"{what}: a close with no reference into the scope did not reset; {d}");
                }
            }
            // Two folds in any window of 16 closes at most: the wrong-hint bound must not pause the thread.
            if (fold)
            {
                for (int i = 0; i < 15; i++)
                {
                    LaneScope(-1, 0);
                }
            }
        }

        Expect(-1, 0, false, "no reference");
        Expect(0, 2, false, "a reference outside the scope");
        Expect(0, 0, true, "the scope's first object");
        Expect(0, 1, true, "the scope's last object");
        for (int index = 0; index < 32; index++)
        {
            Expect(index, 0, true, $"window word {index}, a reference to the scope's first object");
        }
        Console.WriteLine("  scan-lanes: 32 window positions, a reference outside the scope, both ends of the scope");
    }

    private sealed class ThreadsState
    {
        // As SiteState.Done.
        public CountdownEvent Done;
        public int Failures;
        public string FirstFailure;
        public long Kept;
    }

    private static void TestThreads()
    {
        const int Threads = 4;
        int Scopes = Scale(2000);
        var state = new ThreadsState { Done = new CountdownEvent(Threads) };
        var threads = new Thread[Threads];
        long resetBefore = C(RegionsResetAtClose);
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() => WithBound(() => ThreadsBody(id, Scopes, state)));
            threads[t].Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        long reset = C(RegionsResetAtClose) - resetBefore;
        Console.WriteLine($"  threads: {Threads}x{Scopes} scopes, kept={state.Kept} reset={reset}");
        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");
        Check(state.Kept > 0, "no scope kept a reference");
        CheckReset(reset > 0, "no scope was reset");
    }

    private static void ThreadsBody(int id, int scopes, ThreadsState state)
    {
        bool signaled = false;
        try
        {
            var rnd = new Random(1234 + id);
            var kept = new List<(Node Node, long Seed)>();
            long expected = Graph(77, 200);
            for (int i = 0; i < scopes; i++)
            {
                long seed = (id * 100000) + (i * 10);
                // One keeping close per 128, on a fixed schedule (random 5 % put
                // 3 folds in some window of 16 closes, which the wrong-hint
                // bound pauses; at one per 32 a keeping close and two GCs that
                // folded open clean scopes still met in one window about once
                // in 6 runs). With few scopes (--div) the last one keeps if
                // none did.
                if (((i % 128) == 3) || ((i == scopes - 1) && (kept.Count == 0)))
                {
                    kept.Add((KeepOpener(seed, 3), seed));
                }
                else if (CleanScope(77, 200) != expected)
                {
                    throw new TestFailure($"thread {id} scope {i}: clean scope result");
                }
                // Every GC folds the scopes open on every thread: a close that
                // did not reset is followed by 15 clean ones, so no window of
                // 16 closes holds more than 2 folds (the wrong-hint bound).
                if (C(LastCloseReset) == 0)
                {
                    for (int k = 0; k < 15; k++)
                    {
                        CleanScope(77, 200);
                    }
                }
                // Thread 0 starts the GCs (see SiteThreadsBody): gen0 and gen1
                // every 500 of its scopes, and one gen2 in the middle.
                if ((id == 0) && ((i % 500) == 499))
                {
                    GC.Collect(i % 2);
                }
                if ((id == 0) && (i == scopes / 2))
                {
                    GC.Collect(2);
                }
            }
            signaled = true;
            state.Done.Signal();
            state.Done.Wait();
            GC.Collect();
            for (int k = 0; k < kept.Count; k++)
            {
                if (!ChainIntact(kept[k].Node, kept[k].Seed, 3))
                {
                    throw new TestFailure($"thread {id}: kept object {k} (seed {kept[k].Seed}) was corrupted");
                }
            }
            Interlocked.Add(ref state.Kept, kept.Count);
        }
        catch (Exception e)
        {
            if (!signaled)
            {
                state.Done.Signal();
            }
            if (Interlocked.Increment(ref state.Failures) == 1)
            {
                state.FirstFailure = e.Message;
            }
        }
    }

    // ---------------------------------------------------------------------
    // One exit call site, many opener frames (precise walk).

    // 32 references in one local: forced to the stack (passed by ref), so a
    // call to Smear writes a scope reference over every word of a 256-byte
    // window below its caller, where the exit call's frames go next.
    private struct Refs32
    {
        public Node R00, R01, R02, R03, R04, R05, R06, R07, R08, R09, R10, R11, R12, R13, R14, R15;
        public Node R16, R17, R18, R19, R20, R21, R22, R23, R24, R25, R26, R27, R28, R29, R30, R31;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Touch(ref Refs32 r) => r.R00.Value + r.R31.Value;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Smear(Node n)
    {
        Refs32 r;
        r.R00 = n; r.R01 = n; r.R02 = n; r.R03 = n; r.R04 = n; r.R05 = n; r.R06 = n; r.R07 = n;
        r.R08 = n; r.R09 = n; r.R10 = n; r.R11 = n; r.R12 = n; r.R13 = n; r.R14 = n; r.R15 = n;
        r.R16 = n; r.R17 = n; r.R18 = n; r.R19 = n; r.R20 = n; r.R21 = n; r.R22 = n; r.R23 = n;
        r.R24 = n; r.R25 = n; r.R26 = n; r.R27 = n; r.R28 = n; r.R29 = n; r.R30 = n; r.R31 = n;
        return Touch(ref r);
    }

    // Keeps nothing: the scope reference is only left behind on the stack.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long SmearClean(long seed)
    {
        bool entered = Enter();
        // The smear goes last, right before the exit: on arm64 the graph's
        // allocations reuse and overwrite the window the smear left behind,
        // and the exit then sees no stack hit at all.
        long sum = Graph(seed, 50);
        sum += Smear(MakeChain(seed, 2));
        if (entered)
        {
            s_exit(); Closed();
        }
        return sum;
    }

    // The chain stays live across the exit (in a callee-saved register or a
    // stack slot of this frame).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node SmearKeep(long seed)
    {
        bool entered = Enter();
        Node kept = MakeChain(seed, 3);
        Smear(kept);
        if (entered)
        {
            s_exit(); Closed();
        }
        return kept;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void SmearOut(long seed, out Node result)
    {
        bool entered = Enter();
        result = MakeChain(seed, 3);
        Smear(result);
        if (entered)
        {
            s_exit(); Closed();
        }
    }

    // Unoptimized: the chain lives in a reported stack slot of this frame.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static Node SmearKeepNoOpt(long seed)
    {
        bool entered = Enter();
        Node kept = MakeChain(seed, 3);
        Smear(kept);
        if (entered)
        {
            s_exit(); Closed();
        }
        return kept;
    }

    // Changes the call depth (and so where the exit frame lies) by depth frames.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T AtDepth<T>(int depth, Func<T> body)
    {
        if (depth <= 0)
        {
            return body();
        }
        T result = AtDepth(depth - 1, body);
        GC.KeepAlive(body);
        return result;
    }

    private static void SiteWarmup()
    {
        _ = SmearClean(5);
        _ = SmearKeep(5);
        WarmCleans();
        SmearOut(5, out Node unused);
        GC.KeepAlive(unused);
        WarmCleans();
        _ = SmearKeepNoOpt(5);
        WarmCleans();
        _ = AtDepth(3, () => SmearClean(5));
    }

    private static void WarmCleans()
    {
        for (int k = 0; k < 7; k++)
        {
            CleanScope(1, 16);
        }
    }

    private static void TestSiteCache()
    {
        int Rounds = Scale(200);
        CleanScope(7, 100);
        long expected = SmearClean(11);

        var before = Snapshot.Take();
        for (int i = 0; i < Rounds; i++)
        {
            Check(SmearClean(11) == expected, "smear clean result");
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-cache: {Rounds} clean closes with smeared stacks: {d}");
        CheckReset(d.Reset == Rounds && d.Folds == 0, $"clean closes did not all reset; {d}");
        CheckReset(d.Hits > 0, $"the smear left no stack hit at the exit (the test does not exercise the walk); {d}");
        CheckReset(d.Cleared == d.Hits, $"a hit of a clean close was not cleared; {d}");

        // The walk just cleared hits at the exit site: closes that keep a scope object
        // live across the same exit call must still fold, every time. A clean
        // close follows each keeping one at the same site.
        var kept = new List<(Node Node, long Seed)>();
        Node outNode = null;
        before = Snapshot.Take();
        int keeps = 0;
        for (int i = 0; i < 90; i++)
        {
            long seed = 20000 + i * 10;
            var b = Snapshot.Take();
            switch (i % 6)
            {
                case 0: kept.Add((SmearKeep(seed), seed)); keeps++; break;
                case 2: SmearOut(seed, out outNode); kept.Add((outNode, seed)); keeps++; break;
                case 4: kept.Add((SmearKeepNoOpt(seed), seed)); keeps++; break;
                default: Check(SmearClean(11) == expected, "smear clean result"); break;
            }
            var e = Snapshot.Take().Since(b);
            if ((i % 2) == 0)
            {
                CheckFold(e.Reset == 0 && e.Folds == 1, e.Reset == 0, $"close {i} kept a scope object live across the exit but did not fold; {e}");
                // Seven clean closes after each keeping one (outside the
                // measured close): the wrong-hint bound pauses a thread more
                // than 2 of whose last 16 closes folded.
                for (int k = 0; k < 7; k++)
                {
                    CleanScope(7, 100);
                }
            }
            else
            {
                CheckReset(e.Reset == 1 && e.Folds == 0, $"clean close {i} did not reset; {e}");
            }
        }
        d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-cache: {keeps} keeping closes among 90 after clean closes at the same site: {d}");
        Churn(20000);
        for (int k = 0; k < kept.Count; k++)
        {
            Check(ChainIntact(kept[k].Node, kept[k].Seed, 3), $"kept object {k} (seed {kept[k].Seed}) was corrupted");
        }
    }

    private sealed class SiteState
    {
        // Every thread signals after its last scope and waits for the others
        // before its final full GC, which would fold another thread's open
        // scope (the wrong-hint bound counts such folds).
        public CountdownEvent Done;
        public int Failures;
        public string FirstFailure;
        public long Kept;
        public long Clean;
    }

    private static void TestSiteThreads()
    {
        const int Threads = 8;
        int Scopes = Scale(1500);
        var state = new SiteState { Done = new CountdownEvent(Threads) };
        var before = Snapshot.Take();
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() => WithBound(() => SiteThreadsBody(id, Scopes, state)));
            threads[t].Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        var d = Snapshot.Take().Since(before);
        Console.WriteLine($"  site-threads: {Threads}x{Scopes} closes from frames of different shapes and depths, kept={state.Kept}: {d}");
        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");
        Check(state.Kept > 0, $"no keeping close; {d}");
        CheckReset(d.Reset > 0, $"no resetting close; {d}");
        Check(d.Reset <= state.Clean, $"more resets ({d.Reset}) than clean closes ({state.Clean}): a keeping close was reset; {d}");
    }

    private static void SiteThreadsBody(int id, int scopes, SiteState state)
    {
        bool signaled = false;
        try
        {
            var rnd = new Random(4321 + id);
            var kept = new List<(Node Node, long Seed)>();
            // This first clean close is inside the test's counter snapshot: it
            // counts (it resets like any other).
            long expected = SmearClean(11);
            long clean = 1;
            for (int i = 0; i < scopes; i++)
            {
                long seed = 1000000 + (id * 100000) + (i * 10);
                int depth = rnd.Next(0, 12);
                // One keeping close per 32 (the three keeping kinds in turn), the
                // rest clean: the wrong-hint bound pauses a thread more than 2
                // of whose last 16 closes folded, and other threads' GCs can
                // fold a clean scope too (two folds of margin).
                int kind = ((i % 32) == 0) ? new[] { 0, 4, 6 }[(i / 32) % 3] : 50;
                // With few closes (--div) the last one keeps if none did.
                if ((i == scopes - 1) && (kept.Count == 0))
                {
                    kind = 0;
                }
                if (kind < 4)
                {
                    kept.Add((AtDepth(depth, () => SmearKeep(seed)), seed));
                }
                else if (kind < 6)
                {
                    kept.Add((AtDepth(depth, () => { SmearOut(seed, out Node n); return n; }), seed));
                }
                else if (kind < 8)
                {
                    kept.Add((AtDepth(depth, () => SmearKeepNoOpt(seed)), seed));
                }
                else
                {
                    long got = AtDepth(depth, () => SmearClean(11));
                    clean++;
                    if (got != expected)
                    {
                        throw new TestFailure($"thread {id} scope {i}: clean scope result");
                    }
                }
                // Per close, on this thread's context: a keeping close must
                // never be the one that reset.
                if ((kind < 8) && (C(LastCloseReset) != 0))
                {
                    throw new TestFailure($"thread {id} scope {i}: a keeping close (kind {kind}, depth {depth}) was reset");
                }
                // Every GC folds whatever scope another thread has open, and two
                // GCs in one window of 16 closes of a thread, with a keeping
                // close, make the wrong-hint bound pause it. GCs started by
                // several threads cluster in time, so thread 0 alone starts
                // them: gen0 and gen1 every 400 of its scopes, one gen2 in the
                // middle.
                if ((id == 0) && ((i % 400) == 399))
                {
                    GC.Collect(i % 2);
                }
                if ((id == 0) && (i == scopes / 2))
                {
                    GC.Collect(2);
                }
            }
            for (int i = 0; i < 20; i++)
            {
                CleanScope(id * 1000 + i, 400);
                clean++;
            }
            signaled = true;
            state.Done.Signal();
            state.Done.Wait();
            GC.Collect();
            for (int k = 0; k < kept.Count; k++)
            {
                if (!ChainIntact(kept[k].Node, kept[k].Seed, 3))
                {
                    throw new TestFailure($"thread {id}: kept object {k} (seed {kept[k].Seed}) was corrupted");
                }
            }
            Interlocked.Add(ref state.Kept, kept.Count);
            Interlocked.Add(ref state.Clean, clean);
        }
        catch (Exception e)
        {
            if (!signaled)
            {
                state.Done.Signal();
            }
            if (Interlocked.Increment(ref state.Failures) == 1)
            {
                state.FirstFailure = e.Message;
            }
        }
    }

    // ---------------------------------------------------------------------
    // site-threads-trace: site-threads with a record of every close (thread,
    // index, depth, kind, the context's "last close was reset" value and the
    // gen0 GC count around the close), to say which close went wrong when the
    // process counters disagree with the test's own count.

    private const int LastCloseReset = -5;
    private const int RegionsFoldedGc = 8;
    private const int KindKeep = 0, KindOut = 1, KindNoOpt = 2, KindClean = 3, KindTail = 4, KindFirst = 5;
    private static readonly string[] s_kindNames = { "keep-local", "keep-out", "keep-noopt", "clean", "tail-clean", "first-clean" };

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "gettid")]
    private static extern int LinuxGetTid();

    // A label for the trace lines only: the OS thread id where libc has
    // gettid (Linux), the managed thread id elsewhere (macOS has no gettid).
    private static int GetTid() => OperatingSystem.IsLinux() ? LinuxGetTid() : Environment.CurrentManagedThreadId;

    private struct CloseRecord
    {
        public int Index;
        public int Depth;
        public int Kind;
        public bool Reset;
        public int Gc0Before;
        public int Gc0After;
        public int Gc2Before;
        public int Gc2After;
        public int KeptGen;     // GC.GetGeneration of the kept chain right after the close; -1 for clean
    }

    private sealed class TraceState
    {
        // As SiteState.Done.
        public CountdownEvent Done;
        public CloseRecord[][] Records;
        public int[] Tids;
        public int Failures;
        public string FirstFailure;
    }

    private static void TestSiteThreadsTrace()
    {
        const int Threads = 8;
        int Scopes = Scale(1500);
        var state = new TraceState { Records = new CloseRecord[Threads][], Tids = new int[Threads], Done = new CountdownEvent(Threads) };
        long closedBefore = C(ScopesClosed);
        long foldedGcBefore = C(RegionsFoldedGc);
        var before = Snapshot.Take();
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() => WithBound(() => SiteThreadsTraceBody(id, Scopes, state)));
            threads[t].Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }
        var d = Snapshot.Take().Since(before);
        long closed = C(ScopesClosed) - closedBefore;
        long foldedGc = C(RegionsFoldedGc) - foldedGcBefore;
        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");

        var closes = new long[6];
        var resets = new long[6];
        var resetGc = new long[6];
        var keptGc = new long[6];
        var keptGc2 = new long[6];
        var keptGen0 = new long[6];
        long total = 0;
        for (int t = 0; t < Threads; t++)
        {
            foreach (CloseRecord r in state.Records[t])
            {
                total++;
                closes[r.Kind]++;
                bool gc = r.Gc0After != r.Gc0Before;
                if (r.Reset)
                {
                    resets[r.Kind]++;
                    if (gc)
                    {
                        resetGc[r.Kind]++;
                    }
                }
                else
                {
                    if (gc)
                    {
                        keptGc[r.Kind]++;
                    }
                    if (r.Gc2After != r.Gc2Before)
                    {
                        keptGc2[r.Kind]++;
                    }
                    if (r.KeptGen == 0)
                    {
                        keptGen0[r.Kind]++;
                    }
                }
                if (r.Reset && (r.Kind <= KindNoOpt))
                {
                    Console.WriteLine($"  KEEPING CLOSE RESET: thread {t} (tid {state.Tids[t]}) index {r.Index} depth {r.Depth} kind {s_kindNames[r.Kind]} gen0 {r.Gc0Before}->{r.Gc0After}");
                }
            }
        }
        long sumResets = 0;
        for (int k = 0; k < 6; k++)
        {
            Console.WriteLine($"  kind {s_kindNames[k],-11}: closes={closes[k]} reset={resets[k]} (gen0 count moved: {resetGc[k]}) not-reset={closes[k] - resets[k]} (gen0 count moved: {keptGc[k]}, gen2 count moved: {keptGc2[k]}, kept chain gen0 after: {keptGen0[k]})");
            sumResets += resets[k];
        }
        Console.WriteLine($"  site-threads-trace: test closes={total} process closes (counter 2)={closed} per-close resets={sumResets} counter 32 delta={d.Reset}: {d}");
        Console.WriteLine($"  empty closes (counter 2 - counter 32 - counter 47) = {closed - d.Reset - d.Folds}; regions a GC folded (counter 8) = {foldedGc}");
        long keepResets = resets[KindKeep] + resets[KindOut] + resets[KindNoOpt];
        // Under --stress the wrong-hint bound makes enters inert (see Main): fewer scopes close than the
        // test ran iterations, never more.
        Check(s_stress ? (closed <= total) : (closed == total), $"the process closed {closed} scopes, the test {total}");
        Check(sumResets == d.Reset, $"per-close resets ({sumResets}) differ from counter 32 ({d.Reset})");
        Check(keepResets == 0, $"{keepResets} keeping closes were reset");
    }

    private static void SiteThreadsTraceBody(int id, int scopes, TraceState state)
    {
        bool signaled = false;
        try
        {
            state.Tids[id] = GetTid();
            var records = new CloseRecord[scopes + 21];
            var rnd = new Random(4321 + id);
            var kept = new List<(Node Node, long Seed, int Index)>();
            int fgc0 = GC.CollectionCount(0), fgc2 = GC.CollectionCount(2);
            long expected = SmearClean(11);
            records[scopes + 20] = new CloseRecord { Index = -1, Kind = KindFirst, Reset = C(LastCloseReset) != 0, Gc0Before = fgc0, Gc0After = GC.CollectionCount(0), Gc2Before = fgc2, Gc2After = GC.CollectionCount(2), KeptGen = -1 };
            for (int i = 0; i < scopes; i++)
            {
                long seed = 1000000 + (id * 100000) + (i * 10);
                int depth = rnd.Next(0, 12);
                // One keeping close per 32 (the three keeping kinds in turn),
                // the rest clean: the wrong-hint bound pauses a thread more
                // than 2 of whose last 16 closes folded, and other threads'
                // GCs can fold a clean scope too (measured: 19 such folds in
                // this sub-test; two of margin).
                int kind = ((i % 32) == 0) ? new[] { 0, 4, 6 }[(i / 32) % 3] : 50;
                if ((i == scopes - 1) && (kept.Count == 0))
                {
                    kind = 0;
                }
                int gc0 = GC.CollectionCount(0);
                int gc2 = GC.CollectionCount(2);
                int k;
                Node node = null;
                if (kind < 4)
                {
                    k = KindKeep;
                    node = AtDepth(depth, () => SmearKeep(seed));
                }
                else if (kind < 6)
                {
                    k = KindOut;
                    node = AtDepth(depth, () => { SmearOut(seed, out Node n); return n; });
                }
                else if (kind < 8)
                {
                    k = KindNoOpt;
                    node = AtDepth(depth, () => SmearKeepNoOpt(seed));
                }
                else
                {
                    k = KindClean;
                    long got = AtDepth(depth, () => SmearClean(11));
                    if (got != expected)
                    {
                        throw new TestFailure($"thread {id} scope {i}: clean scope result");
                    }
                }
                bool reset = C(LastCloseReset) != 0;
                records[i] = new CloseRecord { Index = i, Depth = depth, Kind = k, Reset = reset, Gc0Before = gc0, Gc0After = GC.CollectionCount(0), Gc2Before = gc2, Gc2After = GC.CollectionCount(2), KeptGen = (node != null) ? GC.GetGeneration(node) : -1 };
                if (node != null)
                {
                    kept.Add((node, seed, i));
                    if (reset)
                    {
                        bool intact = ChainIntact(node, seed, 3);
                        Console.Error.WriteLine($"TRACE KEEP-RESET tid={GetTid()} thread={id} index={i} depth={depth} kind={s_kindNames[k]} gen0={gc0}->{GC.CollectionCount(0)} intact-now={intact}");
                    }
                }
                // Every GC folds whatever scope another thread has open, and two
                // GCs in one window of 16 closes of a thread, with a keeping
                // close, make the wrong-hint bound pause it. GCs started by
                // several threads cluster in time, so thread 0 alone starts
                // them: gen0 and gen1 every 400 of its scopes, one gen2 in the
                // middle.
                if ((id == 0) && ((i % 400) == 399))
                {
                    GC.Collect(i % 2);
                }
                if ((id == 0) && (i == scopes / 2))
                {
                    GC.Collect(2);
                }
            }
            for (int i = 0; i < 20; i++)
            {
                int gc0 = GC.CollectionCount(0);
                int gc2 = GC.CollectionCount(2);
                CleanScope(id * 1000 + i, 400);
                records[scopes + i] = new CloseRecord { Index = scopes + i, Depth = 0, Kind = KindTail, Reset = C(LastCloseReset) != 0, Gc0Before = gc0, Gc0After = GC.CollectionCount(0), Gc2Before = gc2, Gc2After = GC.CollectionCount(2), KeptGen = -1 };
            }
            signaled = true;
            state.Done.Signal();
            state.Done.Wait();
            GC.Collect();
            for (int k = 0; k < kept.Count; k++)
            {
                if (!ChainIntact(kept[k].Node, kept[k].Seed, 3))
                {
                    throw new TestFailure($"thread {id}: kept object {k} (index {kept[k].Index}, seed {kept[k].Seed}) was corrupted");
                }
            }
            state.Records[id] = records;
        }
        catch (Exception e)
        {
            if (!signaled)
            {
                state.Done.Signal();
            }
            if (Interlocked.Increment(ref state.Failures) == 1)
            {
                state.FirstFailure = e.Message;
            }
        }
    }

    // No AggressiveOptimization: this opener starts at Tier0, where the chain
    // local stays reported across the exit (every close folds), and is
    // promoted to Tier1 in the middle of the loop, where the chain is dead at
    // the exit unless kept (clean closes reset), at the same exit site.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node TierOpener(long seed, bool keep)
    {
        bool entered = Enter();
        Node chain = MakeChain(seed, 3);
        Smear(chain);
        Node result = keep ? chain : null;
        if (entered)
        {
            s_exit(); Closed();
        }
        return result;
    }

    private static void TestSiteTier()
    {
        CleanScope(7, 100);
        var kept = new List<(Node Node, long Seed)>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var before = Snapshot.Take();
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long cleanCloses = 0, keepCloses = 0, badKeeps = 0, keepsReset = 0, cleanResets = 0;
        // The warm-up before the first clean reset: time, closes, gen0 GCs.
        long firstResetMs = -1;
        int closesBeforeReset = -1, gcsBeforeReset = -1;
        const int CapMs = 30000;
        int i = 0;
        // Until a clean close has reset (the opener reached Tier1 and the
        // site's back-off let a check through), and at least 1.5 s and 400
        // closes; at most 30 s. How long Tier1 takes depends on the machine:
        // under load, and with every Tier0 fold charged to the gen0 budget
        // (each starts its share of gen0 GCs, costly on Checked with heap
        // verification), a fixed window of 1.5 s was not always enough.
        // --stress does not require a reset (minopts never tiers up): there
        // the window stays 1.5 s to 5 s.
        while (((sw.ElapsedMilliseconds < 1500) || (i < 400) || (!s_stress && (cleanResets == 0))) &&
               (sw.ElapsedMilliseconds < (s_stress ? 5000 : CapMs)))
        {
            long seed = 3000000 + i * 10;
            bool keep = (i % 8) == 0;
            var b = Snapshot.Take();
            Node n = TierOpener(seed, keep);
            var e = Snapshot.Take().Since(b);
            // Until the opener tiers up every close of it folds (a Tier0 frame
            // reports the dead scope local), and the loop's GCs can fold a
            // clean scope too. The wrong-hint bound pauses a thread more than 2
            // of whose last 16 closes folded (its enters would then not open),
            // so 15 clean scopes follow each opener close: one fold per 16
            // closes, one GC fold of margin.
            for (int k = 0; k < 15; k++)
            {
                CleanScope(7, 100);
            }
            if (keep)
            {
                keepCloses++;
                if (e.Reset != 0)
                {
                    keepsReset++;
                }
                if ((!s_stress && ((e.Folds + e.Escaped) != 1)) || e.Reset != 0)
                {
                    badKeeps++;
                }
                if (kept.Count < 200)
                {
                    kept.Add((n, seed));
                }
            }
            else
            {
                cleanCloses++;
                cleanResets += e.Reset;
                if ((cleanResets != 0) && (firstResetMs < 0))
                {
                    firstResetMs = sw.ElapsedMilliseconds;
                    closesBeforeReset = i + 1;
                    gcsBeforeReset = GC.CollectionCount(0) - gc0;
                }
            }
            i++;
            if ((i % 64) == 0)
            {
                Thread.Sleep(1);
            }
        }
        var d = Snapshot.Take().Since(before);
        long phaseMs = sw.ElapsedMilliseconds;
        string gcs = $"{GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2}";
        Console.WriteLine($"  site-tier: {i} closes over {phaseMs} ms ({keepCloses} keeping), GCs gen0/1/2 {gcs}; " +
            $"first clean reset after {firstResetMs} ms, {closesBeforeReset} closes, {gcsBeforeReset} gen0 GCs: {d}");
        Check(keepsReset == 0, $"{keepsReset} closes that kept the chain were reset; {d}");
        Check(badKeeps == 0, $"{badKeeps} closes that kept the chain did not fold (none reset: the scope did not open); {d}");
        CheckReset(cleanResets > 0, $"no clean close of the opener reset within {phaseMs} ms (cap {CapMs} ms), {i} closes, GCs {gcs}; {d}");
        Churn(30000);
        for (int k = 0; k < kept.Count; k++)
        {
            Check(ChainIntact(kept[k].Node, kept[k].Seed, 3), $"kept object {k} (seed {kept[k].Seed}) was corrupted");
        }
    }
}
