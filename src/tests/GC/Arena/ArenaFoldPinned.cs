// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Scopes whose folded regions stay live, until the free regions run out.
// Every scope of the fill phase keeps one small object and pins it with a
// pinned GCHandle, so its region (a basic region each, folded into gen0) can
// never be freed. Under a small explicit hard limit (1 GB: the reserved range
// is then about 5 GB, under 1,300 basic regions) the range is used up after a
// few thousand scopes. From then on a scope finds no free region: the GC may
// start one GC to get regions back, but a GC can free none of these, so
// starting one per scope would turn every later scope into a GC on a heap
// that only grows. The after phase keeps opening folding scopes and counts the
// GCs; in the trickle variant it also frees two pinned objects every 25
// scopes, so each GC frees a region or two and scopes keep running out again.
//
// Every folding scope (pinning in the fill phase, storing into a static ring
// in the after phase) is preceded by fifteen control scopes that allocate a
// little and reset: the product's wrong-hint bound (gc_heap::arena_note_close)
// pauses a thread more than 2 of whose last 16 closes folded, so the test
// keeps one fold per 16 closes, one fold of margin for the GCs that the
// region shortage starts (they fold an open control scope). The control scopes come first, so
// a region that comes free goes to them, they reset and cache it, and the
// folding scope that follows folds that region: every round still uses up one
// region. A
// child fails if the bound made any enter inert (counter 74).
//
// The parent runs one child per GC mode (server, workstation), with and
// without the oracle (DOTNET_GCArenaVerifyClose=1), plain and trickle, each
// with DOTNET_GCArenaScopes=1 and the explicit hard limit. A child fails if an allocation
// throws, if the range was never used up (no scope went without a region: the
// run proves nothing), if the after phase started more gen0 GCs than its bound
// (the region shortage's own, at most 100, plus twice what the reset budget
// starts for the phase's resets, plus 10; see MaxRegionShortageGcs), or if it
// took more than MaxAfterMs.
//
// Args (parent): --fill N (scopes that pin, 2500), --after N (scopes after,
// 3000), --only svr|wks. Exit 100 on success.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

internal static class Program
{
    // The after phase's bound on gen0 GCs: the region shortage's own GCs (a
    // handful when scopes spill without one: at most 100), plus the GCs the
    // reset budget starts for the phase's resets (its control scopes reset):
    // twice the bytes reset over the smallest reset budget seen during the
    // phase, plus 10 (gc_heap::arena_update_reset_gc_budget: four times the
    // gen0 budget, clamped to [one gen0 budget, 1 GB]). The bound must stay
    // below one GC per scope, the bug the guard was written for, or the run
    // fails as proving nothing.
    private const int MaxRegionShortageGcs = 100;
    private const long MaxAfterMs = 30_000;
    // 1 GB (GC settings are hexadecimal).
    private const string HardLimitHex = "0x40000000";

    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static Func<int, long> s_generationBudget;

    // The reset budget the product uses (gc_heap::arena_update_reset_gc_budget), from the live
    // gen0 budget: four times it, clamped to [one gen0 budget, 1 GB]. Under server GC
    // GetGenerationBudget reads one heap's budget, the product sums them, so this is a lower bound
    // there, which only widens the test's bound.
    private static long ResetBudget()
    {
        long g = s_generationBudget(0);
        return Math.Min(Math.Max(4 * g, g), 0x40000000);
    }
    private static Func<bool> s_enter;
    private static Action s_exit;
    private static Func<int, long> s_counter;

    private const int ScopesClosed = 2;
    private const int FoldedExit = 6;
    private const int FoldedCap = 7;
    private const int FoldedGc = 8;
    private const int ResetAtClose = 32;
    private const int BytesReclaimedAtClose = 33;
    private const int GcsNoRegion = 72;
    private const int SpillsNoRegion = 73;
    private const int WrongHintInert = 74;

    private static readonly object[] s_ring = new object[256];

    private static long C(int id) => s_counter(id);

    // Nothing escapes and nothing is kept: the scope resets when it gets a
    // region. Its arrays go to a method that is not inlined, so the JIT
    // cannot allocate them on the stack (an empty close is not a reset).
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ControlScope(int i)
    {
        bool entered = s_enter();
        for (int k = 0; k < 4; k++)
        {
            Touch(new byte[32 + ((i + k) & 31)]);
        }
        if (entered)
        {
            s_exit();
        }
    }

