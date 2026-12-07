// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Workload benchmark for the experimental GC "arena scope" prototype: does
// reuse mode still win when the scope body does real work, when other threads
// allocate normally, and against the GC configurations people actually run?
//
// One run executes --threads worker threads, each running --iterations
// iterations of one body (--body alloc|json|text|compute|compute-hashonly),
// optionally inside an arena scope per iteration (--mode scope), plus
// --bg-threads background threads that never use scopes and allocate garbage
// at a fixed rate while keeping a rolling window of objects alive. It prints
// one JSON line: elapsed time, iterations/s, GC counts, pause distribution and
// promoted bytes from an in-process GC event listener, peak RSS, CPU cores
// busy, bytes allocated per iteration, per-iteration latency percentiles, the
// share of iterations during which a collection happened (and their latency
// against the others), and arena counter deltas.
//
// Scope contract (reuse mode): when a scope closes, nothing may refer to an
// object allocated inside it. Each body is a NoInlining method returning a
// long, called (through the NoInlining dispatcher Bodies.Run) from the method
// that enters and exits the scope. Bodies read per-thread state allocated
// before measurement (input text, prebuilt graphs) but never store into it.
// Warm-up iterations always run without scopes on each worker thread, and
// every measured iteration repeats one of the warm-up iterations (same seed),
// whose checksum is compared after the scope closes.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

internal enum BodyKind { Alloc, Json, Text, Compute, ComputeHashOnly }

internal sealed class Options
{
    public BodyKind Body = BodyKind.Alloc;
    public bool Scope;
    public int ScopeSize;
    public int Threads = 1;
    public int Iterations = 10000;
    public int Warmup = 100;
    public int BgThreads;
    public double BgMbPerSec;
    public double BgRetainMb;
    public int HashRounds = 2;
    public bool Progress;
    public string Variant = "";
    public string Label = "";
}

// A node of the alloc/compute object graph.
internal sealed class Node
{
    public Node Next;
    public Node Child;
    public byte[] Data;
    public string Text;
    public long Value;
}

// json body model.
public sealed class Address
{
    public string Street { get; set; }
    public string City { get; set; }
    public string Zip { get; set; }
    public string Country { get; set; }
}

public sealed class LineItem
{
    public string Sku { get; set; }
    public string Name { get; set; }
    public int Quantity { get; set; }
    public double UnitPrice { get; set; }
    public List<string> Attributes { get; set; }
}

public sealed class Order
{
    public int Id { get; set; }
    public string Customer { get; set; }
    public string Email { get; set; }
    public bool Priority { get; set; }
    public double Total { get; set; }
    public Address ShipTo { get; set; }
    public List<LineItem> Items { get; set; }
    public List<string> Tags { get; set; }
}

// text body record.
internal sealed class Rec
{
    public string Name;
    public string Category;
    public int Qty;
    public double Price;
}

// Per-worker-thread inputs, allocated before measurement. Bodies only read it.
internal sealed class ThreadState
{
    public string TextInput;
    public Node[] Prebuilt;    // compute-hashonly: the graph of each warm-up seed
}

internal static class Bodies
{
    // json: items per order and orders per iteration (calibrated to ~100 KB/iteration
    // before any scope run; see the bytesPerIteration field).
    public const int JsonItems = 35;
    public const int JsonOrders = 3;
    // text: input lines and passes over the input per iteration.
    public const int TextLines = 60;
    public const int TextPasses = 3;
    public const int AllocBytes = 100000;

    public static JsonSerializerOptions s_jsonOptions;
    public static Comparison<Rec> s_recCompare;

    private const int NodeBytes = 56;
    private const int ArrayOverhead = 24;
    private const int StringOverhead = 22;

