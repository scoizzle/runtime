// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: the first quantum is handed out at enter (experimental GC prototype).
//
// The rule (gc_heap::arena_hand_first_quantum): a scope that starts in its thread's cached region gets its
// first quantum at the enter, without a lock, so a scope that allocates less than a quantum never takes
// the allocation slow path. What the context exposes must be zeroed memory, whatever earlier scopes left
// in the region, and the thread's allocated bytes must stay exact.
//
// One thread, after a scope that reset (so the thread has a cached region):
//   - small: 400 scopes of under 1 KB of arrays and objects (the first quantum is the ordinary allocation
//     quantum, 1 to 8 KB). No allocation of theirs takes the arena slow path
//     (counter 34), each got its quantum at the enter (counter 75), each resets, and every array reads
//     zero when allocated although the scope before filled the same memory with 0xFF.
//   - large: scopes of 64 KB (more than the first quantum) in between: they take the slow path, reset, and
//     the small scopes after them still read zeroes.
//   - first-object: the first object of a scope is larger than the first quantum (20 KB), or a large
//     object (100 KB), followed by small ones: all zeroed, the scope resets.
//   - exact-bytes: the thread's allocated bytes grow by the same amount for the same allocations inside a
//     scope as outside, and by nothing across a scope that allocates nothing.
//   - gc-after-enter: a gen0 collection right after the enter, before any allocation: the scope stays
//     open (nothing folded at the collection, counter 8), its allocations are zeroed, and it resets. With
//     background GC on, the collection can be carried out as a background GC; the scope's first allocation
//     then spills it (no scope takes a region while one runs) and it does not reset. That is accepted only
//     when a background GC did start inside the scope and the GC counted the scope as taken by a
//     collection, and for at most half of the 20 scopes.
// With scopes inert there is nothing to check.
//
// Exits 100 when every case passed.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal sealed class Node
{
    public Node Next;
    public long A, B, C;
    public object Ref;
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

    private const int RegionsFoldedGc = 8;
    private const int SlowPathAllocs = 34;
    private const int CachedOnContext = 36;
    private const int WrongHintInert = 74;
    private const int EnterQuanta = 75;
    private const int LastCloseReset = -5;
    private const int BgcStarts = 86;           // background GCs started (counted where the arena barrier is switched for one)
    private const int LastEnter = -9;           // 3: the last enter was inert because a background GC is running
    private const int CollectionFolds = -12;    // this thread's scopes taken by a collection

    private static string s_case;
    private static long s_scope;

    // The runtime's cast cache (CastHelpers.s_table). When a cast misses the cache and the table is full,
    // the runtime allocates a larger table on the thread that made the cast and stores it in that static
    // (CastCache::TryGrow, CastCache.cs). Inside a scope the new table is a scope object stored outside the
    // scope: a real escape, so the scope folds instead of resetting, as it must. Which scope it happens
    // in depends on type addresses; Checked runtimes start the table at 8 entries (Release at 128), so
    // there it grows within this test in about one run in twelve. A scope during which the table was
    // replaced is excused from "it reset" and from the byte count, and so is the next scope's "the
    // thread had a cached region"; nothing else is. At most 8 scopes of a run (the table doubles at most
    // 6 times in a Checked runtime).
    private static readonly FieldInfo s_castTableField =
        typeof(object).Assembly.GetType("System.Runtime.CompilerServices.CastHelpers", throwOnError: true)!.GetField("s_table", Flags)!;
    private static object s_castTable;
    private static int s_castCacheGrowths;
    private static bool s_previousScopeFolded;

    // Before an enter (not inside the scope: reflection allocates).
    private static void BeforeScope() => s_castTable = s_castTableField.GetValue(null);

    // After an exit: whether the runtime replaced its cast cache table since BeforeScope.
    private static bool CastCacheGrew()
    {
        bool grew = !ReferenceEquals(s_castTableField.GetValue(null), s_castTable);
        if (grew)
        {
            s_castCacheGrowths++;
            Console.WriteLine($"{s_case}, scope {s_scope}: the runtime's cast cache grew inside the scope (its new table is a scope object stored in a static): the scope is excused from resetting");
        }
        s_previousScopeFolded = grew;
        return grew;
    }

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure($"{s_case}, scope {s_scope}: {what}");
        }
    }

    // Allocates about `bytes` in arrays of `each` bytes and nodes, checks that every one reads zero (or
    // default) as allocated, then fills them with 0xFF so that the memory is dirty for the next scope.
    // Returns 0 when everything was zeroed, otherwise 1 + the index of the first array that was not.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Work(int bytes, int each)
    {
        int bad = 0;
        int count = Math.Max(1, bytes / each);
        for (int i = 0; i < count; i++)
        {
            byte[] a = new byte[each - 24];
            if ((bad == 0) && (a.AsSpan().IndexOfAnyExcept((byte)0) >= 0))
            {
                bad = 1 + i;
            }
            a.AsSpan().Fill(0xFF);
            var n = new Node();
            if ((bad == 0) && ((n.Next != null) || (n.A != 0) || (n.B != 0) || (n.C != 0) || (n.Ref != null)))
            {
                bad = 1 + i;
            }
            n.A = n.B = n.C = -1;
            Touch(a, n);
        }
        return bad;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object a, object b)
    {
    }

    // One scope around Work. Returns whether it opened.
    private static void Scope(int bytes, int each, bool expectNoSlowPath)
    {
        s_scope++;
        long slow = C(SlowPathAllocs), quanta = C(EnterQuanta);
        bool cached = C(CachedOnContext) == 1;
        bool afterFold = s_previousScopeFolded;
        BeforeScope();
        bool entered = s_enter();
        int bad = Work(bytes, each);
        long slowIn = C(SlowPathAllocs) - slow;
        if (entered)
        {
            s_exit();
        }
        bool reset = C(LastCloseReset) == 1;
        bool grew = CastCacheGrew();
        Check(entered, "the enter was inert");
        Check(bad == 0, $"array or object {bad - 1} of the scope was not zeroed when allocated");
        Check(reset || grew, "the scope was not reset");
        // The scope after one that folded has no cached region to take, and the one in which the cast
        // cache grew allocated more than the test did.
        if (expectNoSlowPath && !afterFold && !grew)
        {
            Check(cached, "the thread had no cached region before the enter (counter 36)");
            Check(C(EnterQuanta) - quanta == 1, $"the enter handed out {C(EnterQuanta) - quanta} quanta (counter 75), expected 1");
            Check(slowIn == 0, $"{slowIn} allocations of a scope smaller than its first quantum took the arena slow path (counter 34)");
        }
    }

    // Enters are inert while a background GC runs: wait (at most 60 s) until one opens again. The scope it
    // opens holds nothing and closes empty.
    private static void WaitUntilEntersOpen()
    {
        long start = Environment.TickCount64;
        while (true)
        {
            bool entered = s_enter();
            if (entered)
            {
                s_exit();
                return;
            }
            Check(C(LastEnter) == 3, $"an enter was inert and not by a background GC (GC_ARENA_LAST_ENTER {C(LastEnter)})");
            Check(Environment.TickCount64 - start < 60_000, "enters were still inert 60 s after a background GC started");
            System.Threading.Thread.Sleep(1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FirstObject(int size)
    {
        byte[] first = new byte[size];
        int bad = (first.AsSpan().IndexOfAnyExcept((byte)0) >= 0) ? 1 : 0;
        first.AsSpan().Fill(0xFF);
        Touch(first, null);
        return (bad != 0) ? bad : ((Work(2048, 256) != 0) ? 2 : 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AllocatedBy(int bytes, int each, bool scope)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool entered = scope && s_enter();
        if (bytes != 0)
        {
            Work(bytes, each);
        }
        if (entered)
        {
            s_exit();
        }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static int Main()
    {
        bool active = s_enter();
        if (active)
        {
            s_exit();
        }
        if (!active)
        {
            Console.WriteLine("scopes are inert here: nothing to check");
            return 100;
        }

        try
        {
            s_case = "warm-up";
            Scope(1024, 128, expectNoSlowPath: false);
            Scope(1024, 128, expectNoSlowPath: false);

            s_case = "small";
            for (int i = 0; i < 400; i++)
            {
                Scope(512, (i % 2 == 0) ? 128 : 256, expectNoSlowPath: true);
            }

            s_case = "large";
            for (int i = 0; i < 40; i++)
            {
                Scope(64 * 1024, 1024, expectNoSlowPath: false);
                Scope(512, 128, expectNoSlowPath: true);
                Scope(4096, 2048, expectNoSlowPath: false);
                Scope(512, 256, expectNoSlowPath: true);
            }

            s_case = "first-object";
            foreach (int size in new[] { 20_000, 100_000, 20_000, 7_000, 100_000 })
            {
                for (int i = 0; i < 8; i++)
                {
                    s_scope++;
                    BeforeScope();
                    bool entered = s_enter();
                    int bad = FirstObject(size);
                    if (entered)
                    {
                        s_exit();
                    }
                    bool firstReset = C(LastCloseReset) == 1;
                    bool firstGrew = CastCacheGrew();
                    Check(entered, "the enter was inert");
                    Check(bad == 0, (bad == 1) ? $"the first object ({size} bytes) was not zeroed" : "an object after the first was not zeroed");
                    Check(firstReset || firstGrew, "the scope was not reset");
                }
                Scope(512, 128, expectNoSlowPath: true);
            }

            s_case = "exact-bytes";
            for (int i = 0; i < 20; i++)
            {
                s_scope++;
                long outside = AllocatedBy(1024, 128, scope: false);
                BeforeScope();
                long inside = AllocatedBy(1024, 128, scope: true);
                bool insideGrew = CastCacheGrew();
                BeforeScope();
                long empty = AllocatedBy(0, 0, scope: true);
                bool emptyGrew = CastCacheGrew();
                Check((inside == outside) || insideGrew, $"1 KB of arrays counted as {inside} allocated bytes inside a scope and {outside} outside");
                Check((empty == 0) || emptyGrew, $"a scope that allocated nothing moved the thread's allocated bytes by {empty}");
            }

            s_case = "gc-after-enter";
            int spilledByBgc = 0;
            for (int i = 0; i < 20; i++)
            {
                s_scope++;
                long foldedGc = C(RegionsFoldedGc), bgcStarts = C(BgcStarts), taken = C(CollectionFolds);
                BeforeScope();
                bool entered = s_enter();
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                int bad = Work(1024, 128);
                if (entered)
                {
                    s_exit();
                }
                bool reset = C(LastCloseReset) == 1;
                // With background GC on, the collection asked for can be carried out as a background GC.
                // The scope held nothing when it started, so it was not folded; but no scope may take a
                // region while a background GC runs, so its first allocation spilled it into gen0, and its
                // close is then not a reset. Only that excuses a scope here: a background GC started
                // between the enter and the close (counter 86) and the GC counted this thread's scope as
                // taken by a collection (GC_ARENA_COLLECTION_FOLDS).
                bool spilled = (C(BgcStarts) != bgcStarts) && (C(CollectionFolds) - taken == 1);
                bool grewHere = CastCacheGrew();
                Check(entered, "the enter was inert");
                Check(bad == 0, "an object allocated after the collection was not zeroed");
                Check((C(RegionsFoldedGc) == foldedGc) || grewHere, "the collection folded a scope that held no object (counter 8)");
                Check(reset || spilled || grewHere, $"the scope was not reset, and it was not spilled by a background GC that started inside it " +
                                        $"(background GC starts +{C(BgcStarts) - bgcStarts}, scopes of this thread taken by a collection +{C(CollectionFolds) - taken})");
                Check(!(reset && spilled), "a scope a background GC spilled was reset");
                if (!reset && spilled)
                {
                    spilledByBgc++;
                    WaitUntilEntersOpen();
                }
                Scope(512, 128, expectNoSlowPath: false);
                Scope(512, 128, expectNoSlowPath: true);
            }
            if (spilledByBgc != 0)
            {
                Console.WriteLine($"gc-after-enter: {spilledByBgc} of 20 scopes were spilled by a background GC that started inside them (not reset, by design)");
            }
            Check(spilledByBgc <= 10, $"{spilledByBgc} of 20 scopes were spilled by background GCs: too few were checked");

            s_case = "end";
            Check(s_castCacheGrowths <= 8, $"the runtime's cast cache grew inside {s_castCacheGrowths} scopes; more than a table that doubles can explain");
            Check(C(WrongHintInert) == 0, $"the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74)");
        }
        catch (TestFailure e)
        {
            Console.WriteLine("FAIL: " + e.Message);
            return 1;
        }

        Console.WriteLine($"PASS scopes={s_scope} enter quanta (counter 75)={C(EnterQuanta)} slow-path allocations (counter 34)={C(SlowPathAllocs)}");
        return 100;
    }
}
