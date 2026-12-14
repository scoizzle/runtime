// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): microbenchmark for audit finding 6,
// the escape test in the reference store barrier.
//
// Stores one long-lived (gen2) reference into a gen2 object[] many times. The
// reference is not in an arena region, so the barrier takes its common path;
// the destination is old, so the old-to-young compare runs as well. Prints the
// median nanoseconds per store. Run it in three processes (see
// run-offcost.sh): this build with GCArenaScopes=0, this build with
// GCArenaScopes=1 and no scope open, and the stock runtime.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

internal static class ArenaStoreBench
{
    private static object[] s_destination;
    private static object s_value;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long StoreLoop(object[] destination, object value, int stores)
    {
        for (int i = 0; i < stores; i++)
        {
            destination[i & 1023] = value;
        }
        return destination[stores & 1023] == null ? 0 : 1;
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }

    public static int Main()
    {
        s_destination = new object[1024];
        s_value = new object();
        // Both the array and the value must be old: a gen0 destination would
        // take the stock early exit and never reach the old-to-young compare.
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        const int stores = 20_000_000;
        long sink = 0;
        for (int i = 0; i < 20; i++)
        {
            sink += StoreLoop(s_destination, s_value, 100_000);
        }

        double[] results = new double[5];
        for (int run = 0; run < results.Length; run++)
        {
            Stopwatch watch = Stopwatch.StartNew();
            sink += StoreLoop(s_destination, s_value, stores);
            watch.Stop();
            results[run] = watch.Elapsed.TotalMilliseconds * 1_000_000.0 / stores;
        }

        GC.KeepAlive(sink);
        Console.WriteLine("store-loop stores={0} ns/store {1:F3}", stores, Median(results));
        return 100;
    }
}
