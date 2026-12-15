// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope prototype (GCArenaScopes): the close check.
//
// A closing scope's region may be reset and reused by the thread's next
// scope, so any reference to one of its objects that survives the close
// dangles. Every close first checks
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
// The argument needs the runtime to report this thread's stack roots
// precisely, and to keep them all on the native stack. Where it does not:
//   - gcConservative (every stack word a pinned interior root, native frames
//     included): the GC never turns scopes on (GCToEEInterface::
//     GetBooleanConfigValue, vm/gcenv.ee.cpp), so no close is ever checked.
//   - an interpreter frame on the thread (its locals live on the
//     interpreter's own stack and are reported as pinned interior slots):
//     the close folds without a scan (HasInterpreterFrame).
//
// No GC can start between the check and the close: the thread stays in
// cooperative mode from the check through the GC's close call and reaches no
// GC-safe point (everything here is GC_NOTRIGGER and the loader is forbidden
// as in a GC's stack scan). The GC's close may wait for its allocation lock in
// preemptive mode, letting another thread's GC run, but this thread's frames
// and roots cannot change while it waits, so the outcome still holds; a GC
// that folds the scope meanwhile makes it moot.
//
// The check runs on every close that can reset. A thread whose scopes mostly
// fold stops opening them for a while (the GC's wrong-hint bound,
// gc_heap::arena_note_close), which also bounds what the check costs there.
//
#include "common.h"
#include "arenaclosecheck.h"
#include "gcheaputilities.h"
#include "frames.h"
#include "stackwalk.h"
#include "eetwain.h"
// The check is built on x64 Linux and on arm64 Unix. Its one target-specific
// premise is the same on both: a method with an inlined P/Invoke saves every
// integer callee-saved register in its own prolog and has a frame pointer
// (jit/codegencommon.cpp, compMethodRequiresPInvokeFrame: x19-x28 on arm64),
// so the scan may start at the exit call's call-site SP.
#if (defined(TARGET_AMD64) && defined(TARGET_LINUX)) || (defined(TARGET_ARM64) && defined(TARGET_UNIX))
#define FEATURE_ARENA_CLOSE_CHECK
#endif

#if defined(TARGET_AMD64) && defined(TARGET_LINUX)
#include <minipal/cpufeatures.h>
#include <immintrin.h>
#elif defined(TARGET_ARM64)
#include <arm_neon.h>
#endif

int ArenaCloseCheck::s_enabled = -1;

int ArenaCloseCheck::QueryEnabled(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;

    int state = 0;
#if defined(FEATURE_ARENA_CLOSE_CHECK)
    if (GCHeapUtilities::GetGCHeap()->GetArenaCounter(acontext, GC_ARENA_SCOPES_ENABLED) != 0)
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
#if defined(TARGET_AMD64)
            if (!check->InScope((uint8_t*)caller->Rbx) && !check->InScope((uint8_t*)caller->Rbp) &&
                !check->InScope((uint8_t*)caller->R12) && !check->InScope((uint8_t*)caller->R13) &&
                !check->InScope((uint8_t*)caller->R14) && !check->InScope((uint8_t*)caller->R15))
            {
                return SWA_ABORT;
            }
#else
            // Every callee-saved integer register of this target, from the
            // list the stack walker itself uses: X19-X28, Fp and Lr on arm64.
            bool callerHolds = false;
#define CALLEE_SAVED_REGISTER(regname) callerHolds |= check->InScope((uint8_t*)caller->regname);
            ENUM_CALLEE_SAVED_REGISTERS()
#undef CALLEE_SAVED_REGISTER
            if (!callerHolds)
            {
                return SWA_ABORT;
            }
#endif // TARGET_AMD64
        }
        return SWA_CONTINUE;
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

