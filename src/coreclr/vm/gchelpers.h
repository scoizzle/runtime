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

#if (defined(TARGET_AMD64) || defined(TARGET_ARM64)) && defined(TARGET_UNIX) && !defined(DACCESS_COMPILE)
// Arena scope prototype (GCArenaScopes, see gcpriv.h): every store of a
// reference to an object in an arena region into a location outside that
// region is recorded in the GC's escape table. The JIT helpers do it in the
// JIT_WriteBarrier_Arena_Region64 flavour (on arm64 also
// JIT_WriteBarrier_Arena_Byte_Region64, vm/arm64/patchedcode.S); the C++ store paths
// (ErectWriteBarrier, the bulk copy card setter) use ArenaNoteStore
// (gchelpers.inl), sync table entries ArenaNoteSyncBlockEntry.
#define FEATURE_ARENA_ESCAPE_BARRIER
// The escape table (skewed by g_region_shr like g_region_to_generation_table),
// or null until the first Open arms the arena (zero-cost gating).
extern "C" uint8_t* g_arena_escape_table;
// Zero-cost gating: 1 once the first successful enter armed the arena (the
// table is published and the arena write barrier is patched in), 0 before.
// The C++ store hooks test it with one load and a branch; nothing else in the
// stores runs while it is 0.
extern "C" uint8_t g_arenaArmed;
// The sync table now refers to obj.
void ArenaNoteSyncBlockEntry(Object* obj);
// The escape scan of a bulk copy (out of line behind the armed branch).
void ArenaNoteBulkCopyEscapes(Object** start, const void* source, size_t len);
// Whether the EE can arm the arena barrier at the first Open, and the arming
// itself (called from the arena enter QCalls in preemptive mode)
// (writebarriermanager.cpp, gcenv.ee.cpp).
bool IsArenaEscapeBarrierAvailable(const char** uncovered);
bool ArenaArmOnFirstEnter();
#endif // (TARGET_AMD64 || TARGET_ARM64) && TARGET_UNIX && !DACCESS_COMPILE

void PublishFrozenObject(Object*& orObject);

#endif // _GCHELPERS_H_
