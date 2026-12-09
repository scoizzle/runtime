// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Drives every ExecutionContext path the flow arena prototype changed until it
// is compiled at tier 1, for a DOTNET_JitDisasm comparison against the base
// runtime (not a test). Exit 100.

using System;
using System.Threading;
using System.Threading.Tasks;

internal sealed class Resumer2 : System.Runtime.CompilerServices.ICriticalNotifyCompletion
{
    public Action Continuation;
    public Resumer2 GetAwaiter() => this;
    public bool IsCompleted => false;
    public void GetResult() { }
    public void OnCompleted(Action c) => Continuation = c;
    public void UnsafeOnCompleted(Action c) => Continuation = c;
}

internal sealed class WorkItem : IThreadPoolWorkItem
{
    public CountdownEvent Done;
    public void Execute() => Done.Signal();
}

internal static class ArenaFlowDisasm
{
    private static readonly AsyncLocal<object> s_local = new AsyncLocal<object>();
    private static readonly AsyncLocal<object> s_notify = new AsyncLocal<object>(_ => { });

    private static async void Loop(Resumer2 r)
    {
        s_local.Value = r;
        while (true)
        {
            await r;
        }
    }

    private static async Task YieldLoop(int n)
    {
        s_local.Value = n;
        for (int i = 0; i < n; i++)
        {
            await Task.Yield();
        }
    }

    private sealed class SlowWriter : System.IO.TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override async Task WriteAsync(string value) { await Task.Yield(); }
        public override async Task WriteAsync(char value) { await Task.Yield(); }
    }

    private static async Task RuntimeAsync()
    {
        s_local.Value = "ra";
        var writer = new System.CodeDom.Compiler.IndentedTextWriter(new SlowWriter());
        for (int i = 0; i < 2000; i++)
        {
            var sem = new SemaphoreSlim(0);
            Task t = sem.WaitAsync();
            ThreadPool.UnsafeQueueUserWorkItem(s => ((SemaphoreSlim)s!).Release(), sem);
            await t;
            await writer.WriteAsync("x");
        }
    }

    private static void Round()
    {
        var r = new Resumer2();
        Loop(r);
        for (int i = 0; i < 20000; i++)
        {
            r.Continuation();
        }

        YieldLoop(3000).Wait();

        for (int i = 0; i < 20000; i++)
        {
            s_local.Value = i;
            s_notify.Value = i;
            s_local.Value = null;
            s_notify.Value = null;
            using (ExecutionContext.SuppressFlow())
            {
            }
            ExecutionContext captured = ExecutionContext.Capture();
            ExecutionContext.Run(captured!, _ => { }, null);
            ExecutionContext.Restore(captured!);
        }

        // Runtime-async CoreLib code (SemaphoreSlim.WaitUntilCountOrTimeoutAsync
        // and IndentedTextWriter.WriteAsync): suspension and resumption.
        RuntimeAsync().Wait();

        var done = new CountdownEvent(4000);
        s_local.Value = done;
        for (int i = 0; i < 1000; i++)
        {
            ThreadPool.QueueUserWorkItem(_ => done.Signal());
            ThreadPool.UnsafeQueueUserWorkItem(_ => done.Signal(), null);
            ThreadPool.UnsafeQueueUserWorkItem(new WorkItem { Done = done }, preferLocal: false);
            Task.Run(() => done.Signal());
        }
        done.Wait();
        s_local.Value = null;
    }

    private static int Main()
    {
        for (int i = 0; i < 6; i++)
        {
            Round();
            Thread.Sleep(300);
        }
        Console.WriteLine("done");
        return 100;
    }
}
