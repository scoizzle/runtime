// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: an abandoned scope must not wedge the thread that opened it (experimental GC prototype).
//
// A scope belongs to the thread that opened it (its state hangs off that thread's allocation context).
// When its Dispose runs on another thread (old-style async code that really suspends inside the scope
// resumes on a pool thread), or never, the opener's scope stays open. A collection leaves an open scope
// that holds no object active (it is not spilled: gc_heap::arena_on_gc_start), and one that holds objects
// spilled; without the rules below the opener's state was never closed again, and every later enter on
// that thread was inert (a nested enter).
//
// Fixed by the ownership rules (docs/ec-ownership-design.md): a Dispose whose token is not the current
// thread's does nothing (O2), an enter recycles an open scope that holds no object (O4b) and one that was
// spilled (O4). Before them (488a315573c to d6a253a704d) the abandoned cases failed with "the opening
// thread's later enters stay inert"; with O4b alone the async case still failed (its scope holds the
// state machine's objects, so a collection spills it).
//
// Cases:
//   empty-other-thread  thread A opens a scope and allocates nothing in it; thread B disposes A's scope
//                       object; then A collects (gen0, then a full blocking collection) and opens again:
//                       the new scope must open (IsActive), and so must ten more on A after it.
//   async-suspend       an old-style async method opens a scope on a dedicated thread A and awaits a
//                       task that is not complete, so it really suspends inside the scope; its Dispose
//                       runs on a pool thread when the task completes. Then A collects and opens again:
//                       the new scope must open, and so must ten more.
//   control             the same thread opens and disposes: every enter opens (passes today; it shows
//                       the switch is on and the API works).
// Every check goes through System.Runtime.ArenaScope (internal to CoreLib, by reflection). The scope
// object is boxed before the scope opens, so the box is not a scope object.
//
// Exits 100 when every case passed (or when scopes cannot open in this process: an inert control run).
// --only <case> runs one case.

