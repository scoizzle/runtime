// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Flow arenas while server GC's dynamic adaptation (DATAS) changes the heap
// count. Many flows run at once; each builds objects with known contents,
// parks (Task.Delay, 1 to 60 ms) across other flows' GCs, hops threads, checks
// its objects, and leaves one in a shared store that outlives it (checked at
// every phase change and at the end). The load alternates between high (many
// flows and garbage-allocating threads) and low, so DATAS grows and shrinks the
// heap count while flows are parked and retired regions wait for a GC (the GC
// re-homes them, counter 15). The heap count comes from the GC's own
// GCGlobalHeapHistory events; the run fails if it never changed.
//
// Needs DOTNET_gcServer=1 DOTNET_gcConcurrent=0, U X S and GCArenaFlow=1; DATAS
// on (the default). Args: --seconds N (60), --phase-ms N (4000). Exit 100.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Item
{
    public long Id;
    public long[] Data;
    public Item Next;

    public static Item Make(long id)
    {
        Item head = null;
        for (int k = 0; k < 8; k++)
        {
            var it = new Item { Id = id * 8 + k, Data = new long[16], Next = head };
            for (int i = 0; i < 16; i++)
            {
                it.Data[i] = it.Id * 31 + i;
            }
            head = it;
        }
        return head;
    }

    public static bool Check(Item head, long id)
    {
        Item it = head;
        for (int k = 7; k >= 0; k--)
        {
            if (it == null || it.Id != id * 8 + k || it.Data == null || it.Data.Length != 16)
            {
                return false;
            }
            for (int i = 0; i < 16; i++)
            {
                if (it.Data[i] != it.Id * 31 + i)
                {
                    return false;
                }
            }
            it = it.Next;
        }
        return it == null;
    }
}

internal sealed class HeapListener : EventListener
{
    private int _last = -1;
    public int Changes;
    public readonly List<string> History = new List<string>();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName == null || !e.EventName.StartsWith("GCGlobalHeapHistory", StringComparison.Ordinal) || e.PayloadNames == null)
        {
            return;
        }
        int index = e.PayloadNames.IndexOf("NumHeaps");
        if (index < 0)
        {
            return;
        }
        int heaps = Convert.ToInt32(e.Payload[index]);
        lock (History)
        {
            if (_last >= 0 && heaps != _last)
            {
                Changes++;
                if (History.Count < 64)
                {
                    History.Add(_last + "->" + heaps);
                }
            }
            _last = heaps;
        }
    }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Func<IDisposable> s_begin =
        (Func<IDisposable>)typeof(object).Assembly.GetType("System.Runtime.ArenaFlowScope")!
            .GetMethod("Begin", Flags)!.CreateDelegate(typeof(Func<IDisposable>));
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private static readonly ConcurrentDictionary<long, Item> s_kept = new ConcurrentDictionary<long, Item>();
    private static long s_next;
    private static int s_failures;
    private static volatile bool s_high;
    private static volatile bool s_stop;

    private static async Task Flow(long id, int delayMs)
    {
        using (s_begin())
        {
            Item mine = Item.Make(id);
            await Task.Delay(delayMs);
            Item more = Item.Make(id + 1);
            await Task.Yield();
            if (!Item.Check(mine, id) || !Item.Check(more, id + 1))
            {
                Interlocked.Increment(ref s_failures);
                Console.WriteLine("FAIL: flow " + id + " objects corrupted after parking");
            }
            if ((id % 16) == 0)
            {
                s_kept[id] = mine;
            }
        }
    }

    private static void CheckKept(string where)
    {
        foreach (var kv in s_kept)
        {
            if (!Item.Check(kv.Value, kv.Key))
            {
                Interlocked.Increment(ref s_failures);
                Console.WriteLine("FAIL: kept " + kv.Key + " corrupted at " + where);
            }
        }
    }

    private static int Main(string[] args)
    {
        int seconds = 60, phaseMs = 4000;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--seconds") seconds = int.Parse(args[++i]);
            else if (args[i] == "--phase-ms") phaseMs = int.Parse(args[++i]);
        }
        using var listener = new HeapListener();
        ThreadPool.SetMinThreads(32, 32);
        var rnd = new Random(1);
        var sw = Stopwatch.StartNew();

        var garbage = new Thread[6];
        for (int t = 0; t < garbage.Length; t++)
        {
            garbage[t] = new Thread(() =>
            {
                object keep = null;
                while (!s_stop)
                {
                    if (s_high)
                    {
                        for (int i = 0; i < 1000; i++)
                        {
                            keep = new byte[256];
                        }
                    }
                    else
                    {
                        Thread.Sleep(5);
                    }
                }
                GC.KeepAlive(keep);
            }) { IsBackground = true };
            garbage[t].Start();
        }

        var running = new List<Task>();
        long phaseStart = 0;
        bool high = true;
        s_high = true;
        while (sw.ElapsedMilliseconds < seconds * 1000L)
        {
            if (sw.ElapsedMilliseconds - phaseStart > (high ? phaseMs : 2 * phaseMs))
            {
                high = !high;
                s_high = high;
                phaseStart = sw.ElapsedMilliseconds;
                CheckKept("phase change");
                if (s_kept.Count > 4000)
                {
                    s_kept.Clear();
                }
            }
            int batch = high ? 200 : 4;
            for (int i = 0; i < batch; i++)
            {
                long id = Interlocked.Add(ref s_next, 2);
                running.Add(Task.Run(() => Flow(id, 1 + rnd.Next(60))));
            }
            if (running.Count > 4000)
            {
                Task.WaitAll(running.ToArray());
                running.Clear();
            }
            Thread.Sleep(high ? 5 : 50);
        }
        Task.WaitAll(running.ToArray());
        s_stop = true;
        GC.Collect();
        CheckKept("end");

        Console.WriteLine("heap count changes: " + listener.Changes + " (" + string.Join(" ", listener.History) + ")");
        Console.WriteLine("flows begun " + s_counter(71) + ", closed " + s_counter(72) + ", reclaimed whole " + s_counter(73) +
            ", folded " + s_counter(74) + ", rehomed " + s_counter(15) + ", parked folds " + (s_counter(75) + s_counter(76)) +
            ", safe misses " + s_counter(53) + ", oracle flow checks " + s_counter(97));
        if (listener.Changes == 0)
        {
            Console.WriteLine("FAIL: the heap count never changed");
            s_failures++;
        }
        if (s_counter(53) != 0)
        {
            s_failures++;
        }
        Console.WriteLine("shared regions created " + s_counter(110) + ", condemned " + s_counter(108) + ", folded " + s_counter(109) +
            ", blocks " + s_counter(111) + ", R6 hits " + s_counter(103) + ", rehomed " + s_counter(15));
        Console.WriteLine(s_failures == 0 ? "PASSED" : "FAILED " + s_failures);
        return s_failures == 0 ? 100 : 1;
    }
}
