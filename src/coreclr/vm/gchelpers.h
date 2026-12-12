// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/*
 * GCHELPERS.H
 *
 * GC Allocation and Write Barrier Helpers
 *

 *
 */

#ifndef _GCHELPERS_H_
#define _GCHELPERS_H_

//========================================================================
//
//      ALLOCATION HELPERS
//
//========================================================================

// Allocate single-dimensional array given array type
OBJECTREF AllocateSzArray(MethodTable *pArrayMT, INT32 length, GC_ALLOC_FLAGS flags = GC_ALLOC_NO_FLAGS);
OBJECTREF AllocateSzArray(TypeHandle  arrayType, INT32 length, GC_ALLOC_FLAGS flags = GC_ALLOC_NO_FLAGS);

// Allocate single-dimensional array on a frozen segment
// Returns nullptr if it's not possible.
OBJECTREF TryAllocateFrozenSzArray(MethodTable* pArrayMT, INT32 length);
// Same for non-array objects
OBJECTREF TryAllocateFrozenObject(MethodTable* pObjMT);

// The main Array allocation routine, can do multi-dimensional
OBJECTREF AllocateArrayEx(MethodTable *pArrayMT, INT32 *pArgs, DWORD dwNumArgs, GC_ALLOC_FLAGS flags = GC_ALLOC_NO_FLAGS);
OBJECTREF AllocateArrayEx(TypeHandle  arrayType, INT32 *pArgs, DWORD dwNumArgs, GC_ALLOC_FLAGS flags = GC_ALLOC_NO_FLAGS);

// Create a SD array of primitive types given an element type
OBJECTREF AllocatePrimitiveArray(CorElementType type, DWORD cElements);

// Allocate SD array of object types given an element type
OBJECTREF AllocateObjectArray(DWORD cElements, TypeHandle ElementType, BOOL bAllocateInPinnedHeap = FALSE);

// Allocate a string
STRINGREF AllocateString(DWORD cchStringLength);
STRINGREF AllocateString(DWORD cchStringLength, bool preferFrozenHeap, bool* pIsFrozen);

OBJECTREF DupArrayForCloning(BASEARRAYREF pRef);

// The JIT requests the EE to specify an allocation helper to use at each new-site.
// The EE makes this choice based on whether context boundaries may be involved,
// whether the type is a COM object, whether it is a large object,
// whether the object requires finalization.
// These functions will throw OutOfMemoryException so don't need to check
// for NULL return value from them.

OBJECTREF AllocateObject(MethodTable *pMT
                         , GC_ALLOC_FLAGS flags
#ifdef FEATURE_COMINTEROP
                         , bool fHandleCom = true
#endif
    );

inline OBJECTREF AllocateObject(MethodTable *pMT
#ifdef FEATURE_COMINTEROP
                                , bool fHandleCom = true
#endif
    )
{
    return AllocateObject(pMT, GC_ALLOC_NO_FLAGS
#ifdef FEATURE_COMINTEROP
                          , fHandleCom
#endif
        );
}

extern int StompWriteBarrierEphemeral(bool isRuntimeSuspended);
extern int StompWriteBarrierResize(bool isRuntimeSuspended, bool bReqUpperBoundsCheck);
extern int SwitchToWriteWatchBarrier(bool isRuntimeSuspended);
extern int SwitchToNonWriteWatchBarrier(bool isRuntimeSuspended);
extern void FlushWriteBarrierInstructionCache();

extern void ThrowOutOfMemoryDimensionsExceeded();

//========================================================================
//
//      WRITE BARRIER HELPERS
//
//========================================================================

void ErectWriteBarrier(OBJECTREF* dst, OBJECTREF ref);

#if defined(TARGET_AMD64) && defined(TARGET_UNIX) && !defined(DACCESS_COMPILE)
// Arena scope prototype (GCArenaScopes, see gcpriv.h): every store of a
// reference to an object in an arena region into a location outside that
// region is recorded in the GC's escape table. The JIT helpers do it in the
// JIT_WriteBarrier_Arena_Region64 flavour; the C++ store paths
// (ErectWriteBarrier, the bulk copy card setter) use ArenaNoteStore
// (gchelpers.inl), sync table entries ArenaNoteSyncBlockEntry.
#define FEATURE_ARENA_ESCAPE_BARRIER
// The escape table (skewed by g_region_shr like g_region_to_generation_table),
// or null when the GC does not record escapes.
extern "C" uint8_t* g_arena_escape_table;
// The sync table now refers to obj.
void ArenaNoteSyncBlockEntry(Object* obj);
// Whether the installed JIT helpers record arena escapes (writebarriermanager.cpp).
bool IsArenaEscapeBarrierInstalled(const char** uncovered);
#endif // TARGET_AMD64 && TARGET_UNIX && !DACCESS_COMPILE

void PublishFrozenObject(Object*& orObject);

#endif // _GCHELPERS_H_