    public static void Init()
    {
        s_jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        s_recCompare = static (a, b) =>
        {
            int c = b.Qty.CompareTo(a.Qty);
            return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Next(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public static ulong IterationSeed(int thread, int iteration)
    {
        ulong s = ((ulong)(uint)thread << 32) ^ (uint)iteration ^ 0x5DEECE66DUL;
        return Next(ref s);
    }

    public static ThreadState CreateState(Options o, int thread)
    {
        var st = new ThreadState();
        var sb = new StringBuilder();
        ulong s = 0xC0FFEEUL + (ulong)thread;
        string[] cats = { "books", "garden", "tools", "toys", "food", "music", "sports", "office" };
        for (int i = 0; i < TextLines; i++)
        {
            ulong r = Next(ref s);
            sb.Append("item").Append(1000 + (int)(r % 9000)).Append('-').Append((char)('a' + (int)((r >> 20) % 26)))
              .Append(',').Append(1 + (int)((r >> 8) % 500))
              .Append(',').Append(((r >> 30) % 100000 / 100.0).ToString("F2", CultureInfo.InvariantCulture))
              .Append(',').Append(cats[(int)((r >> 40) % (ulong)cats.Length)])
              .Append('\n');
        }
        st.TextInput = sb.ToString();
        if (o.Body == BodyKind.ComputeHashOnly)
        {
            st.Prebuilt = new Node[o.Warmup];
            for (int k = 0; k < o.Warmup; k++) st.Prebuilt[k] = BuildGraph(IterationSeed(thread, k), AllocBytes);
        }
        return st;
    }

    // The scope body: everything a scope covers is below this call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Run(BodyKind body, ulong seed, int k, int hashRounds, ThreadState st)
    {
        switch (body)
        {
            case BodyKind.Alloc: return Alloc(seed);
            case BodyKind.Json: return Json(seed);
            case BodyKind.Text: return Text(seed, st.TextInput);
            case BodyKind.Compute: return Compute(seed, hashRounds);
            case BodyKind.ComputeHashOnly: return HashOnly(st.Prebuilt[k], hashRounds);
            default: return 0;
        }
    }

    // ---- alloc: the ArenaBench workload (graph of ~100 KB, walk, checksum) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Alloc(ulong seed) => Walk(BuildGraph(seed, AllocBytes));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Node BuildGraph(ulong seed, int bytes)
    {
        ulong s = seed;
        Node head = null;
        long allocated = 0;
        while (allocated < bytes)
        {
            ulong r = Next(ref s);
            Node node = new Node();
            node.Value = (long)(r >> 3);
            allocated += NodeBytes;
            int kind = (int)(r & 15);
            if (kind < 7)
            {
                int len = 64 + (int)((r >> 8) % 961);
                byte[] data = new byte[len];
                data[0] = (byte)(r >> 16);
                data[len / 2] = (byte)(r >> 24);
                data[len - 1] = (byte)(r >> 32);
                node.Data = data;
                allocated += ArrayOverhead + len;
            }
            else if (kind == 7)
            {
                int len = 8 + (int)((r >> 8) % 120);
                node.Text = new string((char)('a' + (int)((r >> 20) % 26)), len);
                allocated += StringOverhead + 2 * len;
            }
            else if (kind >= 13)
            {
                int children = 1 + (int)((r >> 40) & 3);
                Node chain = null;
                for (int c = 0; c < children; c++)
                {
                    Node child = new Node();
                    child.Value = (long)(r >> (c + 1)) + c;
                    child.Next = chain;
                    chain = child;
                    allocated += NodeBytes;
                }
                node.Child = chain;
            }
            node.Next = head;
            head = node;
        }
        return head;
    }

    private static long Walk(Node head)
    {
        long sum = 0;
        for (Node n = head; n != null; n = n.Next)
        {
            sum = sum * 31 + n.Value;
            byte[] d = n.Data;
            if (d != null) sum = sum * 31 + d.Length + d[0] + (d[d.Length / 2] << 8) + ((long)d[d.Length - 1] << 16);
            string t = n.Text;
            if (t != null) sum = sum * 31 + t.Length + t[0] + t[t.Length - 1];
            for (Node c = n.Child; c != null; c = c.Next) sum = sum * 31 + c.Value;
        }
        return sum;
    }

    // ---- compute: alloc plus hashing every buffer hashRounds times ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Compute(ulong seed, int rounds)
    {
        Node head = BuildGraph(seed, AllocBytes);
        return Walk(head) ^ HashGraph(head, rounds);
    }

    // The same hashing and walk over a graph built before measurement: the
    // difference to Compute is building the graph (allocation) and collecting it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long HashOnly(Node head, int rounds) => Walk(head) ^ HashGraph(head, rounds);

    private static long HashGraph(Node head, int rounds)
    {
        ulong h = 14695981039346656037UL;
        for (Node n = head; n != null; n = n.Next)
        {
            byte[] d = n.Data;
            if (d == null) continue;
            for (int r = 0; r < rounds; r++)
            {
                for (int i = 0; i < d.Length; i++)
                {
                    h = (h ^ d[i]) * 1099511628211UL;
                }
            }
        }
        return (long)h;
    }

    // ---- json: order graph -> UTF-8 -> parse back -> checksum ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Json(ulong seed)
    {
        long sum = 0;
        ulong s = seed;
        for (int o = 0; o < JsonOrders; o++)
        {
            Order order = BuildOrder(ref s);
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(order, s_jsonOptions);
            Order back = JsonSerializer.Deserialize<Order>(utf8, s_jsonOptions);
            sum = sum * 31 + utf8.Length;
            sum = sum * 31 + back.Id + back.Customer.Length + back.Email.Length + (back.Priority ? 1 : 0) + (long)(back.Total * 100);
            sum = sum * 31 + back.ShipTo.City.Length + back.ShipTo.Zip[0];
            foreach (LineItem li in back.Items)
            {
                sum = sum * 31 + li.Quantity + li.Sku.Length + li.Name[li.Name.Length - 1] + (long)(li.UnitPrice * 100) + li.Attributes.Count;
            }
            sum = sum * 31 + back.Tags.Count;
        }
        return sum;
    }

    private static Order BuildOrder(ref ulong s)
    {
        ulong r = Next(ref s);
        var order = new Order
        {
            Id = (int)(r % 1000000),
            Customer = "Customer " + (r >> 20) % 100000,
            Email = "user" + (r >> 30) % 100000 + "@example.com",
            Priority = (r & 1) != 0,
            ShipTo = new Address
            {
                Street = (r >> 8) % 999 + " Main Street",
                City = "City" + (r >> 12) % 500,
                Zip = ((r >> 16) % 90000 + 10000).ToString(CultureInfo.InvariantCulture),
                Country = "US",
            },
            Items = new List<LineItem>(),
            Tags = new List<string> { "web", "tier" + (r >> 40) % 4, "region" + (r >> 44) % 8 },
        };
        double total = 0;
        for (int i = 0; i < JsonItems; i++)
        {
            ulong q = Next(ref s);
            var li = new LineItem
            {
                Sku = "SKU-" + (q % 1000000).ToString("D6", CultureInfo.InvariantCulture),
                Name = "Product name " + (q >> 20) % 10000,
                Quantity = 1 + (int)((q >> 8) % 20),
                UnitPrice = (q >> 32) % 100000 / 100.0,
                Attributes = new List<string> { "color:" + (q >> 24) % 16, "size:" + (q >> 28) % 6 },
            };
            total += li.Quantity * li.UnitPrice;
            order.Items.Add(li);
        }
        order.Total = Math.Round(total, 2);
        return order;
    }

    // ---- text: split/parse CSV-like text, dictionary, list, sort, format, hash ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Text(ulong seed, string input)
    {
        long sum = 0;
        int mult = 1 + (int)(seed % 7);
        int rot = (int)((seed >> 8) % TextLines);
        for (int pass = 0; pass < TextPasses; pass++)
        {
            string[] lines = input.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var byCategory = new Dictionary<string, int>();
            var recs = new List<Rec>(lines.Length);
            for (int j = 0; j < lines.Length; j++)
            {
                string line = lines[(j + rot + pass) % lines.Length];
                string[] parts = line.Split(',');
                var rec = new Rec
                {
                    Name = parts[0],
                    Qty = int.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture) * mult,
                    Price = double.Parse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture),
                    Category = parts[3],
                };
                byCategory.TryGetValue(rec.Category, out int q);
                byCategory[rec.Category] = q + rec.Qty;
                recs.Add(rec);
            }
            recs.Sort(s_recCompare);
            var sb = new StringBuilder(256);
            foreach (Rec rec in recs)
            {
                sb.Append(rec.Name).Append(':').Append((rec.Qty * rec.Price).ToString("F2", CultureInfo.InvariantCulture)).Append(';');
            }
            foreach (KeyValuePair<string, int> kv in byCategory)
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            string result = sb.ToString();
            ulong h = 14695981039346656037UL;
            foreach (char c in result) h = (h ^ c) * 1099511628211UL;
            sum = sum * 31 + (long)h + recs.Count;
        }
        return sum;
    }
}

// Collects one record per GC from the runtime's GC events, delivered in-process
// on the EventPipe dispatch thread. The callback allocates nothing itself; the
// boxed payload values are allocated by the dispatcher regardless.
internal sealed class GcListener : EventListener
{
    public const int Capacity = 1 << 19;
    private const int Mask = Capacity - 1;

