// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): item 7, the feature off changes
// nothing. A fixed allocation program, run with GCArenaScopes=0 on the arena
// build and on upstream stock; the two outputs must show identical collection
// counts per generation and GCMemoryInfo generation sizes within the tolerance
// stated by the runner (ArenaOffSame.sh). It opens no scope and uses no arena
// API, so it also runs on stock CoreLib.

using System;

internal static class ArenaOffSame
{
    private static readonly object[] s_keep = new object[256];
    private static int s_keepIndex;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Keep(object value)
    {
        s_keep[s_keepIndex++ & 255] = value;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Workload(int rounds)
    {
        for (int round = 0; round < rounds; round++)
        {
            int length = 100 + (round % 17) * 13;
            object[] array = new object[length];
            for (int i = 0; i < length; i++)
            {
                array[i] = new object();
            }
            if ((round % 5) == 0)
            {
                Keep(array);
            }
            if ((round % 40) == 0)
            {
                // A few larger, short-lived allocations (still small object
                // heap) so promotion of the survivors and card marking see a
                // mixed pattern.
                object[] larger = new object[4000];
                larger[0] = array;
                Keep(larger);
            }
        }
    }

    public static int Main()
    {
        // Warm up code paths and fill the keep array with old objects, then
        // start from one compacted full collection so counts are comparable.
        Workload(200);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        int g0 = GC.CollectionCount(0);
        int g1 = GC.CollectionCount(1);
        int g2 = GC.CollectionCount(2);

        Workload(4000);

        Console.WriteLine("counts g0={0} g1={1} g2={2}",
            GC.CollectionCount(0) - g0,
            GC.CollectionCount(1) - g1,
            GC.CollectionCount(2) - g2);

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        for (int generation = 0; generation < info.GenerationInfo.Length; generation++)
        {
            GCGenerationInfo generationInfo = info.GenerationInfo[generation];
            Console.WriteLine("gen {0} before={1} after={2}",
                generation, generationInfo.SizeBeforeBytes, generationInfo.SizeAfterBytes);
        }
        Console.WriteLine("heap size={0} fragmented={1} committed={2}",
            info.HeapSizeBytes, info.FragmentedBytes, info.TotalCommittedBytes);
        return 100;
    }
}
