// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading;

namespace System.Runtime
{
    /// <summary>
    /// Flow arena prototype (DOTNET_GCArenaFlow, with the safe-reset switches): an
    /// allocation scope that follows the logical operation across <c>await</c> and
    /// thread hops. <see cref="Begin"/> creates a flow and installs on the current
    /// thread an <see cref="ExecutionContext"/> that carries its token; every thread
    /// that installs a context with that token allocates in the flow's arena until it
    /// removes the context (ExecutionContext.SetThreadContext). <see cref="Dispose"/>
    /// closes the flow: the GC releases the arena's regions at its next collection if
    /// nothing in them is reachable, and folds them into gen0 otherwise.
    /// </summary>
    /// <remarks>
    /// A class rather than a ref struct, so that it can live in an async state
    /// machine. Lifetime rules: a scope begun inside another flow is a separate flow
    /// and its <see cref="Dispose"/> puts the outer flow back on the current context;
    /// a scope begun while a synchronous scope is open on the thread attaches once the
    /// thread installs its context after that scope closed; dispose on any thread,
    /// any number of times (the first closes); a scope never disposed is closed by
    /// its finalizer once it is unreachable (and its flow, until then, is folded by
    /// the GC after it has been parked for GCArenaFlowParkGCs collections).
    /// </remarks>
    internal sealed class ArenaFlowScope : IDisposable
    {
        // GC_ARENA_FLOW_ENABLED (gcinterface.h). Fixed for the life of the process; a
        // static readonly the JIT folds, so that with flows off the ExecutionContext
        // paths compile to the same code as without this feature.
        internal static readonly bool Enabled = GC._GetArenaCounter(-6) != 0;

        // The token of the flow this thread is attached to as far as it asked the
        // runtime (the runtime may have detached it since: a closed flow).
        [ThreadStatic]
        private static uint t_attached;

        private uint _token;
        private readonly uint _outer;

        private ArenaFlowScope(uint token, uint outer)
        {
            _token = token;
            _outer = outer;
        }

        /// <summary>True until the scope is disposed (or finalized).</summary>
        internal bool IsActive => _token != 0;

        /// <summary>The flow's token, 0 once disposed.</summary>
        internal uint Token => _token;

        /// <summary>
        /// Begins a flow and makes it the current context's flow. Returns null when flow
        /// arenas are off or no flow could be created.
        /// </summary>
        internal static ArenaFlowScope? Begin()
        {
            if (!Enabled)
            {
                return null;
            }

            uint token = GC._ArenaFlowBeginCore();
            if (token == 0)
            {
                return null;
            }

            Thread thread = Thread.CurrentThread;
            ExecutionContext? current = thread._executionContext;
            // Allocated before the thread attaches, so that the thread's context
            // object is not one of the flow's objects.
            var scope = new ArenaFlowScope(token, current?.ArenaFlowToken ?? 0);
            ExecutionContext.SetThreadContext(thread, ExecutionContext.WithArenaFlow(current, token));
            return scope;
        }

        /// <summary>Closes the flow (the first call only).</summary>
        public void Dispose()
        {
            uint token = _token;
            if (token == 0 || Interlocked.CompareExchange(ref _token, 0, token) != token)
            {
                return;
            }

            GC.SuppressFinalize(this);
            // Close first: the runtime's synchronous fast path needs this thread
            // still attached.
            GC._ArenaFlowCloseCore(token);

            Thread thread = Thread.CurrentThread;
            ExecutionContext? current = thread._executionContext;
            if (current != null && current.ArenaFlowToken == token)
            {
                ExecutionContext.SetThreadContext(thread, ExecutionContext.WithArenaFlow(current, _outer));
            }
        }

        ~ArenaFlowScope()
        {
            uint token = _token;
            if (token != 0)
            {
                _token = 0;
                GC._ArenaFlowCloseCore(token);
            }
        }

        // Called by ExecutionContext.SetThreadContext after every write of
        // Thread._executionContext, only when flows are enabled.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void OnContextInstalled(ExecutionContext? executionContext)
        {
            uint token = executionContext is null ? 0 : executionContext.ArenaFlowToken;
            if (token != t_attached)
            {
                Switch(token);
            }
        }

        private static void Switch(uint token)
        {
            int result = GC._ArenaFlowSwitch(token);
            if (result < 0)
            {
                // The thread has no arena state yet: get one where the runtime may wait.
                result = GC._ArenaFlowSwitchSlow(token);
            }
            // 2: a synchronous scope is open on this thread; ask again at the next install.
            t_attached = (result == 2) ? 0 : token;
        }
    }
}