    // Event ids of Microsoft-Windows-DotNETRuntime, GC keyword.
    private const int GCStartId = 1;          // GCStart_V2: Count, Depth, ...
    private const int GCEndId = 2;            // GCEnd_V1: Count, Depth
    private const int RestartEEEndId = 3;     // GCRestartEEEnd_V1
    private const int HeapStatsId = 4;        // GCHeapStats_V2: GenerationSizeN, TotalPromotedSizeN at 1,3,5,7 (gen0-3), 15 (gen4)
    private const int SuspendEEBeginId = 9;   // GCSuspendEEBegin_V1: Reason, Count

    // Indexed by GC index & Mask.
    public static readonly long[] Index = new long[Capacity];
    public static readonly byte[] Depth = new byte[Capacity];
    public static readonly long[] PauseTicks = new long[Capacity];   // -1 = not seen
    public static readonly long[] Promoted = new long[Capacity];     // -1 = not seen

    private static long s_suspendTicks;
    private static bool s_startedSinceSuspend;
    private static long s_currentIndex;
    private static int s_currentDepth;

    public static long LastCompleted;          // index of the last GC whose restart was seen
    public static int Sampling;                // 1 while heap sizes are sampled
    public static long MaxHeapSize;
    public static long MaxCommitted;
    public static long HeapSamples;
    public static long LastSampledIndex;
    public static long UnexpectedPayloads;
    public static long MaxHeapAfterGc;         // max over GCs of the GCHeapStats generation sizes (gen0-4)

    private static EventSource s_pending;
    private static bool s_ready;

    static GcListener()
    {
        PauseTicks.AsSpan().Fill(-1);
        Promoted.AsSpan().Fill(-1);
    }

    public GcListener()
    {
        s_ready = true;
        if (s_pending != null)
        {
            Enable(s_pending);
        }
    }

    private void Enable(EventSource source)
    {
        EnableEvents(source, EventLevel.Informational, (EventKeywords)1);
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            if (s_ready)
            {
                Enable(source);
            }
            else
            {
                // Called from the base constructor before ours has run.
                s_pending = source;
            }
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        switch (e.EventId)
        {
            case SuspendEEBeginId:
                s_suspendTicks = e.TimeStamp.Ticks;
                s_startedSinceSuspend = false;
                break;

            case GCStartId:
            {
                if (e.Payload == null || e.Payload.Count < 2 || e.Payload[0] is not uint count || e.Payload[1] is not uint depth)
                {
                    UnexpectedPayloads++;
                    break;
                }
                s_currentIndex = count;
                s_currentDepth = (int)depth;
                s_startedSinceSuspend = true;
                int slot = (int)(count & Mask);
                Index[slot] = count;
                Depth[slot] = (byte)depth;
                PauseTicks[slot] = -1;
                Promoted[slot] = -1;
                break;
            }

            case HeapStatsId:
            {
                if (!s_startedSinceSuspend)
                {
                    break;
                }
                var p = e.Payload;
                if (p == null || p.Count < 16 || p[1] is not ulong p0 || p[3] is not ulong p1 || p[5] is not ulong p2 ||
                    p[7] is not ulong p3 || p[15] is not ulong p4 || p[0] is not ulong s0 || p[2] is not ulong s1 ||
                    p[4] is not ulong s2 || p[6] is not ulong s3 || p[14] is not ulong s4)
                {
                    UnexpectedPayloads++;
                    break;
                }
                // Bytes that survived the condemned generations; equals GCMemoryInfo.PromotedBytes.
                long promoted = (long)p0;
                if (s_currentDepth >= 1) promoted += (long)p1;
                if (s_currentDepth >= 2) promoted += (long)(p2 + p3 + p4);
                Promoted[(int)(s_currentIndex & Mask)] = promoted;
                long heap = (long)(s0 + s1 + s2 + s3 + s4);
                if (Volatile.Read(ref Sampling) != 0 && heap > MaxHeapAfterGc) MaxHeapAfterGc = heap;
                break;
            }

            case RestartEEEndId:
                if (s_startedSinceSuspend)
                {
                    PauseTicks[(int)(s_currentIndex & Mask)] = e.TimeStamp.Ticks - s_suspendTicks;
                    s_startedSinceSuspend = false;
                    Volatile.Write(ref LastCompleted, s_currentIndex);
                    if (Volatile.Read(ref Sampling) != 0)
                    {
                        SampleHeap();
                    }
                }
                break;
        }
    }

