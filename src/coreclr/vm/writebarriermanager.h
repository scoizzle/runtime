// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// ===========================================================================
// File: writebarriermanager.h
// ===========================================================================


#ifndef WRITEBARRIERMANAGER_H
#define WRITEBARRIERMANAGER_H

#if defined(TARGET_AMD64) || defined(TARGET_ARM64)


#if defined(TARGET_AMD64)
// Write barrier variables are inlined into the assembly code
#define WRITE_BARRIER_VARS_INLINE
// Else: Write barrier variables are in a table separate to the asm code
#endif

class WriteBarrierManager
{
public:
    enum WriteBarrierType
    {
        WRITE_BARRIER_UNINITIALIZED,
        WRITE_BARRIER_PREGROW64,
        WRITE_BARRIER_POSTGROW64,
#ifdef FEATURE_SVR_GC
        WRITE_BARRIER_SVR64,
#endif // FEATURE_SVR_GC
        WRITE_BARRIER_BYTE_REGIONS64,
        WRITE_BARRIER_BIT_REGIONS64,
#ifdef FEATURE_ARENA_ESCAPE_BARRIER_JIT
        // Arena scope prototype (GCArenaSafeReset): Bit_Region64 plus arena
        // escape recording. Selected instead of the region barriers when the GC
        // passed an arena escape table.
        WRITE_BARRIER_ARENA_REGIONS64,
#endif // FEATURE_ARENA_ESCAPE_BARRIER_JIT
#if defined(FEATURE_ARENA_ESCAPE_BARRIER) && defined(TARGET_ARM64)
        // arm64: the region barrier plus arena escape recording. Never chosen
        // at startup; swapped in at the first scope Open
        // (SwitchToArenaBarrier), so a process that never opens a scope keeps
        // the stock region barrier byte for byte.
        WRITE_BARRIER_ARENA_BYTE_REGIONS64,
        WRITE_BARRIER_ARENA_BIT_REGIONS64,
#endif // FEATURE_ARENA_ESCAPE_BARRIER && TARGET_ARM64
#ifdef FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
        WRITE_BARRIER_WRITE_WATCH_PREGROW64,
        WRITE_BARRIER_WRITE_WATCH_POSTGROW64,
#ifdef FEATURE_SVR_GC
        WRITE_BARRIER_WRITE_WATCH_SVR64,
#endif // FEATURE_SVR_GC
        WRITE_BARRIER_WRITE_WATCH_BYTE_REGIONS64,
        WRITE_BARRIER_WRITE_WATCH_BIT_REGIONS64,
#endif // FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
        WRITE_BARRIER_BUFFER
    };

    WriteBarrierManager();
    void Initialize();

    int UpdateEphemeralBounds(bool isRuntimeSuspended);
    int UpdateWriteWatchAndCardTableLocations(bool isRuntimeSuspended, bool bReqUpperBoundsCheck);

#ifdef FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
    int SwitchToWriteWatchBarrier(bool isRuntimeSuspended);
    int SwitchToNonWriteWatchBarrier(bool isRuntimeSuspended);
#endif // FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
    size_t GetCurrentWriteBarrierSize();
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    // Whether the installed barrier records arena escapes. x64 installs the
    // arena flavour at startup; arm64 swaps it in at the first scope Open.
    bool IsArenaEscapeBarrierInstalled()
    {
#if defined(TARGET_ARM64)
        return (m_currentWriteBarrier == WRITE_BARRIER_ARENA_BYTE_REGIONS64) ||
               (m_currentWriteBarrier == WRITE_BARRIER_ARENA_BIT_REGIONS64);
#else
        return m_currentWriteBarrier == WRITE_BARRIER_ARENA_REGIONS64;
#endif
    }
#if defined(TARGET_ARM64)
    // Swaps the installed region barrier for its arena variant, in place, the
    // way the GC's write barrier stomps do (the runtime must be suspended).
    // Returns false when the installed flavour has no arena variant (a
    // non-region or write-watch barrier is active).
    bool SwitchToArenaBarrier(bool isRuntimeSuspended);
#endif // TARGET_ARM64
#endif // FEATURE_ARENA_ESCAPE_BARRIER

private:
    size_t GetSpecificWriteBarrierSize(WriteBarrierType writeBarrier);
    PCODE  GetCurrentWriteBarrierCode();
    int    ChangeWriteBarrierTo(WriteBarrierType newWriteBarrier, bool isRuntimeSuspended);
    bool   NeedDifferentWriteBarrier(bool bReqUpperBoundsCheck, bool bUseBitwiseWriteBarrier, WriteBarrierType* pNewWriteBarrierType);


#if defined(WRITE_BARRIER_VARS_INLINE)
    PBYTE  CalculatePatchLocation(LPVOID base, LPVOID label, int offset);
    void Validate();
    void UpdatePatchLocations(WriteBarrierType newWriteBarrier);
#endif // WRITE_BARRIER_VARS_INLINE


    WriteBarrierType    m_currentWriteBarrier;

    PBYTE   m_pWriteWatchTableImmediate;    // PREGROW | POSTGROW | SVR | WRITE_WATCH | REGION
    PBYTE   m_pLowerBoundImmediate;         // PREGROW | POSTGROW |     | WRITE_WATCH | REGION
    PBYTE   m_pCardTableImmediate;          // PREGROW | POSTGROW | SVR | WRITE_WATCH | REGION
    PBYTE   m_pCardBundleTableImmediate;    // PREGROW | POSTGROW | SVR | WRITE_WATCH | REGION
    PBYTE   m_pUpperBoundImmediate;         //         | POSTGROW |     | WRITE_WATCH | REGION
    PBYTE   m_pRegionToGenTableImmediate;   //         |          |     | WRITE_WATCH | REGION
    PBYTE   m_pRegionShrDest;               //         |          |     | WRITE_WATCH | REGION
    PBYTE   m_pRegionShrSrc;                //         |          |     | WRITE_WATCH | RETION
#ifdef FEATURE_ARENA_ESCAPE_BARRIER_JIT
    PBYTE   m_pArenaHeapLowImmediate;       // ARENA
    PBYTE   m_pArenaHeapHighImmediate;      // ARENA
    PBYTE   m_pArenaEscapeTableImmediate;   // ARENA
    PBYTE   m_pArenaRegionShrSame;          // ARENA
    PBYTE   m_pArenaEscapeTraceImmediate;   // ARENA (diagnostics, GCArenaEscapeTrace)
#endif // FEATURE_ARENA_ESCAPE_BARRIER_JIT

#if defined(TARGET_ARM64)
#if defined(FEATURE_ARENA_ESCAPE_BARRIER)
    PBYTE   m_pArenaEscapeTable;            // ARENA (arm64 literal table entry)
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    PBYTE   m_lowestAddress;
    PBYTE   m_highestAddress;
#if defined(WRITE_BARRIER_CHECK)
    PBYTE   m_pGCShadow;
    PBYTE   m_pGCShadowEnd;
#endif // WRITE_BARRIER_CHECK
#endif // TARGET_AMD64

};

extern WriteBarrierManager g_WriteBarrierManager;

#endif // TARGET_AMD64 || TARGET_ARM64

#endif // WRITEBARRIERMANAGER_H
