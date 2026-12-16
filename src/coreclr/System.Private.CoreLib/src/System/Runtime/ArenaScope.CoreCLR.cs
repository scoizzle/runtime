// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading;

namespace System.Runtime
{
    // A scope belongs to the thread that opened it, and the value says which scope it is.
    //
    // The token is a number no other scope of the process has or will have, on this thread or any other,
    // so a stale copy of an ArenaScope cannot match a later scope. Tokens come from one process-wide
    // 64-bit count, handed to threads in blocks of 2^20: a thread takes a block (one interlocked add) at
    // its first Open and when its block is used up, and numbers its scopes from the block with no shared
    // write. Token 0 is an enter that opened nothing; the first token of a block (a multiple of the block
    // size) is never used, so a thread whose next token is such a multiple needs a block.
    //
    // The token used to be (managed thread id << 32) | a per-thread sequence number. The runtime gives
    // a dead thread's managed id to a later thread, whose sequence started at 1 again: a copy of a scope
    // value kept from the dead thread matched the first scope of the new one, and its Dispose closed
    // that live scope (review of f5a723a910b..a518e9550e1, finding 2). The 32-bit sequence also came
    // round after 2^32 scopes of one thread.
    //   O1, open: a successful enter stores the new token in Thread._arenaScope and sets
    //       Thread._arenaScopeActive.
    //   O2, close: Dispose closes the thread's scope only when its token is the thread's. Anything else
    //       (a copy disposed twice, on another thread, after the method resumed elsewhere, or a scope
    //       that opened nothing) does nothing.
    //   O3, spill: where the code that opened the scope really suspends (ExecutionContext.
    //       CaptureForSuspension), the thread's scope spills: what it allocated folds into gen0 and the
    //       thread allocates from gen0 again. The method resumes elsewhere, where its Dispose does
    //       nothing; this thread's next Open recycles the scope. Runtime async's leaf suspension
    //       (AsyncHelpers' CaptureContexts) spills only a scope opened in the suspending activation
    //       (Thread._arenaScopeActivation): a call that is not awaited runs in an activation of its
    //       own, and its suspension leaves the caller's scope alone.
    internal readonly struct ArenaScope : IDisposable
    {
        private readonly ulong _token;

        private ArenaScope(ulong token) => _token = token;

        private const ulong TokenBlockSize = 1UL << 20;

        // The tokens handed out so far, in whole blocks. Block 0 is never handed out.
        private static ulong s_tokenBlocks;

        // The thread's next token is the second of a new block. Stored at once, so a thread whose enters
        // open nothing (scopes off) takes one block and never comes back.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong NewTokenBlock(Thread thread)
        {
            ulong token = Interlocked.Add(ref s_tokenBlocks, TokenBlockSize) + 1;
            thread._arenaScopeNext = token;
            return token;
        }

        // Not inlined: the runtime identifies the call site by the return address into Open's caller
        // (the per-call-site size back-off: a site whose scopes allocate little stops opening them).
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ArenaScope Open()
        {
            // Everything this method needs from thread-local storage is read before the scope opens. The
            // first access to a thread static on a thread makes the runtime allocate that thread's
            // storage for it on the GC heap and keep it; after the enter, that object would be the
            // scope's and would have escaped, so a thread's first scope would never be empty and would
            // always fold.
            // The token is chosen before the enter too: a new block touches a static.
            Thread thread = Thread.CurrentThread;
            nint activation = AsyncHelpers.CurrentRuntimeAsyncActivation;
            ulong token = thread._arenaScopeNext;
            if ((token & (TokenBlockSize - 1)) == 0)
            {
                token = NewTokenBlock(thread);
            }
            if (!GC._EnterArenaScopeFromOpen())
            {
                return default;
            }

            thread._arenaScopeNext = token + 1;
            thread._arenaScope = token;
            thread._arenaScopeActivation = activation;
            thread._arenaScopeActive = true;
            return new ArenaScope(token);
        }

        internal bool IsActive => _token != 0;

        // The thread's scope still allocates in its own regions (Thread._arenaScopeActive) and the code
        // running on it is about to suspend.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SpillAtSuspension(Thread thread)
        {
            thread._arenaScopeActive = false;
            GC._SpillArenaScope();
        }

        public void Dispose()
        {
            if (_token == 0)
            {
                return;
            }

            Thread thread = Thread.CurrentThread;
            if (thread._arenaScope != _token)
            {
                return;
            }
            thread._arenaScope = 0;
            thread._arenaScopeActive = false;
            GC._ExitArenaScope();
        }
    }
}
