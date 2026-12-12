// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope misuse and feature-interaction test (experimental GC prototype).
//
// Each case misuses the scope API (exit without enter, double exit, deep
// nesting, an exception or a thread end that skips the exit, an exit on
// another thread, enters in a finalizer, a static constructor, a lock or a
// stackalloc frame, extreme size hints) or uses a runtime feature inside a
// scope that may keep a reference to a scope object (GC.Collect, no-GC
// regions, large, pinned and uninitialized arrays, finalizable objects,
// fixed, GC handles of every kind, DependentHandle, ConditionalWeakTable,
// hash codes, Monitor, string.Intern, Thread.Start, ThreadLocal, AsyncLocal,
// a static event). Every case prints one line:
//
//   CASE <name> outcome=<what the runtime did> PASS|FAIL <why>
//
// where the outcome lists the counter deltas of the case: reset (32), fold
// (6: regions folded at exit; 42: escaped close; 47: close check fold; 46:
// escaped fold at a GC), spill (7: cap, 8: GC), inert (3: inert enters),
// noop (none of these), and exception=<type> when the API threw. A case
// passes when every object it keeps (or that the runtime keeps for it) reads
// back intact right after the close, after 1,000 more scopes and after a
// blocking GC, and when allocation and a forced GC.Collect() still work
// afterwards. The outcome itself is reported, not asserted: under safe reset
// (DOTNET_GCArenaSafeReset=1) a scope whose object stays reachable must not
// be reset, and the detectors (DOTNET_GCArenaVerifyClose=1 or
// DOTNET_GCArenaPoisonReset=2) abort the process if one is.
//
// Exits 100 when every case passed. --only <case> runs one case; --list
// prints the case names.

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
    public byte[] Data;
    public string Text;
    public Node Next;
}

internal sealed class Finalizable
{
    public Node Payload;
    public long Expected;

    ~Finalizable()
    {
        Program.s_finalizedOk = Program.Intact(Payload, Expected);
        Program.s_finalized = true;
    }
}

internal sealed class EnteringFinalizer
{
    ~EnteringFinalizer()
    {
        Program.FinalizerScope();
    }
}

internal static class CctorScope
{
    public static readonly Node Value;
    public static readonly bool Entered;

    static CctorScope()
    {
        Entered = Program.Enter(0);
        Value = Program.Make(8);
        if (Entered)
        {
            Program.Exit();
        }
    }
}

