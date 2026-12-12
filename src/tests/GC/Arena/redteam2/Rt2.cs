// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Second, independent red team for arena safe reset (GCArenaSafeReset).
// Harness: binds the internal scope API by reflection, runs one attack per
// sub-test, and records the arena counters around the attack's own scope.
//
// Verdicts:
//   BROKEN  the scope reset (counter 32 advanced) and an object allocated in
//           it is still reachable with wrong contents after churn scopes
//           reused its memory (or the process crashed).
//   HELD    the scope folded (no reset), so the object stayed valid.
//   RESETOK the scope reset and the object is still intact, because no
//           reference to it survived.
//   SKIP    the test's precondition (an environment switch) is not met.
//
// Corruption is judged by content, never by the oracle. Exit 100 means
// nothing broke.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;

internal enum Verdict
{
    Held,
    ResetOk,
    Broken,
    Skip,
}

internal readonly struct Outcome
{
    public readonly Verdict Verdict;
    public readonly string Detail;
    public readonly string Counters;

    public Outcome(Verdict verdict, string detail, string counters)
    {
        Verdict = verdict;
        Detail = detail ?? "";
        Counters = counters ?? "";
    }
}

internal readonly struct Snap
{
    // Counter ids (contract with the GC; gc/gcpriv.h).
    public readonly long Open;        // 0
    public readonly long Closed;      // 2
    public readonly long Reset;       // 32
    public readonly long Escaped;     // 42
    public readonly long EscStore;    // 43
    public readonly long EscHandle;   // 44
    public readonly long EscSync;     // 45
    public readonly long EscGcFold;   // 46
    public readonly long Folded;      // 47
    public readonly long StackHits;   // 48
    public readonly long StackClear;  // 49
    public readonly long RootFold;    // 50
    public readonly long Skipped;     // 51
    public readonly long MissRoot;    // 52
    public readonly long MissOther;   // 53
    public readonly long Cached;      // 58
    public readonly long Fills;       // 59

    private Snap(long[] c)
    {
        Open = c[0]; Closed = c[2]; Reset = c[32]; Escaped = c[42];
        EscStore = c[43]; EscHandle = c[44]; EscSync = c[45]; EscGcFold = c[46];
        Folded = c[47]; StackHits = c[48]; StackClear = c[49]; RootFold = c[50];
        Skipped = c[51]; MissRoot = c[52]; MissOther = c[53]; Cached = c[58]; Fills = c[59];
    }

    public static Snap Take() => new Snap(Harness.Counters);

    public string Delta(Snap after)
    {
        var s = new StringBuilder();
        void Add(string name, long from, long to)
        {
            long d = to - from;
            if (d != 0)
            {
                if (s.Length != 0) s.Append(' ');
                s.Append(name).Append('=').Append(d);
            }
        }
        Add("32", Reset, after.Reset);
        Add("42", Escaped, after.Escaped);
        Add("43", EscStore, after.EscStore);
        Add("44", EscHandle, after.EscHandle);
        Add("45", EscSync, after.EscSync);
        Add("46", EscGcFold, after.EscGcFold);
        Add("47", Folded, after.Folded);
        Add("48", StackHits, after.StackHits);
        Add("49", StackClear, after.StackClear);
        Add("50", RootFold, after.RootFold);
        Add("51", Skipped, after.Skipped);
        Add("52", MissRoot, after.MissRoot);
        Add("53", MissOther, after.MissOther);
        Add("58", Cached, after.Cached);
        Add("59", Fills, after.Fills);
        return s.Length == 0 ? "-" : s.ToString();
    }
}

internal static class Harness
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    public static bool Active { get; private set; }
    public static bool Safe { get; private set; }

    public static long C(int id) => s_getCounter(id);

    public static long[] Counters
    {
        get
        {
            var c = new long[64];
            for (int i = 0; i < c.Length; i++) c[i] = s_getCounter(i);
            return c;
        }
    }

    public static void Init()
    {
        Active = Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
                 Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1" &&
                 GCSettings.IsServerGC == false;
        Safe = Active &&
               Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1" &&
               Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1";
    }

    // Runs one body in a scope. Returns whether the scope opened. The body
    // returns nothing, so the JIT holds no reference from it here.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool Scoped(Action body, nuint hint)
    {
        bool entered = s_enterSized(hint);
        body();
        if (entered)
        {
            s_exit();
        }
        return entered;
    }

    // For attacks that need a reference live in the frame that calls the exit.
    public static bool Enter(nuint hint) => s_enterSized(hint);

    public static void Exit() => s_exit();
}

internal sealed class Node
{
    public long Value;
    public Node Next;
    public byte[] Data;

    public Node() { }

    public Node(long value, int dataLen, byte fill)
    {
        Value = value;
        Next = this;
        Data = new byte[dataLen];
        Data[0] = fill;
    }
}

// A victim with no array field: the only reference stored while a scope is
// open is the one in the frame, so a cross-region escape cannot mask the
// close check.
internal sealed class DynNode
{
    public long Value;
    public DynNode Next;

    public DynNode()
    {
        Next = this;
    }
}

internal sealed class Filler
{
    public long Value;
    public Filler Next;
    public byte[] Data;}

internal static class Victim
{
    public const int DataLen = 317;
    public const byte DataByte = 0x5A;

    public static Node Make(long tag)
    {
        var n = new Node(tag, DataLen, DataByte);
        n.Next = n;
        return n;
    }

    // null when the victim is intact.
    public static string Check(Node n, long tag)
    {
        if (n == null) return "reference is null";
        if (n.Value != tag) return $"Value {n.Value:X} != {tag:X} (address reused)";
        if (n.Data == null) return "Data is null";
        if (n.Data.Length != DataLen) return $"Data.Length {n.Data.Length} != {DataLen}";
        if (n.Data[0] != DataByte) return $"Data[0] {n.Data[0]:X} != {DataByte:X}";
        if (!ReferenceEquals(n.Next, n)) return "Next no longer self";
        return null;
    }
}

internal static class World
{
    private static long s_sink;

    public static void ResetSink() => s_sink = 0;
    public static long Sink => s_sink;

    // Allocates fillers in the scope so the thread's cached arena region is
    // reused and overwritten. No reference to a scope object is kept: the
    // scopes are meant to reset.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static void Fill(int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            var f = new Filler();
            f.Value = 0x7111_0000_0000_0000L + i;
            f.Data = new byte[401];
            f.Data[0] = 0x77;
            f.Next = f;
            sum += f.Value + f.Data[0] + (ReferenceEquals(f.Next, f) ? 1 : 0);
        }
        s_sink += sum;
    }

    // 8 scopes, each allocating enough to overwrite the cached region's start.
    public static void Churn(int scopes = 8, int perScope = 400)
    {
        for (int i = 0; i < scopes; i++)
        {
            Harness.Scoped(FillBody, 64 * 1024);
        }
    }

    private static readonly Action FillBody = () => Fill(400);
}
