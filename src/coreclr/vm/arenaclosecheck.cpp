// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope prototype: the close check of safe reset (GCArenaSafeReset).
//
// In reuse mode (GCArenaReuseAtClose) a closing scope's region is reset and
// reused by the thread's next scope, so any reference to one of its objects
// that survives the close dangles. With safe reset, every close first checks
// the closing thread's own roots for references into the scope and asks the
// GC to fold the scope (its objects become ordinary gen0 objects) instead of
// resetting it when it finds one. References from the heap, handles and the
// sync block table are caught elsewhere (escape tracking); another thread can
// only get a reference to a scope object through one of those.
//
// The check, on the closing thread in cooperative mode:
//   1. Roots outside the stack frames: explicit GCFrames, exceptions in
//      flight, the tail call argument buffer and the non-collectible thread
//      statics array (stored without a write barrier), plus the process-wide
//      ExternalMemoryHandle list (fold when it is not empty).
//   2. A conservative scan of the thread's stack, from the call-site SP of the
//      exit QCall's InlinedCallFrame to the stack base, for words inside the
//      scope's address ranges. The native frames below the call-site SP (the
//      QCall itself) are not scanned: a method with an inlined P/Invoke saves
//      every callee-saved register in its own prolog (the JIT marks them all
//      modified, jit/codegencommon.cpp "If we have any pinvoke calls"), so a
//      caller's register values are in that managed frame, and the method
//      itself keeps no GC reference in a callee-saved register across the
//      unmanaged call (LSRA kills them, jit/lsrabuild.cpp RefTypeKillGCRefs;
//      the runtime cannot find them through an InlinedCallFrame either,
//      vm/amd64/cgenamd64.cpp InlinedCallFrame::UpdateRegDisplay_Impl).
//   3. On any hit, a precise walk of the thread's frames with the GC's own
//      stack crawl callback (the slots a GC would report at this point,
//      interior and pinned ones included, funclets and their parents handled
//      as in a GC), up to the frame that holds the highest hit and on while
//      a callee-saved register value of the caller context is in the scope
//      (an older frame reports such a register at the slot a younger frame
//      saved it to). The scope is
//      reset only if no reported slot refers into it and every hit lies in a
//      managed frame the walk visited: an unreported slot of a managed frame
//      is dead (a GC here would not update it, so it can never be used as a
//      reference again without being redefined). A hit anywhere else (a native
//      frame, a gap the walk skipped) folds.
//
// No GC can start between the check and the close: the thread stays in
// cooperative mode from the check through the GC's close call and reaches no
// GC-safe point (everything here is GC_NOTRIGGER and the loader is forbidden
// as in a GC's stack scan). The GC's close may wait for its allocation lock in
// preemptive mode, letting another thread's GC run, but this thread's frames
// and roots cannot change while it waits, so the outcome still holds; a GC
// that folds the scope meanwhile makes it moot.
//
// Per-site back-off: a site (the exit call's managed return address and stack
// depth) whose close folded three times in a row stops running the check and
// folds directly, retrying the check every 2^k-th close (k grows by one per
// retry that folds again, up to ARENA_BACKOFF_MAX_SHIFT; a retry that resets
// ends the back-off). Skipping the check only ever folds.

#include "common.h"
#include "arenaclosecheck.h"
#include "gcheaputilities.h"
#include "frames.h"
#include "stackwalk.h"
#include <minipal/time.h>

int ArenaCloseCheck::s_enabled = -1;

int ArenaCloseCheck::QueryEnabled(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;

    int state = 0;
#if defined(TARGET_AMD64) && defined(TARGET_LINUX)
    if (GCHeapUtilities::GetGCHeap()->GetArenaCounter(acontext, GC_ARENA_SAFE_RESET_ENABLED) != 0)
    {
        state = 1;
    }
#endif
    s_enabled = state;
    return state;
}

#if defined(TARGET_AMD64) && defined(TARGET_LINUX)

namespace
{
    const size_t ARENA_MAX_RANGES = 16;
    const size_t ARENA_MAX_HITS = 64;
    const unsigned ARENA_BACKOFF_FOLDS = 3;
    const unsigned ARENA_BACKOFF_MAX_SHIFT = 8;
    const unsigned ARENA_SITE_BITS = 5;

    struct ArenaSite
    {
        TADDR key;
        uint32_t closes;    // closes since the last check while backing off
        uint8_t folds;      // consecutive folds
        uint8_t shift;      // 0 = check every close; else check every 2^shift-th close
    };

