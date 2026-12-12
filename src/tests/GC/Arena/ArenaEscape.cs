// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope safe-reset test (experimental GC prototype).
//
// With DOTNET_GCArenaScopes=1 the runtime records escapes of
// references to scope objects: a store of such a reference outside the
// object's region (write barrier, bulk copies, Interlocked), a handle that
// refers to one, and a sync block entry for one. A scope with a recorded
// escape is folded into gen0 at close (counter 42) or at the start of a GC
// that runs while it is open (counter 46); a scope without one is reset and
// reused (counter 32). Each sub-test escapes in one way, or not at all, checks
// the counters, and checks that escaped objects stay intact across later
// scopes and GCs.
//
// Escape kinds are tallied at fold, once per folded region, under the kind
// of the region's first recorded escape: 43 store, 44 handle, 45 sync block.
//
// Scope bodies follow the rules of ArenaReuse.cs: [MethodImpl(NoInlining)],
// return only primitives, are JIT-compiled outside any scope first, and are
// called from a frame that holds no reference from the scope. Escapes happen
// only on purpose, through the outside objects passed in.
//
// Without DOTNET_GCArenaScopes=1 the test prints SKIP
// and passes.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class Node
{
    public long Value;
    public Node Next;
    public Node Other;
    public byte[] Data;
}

