// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Zero-cost-when-unused microbenchmarks (test code only): the paths a runtime with the arena scope
// prototype adds or changes, measured with no scope ever opened. Run in three arms with the same DLL:
// stock, the product with DOTNET_GCArenaScopes unset, and the product with it set and no Open call
// (see zero-microbench.py). Every mode prints "RESULT <mode> <value> <unit>"; medians of the inner
// repetitions are printed, the driver takes medians over its interleaved rounds.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal static class ZeroCostBench
{
    static long s_sink;

    static double Median(double[] xs)
    {
        Array.Sort(xs);
        return xs[xs.Length / 2];
    }

    static void Result(string mode, double value, string unit) =>
        Console.WriteLine($"RESULT {mode} {value:F3} {unit}");

    static double MedianMs(Action op, int reps)
    {
        var ms = new double[reps];
        for (int r = 0; r < reps; r++)
        {
            long t0 = Stopwatch.GetTimestamp();
            op();
            ms[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        return Median(ms);
    }

    static void GcQuiet()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    public static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "idlerss";
        switch (mode)
        {
            case "ghandle":
            {
                const int N = 1_000_000;
                object o = new object();
                double ms = MedianMs(() =>
                {
                    for (int i = 0; i < N; i++)
                    {
                        GCHandle h = GCHandle.Alloc(o, GCHandleType.Normal);
                        s_sink += ReferenceEquals(h.Target, o) ? 1 : 0;
                        h.Free();
                    }
                }, 5);
                Result("ghandle", ms * 1_000_000.0 / N, "ns/op");
                break;
            }
            case "monitor":
            {
                const int N = 1_000_000;
                double ms = MedianMs(() =>
                {
                    for (int i = 0; i < N; i++)
                    {
                        object o = new object();
                        Monitor.Enter(o);
                        Monitor.Exit(o);
                        s_sink++;
                    }
                }, 5);
                Result("monitor", ms * 1_000_000.0 / N, "ns/op");
                break;
            }
            case "getgen":
            {
                const int N = 10_000_000;
                object o = new object();
                double ms = MedianMs(() =>
                {
                    for (int i = 0; i < N; i++) s_sink += GC.GetGeneration(o);
                }, 5);
                Result("getgen", ms * 1_000_000.0 / N, "ns/op");
                break;
            }
            case "threads":
            {
                const int N = 10_000;
                double ms = MedianMs(() =>
                {
                    for (int i = 0; i < N; i++)
                    {
                        var t = new Thread(static () => { });
                        t.Start();
                        t.Join();
                    }
                }, 3);
                Result("threads", ms * 1_000.0 / N, "us/thread");
                break;
            }
            case "alloc1":
            case "alloc6":
            case "alloc12":
            {
                int threads = mode switch { "alloc1" => 1, "alloc6" => 6, _ => 12 };
                const int PerThread = 1_000_000;
                double ms = MedianMs(() =>
                {
                    var ts = new Thread[threads];
                    for (int t = 0; t < threads; t++)
                    {
                        ts[t] = new Thread(() =>
                        {
                            long sink = 0;
                            for (int i = 0; i < PerThread; i++) sink += new byte[24].Length;
                            s_sink += sink;
                        });
                        ts[t].Start();
                    }
                    foreach (var t in ts) t.Join();
                }, 3);
                Result(mode, ms * 1_000_000.0 / ((double)threads * PerThread), "ns/alloc");
                break;
            }
            case "suspend":
            {
                const int N = 200;
                static async Task Suspensions(int n)
                {
                    for (int i = 0; i < n; i++) await Task.Delay(1).ConfigureAwait(false);
                }
                var task = Suspensions(N);
                long t0 = Stopwatch.GetTimestamp();
                task.GetAwaiter().GetResult();
                Result("suspend", Stopwatch.GetElapsedTime(t0).TotalMilliseconds * 1_000_000.0 / N, "ns/suspension");
                break;
            }
            case "idlerss":
            {
                GcQuiet();
                long rss = Process.GetCurrentProcess().WorkingSet64;
                long managed = GC.GetTotalMemory(true);
                Result("idlerss.rss", rss, "bytes");
                Result("idlerss.managed", managed, "bytes");
                break;
            }
            default:
                Console.Error.WriteLine($"unknown mode {mode}");
                return 2;
        }
        GC.KeepAlive(s_sink);
        return 0;
    }
}
