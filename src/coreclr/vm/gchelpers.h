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
// Arena scope prototype (GCArenaSafeReset, see gcpriv.h): every store of a
// reference to an object in an arena region into a location outside that
// region is recorded in the GC's escape table. The JIT helpers do it in the
// escape-recording barrier flavour (x64 today, see
// FEATURE_ARENA_ESCAPE_BARRIER_JIT); the C++ store paths use ArenaNoteStore
// (gchelpers.inl) and ArenaNoteSyncBlockEntry.
#define FEATURE_ARENA_ESCAPE_BARRIER
#if defined(TARGET_AMD64)
// An assembly JIT barrier flavour that records escapes exists and can be
// selected by WriteBarrierManager (vm/amd64/jithelpers_fastwritebarriers.S).
// Without it, IsArenaEscapeBarrierInstalled answers false and no scope opens,
// so every store stays on the stock barrier at zero cost. arm64 is in that
// state until the barrier work in docs/design/arena-arm64-port.md lands.
#define FEATURE_ARENA_ESCAPE_BARRIER_JIT
#endif // TARGET_AMD64
// The per-store C++ hooks (gchelpers.inl, syncblk.cpp, ErectWriteBarrier).
// They cover the paths a JIT write barrier does not: bulk reference copies,
// the handle table (gc/handletable.inl, not gated by this), the sync block
// table and ErectWriteBarrier. On x64 they are compiled alongside the barrier.
// On arm64 they are compiled too, and they are what makes safe reset sound
// there; each hook tests g_arena_escape_table (null until the first scope
// Open) with one predictable load and branch, so with the feature off or never
// opened they cost that branch and nothing else. That is not zero
// (docs/design/arena-arm64-port.md, zero-cost checklist).
#define FEATURE_ARENA_ESCAPE_HOOKS
// The escape table (skewed by g_region_shr like g_region_to_generation_table),
// or null when the GC does not record escapes.
extern "C" uint8_t* g_arena_escape_table;
// The sync table now refers to obj.
void ArenaNoteSyncBlockEntry(Object* obj);
// Whether the installed JIT helpers record arena escapes (writebarriermanager.cpp).
bool IsArenaEscapeBarrierInstalled(const char** uncovered);
#if defined(TARGET_ARM64)
// Swaps the escape-recording barrier in at the first scope Open, with the
// runtime suspended (writebarriermanager.cpp). Never called at startup; see
// docs/design/arena-arm64-port.md.
bool ArenaInstallEscapeBarrier(bool isRuntimeSuspended, const char** uncovered, bool* retryable);
#endif // TARGET_ARM64

// Diagnostics (GCArenaEscapeTrace, off by default): escaping stores are
// recorded per thread and printed by the arena exit QCall (comutilnative.cpp).
// 1 records only the store that escaped a clean region, 2 every escaping store.
extern int g_arena_escape_trace;
int ArenaEscapeTraceConfig();
// The path that recorded a store (byte 1 of ArenaEscapeTraceRecord's info).
#define ARENA_TRACE_PATH_JIT        0
#define ARENA_TRACE_PATH_ERECT      1
#define ARENA_TRACE_PATH_BULK       2
#define ARENA_TRACE_PATH_SYNCBLOCK  3
struct ArenaEscapeTraceEntry
{
    void* dst;
    void* refMT;
    void* ret;
    uint8_t oldEscape;   // the escape byte of the reference's region before the store
    uint8_t path;        // ARENA_TRACE_PATH_*
    uint8_t dstEscape;   // the escape byte of the destination's region (0: not an arena region)
    uint8_t dstGen;      // the region table byte of the destination (0xFF: outside the heap)
};
#define ARENA_ESCAPE_TRACE_MAX 64
// Called by the arena write barrier (only when GCArenaEscapeTrace patched it
// in, every register saved) and the C++ store paths. info: byte 0 the old
// escape byte, byte 1 the path. Allocates nothing and takes no lock.
extern "C" void ArenaEscapeTraceRecord(Object** dst, Object* ref, void* ret, uint32_t info);
// Takes the current thread's records (cooperative mode); returns how many,
// and the number dropped since the last take.
int ArenaEscapeTraceTake(ArenaEscapeTraceEntry* entries, int max, int* dropped);
#endif // (TARGET_AMD64 || TARGET_ARM64) && TARGET_UNIX && !DACCESS_COMPILE

void PublishFrozenObject(Object*& orObject);

#endif // _GCHELPERS_H_