internal sealed class Holder
{
    public Node Ref;
}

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
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    // Counter ids (contract with the GC).
    private const int OpenOnContext = 0;
    private const int RegionsResetAtClose = 32;
    private const int ViolatingCloses = 37;
    private const int EscapedCloses = 42;
    private const int EscapesStore = 43;
    private const int EscapesHandle = 44;
    private const int EscapesSyncBlock = 45;
    private const int EscapedGcFolds = 46;
    private const int SafeMisses = 53;
    // The wrong-hint bound (gc_heap::arena_note_close) pauses a thread whose
    // last 16 closes folded more than twice; the test must never have been paused.
    private const int WrongHintInert = 74;

    private static string s_test = "";

    private static long C(int id) => s_getCounter(id);

    // --stress (GC stress, JIT stress, tiering modes): a GC inside a scope may
    // fold (spill) it before or instead of the escape fold, and a clean scope
    // may fold. Only "must reset" expectations and the exact escape-fold
    // counts are relaxed; an escaping scope must still never be reset, and
    // every data check stays.
    private static bool s_stress;
    // --stress also allows an enter to be inert, but only when the GC says the wrong-hint bound's
    // pause or a background GC made it so (GC_ARENA_LAST_ENTER). Under GC stress a collection can
    // run at any instruction and every collection folds the open scope if it holds objects, so the
    // bound (more than 2 folds in 16 closes) pauses the thread sooner or later. A scope that did not
    // open has nothing to count: its case keeps every data check (what it stored is intact) and
    // skips the counter checks. The inert enters and counters 74 and 85 are reported at the end.
    private const int LastEnter = -9;
    private const long EnterBound = 2, EnterBgc = 3;
    private static long s_stressInert;
    // The last Scoped on the main thread did not open (--stress only).
    private static bool s_lastInert;

    // After an enter that did not open, on the entering thread.
    private static bool InertAllowed()
    {
        if (!s_stress)
        {
            return false;
        }
        long reason = C(LastEnter);
        if ((reason != EnterBound) && (reason != EnterBgc))
        {
            return false;
        }
        Interlocked.Increment(ref s_stressInert);
        return true;
    }

    // --div <n>: divides the long loop counts (stress runs).
    private static int s_div = 1;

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
                ScopesPerThread = Math.Max(1, 2000 / s_div);
            }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        bool active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0";
        bool safe = active;
        if (!safe)
        {
            Console.WriteLine("SKIP: needs DOTNET_GCArenaScopes=1");
            return 100;
        }

        (string Name, Action Body)[] tests =
        {
            ("static", TestStatic),
            ("gen0-object", TestGen0Object),
            ("same-scope", TestSameScope),
            ("array-copy", TestArrayCopy),
            ("interlocked", TestInterlocked),
            ("list-growth", TestListGrowth),
            ("gchandle-normal", TestGCHandleNormal),
            ("gchandle-weak", TestGCHandleWeak),
            ("weakreference", TestWeakReference),
            ("cwt", TestConditionalWeakTable),
            ("lock", TestLock),
            ("gen2", TestGen2),
            ("threads", TestThreads),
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
                Check(C(OpenOnContext) == 0, "a scope was open before the test started");
                body();
                Check(C(OpenOnContext) == 0, "a scope was left open by the test");
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);
            s_test = "misses";
            Check(C(SafeMisses) == 0, $"counter 53 (safe-reset misses) is {C(SafeMisses)}");
            s_test = "wrong-hint";
            if (s_stress)
            {
                // Reported, not limited (see InertAllowed). Every inert enter was one the GC ascribed to
                // the bound or to a background GC, or the test has failed already.
                Console.WriteLine($"STRESS: {s_stressInert} enters of this test were inert by the wrong-hint bound or a background GC; " +
                                  $"counter 74 (bound) {C(WrongHintInert)}, counter 85 (background GC) {C(85)}, " +
                                  $"scopes opened (1) {C(1)}, reset (32) {C(RegionsResetAtClose)}, folded by a GC (8) {C(8)}");
            }
            else
            {
                Check(C(WrongHintInert) == 0, $"the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74)");
            }
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            return 1;
        }

        Console.WriteLine("PASS safe=True tests=" + run);
        return 100;
    }

    // ---------------------------------------------------------------------
    // Scope plumbing. Scoped opens a sized scope, runs one body and closes the
    // scope; its own frame holds no reference from the scope.

    private enum Body
    {
        Graph,
        StoreStatic,
        StoreField,
        SameScope,
        ArrayCopy,
        Interlocked,
        ListGrowth,
        HandleNormal,
        HandleWeak,
        WeakRef,
        Cwt,
        Lock,
        Gen2,
        Thread,
    }

    // Outside objects a body may store into (all allocated outside any scope).
    private sealed class Outside
    {
        public Holder Holder;
        public object[] Array;
        public WeakReference Weak;
        public ConditionalWeakTable<Node, Node> Table;
        public Node[] Shared;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Scoped(Body body, int seed, Outside outside)
    {
        bool entered = s_enter();
        bool inert = !entered && InertAllowed();
        long result = Run(body, seed, outside);
        if (entered)
        {
            s_exit();
        }
        s_lastInert = inert;
        Check(entered || inert, "the scope did not open");
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Run(Body body, int seed, Outside outside)
    {
        switch (body)
        {
            case Body.Graph: return Graph(seed, 200);
            case Body.StoreStatic: return StoreStatic(seed);
            case Body.StoreField: return StoreField(seed, outside.Holder);
            case Body.SameScope: return SameScope(seed);
            case Body.ArrayCopy: return ArrayCopy(seed, outside.Array);
            case Body.Interlocked: return InterlockedStore(seed);
            case Body.ListGrowth: return ListGrowth(seed, 3000);
            case Body.HandleNormal: return HandleAlloc(seed, GCHandleType.Normal);
            case Body.HandleWeak: return HandleAlloc(seed, GCHandleType.Weak);
            case Body.WeakRef: return SetWeakTarget(seed, outside.Weak);
            case Body.Cwt: return CwtAdd(seed, outside.Table);
            case Body.Lock: return LockNew(seed);
            case Body.Gen2: return StoreGen2(seed, outside.Holder);
            default: return long.MinValue;
        }
    }

    // ---------------------------------------------------------------------
    // Bodies. Everything here may run inside a scope.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Node MakeNode(long value)
    {
        Node n = new Node();
        n.Value = value;
        n.Data = new byte[32];
        n.Data[(int)(value & 31)] = (byte)value;
        return n;
    }

    private static bool Intact(Node n, long value) =>
        n != null && n.Value == value && n.Data != null && n.Data.Length == 32 && n.Data[(int)(value & 31)] == (byte)value;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Graph(int seed, int count)
    {
        Node prev = null;
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            Node n = MakeNode(seed + i);
            n.Next = prev;
            prev = n;
        }
        for (Node n = prev; n != null; n = n.Next)
        {
            sum = (sum * 31) + n.Value + n.Data[(int)(n.Value & 31)];
        }
        return sum;
    }

    private static Node s_static;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long StoreStatic(int seed)
    {
        Node n = MakeNode(seed);
        s_static = n;
        return n.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long StoreField(int seed, Holder holder)
    {
        Node n = MakeNode(seed);
        holder.Ref = n;
        return n.Value;
    }

    // Two scope objects referring to each other: stores inside the scope's
    // region only.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long SameScope(int seed)
    {
        Node a = MakeNode(seed);
        Node b = MakeNode(seed + 1);
        a.Other = b;
        b.Other = a;
        a.Next = b;
        return a.Other.Value + b.Other.Value + a.Next.Other.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ArrayCopy(int seed, object[] dest)
    {
        object[] src = new object[dest.Length];
        for (int i = 0; i < src.Length; i++)
        {
            src[i] = MakeNode(seed + i);
        }
        Array.Copy(src, 0, dest, 0, src.Length);
        return src.Length;
    }

    private static Node s_cas;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long InterlockedStore(int seed)
    {
        Node n = MakeNode(seed);
        Node old = Interlocked.CompareExchange(ref s_cas, n, null);
        return (old == null) ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ListGrowth(int seed, int count)
    {
        var list = new List<Node>();
        for (int i = 0; i < count; i++)
        {
            list.Add(MakeNode(seed + i));
        }
        long sum = 0;
        foreach (Node n in list)
        {
            sum += n.Value;
        }
        return sum + list.Count;
    }

    private static nint s_handle;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long HandleAlloc(int seed, GCHandleType type)
    {
        s_handle = GCHandle.ToIntPtr(GCHandle.Alloc(MakeNode(seed), type));
        return 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long SetWeakTarget(int seed, WeakReference weak)
    {
        weak.Target = MakeNode(seed);
        return 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long CwtAdd(int seed, ConditionalWeakTable<Node, Node> table)
    {
        Node key = MakeNode(seed);
        table.Add(key, MakeNode(seed + 1));
        return 1;
    }

    // Taking the hash code first makes the lock inflate the header into a
    // sync block (a thin lock alone creates none).
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long LockNew(int seed)
    {
        Node n = MakeNode(seed);
        long h = n.GetHashCode();
        lock (n)
        {
            h += n.Value;
        }
        return h;
    }

    // The holder is in gen2. The GC inside the scope finds the scope escaped
    // and folds it before marking; it must also see the holder's card.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long StoreGen2(int seed, Holder holder)
    {
        holder.Ref = MakeNode(seed);
        GC.Collect(0);
        return holder.Ref.Value;
    }

    // ---------------------------------------------------------------------

    private static void Warmup()
    {
        // Compile the bodies and run their paths outside a scope (statics,
        // class constructors, List, CWT, handles, locks).
        var outside = NewOutside();
        for (Body b = Body.Graph; b <= Body.Gen2; b++)
        {
            if (b == Body.Gen2)
            {
                // Without the GC.Collect.
                StoreField(1, outside.Holder);
                continue;
            }
            Run(b, 1, outside);
        }
        GCHandle.FromIntPtr(s_handle).Free();
        s_handle = 0;
        s_static = null;
        s_cas = null;
        outside.Table.Clear();
        Scoped(Body.Graph, 1, outside);
        GC.Collect();
        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Outside NewOutside() => new Outside
    {
        Holder = new Holder(),
        Array = new object[16],
        Weak = new WeakReference(null),
        Table = new ConditionalWeakTable<Node, Node>(),
        Shared = null,
    };

    private struct Counters
    {
        public long Escaped, GcFolds, Store, Handle, Sync, Resets, Violations, Spills;
        // --stress: the scope these are the deltas of did not open (see InertAllowed).
        public bool Inert;

        public static Counters Now() => new Counters
        {
            Escaped = C(EscapedCloses),
            GcFolds = C(EscapedGcFolds),
            Store = C(EscapesStore),
            Handle = C(EscapesHandle),
            Sync = C(EscapesSyncBlock),
            Resets = C(RegionsResetAtClose),
            Violations = C(ViolatingCloses),
            Spills = C(7) + C(8),
        };

        public Counters Since(Counters before) => new Counters
        {
            Escaped = Escaped - before.Escaped,
            GcFolds = GcFolds - before.GcFolds,
            Store = Store - before.Store,
            Handle = Handle - before.Handle,
            Sync = Sync - before.Sync,
            Resets = Resets - before.Resets,
            Violations = Violations - before.Violations,
            Spills = Spills - before.Spills,
        };

        public override string ToString() =>
            $"42={Escaped} 46={GcFolds} 43={Store} 44={Handle} 45={Sync} 32={Resets} 37={Violations} 7+8={Spills}";
    }

    // Runs one scope with the given body and returns the counter deltas.
    private static Counters One(Body body, int seed, Outside outside, out long result)
    {
        Counters before = Counters.Now();
        result = Scoped(body, seed, outside);
        Counters d = Counters.Now().Since(before);
        d.Inert = s_lastInert;
        Console.WriteLine($"RUN {s_test}: {d}{(d.Inert ? " (the enter was inert by the wrong-hint bound or a background GC)" : "")}");
        return d;
    }

    // An escaping scope: folded once (at close, or at the start of a GC while
    // open), not reset, and its first escape counted under 'kind' (or any
    // kind when kind is 0).
    private static void CheckEscaped(Counters d, int kind)
    {
        Check(d.Resets == 0, $"an escaping scope was reset: {d}");
        if (d.Inert)
        {
            // No scope opened: nothing can have folded.
            return;
        }
        if (s_stress && (d.Escaped + d.GcFolds == 0))
        {
            // A GC spilled the scope before the escape: it must have folded.
            Check(d.Spills >= 1, $"an escaping scope neither folded as escaped nor spilled: {d}");
            return;
        }
        Check(d.Escaped + d.GcFolds == 1, $"expected one escaped fold, got {d}");
        long kinds = d.Store + d.Handle + d.Sync;
        Check(kinds >= 1, $"no escape kind was counted: {d}");
        switch (kind)
        {
            case EscapesStore: Check(d.Store >= 1, $"expected a store escape (43): {d}"); break;
            case EscapesHandle: Check(d.Handle >= 1, $"expected a handle escape (44): {d}"); break;
            case EscapesSyncBlock: Check(d.Sync >= 1, $"expected a sync block escape (45): {d}"); break;
        }
    }

    private static void CheckReset(Counters d)
    {
        Check(d.Escaped + d.GcFolds == 0, $"a scope without an escape was folded as escaped: {d}");
        Check(s_stress || (d.Resets == 1), $"expected the scope to be reset: {d}");
        Check(!d.Inert || (d.Resets == 0), $"an enter was inert and a region was reset: {d}");
    }

    // Runs later scopes that reuse regions and a full GC, so a wrongly reset
    // escaped object would be overwritten or lost.
    private static void Churn(Outside outside)
    {
        long expected = Graph(7, 200);
        for (int i = 0; i < Math.Max(2, 20 / s_div); i++)
        {
            Check(Scoped(Body.Graph, 7, outside) == expected, "a later scope had a wrong checksum");
        }
        GC.Collect();
        for (int i = 0; i < Math.Max(1, 5 / s_div); i++)
        {
            Check(Scoped(Body.Graph, 7, outside) == expected, "a later scope had a wrong checksum after GC");
        }
    }

    // ---------------------------------------------------------------------
    // Sub-tests.

    private static void TestStatic()
    {
        var outside = NewOutside();
        Counters d = One(Body.StoreStatic, 101, outside, out _);
        CheckEscaped(d, EscapesStore);
        Churn(outside);
        Check(Intact(s_static, 101), "the object stored into a static is not intact");
        s_static = null;
    }

    private static void TestGen0Object()
    {
        var outside = NewOutside();
        // Under GC stress a stress GC may already have promoted the holder.
        Check(s_stress || (GC.GetGeneration(outside.Holder) == 0), "the holder is not in gen0");
        Counters d = One(Body.StoreField, 202, outside, out _);
        CheckEscaped(d, EscapesStore);
        Churn(outside);
        Check(Intact(outside.Holder.Ref, 202), "the object stored into a gen0 object is not intact");
    }

    private static void TestSameScope()
    {
        var outside = NewOutside();
        Scoped(Body.Graph, 1, outside);
        Counters d = One(Body.SameScope, 303, outside, out long r);
        Check(r == 303 + 304 + 303, $"checksum {r}");
        CheckReset(d);
    }

    private static void TestArrayCopy()
    {
        var outside = NewOutside();
        Counters d = One(Body.ArrayCopy, 404, outside, out long r);
        Check(r == outside.Array.Length, "copy length");
        CheckEscaped(d, EscapesStore);
        Churn(outside);
        for (int i = 0; i < outside.Array.Length; i++)
        {
            Check(Intact(outside.Array[i] as Node, 404 + i), $"copied element {i} is not intact");
        }
    }

    private static void TestInterlocked()
    {
        var outside = NewOutside();
        s_cas = null;
        Counters d = One(Body.Interlocked, 505, outside, out long r);
        Check(r == 1, "CompareExchange did not store");
        CheckEscaped(d, EscapesStore);
        Churn(outside);
        Check(Intact(s_cas, 505), "the object stored by CompareExchange is not intact");
        s_cas = null;
    }

    private static void TestListGrowth()
    {
        var outside = NewOutside();
        Scoped(Body.Graph, 1, outside);
        long expected = ListGrowth(606, 3000);
        Counters d = One(Body.ListGrowth, 606, outside, out long r);
        Check(r == expected, $"checksum {r} != {expected}");
        CheckReset(d);
    }

    private static void TestGCHandleNormal()
    {
        var outside = NewOutside();
        Counters d = One(Body.HandleNormal, 707, outside, out _);
        CheckEscaped(d, EscapesHandle);
        Churn(outside);
        GCHandle h = GCHandle.FromIntPtr(s_handle);
        Check(Intact(h.Target as Node, 707), "the object in the normal handle is not intact");
        h.Free();
        s_handle = 0;
    }

    private static void TestGCHandleWeak()
    {
        var outside = NewOutside();
        Counters d = One(Body.HandleWeak, 808, outside, out _);
        CheckEscaped(d, EscapesHandle);
        GCHandle h = GCHandle.FromIntPtr(s_handle);
        object t = h.Target;
        Check(t == null || Intact(t as Node, 808), "the object in the weak handle is not intact");
        t = null;
        Churn(outside);
        t = h.Target;
        Check(t == null || Intact(t as Node, 808), "the object in the weak handle is not intact after churn");
        h.Free();
        s_handle = 0;
    }

    private static void TestWeakReference()
    {
        var outside = NewOutside();
        Counters d = One(Body.WeakRef, 909, outside, out _);
        CheckEscaped(d, EscapesHandle);
        object t = outside.Weak.Target;
        Check(t == null || Intact(t as Node, 909), "the WeakReference target is not intact");
        t = null;
        Churn(outside);
        t = outside.Weak.Target;
        Check(t == null || Intact(t as Node, 909), "the WeakReference target is not intact after churn");
    }

    private static void TestConditionalWeakTable()
    {
        var outside = NewOutside();
        Counters d = One(Body.Cwt, 1010, outside, out _);
        CheckEscaped(d, 0);
        Churn(outside);
        foreach (KeyValuePair<Node, Node> kv in outside.Table)
        {
            Check(Intact(kv.Key, 1010) && Intact(kv.Value, 1011), "a table entry is not intact");
        }
    }

    private static void TestLock()
    {
        var outside = NewOutside();
        Counters d = One(Body.Lock, 1111, outside, out _);
        CheckEscaped(d, 0);
        Churn(outside);
    }

    private static void TestGen2()
    {
        var outside = NewOutside();
        GC.Collect();
        GC.Collect();
        Check(GC.GetGeneration(outside.Holder) == 2, "the holder did not reach gen2");
        Counters d = One(Body.Gen2, 1212, outside, out long r);
        Check(r == 1212, $"field read inside the scope: {r}");
        CheckEscaped(d, EscapesStore);
        GC.Collect(0);
        Check(Intact(outside.Holder.Ref, 1212), "the object stored into a gen2 object is not intact after GC.Collect(0)");
        Churn(outside);
        Check(Intact(outside.Holder.Ref, 1212), "the object stored into a gen2 object is not intact after churn");
    }

    // ---------------------------------------------------------------------
    // Several threads run scopes; about 5% of them store a scope object into a
    // shared array allocated outside. Every escaped object must survive, and
    // every escaping scope must be folded as escaped exactly once.

    private const int Threads = 4;
    private static int ScopesPerThread = 2000;

    private sealed class ThreadsState
    {
        public long Failures;
        public long Escaping;
        public string FirstFailure;
    }

    private static void TestThreads()
    {
        var shared = new Node[Threads * ScopesPerThread];
        long expected = Graph(31, 50);
        GC.Collect();
        Counters before = Counters.Now();

        var state = new ThreadsState();
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() => ThreadBody(id, shared, expected, state));
            threads[t].Start();
        }
        foreach (Thread t in threads)
        {
            t.Join();
        }

        Counters d = Counters.Now().Since(before);
        Console.WriteLine($"RUN threads: escaping={state.Escaping} {d}");
        Check(state.Failures == 0, $"{state.Failures} failures; first: {state.FirstFailure}");
        // Under stress a GC may spill an escaping scope first (no escaped fold).
        Check((d.Escaped + d.GcFolds == state.Escaping) || (s_stress && (d.Escaped + d.GcFolds <= state.Escaping)),
            $"42+46 grew by {d.Escaped + d.GcFolds}, expected the {state.Escaping} escaping scopes");

        GC.Collect();
        long present = 0;
        for (int t = 0; t < Threads; t++)
        {
            for (int i = 0; i < ScopesPerThread; i++)
            {
                Node n = shared[(t * ScopesPerThread) + i];
                if (n != null)
                {
                    present++;
                    Check(Intact(n, ThreadValue(t, i)), $"escaped object of thread {t} scope {i} is not intact");
                }
            }
        }
        Check(present == state.Escaping, $"{present} escaped objects found, expected {state.Escaping}");
    }

    private static long ThreadValue(int t, int i) => (t * 1_000_000L) + i;

    private static void ThreadBody(int id, Node[] shared, long expected, ThreadsState state)
    {
        try
        {
            var rng = new Random(1234 + id);
            long bad = 0, escaping = 0;
            for (int i = 0; i < ScopesPerThread; i++)
            {
                // One scope in 20 escapes, on a fixed schedule: random 5 % put
                // 3 escapes in some window of 16 closes, which the wrong-hint
                // bound (more than 2 of 16 folded) pauses.
                bool escape = (i % 20) == 3;
                if (escape)
                {
                    escaping++;
                }
                if (ThreadScope(id, i, escape, shared) != expected)
                {
                    bad++;
                }
            }
            Interlocked.Add(ref state.Escaping, escaping);
            if (bad != 0)
            {
                Interlocked.Add(ref state.Failures, bad);
                Interlocked.CompareExchange(ref state.FirstFailure, "thread " + id + ": checksum mismatch", null);
            }
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref state.Failures);
            Interlocked.CompareExchange(ref state.FirstFailure, "thread " + id + ": " + e, null);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ThreadScope(int id, int i, bool escape, Node[] shared)
    {
        bool entered = s_enter();
        bool inert = !entered && InertAllowed();
        long result = ThreadWork(id, i, escape, shared);
        if (entered)
        {
            s_exit();
        }
        return (entered || inert) ? result : long.MinValue;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long ThreadWork(int id, int i, bool escape, Node[] shared)
    {
        long sum = Graph(31, 50);
        if (escape)
        {
            shared[(id * ScopesPerThread) + i] = MakeNode(ThreadValue(id, i));
        }
        return sum;
    }
}
