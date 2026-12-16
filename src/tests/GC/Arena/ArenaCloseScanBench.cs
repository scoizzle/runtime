// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): microbenchmark of the close check's
// conservative stack scan (vm/arenaclosecheck.cpp, ScanStack, ScanStackAvx2 and ScanStackNeon).
//
// One thread opens a scope, allocates 1 KB in it and closes it, over and over,
// with the stack some frames deep: each frame below the loop holds 256 bytes of
// locals, so the scan of every close reads that much more. Nothing refers to
// the scope at its close, so every scope resets and the scan finds no hit: the
// figure is the cost of a check that finds nothing.
//
// Prints, per depth: closes a second, and how many closes did not reset or did
// not open (both must be 0 for the figure to mean anything).
//
// usage: corerun ArenaCloseScanBench.dll [seconds per depth, default 2] [depths, default 0,64,512,2048]
// with DOTNET_GCArenaScopes=1 DOTNET_gcConcurrent=0. Compare two runtimes in
// interleaved rounds on a quiet machine (STRIP-NOTES (v) and (w)).

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class ArenaCloseScanBench
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private const int ScopesOpened = 1;
    private const int RegionsResetAtClose = 32;

    private static long s_iterations;

    private struct Locals256
    {
        public long L00, L01, L02, L03, L04, L05, L06, L07, L08, L09, L10, L11, L12, L13, L14, L15;
        public long L16, L17, L18, L19, L20, L21, L22, L23, L24, L25, L26, L27, L28, L29, L30, L31;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Use(ref Locals256 locals) => locals.L00 + locals.L31;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Sink(object o)
    {
    }

    // 1 KB that reaches the heap: eight arrays of 128 bytes each.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Work()
    {
        for (int i = 0; i < 8; i++)
        {
            Sink(new byte[104]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long Loop(double seconds)
    {
        long closes = 0;
        Stopwatch watch = Stopwatch.StartNew();
        do
        {
            for (int i = 0; i < 500; i++)
            {
                bool entered = s_enter();
                Work();
                if (entered)
                {
                    s_exit();
                }
                closes++;
            }
        }
        while (watch.Elapsed.TotalSeconds < seconds);
        s_iterations = closes;
        return (long)(closes / watch.Elapsed.TotalSeconds);
    }

    // The frames below the loop: 256 bytes of locals each, and not a tail call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Deep(int depth, double seconds)
    {
        Locals256 locals = default;
        locals.L00 = depth;
        long rate = (depth == 0) ? Loop(seconds) : Deep(depth - 1, seconds);
        return rate + Use(ref locals) - depth;
    }

    public static int Main(string[] args)
    {
        double seconds = (args.Length > 0) ? double.Parse(args[0]) : 2.0;
        string[] depths = ((args.Length > 1) ? args[1] : "0,64,512,2048").Split(',');

        // Compiles everything and gives the thread its cached region.
        Deep(4, 0.2);

        foreach (string text in depths)
        {
            int depth = int.Parse(text);
            long opened = s_counter(ScopesOpened), reset = s_counter(RegionsResetAtClose);
            long rate = Deep(depth, seconds);
            opened = s_counter(ScopesOpened) - opened;
            reset = s_counter(RegionsResetAtClose) - reset;
            Console.WriteLine($"depth={depth} closes_per_sec={rate} not_reset={opened - reset} inert={s_iterations - opened}");
        }
        return 100;
    }
}
