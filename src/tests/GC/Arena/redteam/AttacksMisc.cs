// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Attacks on claims G1-G3 (GCs while a scope is open, multi-region scopes,
// the cap and the large-object threshold) and M1 (misuse of the API).

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace ArenaRedTeam;

internal sealed class Holder2
{
    public object Ref;
    public long Tag;
}

internal static partial class Program
{
    // G1: a gen0 object referenced only from a scope object survives an
    // ephemeral GC inside the scope (the scope is walked as roots) and is
    // updated if it moves.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Holder2 MakeYoung(long seed) => new Holder2 { Ref = Victim.Make(seed), Tag = seed };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool GcInScope(long seed, int gen)
    {
        Holder2 young = MakeYoung(seed);          // gen0, outside the scope
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        var inScope = new Holder2 { Ref = young, Tag = seed };
        young = null;
        for (int i = 0; i < 1000; i++)
        {
            GC.KeepAlive(new byte[64]);           // churn gen0 around it
        }
        GC.Collect(gen);
        Holder2 back = (Holder2)inScope.Ref;
        bool ok = back.Tag == seed && Victim.Intact(back.Ref, seed);
        s_exit();
        Churn();
        GC.Collect(0);
        return ok && back.Tag == seed && Victim.Intact(back.Ref, seed);
    }

    // G2: a scope that spans several basic regions, with a stack reference
    // only to an object in the last region and an interior pointer into the
    // first region.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool MultiRegion(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim first = Victim.Make(seed);
        ref byte firstByte = ref first.Data[47];
        first = null;
        object filler = null;
        for (int i = 0; i < 300_000; i++)        // about 10 MB of small objects
        {
            filler = new byte[16];
        }
        GC.KeepAlive(filler);
        Victim last = Victim.Make(seed + 1);
        s_exit();
        Churn();
        return firstByte == (byte)(seed + 47) && Victim.Intact(last, seed + 1);
    }

    // G3: a large array allocated in the scope (LOH) holding a scope object.
    private static object[] s_large;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LargeHolder(long seed)
    {
        s_large = new object[20_000];             // 160 KB: LOH
        s_large[19_999] = Victim.Make(seed);
    }

    // G4: a GC on another thread while this thread opens, fills and closes
    // scopes with a reference held across the exit.
    private static Outcome GcOtherThread()
    {
        int stop = 0;
        var gcThread = new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                GC.Collect(0);
                Thread.Sleep(0);
            }
        });
        gcThread.Start();
        Snap before = Snap.Now();
        bool ok = true;
        // Alternate scopes that hold the object and scopes that do not, at
        // the same exit depth, so the per-site back-off never skips the check.
        for (int i = 0; i < 2000 && ok; i++)
        {
            ok = HeldAcrossExit(9500 + i, (i & 1) == 0);
        }
        Snap d = Snap.Now().Since(before);
        Volatile.Write(ref stop, 1);
        gcThread.Join();
        return Outcome.Of(d, ok);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool HeldAcrossExit(long seed, bool keep)
    {
        if (!s_enterSized(Hint))
        {
            return true;
        }
        Victim v = Victim.Make(seed);
        if (!keep)
        {
            v = null;
        }
        s_exit();
        if (!keep)
        {
            return true;
        }
        Churn(1);
        return Victim.Intact(v, seed);
    }

    // M1: exit called on another thread than the one that entered.
    private static Outcome WrongThreadExit()
    {
        Snap before = Snap.Now();
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(9600);
        var t = new Thread(() => s_exit());
        t.Start();
        t.Join();
        s_exit();
        Snap d = Snap.Now().Since(before);
        Churn();
        return Outcome.Of(d, Victim.Intact(v, 9600));
    }

    // M2: a nested enter (inert) whose caller ignores the result and exits
    // twice: the first exit closes the outer scope.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Victim NestedInner(long seed)
    {
        s_enterSized(Hint);                        // inert, returns false
        Victim v = Victim.Make(seed);
        s_exit();                                  // closes the outer scope
        return v;
    }

    private static Outcome UnbalancedNested()
    {
        Snap before = Snap.Now();
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = NestedInner(9700);
        Churn();
        s_exit();                                  // nothing open any more
        Snap d = Snap.Now().Since(before);
        return Outcome.Of(d, Victim.Intact(v, 9700));
    }

    // M3: a scope left open by an exception, closed later from another
    // frame, with the object returned through the exception path.
    private static Victim s_leftOpenProbe;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Victim LeaveOpen(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(seed);
        try
        {
            throw new InvalidOperationException();
        }
        finally
        {
            s_leftOpenProbe = null;
        }
    }

    private static Outcome LeftOpenByException()
    {
        Snap before = Snap.Now();
        try
        {
            LeaveOpen(9800);
        }
        catch (InvalidOperationException)
        {
        }
        Victim v = Victim.Make(9801);              // still inside the open scope
        s_exit();
        Snap d = Snap.Now().Since(before);
        Churn();
        return Outcome.Of(d, Victim.Intact(v, 9801));
    }

    // M4: GC.TryStartNoGCRegion while a scope is open.
    private static Outcome NoGcRegionInScope()
    {
        Snap before = Snap.Now();
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(9900);
        bool started = GC.TryStartNoGCRegion(1024 * 1024);
        Victim w = Victim.Make(9901);
        s_exit();
        if (started)
        {
            GC.EndNoGCRegion();
        }
        Snap d = Snap.Now().Since(before);
        Churn();
        return Outcome.Of(d, Victim.Intact(v, 9900) && Victim.Intact(w, 9901));
    }

    static partial void RegisterMisc()
    {
        Add("gc-gen0-in-scope", "1", "G1", () => StackAttack(s => GcInScope(s, 0), 9410));
        Add("gc-gen1-in-scope", "1", "G1", () => StackAttack(s => GcInScope(s, 1), 9420));
        Add("gc-gen2-in-scope", "1", "G1", () => StackAttack(s => GcInScope(s, 2), 9430));
        Add("gc-multi-region", "1", "G2", () => StackAttack(MultiRegion, 9440));
        Add("gc-loh-holder", "1", "G3", () => StoreAttack(LargeHolder, () => s_large?[19_999], () => s_large = null));
        Add("gc-other-thread-during-exits", "1", "G1", GcOtherThread);
        Add("misuse-wrong-thread-exit", "1", "M1", WrongThreadExit);
        Add("misuse-unbalanced-nested", "1", "M1", UnbalancedNested);
        Add("misuse-left-open-by-exception", "1", "M1", LeftOpenByException);
        Add("misuse-nogc-region-in-scope", "1", "M1", NoGcRegionInScope);
    }
}
