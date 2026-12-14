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
//
// Site frame cache (DOTNET_GCArenaCheckSiteCache, on by default): on real
// requests almost every close has a hit in the frame of the method that holds
// the exit P/Invoke (an alignment word the method never writes, left over from
// a deeper call), and step 3 then runs only to find that word unreported. The
// cache keeps, per thread and per exit call site, which words of that top
// frame no precise walk can ever report, and clears hits that all lie on such
// words without walking. Key: the exit call's return address (the code
// address inside the method that holds the InlinedCallFrame) and, for a frame
// with a frame register, RBP minus the call-site SP (the frame layout relative
// to the call-site SP; the JIT keeps SP fixed after the prolog in a method
// with an inlined P/Invoke, and a localloc needs RBP). Remembered: the frame's
// size and a bitmap of its words that are neither a slot the frame's GC info
// reports at that address (all of them, enumerated from the GC info directly,
// whatever their value: GcEnumObject skips interior slots that point into the
// stack) nor a slot where the frame saved a caller's callee-saved register
// (those are reported, if at all, by an older frame, so their liveness
// depends on the path to the site and they always take the walk). Why such a
// word stays dead: what the GC info reports at a return address is fixed for
// the code at that address, the code at that address never changes while the
// cache can hold it (only code of non-collectible, non-dynamic methods is
// cached: their code is never freed, so the address can never hold other
// code; a new tier or a rejit publishes new code at a new address, which is a
// new key; Tier0 frames still running keep their old code and entry), and the
// word lies in the top frame where no older frame reports anything but saved
// registers. A cache hit is therefore exactly the outcome the walk would have
// had: every hit unreported, no caller register in the scope (all six are
// saved in this frame, at words never marked dead). Anything else (a hit
// outside the bitmap, a save slot, another frame, a funclet, a frame that
// does not save all callee-saved registers, a reported register, dynamic or
// collectible code) takes the walk, which fills the entry for next time.
//
// The scan uses AVX2 (16 words per test) when the CPU has it.

#include "common.h"
#include "arenaclosecheck.h"
#include "gcheaputilities.h"
#include "frames.h"
#include "stackwalk.h"
#include "eetwain.h"
#include <minipal/time.h>
#include <minipal/cpufeatures.h>
#ifdef TARGET_UNIX
#include <dlfcn.h>
#include <unistd.h>
#endif // TARGET_UNIX
#if defined(TARGET_AMD64)
#include <immintrin.h>
#endif

// This file is compiled on every target. The check is built where the runtime
// can express it in cross-architecture terms, and each target declares which
// of its two shortcuts it has proven (docs/design/arena-arm64-port.md):
//
//   CALLSITE_SP   the conservative scan may start at the exit call's
//                 call-site SP, because a method with an inlined P/Invoke
//                 keeps every callee-saved register in its own prolog.
//   SITE_CACHE    the per-site frame cache may assume the frame layout
//                 relative to the call-site SP is fixed after the prolog.
//
// Without CALLSITE_SP the check declines every close, so every close folds
// through the existing path (sound, no reset). Without SITE_CACHE every hit
// takes the precise walk (sound, slower).
#if defined(TARGET_UNIX) && (defined(TARGET_AMD64) || defined(TARGET_ARM64))
#define FEATURE_ARENA_CLOSE_CHECK
#endif
#if defined(TARGET_AMD64) && defined(TARGET_LINUX)
#define ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP 1
#define ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE 1
#elif defined(TARGET_ARM64) && defined(TARGET_UNIX)
// arm64, shortcut 1: the JIT marks every callee-saved integer register
// modified in a method with an inlined P/Invoke (jit/codegencommon.cpp, the
// same code on every target), so the prolog saves x19-x28, fp and lr in the
// frame, and LSRA kills GC references in them across the unmanaged call
// (jit/lsrabuild.cpp). The frame's call-site SP is the InlinedCallFrame's
// m_pCallSiteSP, the SP at the call. See docs/design/arena-arm64-port.md.
// The per-site frame cache (shortcut 2) has no arm64 proof yet, so every hit
// takes the precise walk.
#define ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP 1
#define ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE 0
#else
#define ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP 0
#define ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE 0
#endif

