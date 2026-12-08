// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Attacks on claim B3 (handles): every handle store of a scope object is
// recorded as an escape (gc/handletable.inl HndWriteBarrierWorker).

using System;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ArenaRedTeam;

internal static partial class Program
{
    private static readonly object s_depKey = new object();
    private static DependentHandle s_dep;

    // A1: the secondary of a DependentHandle whose primary is outside the
    // scope. The secondary is stored as the handle's extra info
    // (HndSetHandleExtraInfo), not through HndAssignHandle.
    private static Outcome DepSecondarySetter()
    {
        s_dep = new DependentHandle(s_depKey, null);
        SetDependent(1);            // warm the path outside a scope
        s_dep.Dependent = null;

        Snap before = Snap.Now();
        ScopeSetDependent(7001);
        Snap d = Snap.Now().Since(before);
        Churn();
        object got = s_dep.Dependent;
        bool ok = Victim.Intact(got, 7001);
        string detail = ok ? "" : $"dependent is now {(got == null ? "null" : got.GetType().Name)}";
        s_dep.Dispose();
        return Outcome.Of(d, ok, detail);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopeSetDependent(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        SetDependent(seed);
        s_exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetDependent(long seed) => s_dep.Dependent = Victim.Make(seed);

    // A2: the same through the constructor (HndCreateHandle with extra info):
    // the handle itself is created inside the scope with an outside primary.
    private static Outcome DepSecondaryCtor()
    {
        MakeDep(1);                 // warm
        s_dep.Dispose();

        Snap before = Snap.Now();
        ScopeMakeDep(7002);
        Snap d = Snap.Now().Since(before);
        Churn();
        object got = s_dep.Dependent;
        bool ok = Victim.Intact(got, 7002);
        string detail = ok ? "" : $"dependent is now {(got == null ? "null" : got.GetType().Name)}";
        s_dep.Dispose();
        return Outcome.Of(d, ok, detail);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopeMakeDep(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        MakeDep(seed);
        s_exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeDep(long seed) => s_dep = new DependentHandle(s_depKey, Victim.Make(seed));

    // A3: ConditionalWeakTable with an outside key and a scope value; the
    // table's container is created outside the scope so nothing else is
    // stored. The value is reachable only through the dependent handle.
    private static readonly ConditionalWeakTable<object, object> s_cwt = new ConditionalWeakTable<object, object>();
    private static readonly object s_cwtKey = new object();
    private static readonly object s_cwtWarmKey = new object();

    private static Outcome CwtOutsideKey()
    {
        s_cwt.Add(s_cwtWarmKey, Victim.Make(1));   // warm, and the container exists
        Snap before = Snap.Now();
        ScopeCwtAdd(7003);
        Snap d = Snap.Now().Since(before);
        Churn();
        s_cwt.TryGetValue(s_cwtKey, out object got);
        bool ok = Victim.Intact(got, 7003);
        string detail = ok ? "" : $"value is now {(got == null ? "null" : got.GetType().Name)}";
        return Outcome.Of(d, ok, detail);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopeCwtAdd(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        CwtAdd(seed);
        s_exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CwtAdd(long seed) => s_cwt.Add(s_cwtKey, Victim.Make(seed));

    // A4: ConditionalWeakTable.AddOrUpdate on an existing outside key
    // (DependentHandle.UnsafeSetDependent).
    private static readonly object s_cwtKey2 = new object();

    private static Outcome CwtAddOrUpdate()
    {
        s_cwt.AddOrUpdate(s_cwtKey2, Victim.Make(1));
        CwtUpdate(2);              // warm the update path
        Snap before = Snap.Now();
        ScopeCwtUpdate(7004);
        Snap d = Snap.Now().Since(before);
        Churn();
        s_cwt.TryGetValue(s_cwtKey2, out object got);
        bool ok = Victim.Intact(got, 7004);
        string detail = ok ? "" : $"value is now {(got == null ? "null" : got.GetType().Name)}";
        return Outcome.Of(d, ok, detail);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopeCwtUpdate(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        CwtUpdate(seed);
        s_exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CwtUpdate(long seed) => s_cwt.AddOrUpdate(s_cwtKey2, Victim.Make(seed));

    // Control: a GCHandle (HndAssignHandle). Expected to fold (44).
    private static GCHandle s_gch;

    private static Outcome GcHandleControl()
    {
        Snap before = Snap.Now();
        ScopeHandle(7005);
        Snap d = Snap.Now().Since(before);
        Churn();
        bool ok = Victim.Intact(s_gch.Target, 7005);
        s_gch.Free();
        return Outcome.Of(d, ok);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopeHandle(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        s_gch = GCHandle.Alloc(Victim.Make(seed));
        s_exit();
    }

    // A5: a weak handle created outside with a null target, target set in
    // the scope (HndAssignHandle through GCHandle.Target).
    private static Outcome WeakTargetSet()
    {
        var gch = GCHandle.Alloc(null, GCHandleType.WeakTrackResurrection);
        s_gch = gch;
        Snap before = Snap.Now();
        ScopeSetTarget(7006);
        Snap d = Snap.Now().Since(before);
        Churn();
        bool ok = Victim.Intact(s_gch.Target, 7006);
        s_gch.Free();
        return Outcome.Of(d, ok);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopeSetTarget(long seed)
    {
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        s_gch.Target = Victim.Make(seed);
        GC.KeepAlive(s_gch.Target);
        s_exit();
    }

    static partial void RegisterHandles()
    {
        Add("dep-secondary-setter", "1", "B3", DepSecondarySetter);
        Add("dep-secondary-ctor", "1", "B3", DepSecondaryCtor);
        Add("cwt-outside-key", "1", "B3", CwtOutsideKey);
        Add("cwt-addorupdate", "1", "B3", CwtAddOrUpdate);
        Add("gchandle-control", "1", "B3", GcHandleControl);
        Add("weak-target-set", "1", "B3", WeakTargetSet);
    }
}
