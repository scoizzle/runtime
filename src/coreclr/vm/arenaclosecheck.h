// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope prototype: the close check of safe reset (GCArenaSafeReset).
// See arenaclosecheck.cpp.

#ifndef ARENACLOSECHECK_H
#define ARENACLOSECHECK_H

struct gc_alloc_context;

// GC_ARENA_CLOSE_* bits beyond gcinterface.h's (counted by the GC in counters
// 58 and 59; also defined in gc/gcpriv.h): the site frame cache cleared every
// stack hit without the precise walk, and the walk filled a site cache entry.
#ifndef GC_ARENA_CLOSE_SITE_CACHED
#define GC_ARENA_CLOSE_SITE_CACHED    0x20
#define GC_ARENA_CLOSE_SITE_FILLED    0x40
#endif

class ArenaCloseCheck
{
public:
    // True when GCArenaSafeReset is in effect. The GC is asked once; with the
    // switch off each exit pays one load and one branch.
    static bool IsEnabled(gc_alloc_context* acontext)
    {
        LIMITED_METHOD_CONTRACT;
        int state = s_enabled;
        if (state < 0)
        {
            state = QueryEnabled(acontext);
        }
        return (state != 0);
    }

    // Closes the current thread's scope after checking the thread's own roots
    // for references into it: resets the scope when none is found, folds it
    // otherwise. Returns false (and closes nothing) when the GC says this
    // close cannot reset, so no check is needed; the caller then exits as
    // usual. The thread is in cooperative mode. enterSite is the enter
    // back-off's site id of the scope (0 = none), part of the key of the
    // check's own back-off; force runs the check even while that back-off
    // skips it (the scope is an enter back-off probe).
    static bool CheckAndExit(gc_alloc_context* acontext, TADDR enterSite = 0, bool force = false);

private:
    static int QueryEnabled(gc_alloc_context* acontext);
    static int s_enabled;
};

// gcenv.ee.cpp: reports the thread's roots outside its stack frames the way
// GcScanRoots does for it (explicit GCFrames, exceptions in flight, the tail
// call argument buffer and the non-collectible thread statics array). Returns
// true when the process-wide ExternalMemoryHandle list is not empty.
bool ArenaCloseCheckScanThreadRoots(Thread* pThread, promote_func* fn, ScanContext* sc);

#endif // ARENACLOSECHECK_H
