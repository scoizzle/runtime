// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes: the free regions server GC keeps committed for scopes decay
// (experimental GC prototype).
//
// Under server GC a heap's free-region budget grows by the basic regions its
// scopes took since the last GC, decayed by half per GC once they take fewer
// (gc_heap::compute_basic_region_budgets): without it every fold's region was
// decommitted by the GC and committed again by the next scope. A process that
// folded a burst of scopes and then stops must return to the stock budget.
//
// The parent runs one child per DATAS mode (on, the default; off:
// DOTNET_GCDynamicAdaptationMode=0) with scopes on, and three with scopes off
// as the baseline. Each child runs a burst (--threads workers for --burst-ms,
// each iteration a scope that folds and fifteen that reset, the most folding the
// product sustains with its GCs folding open scopes too: one fold per 16
// closes), then --idle induced gen0 GCs 100 ms apart (server GC
// decommits free regions gradually between GCs). With scopes on the child
// fails unless the rule kept regions during the burst (counter 82 grew), no
// region is kept after the idle GCs (counter 83 is 0), and the number of
// regions kept dropped to zero within log2 (most kept) + 2 GCs. The parent
// fails unless the child's committed and resident memory after the idle GCs
// are within 2x the median of the scopes-off children plus 32 MB.
//
// Args (parent): --burst-ms N (2000), --threads N (16), --idle N (20).
// Exit 100 on success.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

internal sealed class Kept
{
    public long Value;
    public int[] Data = new int[16];
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static Func<bool> s_enter;
    private static Action s_exit;
    private static Func<int, long> s_counter;

    private const int RegionsKept = 82;
    private const int RegionsKeptNow = 83;
    private const double MemFactor = 2.0;
    private const long MemSlackMB = 32;
    // The same explicit hard limit as ArenaFoldPressure, so the run does not
    // depend on the machine.
    private const string HardLimitHex = "0x3a68e5800";

    private static volatile bool s_stop;
    private static Kept[][] s_live;
    private static long s_sink;

    private static long C(int id) => (s_counter != null) ? s_counter(id) : 0;

    private static long ResidentMB()
    {
        // /proc exists only on Linux; elsewhere (macOS) the runtime reads the
        // resident set size from the OS (Environment.WorkingSet).
        if (!OperatingSystem.IsLinux())
        {
            return Environment.WorkingSet / (1024 * 1024);
        }
        try
        {
            foreach (string line in System.IO.File.ReadAllLines("/proc/self/status"))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                {
                    return long.Parse(line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
                }
            }
        }
        catch (Exception)
        {
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    // Nothing escapes and nothing is kept: the scope resets. Its arrays go to
    // a method that is not inlined, so the JIT cannot allocate them on the
    // stack (an empty close is not a reset).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlScope(int seed)
    {
        bool entered = (s_enter != null) && s_enter();
        for (int k = 0; k < 4; k++)
        {
            Touch(new byte[32 + ((seed + k) & 31)]);
        }
        if (entered)
        {
            s_exit();
        }
    }

    private static void Worker(int id)
    {
        var rng = new Random(9100 + id);
        Kept[] slice = s_live[id];
        for (int i = 0; !s_stop; i++)
        {
            bool entered = (s_enter != null) && s_enter();
            var kept = new Kept { Value = i };
            s_sink += new byte[16 + rng.Next(48)].Length;
            // An older array: the store is an escape, and the scope folds.
            slice[rng.Next(slice.Length)] = kept;
            if (entered)
            {
                s_exit();
            }
            for (int k = 0; k < 15; k++)
            {
                ControlScope(i + k);
            }
        }
    }

    private static int Child(int threads, int burstMs, int idle)
    {
        MethodInfo enter = typeof(GC).GetMethod("_EnterArenaScope", Flags);
        MethodInfo exit = typeof(GC).GetMethod("_ExitArenaScope", Flags);
        MethodInfo counter = typeof(GC).GetMethod("_GetArenaCounter", Flags);
        if ((enter != null) && (exit != null) && (counter != null))
        {
            s_enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
            s_exit = (Action)exit.CreateDelegate(typeof(Action));
            s_counter = (Func<int, long>)counter.CreateDelegate(typeof(Func<int, long>));
        }
        bool active = (s_enter != null) && s_enter();
        if (active)
        {
            s_exit();
        }

        s_live = new Kept[threads][];
        for (int t = 0; t < threads; t++)
        {
            s_live[t] = new Kept[1024];
        }
        long kept0 = C(RegionsKept);
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int id = t;
            workers[t] = new Thread(() => Worker(id));
            workers[t].Start();
        }
        Thread.Sleep(burstMs);
        s_stop = true;
        foreach (Thread w in workers)
        {
            w.Join();
        }
        long keptBurst = C(RegionsKept) - kept0;
        long committedBurst = GC.GetGCMemoryInfo().TotalCommittedBytes >> 20;

        // Idle: induced gen0 GCs, 100 ms apart.
        long mostKept = 0;
        int zeroAt = -1;
        var keptNow = new List<long>();
        for (int g = 0; g < idle; g++)
        {
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            long now = C(RegionsKeptNow);
            keptNow.Add(now);
            mostKept = Math.Max(mostKept, now);
            if ((now == 0) && (zeroAt < 0))
            {
                zeroAt = g + 1;
            }
            else if (now != 0)
            {
                zeroAt = -1;
            }
            Thread.Sleep(100);
        }
        long committed = GC.GetGCMemoryInfo().TotalCommittedBytes >> 20;
        long resident = ResidentMB();
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "STAT active={0} server={1} datas={2} regionsKeptInBurst(c82)={3} committedAfterBurstMB={4} keptPerIdleGc(c83)={5} " +
            "keptZeroAfterGcs={6} committedMB={7} residentMB={8}",
            active ? 1 : 0, System.Runtime.GCSettings.IsServerGC ? 1 : 0,
            Environment.GetEnvironmentVariable("DOTNET_GCDynamicAdaptationMode") == "0" ? 0 : 1,
            keptBurst, committedBurst, string.Join(",", keptNow), zeroAt, committed, resident));
        GC.KeepAlive(s_live);

