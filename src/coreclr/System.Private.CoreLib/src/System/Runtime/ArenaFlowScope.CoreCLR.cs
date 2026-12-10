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

        // 'No flow' as a value (token 0), so that the AsyncLocal is registered for
        // change notifications outside any arena (Begin).
        private static readonly ArenaFlowScope s_none = new ArenaFlowScope(0);

        // GCArenaFlowScopeOutside (default on): the scope object is allocated before
        // the thread attaches, so a caller that still holds it after Dispose (an
        // async state machine that has not completed yet) keeps a small gen0
        // object alive, not the flow's region.
        private static readonly bool s_scopeOutside = GC._GetArenaCounter(-7) != 0;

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
        /// The bytes the flow allocated in its arenas, known once it is disposed (0
        /// before): what a caller that begins flows at the same place passes to
        /// <see cref="BeginSized"/> next time.
        /// </summary>
        internal long BytesAllocated { get; private set; }

        /// <summary>
        /// Begins a flow with a size hint: at or above GCArenaFlowSharedLimit (64 KB)
        /// the flow takes private regions from the start instead of shared blocks
        /// (a flow that starts shared and outgrows them is hybrid, which can cost a
        /// fold of its private regions).
        /// </summary>
        internal static ArenaFlowScope? BeginSized(long sizeHint) => BeginCore(sizeHint);

        /// <summary>
        /// Begins a flow and makes it the current context's flow. Returns null when flow
        /// arenas are off or no flow could be created.
        /// </summary>
        internal static ArenaFlowScope? Begin() => BeginCore(0);

        private static ArenaFlowScope? BeginCore(long sizeHint)
        {
            if (!Enabled)
            {
                return null;
            }

            uint token = GC._ArenaFlowBeginCore(sizeHint);
            if (token == 0)
            {
                return null;
            }

            // The AsyncLocal's change-notification array is shared by reference by
            // every later context of this chain, including the one Dispose puts
            // back: register it before attaching (a sentinel value with token 0),
            // so that it is not one of the flow's objects and no outer context
            // refers into the flow's arena.
            ArenaFlowScope? outer = s_flow.Value;
            if (outer is null)
            {
                s_flow.Value = s_none;
                outer = s_none;
            }

            // Attach, so that the context the AsyncLocal creates for the scope is one
            // of the flow's objects (allocated in its arena), not a gen0 object every
            // state machine of the flow would refer to. The scope object itself is
            // allocated before attaching unless GCArenaFlowScopeOutside is off.
            ArenaFlowScope scope;
            if (s_scopeOutside)
            {
                scope = new ArenaFlowScope(token);
                Switch(token);
            }
            else
            {
                Switch(token);
                scope = new ArenaFlowScope(token);
            }
            scope._outer = outer;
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
            GC._ArenaFlowCloseCore(token, out long bytes);
            BytesAllocated = bytes;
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