    private static void ControlScopes(int i)
    {
        for (int k = 0; k < 15; k++)
        {
            ControlScope(i + k);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    private static long WithRegion() => C(FoldedExit) + C(FoldedCap) + C(FoldedGc) + C(ResetAtClose);

    private static int Child(int fill, int after, bool trickle)
    {
        MethodInfo enter = typeof(GC).GetMethod("_EnterArenaScope", Flags);
        MethodInfo exit = typeof(GC).GetMethod("_ExitArenaScope", Flags);
        MethodInfo counter = typeof(GC).GetMethod("_GetArenaCounter", Flags);
        s_generationBudget = (Func<int, long>)typeof(GC).GetMethod("GetGenerationBudget", Flags)!.CreateDelegate(typeof(Func<int, long>));
        if ((enter == null) || (exit == null) || (counter == null))
        {
            Console.WriteLine("FAIL: arena scope API not found");
            return 1;
        }
        s_enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
        s_exit = (Action)exit.CreateDelegate(typeof(Action));
        s_counter = (Func<int, long>)counter.CreateDelegate(typeof(Func<int, long>));
        if (!s_enter())
        {
            Console.WriteLine("FAIL: scopes are not active (the run would prove nothing)");
            return 1;
        }
        s_exit();

        var handles = new GCHandle[fill];
        long closes0 = C(ScopesClosed), with0 = WithRegion();
        try
        {
            for (int i = 0; i < fill; i++)
            {
                ControlScopes(i);
                bool entered = s_enter();
                byte[] keep = new byte[64];
                keep[0] = (byte)i;
                // A pinned handle: the scope folds (the handle is an escape)
                // and its region can never be freed while the handle lives.
                handles[i] = GCHandle.Alloc(keep, GCHandleType.Pinned);
                if (entered)
                {
                    s_exit();
                }
            }

            long fillNoRegion = Math.Max(0, (C(ScopesClosed) - closes0) - (WithRegion() - with0));
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long c72 = C(GcsNoRegion), c73 = C(SpillsNoRegion);
            long closes1 = C(ScopesClosed), with1 = WithRegion();
            long c33 = C(BytesReclaimedAtClose);
            long minResetBudget = ResetBudget();
            int freed = 0;
            var sw = Stopwatch.StartNew();
            for (int j = 0; j < after; j++)
            {
                ControlScopes(j);
                bool entered = s_enter();
                var o = new byte[32 + (j & 63)];
                o[0] = (byte)j;
                s_ring[j & (s_ring.Length - 1)] = o;
                if (entered)
                {
                    s_exit();
                }
                if ((j & 255) == 0)
                {
                    minResetBudget = Math.Min(minResetBudget, ResetBudget());
                }
                if (trickle && ((j % 25) == 24) && (freed + 2 <= fill))
                {
                    handles[freed++].Free();
                    handles[freed++].Free();
                }
            }
            long ms = sw.ElapsedMilliseconds;
            int ag0 = GC.CollectionCount(0) - g0;
            minResetBudget = Math.Min(minResetBudget, ResetBudget());
            long resetBytes = C(BytesReclaimedAtClose) - c33;
            long maxAfterGcs = MaxRegionShortageGcs + (2 * (resetBytes / Math.Max(1, minResetBudget))) + 10;
            long afterNoRegion = Math.Max(0, (C(ScopesClosed) - closes1) - (WithRegion() - with1));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "STAT server={0} trickle={1} fill={2} fillNoRegion={3} after={4} afterNoRegion={5} afterMs={6} " +
                "afterGcs={7}/{8}/{9} regionGcs(c72)={10} spillsNoRegion(c73)={11} committedMB={12} wrongHintInert(c74)={13} " +
                "resetMB={14} minResetBudgetMB={15} maxAfterGcs={16}",
                System.Runtime.GCSettings.IsServerGC ? 1 : 0, trickle ? 1 : 0, fill, fillNoRegion, after, afterNoRegion, ms,
                ag0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2, C(GcsNoRegion) - c72, C(SpillsNoRegion) - c73,
                GC.GetGCMemoryInfo().TotalCommittedBytes >> 20, C(WrongHintInert),
                resetBytes >> 20, minResetBudget >> 20, maxAfterGcs));

            string failure = null;
            if (C(WrongHintInert) != 0)
            {
                failure = $"the wrong-hint bound made {C(WrongHintInert)} enters inert (at most 2 of any 16 closes may fold)";
            }
            else if ((fillNoRegion + afterNoRegion) == 0)
            {
                failure = "no scope went without a region: the range was never used up (raise --fill)";
            }
            else if (maxAfterGcs >= after)
            {
                failure = $"the bound on the after phase's GCs ({maxAfterGcs}) is not below one GC per scope ({after}): the run proves nothing";
            }
            else if (ag0 > maxAfterGcs)
            {
                failure = $"{ag0} gen0 GCs in the after phase ({after} scopes), more than {maxAfterGcs} (100 + 2 x {resetBytes} bytes reset / reset budget {minResetBudget} + 10)";
            }
            else if (ms > MaxAfterMs)
            {
                failure = $"the after phase took {ms} ms, more than {MaxAfterMs}";
            }
            for (int i = freed; i < fill; i++)
            {
                if (((byte[])handles[i].Target)[0] != (byte)i)
                {
                    failure ??= $"pinned object {i} changed";
                }
                handles[i].Free();
            }
            if (failure != null)
            {
                Console.WriteLine("FAIL: " + failure);
                return 1;
            }
            return 100;
        }
        catch (OutOfMemoryException e)
        {
            Console.WriteLine("FAIL: allocation threw " + e.GetType().Name);
            return 1;
        }
    }

