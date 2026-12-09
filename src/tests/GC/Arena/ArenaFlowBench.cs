// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Await-resume micro-benchmark for the flow arena prototype (not a test).
//
// One thread resumes an async method N times through a custom awaiter (the
// driver calls the stored continuation), so every resume runs
// AsyncStateMachineBox.MoveNext -> ExecutionContext.RunInternal with the
// method's (non-default) context: one install and one removal of the
// context per resume, on the measuring thread. Reports nanoseconds and
// user-mode instructions (perf_event_open, when the kernel allows it) per
// resume.
//
// usage: ArenaFlowBench [--resumes N] [--rounds R] [--flow] [--cpu C]
//   --flow: the async method runs inside a flow arena (each resume attaches
//   and detaches the thread), otherwise without one.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class Resumer : ICriticalNotifyCompletion
{
    public Action Continuation;
    public Resumer GetAwaiter() => this;
    public bool IsCompleted => false;
    public void GetResult() { }
    public void OnCompleted(Action continuation) => Continuation = continuation;
    public void UnsafeOnCompleted(Action continuation) => Continuation = continuation;
}

internal static class FlowLoop
{
    private static readonly AsyncLocal<object> s_local = new AsyncLocal<object>();
    private static readonly object s_marker = new object();
    internal static long s_count;

    internal static async void Loop(Resumer resumer, bool flow)
    {
        IDisposable scope = null;
        if (flow)
        {
            Type t = typeof(object).Assembly.GetType("System.Runtime.ArenaFlowScope");
            scope = (IDisposable)t?.GetMethod("Begin", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
            if (scope == null)
            {
                Console.WriteLine("NOTE: no flow (flow arenas off)");
            }
        }
        // A non-default context: every resume installs it and removes it.
        s_local.Value = s_marker;
        while (true)
        {
            await resumer;
            s_count++;
        }
    }

}

internal static unsafe class ArenaFlowBench
{
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SysCall5(long number, void* attr, int pid, int cpu, int groupFd, ulong flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, void* buf, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int pid, nint cpusetsize, ulong* mask);

    private static int s_fd = -1;

    private static int OpenInstructionCounter()
    {
        byte* attr = stackalloc byte[136];
        new Span<byte>(attr, 136).Clear();
        *(uint*)(attr + 0) = 0;          // PERF_TYPE_HARDWARE
        *(uint*)(attr + 4) = 112;        // size
        *(ulong*)(attr + 8) = 1;         // PERF_COUNT_HW_INSTRUCTIONS
        *(ulong*)(attr + 40) = (1UL << 5) | (1UL << 6); // exclude_kernel, exclude_hv
        return (int)SysCall5(298, attr, 0, -1, -1, 0);
    }

    private static long Instructions()
    {
        if (s_fd < 0)
        {
            return 0;
        }
        ulong v;
        return read(s_fd, &v, 8) == 8 ? (long)v : 0;
    }

    private static int Main(string[] args)
    {
        long resumes = 2_000_000;
        int rounds = 5;
        bool flow = false;
        int cpu = -1;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--resumes": resumes = long.Parse(args[++i]); break;
                case "--rounds": rounds = int.Parse(args[++i]); break;
                case "--flow": flow = true; break;
                case "--cpu": cpu = int.Parse(args[++i]); break;
                default: Console.WriteLine("unknown argument " + args[i]); return 1;
            }
        }
        if (cpu >= 0)
        {
            ulong mask = 1UL << cpu;
            sched_setaffinity(0, sizeof(ulong), &mask);
        }
        s_fd = OpenInstructionCounter();

        var resumer = new Resumer();
        FlowLoop.Loop(resumer, flow);

        // Warm-up, then time for tiering to finish.
        for (int i = 0; i < 300_000; i++)
        {
            resumer.Continuation();
        }
        Thread.Sleep(1000);
        for (int i = 0; i < 300_000; i++)
        {
            resumer.Continuation();
        }
        Thread.Sleep(500);

        double bestNs = double.MaxValue;
        double bestIns = double.MaxValue;
        for (int r = 0; r < rounds; r++)
        {
            long i0 = Instructions();
            long t0 = Stopwatch.GetTimestamp();
            for (long i = 0; i < resumes; i++)
            {
                resumer.Continuation();
            }
            long t1 = Stopwatch.GetTimestamp();
            long i1 = Instructions();
            double ns = (t1 - t0) * 1e9 / Stopwatch.Frequency / resumes;
            double ins = (double)(i1 - i0) / resumes;
            Console.WriteLine($"round {r}: {ns:F2} ns/resume, {ins:F2} instructions/resume");
            bestNs = Math.Min(bestNs, ns);
            bestIns = Math.Min(bestIns, ins);
        }
        Console.WriteLine($"RESULT flow={flow} best_ns={bestNs:F2} best_instructions={bestIns:F2} counter={(s_fd >= 0 ? "on" : "off")} resumes={FlowLoop.s_count}");
        return 100;
    }
}