    // At most once per GC, on the dispatch thread (never inside a scope).
    private static void SampleHeap()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        if (info.Index == LastSampledIndex)
        {
            return;
        }
        LastSampledIndex = info.Index;
        HeapSamples++;
        if (info.HeapSizeBytes > MaxHeapSize) MaxHeapSize = info.HeapSizeBytes;
        if (info.TotalCommittedBytes > MaxCommitted) MaxCommitted = info.TotalCommittedBytes;
    }
}


// Background load: threads that never use scopes. Each allocates units of
// garbage (a 4-node list with byte[] payloads, ~1.3 KB) at bgMbPerSec; one unit
// in four is stored into a per-thread ring sized so that all rings together hold
// bgRetainMb (a rolling window that ages out as it is overwritten), the rest die
// at once. Rings are filled unthrottled before measurement starts.
internal sealed class BgUnit
{
    public BgUnit Next;
    public byte[] Payload;
    public long Value;
}

internal sealed class Background
{
    private const int RetainEvery = 4;
    private readonly Options _o;
    private readonly Thread[] _threads;
    private readonly long[] _allocated;
    private readonly long[] _sleeps;
    private volatile bool _stop;
    private int _ready;
    private long _measureStartTs;
    private long[] _allocAtStart;

    public Background(Options o)
    {
        _o = o;
        _threads = new Thread[o.BgThreads];
        _allocated = new long[o.BgThreads];
        _sleeps = new long[o.BgThreads];
    }

    public void Start()
    {
        for (int t = 0; t < _threads.Length; t++)
        {
            _threads[t] = new Thread(Main) { IsBackground = true };
            _threads[t].Start(t);
        }
        while (Volatile.Read(ref _ready) < _threads.Length) Thread.Sleep(1);
    }

    public void MarkMeasureStart()
    {
        _measureStartTs = Stopwatch.GetTimestamp();
        _allocAtStart = new long[_threads.Length];
        for (int t = 0; t < _threads.Length; t++) _allocAtStart[t] = Volatile.Read(ref _allocated[t]);
    }

    // Bytes allocated by background threads since MarkMeasureStart.
    public long AllocatedSinceStart()
    {
        long sum = 0;
        for (int t = 0; t < _threads.Length; t++) sum += Volatile.Read(ref _allocated[t]) - _allocAtStart[t];
        return sum;
    }

    public void Stop()
    {
        _stop = true;
        foreach (Thread th in _threads) th.Join();
    }

    private static BgUnit MakeUnit(ref ulong s, out long bytes)
    {
        BgUnit head = null;
        bytes = 0;
        for (int i = 0; i < 4; i++)
        {
            ulong r = Bodies.Next(ref s);
            int len = 64 + (int)(r % 512);
            var u = new BgUnit { Next = head, Payload = new byte[len], Value = (long)r };
            u.Payload[0] = (byte)r;
            head = u;
            bytes += 40 + 24 + len;
        }
        return head;
    }

    private void Main(object arg)
    {
        int t = (int)arg;
        ulong s = 0xBADC0DEUL + (ulong)t;
        double perThreadRetain = _o.BgRetainMb * 1e6 / _threads.Length;
        int ringLen = Math.Max(1, (int)(perThreadRetain / 1300));
        var ring = new BgUnit[ringLen];
        long allocated = 0;
        for (int i = 0; i < ringLen; i++)
        {
            ring[i] = MakeUnit(ref s, out long b);
            allocated += b;
        }
        Volatile.Write(ref _allocated[t], allocated);
        Interlocked.Increment(ref _ready);

        double bytesPerTick = _o.BgMbPerSec * 1e6 / Stopwatch.Frequency;
        long startTs = Stopwatch.GetTimestamp();
        long startAlloc = allocated;
        int pos = 0, n = 0;
        long sleeps = 0;
        while (!_stop)
        {
            BgUnit u = MakeUnit(ref s, out long b);
            allocated += b;
            if (++n % RetainEvery == 0)
            {
                ring[pos] = u;
                if (++pos == ringLen) pos = 0;
            }
            if ((n & 7) == 0)
            {
                Volatile.Write(ref _allocated[t], allocated);
                long now = Stopwatch.GetTimestamp();
                if (allocated - startAlloc > (now - startTs) * bytesPerTick)
                {
                    Thread.Sleep(1);
                    sleeps++;
                }
            }
        }
        Volatile.Write(ref _allocated[t], allocated);
        _sleeps[t] = sleeps;
        GC.KeepAlive(ring);
    }
}