    PLATFORM_THREAD_LOCAL ArenaSite t_arenaSites[1 << ARENA_SITE_BITS];

    struct ArenaCheck
    {
        // Ranges are inclusive of their end: an interior pointer just past
        // the last object still refers to the scope.
        uint8_t* const* ranges;
        size_t count;
        uint8_t* lo;
        size_t span;
        bool hit;

        // Precise walk.
        TADDR* hits;
        size_t hitCount;
        size_t nextHit;
        bool uncovered;
        ScanContext sc;
        GCCONTEXT gcctx;

        bool InScope(uint8_t* p) const
        {
            LIMITED_METHOD_CONTRACT;
            if ((size_t)(p - lo) > span)
            {
                return false;
            }
            for (size_t i = 0; i < count; i++)
            {
                if ((p >= ranges[2 * i]) && (p <= ranges[2 * i + 1]))
                {
                    return true;
                }
            }
            return false;
        }
    };

    void ArenaCheckPromote(PTR_PTR_Object ppObj, ScanContext* sc, uint32_t flags)
    {
        LIMITED_METHOD_CONTRACT;
        ArenaCheck* check = (ArenaCheck*)sc->_unused1;
        if (check->InScope((uint8_t*)*ppObj))
        {
            check->hit = true;
        }
    }

    StackWalkAction ArenaCheckCrawl(CrawlFrame* pCF, VOID* pData)
    {
        WRAPPER_NO_CONTRACT;
        ArenaCheck* check = (ArenaCheck*)pData;

        if (pCF->IsFrameless() && (check->nextHit < check->hitCount))
        {
            TADDR sp = GetRegdisplaySP(pCF->GetRegisterSet());
            if (check->hits[check->nextHit] < sp)
            {
                // A hit below this frame and above the previous managed one:
                // in a native frame or a part of the stack the walk skipped.
                check->uncovered = true;
                return SWA_ABORT;
            }
            TADDR callerSp = pCF->GetCallerSp();
            while ((check->nextHit < check->hitCount) && (check->hits[check->nextHit] < callerSp))
            {
                check->nextHit++;
            }
        }

        GcStackCrawlCallBack(pCF, &check->gcctx);

        if (check->hit)
        {
            return SWA_ABORT;
        }

        // Every hit lies in a frame the walk has reported. Older frames report
        // only their own slots, which lie above every hit, and the callee-saved
        // registers they keep live across calls, whose values a younger frame
        // saved (possibly at a hit). So stop only when no callee-saved
        // register value in this frame's caller context is in the scope.
        if ((check->nextHit == check->hitCount) && pCF->IsFrameless())
        {
            PT_CONTEXT caller = pCF->GetCallerContext();
            if (!check->InScope((uint8_t*)caller->Rbx) && !check->InScope((uint8_t*)caller->Rbp) &&
                !check->InScope((uint8_t*)caller->R12) && !check->InScope((uint8_t*)caller->R13) &&
                !check->InScope((uint8_t*)caller->R14) && !check->InScope((uint8_t*)caller->R15))
            {
                return SWA_ABORT;
            }
        }
        return SWA_CONTINUE;
    }

    // Returns GC_ARENA_CLOSE_* flags.
    uint32_t RunCheck(Thread* pThread, ArenaCheck* check, TADDR scanStart, TADDR stackBase)
    {
        CONTRACTL
        {
            NOTHROW;
            GC_NOTRIGGER;
            MODE_COOPERATIVE;
        }
        CONTRACTL_END;

        // 1. Roots outside the stack frames.
        check->sc.thread_under_crawl = pThread;
        check->sc.stack_limit = scanStart;
        check->sc.promotion = TRUE;
        check->sc._unused1 = check;
        if (ArenaCloseCheckScanThreadRoots(pThread, &ArenaCheckPromote, &check->sc) || check->hit)
        {
            return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_ROOT_HIT;
        }

        // 2. Conservative scan of [scanStart, stackBase).
        TADDR hits[ARENA_MAX_HITS];
        size_t hitCount = 0;
        uint8_t* lo = check->lo;
        size_t span = check->span;
        for (TADDR* p = (TADDR*)ALIGN_UP(scanStart, sizeof(TADDR)); p < (TADDR*)stackBase; p++)
        {
            uint8_t* v = (uint8_t*)*p;
            if (((size_t)(v - lo) <= span) && check->InScope(v))
            {
                if (hitCount == ARENA_MAX_HITS)
                {
                    return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
                }
                hits[hitCount++] = (TADDR)p;
            }
        }
        if (hitCount == 0)
        {
            return 0;
        }

        // 3. Precise walk up to the frame that holds the highest hit.
        check->hits = hits;
        check->hitCount = hitCount;
        check->nextHit = 0;
        check->uncovered = false;
        check->gcctx.f = &ArenaCheckPromote;
        check->gcctx.sc = &check->sc;
        check->gcctx.cf = NULL;
        check->gcctx.pScannedSlots = NULL;
        {
            ENABLE_FORBID_GC_LOADER_USE_IN_THIS_SCOPE();
            pThread->StackWalkFrames(&ArenaCheckCrawl, check,
                ALLOW_ASYNC_STACK_WALK | ALLOW_INVALID_OBJECTS | GC_FUNCLET_REFERENCE_REPORTING | GC_ROOT_SCAN);
        }
        delete check->gcctx.pScannedSlots;

        if (check->hit || check->uncovered || (check->nextHit != check->hitCount))
        {
            return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
        }
        return GC_ARENA_CLOSE_STACK_HIT | GC_ARENA_CLOSE_STACK_CLEARED;
    }
}

