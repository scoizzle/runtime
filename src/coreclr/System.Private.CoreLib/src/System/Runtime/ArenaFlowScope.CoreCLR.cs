// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading;

namespace System.Runtime
{
    /// <summary>
    /// Flow arena prototype (DOTNET_GCArenaFlow, with the safe-reset switches): an
    /// allocation scope that follows the logical operation across <c>await</c> and
    /// thread hops. The flow is the value of an <see cref="AsyncLocal{T}"/> (this scope
    /// object), so it travels with the <see cref="ExecutionContext"/> and the
    /// AsyncLocal change notification attaches a thread to the flow when it installs
    /// a context whose value is this scope, and detaches it when it removes it.
    /// <see cref="Dispose"/> closes the flow: the GC releases the arena's regions at its
    /// next collection if nothing in them is reachable, and folds them into gen0
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// With flows off nothing here runs: <see cref="ExecutionContext"/> is unchanged,
    /// and only the runtime-async context restores (which do not raise AsyncLocal
    /// notifications) test <see cref="Enabled"/>.
    /// A class rather than a ref struct, so that it can live in an async state
    /// machine. Lifetime rules: a scope begun inside another flow is a separate flow
    /// and its <see cref="Dispose"/> puts the outer flow back on the current context;
    /// a scope begun while a synchronous scope is open on the thread attaches once the
    /// thread installs its context after that scope closed; dispose on any thread,
    /// any number of times (the first closes). A disposed scope's token is 0, so a
    /// context captured inside a flow never attaches to a later flow. A scope never
    /// disposed has no finalizer: the GC closes its flow after it has been parked for
    /// GCArenaFlowParkGCs collections.
    /// </remarks>
    internal sealed class ArenaFlowScope : IDisposable
    {
        // GC_ARENA_FLOW_ENABLED (gcinterface.h). Fixed for the life of the process.
        internal static readonly bool Enabled = GC._GetArenaCounter(-6) != 0;

        private static readonly AsyncLocal<ArenaFlowScope?> s_flow = new AsyncLocal<ArenaFlowScope?>(OnFlowChanged);

        // The token of the flow this thread is attached to as far as it asked the
        // runtime (the runtime may have detached it since: a closed flow).
        [ThreadStatic]
        private static uint t_attached;

        private uint _token;
        private ArenaFlowScope? _outer;

        private ArenaFlowScope(uint token)
        {
            _token = token;
        }

        /// <summary>True until the scope is disposed.</summary>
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

            // Attach first, so that the scope object and the context the AsyncLocal
            // creates for it are the flow's objects (allocated in its arena), not
            // gen0 objects every state machine of the flow would refer to.
            Switch(token);
            var scope = new ArenaFlowScope(token);
            scope._outer = s_flow.Value;
            s_flow.Value = scope;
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

            // Close first: the runtime's synchronous fast path needs this thread
            // still attached. Closing detaches it.
            GC._ArenaFlowCloseCore(token);
            if (t_attached == token)
            {
                t_attached = 0;
            }

            if (s_flow.Value == this)
            {
                // The notification attaches the thread to the outer flow, if any.
                s_flow.Value = _outer;
            }
        }

        private static void OnFlowChanged(AsyncLocalValueChangedArgs<ArenaFlowScope?> args)
        {
            uint token = args.CurrentValue is { } scope ? scope._token : 0;
            if (token != t_attached)
            {
                Switch(token);
            }
        }

        // After a store of Thread._executionContext that raises no AsyncLocal
        // notification (the runtime-async restores), only when flows are enabled.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void OnContextStored()
        {
            uint token = s_flow.Value is { } scope ? scope._token : 0;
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