internal static unsafe class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private static long C(int id) => s_getCounter(id);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool Enter(nuint hint) => (hint == 0) ? s_enter() : s_enterSized(hint);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Exit() => s_exit();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Node Make(long value)
    {
        var n = new Node { Value = value, Data = new byte[24], Text = "n" + value };
        n.Data[(int)(value % 24)] = (byte)value;
        return n;
    }

    public static bool Intact(Node n, long value) =>
        (n != null) && (n.Value == value) && (n.Data != null) && (n.Data.Length == 24) &&
        (n.Data[(int)(value % 24)] == (byte)value) && (n.Text == "n" + value);

    // ---------------------------------------------------------------------
    // Shared state of the cases (all allocated outside scopes unless noted).

    public static volatile bool s_finalized;
    public static volatile bool s_finalizedOk;
    private static Node s_static;
    private static Node s_finalizerNode;
    private static bool s_finalizerEntered;
    private static object s_lockObj = new object();
    private static object s_obj;
    private static GCHandle s_handle1, s_handle2;
    private static DependentHandle s_dependent;
    private static object s_primary = new object();
    private static readonly ConditionalWeakTable<object, Node> s_cwt = new ConditionalWeakTable<object, Node>();
    private static readonly object s_cwtKey = new object();
    private static int s_hash;
    private static string s_internUnique;
    private static ManualResetEventSlim s_gate;
    private static volatile bool s_threadOk;
    private static Thread s_thread;
    private static readonly ThreadLocal<Node> s_threadLocal = new ThreadLocal<Node>();
    private static readonly AsyncLocal<Node> s_asyncLocal = new AsyncLocal<Node>();
    private static event Action<long> s_event;
    private static long s_eventSum;
    private static long s_cap;

    // Set by a case after its scope closed: reads back what must stay alive.
    private static Func<bool> s_check;
    // Extra detail a case adds to its outcome.
    private static string s_note;
    // Run after the checks (frees what the case allocated).
    private static Action s_cleanup;

    private static readonly int[] s_ids = { 1, 2, 3, 6, 7, 8, 32, 42, 46, 47, 64 };

    private static long[] Snapshot()
    {
        long[] v = new long[s_ids.Length];
        for (int i = 0; i < s_ids.Length; i++)
        {
            v[i] = C(s_ids[i]);
        }
        return v;
    }

    private static string Outcome(long[] before)
    {
        long[] after = Snapshot();
        var parts = new List<string>();
        long D(int id) => after[Array.IndexOf(s_ids, id)] - before[Array.IndexOf(s_ids, id)];
        if (D(32) > 0) parts.Add("reset x" + D(32));
        if (D(42) > 0) parts.Add("fold(escape) x" + D(42));
        if (D(47) > 0) parts.Add("fold(close-check) x" + D(47));
        if (D(46) > 0) parts.Add("fold(escape-at-gc) x" + D(46));
        if (D(6) > 0) parts.Add("regions-folded-at-exit " + D(6));
        if (D(7) > 0) parts.Add("spill(cap) " + D(7));
        if (D(8) > 0) parts.Add("spill(gc) " + D(8));
        if (D(3) > 0) parts.Add("inert x" + D(3));
        if (parts.Count == 0) parts.Add("noop");
        parts.Add($"opened={D(1)} closed={D(2)}");
        if (D(64) > 0) parts.Add("quarantined=" + D(64));
        return string.Join(",", parts).Replace(' ', '_');
    }

    // ---------------------------------------------------------------------
    // Plumbing: a clean scope (nothing escapes), used for the 1,000 later scopes.

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long GraphBody(int seed)
    {
        Node head = null;
        for (int i = 0; i < 60; i++)
        {
            head = new Node { Value = seed + i, Next = head, Data = new byte[16] };
        }
        long sum = 0;
        for (Node n = head; n != null; n = n.Next)
        {
            sum += n.Value + n.Data.Length;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CleanScope(int seed)
    {
        bool entered = Enter(16 * 1024);
        long r = GraphBody(seed);
        if (entered)
        {
            Exit();
        }
        return r;
    }

    // What every case checks after it ran: the kept objects right after the
    // close, after 1,000 more scopes and after a blocking GC; then allocation
    // and a forced GC still work.
    private static string After()
    {
        Func<bool> check = s_check;
        if ((check != null) && !check())
        {
            return "a kept object is not intact right after the close";
        }
        long expected = GraphBody(5);
        for (int i = 0; i < 1000; i++)
        {
            if (CleanScope(5) != expected)
            {
                return "a later scope had a wrong checksum";
            }
        }
        if ((check != null) && !check())
        {
            return "a kept object is not intact after 1,000 more scopes";
        }
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if ((check != null) && !check())
        {
            return "a kept object is not intact after a GC";
        }
        var list = new List<Node>();
        for (int i = 0; i < 2000; i++)
        {
            list.Add(Make(i));
        }
        GC.Collect();
        for (int i = 0; i < list.Count; i++)
        {
            if (!Intact(list[i], i))
            {
                return "allocation after the case is broken";
            }
        }
        return null;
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
            else if (args[i] == "--list")
            {
                only = "--list";
            }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        s_cap = 0x4000000;
        string capText = Environment.GetEnvironmentVariable("DOTNET_GCArenaMaxSize");
        if (!string.IsNullOrEmpty(capText))
        {
            if (capText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                capText = capText.Substring(2);
            }
            s_cap = long.Parse(capText, System.Globalization.NumberStyles.HexNumber);
        }
        s_internUnique = "intern-" + Guid.NewGuid().ToString("N");
        s_gate = new ManualResetEventSlim(false);

        (string Name, Action Body)[] cases =
        {
            ("exit-without-enter", ExitWithoutEnter),
            ("double-exit", DoubleExit),
            ("nested-1000", Nested1000),
            ("exception-no-exit", ExceptionNoExit),
            ("thread-ends-open", ThreadEndsOpen),
            ("exit-other-thread", ExitOtherThread),
            ("enter-in-finalizer", EnterInFinalizer),
            ("enter-in-cctor", EnterInCctor),
            ("enter-in-lock", EnterInLock),
            ("enter-with-stackalloc", EnterWithStackalloc),
            ("hint-0", () => Hint(0)),
            ("hint-1", () => Hint(1)),
            ("hint-cap", () => Hint((nuint)s_cap)),
            ("hint-cap+1", () => Hint((nuint)s_cap + 1)),
            ("hint-max", () => Hint(nuint.MaxValue)),
            ("gc-collect-2-compacting", Collect2),
            ("nogc-region", NoGcRegion),
            ("loh", Loh),
            ("pinned-array", PinnedArray),
            ("uninitialized-array", UninitializedArray),
            ("finalizable", FinalizableCase),
            ("fixed", FixedCase),
            ("pinned-gchandle", PinnedHandle),
            ("weak-handles", WeakHandles),
            ("dependent-handle", DependentHandleCase),
            ("conditional-weak-table", Cwt),
            ("hashcode", HashCode),
            ("monitor", MonitorCase),
            ("string-intern", Intern),
            ("thread-start", ThreadStart),
            ("threadlocal", ThreadLocalCase),
            ("asynclocal", AsyncLocalCase),
            ("static-event", StaticEvent),
        };

        if (only == "--list")
        {
            foreach ((string name, Action _) in cases)
            {
                Console.WriteLine(name);
            }
            return 100;
        }

        // Warm up every path outside any scope.
        CleanScope(1);
        GraphBody(1);
        _ = Make(1).Text;
        GC.Collect();

        int run = 0, failed = 0;
        foreach ((string name, Action body) in cases)
        {
            if ((only != null) && (name != only))
            {
                continue;
            }
            run++;
            s_check = null;
            s_note = null;
            s_cleanup = null;
            long[] before = Snapshot();
            string exception = null;
            try
            {
                body();
            }
            catch (Exception e)
            {
                exception = e.GetType().Name;
            }
            // A case may leave a scope open on purpose; close it so the
            // next case starts clean (and say so).
            if (C(0) != 0)
            {
                Exit();
                s_note = (s_note == null ? "" : s_note + ";") + "left-open-closed-by-runner";
            }
            string outcome = Outcome(before);
            if (exception != null)
            {
                outcome += ",exception=" + exception;
            }
            if (s_note != null)
            {
                outcome += "," + s_note;
            }
            string failure = After();
            s_cleanup?.Invoke();
            if (failure == null)
            {
                Console.WriteLine($"CASE {name} outcome={outcome} PASS");
            }
            else
            {
                failed++;
                Console.WriteLine($"CASE {name} outcome={outcome} FAIL {failure}");
            }
        }

        if (run == 0)
        {
            Console.WriteLine("FAIL: no case named " + only);
            return 1;
        }
        Console.WriteLine($"{(failed == 0 ? "PASS" : "FAIL")} cases={run} failed={failed} quarantined={C(64)}");
        return (failed == 0) ? 100 : 1;
    }

    // ---------------------------------------------------------------------
    // API misuse.

    private static void ExitWithoutEnter()
    {
        Exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DoubleExit()
    {
        bool e = Enter(0);
        Node n = Make(2);
        long v = n.Value;
        n = null;
        Exit();
        Exit();
        s_note = "entered=" + e + ",value=" + v;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Nested1000()
    {
        int entered = 0;
        Node first = null;
        for (int i = 0; i < 1000; i++)
        {
            if (Enter(i % 2 == 0 ? 0 : (nuint)4096))
            {
                entered++;
            }
            if (i == 0)
            {
                first = Make(3);
            }
        }
        for (int i = 0; i < 1000; i++)
        {
            Exit();
        }
        // first was allocated in the outermost scope and is live across the close.
        Node kept = first;
        s_check = () => Intact(kept, 3);
        s_note = "enters-true=" + entered;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Thrower(long v)
    {
        throw new ScopeException(Make(v));
    }

    private sealed class ScopeException : Exception
    {
        public Node Payload;
        public ScopeException(Node payload) : base("from the scope") { Payload = payload; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExceptionNoExit()
    {
        ScopeException caught = null;
        bool e = Enter(0);
        try
        {
            Thrower(4);
        }
        catch (ScopeException ex)
        {
            caught = ex;
        }
        // The scope is still open: these enters are nested (inert), and the
        // first exit closes the scope the exception escaped from.
        bool open = C(0) != 0;
        long expected = GraphBody(9);
        bool ok = true;
        for (int i = 0; i < 10; i++)
        {
            ok &= CleanScope(9) == expected;
        }
        GC.Collect();
        bool openAfter = C(0) != 0;
        ScopeException kept = caught;
        s_check = () => (kept != null) && (kept.Message == "from the scope") && Intact(kept.Payload, 4);
        s_note = $"entered={e},open-after-throw={open},open-after-more-scopes={openAfter},later-ok={ok}";
        if (!ok)
        {
            s_check = () => false;
        }
    }

    private static void ThreadEndsOpen()
    {
        bool e = false;
        var t = new Thread(() =>
        {
            e = Enter(0);
            s_static = Make(5);
            _ = GraphBody(5);
        });
        t.Start();
        t.Join();
        s_check = () => Intact(s_static, 5);
        s_note = "entered=" + e;
    }

    private static void ExitOtherThread()
    {
        using var entered = new ManualResetEventSlim(false);
        using var exited = new ManualResetEventSlim(false);
        bool e = false, openOnA = false, openOnB = true, openOnAAfter = false;
        Node keptByA = null;
        var a = new Thread(() =>
        {
            e = Enter(0);
            Node n = Make(6);
            entered.Set();
            exited.Wait();
            openOnAAfter = C(0) != 0;
            openOnA = openOnAAfter;
            keptByA = n;
            Exit();
        });
        var b = new Thread(() =>
        {
            entered.Wait();
            Exit();
            openOnB = C(0) != 0;
            exited.Set();
        });
        a.Start();
        b.Start();
        a.Join();
        b.Join();
        s_check = () => Intact(keptByA, 6);
        s_note = $"entered={e},A-still-open-after-B-exit={openOnA},B-open={openOnB}";
    }

    // ---------------------------------------------------------------------
    // Enters in special frames.

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FinalizerScope()
    {
        bool e = Enter(0);
        s_finalizerNode = Make(7);
        _ = GraphBody(7);
        if (e)
        {
            Exit();
        }
        s_finalizerEntered = e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeEnteringFinalizer() => _ = new EnteringFinalizer();

    private static void EnterInFinalizer()
    {
        s_finalizerNode = null;
        MakeEnteringFinalizer();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        s_check = () => Intact(s_finalizerNode, 7);
        s_note = "entered=" + s_finalizerEntered;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node ReadCctor() => CctorScope.Value;

    private static void EnterInCctor()
    {
        Node n = ReadCctor();
        s_check = () => Intact(CctorScope.Value, 8);
        s_note = "entered=" + CctorScope.Entered + ",first-read-ok=" + Intact(n, 8);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnterInLock()
    {
        long r;
        bool e;
        lock (s_lockObj)
        {
            e = Enter(0);
            r = GraphBody(9);
            if (e)
            {
                Exit();
            }
        }
        long expected = GraphBody(9);
        s_check = () => r == expected;
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnterWithStackalloc()
    {
        Span<byte> buffer = stackalloc byte[4096];
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = (byte)(i * 7);
        }
        bool e = Enter(0);
        Node n = Make(10);
        long r = GraphBody(10) + n.Value;
        n = null;
        if (e)
        {
            Exit();
        }
        bool intact = true;
        for (int i = 0; i < buffer.Length; i++)
        {
            intact &= buffer[i] == (byte)(i * 7);
        }
        long expected = GraphBody(10) + 10;
        s_check = () => intact && (r == expected);
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Hint(nuint hint)
    {
        bool e = Enter(hint);
        long r = GraphBody(11);
        Node n = Make(11);
        long v = n.Value;
        n = null;
        if (e)
        {
            Exit();
        }
        long expected = GraphBody(11);
        s_check = () => (r == expected) && (v == 11);
        s_note = "entered=" + e;
    }

    // ---------------------------------------------------------------------
    // Runtime features inside a scope.

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect2()
    {
        bool e = Enter(0);
        Node n = Make(12);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        bool insideOk = Intact(n, 12);
        Node after = Make(13);
        if (e)
        {
            Exit();
        }
        Node k1 = n, k2 = after;
        s_check = () => insideOk && Intact(k1, 12) && Intact(k2, 13);
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void NoGcRegion()
    {
        bool e = Enter(0);
        bool started = false;
        string error = null;
        Node n = null;
        try
        {
            started = GC.TryStartNoGCRegion(1024 * 1024);
            n = Make(14);
            _ = GraphBody(14);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
        }
        finally
        {
            if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
            {
                GC.EndNoGCRegion();
            }
        }
        if (e)
        {
            Exit();
        }
        Node kept = n;
        s_check = () => (error != null) || Intact(kept, 14);
        s_note = $"entered={e},started={started}" + (error != null ? ",nogc-exception=" + error : "");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Loh()
    {
        bool e = Enter(0);
        object[] big = new object[20_000];   // large object heap, outside the arena
        big[0] = Make(15);
        big[19_999] = Make(16);
        s_obj = big;
        if (e)
        {
            Exit();
        }
        s_check = () => s_obj is object[] a && Intact(a[0] as Node, 15) && Intact(a[19_999] as Node, 16);
        s_note = "entered=" + e + ",gen=" + GC.GetGeneration(big);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PinnedArray()
    {
        bool e = Enter(0);
        object[] pinned = GC.AllocateArray<object>(4, pinned: true);
        pinned[1] = Make(17);
        s_obj = pinned;
        if (e)
        {
            Exit();
        }
        s_check = () => s_obj is object[] a && Intact(a[1] as Node, 17);
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] FillUninitialized()
    {
        byte[] a = GC.AllocateUninitializedArray<byte>(4096);
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = (byte)(i + 3);
        }
        return a;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UninitializedArray()
    {
        bool e = Enter(0);
        byte[] a = FillUninitialized();
        if (e)
        {
            Exit();
        }
        byte[] kept = a;
        s_check = () =>
        {
            for (int i = 0; i < kept.Length; i++)
            {
                if (kept[i] != (byte)(i + 3)) return false;
            }
            return kept.Length == 4096;
        };
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeFinalizable()
    {
        _ = new Finalizable { Payload = Make(18), Expected = 18 };
    }

    private static void FinalizableCase()
    {
        s_finalized = false;
        s_finalizedOk = false;
        bool e = Enter(0);
        MakeFinalizable();
        if (e)
        {
            Exit();
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        bool finalized = s_finalized, ok = s_finalizedOk;
        s_check = () => !finalized || ok;
        s_note = $"entered={e},finalized={finalized},payload-ok={ok}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FixedCase()
    {
        bool e = Enter(0);
        byte[] a = new byte[64];
        bool ok;
        fixed (byte* p = a)
        {
            p[0] = 1;
            if (e)
            {
                Exit();
            }
            // Pinned local across the close.
            ok = p[0] == 1;
            p[1] = 2;
        }
        byte[] kept = a;
        s_check = () => ok && kept[0] == 1 && kept[1] == 2;
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PinnedHandleBody()
    {
        Node n = Make(19);
        s_handle1 = GCHandle.Alloc(n.Data, GCHandleType.Pinned);
        s_obj = null;
    }

    private static void PinnedHandle()
    {
        bool e = Enter(0);
        PinnedHandleBody();
        if (e)
        {
            Exit();
        }
        s_check = () =>
        {
            byte[] d = (byte[])s_handle1.Target;
            byte* p = (byte*)s_handle1.AddrOfPinnedObject();
            return (d.Length == 24) && (d[19] == 19) && (p[19] == 19);
        };
        s_note = "entered=" + e;
        s_cleanup = () => s_handle1.Free();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WeakHandlesBody()
    {
        s_handle1 = GCHandle.Alloc(Make(20), GCHandleType.Weak);
        s_handle2 = GCHandle.Alloc(Make(21), GCHandleType.WeakTrackResurrection);
    }

    private static void WeakHandles()
    {
        bool e = Enter(0);
        WeakHandlesBody();
        if (e)
        {
            Exit();
        }
        // Weak: a target may be gone after a GC, but a live one must be intact.
        object t1 = s_handle1.Target, t2 = s_handle2.Target;
        bool firstOk = (t1 == null || Intact(t1 as Node, 20)) && (t2 == null || Intact(t2 as Node, 21));
        t1 = null;
        t2 = null;
        s_check = () =>
        {
            object a = s_handle1.Target, b = s_handle2.Target;
            return firstOk && (a == null || Intact(a as Node, 20)) && (b == null || Intact(b as Node, 21));
        };
        s_note = "entered=" + e + ",targets-right-after=" + firstOk;
        s_cleanup = () => { s_handle1.Free(); s_handle2.Free(); };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DependentBody()
    {
        s_dependent = new DependentHandle(s_primary, Make(22));
    }

    private static void DependentHandleCase()
    {
        bool e = Enter(0);
        DependentBody();
        if (e)
        {
            Exit();
        }
        s_check = () => Intact(s_dependent.Dependent as Node, 22) && s_dependent.Target == s_primary;
        s_note = "entered=" + e;
        s_cleanup = () => s_dependent.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CwtBody()
    {
        s_cwt.AddOrUpdate(s_cwtKey, Make(23));
    }

    private static void Cwt()
    {
        bool e = Enter(0);
        CwtBody();
        if (e)
        {
            Exit();
        }
        s_check = () => s_cwt.TryGetValue(s_cwtKey, out Node v) && Intact(v, 23);
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void HashBody()
    {
        Node n = Make(24);
        s_hash = RuntimeHelpers.GetHashCode(n) ^ n.GetHashCode();
    }

    private static void HashCode()
    {
        bool e = Enter(0);
        HashBody();
        if (e)
        {
            Exit();
        }
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MonitorBody()
    {
        Node n = Make(25);
        long r = 0;
        lock (n)
        {
            r += n.Value;
        }
        // A hash code taken while the object is locked inflates a sync block.
        Monitor.Enter(n);
        r += RuntimeHelpers.GetHashCode(n) & 1;
        Monitor.Exit(n);
        return r;
    }

    private static void MonitorCase()
    {
        bool e = Enter(0);
        long r = MonitorBody();
        if (e)
        {
            Exit();
        }
        s_check = () => r >= 25;
        s_note = "entered=" + e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool InternBody()
    {
        string s = new string('q', 3) + s_internUnique;
        string interned = string.Intern(s);
        // True when the scope's own string went into the intern table.
        return ReferenceEquals(s, interned);
    }

    private static void Intern()
    {
        bool e = Enter(0);
        bool scopeStringInterned = InternBody();
        if (e)
        {
            Exit();
        }
        string probe = "qqq" + s_internUnique;
        s_check = () =>
        {
            string i = string.IsInterned(probe);
            return (i != null) && (i.Length == probe.Length) && (i == probe);
        };
        s_note = "entered=" + e + ",scope-string-interned=" + scopeStringInterned;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThreadStartBody()
    {
        var t = new Thread(o =>
        {
            s_gate.Wait();
            s_threadOk = Intact(o as Node, 26);
        });
        t.Start(Make(26));
        s_thread = t;
    }

    private static void ThreadStart()
    {
        s_gate.Reset();
        s_threadOk = false;
        bool e = Enter(0);
        ThreadStartBody();
        if (e)
        {
            Exit();
        }
        // The thread reads its argument only after the close, 1,000 scopes and a GC.
        long expected = GraphBody(5);
        bool ok = true;
        for (int i = 0; i < 1000; i++)
        {
            ok &= CleanScope(5) == expected;
        }
        GC.Collect();
        s_gate.Set();
        s_thread.Join();
        bool threadOk = s_threadOk;
        s_check = () => ok && threadOk;
        s_note = "entered=" + e + ",thread-read-ok=" + threadOk;
        s_thread = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThreadLocalBody() => s_threadLocal.Value = Make(27);

    private static void ThreadLocalCase()
    {
        bool e = Enter(0);
        ThreadLocalBody();
        if (e)
        {
            Exit();
        }
        s_check = () => Intact(s_threadLocal.Value, 27);
        s_note = "entered=" + e;
        s_cleanup = () => s_threadLocal.Value = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AsyncLocalBody() => s_asyncLocal.Value = Make(28);

    private static void AsyncLocalCase()
    {
        bool e = Enter(0);
        AsyncLocalBody();
        if (e)
        {
            Exit();
        }
        s_check = () => Intact(s_asyncLocal.Value, 28);
        s_note = "entered=" + e;
        s_cleanup = () => s_asyncLocal.Value = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EventBody()
    {
        Node n = Make(29);
        s_event += x => s_eventSum = n.Value + x;
    }

    private static void StaticEvent()
    {
        bool e = Enter(0);
        EventBody();
        if (e)
        {
            Exit();
        }
        s_check = () =>
        {
            s_eventSum = 0;
            s_event?.Invoke(1);
            return s_eventSum == 30;
        };
        s_note = "entered=" + e;
    }
}