bool ArenaCloseCheck::CheckAndExit(gc_alloc_context* acontext)
{
    CONTRACTL
    {
        NOTHROW;
        GC_NOTRIGGER;
        MODE_COOPERATIVE;
    }
    CONTRACTL_END;

    IGCHeap* pHeap = GCHeapUtilities::GetGCHeap();
    int64_t start = minipal_hires_ticks();

    uint8_t* ranges[2 * ARENA_MAX_RANGES];
    size_t count = pHeap->GetArenaScopeRanges(acontext, ranges, ARENA_MAX_RANGES);
    if (count == 0)
    {
        return false;
    }

    uint32_t flags;
    Thread* pThread = GetThread();
    Frame* pFrame = pThread->GetFrame();
    if ((count > ARENA_MAX_RANGES) || !InlinedCallFrame::FrameHasActiveCall(pFrame))
    {
        // Too many regions, or not called through a P/Invoke (the scan could
        // not start at a managed call site).
        flags = GC_ARENA_CLOSE_FOLD;
    }
    else
    {
        InlinedCallFrame* pICF = (InlinedCallFrame*)pFrame;
        TADDR scanStart = (TADDR)pICF->GetCallSiteSP();
        TADDR stackBase = (TADDR)pThread->GetCachedStackBase();

        TADDR key = pICF->m_pCallerReturnAddress ^ ((stackBase - scanStart) * (TADDR)0x9E3779B97F4A7C15ull);
        ArenaSite* site = &t_arenaSites[(key * (TADDR)0x9E3779B97F4A7C15ull) >> (64 - ARENA_SITE_BITS)];
        if (site->key != key)
        {
            site->key = key;
            site->closes = 0;
            site->folds = 0;
            site->shift = 0;
        }

        if ((site->shift != 0) && (++site->closes < (1u << site->shift)))
        {
            flags = GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_SKIPPED;
        }
        else
        {
            site->closes = 0;

            ArenaCheck check;
            check.ranges = ranges;
            check.count = count;
            uint8_t* lo = ranges[0];
            uint8_t* hi = ranges[1];
            for (size_t i = 1; i < count; i++)
            {
                lo = min(lo, ranges[2 * i]);
                hi = max(hi, ranges[2 * i + 1]);
            }
            check.lo = lo;
            check.span = (size_t)(hi - lo);
            check.hit = false;
            check.hits = NULL;
            check.hitCount = 0;

            flags = RunCheck(pThread, &check, scanStart, stackBase);

            if ((flags & GC_ARENA_CLOSE_FOLD) != 0)
            {
                if (site->shift != 0)
                {
                    site->shift = (uint8_t)min(site->shift + 1u, ARENA_BACKOFF_MAX_SHIFT);
                }
                else if (++site->folds >= ARENA_BACKOFF_FOLDS)
                {
                    site->shift = 1;
                }
            }
            else
            {
                site->folds = 0;
                site->shift = 0;
            }
        }
    }

    int64_t end = minipal_hires_ticks();
    pHeap->ExitArenaScopeChecked(acontext, flags, (uint64_t)(end - start));
    return true;
}

#else // TARGET_AMD64 && TARGET_LINUX

bool ArenaCloseCheck::CheckAndExit(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
    return false;
}

#endif // TARGET_AMD64 && TARGET_LINUX
