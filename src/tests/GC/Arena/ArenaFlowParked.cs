// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// What parked flow arenas cost an ephemeral GC (not a test): N flows each
// allocate about S bytes of small linked objects, some of them pointing at a
// young object, and park (await a gate). Then G gen0 GCs run while they are
// parked. Reports, per GC: arena bytes walked, walk time (mark and relocate,
// counter 93), regions with and without a card set, and the GC's own pause.
//
// usage: ArenaFlowParked --flows N --kb S [--gcs G] [--young-every K]
// Run with DOTNET_GCArenaFlowParkGCs=0 and a large DOTNET_GCArenaFlowParkedCap
// so that nothing is folded for being parked.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Cell
{
    public Cell Next;
    public object Ref;
    public long A, B;
}

internal static class ArenaFlowParked
{
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate(typeof(Func<int, long>));
    private static readonly Func<IDisposable> s_begin =
        (Func<IDisposable>)typeof(object).Assembly.GetType("System.Runtime.ArenaFlowScope")!
            .GetMethod("Begin", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate(typeof(Func<IDisposable>));

    private static object s_young = new object();

    private static async Task<long> Flow(int bytes, int youngEvery, Task gate, CountdownEvent ready)
    {
        using (s_begin())
        {
            Cell head = null;
            int count = bytes / 48;
            for (int i = 0; i < count; i++)
            {
                head = new Cell { Next = head, A = i, Ref = (youngEvery > 0 && (i % youngEvery) == 0) ? s_young : head };
            }
            ready.Signal();
            await gate;
            long sum = 0;
            for (Cell c = head; c != null; c = c.Next)
            {
                sum += c.A;
            }
            return sum;
        }
    }

    private static int Main(string[] args)
    {
        int flows = 256, kb = 10, gcs = 20, youngEvery = 0;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--flows": flows = int.Parse(args[++i]); break;
                case "--kb": kb = int.Parse(args[++i]); break;
                case "--gcs": gcs = int.Parse(args[++i]); break;
                case "--young-every": youngEvery = int.Parse(args[++i]); break;
                default: Console.WriteLine("unknown argument " + args[i]); return 1;
            }
        }
        ThreadPool.SetMinThreads(64, 64);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new CountdownEvent(flows);
        var tasks = new Task<long>[flows];
        for (int f = 0; f < flows; f++)
        {
            tasks[f] = Task.Run(() => Flow(kb * 1024, youngEvery, gate.Task, ready));
        }
        ready.Wait();
        // No full GC here: a blocking gen2 GC folds every open flow arena.

        long w0 = s_counter(82), m0 = s_counter(93), g0 = s_counter(94), nc0 = s_counter(84), wc0 = s_counter(85), ip0 = s_counter(83);
        double totalPauseMs = 0, maxPauseMs = 0;
        for (int i = 0; i < gcs; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            GC.Collect(0);
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            totalPauseMs += ms;
            maxPauseMs = Math.Max(maxPauseMs, ms);
        }
        long walked = s_counter(82) - w0, micros = s_counter(93) - m0, walkGcs = s_counter(94) - g0;
        long noCard = s_counter(84) - nc0, withCard = s_counter(85) - wc0, inPlace = s_counter(83) - ip0;
        gate.SetResult();
        Task.WaitAll(tasks);
        double perGc = Math.Max(1, walkGcs);
        Console.WriteLine($"RESULT flows={flows} kb={kb} youngEvery={youngEvery} gcs={gcs} walkGcs={walkGcs} " +
            $"inPlaceMBPerGc={inPlace / perGc / 1048576.0:F2} walkedMBPerGc={walked / perGc / 1048576.0:F2} walkUsPerGc={micros / perGc:F0} " +
            $"regionsWithCardPerGc={withCard / perGc:F1} regionsNoCardPerGc={noCard / perGc:F1} " +
            $"gcMsMean={totalPauseMs / gcs:F3} gcMsMax={maxPauseMs:F3}");
        return 100;
    }
}
