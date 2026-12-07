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
//      managed frame the walk visited or above the outermost managed frame of
//      a walk that reached the end of the stack: an unreported slot is dead
//      (a GC here would not update it, so it can never be used as a reference
//      again without being redefined). A hit anywhere else (a native frame
//      between managed frames, a gap the walk skipped) folds.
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
#include <dlfcn.h>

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
        TADDR outerCallerSp;    // caller SP of the outermost managed frame walked
        int64_t* prof;          // GCArenaCheckLog=3: phase timestamps (roots, scan, walk)
        size_t outerHits;       // hits cleared above the outermost managed frame (diagnostic)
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
            check->outerCallerSp = max(check->outerCallerSp, callerSp);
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

    // ---------------------------------------------------------------------
    // Diagnostic (DOTNET_GCArenaCheckLog), to stderr: 1 prints every close
    // the check folds because of a stack hit, 2 also every close whose hits
    // were cleared. For each hit: its address, offset from the call-site SP,
    // the frame that holds it (managed method and bounds, or its neighbours
    // and the nearest module word below it for a native frame) and what a
    // full precise walk reported in that frame. 3 instead prints one line per
    // check with the stack depth and the time of each phase. Inert (a load
    // and a branch per checked close) when unset.

    int s_logLevel = -1;

    int LogLevel()
    {
        LIMITED_METHOD_CONTRACT;
        int level = s_logLevel;
        if (level < 0)
        {
            static const CLRConfig::ConfigDWORDInfo info = { W("GCArenaCheckLog"), 0, CLRConfig::LookupOptions::Default };
            level = (int)CLRConfig::GetConfigValue(info);
            s_logLevel = level;
        }
        return level;
    }

    const size_t ARENA_LOG_FRAMES = 256;
    const size_t ARENA_LOG_SLOTS = 1024;

    struct ArenaLogFrame
    {
        TADDR sp;           // frameless: SP; else the Frame's address
        TADDR callerSp;     // frameless only
        MethodDesc* pMD;
        Frame* pFrame;
        bool frameless;
        bool funclet;
        uint32_t relOffset;
    };

    struct ArenaLogSlot
    {
        TADDR addr;
        TADDR value;
        uint32_t frame;
    };

    struct ArenaLog
    {
        ArenaCheck* check;
        ArenaLogFrame frames[ARENA_LOG_FRAMES];
        size_t frameCount;
        ArenaLogSlot slots[ARENA_LOG_SLOTS];
        size_t slotCount;
        bool truncated;
        ScanContext sc;
        GCCONTEXT gcctx;
    };

    void ArenaLogPromote(PTR_PTR_Object ppObj, ScanContext* sc, uint32_t flags)
    {
        LIMITED_METHOD_CONTRACT;
        ArenaLog* log = (ArenaLog*)sc->_unused1;
        if (log->slotCount < ARENA_LOG_SLOTS)
        {
            ArenaLogSlot* slot = &log->slots[log->slotCount++];
            slot->addr = (TADDR)ppObj;
            slot->value = (TADDR)*ppObj;
            slot->frame = (uint32_t)(log->frameCount - 1);
        }
        else
        {
            log->truncated = true;
        }
    }

    StackWalkAction ArenaLogCrawl(CrawlFrame* pCF, VOID* pData)
    {
        WRAPPER_NO_CONTRACT;
        ArenaLog* log = (ArenaLog*)pData;
        if (log->frameCount == ARENA_LOG_FRAMES)
        {
            log->truncated = true;
            return SWA_ABORT;
        }
        ArenaLogFrame* f = &log->frames[log->frameCount++];
        f->frameless = pCF->IsFrameless();
        f->pMD = pCF->GetFunction();
        f->pFrame = pCF->GetFrame();
        f->funclet = f->frameless && pCF->IsFunclet();
        f->relOffset = f->frameless ? pCF->GetRelOffset() : 0;
        if (f->frameless)
        {
            f->sp = GetRegdisplaySP(pCF->GetRegisterSet());
            f->callerSp = pCF->GetCallerSp();
        }
        else
        {
            f->sp = (TADDR)f->pFrame;
            f->callerSp = 0;
        }
        GcStackCrawlCallBack(pCF, &log->gcctx);
        return SWA_CONTINUE;
    }

    const char* LogFrameName(const ArenaLogFrame* f)
    {
        LIMITED_METHOD_CONTRACT;
        if (!f->frameless && (f->pFrame != NULL))
        {
            LPCSTR name = Frame::GetFrameTypeName(f->pFrame->GetFrameIdentifier());
            return (name != NULL) ? name : "Frame?";
        }
        if (f->pMD != NULL)
        {
            LPCUTF8 name = f->pMD->GetName();
            return (name != NULL) ? name : "?";
        }
        return "?";
    }

    // The nearest word at or below addr (up to 64 words) that is a return
    // address into a native module: a hint at the native frame holding addr.
    void LogNativeHint(TADDR addr, TADDR scanStart)
    {
        LIMITED_METHOD_CONTRACT;
        for (TADDR* p = (TADDR*)addr; (p >= (TADDR*)scanStart) && (p > (TADDR*)addr - 64); p--)
        {
            Dl_info info;
            if ((*p > 0x10000) && (dladdr((void*)*p, &info) != 0) && (info.dli_fname != NULL))
            {
                fprintf(stderr, "        nearest module word below at %p (-0x%zx): %s+0x%zx (%s)\n",
                    (void*)p, (size_t)(addr - (TADDR)p), (info.dli_sname != NULL) ? info.dli_sname : "",
                    (size_t)(*p - (TADDR)info.dli_fbase), info.dli_fname);
                return;
            }
        }
        fprintf(stderr, "        no module word within 64 words below\n");
    }

    void LogFold(Thread* pThread, ArenaCheck* check, uint32_t flags, TADDR scanStart, TADDR stackBase)
    {
        CONTRACTL
        {
            NOTHROW;
            GC_NOTRIGGER;
            MODE_COOPERATIVE;
        }
        CONTRACTL_END;

        // GetName must not load anything here, as in the walk.
        ENABLE_FORBID_GC_LOADER_USE_IN_THIS_SCOPE();

        ArenaLog* log = new (nothrow) ArenaLog;
        if (log == NULL)
        {
            return;
        }
        log->check = check;
        log->frameCount = 0;
        log->slotCount = 0;
        log->truncated = false;
        log->sc = ScanContext();
        log->sc.thread_under_crawl = pThread;
        log->sc.stack_limit = scanStart;
        log->sc.promotion = TRUE;
        log->sc._unused1 = log;
        log->gcctx.f = &ArenaLogPromote;
        log->gcctx.sc = &log->sc;
        log->gcctx.cf = NULL;
        log->gcctx.pScannedSlots = NULL;
        pThread->StackWalkFrames(&ArenaLogCrawl, log,
            ALLOW_ASYNC_STACK_WALK | ALLOW_INVALID_OBJECTS | GC_FUNCLET_REFERENCE_REPORTING | GC_ROOT_SCAN);
        delete log->gcctx.pScannedSlots;

        const char* reason = "cleared";
        if ((flags & GC_ARENA_CLOSE_FOLD) != 0)
        {
            reason = check->hit ? "reported-slot" : check->uncovered ? "uncovered" :
                (check->hits == NULL) ? "too-many-hits" : "walk-ended";
        }
        fprintf(stderr, "ARENA CHECK %s tid=%u callsite_sp=%p stack_base=%p span=[%p,%p] frames=%zu slots=%zu outer_hits_cleared=%zu%s\n",
            reason, (unsigned)pThread->GetOSThreadId(), (void*)scanStart, (void*)stackBase, check->lo, check->lo + check->span,
            log->frameCount, log->slotCount, check->outerHits, log->truncated ? " (truncated)" : "");

        TADDR outermost = 0;
        for (size_t k = 0; k < log->frameCount; k++)
        {
            if (log->frames[k].frameless)
            {
                outermost = max(outermost, log->frames[k].callerSp);
            }
        }

        size_t hitCount = 0;
        for (TADDR* p = (TADDR*)ALIGN_UP(scanStart, sizeof(TADDR)); p < (TADDR*)stackBase; p++)
        {
            uint8_t* v = (uint8_t*)*p;
            if (!check->InScope(v))
            {
                continue;
            }
            hitCount++;
            TADDR a = (TADDR)p;
            fprintf(stderr, "  hit %p (sp+0x%zx) value=%p\n", (void*)a, (size_t)(a - scanStart), v);

            bool found = false;
            for (size_t k = 0; k < log->frameCount; k++)
            {
                ArenaLogFrame* f = &log->frames[k];
                if (f->frameless && (a >= f->sp) && (a < f->callerSp))
                {
                    size_t reported = 0, inScope = 0;
                    bool exact = false;
                    for (size_t i = 0; i < log->slotCount; i++)
                    {
                        if (log->slots[i].frame == k)
                        {
                            reported++;
                            if (check->InScope((uint8_t*)log->slots[i].value))
                            {
                                inScope++;
                                fprintf(stderr, "        reported in-scope slot %p = %p\n", (void*)log->slots[i].addr, (void*)log->slots[i].value);
                            }
                            if (log->slots[i].addr == a)
                            {
                                exact = true;
                            }
                        }
                    }
                    fprintf(stderr, "    in managed frame #%zu %s%s [%p,%p) off=0x%x frame+0x%zx: walk reported %zu slots (%zu in scope), this slot %s\n",
                        k, LogFrameName(f), f->funclet ? " (funclet)" : "", (void*)f->sp, (void*)f->callerSp, f->relOffset,
                        (size_t)(a - f->sp), reported, inScope, exact ? "REPORTED" : "not reported");
                    found = true;
                    break;
                }
            }
            if (found)
            {
                continue;
            }

            // Not in a managed frame: name the neighbours.
            const ArenaLogFrame* below = NULL;
            const ArenaLogFrame* above = NULL;
            size_t belowK = 0, aboveK = 0;
            for (size_t k = 0; k < log->frameCount; k++)
            {
                const ArenaLogFrame* f = &log->frames[k];
                TADDR top = f->frameless ? f->callerSp : f->sp;
                TADDR bottom = f->sp;
                if ((top <= a) && ((below == NULL) || (top > (below->frameless ? below->callerSp : below->sp))))
                {
                    below = f;
                    belowK = k;
                }
                if ((bottom > a) && ((above == NULL) || (bottom < above->sp)))
                {
                    above = f;
                    aboveK = k;
                }
            }
            fprintf(stderr, "    %s: below it #%zu %s %s %p, above it #%zu %s %s %p\n",
                (a >= outermost) ? "above the outermost managed frame" : "between frames",
                belowK, (below != NULL) ? LogFrameName(below) : "-", (below != NULL && below->frameless) ? "callerSp" : "frame",
                (below != NULL) ? (void*)(below->frameless ? below->callerSp : below->sp) : NULL,
                aboveK, (above != NULL) ? LogFrameName(above) : "-", (above != NULL && above->frameless) ? "sp" : "frame",
                (above != NULL) ? (void*)above->sp : NULL);
            LogNativeHint(a, scanStart);
        }

        fprintf(stderr, "  %zu hits; frames:\n", hitCount);
        for (size_t k = 0; k < log->frameCount; k++)
        {
            const ArenaLogFrame* f = &log->frames[k];
            if (f->frameless)
            {
                fprintf(stderr, "    #%zu %s%s [%p,%p) off=0x%x\n", k, LogFrameName(f), f->funclet ? " (funclet)" : "",
                    (void*)f->sp, (void*)f->callerSp, f->relOffset);
            }
            else
            {
                fprintf(stderr, "    #%zu Frame %s at %p%s%s\n", k, LogFrameName(f), (void*)f->sp,
                    (f->pMD != NULL) ? " for " : "", (f->pMD != NULL) ? f->pMD->GetName() : "");
            }
        }
        fflush(stderr);
        delete log;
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
        if (check->prof != NULL)
        {
            check->prof[0] = minipal_hires_ticks();
        }

        // 2. Conservative scan of [scanStart, stackBase).
        // Four words per step with one branch: most words are far outside
        // [lo, lo + span], and the scan is most of a check without hits.
        TADDR hits[ARENA_MAX_HITS];
        size_t hitCount = 0;
        TADDR lo = (TADDR)check->lo;
        size_t span = check->span;
        TADDR* p = (TADDR*)ALIGN_UP(scanStart, sizeof(TADDR));
        TADDR* end = (TADDR*)stackBase;
        while (p < end)
        {
            TADDR* next = p + 1;
            if (end - p >= 4)
            {
                size_t d = min(min(p[0] - lo, p[1] - lo), min(p[2] - lo, p[3] - lo));
                next = p + 4;
                if (d > span)
                {
                    p = next;
                    continue;
                }
            }
            for (; p < next; p++)
            {
                if (((size_t)(*p - lo) <= span) && check->InScope((uint8_t*)*p))
                {
                    if (hitCount == ARENA_MAX_HITS)
                    {
                        return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
                    }
                    hits[hitCount++] = (TADDR)p;
                }
            }
        }
        if (check->prof != NULL)
        {
            check->prof[1] = minipal_hires_ticks();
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
        check->outerCallerSp = 0;
        check->gcctx.f = &ArenaCheckPromote;
        check->gcctx.sc = &check->sc;
        check->gcctx.cf = NULL;
        check->gcctx.pScannedSlots = NULL;
        StackWalkAction walk;
        {
            ENABLE_FORBID_GC_LOADER_USE_IN_THIS_SCOPE();
            walk = pThread->StackWalkFrames(&ArenaCheckCrawl, check,
                ALLOW_ASYNC_STACK_WALK | ALLOW_INVALID_OBJECTS | GC_FUNCLET_REFERENCE_REPORTING | GC_ROOT_SCAN);
        }
        delete check->gcctx.pScannedSlots;
        if (check->prof != NULL)
        {
            check->prof[2] = minipal_hires_ticks();
        }

        if (check->hit || check->uncovered)
        {
            return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
        }
        if (check->nextHit != check->hitCount)
        {
            // The remaining hits lie above the outermost managed frame, in the
            // native frames that called into this thread's managed code. The
            // callback never aborts while hits remain, so the walk went
            // through every frame and Frame of the thread and reported every
            // slot a GC would report here (the exit QCall is a GC-safe point),
            // none of them in the scope. A GC here would neither keep alive
            // nor update an object referenced only by such a word, so no code
            // can use the word as a reference to a scope object (the argument
            // for an unreported slot of a managed frame). They are stale:
            // seen as words of the process's startup frames that point to
            // startup objects in the first gen0 region, which a GC emptied
            // and the arena then took. Fold unless the walk reached the end
            // of the stack.
            if ((walk != SWA_DONE) || (check->outerCallerSp == 0) || (check->hits[check->nextHit] < check->outerCallerSp))
            {
                return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
            }
            check->outerHits = check->hitCount - check->nextHit;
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
            check.outerHits = 0;
            int64_t prof[3] = { 0, 0, 0 };
            int logLevel = LogLevel();
            check.prof = (logLevel >= 3) ? prof : NULL;

            flags = RunCheck(pThread, &check, scanStart, stackBase);

            if (logLevel >= 3)
            {
                int64_t now = minipal_hires_ticks();
                int64_t freq = minipal_hires_tick_frequency();
                auto ns = [freq](int64_t t) { return (long long)(t * 1000000000 / freq); };
                fprintf(stderr, "ARENA PROF depth=%zu flags=0x%x ranges+roots=%lld scan=%lld walk=%lld total=%lld\n",
                    (size_t)(stackBase - scanStart), flags, ns(prof[0] - start),
                    (prof[1] != 0) ? ns(prof[1] - prof[0]) : -1LL, (prof[2] != 0) ? ns(prof[2] - prof[1]) : -1LL, ns(now - start));
            }
            else if (((flags & GC_ARENA_CLOSE_STACK_HIT) != 0) && (logLevel >= (((flags & GC_ARENA_CLOSE_FOLD) != 0) ? 1 : 2)))
            {
                LogFold(pThread, &check, flags, scanStart, stackBase);
            }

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
