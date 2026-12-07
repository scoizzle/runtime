// Escape probe for the flow-arena design study (src/tests/GC/Arena/docs/flow-arena-design.md, Q3).
//
// Opens a thread scope around one building block of an awaiting request (a timer from Task.Delay,
// an async state machine box parked on a task, a thread-pool work item, an AsyncLocal write),
// closes it, and lets the attribution oracle (DOTNET_GCArenaVerifyClose=3) print one
// "ARENA ESCAPE" line per reference into the scope that still exists at close. A "-done" case
// lets the block finish inside the scope first, so what is left at close is what a request
// would leave behind once its flow completed. Every scope here folds (it escaped), which is safe.
//
// Run (not timed): DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaUnsafeNoBarrier=1
//   DOTNET_GCArenaReuseAtClose=1 DOTNET_GCArenaSafeReset=1 DOTNET_GCArenaVerifyClose=3
//   dotnet-arena/dotnet EscapeProbe.dll 2> escapes.txt
// Markers "CASE <name> <i>" go to stderr before each scope, so every ARENA ESCAPE line after a
// marker belongs to that scope (the exit QCall prints on the closing thread).
using System.Reflection;
using System.Runtime.CompilerServices;

static class Program
{
    static Func<bool> Enter = null!;
    static Action Exit = null!;
    static readonly AsyncLocal<object?> s_local = new();
    static int s_ran;

    static int Main()
    {
        const BindingFlags f = BindingFlags.NonPublic | BindingFlags.Static;
        var enter = typeof(GC).GetMethod("_EnterArenaScope", f);
        var exit = typeof(GC).GetMethod("_ExitArenaScope", f);
        if (enter == null || exit == null) { Console.Error.WriteLine("arena API not found"); return 2; }
        Enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
        Exit = (Action)exit.CreateDelegate(typeof(Action));

        // Warm up every path outside any scope (JIT, timer queue, thread pool, AsyncLocal).
        for (int i = 0; i < 3; i++)
        {
            RunCase("warm", i, scoped: false, Delay);
            RunCase("warm", i, scoped: false, DelayDone);
            RunCase("warm", i, scoped: false, BoxParked);
            RunCase("warm", i, scoped: false, BoxDone);
            RunCase("warm", i, scoped: false, WorkItem);
            RunCase("warm", i, scoped: false, WorkItemDone);
            RunCase("warm", i, scoped: false, AsyncLocalSet);
        }
        Thread.Sleep(200);

        const int N = 10;
        for (int i = 0; i < N; i++) RunCase("empty", i, true, Empty);
        for (int i = 0; i < N; i++) RunCase("delay-pending", i, true, Delay);
        for (int i = 0; i < N; i++) RunCase("delay-done", i, true, DelayDone);
        for (int i = 0; i < N; i++) RunCase("box-parked", i, true, BoxParked);
        for (int i = 0; i < N; i++) RunCase("box-done", i, true, BoxDone);
        for (int i = 0; i < N; i++) RunCase("workitem-queued", i, true, WorkItem);
        for (int i = 0; i < N; i++) RunCase("workitem-done", i, true, WorkItemDone);
        for (int i = 0; i < N; i++) RunCase("asynclocal-set", i, true, AsyncLocalSet);
        Console.Error.WriteLine("CASE end 0");
        Thread.Sleep(1500); // let the pending timers fire before exit
        return 100;
    }

    static void RunCase(string name, int i, bool scoped, Func<long> body)
    {
        if (!scoped) { body(); return; }
        Console.Error.WriteLine($"CASE {name} {i}");
        bool opened = Enter();
        long r;
        try { r = body(); }
        finally { Exit(); }
        if (!opened) Console.Error.WriteLine("NOT OPENED");
        GC.KeepAlive(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Empty() => new object().GetHashCode() & 0;

    // A pending Task.Delay: DelayPromise + TimerQueueTimer linked into the timer queue.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Delay()
    {
        Task t = Task.Delay(1000);
        return t.IsCompleted ? 1 : 0;
    }

    // Task.Delay that fires and completes before the scope closes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long DelayDone()
    {
        Task t = Task.Delay(1);
        while (!t.IsCompleted) Thread.Sleep(1);
        return 1;
    }

    static readonly TaskCompletionSource s_never = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // An async method box (allocated in the scope) parked on a task that outlives the scope.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long BoxParked()
    {
        Task t = WaitOn(s_never.Task);
        return t.IsCompleted ? 1 : 0;
    }

    static async Task WaitOn(Task t) => await t;

    // An async method that awaits Task.Delay(1) and completes (continuation on a pool thread)
    // before the scope closes: the shape of a whole /work request flow.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long BoxDone()
    {
        Task<int> t = Flow();
        while (!t.IsCompleted) Thread.Sleep(1);
        return t.Result;
    }

    static async Task<int> Flow()
    {
        var list = new List<string>();
        list.Add("before");
        await Task.Delay(1);
        list.Add("after");
        return list.Count;
    }

    sealed class Item : IThreadPoolWorkItem
    {
        public object? Payload = new byte[64];
        public void Execute() => Interlocked.Increment(ref s_ran);
    }

    // A work item allocated in the scope and queued to the pool, closed before it runs (usually).
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long WorkItem()
    {
        ThreadPool.UnsafeQueueUserWorkItem(new Item(), preferLocal: false);
        return 0;
    }

    // The same, but the item has run before the scope closes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long WorkItemDone()
    {
        int before = Volatile.Read(ref s_ran);
        ThreadPool.UnsafeQueueUserWorkItem(new Item(), preferLocal: false);
        while (Volatile.Read(ref s_ran) == before) Thread.Sleep(1);
        return 1;
    }

    // An AsyncLocal write inside the scope (a new ExecutionContext is allocated in the scope and
    // installed on the thread), then the value is cleared again before the close.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long AsyncLocalSet()
    {
        s_local.Value = new object();
        s_local.Value = null;
        return 0;
    }
}
