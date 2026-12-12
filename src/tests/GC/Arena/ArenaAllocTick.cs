// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: the allocation tick still sees what scopes allocate (experimental GC prototype).
//
// The runtime fires GCAllocationTick about every 100 KB a heap hands out, from the allocation slow path
// (gc_heap::update_alloc_info). A scope whose first quantum is handed out at the enter
// (gc_heap::arena_hand_first_quantum) and that never needs a second one takes no slow path, so its bytes
// would never reach the tick. The rule: the bytes such scopes used are carried per thread and reported at
// that thread's next slow-path allocation, and once 100 KB are waiting the next enter hands out no
// quantum, so that scope's first allocation takes the slow path and reports them.
//
// One thread allocates the same bytes twice in objects of a few hundred bytes: outside any scope, and
// each few hundred bytes in a scope of its own that resets. An EventListener sums the small-object tick
// amounts fired on that thread. Outside scopes the ticks must cover at least half of the thread's
// allocated bytes (otherwise the listener sees no ticks and the test proves nothing); inside scopes
// they must cover at least half and at most twice.
// With scopes inert only the first part runs.
//
// Exits 100 when that holds.

using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class TickListener : EventListener
{
    private readonly object _lock = new object();
    private readonly Dictionary<long, long> _amountByThread = new Dictionary<long, long>();
    private long _ticks;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            // The GC keyword at Verbose: GCAllocationTick.
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if ((e.EventName == null) || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || (e.PayloadNames == null))
        {
            return;
        }
        long amount = 0;
        long kind = -1;
        for (int i = 0; i < e.PayloadNames.Count; i++)
        {
            if (e.PayloadNames[i] == "AllocationAmount64")
            {
                amount = Convert.ToInt64(e.Payload[i]);
            }
            else if (e.PayloadNames[i] == "AllocationKind")
            {
                kind = Convert.ToInt64(e.Payload[i]);
            }
        }
        if (kind != 0)
        {
            return;
        }
        lock (_lock)
        {
            _amountByThread.TryGetValue(e.OSThreadId, out long sum);
            _amountByThread[e.OSThreadId] = sum + amount;
            _ticks++;
        }
    }

    public long Ticks { get { lock (_lock) { return _ticks; } } }

    public Dictionary<long, long> Snapshot()
    {
        lock (_lock)
        {
            return new Dictionary<long, long>(_amountByThread);
        }
    }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private const int ScopeBytes = 512;
    private const int Scopes = 64 * 1024;       // 32 MB and more per part

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Work(long seed)
    {
        long sum = 0;
        for (int i = 0; i < ScopeBytes / 128; i++)
        {
            byte[] a = new byte[128 - 24];
            a[0] = (byte)(seed + i);
            Touch(a);
            sum += a[0];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    // The same allocations, each ScopeBytes in a scope of its own or with no scope. Returns the thread's
    // allocated bytes and how many scopes did not reset.
    private static (long bytes, long notReset) Allocate(bool scopes)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long notReset = 0, sum = 0;
        for (int i = 0; i < Scopes; i++)
        {
            bool entered = scopes && s_enter();
            sum += Work(i);
            if (entered)
            {
                s_exit();
                if (s_counter(-5) != 1)
                {
                    notReset++;
                }
            }
            else if (scopes)
            {
                notReset++;
            }
        }
        GC.KeepAlive(sum);
        return (GC.GetAllocatedBytesForCurrentThread() - before, notReset);
    }

    // Events are delivered on another thread: wait until no tick has arrived for a while.
    private static Dictionary<long, long> Settle(TickListener listener)
    {
        long last = -1;
        for (int quiet = 0, waited = 0; (quiet < 10) && (waited < 400); waited++)
        {
            Thread.Sleep(50);
            long now = listener.Ticks;
            quiet = (now == last) ? quiet + 1 : 0;
            last = now;
        }
        return listener.Snapshot();
    }

    private static int Main()
    {
        bool active = s_enter();
        if (active)
        {
            s_exit();
        }

        using var listener = new TickListener();
        Thread.Sleep(200);
        Dictionary<long, long> start = Settle(listener);

        // Outside scopes: also tells which OS thread this one is (the one whose ticks grew most).
        (long plainBytes, _) = Allocate(scopes: false);
        Dictionary<long, long> afterPlain = Settle(listener);
        long thread = 0, plainTicks = 0;
        foreach (KeyValuePair<long, long> kv in afterPlain)
        {
            start.TryGetValue(kv.Key, out long was);
            if (kv.Value - was > plainTicks)
            {
                plainTicks = kv.Value - was;
                thread = kv.Key;
            }
        }
        Console.WriteLine($"no scopes: {plainBytes} bytes allocated, ticks cover {plainTicks} ({100.0 * plainTicks / plainBytes:F0} %)");
        if (plainTicks * 2 < plainBytes)
        {
            Console.WriteLine("FAIL: outside scopes the allocation ticks cover less than half of the thread's allocated bytes: the listener proves nothing");
            return 1;
        }
        if (!active)
        {
            Console.WriteLine("scopes are inert here: nothing more to check");
            return 100;
        }

        (long scopeBytes, long notReset) = Allocate(scopes: true);
        Dictionary<long, long> afterScopes = Settle(listener);
        afterScopes.TryGetValue(thread, out long scopeTicks);
        scopeTicks -= afterPlain[thread];
        Console.WriteLine($"scopes: {scopeBytes} bytes allocated in {Scopes} scopes ({notReset} not reset), ticks cover {scopeTicks} " +
                          $"({100.0 * scopeTicks / scopeBytes:F0} %); enter quanta (counter 75) {s_counter(75)}, slow-path allocations (counter 34) {s_counter(34)}");
        if (notReset * 100 > Scopes)
        {
            Console.WriteLine("FAIL: more than 1 % of the scopes did not open or did not reset");
            return 1;
        }
        if (scopeTicks * 2 < scopeBytes)
        {
            Console.WriteLine("FAIL: inside scopes the allocation ticks cover less than half of the thread's allocated bytes");
            return 1;
        }
        if (scopeTicks > 2 * scopeBytes)
        {
            Console.WriteLine("FAIL: inside scopes the allocation ticks cover more than twice the thread's allocated bytes");
            return 1;
        }

        Console.WriteLine("PASS");
        return 100;
    }
}