    private static (int exit, string output) RunChild(string args, IDictionary<string, string> env, int timeoutMs)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, "\"" + typeof(Program).Assembly.Location + "\" " + args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var kv in env)
        {
            psi.Environment[kv.Key] = kv.Value;
        }
        using Process p = Process.Start(psi)!;
        var sb = new StringBuilder();
        var lk = new object();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (lk) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (lk) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            p.WaitForExit();
            lock (lk) return (-999, sb.ToString());
        }
        p.WaitForExit();
        lock (lk) return (p.ExitCode, sb.ToString());
    }

    private static int Main(string[] args)
    {
        int fill = 2500, after = 3000;
        bool child = false, trickle = false;
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--child") { child = true; }
            else if (a == "--trickle") { trickle = true; }
            else if ((a == "--fill") && (i + 1 < args.Length)) { fill = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--after") && (i + 1 < args.Length)) { after = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--only") && (i + 1 < args.Length)) { only = args[++i]; }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + a);
                return 1;
            }
        }

        if (child)
        {
            return Child(fill, after, trickle);
        }

        int result = 100;
        foreach (string gc in new[] { "svr", "wks" })
        {
            if ((only != null) && (only != gc))
            {
                continue;
            }
            foreach (string oracle in new[] { "0", "1" })
            {
                foreach (bool tr in new[] { false, true })
                {
                    var env = new Dictionary<string, string>
                    {
                        ["DOTNET_gcServer"] = (gc == "svr") ? "1" : "0",
                        ["DOTNET_gcConcurrent"] = "0",
                        ["DOTNET_GCHeapHardLimit"] = HardLimitHex,
                        ["DOTNET_GCArenaScopes"] = "1",
                        ["DOTNET_GCArenaVerifyClose"] = oracle,
                    };
                    string label = $"{gc} oracle={oracle} {(tr ? "trickle" : "plain")}";
                    string childArgs = string.Format(CultureInfo.InvariantCulture, "--child --fill {0} --after {1}{2}", fill, after, tr ? " --trickle" : "");
                    var (exit, output) = RunChild(childArgs, env, 300_000);
                    foreach (string line in output.Split('\n'))
                    {
                        if (line.StartsWith("STAT ", StringComparison.Ordinal) || line.StartsWith("FAIL", StringComparison.Ordinal))
                        {
                            Console.WriteLine($"  {label}: {line.Trim()}");
                        }
                    }
                    if (exit != 100)
                    {
                        Console.WriteLine($"FAIL: {label}: child exit {exit}");
                        string tail = output.Length > 2000 ? output.Substring(output.Length - 2000) : output;
                        Console.WriteLine(tail);
                        result = 1;
                    }
                }
            }
        }

        Console.WriteLine(result == 100 ? "PASS" : "FAIL");
        return result;
    }
}
