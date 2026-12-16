// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): cost of one scope's enter, open, 1 KB
// and close (and of the same at a site whose scopes are large enough to stay
// open), for the per-call-site size back-off's before/after figure (STRIP-NOTES
// (w)).
//
// One call site: a dynamic method that opens a scope with ArenaScope.Open,
// allocates `bytes`, and disposes it, called from the loop. The back-off is off
// by default: with GCArenaSiteBackoffBytes unset or 0 every call opens. With it
// set (32,768 is the design's threshold) and 1 KB scopes, the site goes inert
// after one window (64 closes) and only every 1,024th enter is a probe; the
// figure is then the inert enter's.
//
// usage: corerun ArenaEnterCostBench.dll [bytes, default 1024] [seconds, default 2]
// with DOTNET_GCArenaScopes=1 DOTNET_gcConcurrent=0 and, for the inert figure,
// DOTNET_GCArenaSiteBackoffBytes=32768. Compare runtimes in interleaved rounds
// under the machine lock; medians of 5.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

internal static class ArenaEnterCostBench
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

    // The one call site: bool site(int bytes) { var s = ArenaScope.Open(); Work(bytes); s.Dispose(); return s.IsActive; }
    private static Func<int, bool> EmitSite()
    {
        var dm = new DynamicMethod("Site", typeof(bool), new[] { typeof(int) }, typeof(ArenaEnterCostBench).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder scope = il.DeclareLocal(s_scopeType);
        LocalBuilder open = il.DeclareLocal(typeof(bool));
        il.Emit(OpCodes.Call, s_scopeType.GetMethod("Open", Flags, Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, scope);
        il.Emit(OpCodes.Ldloca, scope);
        il.Emit(OpCodes.Call, s_scopeType.GetMethod("get_IsActive", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!);
        il.Emit(OpCodes.Stloc, open);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(ArenaEnterCostBench).GetMethod(nameof(Work))!);
        il.Emit(OpCodes.Ldloca, scope);
        il.Emit(OpCodes.Call, s_scopeType.GetMethod("Dispose", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!);
        il.Emit(OpCodes.Ldloc, open);
        il.Emit(OpCodes.Ret);
        return (Func<int, bool>)dm.CreateDelegate(typeof(Func<int, bool>));
    }

    private static long s_ops;
    private static double s_elapsed;

    private static long Run(Func<int, bool> site, int bytes, double seconds)
    {
        long ops = 0, opened = 0;
        Stopwatch watch = Stopwatch.StartNew();
        do
        {
            for (int i = 0; i < 1000; i++)
            {
                if (site(bytes))
                {
                    opened++;
                }
                ops++;
            }
        }
        while (watch.Elapsed.TotalSeconds < seconds);
        s_ops = ops;
        s_elapsed = watch.Elapsed.TotalSeconds;
        return opened;
    }

    public static int Main(string[] args)
    {
        int bytes = (args.Length > 0) ? int.Parse(args[0]) : 1024;
        double seconds = (args.Length > 1) ? double.Parse(args[1]) : 2.0;
        Func<int, bool> site = EmitSite();

        // Compile and give the thread its cached region; let a small site reach its
        // window's decision before the measured run.
        for (int i = 0; i < 200; i++)
        {
            site(bytes);
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long inert0 = s_counter(100), probes0 = s_counter(101);
        long opened = Run(site, bytes, seconds);
        long ops = s_ops;
        long inert = s_counter(100) - inert0, probes = s_counter(101) - probes0;
        Console.WriteLine($"bytes={bytes} ns_per_op={1e9 * s_elapsed / ops:F1} ops={ops} opened={opened} " +
                          $"inert_enters={inert} probes={probes} open_rate={100.0 * opened / ops:F3}%");
        return 100;
    }
}