internal static class ArenaApi
{
    public static bool Present;
    public static Func<bool> Enter;
    public static Func<nuint, bool> EnterSized;
    public static Action Exit;
    public static Func<int, long> Counter;

    private static bool StubEnter() => false;
    private static bool StubEnterSized(nuint sizeHint) => false;
    private static void StubExit() { }
    private static long StubCounter(int id) => 0;

    public static void Bind()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo enter = typeof(GC).GetMethod("_EnterArenaScope", flags);
        MethodInfo exit = typeof(GC).GetMethod("_ExitArenaScope", flags);
        MethodInfo counter = typeof(GC).GetMethod("_GetArenaCounter", flags);
        MethodInfo enterSized = typeof(GC).GetMethod("_EnterArenaScopeSized", flags);
        if (enterSized != null)
        {
            EnterSized = (Func<nuint, bool>)enterSized.CreateDelegate(typeof(Func<nuint, bool>));
            RuntimeHelpers.PrepareMethod(enterSized.MethodHandle);
        }
        else
        {
            EnterSized = StubEnterSized;
        }
        if (enter != null && exit != null && counter != null)
        {
            Enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
            Exit = (Action)exit.CreateDelegate(typeof(Action));
            Counter = (Func<int, long>)counter.CreateDelegate(typeof(Func<int, long>));
            RuntimeHelpers.PrepareMethod(enter.MethodHandle);
            RuntimeHelpers.PrepareMethod(exit.MethodHandle);
            RuntimeHelpers.PrepareMethod(counter.MethodHandle);
            Present = true;
        }
        else
        {
            Enter = StubEnter;
            Exit = StubExit;
            Counter = StubCounter;
            Present = false;
        }
    }
}

internal sealed class Run
{
    private readonly Options _o;
    private readonly long[] _checksum;
    private readonly long[] _mismatches;
    private readonly long[] _enterTrue;
    private readonly long[] _enterFalse;
    private readonly long[] _endTimestamp;
    private readonly long[] _threadAllocated;
    private readonly long[][] _latTicks;      // [thread][iteration] wall ticks of the iteration
    private readonly bool[][] _gcHit;         // [thread][iteration] CollectionCount(0) changed across it
    private readonly string[] _failure;
    private readonly ManualResetEventSlim _start = new ManualResetEventSlim(false);
    private int _ready;

    public Run(Options o)
    {
        _o = o;
        _checksum = new long[o.Threads];
        _mismatches = new long[o.Threads];
        _enterTrue = new long[o.Threads];
        _enterFalse = new long[o.Threads];
        _endTimestamp = new long[o.Threads];
        _threadAllocated = new long[o.Threads];
        _latTicks = new long[o.Threads][];
        _gcHit = new bool[o.Threads][];
        _failure = new string[o.Threads];
    }

