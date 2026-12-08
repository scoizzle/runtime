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

    private static void Check(bool condition, string what)
    {
        if (!condition && s_failure is null)
        {
            s_failure = what;
        }
    }

    private static int Main()
    {
        bool expectActive =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1" &&
            !GCSettings.IsServerGC;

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
        }

        if (s_failure is not null)
        {
            Console.WriteLine("FAIL: " + s_failure);
            return 1;
        }

        Console.WriteLine("PASS active=" + (expectActive ? "True" : "False"));
        return 100;
    }
}