        if (active)
        {
            if (keptBurst <= 0)
            {
                Console.WriteLine("FAIL: no region was kept for scopes during the burst (counter 82); the rule did not run");
                return 1;
            }
            if (keptNow[keptNow.Count - 1] != 0)
            {
                Console.WriteLine($"FAIL: {keptNow[keptNow.Count - 1]} regions still kept for scopes after {idle} idle GCs (counter 83)");
                return 1;
            }
            int bound = (int)Math.Ceiling(Math.Log2(Math.Max(1, mostKept))) + 2;
            if ((zeroAt < 0) || (zeroAt > bound))
            {
                Console.WriteLine($"FAIL: the regions kept for scopes reached zero after {zeroAt} idle GCs, more than log2 ({mostKept}) + 2 = {bound}");
                return 1;
            }
        }
        return 100;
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
            if (kv.Value == null)
            {
                psi.Environment.Remove(kv.Key);
            }
            else
            {
                psi.Environment[kv.Key] = kv.Value;
            }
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

    private static Dictionary<string, long> ParseStat(string output)
    {
        var d = new Dictionary<string, long>();
        foreach (string line in output.Split('\n'))
        {
            if (!line.StartsWith("STAT ", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (string part in line.Substring(5).Trim().Split(' '))
            {
                int eq = part.IndexOf('=');
                if ((eq > 0) && long.TryParse(part.Substring(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                {
                    d[part.Substring(0, eq)] = v;
                }
            }
        }
        return d;
    }

    private static int Main(string[] args)
    {
        int burstMs = 2000, threads = 16, idle = 20;
        bool child = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--child") { child = true; }
            else if ((a == "--burst-ms") && (i + 1 < args.Length)) { burstMs = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--threads") && (i + 1 < args.Length)) { threads = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else if ((a == "--idle") && (i + 1 < args.Length)) { idle = int.Parse(args[++i], CultureInfo.InvariantCulture); }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + a);
                return 1;
            }
        }
        if (child)
        {
            return Child(threads, burstMs, idle);
        }

        string childArgs = string.Format(CultureInfo.InvariantCulture, "--child --burst-ms {0} --threads {1} --idle {2}", burstMs, threads, idle);
        int result = 100;
        foreach (bool datas in new[] { true, false })
        {
            string mode = datas ? "datas-on" : "datas-off";
            Dictionary<string, long> Run(bool scopes, int run)
            {
                var env = new Dictionary<string, string>
                {
                    ["DOTNET_gcServer"] = "1",
                    ["DOTNET_gcConcurrent"] = "0",
                    ["DOTNET_GCHeapHardLimit"] = HardLimitHex,
                    ["DOTNET_GCDynamicAdaptationMode"] = datas ? null : "0",
                    ["DOTNET_GCArenaScopes"] = scopes ? "1" : null,
                };
                var (exit, output) = RunChild(childArgs, env, 300_000);
                string label = $"{mode} scopes-{(scopes ? "on" : "off")}" + (scopes ? "" : $" #{run}");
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
                    result = 1;
                }
                Dictionary<string, long> stat = ParseStat(output);
                if (scopes && (stat.GetValueOrDefault("active") != 1))
                {
                    Console.WriteLine($"FAIL: {label}: scopes did not enter (an inert run proves nothing)");
                    result = 1;
                }
                return stat;
            }

            Dictionary<string, long> on = Run(true, 0);
            Dictionary<string, long>[] off = { Run(false, 1), Run(false, 2), Run(false, 3) };
            foreach (string key in new[] { "committedMB", "residentMB" })
            {
                double[] offs = off.Select(x => (double)x.GetValueOrDefault(key, 0)).OrderBy(x => x).ToArray();
                double median = offs[1];
                double limit = (MemFactor * median) + MemSlackMB;
                long valueOn = on.GetValueOrDefault(key, -1);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0}: {1} after the idle GCs on={2} off(median)={3} (limit {4:F0})", mode, key, valueOn, median, limit));
                if ((valueOn < 0) || (valueOn > limit))
                {
                    Console.WriteLine($"FAIL: {mode}: {key} {valueOn} with scopes on after the idle GCs, more than {MemFactor} x scopes off + {MemSlackMB} MB");
                    result = 1;
                }
            }
        }

        Console.WriteLine(result == 100 ? "PASS" : "FAIL");
        return result;
    }
}
