// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Attacks on claim B4/B5 (objects the runtime creates on the program's
// behalf inside a scope and remembers somewhere): each one makes the
// runtime allocate its own object inside the scope on first use, then
// checks after reset and churn that the runtime's state is still intact.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ArenaRedTeam;

// Each type below is touched for the first time inside a scope.
internal static class FreshStatics1
{
    public static object Obj = Program.OutsideMarker;
    public static long Num = 0x1234_5678_9ABC;
    public static RefStruct Pair;

    // Not beforefieldinit: the class constructor runs at first access,
    // inside the scope.
    static FreshStatics1()
    {
    }
}

internal struct RefStruct
{
    public object O;
    public long N;
}

internal static class FreshThreadStatics
{
    [ThreadStatic] public static object TsObj;
    [ThreadStatic] public static long TsNum;
    [ThreadStatic] public static RefStruct TsStruct;
}

internal sealed class FreshReflect1
{
    public int Alpha() => 1;
    public int Beta(int x) => x + 2;
    public string Gamma { get; set; } = "g";
}

internal enum FreshEnum1 { Red = 3, Green = 5, Blue = 9 }

internal sealed class FreshGenericArg1 { }

internal static partial class Program
{
    internal static readonly object OutsideMarker = new object();

    // Runs body inside one scope and returns the counter deltas.
    internal static Snap ScopedAction(Action body)
    {
        Snap before = Snap.Now();
        if (!s_enterSized(Hint))
        {
            throw new InvalidOperationException("scope did not open");
        }
        body();
        s_exit();
        return Snap.Now().Since(before);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TouchStatics()
    {
        // The first access runs the class constructor inside the scope; the
        // statics storage (and the box of the struct static) is created then.
        // Nothing from the scope is stored: the scope must reset.
        GC.KeepAlive(FreshStatics1.Obj);
        FreshStatics1.Pair.O = OutsideMarker;
        FreshStatics1.Pair.N = 77;
        GC.KeepAlive(new byte[16]);
    }

    private static Outcome CctorStatics()
    {
        Snap d = ScopedAction(TouchStatics);
        Churn();
        bool ok = ReferenceEquals(FreshStatics1.Obj, OutsideMarker) && FreshStatics1.Num == 0x1234_5678_9ABC &&
            ReferenceEquals(FreshStatics1.Pair.O, OutsideMarker) && FreshStatics1.Pair.N == 77;
        return Outcome.Of(d, ok, ok ? "" : "static storage changed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TouchThreadStatics()
    {
        FreshThreadStatics.TsObj = OutsideMarker;
        FreshThreadStatics.TsNum = 0x5555_1234;
        FreshThreadStatics.TsStruct = new RefStruct { O = OutsideMarker, N = 99 };
    }

    private static Outcome ThreadStaticFirstUse()
    {
        Snap d = ScopedAction(TouchThreadStatics);
        Churn();
        bool ok = ReferenceEquals(FreshThreadStatics.TsObj, OutsideMarker) && FreshThreadStatics.TsNum == 0x5555_1234 &&
            ReferenceEquals(FreshThreadStatics.TsStruct.O, OutsideMarker) && FreshThreadStatics.TsStruct.N == 99;
        return Outcome.Of(d, ok, ok ? "" : "thread-static storage changed");
    }

    // A preallocated exception thrown and caught inside the scope: the
    // runtime builds its stack trace inside the scope.
    private static readonly InvalidOperationException s_preEx = new InvalidOperationException("pre");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowPre() => throw s_preEx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCatchPre()
    {
        try
        {
            ThrowPre();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static Outcome PreallocatedException()
    {
        Snap d = ScopedAction(ThrowCatchPre);
        string st1 = s_preEx.StackTrace;
        Churn();
        string st2 = s_preEx.StackTrace;
        bool ok = st1 != null && st1 == st2 && st2.Contains(nameof(ThrowPre));
        return Outcome.Of(d, ok, ok ? "" : $"stack trace changed: [{st1}] -> [{st2}]");
    }

    // Interning a string built inside the scope.
    private static string s_internContent;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InternInScope()
    {
        string s = new string('q', 5) + s_internContent;
        string.Intern(s);
    }

    private static Outcome Intern()
    {
        s_internContent = "-redteam-" + Environment.TickCount64.ToString(CultureInfo.InvariantCulture);
        Snap d = ScopedAction(InternInScope);
        Churn();
        string expected = new string('q', 5) + s_internContent;
        string got = string.IsInterned(expected);
        bool ok = got != null && got == expected;
        return Outcome.Of(d, ok, ok ? "" : "interned string changed");
    }

    // Reflection caches filled inside the scope.
    private static string s_reflectExpected;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReflectInScope()
    {
        MethodInfo[] ms = typeof(FreshReflect1).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        GC.KeepAlive(ms);
        GC.KeepAlive(typeof(FreshReflect1).GetProperty("Gamma"));
    }

    private static Outcome ReflectionCache()
    {
        Snap d = ScopedAction(ReflectInScope);
        Churn();
        MethodInfo[] ms = typeof(FreshReflect1).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var names = new List<string>();
        foreach (MethodInfo m in ms)
        {
            names.Add(m.Name);
        }
        names.Sort(StringComparer.Ordinal);
        string got = string.Join(",", names);
        object r = typeof(FreshReflect1).GetMethod("Beta")!.Invoke(new FreshReflect1(), new object[] { 40 });
        bool ok = got == "Alpha,Beta,get_Gamma,set_Gamma" && (int)r == 42 && typeof(FreshReflect1).GetProperty("Gamma")!.Name == "Gamma";
        return Outcome.Of(d, ok, ok ? "" : $"reflection cache changed: {got}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnumInScope() => GC.KeepAlive(FreshEnum1.Green.ToString());

    private static Outcome EnumCache()
    {
        Snap d = ScopedAction(EnumInScope);
        Churn();
        bool ok = FreshEnum1.Blue.ToString() == "Blue" && string.Join(",", Enum.GetNames<FreshEnum1>()) == "Red,Green,Blue";
        return Outcome.Of(d, ok, ok ? "" : "enum cache changed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GenericInScope()
    {
        Type t = typeof(List<>).MakeGenericType(typeof(FreshGenericArg1));
        GC.KeepAlive(Activator.CreateInstance(t));
    }

    private static Outcome GenericInstantiation()
    {
        Snap d = ScopedAction(GenericInScope);
        Churn();
        Type t = typeof(List<>).MakeGenericType(typeof(FreshGenericArg1));
        object o = Activator.CreateInstance(t);
        bool ok = o is List<FreshGenericArg1> && t.Name == "List`1" && t.GetGenericArguments()[0] == typeof(FreshGenericArg1);
        return Outcome.Of(d, ok, ok ? "" : "generic type state changed");
    }

    // A thread started inside the scope that reads a scope object later.
    private static Outcome ThreadStartedInScope()
    {
        var go = new ManualResetEventSlim(false);
        bool intact = false;
        Thread t = null;
        Snap d = ScopedAction(() =>
        {
            Victim v = Victim.Make(9100);
            t = new Thread(() =>
            {
                go.Wait();
                intact = Victim.Intact(v, 9100);
            });
            t.Start();
        });
        Churn();
        go.Set();
        t.Join();
        return Outcome.Of(d, intact);
    }

    private static readonly AsyncLocal<object> s_asyncLocal = new AsyncLocal<object>();

    private static Outcome AsyncLocalSet()
    {
        s_asyncLocal.Value = null;
        Snap d = ScopedAction(() => s_asyncLocal.Value = Victim.Make(9101));
        Churn();
        bool ok = Victim.Intact(s_asyncLocal.Value, 9101);
        s_asyncLocal.Value = null;
        return Outcome.Of(d, ok);
    }

    private static readonly ThreadLocal<object> s_threadLocal = new ThreadLocal<object>();

    private static Outcome ThreadLocalFirstUse()
    {
        Snap d = ScopedAction(() => s_threadLocal.Value = Victim.Make(9102));
        Churn();
        bool ok = Victim.Intact(s_threadLocal.Value, 9102);
        return Outcome.Of(d, ok);
    }

    // Monitor.Wait with a timeout on an outside object inside the scope: the
    // runtime creates its wait state for the thread on first use.
    private static readonly object s_monitor = new object();

    private static Outcome MonitorWaitFirstUse()
    {
        Snap d = ScopedAction(() =>
        {
            lock (s_monitor)
            {
                Monitor.Wait(s_monitor, 1);
            }
        });
        Churn();
        bool ok;
        lock (s_monitor)
        {
            ok = !Monitor.Wait(s_monitor, 1);
        }
        return Outcome.Of(d, ok, ok ? "" : "monitor state");
    }

    // A Task started and awaited synchronously inside the scope.
    private static Outcome TaskInScope()
    {
        Task<object> task = null;
        Snap d = ScopedAction(() =>
        {
            task = Task.Run(() => (object)Victim.Make(9103));
            task.Wait();
        });
        Churn();
        bool ok = Victim.Intact(task.Result, 9103);
        return Outcome.Of(d, ok);
    }

    // CultureInfo set for the thread inside the scope.
    private static Outcome CultureInScope()
    {
        CultureInfo saved = CultureInfo.CurrentCulture;
        Snap d = ScopedAction(() => CultureInfo.CurrentCulture = new CultureInfo("en-GB"));
        Churn();
        bool ok = CultureInfo.CurrentCulture.Name == "en-GB";
        CultureInfo.CurrentCulture = saved;
        return Outcome.Of(d, ok, ok ? "" : "culture changed");
    }

    static partial void RegisterRuntime()
    {
        Add("rt-cctor-statics", "1", "B4", CctorStatics);
        Add("rt-threadstatic-first-use", "1", "B4", ThreadStaticFirstUse);
        Add("rt-preallocated-exception", "1", "B4", PreallocatedException);
        Add("rt-string-intern", "1", "B4", Intern);
        Add("rt-reflection-cache", "1", "B4", ReflectionCache);
        Add("rt-enum-cache", "1", "B4", EnumCache);
        Add("rt-generic-instantiation", "1", "B4", GenericInstantiation);
        Add("rt-thread-started-in-scope", "1", "B6", ThreadStartedInScope);
        Add("rt-asynclocal", "1", "B4", AsyncLocalSet);
        Add("rt-threadlocal-first-use", "1", "B4", ThreadLocalFirstUse);
        Add("rt-monitor-wait", "1", "B4", MonitorWaitFirstUse);
        Add("rt-task-in-scope", "1", "B6", TaskInScope);
        Add("rt-culture", "1", "B4", CultureInScope);
    }
}
