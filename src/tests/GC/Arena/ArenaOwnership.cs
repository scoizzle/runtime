// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: a scope belongs to the thread that opened it, and an ArenaScope value says which scope it
// is (experimental GC prototype; docs/ec-ownership-design.md).
//
// The rules:
//   O1  A successful enter makes a token no other scope of the process has or will have (never 0; from
//       the thread's block of a process-wide 64-bit count, Thread._arenaScopeNext), stores it in the
//       ArenaScope value and in Thread._arenaScope, and sets Thread._arenaScopeActive. An enter that
//       opens nothing has token 0 and changes neither.
//   O2  Dispose closes the current thread's scope only when its token is that thread's, and clears the
//       thread's fields. Any other Dispose does nothing: on another thread, of a copy already disposed,
//       of a scope that opened nothing.
//   O4b An enter that finds the thread's scope open, active and holding no object closes it empty and
//       opens a new one (counter 76). An abandoned empty scope therefore never makes its thread's later
//       enters inert. An enter nested in an outer scope that holds an object is still inert.
//   O4  An enter that finds the thread's scope spilled (a collection folded it) closes it and opens a new
//       one (counter 76). The fold was recorded for the wrong-hint bound when it happened.
//   O3  Where the code that opened a scope really suspends (an await that does not complete
//       synchronously), the thread's scope spills (counter 84): its objects fold into gen0 (counter 77),
//       or its empty region is given back, the fold is recorded for the wrong-hint bound at once, and
//       nothing the thread allocates afterwards goes to the scope. An await that completes
//       synchronously spills nothing. Runtime async: its leaf suspension spills only a scope opened in
//       the suspending activation; a call that is not awaited runs in an activation of its own.
//
// Cases (each fails if its rule is broken; every check goes through System.Runtime.ArenaScope, internal to
// CoreLib, through accessors that allocate nothing, with the scope value boxed before the scope opens):
//   o1-token   the token, the thread's fields after an enter, a nested enter (token 0, fields unchanged),
//              a second scope's token (the next one), and the first tokens of eight threads: all
//              different, each from a block of its own.
//   o2-reused-thread-id  thread A opens and closes a scope and dies; its scope value is kept. A later
//              thread B that the runtime gave A's managed thread id opens its first scope and disposes
//              A's stale value: B's scope stays open and resets at its own Dispose. (The token was
//              (managed thread id << 32) | a per-thread sequence number: B's first token was A's.)
//   first-scope  a thread's first scope, opened through ArenaScope: one that allocates only garbage
//              resets with no recorded escape (counter 42), and one that allocates nothing takes nothing
//              from an arena. (Open reads its thread-local state before the enter: read after it, the
//              runtime's storage for those thread statics, allocated at a thread's first access, was an
//              object of the scope that had escaped.)
//   o2-other-thread  thread B, inside its own scope, disposes thread A's scope value: B's scope stays open
//              and resets at its own Dispose; A's scope stays open until A disposes it.
//   o2-stale   a scope value disposed a second time, after the thread opened another scope: the other
//              scope stays open and resets at its own Dispose.
//   o2-spilled-once  a scope a collection folded is closed by its Dispose on the opening thread (the
//              thread's fields cleared, no scope open), a second Dispose does nothing, and the thread
//              opens a scope again.
//   o4b-abandoned-empty  a scope that allocated nothing and is never disposed: the thread's next Open
//              opens (and a hundred more), the abandoned value's late Dispose does nothing, and the new
//              scopes reset. Then again with the thread's cached region in the abandoned scope.
//   o4-abandoned-spilled  a scope that holds a graph, is folded by a collection and is never disposed:
//              the thread's next Open opens (and a hundred more, each resetting), the abandoned value's
//              late Dispose does nothing, and the graph reads back intact.
//   o3-suspend  an old-style async method opens a scope on a dedicated thread, allocates and awaits a
//              task that is not complete. Back on that thread: the scope spilled and folded, the active
//              bit is clear, 200 KB allocated there take nothing from an arena, the next Open opens (the
//              spilled scope is recycled) and resets, and the method's Dispose on a pool thread does
//              nothing. The same under ExecutionContext.SuppressFlow.
//   o3-sync    an async method awaits a completed Task and a completed ValueTask inside a scope: nothing
//              spills and the scope resets at its Dispose.
//   o3-empty   the method awaits before it allocated anything: the scope spills without folding a region
//              (old-style). Runtime async: the spill folds one region, which holds the continuation
//              objects runtime async allocates before its capture.
//   o3-accounting  three scopes in a row each suspend holding objects and are disposed elsewhere: the
//              folds were recorded at the spills, so the thread's fourth Open is inert (counter 74).
//   o3-not-awaited  (runtime async only) the opener calls a method without awaiting it, and that method
//              suspends: the opener's scope does not spill, the opener's later allocations still come
//              from the arena, and its Dispose closes the scope.
// ArenaOwnership.csproj compiles this file with old-style async state machines;
// ArenaOwnershipRuntimeAsync.csproj compiles it with runtime async (Features runtime-async=on, RUNTIME_ASYNC
// defined), so the same cases suspend through RuntimeAsyncAwaitState.CaptureContexts.
//
// A case whose rule is broken fails within seconds with a message naming the rule: every wait is bounded
// (20 s) and no thread outlives its case.
//
// Exits 100 when every case passed (or when scopes cannot open in this process), 1 otherwise.
// --only <case>[,<case>...] runs the named cases.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal sealed class ONode
{
    public long Value;
    public ONode Next;
    public byte[] Data;
}