    private void ThreadMain(object arg)
    {
        int t = (int)arg;
        try
        {
            ThreadState st = Bodies.CreateState(_o, t);
            // Warm-up, always unscoped: JIT, static constructors, thread statics,
            // pools and serializer metadata are initialised here.
            long[] expected = new long[_o.Warmup];
            for (int i = 0; i < _o.Warmup; i++)
            {
                expected[i] = Bodies.Run(_o.Body, Bodies.IterationSeed(t, i), i, _o.HashRounds, st);
            }
            // Recording arrays: allocated here, before measurement, outside any scope.
            _latTicks[t] = new long[_o.Iterations];
            _gcHit[t] = new bool[_o.Iterations];

            Interlocked.Increment(ref _ready);
            _start.Wait();

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            if (_o.Scope) MeasuredScoped(t, expected, st);
            else MeasuredPlain(t, expected, st);
            _threadAllocated[t] = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            _endTimestamp[t] = Stopwatch.GetTimestamp();
        }
        catch (Exception ex)
        {
            _failure[t] = ex.ToString();
            _endTimestamp[t] = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _ready);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void MeasuredPlain(int t, long[] expected, ThreadState st)
    {
        int iterations = _o.Iterations, period = expected.Length, rounds = _o.HashRounds;
        BodyKind body = _o.Body;
        long[] lat = _latTicks[t];
        bool[] hit = _gcHit[t];
        long combined = 0, mismatches = 0;
        for (int i = 0; i < iterations; i++)
        {
            int k = i % period;
            ulong seed = Bodies.IterationSeed(t, k);
            int c0 = GC.CollectionCount(0);
            long t0 = Stopwatch.GetTimestamp();
            long sum = Bodies.Run(body, seed, k, rounds, st);
            lat[i] = Stopwatch.GetTimestamp() - t0;
            hit[i] = GC.CollectionCount(0) != c0;
            if (sum != expected[k]) mismatches++;
            combined = combined * 1099511628211L + sum;
        }
        _checksum[t] = combined;
        _mismatches[t] = mismatches;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void MeasuredScoped(int t, long[] expected, ThreadState st)
    {
        int iterations = _o.Iterations, period = expected.Length, rounds = _o.HashRounds;
        BodyKind body = _o.Body;
        bool progress = _o.Progress;
        long[] lat = _latTicks[t];
        bool[] hit = _gcHit[t];
        Func<bool> enter = ArenaApi.Enter;
        Func<nuint, bool> enterSized = ArenaApi.EnterSized;
        nuint scopeSize = (nuint)_o.ScopeSize;
        Action exit = ArenaApi.Exit;
        long combined = 0, mismatches = 0, entered = 0, inert = 0;
        for (int i = 0; i < iterations; i++)
        {
            int k = i % period;
            ulong seed = Bodies.IterationSeed(t, k);
            if (progress) Progress(t, i);
            long sum;
            int c0 = GC.CollectionCount(0);
            long t0 = Stopwatch.GetTimestamp();
            bool open = (scopeSize != 0) ? enterSized(scopeSize) : enter();
            try
            {
                sum = Bodies.Run(body, seed, k, rounds, st);
            }
            finally
            {
                if (open) exit();
            }
            lat[i] = Stopwatch.GetTimestamp() - t0;
            hit[i] = GC.CollectionCount(0) != c0;
            if (open) entered++; else inert++;
            if (sum != expected[k]) mismatches++;
            combined = combined * 1099511628211L + sum;
        }
        _checksum[t] = combined;
        _mismatches[t] = mismatches;
        _enterTrue[t] = entered;
        _enterFalse[t] = inert;
    }

    // Outside any scope (called before the enter).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Progress(int t, int i)
    {
        Console.Error.WriteLine("progress: thread " + t.ToString(CultureInfo.InvariantCulture) + " entering iteration " + i.ToString(CultureInfo.InvariantCulture));
    }

    public string Execute()
    {
        Options o = _o;
        Background bg = null;
        if (o.BgThreads > 0)
        {
            bg = new Background(o);
            bg.Start();
        }

        var threads = new Thread[o.Threads];
        for (int t = 0; t < o.Threads; t++)
        {
            threads[t] = new Thread(ThreadMain) { IsBackground = true };
            threads[t].Start(t);
        }
        while (Volatile.Read(ref _ready) < o.Threads) Thread.Sleep(1);
        for (int t = 0; t < o.Threads; t++)
        {
            if (_failure[t] != null) throw new InvalidOperationException("warm-up failed on thread " + t + ": " + _failure[t]);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long c0 = GC.CollectionCount(0);
        WaitForListener(c0);

        long[] arenaBefore = new long[CounterSlots];
        foreach (int id in s_reportedCounters) arenaBefore[id] = ArenaApi.Counter(id);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        GcListener.MaxHeapSize = 0;
        GcListener.MaxCommitted = 0;
        GcListener.HeapSamples = 0;
        GcListener.MaxHeapAfterGc = 0;
        Volatile.Write(ref GcListener.Sampling, 1);

        long startTs = Stopwatch.GetTimestamp();
        bg?.MarkMeasureStart();
        _start.Set();
        for (int t = 0; t < o.Threads; t++) threads[t].Join();
        long lastEnd = 0;
        for (int t = 0; t < o.Threads; t++) lastEnd = Math.Max(lastEnd, _endTimestamp[t]);
        long bgBytes = bg != null ? bg.AllocatedSinceStart() : 0;
        long bgEndTs = Stopwatch.GetTimestamp();

        TimeSpan cpuAfter = Environment.CpuUsage.TotalTime;
        TimeSpan pauseAfter = GC.GetTotalPauseDuration();
        long allocAfter = GC.GetTotalAllocatedBytes(true);
        int h0 = GC.CollectionCount(0), h1 = GC.CollectionCount(1), h2 = GC.CollectionCount(2);
        long[] arenaAfter = new long[CounterSlots];
        foreach (int id in s_reportedCounters) arenaAfter[id] = ArenaApi.Counter(id);
        bg?.Stop();

        bool listenerCaughtUp = WaitForListener(h0);
        Volatile.Write(ref GcListener.Sampling, 0);

        for (int t = 0; t < o.Threads; t++)
        {
            if (_failure[t] != null) throw new InvalidOperationException("thread " + t + " failed: " + _failure[t]);
        }

        double elapsedMs = (lastEnd - startTs) * 1000.0 / Stopwatch.Frequency;
        long totalIterations = (long)o.Iterations * o.Threads;

        int window = h0 - g0;
        if (window > GcListener.Capacity) throw new InvalidOperationException("more GCs than the record capacity: " + window);
        long seen = 0, withPause = 0, promotedTotal = 0, missingPromoted = 0;
        long listenerGen0 = 0, listenerGen1 = 0, listenerGen2 = 0;
        long[] pauses = new long[window];
        for (long idx = g0 + 1; idx <= h0; idx++)
        {
            int slot = (int)(idx & (GcListener.Capacity - 1));
            if (GcListener.Index[slot] != idx) continue;
            seen++;
            int depth = GcListener.Depth[slot];
            if (depth == 0) listenerGen0++; else if (depth == 1) listenerGen1++; else listenerGen2++;
            long pr = GcListener.Promoted[slot];
            if (pr >= 0) promotedTotal += pr; else missingPromoted++;
            long pt = GcListener.PauseTicks[slot];
            if (pt >= 0) pauses[withPause++] = pt;
        }
        Array.Sort(pauses, 0, (int)withPause);

        long mismatches = 0, enterTrue = 0, enterFalse = 0, checksum = 17, workerAlloc = 0;
        for (int t = 0; t < o.Threads; t++)
        {
            mismatches += _mismatches[t];
            enterTrue += _enterTrue[t];
            enterFalse += _enterFalse[t];
            workerAlloc += _threadAllocated[t];
            checksum = checksum * 1099511628211L + _checksum[t];
        }
        if (mismatches != 0)
        {
            throw new ChecksumException(mismatches + " of " + totalIterations + " iterations had a checksum different from the unscoped warm-up");
        }

        // Per-iteration latency, all threads together, split by GC overlap.
        long n = totalIterations;
        long[] all = new long[n];
        long nHit = 0;
        for (int t = 0; t < o.Threads; t++) foreach (bool b in _gcHit[t]) if (b) nHit++;
        long[] withGc = new long[nHit];
        long[] noGc = new long[n - nHit];
        long ia = 0, ih = 0, inh = 0;
        double sumHit = 0, sumNoHit = 0;
        for (int t = 0; t < o.Threads; t++)
        {
            long[] lat = _latTicks[t];
            bool[] hit = _gcHit[t];
            for (int i = 0; i < lat.Length; i++)
            {
                all[ia++] = lat[i];
                if (hit[i]) { withGc[ih++] = lat[i]; sumHit += lat[i]; }
                else { noGc[inh++] = lat[i]; sumNoHit += lat[i]; }
            }
        }
        Array.Sort(all);
        Array.Sort(withGc);
        Array.Sort(noGc);
        double usPerTick = 1e6 / Stopwatch.Frequency;

        var j = new Json();
        j.Str("label", o.Label);
        j.Str("body", BodyName(o.Body));
        j.Str("variant", o.Variant);
        j.Str("mode", o.Scope ? "scope" : "plain");
        j.Num("scopeSize", o.ScopeSize);
        j.Num("threads", o.Threads);
        j.Num("iterations", o.Iterations);
        j.Num("warmup", o.Warmup);
        j.Num("hashRounds", o.HashRounds);
        j.Num("bgThreads", o.BgThreads);
        j.Dbl("bgMbPerSecTarget", o.BgMbPerSec);
        j.Dbl("bgRetainMb", o.BgRetainMb);
        j.Dbl("bgMbPerSecAchieved", bg != null ? bgBytes / 1e6 / ((bgEndTs - startTs) / (double)Stopwatch.Frequency) : 0);
        j.Bool("serverGC", GCSettings.IsServerGC);
        j.Str("latencyMode", GCSettings.LatencyMode.ToString());
        j.Bool("apiPresent", ArenaApi.Present);
        j.Bool("active", o.Scope && enterFalse == 0 && enterTrue == totalIterations);
        j.Num("enterTrue", enterTrue);
        j.Num("enterFalse", enterFalse);
        j.Dbl("elapsedMs", elapsedMs);
        j.Dbl("iterPerSec", totalIterations / (elapsedMs / 1000.0));
        j.Dbl("cpuMs", (cpuAfter - cpuBefore).TotalMilliseconds);
        j.Dbl("avgCoresBusy", (cpuAfter - cpuBefore).TotalMilliseconds / elapsedMs);
        j.Num("allocatedBytes", allocAfter - allocBefore);
        j.Num("workerAllocatedBytes", workerAlloc);
        j.Dbl("bytesPerIteration", workerAlloc / (double)totalIterations);
        j.Num("gen0Count", h0 - g0);
        j.Num("gen1Count", h1 - g1);
        j.Num("gen2Count", h2 - g2);
        j.Num("gen0OnlyGCs", (h0 - g0) - (h1 - g1));
        j.Num("gen1OnlyGCs", (h1 - g1) - (h2 - g2));
        j.Dbl("totalPauseMs", (pauseAfter - pauseBefore).TotalMilliseconds);
        j.Bool("listenerCaughtUp", listenerCaughtUp);
        j.Num("listenerGCs", seen);
        j.Num("gcCountMismatch", (h0 - g0) - seen);
        j.Num("gcRecordsWithPause", withPause);
        j.Num("gcRecordsMissingPromoted", missingPromoted);
        j.Num("promotedBytesTotal", promotedTotal);
        j.Dbl("pauseP50Ms", Pct(pauses, withPause, 50) / 10000.0);
        j.Dbl("pauseP99Ms", Pct(pauses, withPause, 99) / 10000.0);
        j.Dbl("pauseMaxMs", withPause > 0 ? pauses[withPause - 1] / 10000.0 : 0);
        j.Num("peakRssBytes", ReadVmHwmBytes());
        j.Num("maxHeapAfterGcBytes", GcListener.MaxHeapAfterGc);
        j.Dbl("latP50Us", Pct(all, n, 50) * usPerTick);
        j.Dbl("latP90Us", Pct(all, n, 90) * usPerTick);
        j.Dbl("latP99Us", Pct(all, n, 99) * usPerTick);
        j.Dbl("latP999Us", Pct(all, n, 99.9) * usPerTick);
        j.Dbl("latMaxUs", n > 0 ? all[n - 1] * usPerTick : 0);
        j.Num("gcIters", nHit);
        j.Dbl("gcItersPct", 100.0 * nHit / n);
        j.Dbl("latMeanGcUs", nHit > 0 ? sumHit / nHit * usPerTick : 0);
        j.Dbl("latP99GcUs", Pct(withGc, nHit, 99) * usPerTick);
        j.Dbl("latMeanNoGcUs", n - nHit > 0 ? sumNoHit / (n - nHit) * usPerTick : 0);
        j.Dbl("latP99NoGcUs", Pct(noGc, n - nHit, 99) * usPerTick);
        foreach (int id in s_reportedCounters) j.Num("arena" + id + "_" + s_counterNames[id], arenaAfter[id] - arenaBefore[id]);
        j.Str("checksum", checksum.ToString("x16", CultureInfo.InvariantCulture));
        return j.ToString();
    }

    public static string BodyName(BodyKind b) => b switch
    {
        BodyKind.Alloc => "alloc",
        BodyKind.Json => "json",
        BodyKind.Text => "text",
        BodyKind.Compute => "compute",
        _ => "compute-hashonly",
    };

    private const int CounterSlots = 35;
    private static readonly int[] s_reportedCounters = { 1, 2, 3, 9, 10, 13, 31, 32, 34 };
    private static readonly string[] s_counterNames = BuildCounterNames();

    private static string[] BuildCounterNames()
    {
        string[] names = new string[CounterSlots];
        names[1] = "scopesOpened";
        names[2] = "scopesClosed";
        names[3] = "inertEnters";
        names[9] = "ephemeralGCsWithArena";
        names[10] = "arenaBytesWalked";
        names[13] = "closeChecks";
        names[31] = "cachedBlockEnters";
        names[32] = "blocksResetAtClose";
        names[34] = "slowPathAllocs";
        return names;
    }

    // Nearest rank.
    private static double Pct(long[] sorted, long count, double p)
    {
        if (count == 0) return 0;
        long rank = (long)Math.Ceiling(p / 100.0 * count);
        if (rank < 1) rank = 1;
        if (rank > count) rank = count;
        return sorted[rank - 1];
    }

    private static bool WaitForListener(long gcIndex)
    {
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref GcListener.LastCompleted) < gcIndex)
        {
            if (sw.ElapsedMilliseconds > 10000) return false;
            Thread.Sleep(5);
        }
        return true;
    }

    private static long ReadVmHwmBytes()
    {
        try
        {
            foreach (string line in File.ReadAllLines("/proc/self/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    string v = line.Substring(6).Trim();
                    int sp = v.IndexOf(' ');
                    return long.Parse(sp > 0 ? v.Substring(0, sp) : v, CultureInfo.InvariantCulture) * 1024;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return -1;
    }
}

internal sealed class ChecksumException : Exception
{
    public ChecksumException(string message) : base(message) { }
}

internal sealed class Json
{
    private readonly StringBuilder _sb = new StringBuilder("{");

    private void Key(string k)
    {
        if (_sb.Length > 1) _sb.Append(',');
        _sb.Append('"').Append(k).Append("\":");
    }

    public void Str(string k, string v)
    {
        Key(k);
        _sb.Append('"');
        foreach (char c in v)
        {
            if (c == '"' || c == '\\') _sb.Append('\\').Append(c);
            else if (c < ' ') _sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else _sb.Append(c);
        }
        _sb.Append('"');
    }

    public void Num(string k, long v) { Key(k); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); }
    public void Bool(string k, bool v) { Key(k); _sb.Append(v ? "true" : "false"); }
    public void Dbl(string k, double v) { Key(k); _sb.Append(Math.Round(v, 4).ToString("R", CultureInfo.InvariantCulture)); }
    public override string ToString() => _sb.ToString() + "}";
}

internal static class Program
{
    private static int Main(string[] args)
    {
        Options o;
        try
        {
            o = Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("FAIL: bad arguments: " + ex.Message);
            return 1;
        }

        using var listener = new GcListener();
        ArenaApi.Bind();
        Bodies.Init();

        try
        {
            Console.Out.WriteLine(new Run(o).Execute());
            return 100;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + (ex is ChecksumException ? ex.Message : ex.ToString()));
            return 1;
        }
    }

    private static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--progress") { o.Progress = true; continue; }
            string v = i + 1 < args.Length ? args[i + 1] : throw new ArgumentException("missing value for " + a);
            i++;
            switch (a)
            {
                case "--mode":
                    o.Scope = v switch { "plain" => false, "scope" => true, _ => throw new ArgumentException("--mode must be plain or scope") };
                    break;
                case "--body":
                    o.Body = v switch
                    {
                        "alloc" => BodyKind.Alloc,
                        "json" => BodyKind.Json,
                        "text" => BodyKind.Text,
                        "compute" => BodyKind.Compute,
                        "compute-hashonly" => BodyKind.ComputeHashOnly,
                        _ => throw new ArgumentException("--body must be alloc, json, text, compute or compute-hashonly"),
                    };
                    break;
                case "--threads": o.Threads = Positive(a, v); break;
                case "--iterations": o.Iterations = Positive(a, v); break;
                case "--scope-size": o.ScopeSize = NonNegative(a, v); break;
                case "--warmup": o.Warmup = Positive(a, v); break;
                case "--hash-rounds": o.HashRounds = NonNegative(a, v); break;
                case "--bg-threads": o.BgThreads = NonNegative(a, v); break;
                case "--bg-mb-per-sec": o.BgMbPerSec = NonNegativeDouble(a, v); break;
                case "--bg-retain-mb": o.BgRetainMb = NonNegativeDouble(a, v); break;
                case "--variant": o.Variant = v; break;
                case "--label": o.Label = v; break;
                default: throw new ArgumentException("unknown option " + a);
            }
        }
        if (o.BgThreads > 0 && o.BgMbPerSec <= 0) throw new ArgumentException("--bg-threads needs --bg-mb-per-sec > 0");
        return o;
    }

    private static int Positive(string name, string v)
    {
        int n = NonNegative(name, v);
        return n > 0 ? n : throw new ArgumentException(name + " must be > 0");
    }

    private static int NonNegative(string name, string v)
    {
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0
            ? n
            : throw new ArgumentException(name + " must be a non-negative integer");
    }

    private static double NonNegativeDouble(string name, string v)
    {
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d >= 0
            ? d
            : throw new ArgumentException(name + " must be a non-negative number");
    }
}
