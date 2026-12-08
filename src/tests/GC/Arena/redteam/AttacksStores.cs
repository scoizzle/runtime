// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Attacks on claims B1/B2 (heap stores): every store of a reference to a
// scope object into a heap location outside the scope's region is recorded
// (JIT_WriteBarrier_Arena_Region64, ErectWriteBarrier, bulk copies).

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ArenaRedTeam;

internal struct TwoRefs
{
    public object A;
    public long X;
    public object B;
}

internal struct ManyRefs
{
    public object R0, R1, R2, R3, R4, R5, R6, R7, R8, R9, R10, R11, R12, R13, R14, R15;
    public long Pad0, Pad1;
}

internal ref struct RefHolder
{
    public ref object Slot;
}

internal sealed class Box
{
    public object Field;
    public TwoRefs Pair;
    public ManyRefs Many;
    public object[] Array = new object[8];
    public TwoRefs[] Pairs = new TwoRefs[4];
    public List<object> List = new List<object>(16);
    public Action Callback;
    public string[] Strings = new string[4];
    public object Boxed;
}

internal static partial class Program
{
    // The outside holder, allocated before any scope (gen0 at first, gen2
    // after the GC in Main's warm-up for most runs).
    private static Box s_box = new Box();

    // Runs body(seed) inside one scope; the frame holds nothing else.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Scoped(Action<long> body, long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        body(seed);
        s_exit();
    }

    // A store attack: body stores a fresh Victim(seed) somewhere outside,
    // load reads it back after churn.
    internal static Outcome StoreAttack(Action<long> body, Func<object> load, Action clear)
    {
        body(1);                    // warm the path outside a scope
        clear();
        Snap before = Snap.Now();
        Scoped(body, 9000);
        Snap d = Snap.Now().Since(before);
        Churn();
        object got = load();
        bool ok = Victim.Intact(got, 9000);
        clear();
        return Outcome.Of(d, ok, ok ? "" : $"read back {(got == null ? "null" : got.GetType().Name)}");
    }

    private static ref object FieldRef(Box b) => ref b.Field;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThroughTypedRef(long seed)
    {
        TypedReference tr = __makeref(s_box.Field);
        __refvalue(tr, object) = Victim.Make(seed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThroughRefField(long seed)
    {
        RefHolder h = default;
        h.Slot = ref s_box.Field;
        h.Slot = Victim.Make(seed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BigStructCopy(long seed)
    {
        ManyRefs m = default;
        m.R13 = Victim.Make(seed);
        m.Pad0 = seed;
        s_box.Many = m;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StructArrayCopy(long seed)
    {
        var src = new TwoRefs[4];
        src[2].B = Victim.Make(seed);
        src.AsSpan().CopyTo(s_box.Pairs);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ArrayCopyStructs(long seed)
    {
        var src = new TwoRefs[4];
        src[3].A = Victim.Make(seed);
        Array.Copy(src, s_box.Pairs, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SpanFill(long seed) => s_box.Array.AsSpan().Fill(Victim.Make(seed));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ArrayFill(long seed) => Array.Fill(s_box.Array, Victim.Make(seed));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReverseIn(long seed)
    {
        s_box.Array[0] = null;
        var tmp = new object[8];
        tmp[7] = Victim.Make(seed);
        tmp.AsSpan().CopyTo(s_box.Array);
        Array.Reverse(s_box.Array);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SortIn(long seed)
    {
        var tmp = new object[] { Victim.Make(seed) };
        var keys = new int[] { 0 };
        Array.Sort(keys, tmp);
        s_box.Array.AsSpan(0, 1).Clear();
        Array.ConstrainedCopy(tmp, 0, s_box.Array, 5, 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CovariantStore(long seed)
    {
        object[] arr = s_box.Strings;
        try
        {
            arr[0] = Victim.Make(seed);   // throws ArrayTypeMismatch
        }
        catch (ArrayTypeMismatchException)
        {
        }
        s_box.Array[1] = Victim.Make(seed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ListAddRange(long seed)
    {
        var tmp = new object[] { Victim.Make(seed) };
        s_box.List.AddRange(tmp);   // capacity 16: no growth, a bulk copy into the outside array
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BoxedStruct(long seed)
    {
        TwoRefs p = default;
        p.A = Victim.Make(seed);
        // Unbox the outside box in place (it was allocated outside) and write through the ref.
        ref TwoRefs inBox = ref Unsafe.Unbox<TwoRefs>(s_box.Boxed);
        inBox = p;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClosureEvent(long seed)
    {
        Victim v = Victim.Make(seed);
        s_box.Callback += () => GC.KeepAlive(v);
    }

    private static object ClosureLoad()
    {
        if (s_box.Callback == null)
        {
            return null;
        }
        Delegate[] list = s_box.Callback.GetInvocationList();
        object target = list[list.Length - 1].Target;
        FieldInfo f = target?.GetType().GetField("v");
        return f?.GetValue(target);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReflectionSetValue(long seed) =>
        typeof(Box).GetField("Field")!.SetValue(s_box, Victim.Make(seed));

    private static object s_refArgSink;

    private static void SetByRef(ref object o, long seed) => o = Victim.Make(seed);

    private static readonly object[] s_invokeArgs = new object[2];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReflectionInvokeByRef(long seed)
    {
        s_invokeArgs[0] = null;
        s_invokeArgs[1] = seed;
        typeof(Program).GetMethod(nameof(SetByRef), BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, s_invokeArgs);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void UnsafeWritePointer(long seed)
    {
        fixed (object* p = &s_box.Array[2])
        {
            Unsafe.Write(p, Victim.Make(seed));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnsafeWriteUnaligned(long seed) =>
        Unsafe.WriteUnaligned(ref Unsafe.As<object, byte>(ref s_box.Array[3]), Victim.Make(seed));

    // cpblk of a reference: no write barrier at all. Correct under today's GC
    // only when the destination is gen0 (no card needed); the holder here is
    // fresh, so it is gen0.
    private static Box s_young;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyBlockRef(long seed)
    {
        object v = Victim.Make(seed);
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<object, byte>(ref s_young.Field), ref Unsafe.As<object, byte>(ref v), (uint)IntPtr.Size);
    }

    static partial void RegisterStores()
    {
        Add("store-field", "1", "B1", () => StoreAttack(s => s_box.Field = Victim.Make(s), () => s_box.Field, () => s_box.Field = null));
        Add("store-ref-return", "1", "B1", () => StoreAttack(s => FieldRef(s_box) = Victim.Make(s), () => s_box.Field, () => s_box.Field = null));
        Add("store-typedref", "1", "B1", () => StoreAttack(ThroughTypedRef, () => s_box.Field, () => s_box.Field = null));
        Add("store-ref-field", "1", "B1", () => StoreAttack(ThroughRefField, () => s_box.Field, () => s_box.Field = null));
        Add("store-struct-copy-small", "1", "B1", () => StoreAttack(s => { TwoRefs p = default; p.B = Victim.Make(s); s_box.Pair = p; }, () => s_box.Pair.B, () => s_box.Pair = default));
        Add("store-struct-copy-large", "1", "B2", () => StoreAttack(BigStructCopy, () => s_box.Many.R13, () => s_box.Many = default));
        Add("store-span-copyto-structs", "1", "B2", () => StoreAttack(StructArrayCopy, () => s_box.Pairs[2].B, () => Array.Clear(s_box.Pairs)));
        Add("store-array-copy-structs", "1", "B2", () => StoreAttack(ArrayCopyStructs, () => s_box.Pairs[3].A, () => Array.Clear(s_box.Pairs)));
        Add("store-span-fill", "1", "B1", () => StoreAttack(SpanFill, () => s_box.Array[4], () => Array.Clear(s_box.Array)));
        Add("store-array-fill", "1", "B1", () => StoreAttack(ArrayFill, () => s_box.Array[6], () => Array.Clear(s_box.Array)));
        Add("store-copy-reverse", "1", "B2", () => StoreAttack(ReverseIn, () => s_box.Array[0], () => Array.Clear(s_box.Array)));
        Add("store-sort-constrainedcopy", "1", "B2", () => StoreAttack(SortIn, () => s_box.Array[5], () => Array.Clear(s_box.Array)));
        Add("store-covariant-array", "1", "B1", () => StoreAttack(CovariantStore, () => s_box.Array[1], () => Array.Clear(s_box.Array)));
        Add("store-interlocked-exchange", "1", "B1", () => StoreAttack(s => Interlocked.Exchange(ref s_box.Field, Victim.Make(s)), () => s_box.Field, () => s_box.Field = null));
        Add("store-interlocked-cmpxchg-generic", "1", "B1", () => StoreAttack(s => Interlocked.CompareExchange<object>(ref s_box.Field, Victim.Make(s), null), () => s_box.Field, () => s_box.Field = null));
        Add("store-volatile-write", "1", "B1", () => StoreAttack(s => Volatile.Write(ref s_box.Field, Victim.Make(s)), () => s_box.Field, () => s_box.Field = null));
        Add("store-list-addrange", "1", "B2", () => StoreAttack(ListAddRange, () => s_box.List.Count > 0 ? s_box.List[s_box.List.Count - 1] : null, () => s_box.List.Clear()));
        Add("store-unbox-in-place", "2", "B1", () => { s_box.Boxed = default(TwoRefs); return StoreAttack(BoxedStruct, () => ((TwoRefs)s_box.Boxed).A, () => s_box.Boxed = default(TwoRefs)); });
        Add("store-closure-event", "1", "B1", () => StoreAttack(ClosureEvent, ClosureLoad, () => s_box.Callback = null));
        Add("store-reflection-setvalue", "2", "B2", () => StoreAttack(ReflectionSetValue, () => s_box.Field, () => s_box.Field = null));
        Add("store-reflection-invoke-byref", "2", "B2", () => StoreAttack(ReflectionInvokeByRef, () => s_invokeArgs[0], () => s_invokeArgs[0] = null));
        Add("store-unsafe-write-ptr", "2", "B1", () => StoreAttack(UnsafeWritePointer, () => s_box.Array[2], () => Array.Clear(s_box.Array)));
        Add("store-unsafe-write-unaligned", "2", "B1", () => StoreAttack(UnsafeWriteUnaligned, () => s_box.Array[3], () => Array.Clear(s_box.Array)));
        Add("store-cpblk-gen0", "2", "B1", () => { s_young = new Box(); return StoreAttack(CopyBlockRef, () => s_young.Field, () => s_young.Field = null); });
    }
}