internal static class Program
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static readonly Type s_scopeType = typeof(object).Assembly.GetType("System.Runtime.ArenaScope", throwOnError: true)!;
    private static readonly Action<object> s_openInto = EmitScope<Action<object>>("OpenInto", typeof(void), "Open");
    private static readonly Func<object, bool> s_isActiveOf = EmitScope<Func<object, bool>>("IsActiveOf", typeof(bool), "get_IsActive");
    private static readonly Action<object> s_disposeOf = EmitScope<Action<object>>("DisposeOf", typeof(void), "Dispose");
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Static)!.CreateDelegate(typeof(Func<int, long>));

    // The token of a boxed ArenaScope and the thread's fields; null before the rule that adds them.
    private static readonly Func<object, ulong> s_tokenOf = EmitScopeField("_token");
    private static readonly Func<Thread, ulong> s_threadScope = EmitThreadField<ulong>("_arenaScope");
    private static readonly Func<Thread, ulong> s_threadNext = EmitThreadField<ulong>("_arenaScopeNext");
    private static readonly Func<Thread, bool> s_threadActive = EmitThreadField<bool>("_arenaScopeActive");

    // GetArenaCounter ids.
    private const int OpenOnContext = 0;
    private const int RegionsFoldedGc = 8;
    private const int CachedOnContext = 36;
    private const int RecycledEnters = 76;
    private const int ArenaBytes = 4;
    private const int SlowPathAllocs = 34;
    private const int EscapedCloses = 42;
    private const int WrongHintInert = 74;
    private const int RegionsFoldedSuspend = 77;
    private const int SparseFolds = 78;
    private const int SuspendSpills = 84;
    private const int ScopesEnabled = -2;
    private const int LastCloseReset = -5;

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    private static T EmitScope<T>(string name, Type returns, string method) where T : Delegate
    {
        var dm = new DynamicMethod(name, returns, new[] { typeof(object) }, typeof(Program).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, s_scopeType);
        if (method == "Open")
        {
            il.Emit(OpCodes.Call, s_scopeType.GetMethod("Open", Static, Type.EmptyTypes)!);
            il.Emit(OpCodes.Stobj, s_scopeType);
        }
        else
        {
            il.Emit(OpCodes.Call, s_scopeType.GetMethod(method, Instance)!);
        }
        il.Emit(OpCodes.Ret);
        return (T)dm.CreateDelegate(typeof(T));
    }

    private static Func<object, ulong> EmitScopeField(string field)
    {
        FieldInfo f = s_scopeType.GetField(field, Instance);
        if ((f == null) || (f.FieldType != typeof(ulong)))
        {
            return null;
        }
        var dm = new DynamicMethod("ScopeField" + field, typeof(ulong), new[] { typeof(object) }, typeof(Program).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, s_scopeType);
        il.Emit(OpCodes.Ldfld, f);
        il.Emit(OpCodes.Ret);
        return (Func<object, ulong>)dm.CreateDelegate(typeof(Func<object, ulong>));
    }

    private static Func<Thread, T> EmitThreadField<T>(string field)
    {
        FieldInfo f = typeof(Thread).GetField(field, Instance);
        if ((f == null) || (f.FieldType != typeof(T)))
        {
            return null;
        }
        var dm = new DynamicMethod("ThreadField" + field, typeof(T), new[] { typeof(Thread) }, typeof(Program).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, f);
        il.Emit(OpCodes.Ret);
        return (Func<Thread, T>)dm.CreateDelegate(typeof(Func<Thread, T>));
    }

    // A boxed ArenaScope, allocated before the scope opens (so the box is not a scope object).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object NewBox() => RuntimeHelpers.GetUninitializedObject(s_scopeType);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ONode Build(long seed, int count)
    {
        ONode head = null;
        for (int i = 0; i < count; i++)
        {
            head = new ONode { Value = seed + i, Next = head, Data = new byte[32] };
        }
        return head;
    }

    // Garbage that reaches the heap: the scope it is allocated in is not empty, and can reset.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Churn(long seed)
    {
        ONode n = Build(seed, 4);
        Touch(n);
        return n.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    // No case waits without a bound or leaves a foreground thread behind: a broken rule must fail in
    // seconds with its message, not hang until the run's timeout.
    private const int WaitMs = 20_000;

    private static void WaitFor(ManualResetEventSlim e, string what)
    {
        if (!e.Wait(WaitMs))
        {
            throw new TestFailure($"timed out after {WaitMs / 1000} s waiting for {what}");
        }
    }

    private static void WaitFor(Thread t, string what)
    {
        if (!t.Join(WaitMs))
        {
            throw new TestFailure($"timed out after {WaitMs / 1000} s waiting for {what}");
        }
    }

    private static void WaitFor(Task t, string what)
    {
        bool done;
        try
        {
            done = t.Wait(WaitMs);
        }
        catch (AggregateException e)
        {
            throw new TestFailure($"{what} failed: {e.InnerException?.GetType().Name}: {e.InnerException?.Message}");
        }
        if (!done)
        {
            throw new TestFailure($"timed out after {WaitMs / 1000} s waiting for {what}");
        }
    }

    // Runs a case on a thread of its own: every case starts with a thread that never opened a scope.
    // keep: the Thread object is added to it (a thread's managed id stays taken while its Thread lives).
    private static void OnNewThread(Action body, List<Thread> keep = null)
    {
        Exception failure = null;
        var t = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        keep?.Add(t);
        t.IsBackground = true;
        t.Start();
        WaitFor(t, "the case's thread");
        if (failure != null)
        {
            throw failure;
        }
    }

    private static void RequireToken()
    {
        Check((s_tokenOf != null) && (s_threadScope != null) && (s_threadNext != null) && (s_threadActive != null),
              "ArenaScope has no token, or Thread lacks _arenaScope, _arenaScopeNext or _arenaScopeActive (rule O1)");
    }

    // The block of tokens a thread takes (ArenaScope.TokenBlockSize).
    private const ulong TokenBlock = 1UL << 20;

    private static void O1Token()
    {
        OnNewThread(() =>
        {
            RequireToken();
            Thread me = Thread.CurrentThread;
            object s1 = NewBox(), nested = NewBox(), s2 = NewBox();
            Check((s_threadScope(me) == 0) && !s_threadActive(me), "a thread that opened no scope has a token or the active bit");

            s_openInto(s1);
            ulong t1 = s_tokenOf(s1), field1 = s_threadScope(me), next1 = s_threadNext(me);
            bool active1 = s_threadActive(me), isActive1 = s_isActiveOf(s1);
            Churn(1);       // the scope holds an object: the nested enter below finds a scope in use

            s_openInto(nested);
            ulong tn = s_tokenOf(nested), fieldN = s_threadScope(me), nextN = s_threadNext(me);
            bool activeN = s_threadActive(me), isActiveN = s_isActiveOf(nested);
            s_disposeOf(nested);
            long openAfterNested = C(OpenOnContext);
            s_disposeOf(s1);

            s_openInto(s2);
            ulong t2 = s_tokenOf(s2), field2 = s_threadScope(me);
            s_disposeOf(s2);

            Check(isActive1 && (t1 != 0), "the first scope did not open");
            Check((t1 >= TokenBlock) && ((t1 & (TokenBlock - 1)) == 1), $"a thread's first token is {t1:x}, not the second number of a block after block 0");
            Check((field1 == t1) && active1, $"after the enter Thread._arenaScope is {field1:x} (token {t1:x}) and the active bit is {active1}");
            Check(next1 == t1 + 1, $"Thread._arenaScopeNext is {next1:x} after token {t1:x}");
            Check((tn == 0) && !isActiveN, $"a nested enter returned token {tn:x} (IsActive {isActiveN}), expected 0");
            Check((fieldN == t1) && activeN && (nextN == next1), "a nested enter changed the thread's fields");
            Check(openAfterNested == 1, "disposing the nested (token 0) scope closed the outer scope");
            Check((t2 != 0) && (field2 == t2), "the second scope did not open or its token was not stored");
            Check(t2 == t1 + 1, $"the second scope's token is {t2:x}, the first was {t1:x}");
        });

        // Eight threads' first tokens: all different, each in a block of its own.
        var first = new ulong[8];
        for (int i = 0; i < first.Length; i++)
        {
            int slot = i;
            OnNewThread(() =>
            {
                object box = NewBox();
                s_openInto(box);
                s_disposeOf(box);
                first[slot] = s_tokenOf(box);
            });
        }
        for (int i = 0; i < first.Length; i++)
        {
            Check(first[i] != 0, $"thread {i}'s first scope did not open");
            for (int k = 0; k < i; k++)
            {
                Check((first[i] / TokenBlock) != (first[k] / TokenBlock), $"threads {k} and {i} got tokens {first[k]:x} and {first[i]:x} from one block");
            }
        }
    }

    // A dead thread's scope value, and the managed thread id it had.
    private static object s_deadThreadScope;
    private static int s_deadThreadId;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpenOnThreadThatDies()
    {
        OnNewThread(() =>
        {
            object box = NewBox();
            s_openInto(box);
            Churn(1);
            s_disposeOf(box);
            Check(s_isActiveOf(box), "o2-reused-thread-id: the first thread's scope did not open");
            s_deadThreadScope = box;
            s_deadThreadId = Environment.CurrentManagedThreadId;
        });
    }

    // Does not use the thread's token fields, so that it shows the defect on a runtime that has the old
    // token: there the stale Dispose closes the second thread's scope.
    private static void O2ReusedThreadId()
    {
        // The runtime gives a managed thread id back when the dead thread's Thread object has been
        // finalized, and hands a freed id to a later thread. Other ids are free too (earlier cases'
        // threads), so the threads that got another id are kept: their ids stay taken, and a later try
        // gets the dead thread's. Up to 200 tries.
        OpenOnThreadThatDies();
        var others = new List<Thread>();
        bool reused = false;
        for (int attempt = 0; (attempt < 200) && !reused; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            OnNewThread(() =>
            {
                if (Environment.CurrentManagedThreadId != s_deadThreadId)
                {
                    return;
                }
                reused = true;
                object mine = NewBox();
                s_openInto(mine);
                Churn(1);
                s_disposeOf(s_deadThreadScope);     // the dead thread's value, on the thread that has its id
                long open = C(OpenOnContext);
                s_disposeOf(mine);
                long openAfter = C(OpenOnContext), reset = C(LastCloseReset);

                Check(s_isActiveOf(mine), "o2-reused-thread-id: the second thread's scope did not open");
                Check(open == 1, "o2-reused-thread-id: disposing a dead thread's scope value closed the first scope of the thread that got its managed thread id");
                Check((openAfter == 0) && (reset == 1), "o2-reused-thread-id: the second thread's scope did not reset at its own Dispose");
                Check((s_tokenOf == null) || (s_tokenOf(mine) != s_tokenOf(s_deadThreadScope)),
                      $"o2-reused-thread-id: two scopes of two threads have the token {s_tokenOf?.Invoke(mine):x}");
            }, others);
        }
        GC.KeepAlive(others);
        Check(reused, $"o2-reused-thread-id: no thread got the dead thread's managed id ({s_deadThreadId}) in 200 tries; the case did not run");
    }

    private static void FirstScope()
    {
        RequireToken();
        // Each on a thread of its own: only a thread's first scope shows it.
        OnNewThread(() =>
        {
            object box = NewBox();
            long escaped = C(EscapedCloses);
            s_openInto(box);
            long value = Churn(1);
            s_disposeOf(box);
            long reset = C(LastCloseReset), escapedCloses = C(EscapedCloses) - escaped;
            Check(s_isActiveOf(box) && (value == 4), "first-scope: the scope did not open");
            Check(escapedCloses == 0, "first-scope: a thread's first scope, which allocated only garbage, closed with a recorded escape (counter 42)");
            Check(reset == 1, "first-scope: a thread's first scope, which allocated only garbage, did not reset");
        });
        OnNewThread(() =>
        {
            object box = NewBox();
            long bytes = C(ArenaBytes), slow = C(SlowPathAllocs);
            s_openInto(box);
            long arenaBytes = C(ArenaBytes) - bytes, slowPath = C(SlowPathAllocs) - slow;
            s_disposeOf(box);
            Check(s_isActiveOf(box), "first-scope: the empty scope did not open");
            Check((arenaBytes == 0) && (slowPath == 0),
                  $"first-scope: a thread's first scope, in which the test allocated nothing, took {arenaBytes} bytes from an arena in {slowPath} slow-path allocations (counters 4 and 34)");
        });
    }

    private static void O2OtherThread()
    {
        RequireToken();
        object s1 = NewBox();
        var opened = new ManualResetEventSlim();
        var disposedElsewhere = new ManualResetEventSlim();
        Exception failure = null;
        var a = new Thread(() =>
        {
            try
            {
                s_openInto(s1);
                Churn(1);
                opened.Set();
                WaitFor(disposedElsewhere, "thread B (o2-other-thread)");
                long open = C(OpenOnContext);
                ulong field = s_threadScope(Thread.CurrentThread);
                s_disposeOf(s1);
                long openAfter = C(OpenOnContext);
                Check(s_isActiveOf(s1), "o2-other-thread: A's scope did not open");
                Check((open == 1) && (field == s_tokenOf(s1)), "o2-other-thread: another thread's Dispose closed A's scope or cleared A's token");
                Check(openAfter == 0, "o2-other-thread: A's own Dispose did not close its scope");
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        a.IsBackground = true;
        a.Start();
        WaitFor(opened, "thread A to open its scope (o2-other-thread)");
        Exception failureOnB = null;
        try
        {
            OnNewThread(() =>
            {
            object s2 = NewBox();
            s_openInto(s2);
            Churn(2);
            s_disposeOf(s1);        // A's scope value, on B
            long open = C(OpenOnContext);
            s_disposeOf(s2);
            long openAfter = C(OpenOnContext), reset = C(LastCloseReset);
            Check(s_isActiveOf(s2), "o2-other-thread: B's scope did not open");
            Check(open == 1, "o2-other-thread: disposing A's scope value on B closed B's scope");
            Check(openAfter == 0, "o2-other-thread: B's own Dispose did not close its scope");
            Check(reset == 1, "o2-other-thread: B's scope did not reset at its own Dispose");
            });
        }
        catch (Exception e)
        {
            failureOnB = e;
        }
        // Whatever happened on B, A is released and joined: no thread is left waiting.
        disposedElsewhere.Set();
        WaitFor(a, "thread A (o2-other-thread)");
        if (failureOnB != null)
        {
            throw failureOnB;
        }
        if (failure != null)
        {
            throw failure;
        }
    }

    private static void O2Stale() => OnNewThread(() =>
    {
        RequireToken();
        Thread me = Thread.CurrentThread;
        object s1 = NewBox(), s2 = NewBox();
        s_openInto(s1);
        Churn(1);
        s_disposeOf(s1);
        ulong fieldClosed = s_threadScope(me);
        bool activeClosed = s_threadActive(me);

        s_openInto(s2);
        Churn(2);
        s_disposeOf(s1);            // stale
        long open = C(OpenOnContext);
        ulong field = s_threadScope(me);
        s_disposeOf(s2);
        long openAfter = C(OpenOnContext), reset = C(LastCloseReset);

        Check(s_isActiveOf(s1) && s_isActiveOf(s2), "o2-stale: a scope did not open");
        Check((fieldClosed == 0) && !activeClosed, "o2-stale: Dispose left the thread's token or its active bit set");
        Check((open == 1) && (field == s_tokenOf(s2)), "o2-stale: disposing a scope value a second time closed the thread's next scope");
        Check((openAfter == 0) && (reset == 1), "o2-stale: the second scope did not reset at its own Dispose");
    });

    private static void O2SpilledOnce() => OnNewThread(() =>
    {
        RequireToken();
        Thread me = Thread.CurrentThread;
        object s1 = NewBox(), s2 = NewBox();
        long folded = C(RegionsFoldedGc);
        s_openInto(s1);
        ONode kept = Build(7, 64);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        long foldedByGc = C(RegionsFoldedGc) - folded;
        s_disposeOf(s1);
        long open = C(OpenOnContext);
        ulong field = s_threadScope(me);
        bool active = s_threadActive(me);
        s_disposeOf(s1);
        s_openInto(s2);
        bool active2 = s_isActiveOf(s2);
        long open2 = C(OpenOnContext);
        s_disposeOf(s2);

        Check(foldedByGc > 0, "o2-spilled-once: the collection did not fold the open scope (counter 8)");
        Check(open == 0, "o2-spilled-once: the Dispose of a spilled scope left it open");
        Check((field == 0) && !active, "o2-spilled-once: the Dispose of a spilled scope left the thread's token or active bit set");
        Check(active2 && (open2 == 1), "o2-spilled-once: the thread did not open a scope after its spilled scope closed");
        Check(C(OpenOnContext) == 0, "o2-spilled-once: the last scope did not close");
        Check(kept.Value == 7 + 63, "o2-spilled-once: the kept graph is corrupt");
        GC.KeepAlive(kept);
    });

    private static void O4bAbandonedEmpty() => OnNewThread(() =>
    {
        RequireToken();
        const int Later = 100;
        // Every box is allocated before the abandoned scope opens: it must hold no object.
        object abandoned = NewBox();
        var boxes = new object[Later];
        for (int i = 0; i < Later; i++)
        {
            boxes[i] = NewBox();
        }
        long recycled = C(RecycledEnters);
        int inert = -1, notReset = -1, closedEarly = -1;
        long sum = 0;

        s_openInto(abandoned);      // never disposed in time
        for (int i = 0; i < Later; i++)
        {
            object s = boxes[i];
            s_openInto(s);
            sum += Churn(i);
            if (i == Later / 2)
            {
                s_disposeOf(abandoned);     // late: the token is not the thread's any more
            }
            if ((C(OpenOnContext) != 1) && (closedEarly < 0))
            {
                closedEarly = i;
            }
            s_disposeOf(s);
            if (!s_isActiveOf(s) && (inert < 0))
            {
                inert = i;
            }
            if ((C(LastCloseReset) != 1) && (notReset < 0))
            {
                notReset = i;
            }
        }

        Check(s_isActiveOf(abandoned), "o4b-abandoned-empty: the abandoned scope did not open");
        Check(inert < 0, $"o4b-abandoned-empty: enter {inert} after an abandoned empty scope was inert");
        Check(closedEarly < 0, $"o4b-abandoned-empty: no scope was open inside scope {closedEarly} (the abandoned value's late Dispose closed it?)");
        Check(notReset < 0, $"o4b-abandoned-empty: scope {notReset} did not reset");
        Check(sum == (long)Later * (Later - 1) / 2 + 3 * Later, "o4b-abandoned-empty: garbage corrupt");
        Check(C(RecycledEnters) - recycled == 1, $"o4b-abandoned-empty: {C(RecycledEnters) - recycled} enters recycled a scope (counter 76), expected 1");

        // Again, now that the thread has a cached region: the abandoned scope takes it at the enter (and
        // its first quantum), and still holds no object.
        object abandoned2 = NewBox(), next = NewBox();
        bool cached = C(CachedOnContext) == 1;
        s_openInto(abandoned2);
        s_openInto(next);
        long value = Churn(5);
        s_disposeOf(next);
        long reset = C(LastCloseReset);
        s_disposeOf(abandoned2);
        Check(cached, "o4b-abandoned-empty: the thread had no cached region after a hundred resets (counter 36)");
        Check(s_isActiveOf(abandoned2) && s_isActiveOf(next), "o4b-abandoned-empty: the enter after an abandoned empty scope that held the cached region was inert");
        Check((reset == 1) && (value == 8), "o4b-abandoned-empty: the scope after it did not reset");
        Check(C(RecycledEnters) - recycled == 2, "o4b-abandoned-empty: the second abandoned scope was not recycled (counter 76)");
        Check(C(OpenOnContext) == 0, "o4b-abandoned-empty: a scope is still open at the end");
    });

    private static void O4AbandonedSpilled() => OnNewThread(() =>
    {
        RequireToken();
        const int Later = 100;
        object abandoned = NewBox();
        var boxes = new object[Later];
        for (int i = 0; i < Later; i++)
        {
            boxes[i] = NewBox();
        }
        long recycled = C(RecycledEnters), foldedGc = C(RegionsFoldedGc);
        int inert = -1, notReset = -1;
        long sum = 0;

        s_openInto(abandoned);      // never disposed in time
        ONode kept = Build(11, 500);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        long folded = C(RegionsFoldedGc) - foldedGc;
        for (int i = 0; i < Later; i++)
        {
            object s = boxes[i];
            s_openInto(s);
            sum += Churn(i);
            if (i == Later / 2)
            {
                s_disposeOf(abandoned);     // late: the token is not the thread's any more
            }
            s_disposeOf(s);
            if (!s_isActiveOf(s) && (inert < 0))
            {
                inert = i;
            }
            if ((C(LastCloseReset) != 1) && (notReset < 0))
            {
                notReset = i;
            }
        }
        GC.Collect();

        Check(folded > 0, "o4-abandoned-spilled: the collection did not fold the open scope (counter 8)");
        Check(inert < 0, $"o4-abandoned-spilled: enter {inert} after an abandoned spilled scope was inert");
        Check(notReset < 0, $"o4-abandoned-spilled: scope {notReset} did not reset");
        Check(sum == (long)Later * (Later - 1) / 2 + 3 * Later, "o4-abandoned-spilled: garbage corrupt");
        Check(C(RecycledEnters) - recycled == 1, $"o4-abandoned-spilled: {C(RecycledEnters) - recycled} enters recycled a scope (counter 76), expected 1");
        int n = 0;
        for (ONode p = kept; p != null; p = p.Next)
        {
            Check((p.Value == 11 + 499 - n) && (p.Data.Length == 32), "o4-abandoned-spilled: the abandoned scope's graph is corrupt");
            n++;
        }
        Check(n == 500, "o4-abandoned-spilled: the abandoned scope's graph lost objects");
        Check(C(OpenOnContext) == 0, "o4-abandoned-spilled: a scope is still open at the end");
    });

    // An old-style async method that opens a scope and awaits inside it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ScopeAround(object box, Task gate, int allocate)
    {
        s_openInto(box);
        if (allocate != 0)
        {
            Churn(allocate);
        }
        await gate;
        s_disposeOf(box);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ScopeAroundCompleted(object box)
    {
        s_openInto(box);
        Churn(1);
        await Task.CompletedTask;
        Churn(2);
        await new ValueTask<int>(3);
        Churn(3);
        s_disposeOf(box);
    }

    // Runs body on a dedicated thread (never a pool thread: the continuations run there).
    private static void Suspend(string name, bool suppressFlow, int allocate, bool expectFold)
    {
        RequireToken();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task body = null;
        var bodyStarted = new ManualResetEventSlim();
        var gateDone = new ManualResetEventSlim();
        Exception failure = null;
        var a = new Thread(() =>
        {
            try
            {
                Thread me = Thread.CurrentThread;
                object box = NewBox(), next = NewBox();
                long spills = C(SuspendSpills), foldedSuspend = C(RegionsFoldedSuspend), sparse = C(SparseFolds), recycled = C(RecycledEnters);
                AsyncFlowControl flow = default;
                if (suppressFlow)
                {
                    flow = ExecutionContext.SuppressFlow();
                }
                Task t = ScopeAround(box, gate.Task, allocate);
                if (suppressFlow)
                {
                    flow.Undo();
                }
                bool completed = t.IsCompleted;
                bool activeBit = s_threadActive(me);
                ulong token = s_threadScope(me);
                long open = C(OpenOnContext);
                long spilled = C(SuspendSpills) - spills, folded = C(RegionsFoldedSuspend) - foldedSuspend, sparseFolds = C(SparseFolds) - sparse;

                // Whatever this thread allocates now is not the scope's.
                long arenaBytes = C(ArenaBytes);
                ONode after = Build(100, 2000);
                long arenaBytesAfter = C(ArenaBytes) - arenaBytes;

                s_openInto(next);
                bool nextActive = s_isActiveOf(next);
                long value = Churn(9);
                s_disposeOf(next);
                long reset = C(LastCloseReset);
                long recycledEnters = C(RecycledEnters) - recycled;

                Volatile.Write(ref body, t);
                bodyStarted.Set();
                WaitFor(gateDone, $"the suspended method to finish ({name})");

                Check(s_isActiveOf(box), $"{name}: the scope did not open");
                Check(!completed, $"{name}: the method did not suspend");
                Check(spilled == 1, $"{name}: {spilled} scopes spilled at the suspension (counter 84), expected 1");
                Check(!activeBit, $"{name}: Thread._arenaScopeActive is still set after the suspension");
                Check((token == s_tokenOf(box)) && (open == 1), $"{name}: the spilled scope is not the thread's open scope any more");
                Check(expectFold ? (folded == 1) : (folded == 0), $"{name}: the spill folded {folded} regions (counter 77), expected {(expectFold ? 1 : 0)}");
                Check(expectFold || (sparseFolds == 0), $"{name}: the spill of a scope that held nothing folded a sparse region (counter 78)");
                Check(arenaBytesAfter == 0, $"{name}: {arenaBytesAfter} bytes the thread allocated after the suspension came from an arena (counter 4)");
                Check(nextActive, $"{name}: the thread's next Open after the suspension was inert");
                Check(recycledEnters == 1, $"{name}: {recycledEnters} enters recycled a scope (counter 76), expected 1");
                Check((reset == 1) && (value == 12), $"{name}: the next scope did not reset");
                Check(C(OpenOnContext) == 0, $"{name}: a scope is still open on the opening thread");
                int n = 0;
                for (ONode p = after; p != null; p = p.Next)
                {
                    n++;
                }
                Check(n == 2000, $"{name}: the graph allocated after the suspension is corrupt");
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                bodyStarted.Set();
            }
        });
        a.IsBackground = true;
        a.Start();
        Exception failureHere = null;
        try
        {
            WaitFor(bodyStarted, $"the opening thread ({name})");
            gate.SetResult();
            Task started = Volatile.Read(ref body);
            if (started != null)
            {
                WaitFor(started, $"the suspended method ({name})");
            }
        }
        catch (Exception e)
        {
            failureHere = e;
        }
        // Whatever happened, the opening thread is released and joined.
        gate.TrySetResult();
        gateDone.Set();
        WaitFor(a, $"the opening thread to end ({name})");
        if (failure != null)
        {
            throw failure;
        }
        if (failureHere != null)
        {
            throw failureHere;
        }
    }

    private static void O3Suspend()
    {
        Suspend("o3-suspend", suppressFlow: false, allocate: 5, expectFold: true);
        Suspend("o3-suspend (flow suppressed)", suppressFlow: true, allocate: 5, expectFold: true);
    }

    // Old-style async captures before it allocates its state machine box, so the scope is empty at the
    // spill and gives its region back. Runtime async allocates the suspension's continuation objects
    // before its capture (the Suspend helpers call CaptureContexts last), so they are the scope's and the
    // spill folds one region. Pinned as it is, so that a later change of the hook's place shows up here.
#if RUNTIME_ASYNC
    private static void O3Empty() => Suspend("o3-empty", suppressFlow: false, allocate: 0, expectFold: true);
#else
    private static void O3Empty() => Suspend("o3-empty", suppressFlow: false, allocate: 0, expectFold: false);
#endif

    private static void O3Sync() => OnNewThread(() =>
    {
        RequireToken();
        object warm = NewBox(), box = NewBox();
        // One scope first: the async machinery's one-time allocations are not this case's business.
        ScopeAroundCompleted(warm).GetAwaiter().GetResult();
        long spills = C(SuspendSpills);
        Task t = ScopeAroundCompleted(box);
        long reset = C(LastCloseReset);
        Check(t.IsCompletedSuccessfully, "o3-sync: the method did not complete synchronously");
        Check(s_isActiveOf(box), "o3-sync: the scope did not open");
        Check(C(SuspendSpills) == spills, "o3-sync: an await that completed synchronously spilled the scope (counter 84)");
        Check(reset == 1, "o3-sync: the scope did not reset at its Dispose");
        Check(C(OpenOnContext) == 0, "o3-sync: a scope is still open");
    });

    private static void O3Accounting()
    {
        RequireToken();
        var gates = new TaskCompletionSource[3];
        var bodies = new Task[3];
        for (int i = 0; i < 3; i++)
        {
            gates[i] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
        OnNewThread(() =>
        {
            object[] boxes = { NewBox(), NewBox(), NewBox() };
            object fourth = NewBox();
            long inert = C(WrongHintInert), spills = C(SuspendSpills);
            for (int i = 0; i < 3; i++)
            {
                bodies[i] = ScopeAround(boxes[i], gates[i].Task, 20 + i);
            }
            s_openInto(fourth);
            bool fourthActive = s_isActiveOf(fourth);
            s_disposeOf(fourth);
            long spilled = C(SuspendSpills) - spills, inertEnters = C(WrongHintInert) - inert;
            Check(s_isActiveOf(boxes[0]) && s_isActiveOf(boxes[1]) && s_isActiveOf(boxes[2]), "o3-accounting: one of the three scopes did not open");
            Check(spilled == 3, $"o3-accounting: {spilled} scopes spilled (counter 84), expected 3");
            Check(!fourthActive && (inertEnters == 1),
                  $"o3-accounting: after three scopes that folded at their suspensions the fourth Open {(fourthActive ? "opened" : "was inert")} and the wrong-hint bound made {inertEnters} enters inert (counter 74), expected an inert enter");
        });
        }
        finally
        {
            for (int i = 0; i < 3; i++)
            {
                gates[i].TrySetResult();
            }
        }
        for (int i = 0; i < 3; i++)
        {
            if (bodies[i] != null)
            {
                WaitFor(bodies[i], "a suspended method (o3-accounting)");
            }
        }
    }

#if RUNTIME_ASYNC
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task JustSuspends(Task gate)
    {
        await gate;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task OpenerCallsWithoutAwait(object box, Task gate, long[] seen)
    {
        s_openInto(box);
        Churn(1);
        long spills = C(SuspendSpills);
        Task q = JustSuspends(gate);        // not awaited: an activation of its own, and it suspends
        seen[0] = C(SuspendSpills) - spills;
        seen[1] = q.IsCompleted ? 1 : 0;
        long bytes = C(ArenaBytes);
        ONode more = Build(50, 600);        // more than a quantum
        seen[2] = C(ArenaBytes) - bytes;
        seen[3] = s_threadActive(Thread.CurrentThread) ? 1 : 0;
        s_disposeOf(box);
        seen[4] = C(OpenOnContext);
        seen[5] = more.Value;
        GC.KeepAlive(q);
    }

    private static void O3NotAwaited()
    {
        RequireToken();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
        OnNewThread(() =>
        {
            object box = NewBox();
            long[] seen = new long[6];
            Task t = OpenerCallsWithoutAwait(box, gate.Task, seen);
            Check(t.IsCompleted, "o3-not-awaited: the opener did not complete synchronously");
            Check(s_isActiveOf(box), "o3-not-awaited: the scope did not open");
            Check(seen[1] == 0, "o3-not-awaited: the method that was not awaited did not suspend");
            Check(seen[0] == 0, "o3-not-awaited: the suspension of a call that was not awaited spilled the opener's scope (counter 84)");
            Check(seen[3] == 1, "o3-not-awaited: Thread._arenaScopeActive was cleared");
            Check(seen[2] > 0, "o3-not-awaited: the opener's allocations after the call did not come from the arena (counter 4)");
            Check(seen[4] == 0, "o3-not-awaited: the opener's Dispose did not close the scope");
            Check(seen[5] == 50 + 599, "o3-not-awaited: the opener's graph is corrupt");
        });
        }
        finally
        {
            gate.TrySetResult();
        }
    }
#endif

    private static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--only") && (i + 1 < args.Length))
            {
                only = args[++i];
            }
        }

        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes cannot open in this process: inert control run)");
            return 100;
        }

        var cases = new (string Name, Action Run)[]
        {
            ("o1-token", O1Token),
            ("first-scope", FirstScope),
            ("o2-other-thread", O2OtherThread),
            ("o2-reused-thread-id", O2ReusedThreadId),
            ("o2-stale", O2Stale),
            ("o2-spilled-once", O2SpilledOnce),
            ("o4b-abandoned-empty", O4bAbandonedEmpty),
            ("o4-abandoned-spilled", O4AbandonedSpilled),
            ("o3-suspend", O3Suspend),
            ("o3-sync", O3Sync),
            ("o3-empty", O3Empty),
            ("o3-accounting", O3Accounting),
#if RUNTIME_ASYNC
            ("o3-not-awaited", O3NotAwaited),
#endif
        };
        int failed = 0, ran = 0;
        foreach (var (name, run) in cases)
        {
            if ((only != null) && (Array.IndexOf(only.Split(','), name) < 0))
            {
                continue;
            }
            ran++;
            try
            {
                run();
                Console.WriteLine($"  {name}: ok");
            }
            catch (TestFailure e)
            {
                failed++;
                Console.WriteLine($"  {name}: FAIL: {e.Message}");
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine($"  {name}: FAIL: {e.GetType().Name}: {e.Message}");
            }
        }
#if RUNTIME_ASYNC
        const string Machines = "runtime async";
#else
        const string Machines = "old-style async";
#endif
        Console.WriteLine(failed == 0 ? $"PASS cases={ran} ({Machines})" : $"FAIL {failed} of {ran} ({Machines})");
        return (failed == 0) ? 100 : 1;
    }
}
