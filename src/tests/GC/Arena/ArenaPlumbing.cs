// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection;
using System.Runtime;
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

    private static void CheckArenaScopeApi(bool expectActive)
    {
        Type scopeType = typeof(object).Assembly.GetType("System.Runtime.ArenaScope", throwOnError: true)!;
        MethodInfo open = scopeType.GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes)!;
        PropertyInfo isActive = scopeType.GetProperty("IsActive", BindingFlags.NonPublic | BindingFlags.Instance)!;

        long openedBefore = s_getCounter(1);
        long closedBefore = s_getCounter(2);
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
        bool expectActive =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1" &&
            !conservative && !noBarrierCopy;

        long openedBefore = s_getCounter(1);
        long closedBefore = s_getCounter(2);
        long inertBefore = s_getCounter(3);

        bool entered = s_enter();
        Check(entered == expectActive, $"enter returned {entered}, expected {expectActive}");

        if (expectActive)
        {
            Check(s_getCounter(0) == 1, $"counter 0 after enter was {s_getCounter(0)}, expected 1");

            bool nested = s_enter();
            Check(!nested, "nested enter returned true");
            Check(s_getCounter(0) == 1, $"counter 0 after nested enter was {s_getCounter(0)}, expected 1");

            s_exit();
            Check(s_getCounter(0) == 0, $"counter 0 after exit was {s_getCounter(0)}, expected 0");

            s_exit();
            Check(s_getCounter(0) == 0, $"counter 0 after second exit was {s_getCounter(0)}, expected 0");

            Check(s_getCounter(1) == openedBefore + 1, $"counter 1 after enter/exit was {s_getCounter(1)}, expected {openedBefore + 1}");
            Check(s_getCounter(2) == closedBefore + 1, $"counter 2 after enter/exit was {s_getCounter(2)}, expected {closedBefore + 1}");
            Check(s_getCounter(3) == inertBefore + 1, $"counter 3 after nested enter was {s_getCounter(3)}, expected {inertBefore + 1}");

            long openedLoop = s_getCounter(1);
            long closedLoop = s_getCounter(2);
            for (int i = 0; i < 1000; i++)
            {
                Check(s_enter(), $"loop enter {i} returned false");
                Check(s_getCounter(0) == 1, $"loop counter 0 after enter {i} was {s_getCounter(0)}, expected 1");
                s_exit();
                Check(s_getCounter(0) == 0, $"loop counter 0 after exit {i} was {s_getCounter(0)}, expected 0");
            }

            Check(s_getCounter(1) == openedLoop + 1000, $"counter 1 after loop was {s_getCounter(1)}, expected {openedLoop + 1000}");
            Check(s_getCounter(2) == closedLoop + 1000, $"counter 2 after loop was {s_getCounter(2)}, expected {closedLoop + 1000}");

            Check(s_enter(), "enter before cross-thread check returned false");
            Thread thread = new Thread(() => { s_otherThreadCounter = s_getCounter(0); });
            thread.Start();
            thread.Join();
            Check(s_otherThreadCounter == 0, $"counter 0 on second thread was {s_otherThreadCounter}, expected 0");
            s_exit();
            Check(s_getCounter(0) == 0, $"counter 0 after final exit was {s_getCounter(0)}, expected 0");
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
            " noBarrierCopy=" + (noBarrierCopy ? "True" : "False"));
        return 100;
    }
}
