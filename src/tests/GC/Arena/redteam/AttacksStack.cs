// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Attacks on claims C1-C6 (the close check of the closing thread's roots)
// and on claim B6 (another thread can only obtain a scope object through a
// hooked store).

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace ArenaRedTeam;

internal ref struct SpanHolder
{
    public Span<byte> Bytes;
    public ref Victim Ref;
}

internal static partial class Program
{
    // Live in a callee-saved register across the exit call: the use after
    // the call keeps it in RBX/R12-R15 in optimized code.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool RegistersAcrossExitOpt(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim a = Victim.Make(seed), b = Victim.Make(seed + 1), c = Victim.Make(seed + 2),
               e = Victim.Make(seed + 3), f = Victim.Make(seed + 4), g = Victim.Make(seed + 5);
        s_exit();
        Churn();
        return Victim.Intact(a, seed) & Victim.Intact(b, seed + 1) & Victim.Intact(c, seed + 2) &
               Victim.Intact(e, seed + 3) & Victim.Intact(f, seed + 4) & Victim.Intact(g, seed + 5);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static bool RegistersAcrossExitMinOpts(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim a = Victim.Make(seed);
        s_exit();
        Churn();
        return Victim.Intact(a, seed);
    }

    // A byref and a Span into a scope object held across the exit.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool InteriorAcrossExit(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(seed);
        Span<byte> tail = v.Data.AsSpan(40);
        ref long b = ref v.B;
        v = null;
        s_exit();
        Churn();
        return tail.Length == 8 && tail[0] == (byte)(seed + 40) && b == ~seed;
    }

    // A ref struct with a Span and a ref field, held by a caller frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExitFromCallee() => s_exit();

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool RefStructInCaller(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(seed);
        var cell = new Victim[] { v };
        var h = new SpanHolder { Bytes = v.Data.AsSpan(1, 4) };
        h.Ref = ref cell[0];
        v = null;
        cell = null;
        ExitFromCallee();
        Churn();
        return h.Bytes[0] == (byte)(seed + 1) && Victim.Intact(h.Ref, seed);
    }

    // The exit reached from an exception filter while the throwing frame
    // and the exception hold the scope object.
    private sealed class CarryException : Exception
    {
        public Victim V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCarry(Victim v) => throw new CarryException { V = v };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExitInFilter()
    {
        s_exit();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FilterExit(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        try
        {
            ThrowCarry(Victim.Make(seed));
        }
        catch (CarryException ce) when (ExitInFilter())
        {
            Churn();
            return Victim.Intact(ce.V, seed);
        }
        return false;
    }

    // The exit in a finally while an exception unwinds through it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowThroughFinally(long seed)
    {
        try
        {
            ThrowCarry(Victim.Make(seed));
        }
        finally
        {
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FinallyExit(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        try
        {
            ThrowThroughFinally(seed);
        }
        catch (CarryException ce)
        {
            Churn();
            return Victim.Intact(ce.V, seed);
        }
        return false;
    }

    // The exit in a catch block; the parent frame's local is used after.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool CatchExit(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim keep = Victim.Make(seed);
        try
        {
            throw new InvalidOperationException();
        }
        catch (InvalidOperationException)
        {
            s_exit();
        }
        Churn();
        return Victim.Intact(keep, seed);
    }

    // Shared generic code with a hidden context argument.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool GenericShared<T>(T v, long seed) where T : class
    {
        s_exit();
        Churn();
        return Victim.Intact(v, seed);
    }

    private static bool GenericSharedEntry(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        return GenericShared<object>(Victim.Make(seed), seed);
    }

    // On-stack replacement: a Tier0 method with a loop, the exit inside the
    // loop after it has been patched.
    private static bool OsrLoop(long seed)
    {
        Victim v = null;
        bool ok = true;
        for (int i = 0; i < 200_000; i++)
        {
            if (i == 150_000)
            {
                if (!s_enterSized(Hint))
                {
                    throw new InvalidOperationException();
                }
                v = Victim.Make(seed);
                s_exit();
                Churn();
            }
            if (v != null && (i & 1023) == 0)
            {
                ok &= Victim.Intact(v, seed);
            }
        }
        return ok && v != null;
    }

    // A large frame with stackalloc between the scope object and the exit.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool StackallocFrame(long seed, int n)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(seed);
        byte* buf = stackalloc byte[n];
        for (int i = 0; i < n; i++)
        {
            buf[i] = (byte)i;
        }
        s_exit();
        Churn();
        return Victim.Intact(v, seed) && buf[n - 1] == (byte)(n - 1);
    }

    // The per-site cache: the same exit site reached first from a frame
    // shape where the word is dead, then where it is live.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SiteDead(long seed)
    {
        for (int i = 0; i < 4; i++)
        {
            if (!s_enterSized(Hint))
            {
                throw new InvalidOperationException();
            }
            GC.KeepAlive(Victim.Make(seed));
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool SiteLive(long seed)
    {
        SiteDead(seed);
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        Victim v = Victim.Make(seed);
        s_exit();
        Churn();
        return Victim.Intact(v, seed);
    }

    // The scope opened and closed inside a filter funclet while an outside
    // exception is in flight; the filter assigns the scope object to a local
    // of the parent frame, which the catch body reads.
    private static readonly InvalidOperationException s_flight = new InvalidOperationException("flight");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFlight() => throw s_flight;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Victim OpenMake(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        return Victim.Make(seed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FilterAssignsParent(long seed)
    {
        Victim captured = null;
        try
        {
            ThrowFlight();
        }
        catch (InvalidOperationException) when ((captured = OpenMake(seed)) != null && ExitInFilter())
        {
            Churn();
            return Victim.Intact(captured, seed);
        }
        return false;
    }

    // The scope opened and closed inside a catch funclet (second pass); the
    // parent's local is read after the catch.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool CatchAssignsParent(long seed)
    {
        Victim captured = null;
        try
        {
            ThrowFlight();
        }
        catch (InvalidOperationException)
        {
            captured = OpenMake(seed);
            ExitFromCallee();
        }
        Churn();
        return Victim.Intact(captured, seed);
    }

    // The scope opened and closed inside a finally run by the second pass;
    // the object is kept in a local of the frame that catches.
    private static Victim s_finallyOut;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FinallyOpens(long seed, ref Victim result)
    {
        try
        {
            ThrowFlight();
        }
        finally
        {
            result = OpenMake(seed);
            ExitFromCallee();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FinallyAssignsCaller(long seed)
    {
        Victim result = null;
        try
        {
            FinallyOpens(seed, ref result);
        }
        catch (InvalidOperationException)
        {
        }
        Churn();
        return Victim.Intact(result, seed);
    }

    private static Outcome StackAttack(Func<long, bool> attack, long seed)
    {
        attack(seed + 50);     // warm (JIT, OSR counters, cache fills)
        Snap before = Snap.Now();
        bool ok = attack(seed);
        Snap d = Snap.Now().Since(before);
        return Outcome.Of(d, ok);
    }

    // B6, tier 2: another thread reads the scope reference straight from the
    // closing thread's stack slot through a pointer (correct under today's
    // GC: the slot is a reported root while the reader reads it, and the
    // reader's copy is a reported root of its own frame afterwards).
    private static volatile nint s_slot;
    private static volatile int s_phase;

    private static unsafe Outcome CrossThreadStackRead()
    {
        bool intact = false;
        s_phase = 0;
        var reader = new Thread(() =>
        {
            while (s_phase != 1)
            {
                Thread.SpinWait(10);
            }
            object copy = Unsafe.AsRef<object>((void*)s_slot);
            s_phase = 2;
            while (s_phase != 3)
            {
                Thread.SpinWait(10);
            }
            intact = Victim.Intact(copy, 9200);
        });
        reader.Start();
        Snap before = Snap.Now();
        CrossThreadOwner();
        Snap d = Snap.Now().Since(before);
        Churn();
        s_phase = 3;
        reader.Join();
        return Outcome.Of(d, intact);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void CrossThreadOwner()
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException();
        }
        PublishAndWait();
        s_exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void PublishAndWait()
    {
        object v = Victim.Make(9200);
        s_slot = (nint)Unsafe.AsPointer(ref v);
        s_phase = 1;
        while (s_phase != 2)
        {
            Thread.SpinWait(10);
        }
        s_slot = 0;
        v = null;
        GC.KeepAlive(v);
    }

    static partial void RegisterStack()
    {
        Add("stack-regs-across-exit-opt", "1", "C2", () => StackAttack(RegistersAcrossExitOpt, 9300));
        Add("stack-regs-across-exit-minopts", "1", "C2", () => StackAttack(RegistersAcrossExitMinOpts, 9310));
        Add("stack-interior-across-exit", "1", "C3", () => StackAttack(InteriorAcrossExit, 9320));
        Add("stack-ref-struct-in-caller", "1", "C3", () => StackAttack(RefStructInCaller, 9330));
        Add("stack-exit-in-filter", "1", "C1", () => StackAttack(FilterExit, 9340));
        Add("stack-exit-in-finally-unwinding", "1", "C1", () => StackAttack(FinallyExit, 9350));
        Add("stack-exit-in-catch", "1", "C3", () => StackAttack(CatchExit, 9360));
        Add("stack-filter-assigns-parent", "1", "C1", () => StackAttack(FilterAssignsParent, 9361));
        Add("stack-catch-assigns-parent", "1", "C1", () => StackAttack(CatchAssignsParent, 9362));
        Add("stack-finally-assigns-caller", "1", "C1", () => StackAttack(FinallyAssignsCaller, 9363));
        Add("stack-generic-shared", "1", "C3", () => StackAttack(GenericSharedEntry, 9370));
        Add("stack-osr-loop", "1", "C3", () => StackAttack(OsrLoop, 9380));
        Add("stack-stackalloc-large", "2", "C3", () => StackAttack(s => StackallocFrame(s, 8192), 9390));
        Add("stack-site-cache-dead-then-live", "1", "C5", () => StackAttack(SiteLive, 9400));
        Add("xthread-stack-read", "2", "B6", CrossThreadStackRead);
    }
}