#if !defined(TARGET_ARM64)
    // Four words per step with one branch: most words are far outside
    // [lo, lo + span], and the scan is most of a check without hits.
    // Measured: with a plain loop over ScanWords a resetting 1 KB scope closes 37 to 45 % slower (STRIP-NOTES (v)).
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
#endif // !TARGET_ARM64

#if defined(TARGET_AMD64)
    // -1 unknown, 0 no AVX2, 1 AVX2 (the CPU has it and the OS saves its
    // state). Asked once: the query runs CPUID, which is slow and traps to
    // the hypervisor in a virtual machine.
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

    // The same scan, eight words per step, where the CPU has AVX2 (ScanStack
    // is the path everywhere else). The test of a word is the scalar one,
    // word - lo <= span as unsigned: AVX2 has no unsigned 64-bit compare, so
    // the sign bit of both sides is flipped and they are compared as signed; a
    // lane is all ones when its word is outside the range. A step with a word
    // inside goes through ScanWords, as in ScanStack, so the hits and their
    // order are the same. Measured against the four-word loop, K closes a
    // second of a resetting 1 KB scope: STRIP-NOTES (w).
    __attribute__((target("avx2")))
    size_t ScanStackAvx2(const ArenaCheck* check, TADDR* p, TADDR* end, TADDR* hits)
    {
        LIMITED_METHOD_CONTRACT;
        const __m256i bias = _mm256_set1_epi64x((long long)0x8000000000000000ull);
        const __m256i lo = _mm256_set1_epi64x((long long)(TADDR)check->lo);
        const __m256i limit = _mm256_xor_si256(_mm256_set1_epi64x((long long)check->span), bias);
        const __m256i ones = _mm256_set1_epi64x(-1);
        size_t hitCount = 0;
        while (end - p >= 8)
        {
            __m256i a = _mm256_xor_si256(_mm256_sub_epi64(_mm256_loadu_si256((const __m256i*)(p + 0)), lo), bias);
            __m256i b = _mm256_xor_si256(_mm256_sub_epi64(_mm256_loadu_si256((const __m256i*)(p + 4)), lo), bias);
            __m256i outside = _mm256_and_si256(_mm256_cmpgt_epi64(a, limit), _mm256_cmpgt_epi64(b, limit));
            if (!_mm256_testc_si256(outside, ones))
            {
                hitCount = ScanWords(check, p, p + 8, hits, hitCount);
                if (hitCount > ARENA_MAX_HITS)
                {
                    return hitCount;
                }
            }
            p += 8;
        }
        return ScanWords(check, p, end, hits, hitCount);
    }
#elif defined(TARGET_ARM64)
    // The same scan, eight words per step, with NEON (part of every arm64
    // CPU, so no feature test). Each lane is word - lo, compared unsigned
    // against span; a lane is all ones when its word is outside the range.
    // A step with a word inside goes through ScanWords, as in ScanStack, so
    // the hits and their order are the same. Without it clang vectorizes
    // ScanStack's four-word step and reduces the min across lanes on every
    // step.
    size_t ScanStackNeon(const ArenaCheck* check, TADDR* p, TADDR* end, TADDR* hits)
    {
        LIMITED_METHOD_CONTRACT;
        const uint64x2_t lo = vdupq_n_u64((uint64_t)(TADDR)check->lo);
        const uint64x2_t span = vdupq_n_u64((uint64_t)check->span);
        size_t hitCount = 0;
        while (end - p >= 8)
        {
            const uint64_t* q = (const uint64_t*)p;
            uint64x2_t a = vcgtq_u64(vsubq_u64(vld1q_u64(q + 0), lo), span);
            uint64x2_t b = vcgtq_u64(vsubq_u64(vld1q_u64(q + 2), lo), span);
            uint64x2_t c = vcgtq_u64(vsubq_u64(vld1q_u64(q + 4), lo), span);
            uint64x2_t d = vcgtq_u64(vsubq_u64(vld1q_u64(q + 6), lo), span);
            uint64x2_t outside = vandq_u64(vandq_u64(a, b), vandq_u64(c, d));
            if (vminvq_u32(vreinterpretq_u32_u64(outside)) != 0xFFFFFFFFu)
            {
                hitCount = ScanWords(check, p, p + 8, hits, hitCount);
                if (hitCount > ARENA_MAX_HITS)
                {
                    return hitCount;
                }
            }
            p += 8;
        }
        return ScanWords(check, p, end, hits, hitCount);
    }
