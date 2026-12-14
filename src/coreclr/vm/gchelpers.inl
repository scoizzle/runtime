// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/*
* GCHELPERS.INL
*
* GC Allocation and Write Barrier Helpers
*
*
*/

#ifndef _GCHELPERS_INL_
#define _GCHELPERS_INL_

//========================================================================
//
//      WRITE BARRIER HELPERS
//
//========================================================================

#if defined(HOST_64BIT)
    static const int card_byte_shift        = 11;
    static const int card_bundle_byte_shift = 21;
#else
    static const int card_byte_shift        = 10;

    #ifdef FEATURE_MANUALLY_MANAGED_CARD_BUNDLES
        #error Manually managed card bundles are currently only implemented for AMD64.
    #endif
#endif

#ifdef FEATURE_ARENA_ESCAPE_HOOKS
// Records an escape when ref is in an arena region and dst is not in that
// region (escapeValue is the GC_ARENA_ESC_* value naming the path). Returns
// true for such a store, whose slot then needs a card whatever generation the
// destination is in: an arena reads as gen2 to the ordinary card logic, and the
// scope's objects become gen0 when it is folded.
FORCEINLINE bool ArenaNoteStore(void* dst, Object* ref, uint8_t escapeValue, uint32_t tracePath)
{
    uint8_t* table = VolatileLoadWithoutBarrier(&g_arena_escape_table);
    if (table == nullptr)
    {
        return false;
    }

    BYTE* o = (BYTE*)ref;
    if ((o < g_lowest_address) || (o >= g_highest_address))
    {
        return false;
    }

    volatile uint8_t* escapeByte = table + ((size_t)o >> g_region_shr);
    // Acquire: seeing a folded region's cleared byte must order the caller's
    // later region-generation read after it (same reason as the barrier's
    // ldarb; see docs/design/arena-arm64-port.md).
    uint8_t value = VolatileLoad(escapeByte);
    if ((value == GC_ARENA_ESC_NONE) || ((((size_t)dst ^ (size_t)o) >> g_region_shr) == 0))
    {
        return false;
    }

    if (value == GC_ARENA_ESC_CLEAN)
    {
        // Release store: see the port doc (weak ordering of the escape byte).
        VolatileStore(const_cast<uint8_t*>(escapeByte), escapeValue);
    }
    if (g_arena_escape_trace != 0)
    {
        ArenaEscapeTraceRecord((Object**)dst, ref, __builtin_return_address(0), value | (tracePath << 8));
    }
    return true;
}
#endif // FEATURE_ARENA_ESCAPE_HOOKS

FORCEINLINE void InlinedSetCardsAfterBulkCopyHelper(Object **start, size_t len)
{
    // Caller is expected to check whether the writes were even into the heap
    _ASSERTE(len >= sizeof(uintptr_t));
    _ASSERTE(((BYTE*)start >= g_lowest_address) && ((BYTE*)start < g_highest_address));

    // Don't optimize the Generation 0 case if we are checking for write barrier violations
    // since we need to update the shadow heap even in the generation 0 case.
#if defined (WRITE_BARRIER_CHECK) && !defined (SERVER_GC)
    if (g_pConfig->GetHeapVerifyLevel() & EEConfig::HEAPVERIFY_BARRIERCHECK)
    {
        for(unsigned i=0; i < len / sizeof(Object*); i++)
        {
            updateGCShadow(&start[i], start[i]);
        }
    }
#endif //WRITE_BARRIER_CHECK && !SERVER_GC

#ifdef FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
    if (GCHeapUtilities::SoftwareWriteWatchIsEnabled())
    {
        GCHeapUtilities::SoftwareWriteWatchSetDirtyRegion(start, len);
    }
#endif // FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP

    size_t startAddress = (size_t)start;
    size_t endAddress = startAddress + len;
    size_t startingClump = startAddress >> card_byte_shift;
    size_t endingClump = (endAddress + (1 << card_byte_shift) - 1) >> card_byte_shift;

    // calculate the number of clumps to mark (round_up(end) - start)
    size_t clumpCount = endingClump - startingClump;

    // VolatileLoadWithoutBarrier() is used here to prevent fetch of g_card_table from being reordered
    // with g_lowest/highest_address check above. See comment in StompWriteBarrier.
    BYTE* card = (BYTE*)VolatileLoadWithoutBarrier(&g_card_table) + startingClump;

    // Fill the cards. To avoid cache line thrashing we check whether the cards have already been set before
    // writing.
    do
    {
        if (*card != 0xff)
        {
            *card = 0xff;
        }

        card++;
        clumpCount--;
    }
    while (clumpCount != 0);

#ifdef FEATURE_MANUALLY_MANAGED_CARD_BUNDLES
    size_t startBundleByte = startAddress >> card_bundle_byte_shift;
    size_t endBundleByte = (endAddress + (1 << card_bundle_byte_shift) - 1) >> card_bundle_byte_shift;
    size_t bundleByteCount = endBundleByte - startBundleByte;

    uint8_t* pBundleByte = ((uint8_t*)VolatileLoadWithoutBarrier(&g_card_bundle_table)) + startBundleByte;

    do
    {
        if (*pBundleByte != 0xFF)
        {
            *pBundleByte = 0xFF;
        }

        pBundleByte++;
        bundleByteCount--;
    }
    while (bundleByteCount != 0);
#endif

#ifdef FEATURE_ARENA_ESCAPE_HOOKS
    // Every slot's card is set above, so only escapes are left to record. The
    // range may hold the non-reference fields of value types; reading one as a
    // reference can only record a spurious escape (a fold instead of a reset).
    if (VolatileLoadWithoutBarrier(&g_arena_escape_table) != nullptr)
    {
        for (size_t i = 0; i < len / sizeof(Object*); i++)
        {
            ArenaNoteStore(&start[i], VolatileLoadWithoutBarrier(&start[i]), GC_ARENA_ESC_STORE, ARENA_TRACE_PATH_BULK);
        }
    }
#endif // FEATURE_ARENA_ESCAPE_HOOKS
}

#endif // !_GCHELPERS_INL_