int ArenaCloseCheck::s_enabled = -1;
int ArenaCloseCheck::s_autoEvery = -1;

int ArenaCloseCheck::QueryEnabled(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;

    int state = 0;
#if defined(FEATURE_ARENA_CLOSE_CHECK) && ARENA_CLOSE_CHECK_SHORTCUT_CALLSITE_SP
    if (GCHeapUtilities::GetGCHeap()->GetArenaCounter(acontext, GC_ARENA_SAFE_RESET_ENABLED) != 0)
    {
        state = 1;
    }
#endif
    s_enabled = state;
    return state;
}

#if defined(FEATURE_ARENA_CLOSE_CHECK)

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

    // Site frame cache (see the top of the file).
    const unsigned ARENA_FRAME_BITS = 4;
    const size_t ARENA_FRAME_WORDS = 128;   // words of a frame the bitmap covers

    struct ArenaSiteFrame
    {
        TADDR ra;           // the exit call's return address; 0 = empty
        TADDR fpDelta;      // RBP - call-site SP, when hasFP
        uint32_t words;     // frame words covered, from the call-site SP
        bool hasFP;
        uint64_t dead[ARENA_FRAME_WORDS / 64];
    };

    PLATFORM_THREAD_LOCAL ArenaSiteFrame t_arenaFrames[1 << ARENA_FRAME_BITS];

    int s_siteCache = -1;

    bool SiteCacheEnabled()
    {
        LIMITED_METHOD_CONTRACT;
#if !ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE
        return false;
#else
        int state = s_siteCache;
        if (state < 0)
        {
            static const CLRConfig::ConfigDWORDInfo info = { W("GCArenaCheckSiteCache"), 1, CLRConfig::LookupOptions::Default };
            state = (CLRConfig::GetConfigValue(info) != 0) ? 1 : 0;
            s_siteCache = state;
        }
        return (state != 0);
#endif // ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE
    }

    ArenaSiteFrame* SiteFrameSlot(TADDR ra)
    {
        LIMITED_METHOD_CONTRACT;
        return &t_arenaFrames[(ra * (TADDR)0x9E3779B97F4A7C15ull) >> (64 - ARENA_FRAME_BITS)];
    }

#if defined(TARGET_AMD64)
    int s_avx2 = -1;

    bool UseAvx2()
    {
        LIMITED_METHOD_CONTRACT;
        int state = s_avx2;
        if (state < 0)
        {
            state = ((minipal_getcpufeatures() & XArchIntrinsicConstants_Avx2) != 0) ? 1 : 0;
            s_avx2 = state;
        }
        return (state != 0);
    }
