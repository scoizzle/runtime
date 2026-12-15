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
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
        // Arena scope prototype (GCArenaScopes): Bit_Region64 plus arena
        // escape recording. Selected instead of the region barriers when the GC
        // passed an arena escape table.
        WRITE_BARRIER_ARENA_REGIONS64,
#if defined(TARGET_ARM64)
        // arm64: Byte_Region64 plus arena escape recording, for a process
        // whose region barrier uses byte cards (no bitwise card barrier).
        WRITE_BARRIER_ARENA_BYTE_REGIONS64,
#endif // TARGET_ARM64
#endif // FEATURE_ARENA_ESCAPE_BARRIER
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
    bool IsArenaEscapeBarrierInstalled()
    {
#if defined(TARGET_ARM64)
        if (m_currentWriteBarrier == WRITE_BARRIER_ARENA_BYTE_REGIONS64)
        {
            return true;
        }
#endif // TARGET_ARM64
        return m_currentWriteBarrier == WRITE_BARRIER_ARENA_REGIONS64;
    }
    // Zero-cost gating: the current barrier is one of the region barriers the
    // arena flavour replaces, so the arena barrier can be armed at the first
    // Open (not the debug-only or a pre/post/SVR barrier).
    bool IsArenaEscapeBarrierAvailable()
    {
        switch (m_currentWriteBarrier)
        {
            case WRITE_BARRIER_BYTE_REGIONS64:
            case WRITE_BARRIER_BIT_REGIONS64:
#ifdef FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
            case WRITE_BARRIER_WRITE_WATCH_BYTE_REGIONS64:
            case WRITE_BARRIER_WRITE_WATCH_BIT_REGIONS64:
#endif // FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
                return true;
            default:
                return false;
        }
    }
    // Arms the arena barrier: patches the barrier copy in place (already
    // jitted code calls the copy) and its constants. Called with the runtime
    // suspended, or with isRuntimeSuspended false to suspend it here.
    int ArmArenaBarrier(bool isRuntimeSuspended);
#endif // FEATURE_ARENA_ESCAPE_BARRIER

private:
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    // The arena flavour that replaces the stock region barrier of the same
    // card granularity (x64 has only the bitwise one).
    WriteBarrierType GetArenaFlavour(bool bUseBitwiseWriteBarrier);
#endif // FEATURE_ARENA_ESCAPE_BARRIER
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
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    PBYTE   m_pArenaHeapLowImmediate;       // ARENA
    PBYTE   m_pArenaHeapHighImmediate;      // ARENA
    PBYTE   m_pArenaEscapeTableImmediate;   // ARENA
    PBYTE   m_pArenaRegionShrSame;          // ARENA
#endif // FEATURE_ARENA_ESCAPE_BARRIER

#if defined(TARGET_ARM64)
    PBYTE   m_lowestAddress;
    PBYTE   m_highestAddress;
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    PBYTE   m_pArenaEscapeTable;            // ARENA (literal table entry)
#endif // FEATURE_ARENA_ESCAPE_BARRIER
#if defined(WRITE_BARRIER_CHECK)
    PBYTE   m_pGCShadow;
    PBYTE   m_pGCShadowEnd;
#endif // WRITE_BARRIER_CHECK
#endif // TARGET_AMD64

};

extern WriteBarrierManager g_WriteBarrierManager;

#endif // TARGET_AMD64 || TARGET_ARM64

#endif // WRITEBARRIERMANAGER_H
