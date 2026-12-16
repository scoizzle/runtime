// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes with and without the escape-recording write barrier (experimental GC prototype).
//
// Scopes reset only with escape recording on every store path. Without the copied write barrier
// (DOTNET_UseGCWriteBarrierCopy=0) compiled stores use RhpAssignRef/RhpCheckedAssignRef, which record no
// escape and, before the process's first GC, set no card for an arena reference stored into an older
// object: a scope that opened there and folded at close published its object as gen0 under an uncarded
// holder, and the next gen0 GC freed it (40 of 40 fresh processes read a freed object). So with the copy
// off no scope may open at all.
//
// The program stores a payload allocated in a scope into a holder outside it (gen2, gen1, LOH and POH
// holders; field, array element, Interlocked.CompareExchange, Volatile.Write, by-ref local, struct copy,
// Array.Copy and Span.CopyTo stores), closes the scope, runs two gen0 GCs and a gen1 GC, allocates garbage
// so that freed memory is reused, and reads the payload back. First, from the process's start, every
// LOH and POH store happens before any GC (the window above); then the same stores in a loop after GCs.
//   DOTNET_UseGCWriteBarrierCopy=0: no scope opens and nothing is lost.
//   otherwise (the copy on, the default): scopes open and nothing is lost.
// Scopes off (no DOTNET_GCArenaScopes=1, or gcConservative): nothing opens and nothing is lost.
// Workstation and server GC alike.
// Every storing scope folds (its object escapes), so each is followed by seven control scopes that
// reset: the product's wrong-hint bound (gc_heap::arena_note_close) pauses a thread more than 2 of whose
// last 16 closes folded, and with this mix at most 2 of any 16 closes fold. The test fails if any enter was made inert by
// that bound (counter 74), so a paused run cannot pass by exercising fewer stores.
// Exits 100 when that holds. Usage: ArenaBarrierCopyOff [iterations per (holder, kind) of the loop; 40]
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class Payload
{
    public long Value;
    public long[] Data;
}

internal struct Pair
{
    public object A;
    public object B;
    public long N;
}

internal sealed class Holder
{
    public object F;
    public Pair P;
    public object[] Arr = new object[4];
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
    private const int WrongHintInert = 74;

    private static readonly string[] Kinds = { "field", "array-element", "interlocked-cmpxchg", "volatile-write", "byref-local", "struct-copy", "array-copy", "span-copyto" };
    private static readonly string[] HolderNames = { "gen2", "gen1", "loh", "poh" };

    private static long s_sink;

    private static Payload NewPayload(long v)
    {
        var p = new Payload { Value = v, Data = new long[8] };
        for (int i = 0; i < 8; i++)
        {
            p.Data[i] = v * 31 + i;
        }
        return p;
    }