#endif // TARGET_AMD64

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
        int64_t* prof;          // GCArenaCheckLog=3: phase timestamps (roots, scan, walk, ranges)
        size_t outerHits;       // hits cleared above the outermost managed frame (diagnostic)

        // Site frame cache: the exit call site, and the entry the walk fills
        // (NULL when the cache is off or already holds this site).
        TADDR scanStart;
        TADDR stackBase;
        TADDR ra;
        TADDR fp;
        ArenaSiteFrame* fill;
        bool topSeen;
        bool filled;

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

    // Every slot the top frame's GC info reports, whatever its value.
    struct ArenaSlotRecord
    {
        TADDR sp;
        TADDR callerSp;
        TADDR stackLo;
        TADDR stackHi;
        uint64_t live[ARENA_FRAME_WORDS / 64];
        bool offStack;      // a slot outside the thread's stack (a register)
    };

    void ArenaRecordSlot(LPVOID hCallback, OBJECTREF* pObject, uint32_t flags)
    {
        LIMITED_METHOD_CONTRACT;
        ArenaSlotRecord* rec = (ArenaSlotRecord*)hCallback;
        TADDR a = (TADDR)pObject;
        if ((a < rec->stackLo) || (a >= rec->stackHi))
        {
            rec->offStack = true;
            return;
        }
        if ((a >= rec->sp) && (a < rec->callerSp))
        {
            // A slot not aligned to a word marks both words it touches.
            size_t first = (a - rec->sp) / sizeof(TADDR);
            size_t last = (a + sizeof(TADDR) - 1 - rec->sp) / sizeof(TADDR);
            for (size_t w = first; (w <= last) && (w < ARENA_FRAME_WORDS); w++)
            {
                rec->live[w / 64] |= (uint64_t)1 << (w % 64);
            }
        }
    }

    // The walk is at the first managed frame: fill the site's cache entry if
    // the frame qualifies (see the top of the file). Called before the frame
    // is reported; reads only.
    void FillSiteFrame(CrawlFrame* pCF, ArenaCheck* check)
    {
        CONTRACTL
        {
            NOTHROW;
            GC_NOTRIGGER;
            MODE_COOPERATIVE;
        }
        CONTRACTL_END;

        PREGDISPLAY pRD = pCF->GetRegisterSet();
        TADDR sp = GetRegdisplaySP(pRD);
        if ((sp != check->scanStart) || ((TADDR)GetControlPC(pRD) != check->ra))
        {
            return;
        }
        if (pCF->IsFunclet() || !pCF->ShouldCrawlframeReportGCReferences() ||
            pCF->ShouldParentToFuncletUseUnwindTargetLocationForGCReporting())
        {
            return;
        }
        MethodDesc* pMD = pCF->GetFunction();
        if ((pMD == NULL) || pMD->IsDynamicMethod() || pMD->GetLoaderAllocator()->IsCollectible() ||
            ExecutionManager::IsCollectibleMethod(pCF->GetMethodToken()))
        {
            return;
        }
        TADDR callerSp = pCF->GetCallerSp();
        if ((callerSp <= sp) || (((callerSp - sp) % sizeof(TADDR)) != 0) || (callerSp > check->stackBase))
        {
            return;
        }

        ArenaSlotRecord rec;
        rec.sp = sp;
        rec.callerSp = callerSp;
        rec.stackLo = check->scanStart;
        rec.stackHi = check->stackBase;
        memset(rec.live, 0, sizeof(rec.live));
        rec.offStack = false;

        // Where this frame saved the caller's callee-saved registers: all of
        // them must be in the frame, and they are never dead.
        T_KNONVOLATILE_CONTEXT_POINTERS* saved = pCF->GetCallerContextPointers();
        // Every callee-saved integer register of this target, from the one
        // list the stack walker itself uses (vm/stackwalk.cpp): Fp, Lr and
        // X19-X28 on arm64, R12-R15, Rbx and Rbp on SysV x64.
        PDWORD64 slots[] =
        {
#define CALLEE_SAVED_REGISTER(regname) saved->regname,
            ENUM_CALLEE_SAVED_REGISTERS()
#undef CALLEE_SAVED_REGISTER
        };
        for (PDWORD64 slot : slots)
        {
            TADDR a = (TADDR)slot;
            if ((a < sp) || (a >= callerSp))
            {
                return;
            }
            ArenaRecordSlot(&rec, (OBJECTREF*)slot, 0);
        }

        pCF->GetCodeManager()->EnumGcRefs(pRD, pCF->GetCodeInfo(), pCF->GetCodeManagerFlags() | GcRootScan,
            &ArenaRecordSlot, &rec, NO_OVERRIDE_OFFSET);
        if (rec.offStack)
        {
            return;
        }

        size_t words = min((size_t)((callerSp - sp) / sizeof(TADDR)), ARENA_FRAME_WORDS);
        ArenaSiteFrame* e = check->fill;
        e->ra = 0;
#if ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE
        e->hasFP = (pCF->GetCodeInfo()->HasFrameRegister() != FALSE);
#else
        // No cache on this target, and EECodeInfo::HasFrameRegister is
        // x64-only. Nothing reads this entry (SiteCacheEnabled is false).
        e->hasFP = false;
#endif // ARENA_CLOSE_CHECK_SHORTCUT_SITE_CACHE
        e->fpDelta = check->fp - sp;
        e->words = (uint32_t)words;
        for (size_t i = 0; i < ARENA_FRAME_WORDS / 64; i++)
        {
            size_t inFrame = (words >= (i + 1) * 64) ? 64 : ((words > i * 64) ? (words - i * 64) : 0);
            uint64_t mask = (inFrame == 64) ? ~(uint64_t)0 : (((uint64_t)1 << inFrame) - 1);
            e->dead[i] = ~rec.live[i] & mask;
        }
        e->ra = check->ra;
        check->filled = true;
    }

    // True when every hit lies on a word the site's entry knows is dead.
    bool SiteFrameClears(const ArenaSiteFrame* e, const TADDR* hits, size_t hitCount, TADDR scanStart)
    {
        LIMITED_METHOD_CONTRACT;
        for (size_t i = 0; i < hitCount; i++)
        {
            size_t w = (hits[i] - scanStart) / sizeof(TADDR);
            if ((w >= e->words) || ((e->dead[w / 64] & ((uint64_t)1 << (w % 64))) == 0))
            {
                return false;
            }
        }
        return true;
    }

    StackWalkAction ArenaCheckCrawl(CrawlFrame* pCF, VOID* pData)
    {
        WRAPPER_NO_CONTRACT;
        ArenaCheck* check = (ArenaCheck*)pData;

        if (pCF->IsFrameless() && !check->topSeen)
        {
            check->topSeen = true;
            if (check->fill != NULL)
            {
                FillSiteFrame(pCF, check);
            }
        }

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
            bool callerHolds = false;
#define CALLEE_SAVED_REGISTER(regname) callerHolds |= check->InScope((uint8_t*)caller->regname);
            ENUM_CALLEE_SAVED_REGISTERS()
#undef CALLEE_SAVED_REGISTER
            if (!callerHolds)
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
    // check with the stack depth and the time of each phase; 4 instead prints
    // each site frame cache fill (ARENA SITE FILL: the site's method and
    // offset, frame words, dead-word bitmap). Inert (a load and a branch per
    // checked close) when unset.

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

    // The conservative scan of [p, end): stores the address of every word in
    // the scope in hits (ascending) and returns their number, or
    // ARENA_MAX_HITS + 1 when there are more. A word passes the cheap range
    // test (lo <= word <= lo + span, one unsigned compare) before InScope.
    FORCEINLINE size_t ScanWords(const ArenaCheck* check, TADDR* p, TADDR* end, TADDR* hits, size_t hitCount)
    {
        LIMITED_METHOD_CONTRACT;
        TADDR lo = (TADDR)check->lo;
        size_t span = check->span;
        for (; p < end; p++)
        {
            if (((size_t)(*p - lo) <= span) && check->InScope((uint8_t*)*p))
            {
                if (hitCount == ARENA_MAX_HITS)
                {
                    return ARENA_MAX_HITS + 1;
                }
                hits[hitCount++] = (TADDR)p;
            }
        }
        return hitCount;
    }

    // Four words per step with one branch: most words are far outside
    // [lo, lo + span], and the scan is most of a check without hits.
    size_t ScanStack(const ArenaCheck* check, TADDR* p, TADDR* end, TADDR* hits)
    {
        LIMITED_METHOD_CONTRACT;
        TADDR lo = (TADDR)check->lo;
        size_t span = check->span;
        size_t hitCount = 0;
        while (end - p >= 4)
        {
            size_t d = min(min(p[0] - lo, p[1] - lo), min(p[2] - lo, p[3] - lo));
            if (d <= span)
            {
                hitCount = ScanWords(check, p, p + 4, hits, hitCount);
                if (hitCount > ARENA_MAX_HITS)
                {
                    return hitCount;
                }
            }
            p += 4;
        }
        return ScanWords(check, p, end, hits, hitCount);
    }

    // Sixteen words per step: (word - lo) is compared with span as signed
    // after flipping the sign bit of both (AVX2 has no unsigned 64-bit
    // compare), so a lane is all ones when its word is outside the range.
#if defined(TARGET_AMD64)
    __attribute__((target("avx2")))
    size_t ScanStackAvx2(const ArenaCheck* check, TADDR* p, TADDR* end, TADDR* hits)
    {
        LIMITED_METHOD_CONTRACT;
        const __m256i bias = _mm256_set1_epi64x((long long)0x8000000000000000ull);
        const __m256i lo = _mm256_set1_epi64x((long long)(TADDR)check->lo);
        const __m256i limit = _mm256_xor_si256(_mm256_set1_epi64x((long long)check->span), bias);
        const __m256i ones = _mm256_set1_epi64x(-1);
        size_t hitCount = 0;
        while (end - p >= 16)
        {
            __m256i a = _mm256_xor_si256(_mm256_sub_epi64(_mm256_loadu_si256((const __m256i*)(p + 0)), lo), bias);
            __m256i b = _mm256_xor_si256(_mm256_sub_epi64(_mm256_loadu_si256((const __m256i*)(p + 4)), lo), bias);
            __m256i c = _mm256_xor_si256(_mm256_sub_epi64(_mm256_loadu_si256((const __m256i*)(p + 8)), lo), bias);
            __m256i d = _mm256_xor_si256(_mm256_sub_epi64(_mm256_loadu_si256((const __m256i*)(p + 12)), lo), bias);
            __m256i outside = _mm256_and_si256(
                _mm256_and_si256(_mm256_cmpgt_epi64(a, limit), _mm256_cmpgt_epi64(b, limit)),
                _mm256_and_si256(_mm256_cmpgt_epi64(c, limit), _mm256_cmpgt_epi64(d, limit)));
            if (!_mm256_testc_si256(outside, ones))
            {
                hitCount = ScanWords(check, p, p + 16, hits, hitCount);
                if (hitCount > ARENA_MAX_HITS)
                {
                    return hitCount;
                }
            }
            p += 16;
        }
        return ScanWords(check, p, end, hits, hitCount);
    }
#endif // TARGET_AMD64

    // The widest scan this target has. NEON is optional and not built yet
    // (docs/design/arena-arm64-port.md); the four-word loop is portable.
    size_t ScanStackFast(const ArenaCheck* check, TADDR* p, TADDR* end, TADDR* hits)
    {
        LIMITED_METHOD_CONTRACT;
#if defined(TARGET_AMD64)
        if (UseAvx2())
        {
            return ScanStackAvx2(check, p, end, hits);
        }
#endif // TARGET_AMD64
        return ScanStack(check, p, end, hits);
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
        TADDR hits[ARENA_MAX_HITS];
        size_t hitCount = ScanStackFast(check, (TADDR*)ALIGN_UP(scanStart, sizeof(TADDR)), (TADDR*)stackBase, hits);
        if (check->prof != NULL)
        {
            check->prof[1] = minipal_hires_ticks();
        }
        if (hitCount == 0)
        {
            return 0;
        }
        if (hitCount > ARENA_MAX_HITS)
        {
            return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
        }

        // Site frame cache: every hit on a word known dead at this site.
        if (SiteCacheEnabled())
        {
            ArenaSiteFrame* e = SiteFrameSlot(check->ra);
            if ((e->ra == check->ra) && (!e->hasFP || (e->fpDelta == check->fp - scanStart)))
            {
                if (SiteFrameClears(e, hits, hitCount, scanStart))
                {
                    return GC_ARENA_CLOSE_STACK_HIT | GC_ARENA_CLOSE_STACK_CLEARED | GC_ARENA_CLOSE_SITE_CACHED;
                }
            }
            else
            {
                check->fill = e;
            }
        }

        // 3. Precise walk up to the frame that holds the highest hit.
        check->hits = hits;
        check->hitCount = hitCount;
        check->nextHit = 0;
        check->uncovered = false;
        check->outerCallerSp = 0;
        check->topSeen = false;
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
            check.scanStart = scanStart;
            check.stackBase = stackBase;
            check.ra = pICF->m_pCallerReturnAddress;
            check.fp = pICF->m_pCalleeSavedFP;
            check.fill = NULL;
            check.topSeen = false;
            check.filled = false;
            int64_t prof[4] = { 0, 0, 0, 0 };
            int logLevel = LogLevel();
            check.prof = (logLevel == 3) ? prof : NULL;
            if (logLevel == 3)
            {
                prof[3] = minipal_hires_ticks();
            }

            flags = RunCheck(pThread, &check, scanStart, stackBase);
            if (check.filled)
            {
                flags |= GC_ARENA_CLOSE_SITE_FILLED;
            }
            if ((logLevel == 4) && check.filled)
            {
                ENABLE_FORBID_GC_LOADER_USE_IN_THIS_SCOPE();
                ArenaSiteFrame* e = SiteFrameSlot(check.ra);
                EECodeInfo codeInfo((PCODE)check.ra);
                MethodDesc* pMD = codeInfo.IsValid() ? codeInfo.GetMethodDesc() : NULL;
                fprintf(stderr, "ARENA SITE FILL tid=%u ra=%p method=%s code=%p+0x%x words=%u fp=%d fpDelta=0x%zx dead=%016llx%016llx\n",
                    (unsigned)pThread->GetOSThreadId(), (void*)check.ra, (pMD != NULL) ? pMD->GetName() : "?",
                    codeInfo.IsValid() ? (void*)codeInfo.GetStartAddress() : NULL,
                    codeInfo.IsValid() ? (unsigned)codeInfo.GetRelOffset() : 0u, e->words, e->hasFP ? 1 : 0,
                    (size_t)e->fpDelta, (unsigned long long)e->dead[1], (unsigned long long)e->dead[0]);
                fflush(stderr);
            }

            if (logLevel == 3)
            {
                int64_t now = minipal_hires_ticks();
                int64_t freq = minipal_hires_tick_frequency();
                auto ns = [freq](int64_t t) { return (long long)(t * 1000000000 / freq); };
                fprintf(stderr, "ARENA PROF depth=%zu flags=0x%x ranges=%lld roots=%lld scan=%lld walk=%lld total=%lld\n",
                    (size_t)(stackBase - scanStart), flags, ns(prof[3] - start), ns(prof[0] - prof[3]),
                    (prof[1] != 0) ? ns(prof[1] - prof[0]) : -1LL, (prof[2] != 0) ? ns(prof[2] - prof[1]) : -1LL, ns(now - start));
            }
            else if (((flags & GC_ARENA_CLOSE_STACK_HIT) != 0) && (logLevel <= 2) && (logLevel >= (((flags & GC_ARENA_CLOSE_FOLD) != 0) ? 1 : 2)))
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

// ---------------------------------------------------------------------------
// Auto-scope stress mode (DOTNET_GCArenaAutoScope=N, needs safe reset). Every
// managed thread that allocates runs inside arena scopes it never asked for,
// so code that has never heard of scopes exercises safe reset:
//   - Opened by AutoScopeOnAlloc, called from Alloc (gchelpers.cpp) for every
//     allocation that reaches the allocation slow path (the JIT helpers'
//     fallback RhpGcAlloc and every allocation made by the runtime itself),
//     when the thread has no scope open.
//   - Closed there, and reopened at once, on the N-th such allocation after
//     the open; closed before an explicit scope is entered (the explicit
//     scope then behaves as today; no auto scope opens inside it); closed at
//     thread exit (Thread::CooperativeCleanup).
// Every close is decided as a normal close: the GC folds a scope with a
// recorded escape (escape record), and otherwise resets it only when no root
// of the closing thread refers into it. The roots are found exactly, with no
// conservative scan and no cache: the roots outside the stack frames (step 1
// of RunCheck) and then a precise walk of every frame of the thread with the
// GC's own stack crawl callback, from the thread's top Frame, as
// ScanStackRoots does in a GC. Alloc is a GC-safe point (GC_TRIGGERS; a GC
// can start inside it, and GCStress forces one at the same line), so what the
// walk reports there is everything a GC would report: the managed caller's
// callee-saved registers are reported through the transition Frame the
// allocation helper pushed (RhpGcAlloc's DynamicHelperFrame over the
// TransitionBlock that saved them), no GC reference is live in a
// caller-saved register across a helper call, and native runtime frames
// protect their references with GCFrames (step 1). A slot no GC would report
// is dead, by the argument of the explicit close check. At the explicit
// enter and at thread exit the top Frame is the QCall's InlinedCallFrame or
// none, which a GC walks the same way.

namespace
{
    struct ArenaAuto
    {
        uint32_t allocs;    // slow-path allocations since the open
        bool open;          // this thread's auto scope is open
        bool busy;          // re-entrancy guard
    };

    PLATFORM_THREAD_LOCAL ArenaAuto t_arenaAuto;

    StackWalkAction ArenaAutoCrawl(CrawlFrame* pCF, VOID* pData)
    {
        WRAPPER_NO_CONTRACT;
        ArenaCheck* check = (ArenaCheck*)pData;
        GcStackCrawlCallBack(pCF, &check->gcctx);
        return check->hit ? SWA_ABORT : SWA_CONTINUE;
    }

    // GC_ARENA_CLOSE_* flags of an auto close: every root of the thread a GC
    // would report here, none skipped.
    uint32_t AutoCheck(Thread* pThread, uint8_t* const* ranges, size_t count)
    {
        CONTRACTL
        {
            NOTHROW;
            GC_NOTRIGGER;
            MODE_COOPERATIVE;
        }
        CONTRACTL_END;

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
        check.prof = NULL;

        // As ScanStackRoots: the stack limit is the top Frame, or the call-site
        // SP of an InlinedCallFrame with an active call.
        Frame* pTopFrame = pThread->GetFrame();
        TADDR topStack = (TADDR)pTopFrame;
        if (InlinedCallFrame::FrameHasActiveCall(pTopFrame))
        {
            topStack = (TADDR)((InlinedCallFrame*)pTopFrame)->GetCallSiteSP();
        }
        check.sc.thread_under_crawl = pThread;
        check.sc.stack_limit = topStack;
        check.sc.promotion = TRUE;
        check.sc._unused1 = &check;
        if (ArenaCloseCheckScanThreadRoots(pThread, &ArenaCheckPromote, &check.sc) || check.hit)
        {
            return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_ROOT_HIT;
        }

        check.gcctx.f = &ArenaCheckPromote;
        check.gcctx.sc = &check.sc;
        check.gcctx.cf = NULL;
        check.gcctx.pScannedSlots = NULL;
        {
            ENABLE_FORBID_GC_LOADER_USE_IN_THIS_SCOPE();
            pThread->StackWalkFrames(&ArenaAutoCrawl, &check,
                ALLOW_ASYNC_STACK_WALK | ALLOW_INVALID_OBJECTS | GC_FUNCLET_REFERENCE_REPORTING | GC_ROOT_SCAN);
        }
        delete check.gcctx.pScannedSlots;
        return check.hit ? (GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT) : 0;
    }

    void AutoClose(gc_alloc_context* acontext)
    {
        CONTRACTL
        {
            NOTHROW;
            GC_TRIGGERS;
            MODE_COOPERATIVE;
        }
        CONTRACTL_END;

        IGCHeap* pHeap = GCHeapUtilities::GetGCHeap();
        int64_t start = minipal_hires_ticks();
        uint32_t flags = GC_ARENA_CLOSE_AUTO;
        uint8_t* ranges[2 * ARENA_MAX_RANGES];
        size_t count = pHeap->GetArenaScopeRanges(acontext, ranges, ARENA_MAX_RANGES);
        if (count > ARENA_MAX_RANGES)
        {
            flags |= GC_ARENA_CLOSE_FOLD;
        }
        else if (count != 0)
        {
            flags |= AutoCheck(GetThread(), ranges, count);
        }
        // count == 0: nothing to check (no region, or the GC folds anyway:
        // an escape was recorded or safe reset is not covered).
        pHeap->ExitArenaScopeChecked(acontext, flags, (uint64_t)(minipal_hires_ticks() - start));
        t_arenaAuto.open = false;
        t_arenaAuto.allocs = 0;
    }

    // DOTNET_GCArenaAutoScopeLog=<path>: one line appended at process exit
    // with the auto-scope counters (60 to 63).
    char s_autoLogPath[512];

    void AutoLogAtExit()
    {
        LIMITED_METHOD_CONTRACT;
        IGCHeap* pHeap = GCHeapUtilities::GetGCHeap();
        FILE* f = fopen(s_autoLogPath, "a");
        if (f == NULL)
        {
            return;
        }
        fprintf(f, "pid=%u opened=%lld reset=%lld folded=%lld empty=%lld\n", (unsigned)getpid(),
            (long long)pHeap->GetArenaCounter(NULL, 60), (long long)pHeap->GetArenaCounter(NULL, 61),
            (long long)pHeap->GetArenaCounter(NULL, 62), (long long)pHeap->GetArenaCounter(NULL, 63));
        fclose(f);
    }
}

int ArenaCloseCheck::QueryAutoScope(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
    static const CLRConfig::ConfigDWORDInfo info = { W("GCArenaAutoScope"), 0, CLRConfig::LookupOptions::Default };
    int every = (int)CLRConfig::GetConfigValue(info);
    if ((every < 0) || !IsEnabled(acontext))
    {
        every = 0;
    }
    if ((every > 0) && (InterlockedCompareExchange((LONG*)&s_autoEvery, every, -1) == -1))
    {
        const char* path = getenv("DOTNET_GCArenaAutoScopeLog");
        size_t length = (path != NULL) ? strlen(path) : 0;
        if ((length != 0) && (length < sizeof(s_autoLogPath)))
        {
            memcpy(s_autoLogPath, path, length + 1);
            atexit(&AutoLogAtExit);
        }
    }
    s_autoEvery = every;
    return every;
}

void ArenaCloseCheck::AutoScopeOnAlloc(gc_alloc_context* acontext)
{
    CONTRACTL
    {
        NOTHROW;
        GC_TRIGGERS;
        MODE_COOPERATIVE;
    }
    CONTRACTL_END;

    ArenaAuto* a = &t_arenaAuto;
    if (a->busy)
    {
        return;
    }
    a->busy = true;
    IGCHeap* pHeap = GCHeapUtilities::GetGCHeap();
    bool openOnContext = (pHeap->GetArenaCounter(acontext, 0) != 0);
    if (a->open && !openOnContext)
    {
        // Closed behind our back (cannot happen today: an explicit exit only
        // follows an explicit enter, which closes the auto scope first).
        a->open = false;
    }
    if (a->open)
    {
        if (++a->allocs >= (uint32_t)s_autoEvery)
        {
            AutoClose(acontext);
            openOnContext = false;
        }
    }
    // An explicit scope is open: today's behaviour.
    if (!a->open && !openOnContext && pHeap->EnterArenaScopeAuto(acontext))
    {
        a->open = true;
        a->allocs = 0;
    }
    a->busy = false;
}

void ArenaCloseCheck::AutoScopeClose(gc_alloc_context* acontext)
{
    CONTRACTL
    {
        NOTHROW;
        GC_TRIGGERS;
        MODE_COOPERATIVE;
    }
    CONTRACTL_END;

    ArenaAuto* a = &t_arenaAuto;
    if (!a->open || a->busy)
    {
        return;
    }
    a->busy = true;
    if (GCHeapUtilities::GetGCHeap()->GetArenaCounter(acontext, 0) != 0)
    {
        AutoClose(acontext);
    }
    a->open = false;
    a->allocs = 0;
    a->busy = false;
}

#else // FEATURE_ARENA_CLOSE_CHECK

bool ArenaCloseCheck::CheckAndExit(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
    return false;
}

int ArenaCloseCheck::QueryAutoScope(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
    s_autoEvery = 0;
    return 0;
}

void ArenaCloseCheck::AutoScopeOnAlloc(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
}

void ArenaCloseCheck::AutoScopeClose(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
}

#endif // FEATURE_ARENA_CLOSE_CHECK