using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type s_scopeType = typeof(object).Assembly.GetType("System.Runtime.ArenaScope", throwOnError: true)!;
    private static readonly Action<object> s_openInto = Emit<Action<object>>("OpenInto", typeof(void), "Open");
    private static readonly Func<object, bool> s_isActiveOf = Emit<Func<object, bool>>("IsActiveOf", typeof(bool), "get_IsActive");
    private static readonly Action<object> s_disposeOf = Emit<Action<object>>("DisposeOf", typeof(void), "Dispose");
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Static)!.CreateDelegate(typeof(Func<int, long>));

    // GetArenaCounter ids: per-context open state, and whether scopes can open at all.
    private const int OpenOnContext = 0;
    private const int ScopesEnabled = -2;
    private const int Later = 10;

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    private static T Emit<T>(string name, Type returns, string method) where T : Delegate
    {
        var dm = new DynamicMethod(name, returns, new[] { typeof(object) }, typeof(Program).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, s_scopeType);
        if (method == "Open")
        {
            il.Emit(OpCodes.Call, s_scopeType.GetMethod("Open", Static, Type.EmptyTypes)!);
            il.Emit(OpCodes.Stobj, s_scopeType);
        }
        else
        {
            MethodInfo m = s_scopeType.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
            il.Emit(OpCodes.Call, m);
        }
        il.Emit(OpCodes.Ret);
        return (T)dm.CreateDelegate(typeof(T));
    }

    // A boxed ArenaScope, allocated before the scope opens.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object NewBox() => RuntimeHelpers.GetUninitializedObject(s_scopeType);

    // After the abandoned scope: a collection (gen0, then a full blocking one), then the opening thread
    // must open scopes again.
    private static void CheckOpenerRecovers(string what)
    {
        GC.Collect(0);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        for (int i = 0; i <= Later; i++)
        {
            object box = NewBox();
            s_openInto(box);
            bool active = s_isActiveOf(box);
            s_disposeOf(box);
            Check(active, $"{what}: the opening thread's later enters stay inert (enter {i} after the abandoned scope and two collections; counter 0 = {C(OpenOnContext)})");
        }
    }

    // No case waits without a bound or leaves a foreground thread behind: a broken rule must fail in
    // seconds with its message, not hang until the run's timeout.
    private const int WaitMs = 20_000;

    private static void WaitFor(ManualResetEventSlim e, string what)
    {
        if (!e.Wait(WaitMs))
        {
            throw new TestFailure($"timed out after {WaitMs / 1000} s waiting for {what}");
        }
    }

    private static void WaitFor(Thread t, string what)
    {
        if (!t.Join(WaitMs))
        {
            throw new TestFailure($"timed out after {WaitMs / 1000} s waiting for {what}");
        }
    }

    private static void WaitFor(Task t, string what)
    {
        bool done;
        try
        {
            done = t.Wait(WaitMs);
        }
        catch (AggregateException e)
        {
            throw new TestFailure($"{what} failed: {e.InnerException?.GetType().Name}: {e.InnerException?.Message}");
        }
        if (!done)
        {
            throw new TestFailure($"timed out after {WaitMs / 1000} s waiting for {what}");
        }
    }

    private static void EmptyOtherThread()
    {
        object box = null;
        Exception failure = null;
        var opened = new ManualResetEventSlim();
        var disposed = new ManualResetEventSlim();
        var a = new Thread(() =>
        {
            try
            {
                object b = NewBox();
                s_openInto(b);
                Check(s_isActiveOf(b), "empty-other-thread: the first scope did not open");
                Volatile.Write(ref box, b);
                opened.Set();
                WaitFor(disposed, "the other thread's Dispose (empty-other-thread)");
                CheckOpenerRecovers("empty-other-thread");
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                opened.Set();
            }
        });
        a.IsBackground = true;
        a.Start();
        Exception failureHere = null;
        try
        {
            WaitFor(opened, "the opening thread (empty-other-thread)");
            object opener = Volatile.Read(ref box);
            if (opener != null)
            {
                var b = new Thread(() => s_disposeOf(opener));
                b.IsBackground = true;
                b.Start();
                WaitFor(b, "the disposing thread (empty-other-thread)");
            }
        }
        catch (Exception e)
        {
            failureHere = e;
        }
        // Whatever happened, the opening thread is released and joined.
        disposed.Set();
        WaitFor(a, "the opening thread to end (empty-other-thread)");
        if (failure != null)
        {
            throw failure;
        }
        if (failureHere != null)
        {
            throw failureHere;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SuspendInScope(object box, Task gate)
    {
        s_openInto(box);
        await gate;
        s_disposeOf(box);
    }

    private static void AsyncSuspend()
    {
        Exception failure = null;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspended = new ManualResetEventSlim();
        var resumed = new ManualResetEventSlim();
        Task body = null;
        var a = new Thread(() =>
        {
            try
            {
                object b = NewBox();
                Task started = SuspendInScope(b, gate.Task);
                Volatile.Write(ref body, started);
                Check(!started.IsCompleted, "async-suspend: the method did not suspend");
                suspended.Set();
                WaitFor(resumed, "the suspended method to finish (async-suspend)");
                CheckOpenerRecovers("async-suspend");
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                suspended.Set();
            }
        });
        a.IsBackground = true;
        a.Start();
        Exception failureHere = null;
        try
        {
            WaitFor(suspended, "the opening thread (async-suspend)");
            gate.SetResult();
            Task started = Volatile.Read(ref body);
            if (started != null)
            {
                WaitFor(started, "the suspended method (async-suspend)");
            }
        }
        catch (Exception e)
        {
            failureHere = e;
        }
        // Whatever happened, the opening thread is released and joined.
        gate.TrySetResult();
        resumed.Set();
        WaitFor(a, "the opening thread to end (async-suspend)");
        if (failure != null)
        {
            throw failure;
        }
        if (failureHere != null)
        {
            throw failureHere;
        }
    }

    private static void Control()
    {
        for (int i = 0; i <= Later; i++)
        {
            object box = NewBox();
            s_openInto(box);
            bool active = s_isActiveOf(box);
            s_disposeOf(box);
            Check(active, $"control: enter {i} on the same thread did not open");
        }
    }

    private static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--only") && (i + 1 < args.Length))
            {
                only = args[++i];
            }
        }

        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes cannot open in this process: inert control run)");
            return 100;
        }

        var cases = new (string Name, Action Run)[]
        {
            ("control", Control),
            ("empty-other-thread", EmptyOtherThread),
            ("async-suspend", AsyncSuspend),
        };
        int failed = 0, ran = 0;
        foreach (var (name, run) in cases)
        {
            if ((only != null) && (only != name))
            {
                continue;
            }
            ran++;
            try
            {
                run();
                Console.WriteLine($"  {name}: ok");
            }
            catch (TestFailure e)
            {
                failed++;
                Console.WriteLine($"  {name}: FAIL: {e.Message}");
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine($"  {name}: FAIL: {e.GetType().Name}: {e.Message}");
            }
        }
        Console.WriteLine(failed == 0 ? $"PASS cases={ran}" : $"FAIL {failed} of {ran}");
        return (failed == 0) ? 100 : 1;
    }
}
