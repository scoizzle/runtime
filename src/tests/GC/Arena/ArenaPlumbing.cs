// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope plumbing: the GC entry points, their counters and the ArenaScope API, with scopes on
// (ArenaPlumbingScopesOn.csproj) and where no scope may open (ArenaPlumbing.csproj: the feature off;
// ArenaPlumbingConservative.csproj; ArenaPlumbingNoBarrierCopy.csproj; ArenaPlumbingNoEscapeTable.csproj:
// the escape table could not be allocated when the GC started, a Checked runtime's test hook).
//
// With scopes on, nothing here may allocate inside a scope by accident: a check's message is built only
// when the check fails. A message built every time is an object of the scope that this unoptimized frame
// still refers to at the close, so the scope folds, and three folds in a thread's last 16 closes pause its
// enters (the wrong-hint bound): that is how this test failed at "loop enter 2" with scopes on before
// (f5a723a910b; no project ran it with scopes on).

using System;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

internal static class Program
{
    private static readonly MethodInfo s_enterMethod =
        typeof(GC).GetMethod("_EnterArenaScope", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_exitMethod =
        typeof(GC).GetMethod("_ExitArenaScope", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_counterMethod =
        typeof(GC).GetMethod("_GetArenaCounter", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly Func<bool> s_enter =
        (Func<bool>)s_enterMethod.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)s_exitMethod.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)s_counterMethod.CreateDelegate(typeof(Func<int, long>));

    private static string s_failure;
    private static long s_otherThreadCounter = -1;
    private static object s_sink;

    private static void Check(bool condition, string what)
    {
        if (!condition && s_failure is null)
        {
            s_failure = what;
        }
    }

    // For use inside a scope: the message is built only on failure.
    private static void Check(bool condition, string what, long value)
    {
        if (!condition && s_failure is null)
        {
            s_failure = what + " (value " + value + ")";
        }
    }

    // The objects are passed to a method that is not inlined, so the JIT cannot allocate them on the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Churn(long seed)
    {
        long[] garbage = new long[4 + (int)(seed & 3)];
        garbage[0] = seed;
        Touch(garbage);
        return garbage[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    // Sixteen scopes that allocate garbage and reset: the thread's wrong-hint history holds no fold afterwards.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SixteenResets()
    {
        for (int i = 0; i < 16; i++)
        {
            bool entered = s_enter();
            long value = Churn(i);
            s_exit();
            Check(entered, "a resetting scope did not open at", i);
            Check(value == i, "garbage corrupt at", i);
            Check(s_getCounter(-5) == 1, "a scope that only allocated garbage was not reset at", i);
        }
    }

    // An open scope is the opening thread's alone: another thread reads counter 0 as 0. The thread (and the
    // closure it runs) is created and started before the scope opens, so its objects are not the scope's.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckOtherThread()
    {
        using var go = new ManualResetEventSlim(false);
        Thread thread = new Thread(() => { go.Wait(); s_otherThreadCounter = s_getCounter(0); });
        thread.Start();
        bool entered = s_enter();
        go.Set();
        thread.Join();
        long mine = s_getCounter(0);
        s_exit();
        Check(entered, "enter before cross-thread check returned false");
        Check(mine == 1, $"counter 0 on the opening thread during the cross-thread check was {mine}, expected 1");
        Check(s_otherThreadCounter == 0, $"counter 0 on second thread was {s_otherThreadCounter}, expected 0");
        Check(s_getCounter(0) == 0, $"counter 0 after final exit was {s_getCounter(0)}, expected 0");
    }

    private static void CheckArenaScopeApi(bool expectActive)
    {
        Type scopeType = typeof(object).Assembly.GetType("System.Runtime.ArenaScope", throwOnError: true)!;
        MethodInfo open = scopeType.GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes)!;
        PropertyInfo isActive = scopeType.GetProperty("IsActive", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Each of these scopes folds: it stores an array into a static (an escape), and the boxed ArenaScope
        // that reflection returns is allocated inside the scope it opened and is the receiver of its own
        // Dispose, a root of the closing thread. Three folds
        // are the most the wrong-hint bound lets a thread make before it pauses its enters (more than 2 of
        // the last 16 closes), so the three opens need a history without folds.
        if (expectActive)
        {
            SixteenResets();
        }
        long openedBefore = s_getCounter(1);
        long closedBefore = s_getCounter(2);
        long foldedBefore = s_getCounter(6);
        for (int i = 0; i < 3; i++)
        {
            object scope = open.Invoke(null, null)!;
            bool active = (bool)isActive.GetValue(scope)!;
            Check(active == expectActive, $"ArenaScope.Open {i}: IsActive {active}, expected {expectActive}");
            Check(s_getCounter(0) == (expectActive ? 1 : 0), $"ArenaScope.Open {i}: counter 0 was {s_getCounter(0)}");
            s_sink = new long[16];
            ((IDisposable)scope).Dispose();
            Check(s_getCounter(0) == 0, $"ArenaScope.Dispose {i}: counter 0 was {s_getCounter(0)}, expected 0");
        }
        long expected = expectActive ? 3 : 0;
        Check(s_getCounter(1) - openedBefore == expected, $"ArenaScope: counter 1 grew by {s_getCounter(1) - openedBefore}, expected {expected}");
        Check(s_getCounter(2) - closedBefore == expected, $"ArenaScope: counter 2 grew by {s_getCounter(2) - closedBefore}, expected {expected}");
        Check(s_getCounter(6) - foldedBefore == expected, $"ArenaScope: counter 6 (regions folded at close) grew by {s_getCounter(6) - foldedBefore}, expected {expected}");
    }

    private static int Main()
    {
        // Scopes need precise stack root reporting: under gcConservative the
        // runtime never turns them on, whatever the arena switches say
        // (ArenaPlumbingConservative.csproj runs this with GCArenaScopes=1).
        bool conservative = Environment.GetEnvironmentVariable("DOTNET_gcConservative") is not (null or "" or "0");
        // Scopes need every store path to record escapes: without the copied
        // write barrier (DOTNET_UseGCWriteBarrierCopy=0) the escape-recording
        // barrier is not installed and no scope opens
        // (ArenaPlumbingNoBarrierCopy.csproj).
        bool noBarrierCopy = Environment.GetEnvironmentVariable("DOTNET_UseGCWriteBarrierCopy") == "0";
        // Scopes need the escape table: when the GC cannot allocate it at its
        // start, scopes are off and the process runs on as with the feature
        // off (ArenaPlumbingNoEscapeTable.csproj). The hook that fails the
        // allocation exists only in a Checked runtime (counter -6 = 1); a
        // Release runtime ignores it and opens scopes.
        bool noEscapeTable = Environment.GetEnvironmentVariable("DOTNET_GCArenaTestFailEscapeTable") == "1" &&
            s_getCounter(-6) == 1;
        bool expectActive =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            !conservative && !noBarrierCopy && !noEscapeTable;

        long openedBefore = s_getCounter(1);
        long closedBefore = s_getCounter(2);
        long inertBefore = s_getCounter(3);

        // Zero-cost gating: before the first enter, nothing is armed: no
        // escape table and no arena write barrier. The first enter that opens
        // a scope arms both before any region exists (counter -14 armed, -7
        // arena barrier installed); an inert one does not.
        Check(s_getCounter(-14) == 0, "armed (counter -14) before the first enter", s_getCounter(-14));
        Check(s_getCounter(-7) == 0, "arena write barrier installed (counter -7) before the first enter", s_getCounter(-7));
        long armedBefore = s_getCounter(-14);

        bool entered = s_enter();
        Check(entered == expectActive, "enter did not return what was expected; it returned", entered ? 1 : 0);
        Check(s_getCounter(-14) == (expectActive ? 1 : 0), "armed (counter -14) after the first enter", s_getCounter(-14));
        Check(s_getCounter(-7) == (expectActive ? 1 : 0), "arena write barrier installed (counter -7) after the first enter", s_getCounter(-7));
        Check(s_getCounter(-14) == armedBefore + (expectActive ? 1 : 0), "counter -14 moved wrongly at the first enter", s_getCounter(-14));

        if (expectActive)
        {
            Check(s_getCounter(0) == 1, "counter 0 after enter, expected 1", s_getCounter(0));

            // The outer scope holds an object: an enter inside an outer scope
            // that holds none replaces it (ownership rule O4b).
            Churn(1);
            bool nested = s_enter();
            Check(!nested, "nested enter returned true");
            Check(s_getCounter(0) == 1, "counter 0 after nested enter, expected 1", s_getCounter(0));

            s_exit();
            Check(s_getCounter(0) == 0, $"counter 0 after exit was {s_getCounter(0)}, expected 0");

            s_exit();
            Check(s_getCounter(0) == 0, $"counter 0 after second exit was {s_getCounter(0)}, expected 0");

            Check(s_getCounter(1) == openedBefore + 1, $"counter 1 after enter/exit was {s_getCounter(1)}, expected {openedBefore + 1}");
            Check(s_getCounter(2) == closedBefore + 1, $"counter 2 after enter/exit was {s_getCounter(2)}, expected {closedBefore + 1}");
            Check(s_getCounter(3) == inertBefore + 1, $"counter 3 after nested enter was {s_getCounter(3)}, expected {inertBefore + 1}");

            long openedLoop = s_getCounter(1);
            long closedLoop = s_getCounter(2);
            // A scope that opened and closed is followed by one that opens, a thousand times. These scopes
            // allocate nothing: they close empty, and an empty close is neither a fold nor a reset.
            long foldedLoop = s_getCounter(6);
            for (int i = 0; i < 1000; i++)
            {
                Check(s_enter(), "loop enter returned false at", i);
                Check(s_getCounter(0) == 1, "loop counter 0 after enter, expected 1, at", i);
                s_exit();
                Check(s_getCounter(0) == 0, "loop counter 0 after exit, expected 0, at", i);
            }
            Check(s_getCounter(6) == foldedLoop, $"the loop's empty scopes folded {s_getCounter(6) - foldedLoop} regions (counter 6)");

            // The same with scopes that allocate garbage: each resets.
            SixteenResets();
            for (int i = 0; i < 1000; i++)
            {
                Check(s_enter(), "resetting loop enter returned false at", i);
                long value = Churn(i);
                s_exit();
                Check(value == i, "garbage corrupt at", i);
                Check(s_getCounter(-5) == 1, "resetting loop: the scope was not reset at", i);
            }
            Check(s_getCounter(74) == 0, $"the wrong-hint bound made {s_getCounter(74)} enters inert (counter 74)");

            Check(s_getCounter(1) == openedLoop + 2016, $"counter 1 after the loops was {s_getCounter(1)}, expected {openedLoop + 2016}");
            Check(s_getCounter(2) == closedLoop + 2016, $"counter 2 after the loops was {s_getCounter(2)}, expected {closedLoop + 2016}");

            CheckOtherThread();
        }
        else
        {
            Check(s_getCounter(0) == 0, $"counter 0 after inert enter was {s_getCounter(0)}, expected 0");

            s_exit();
            Check(s_getCounter(0) == 0, $"counter 0 after inert exit was {s_getCounter(0)}, expected 0");

            Check(s_getCounter(1) == openedBefore, $"counter 1 after inert enter/exit was {s_getCounter(1)}, expected {openedBefore}");
            Check(s_getCounter(2) == closedBefore, $"counter 2 after inert enter/exit was {s_getCounter(2)}, expected {closedBefore}");
            Check(s_getCounter(3) == inertBefore + 1, $"counter 3 after inert enter was {s_getCounter(3)}, expected {inertBefore + 1}");

            // Nothing is ever allocated in an arena, and scopes cannot open.
            long bytesBefore = s_getCounter(4);
            for (int i = 0; i < 1000; i++)
            {
                Check(!s_enter(), $"inert loop enter {i} returned true");
                s_sink = new long[16];
                s_exit();
            }
            Check(s_getCounter(0) == 0, $"counter 0 after inert loop was {s_getCounter(0)}, expected 0");
            Check(s_getCounter(1) == openedBefore, $"counter 1 after inert loop was {s_getCounter(1)}, expected {openedBefore}");
            Check(s_getCounter(4) == bytesBefore, $"counter 4 after inert loop was {s_getCounter(4)}, expected {bytesBefore}");
            Check(s_getCounter(-2) == 0, $"scopes enabled (counter -2 = {s_getCounter(-2)}) with scopes inert");
        }

        // The API, System.Runtime.ArenaScope (internal to CoreLib): Open opens a
        // scope exactly when the GC entry point would, IsActive says so, and
        // Dispose closes it.
        CheckArenaScopeApi(expectActive);

        if (s_failure is not null)
        {
            Console.WriteLine("FAIL: " + s_failure);
            return 1;
        }

        Console.WriteLine("PASS active=" + (expectActive ? "True" : "False") + " conservative=" + (conservative ? "True" : "False") +
            " noBarrierCopy=" + (noBarrierCopy ? "True" : "False") + " noEscapeTable=" + (noEscapeTable ? "True" : "False"));
        return 100;
    }
}
