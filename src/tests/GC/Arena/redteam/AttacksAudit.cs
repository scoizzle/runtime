// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Attacks from the unsafe-code audit (docs/unsafe-code-audit.md).
//
// Part A asked, for every store that carries a reference without a hooked
// path, whether its destination can be outside the arena while the writing
// thread is inside a scope. The only such stores found are raw block copies
// (cpblk: Unsafe.CopyBlock*, Buffer.MemoryCopy, NativeMemory.Copy). The
// audit-cpblk-* and audit-memorycopy-* attacks aim them at each kind of
// outside destination. The audit-safe-* attacks reach the same destinations
// through the runtime's own copy paths (bulk copy, boxing, array resize, POH)
// from safe code; they are expected to hold.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace ArenaRedTeam;

// Finalizable: allocated outside the arena even inside a scope (B5), in gen0.
internal sealed class FinalHolder
{
    public object Field;
    public long Tag;

    ~FinalHolder()
    {
        Tag = -1;
    }
}

// About 88 KB: a box of LargeVal goes to the LOH.
[InlineArray(11000)]
internal struct Pad88K
{
    private long _e;
}

internal struct LargeVal
{
    public Pad88K Pad;
    public object Ref;
    public long Tag;
}

internal static partial class Program
{
    private static unsafe void CopyRefBytes(ref object dst, object value)
    {
        object v = value;
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<object, byte>(ref dst), ref Unsafe.As<object, byte>(ref v), (uint)sizeof(nint));
    }

    // A.1 cpblk into a finalizable object allocated inside the scope. The
    // object is diverted out of the arena (gen0), so today's GC needs no card.
    private static FinalHolder s_finalHolder;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CpblkIntoFinalizable(long seed)
    {
        var h = new FinalHolder { Tag = seed };
        s_finalHolder = h;
        CopyRefBytes(ref h.Field, Victim.Make(seed));
    }

    // A.2 Buffer.MemoryCopy through pinned pointers into a gen0 object
    // allocated before the scope.
    private static Box s_pinnedDest;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void MemoryCopyPinned(long seed)
    {
        object v = Victim.Make(seed);
#pragma warning disable CS8500
        fixed (object* d = &s_pinnedDest.Field)
        {
            Buffer.MemoryCopy(Unsafe.AsPointer(ref v), d, sizeof(nint), sizeof(nint));
        }
#pragma warning restore CS8500
        GC.KeepAlive(v);
    }

    // A.3 cpblk into a gen0 object that another thread allocated.
    private static Box s_otherThreadDest;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CpblkIntoOtherThreads(long seed) => CopyRefBytes(ref s_otherThreadDest.Field, Victim.Make(seed));

    private static Box AllocOnOtherThread()
    {
        Box b = null;
        var t = new Thread(() => b = new Box());
        t.Start();
        t.Join();
        return b;
    }

    // A.4 cpblk into an LOH array allocated before the scope. Not correct
    // under today's GC either (an LOH slot needs a card); recorded for the
    // destination table only.
    private static object[] s_lohDest;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CpblkIntoLoh(long seed) => CopyRefBytes(ref s_lohDest[19_000], Victim.Make(seed));

    // Safe code: the runtime's own copies into destinations outside the arena.

    // Array.Copy of structs into an LOH array allocated before the scope.
    private static TwoRefs[] s_lohPairs;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SafeArrayCopyLoh(long seed)
    {
        var src = new TwoRefs[4];
        src[1].B = Victim.Make(seed);
        Array.Copy(src, 0, s_lohPairs, 5000, 4);
    }

    // Array.Resize of an arena array to LOH size: the new array is outside
    // the arena and filled by Buffer.Memmove<object>.
    private static object[] s_resized;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SafeArrayResizeLoh(long seed)
    {
        var a = new object[8];
        a[3] = Victim.Make(seed);
        Array.Resize(ref a, 20_000);
        s_resized = a;
    }

    // Boxing a struct larger than the LOH threshold that holds a scope reference.
    private static object s_bigBox;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SafeBoxLarge(long seed)
    {
        LargeVal big = default;
        big.Ref = Victim.Make(seed);
        big.Tag = seed;
        s_bigBox = big;
    }

    private static object BigBoxLoad() => (s_bigBox is LargeVal lv) ? lv.Ref : null;

    // A pinned (POH) array allocated inside the scope.
    private static object[] s_pohArray;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SafePohArray(long seed)
    {
        object[] p = GC.AllocateArray<object>(4, pinned: true);
        p[2] = Victim.Make(seed);
        s_pohArray = p;
    }

    // A finalizable object allocated inside the scope (outside the arena)
    // holding a scope reference, through an ordinary field store.
    private static FinalHolder s_finalSafe;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SafeFinalizableHolder(long seed) =>
        s_finalSafe = new FinalHolder { Field = Victim.Make(seed), Tag = seed };

    // A destination that belongs to another thread's open scope: thread B
    // allocates a holder in its scope and publishes it; thread A stores a
    // scope reference into it from A's scope.
    private static volatile Holder2 s_bHolder;
    private static volatile int s_bPhase;

    private static Outcome SafeOtherThreadsScope()
    {
        s_bPhase = 0;
        s_bHolder = null;
        var b = new Thread(() =>
        {
            if (!s_enterSized(Hint))
            {
                s_bPhase = -1;
                return;
            }
            s_bHolder = new Holder2 { Tag = 9_700_1 };
            s_bPhase = 1;
            while (s_bPhase != 2)
            {
                Thread.SpinWait(10);
            }
            s_exit();
            s_bPhase = 3;
        });
        b.Start();
        while (s_bPhase == 0)
        {
            Thread.SpinWait(10);
        }
        if (s_bPhase < 0)
        {
            b.Join();
            return new Outcome { Verdict = Verdict.Skip, Detail = "B's scope did not open" };
        }
        Snap before = Snap.Now();
        Scoped(s => s_bHolder.Ref = Victim.Make(s), 9_701);
        Snap d = Snap.Now().Since(before);
        s_bPhase = 2;
        b.Join();
        Churn();
        bool ok = s_bHolder.Tag == 9_700_1 && Victim.Intact(s_bHolder.Ref, 9_701);
        s_bHolder = null;
        return Outcome.Of(d, ok);
    }

    static partial void RegisterAudit()
    {
        Add("audit-cpblk-finalizable", "2", "B1", () => StoreAttack(CpblkIntoFinalizable, () => s_finalHolder?.Field, () => s_finalHolder = null));
        Add("audit-memorycopy-pinned", "2", "B1", () => { s_pinnedDest = new Box(); return StoreAttack(MemoryCopyPinned, () => s_pinnedDest.Field, () => s_pinnedDest.Field = null); });
        Add("audit-cpblk-other-thread-dest", "2", "B1", () => { s_otherThreadDest = AllocOnOtherThread(); return StoreAttack(CpblkIntoOtherThreads, () => s_otherThreadDest.Field, () => s_otherThreadDest.Field = null); });
        Add("audit-cpblk-loh", "x", "B1", () => { s_lohDest = new object[20_000]; return StoreAttack(CpblkIntoLoh, () => s_lohDest[19_000], () => s_lohDest[19_000] = null); });
        Add("audit-safe-array-copy-loh", "1", "B2", () => { s_lohPairs = new TwoRefs[6000]; return StoreAttack(SafeArrayCopyLoh, () => s_lohPairs[5001].B, () => Array.Clear(s_lohPairs)); });
        Add("audit-safe-array-resize-loh", "1", "B2", () => StoreAttack(SafeArrayResizeLoh, () => s_resized?[3], () => s_resized = null));
        Add("audit-safe-box-large", "1", "B1", () => StoreAttack(SafeBoxLarge, BigBoxLoad, () => s_bigBox = null));
        Add("audit-safe-poh-array", "1", "B1", () => StoreAttack(SafePohArray, () => s_pohArray?[2], () => s_pohArray = null));
        Add("audit-safe-finalizable-holder", "1", "B5", () => StoreAttack(SafeFinalizableHolder, () => s_finalSafe?.Field, () => s_finalSafe = null));
        Add("audit-safe-other-threads-scope", "1", "B1", SafeOtherThreadsScope);
    }
}
