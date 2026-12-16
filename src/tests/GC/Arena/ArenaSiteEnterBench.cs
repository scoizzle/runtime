// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): the per-site back-off's inert enter at
// 1, 2, 4, 8 and 12 threads, on one shared ArenaScope.Open call site
// (STRIP-NOTES (w.4)).
//
// All threads call the same dynamic method, so they share one site. The method
// opens a scope, allocates `bytes` (1 KB by default), and disposes it. Each
// thread loops for `seconds`; the figure is ns per open+close, normalised to
// one thread (elapsed * threads / operations), plus the aggregate opens a
// second, and counters 100/101 (inert enters, probes).
//
// usage: corerun ArenaSiteEnterBench.dll [threads, "1,2,4,8,12"] [bytes, 1024] [seconds, 2] [open|none]
// with DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaScopes=1 and
// DOTNET_GCArenaSiteBackoffBytes set to a threshold for the inert arm (32768)
// or 0 for the control. Compare runtimes interleaved, exclusively, medians of 5.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

internal static class ArenaSiteEnterBench
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type s_scopeType = typeof(object).Assembly.GetType("System.Runtime.ArenaScope", throwOnError: true)!;
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Sink(object o)
    {
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Work(int bytes)
    {
        for (int left = bytes; left > 0; left -= 1024)
        {
            Sink(new byte[1000]);
        }
    }

    // The one shared call site: bool site(int bytes) { var s = ArenaScope.Open(); Work(bytes); s.Dispose(); return s.IsActive; }
    // With open == false: bool site(int bytes) { Work(bytes); return true; } (the no-scope control).
    private static Func<int, bool> EmitSite(bool open)
    {
        var dm = new DynamicMethod("Site", typeof(bool), new[] { typeof(int) }, typeof(ArenaSiteEnterBench).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        if (open)
        {
            LocalBuilder scope = il.DeclareLocal(s_scopeType);
            LocalBuilder active = il.DeclareLocal(typeof(bool));
            il.Emit(OpCodes.Call, s_scopeType.GetMethod("Open", Flags, Type.EmptyTypes)!);
            il.Emit(OpCodes.Stloc, scope);
            il.Emit(OpCodes.Ldloca, scope);
            il.Emit(OpCodes.Call, s_scopeType.GetMethod("get_IsActive", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!);
            il.Emit(OpCodes.Stloc, active);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(ArenaSiteEnterBench).GetMethod(nameof(Work))!);
            il.Emit(OpCodes.Ldloca, scope);
            il.Emit(OpCodes.Call, s_scopeType.GetMethod("Dispose", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!);
            il.Emit(OpCodes.Ldloc, active);
        }
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(ArenaSiteEnterBench).GetMethod(nameof(Work))!);
            il.Emit(OpCodes.Ldc_I4_1);
        }
        il.Emit(OpCodes.Ret);
        return (Func<int, bool>)dm.CreateDelegate(typeof(Func<int, bool>));
    }

    private static long Run(int threads, int bytes, double seconds, bool open, out long opened)
    {
        Func<int, bool> site = EmitSite(open);
        var start = new ManualResetEventSlim(false);
        var ops = new long[threads];
        var opens = new long[threads];
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            workers[t] = new Thread(() =>
            {
                start.Wait();
                long n = 0, o = 0;
                Stopwatch w = Stopwatch.StartNew();
                do
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        if (site(bytes))
                        {
                            o++;
                        }
                        n++;
                    }
                }
                while (w.Elapsed.TotalSeconds < seconds);
                ops[index] = n;
                opens[index] = o;
            });
            workers[t].IsBackground = true;
            workers[t].Start();
        }

        start.Set();
        long total = 0, totalOpened = 0;
        foreach (Thread t in workers)
        {
            t.Join();
        }
        for (int i = 0; i < threads; i++)
        {
            total += ops[i];
            totalOpened += opens[i];
        }
        opened = totalOpened;
        return total;
    }

    public static int Main(string[] args)
    {
        string list = (args.Length > 0) ? args[0] : "1,2,4,8,12";
        int bytes = (args.Length > 1) ? int.Parse(args[1]) : 1024;
        double seconds = (args.Length > 2) ? double.Parse(args[2]) : 2.0;
        bool open = (args.Length > 3) ? args[3] != "none" : true;

        // Let the runtime settle and give this thread its cached region.
        Run(1, bytes, 0.2, open, out _);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        foreach (string text in list.Split(','))
        {
            int threads = int.Parse(text);
            long inert0 = s_counter(100), probes0 = s_counter(101);
            Stopwatch w = Stopwatch.StartNew();
            long ops = Run(threads, bytes, seconds, open, out long opened);
            double elapsed = w.Elapsed.TotalSeconds;
            long inert = s_counter(100) - inert0, probes = s_counter(101) - probes0;
            Console.WriteLine($"threads={threads} ns_per_op={1e9 * elapsed * threads / ops:F1} mops_per_sec={ops / elapsed / 1e6:F1} " +
                              $"open_rate={100.0 * opened / ops:F3}% inert_enters={inert} probes={probes}");
        }
        return 100;
    }
}
