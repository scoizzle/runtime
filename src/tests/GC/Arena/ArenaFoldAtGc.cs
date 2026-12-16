// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: every open scope folds at the start of every collection (experimental GC prototype).
//
// The rule (gc_heap::arena_on_gc_start): a collection of any generation, however it starts, folds every
// open scope that holds objects into gen0 before it marks, and the scope then allocates from gen0 until it
// closes. Nothing allocated in a scope that was open across a collection is ever reset: the close finds
// nothing to reset. No collection leaves a scope in place (the walk over open arenas and its counters 9 and
// 10 are gone). A scope that holds no object is not spilled: it stays open and its later allocations come
// from an arena.
//
// Each case opens a scope, allocates a graph (or nothing), has a collection happen while the scope is open,
// allocates a second graph, closes, and then checks, for a scope that held objects:
//   - counter 8 (regions folded at a collection) grew;
//   - after the collection the scope took nothing from an arena (counter 34 did not move);
//   - the close reset nothing (counters 32 and 33 did not move) and folded nothing (counter 6);
// and for a scope that held nothing at the collection: the collection did not fold it (counter 8), its
// second graph came from an arena (counter 34 moved), and the close folded it (counter 6), since that graph
// is still referenced from the frame. Both graphs read back intact after the close,
// after more scopes and collections and after a full blocking one.
// Cases: gen0, gen1 and gen2 induced collections; a collection started by another thread's allocation
// while this thread's scope is open (not induced); a gen0 collection before the scope allocated anything.
// Each case's fold is followed by 50 scopes that reset, so the wrong-hint bound (more than 2 of a thread's
// last 16 closes folded pauses it) never applies; the test fails if counter 74 moved.
// With scopes inert every case runs and only the data checks apply.
//
// Exits 100 when every case passed. --only <case> runs one case.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class FNode
{
    public long Value;
    public FNode Next;
    public byte[] Data;
}

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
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

    private const int OpenOnContext = 0;
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedGc = 8;
    private const int RegionsResetAtClose = 32;
    private const int BytesReclaimedAtClose = 33;
    private const int SlowPathAllocs = 34;
    private const int WrongHintInert = 74;
    private const int BgcStarts = 86;
    private const int CollectionFolds = -12;   // this thread's scopes taken by a collection

    private const int Count = 4000;     // about 200 KB per graph

    private static bool s_active;

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static FNode Build(long seed, int count)
    {
        FNode head = null;
        for (int i = 0; i < count; i++)
        {
            head = new FNode { Value = seed + i, Next = head, Data = new byte[16 + (i % 24)] };
            head.Data[0] = (byte)(seed + i);
        }
        return head;
    }

    private static bool Intact(FNode head, long seed, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if ((head == null) || (head.Value != seed + i) || (head.Data.Length != 16 + (i % 24)) || (head.Data[0] != (byte)(seed + i)))
            {
                return false;
            }
            head = head.Next;
        }
        return head == null;
    }

    // Starts collections from another thread by allocating there until the collection count moves.
    private static void CollectFromOtherThread()
    {
        int before = GC.CollectionCount(0);
        var t = new Thread(() =>
        {
            object sink = null;
            while (GC.CollectionCount(0) == before)
            {
                sink = new byte[1024];
            }
            GC.KeepAlive(sink);
        });
        t.Start();
        t.Join();
        Check(GC.CollectionCount(0) > before, "the other thread's allocation started no collection");
    }

    private static void Collect(string how)
    {
        switch (how)
        {
            case "gen0": GC.Collect(0, GCCollectionMode.Forced, blocking: true); break;
            case "gen1": GC.Collect(1, GCCollectionMode.Forced, blocking: true); break;
            case "gen2": GC.Collect(2, GCCollectionMode.Forced, blocking: true); break;
            case "other-thread": CollectFromOtherThread(); break;
            default: throw new TestFailure("unknown collection " + how);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Case(string how, bool allocateBefore)
    {
        long seed = how.GetHashCode() & 0xffff;
        GC.Collect();
        long c6 = C(RegionsFoldedExit), c8 = C(RegionsFoldedGc), c86 = C(BgcStarts), taken = C(CollectionFolds);
        long c32 = C(RegionsResetAtClose), c33 = C(BytesReclaimedAtClose);

        bool entered = s_enter();
        FNode before = allocateBefore ? Build(seed, Count) : null;
        Collect(how);
        long c8After = C(RegionsFoldedGc);
        long c34AfterGc = C(SlowPathAllocs);
        long c0AfterGc = C(OpenOnContext);
        FNode after = Build(seed + 100000, Count);
        long c34Close = C(SlowPathAllocs);
        if (entered)
        {
            s_exit();
        }

        string counters = $"counters 6={C(RegionsFoldedExit) - c6} 8={c8After - c8} " +
            $"32={C(RegionsResetAtClose) - c32} 33={C(BytesReclaimedAtClose) - c33} 34(after the GC)={c34Close - c34AfterGc}";
        Check(entered == s_active, $"enter returned {entered}, expected {s_active}");
        if (s_active)
        {
            Check(c0AfterGc == 1, $"the scope was not open after the collection; {counters}");
            if (allocateBefore)
            {
                Check(c8After > c8, $"the collection did not fold the open scope's regions (counter 8); {counters}");
                Check(c34Close == c34AfterGc, $"the scope took memory from an arena after the collection (counter 34); {counters}");
                Check(C(RegionsResetAtClose) == c32 && C(BytesReclaimedAtClose) == c33, $"the close reset a scope open across a collection; {counters}");
                Check(C(RegionsFoldedExit) == c6, $"the close folded regions after the collection had folded the scope; {counters}");
            }
            else
            {
                // Nothing to fold: the scope was not spilled, so its second
                // graph came from an arena; that graph is still referenced from
                // this frame at the close, so the close folds it (the close
                // check finds the root).
                Check(c8After == c8, $"a collection folded a scope that held nothing (counter 8); {counters}");
                // With background GC on the collection asked for can be carried out as a background GC (or
                // one can start during the second graph). The scope held nothing, so it was not folded, but
                // no scope takes a region while a background GC runs: its next allocation spilled it, and
                // its close then folds and resets nothing. Accepted only when a background GC started
                // inside the scope (counter 86) and the GC counted the scope as taken by a collection.
                bool spilled = (C(BgcStarts) != c86) && (C(CollectionFolds) - taken == 1);
                Check(C(RegionsResetAtClose) == c32, $"the close of a scope whose arena graph is still referenced reset it; {counters}");
                if (spilled)
                {
                    Console.WriteLine($"{how}-empty-scope: a background GC started inside the scope and spilled it (by design); {counters}");
                    Check(C(RegionsFoldedExit) == c6, $"the close folded regions of a scope a background GC had spilled; {counters}");
                }
                else
                {
                    Check(c34Close > c34AfterGc, $"a scope that held nothing at the collection did not allocate from an arena after it (counter 34); {counters}");
                    Check(C(RegionsFoldedExit) > c6,
                        $"the close of a scope whose arena graph is still referenced did not fold it, and no background GC spilled it " +
                        $"(background GC starts +{C(BgcStarts) - c86}, scopes taken by a collection +{C(CollectionFolds) - taken}); {counters}");
                }
            }
        }
        if (allocateBefore)
        {
            Check(Intact(before, seed, Count), $"the graph allocated before the collection was corrupted at close; {counters}");
        }
        Check(Intact(after, seed + 100000, Count), $"the graph allocated after the collection was corrupted at close; {counters}");

        // More scopes, collections, and a full blocking one: nothing of the first scope may be reused.
        for (int i = 0; i < 50; i++)
        {
            if (s_enter())
            {
                Build(seed + 200000 + i, 200);
                s_exit();
            }
        }
        GC.Collect(0);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        if (allocateBefore)
        {
            Check(Intact(before, seed, Count), $"the graph allocated before the collection was corrupted later; {counters}");
        }
        Check(Intact(after, seed + 100000, Count), $"the graph allocated after the collection was corrupted later; {counters}");
        GC.KeepAlive(before);
        GC.KeepAlive(after);
    }

    private static int Main(string[] args)
    {
        string only = (args.Length == 2 && args[0] == "--only") ? args[1] : null;
        s_active = (Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1") &&
                   (Environment.GetEnvironmentVariable("DOTNET_gcConservative") is null or "" or "0");

        (string Name, Action Body)[] cases =
        {
            ("gen0", () => Case("gen0", true)),
            ("gen1", () => Case("gen1", true)),
            ("gen2", () => Case("gen2", true)),
            ("other-thread", () => Case("other-thread", true)),
            ("gen0-empty-scope", () => Case("gen0", false)),
        };

        // Warm up outside any scope: JIT, statics, the thread start path.
        Build(1, 100);
        CollectFromOtherThread();

        int run = 0;
        foreach (var (name, body) in cases)
        {
            if ((only != null) && (only != name))
            {
                continue;
            }
            try
            {
                body();
                run++;
                Console.WriteLine("ok " + name);
            }
            catch (TestFailure f)
            {
                Console.WriteLine("FAIL: " + name + ": " + f.Message);
                return 1;
            }
        }
        if (run == 0)
        {
            Console.WriteLine("FAIL: no case named " + only);
            return 1;
        }
        if (C(WrongHintInert) != 0)
        {
            Console.WriteLine($"FAIL: the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74)");
            return 1;
        }
        Console.WriteLine($"PASS active={s_active} cases={run}");
        return 100;
    }
}
