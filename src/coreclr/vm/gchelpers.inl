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

#ifdef FEATURE_ARENA_ESCAPE_BARRIER
// Records an escape when ref is in an arena region and dst is not in that
// region (escapeValue is the GC_ARENA_ESC_* value naming the path). Returns
// true for such a store, whose slot then needs a card whatever generation the
// destination is in: an arena reads as gen2 to the ordinary card logic, and the
// scope's objects become gen0 when it is folded.
FORCEINLINE bool ArenaNoteStore(void* dst, Object* ref, uint8_t escapeValue)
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
    uint8_t value = *escapeByte;
    if ((value == GC_ARENA_ESC_NONE) || ((((size_t)dst ^ (size_t)o) >> g_region_shr) == 0))
    {
        return false;
    }

    if (value == GC_ARENA_ESC_CLEAN)
    {
        *escapeByte = escapeValue;
    }
    return true;
}
// Principle: after a bulk copy of references, only a reference that points
// into a CLEAN arena region can need a first escape recorded. A reference to a
// CLEAN region cannot exist outside that same region: storing one anywhere
// else goes through a recording store path, which sets the region's byte above
// CLEAN first. So the escaped region can be recognised from where the copied
// values came from: if no region covering the source range is CLEAN, the
// per-word scan cannot find a first escape and is skipped with a handful of
// checks for the whole copy. A source that is not a heap array (the
// interpreter copies stack slots) may hold a reference to a CLEAN region
// without any store path having seen it, so it always scans.
FORCEINLINE bool ArenaRangeHasCleanRegion(const void* source, size_t len, uint8_t* table)
{
    size_t first = (size_t)source >> g_region_shr;
    size_t last = ((size_t)source + len - 1) >> g_region_shr;
    for (size_t index = first; index <= last; index++)
    {
        if (table[index] == GC_ARENA_ESC_CLEAN)
        {
            return true;
        }
    }
    return false;
}
#endif // FEATURE_ARENA_ESCAPE_BARRIER

FORCEINLINE void InlinedSetCardsAfterBulkCopyHelper(Object **start, const void* source, size_t len)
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

#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    // Every slot's card is set above, so only escapes are left to record. The
    // range may hold the non-reference fields of value types; reading one as a
    // reference can only record a spurious escape (a fold instead of a reset).
    uint8_t* escapeTable = VolatileLoadWithoutBarrier(&g_arena_escape_table);
    if (escapeTable != nullptr)
    {
        bool scan = (source == nullptr) ||
                    ((const uint8_t*)source < g_lowest_address) ||
                    ((const uint8_t*)source >= g_highest_address) ||
                    ArenaRangeHasCleanRegion(source, len, escapeTable);
        if (scan)
        {
            // Hoisted table: the per-word work is one reference load, two
            // region compares and, only for a CLEAN region, one byte write.
            volatile uint8_t* table = escapeTable;
            for (size_t i = 0; i < len / sizeof(Object*); i++)
            {
                Object* ref = VolatileLoadWithoutBarrier(&start[i]);
                size_t address = (size_t)ref;
                if ((address < (size_t)g_lowest_address) || (address >= (size_t)g_highest_address))
                {
                    continue;
                }
                size_t region = address >> g_region_shr;
                size_t slotRegion = ((size_t)&start[i] >> g_region_shr);
                if ((region != slotRegion) && (table[region] == GC_ARENA_ESC_CLEAN))
                {
                    table[region] = GC_ARENA_ESC_STORE;
                }
            }
        }
    }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
}

#endif // !_GCHELPERS_INL_
