// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): microbenchmark for audit finding 6,
// the per-word escape scan after a bulk reference copy.
//
// One object[] of 1,000 elements is copied into another, many times. Prints
// the median nanoseconds per Array.Copy. Run it in three processes (see
// run-offcost.sh): this build with GCArenaScopes=0, this build with
// GCArenaScopes=1 and no scope open, and the stock runtime. With no scope open
// no arena region holds an object, so the escape scan must be skipped for the
// whole copy (one check) and the three figures must agree within noise.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

internal static class ArenaBulkCopyBench
{
    private const int Elements = 1000;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long CopyMany(object[] source, object[] destination, int copies)
    {
        for (int i = 0; i < copies; i++)
        {
            Array.Copy(source, destination, Elements);
        }
        return destination[Elements - 1] == null ? 0 : 1;
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }

    public static int Main()
    {
        object[] source = new object[Elements];
        object[] destination = new object[Elements];
        object value = new object();
        for (int i = 0; i < Elements; i++)
        {
            source[i] = value;
        }

        // One old holder keeps the copied references reachable.
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.KeepAlive(value);

        const int copies = 20_000;
        long sink = 0;
        for (int i = 0; i < 20; i++)
        {
            sink += CopyMany(source, destination, 100);
        }

        double[] results = new double[5];
        for (int run = 0; run < results.Length; run++)
        {
            Stopwatch watch = Stopwatch.StartNew();
            sink += CopyMany(source, destination, copies);
            watch.Stop();
            results[run] = watch.Elapsed.TotalMilliseconds * 1_000_000.0 / copies;
        }

        GC.KeepAlive(sink);
        Console.WriteLine("bulk-copy elements={0} copies={1} ns/copy {2:F2}", Elements, copies, Median(results));
        return 100;
    }
}