    private static bool Good(object o, long v)
    {
        if (o is not Payload p || p.Value != v || p.Data == null || p.Data.Length != 8)
        {
            return false;
        }
        for (int i = 0; i < 8; i++)
        {
            if (p.Data[i] != v * 31 + i)
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Garbage(int n)
    {
        for (int i = 0; i < n; i++)
        {
            s_sink += new long[6].Length;
        }
    }

    // The store, by kind, into slot 0 of an array holder or into the holder object (for array holders the
    // struct copy is an element store).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Store(string kind, Holder h, object[] arr, object v)
    {
        switch (kind)
        {
            case "field": if (arr != null) { arr[0] = v; } else { h.F = v; } break;
            case "array-element": (arr ?? h.Arr)[0] = v; break;
            case "interlocked-cmpxchg":
                if (arr != null) { Interlocked.CompareExchange(ref arr[0], v, null); } else { Interlocked.CompareExchange(ref h.F, v, null); }
                break;
            case "volatile-write": if (arr != null) { Volatile.Write(ref arr[0], v); } else { Volatile.Write(ref h.F, v); } break;
            case "byref-local":
                {
                    ref object r = ref (arr != null ? ref arr[0] : ref h.F);
                    r = v;
                    break;
                }
            case "struct-copy":
                {
                    Pair p = new Pair { A = v, B = v, N = 7 };
                    if (arr != null) { arr[0] = v; } else { h.P = p; }
                    break;
                }
            case "array-copy":
                {
                    object[] src = { v };
                    Array.Copy(src, 0, arr ?? h.Arr, 0, 1);
                    break;
                }
            case "span-copyto":
                {
                    object[] src = { v };
                    src.AsSpan().CopyTo((arr ?? h.Arr).AsSpan(0, 1));
                    break;
                }
        }
    }

    private static object Load(string kind, Holder h, object[] arr)
    {
        if (arr != null)
        {
            return arr[0];
        }
        return kind switch
        {
            "field" or "interlocked-cmpxchg" or "volatile-write" or "byref-local" => h.F,
            "struct-copy" => h.P.A,
            _ => h.Arr[0],
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ScopedStore(string kind, Holder h, object[] arr, long v)
    {
        bool entered = s_enter();
        Garbage(20);
        Store(kind, h, arr, NewPayload(v));
        Garbage(20);
        if (entered)
        {
            s_exit();
        }
        for (int k = 0; k < 7; k++)
        {
            ControlScope();
        }
        return entered;
    }

    // Nothing escapes and nothing is kept: the scope resets. Its objects are
    // passed to a method that is not inlined, so the JIT cannot allocate them
    // on the stack (a scope that allocates nothing on the heap closes empty,
    // and an empty close does not count as a reset).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlScope()
    {
        bool entered = s_enter();
        for (int i = 0; i < 20; i++)
        {
            Touch(new long[6]);
        }
        if (entered)
        {
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    private static (Holder H, object[] Arr) MakeHolder(string name)
    {
        switch (name)
        {
            case "gen2":
                {
                    var h = new Holder();
                    GC.Collect(); GC.Collect();
                    return (h, null);
                }
            case "gen1":
                {
                    var h = new Holder();
                    GC.Collect(0);
                    return (h, null);
                }
            case "loh": return (null, new object[20000]);
            default: return (null, GC.AllocateArray<object>(16, pinned: true));
        }
    }

    private static int Main(string[] args)
    {
        // Before anything else: no GC may have run when these stores happen.
        int gcsAtStart = GC.CollectionCount(0);
        var loh = new object[Kinds.Length][];
        var poh = new object[Kinds.Length][];
        for (int k = 0; k < Kinds.Length; k++)
        {
            loh[k] = new object[20000];
            poh[k] = GC.AllocateArray<object>(16, pinned: true);
        }
        long openedFresh = 0;
        for (int k = 0; k < Kinds.Length; k++)
        {
            openedFresh += ScopedStore(Kinds[k], null, loh[k], 1000 + k) ? 1 : 0;
            openedFresh += ScopedStore(Kinds[k], null, poh[k], 2000 + k) ? 1 : 0;
        }
        bool noGcBefore = GC.CollectionCount(0) == gcsAtStart;
        GC.Collect(0); GC.Collect(0); GC.Collect(1);
        Garbage(200000);
        long lostFresh = 0;
        for (int k = 0; k < Kinds.Length; k++)
        {
            if (!Good(loh[k][0], 1000 + k)) { lostFresh++; Console.WriteLine($"LOST fresh loh {Kinds[k]}"); }
            if (!Good(poh[k][0], 2000 + k)) { lostFresh++; Console.WriteLine($"LOST fresh poh {Kinds[k]}"); }
        }

        int iterations = (args.Length > 0) ? int.Parse(args[0]) : 40;
        long openedLoop = 0, lostLoop = 0;
        foreach (string holderName in HolderNames)
        {
            foreach (string kind in Kinds)
            {
                for (int i = 0; i < iterations; i++)
                {
                    var (h, arr) = MakeHolder(holderName);
                    long v = (i + 1) * 1000003L + kind.Length;
                    openedLoop += ScopedStore(kind, h, arr, v) ? 1 : 0;
                    GC.Collect(0); GC.Collect(0); GC.Collect(1);
                    Garbage(3000);
                    if (!Good(Load(kind, h, arr), v))
                    {
                        lostLoop++;
                        Console.WriteLine($"LOST loop {holderName} {kind} iteration {i}");
                    }
                    GC.KeepAlive(h);
                    GC.KeepAlive(arr);
                }
            }
        }

        bool copyOff = Environment.GetEnvironmentVariable("DOTNET_UseGCWriteBarrierCopy") == "0";
        bool scopesOn = Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
                        Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0";
        bool expectOpen = scopesOn && !copyOff;
        int freshStores = 2 * Kinds.Length, loopStores = HolderNames.Length * Kinds.Length * iterations;
        string summary = $"copyOff={copyOff} scopesOn={scopesOn} fresh: no GC before the stores={noGcBefore} opened={openedFresh}/{freshStores} lost={lostFresh}; " +
                         $"loop: opened={openedLoop}/{loopStores} lost={lostLoop}";
        long inert = s_counter(WrongHintInert);
        summary += $"; wrongHintInert(c74)={inert}";
        string failure = null;
        if (inert != 0)
        {
            failure = "the wrong-hint bound made enters inert (the test must keep at most 2 of any 16 closes folding)";
        }
        else if (!noGcBefore)
        {
            failure = "a GC ran before the fresh stores";
        }
        else if (lostFresh + lostLoop != 0)
        {
            failure = "objects were lost";
        }
        else if (!expectOpen && (openedFresh + openedLoop != 0))
        {
            failure = copyOff ? "a scope opened without the escape-recording barrier" : "a scope opened with scopes off";
        }
        else if (expectOpen && (openedFresh != freshStores || openedLoop != loopStores))
        {
            failure = "a scope did not open with escape recording on";
        }
        Console.WriteLine((failure == null ? "PASS " : "FAIL: " + failure + "; ") + summary);
        return failure == null ? 100 : 1;
    }
}