#endif // TARGET_AMD64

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
        TADDR* scanFrom = (TADDR*)ALIGN_UP(scanStart, sizeof(TADDR));
#if defined(TARGET_AMD64)
        size_t hitCount = UseAvx2()
            ? ScanStackAvx2(check, scanFrom, (TADDR*)stackBase, hits)
            : ScanStack(check, scanFrom, (TADDR*)stackBase, hits);
#elif defined(TARGET_ARM64)
        size_t hitCount = ScanStackNeon(check, scanFrom, (TADDR*)stackBase, hits);
#else
        size_t hitCount = ScanStack(check, scanFrom, (TADDR*)stackBase, hits);
#endif // TARGET_AMD64
        if (hitCount == 0)
        {
            return 0;
        }
        if (hitCount > ARENA_MAX_HITS)
        {
            return GC_ARENA_CLOSE_FOLD | GC_ARENA_CLOSE_STACK_HIT;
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
        }
        return GC_ARENA_CLOSE_STACK_HIT | GC_ARENA_CLOSE_STACK_CLEARED;
    }

    // True when the thread has an interpreter frame. The check assumes every
    // root of the thread's frames lies on its native stack, scanned in step
    // 2, and is reported precisely. An interpreted method keeps its locals and
    // operands on the interpreter's own stack (InterpThreadContext, separate
    // memory the scan never reads), and the GC reports each of them as a
    // pinned interior slot over a widened live range (interpreter/compiler.cpp,
    // InterpGcSlotAllocator). A scope reference held only there gives the
    // scan no hit, so the check would reset a scope the stock GC keeps alive
    // and in place. Every interpreted activation runs under an
    // InterpreterFrame on the thread's Frame chain (prestub.cpp,
    // ExecuteInterpretedMethodBody; interpexec.cpp; eetwain.cpp), and a thread
    // that never entered the interpreter has no InterpThreadContext. Builds
    // without FEATURE_INTERPRETER cannot run interpreted code. A plain runtime
    // test, not an assertion: present in every build that can interpret.
    bool HasInterpreterFrame(Thread* pThread)
    {
        LIMITED_METHOD_CONTRACT;
#ifdef FEATURE_INTERPRETER
        if (pThread->GetInterpThreadContext() == NULL)
        {
            return false;
        }
        for (Frame* pFrame = pThread->GetFrame(); pFrame != FRAME_TOP; pFrame = pFrame->PtrNextFrame())
        {
            if (pFrame->GetFrameIdentifier() == FrameIdentifier::InterpreterFrame)
            {
                return true;
            }
        }
#endif // FEATURE_INTERPRETER
        return false;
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
    else if (HasInterpreterFrame(pThread))
    {
        // Roots the scan cannot see (see HasInterpreterFrame).
        flags = GC_ARENA_CLOSE_FOLD;
    }
    else
    {
        InlinedCallFrame* pICF = (InlinedCallFrame*)pFrame;
        TADDR scanStart = (TADDR)pICF->GetCallSiteSP();
        TADDR stackBase = (TADDR)pThread->GetCachedStackBase();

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
    }

    pHeap->ExitArenaScopeChecked(acontext, flags);
    return true;
}

#else // FEATURE_ARENA_CLOSE_CHECK

bool ArenaCloseCheck::CheckAndExit(gc_alloc_context* acontext)
{
    LIMITED_METHOD_CONTRACT;
    return false;
}

#endif // FEATURE_ARENA_CLOSE_CHECK
