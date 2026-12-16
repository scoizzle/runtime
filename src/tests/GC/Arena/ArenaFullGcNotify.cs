// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena full-GC notification test (experimental GC prototype).
//
// check_for_full_gc used to run in the gen0 allocation slow path only after the
// arena branch, so an allocation the arena served never checked for an
// approaching full GC. GC.RegisterForFullGCNotification then reported the
// approach later than stock for a program allocating mostly inside scopes.
// The fix moves the check ahead of the arena branch, with the same lock held.
//
// The program first gives gen2 a consumed budget and exhausts gen1's (a 64 KB
// gen1 cap in the project), then registers for full-GC notification and
// allocates the same batches inside scopes or with no scope open, whichever
// the child was started with. Two closes in sixteen keep their batch: those
// scopes fold and the fold charges the gen0 budget exactly as ordinary gen0
// allocation does. The other fourteen reset and charge nothing (the wrong-hint
// bound pauses a thread more than 2 of whose last 16 closes fold, so more than
// two could not keep opening scopes). The stock check then notifies on its
// allocation-threshold path once its 2 MB gen0 gate opens. It records the bytes
// allocated at that point. The parent runs both children and requires the two
// points within Tolerance; the gate opens later in total bytes with scopes on
// because only the folding eighth charges gen0.
//
// Both children also run the setup before registering, so the notification
// cannot arrive before the measured phase.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate(typeof(Action));

    private const long MB = 1024 * 1024;
    // The two notification points may differ by this much (total bytes
    // allocated). Only the scopes that fold charge the gen0 budget, and the
    // wrong-hint bound allows at most 2 of 16 closes to fold, so the 2 MB gate
    // opens about eight times later in total bytes with scopes on. Well below
    // the gap the old order produced: it kept the scopes-on child silent until
    // a collection (a whole gen0 budget of folded bytes).
    private const long Tolerance = 20 * MB;
    // Stop looking after this much allocation: enough for the old order's
    // fold-paced collection, which is the first point it can notify at.
    private const long Cap = 192 * MB;

    // Kept live: one graph in gen2 (so gen2 has consumed part of its budget)
    // and one in gen1 (so gen1's budget is exhausted and the stock check takes
    // its allocation-threshold path).
    private static readonly List<byte[]> s_gen2 = new List<byte[]>();
    private static readonly List<byte[]> s_gen1 = new List<byte[]>();
    private static readonly List<byte[]> s_live = new List<byte[]>();

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(List<byte[]> into, int count, byte value)
    {
        for (int i = 0; i < count; i++)
        {
            byte[] b = new byte[4096];
            b[0] = value;
            into.Add(b);
        }
    }

    // Get the two budgets the stock check needs for its allocation-threshold
    // path, without a later GC resetting them before the measured loop:
    // - a live graph in gen2, so gen2 has consumed part of its budget (the
    //   check fires when less than 99 % of it remains);
    // - a live graph in gen1, so gen1's budget is exhausted (the check only
    //   looks at the gen2 budget then). The project caps gen1 at 64 KB.
    // Both graphs stay reachable, so nothing promotes or collects them before
    // the notification point.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrepareBudgets()
    {
        Fill(s_gen2, 2048, 2);
        GC.Collect(1, GCCollectionMode.Forced, blocking: true, compacting: true);
        Fill(s_gen1, 2048, 1);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static long s_sink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
        s_sink++;
    }

    // One measured batch, inside the scope when it opened. Two of every 16
    // batches are kept in a static list: they escape the scope, so those scopes
    // fold and the fold charges the gen0 budget exactly as ordinary gen0
    // allocation would. The other 14 are discarded and reset: they charge
    // nothing. Two folds per 16 closes is the wrong-hint bound (more than 2 in
    // 16 pauses the thread), so every batch opens a real scope while the gen0
    // budget still moves.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Batch(int n)
    {
        bool entered = s_enter();
        bool fold = (n & 15) >= 14;
        for (int i = 0; i < 32; i++)
        {
            byte[] b = new byte[4096];
            b[0] = 1;
            if (fold)
            {
                s_live.Add(b);
            }
            else
            {
                Touch(b);
            }
        }
        if (entered)
        {
            s_exit();
        }
    }

    private static int Child()
    {
        bool active = Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1";
        try
        {
            // Compile both paths before measuring.
            Batch(0);
            s_live.Clear();
            PrepareBudgets();

            GC.RegisterForFullGCNotification(10, 10);
            long start = GC.GetTotalAllocatedBytes(true);
            long bytes = 0;
            int iterations = 0;
            GCNotificationStatus status = GCNotificationStatus.Timeout;
            while (bytes < Cap)
            {
                Batch(iterations);
                iterations++;
                bytes = GC.GetTotalAllocatedBytes(true) - start;
                if ((iterations & 7) == 0)
                {
                    status = GC.WaitForFullGCApproach(0);
                    if (status == GCNotificationStatus.Succeeded)
                    {
                        break;
                    }
                }
            }
            bytes = GC.GetTotalAllocatedBytes(true) - start;
            long budget0 = (long)typeof(GC).GetMethod("GetGenerationBudget", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { 0 })!;
            Func<int, long> counter = (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", BindingFlags.NonPublic | BindingFlags.Static)!
                .CreateDelegate(typeof(Func<int, long>));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "STAT child active={0} status={1} bytes={2} iterations={3} gen0={4} gen1={5} gen2={6} budget0={7} opened={8} inert={9}",
                active ? 1 : 0, status, bytes, iterations,
                GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), budget0,
                counter(1), counter(3)));
            GC.CancelFullGCNotification();
            if (status != GCNotificationStatus.Succeeded)
            {
                Console.WriteLine("FAIL: no full-GC approach notification inside the measured loop");
                return 1;
            }
            return 100;
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + failure.Message);
            return 1;
        }
    }

    private static (int exit, string output) RunChild(string scopes)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, "\"" + typeof(Program).Assembly.Location + "\" --child")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["DOTNET_GCArenaScopes"] = scopes;
        using Process p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    private static long ParseBytes(string output)
    {
        foreach (string line in output.Split('\n'))
        {
            if (!line.StartsWith("STAT child ", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (string part in line.Substring(11).Trim().Split(' '))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == "bytes" &&
                    long.TryParse(part.Substring(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                {
                    return v;
                }
            }
        }
        return -1;
    }

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--child")
        {
            return Child();
        }

        try
        {
            // Scopes on first: it is the run that used to miss the check and
            // so has no notification at all.
            (int onExit, string onOut) = RunChild("1");
            (int offExit, string offOut) = RunChild("0");
            Console.Write(onOut);
            Console.Write(offOut);
            long on = ParseBytes(onOut);
            long off = ParseBytes(offOut);
            string state = string.Format(CultureInfo.InvariantCulture,
                "scopes on exit={0} bytes={1}; scopes off exit={2} bytes={3}; tolerance={4}",
                onExit, on, offExit, off, Tolerance);
            Console.WriteLine("STAT " + state);
            Check(onExit == 100 && offExit == 100, "a child did not reach the notification; " + state);
            Check(on > 0 && off > 0, "a child reported no allocation point; " + state);
            long difference = Math.Abs(on - off);
            Check(difference <= Tolerance, "the notification points differ by more than the tolerance; " + state);
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + failure.Message);
            return 1;
        }

        Console.WriteLine("PASS");
        return 100;
    }
}
