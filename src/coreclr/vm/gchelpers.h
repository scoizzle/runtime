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
// Arena scope prototype (GCArenaSafeReset, see gcpriv.h): every store of a
// reference to an object in an arena region into a location outside that
// region is recorded in the GC's escape table. The JIT helpers do it in the
// JIT_WriteBarrier_Arena_Region64 flavour; the C++ store paths use
// ArenaNoteStore (gchelpers.inl) and ArenaNoteSyncBlockEntry.
#define FEATURE_ARENA_ESCAPE_BARRIER
// The escape table (skewed by g_region_shr like g_region_to_generation_table),
// or null when the GC does not record escapes.
extern "C" uint8_t* g_arena_escape_table;
// The sync table now refers to obj.
void ArenaNoteSyncBlockEntry(Object* obj);
// Whether the installed JIT helpers record arena escapes (writebarriermanager.cpp).
bool IsArenaEscapeBarrierInstalled(const char** uncovered);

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
// t3/arena-measure, segment analysis: not stores. A flow switch (ref = the context's allocation
// pointer before the switch, dst = after it, refMT = the token switched to) and a flow's end at close
// (ref = the closer's allocation pointer, refMT = the token).
#define ARENA_TRACE_MARK_SWITCH     4
#define ARENA_TRACE_MARK_END        5
struct ArenaEscapeTraceEntry
{
    void* dst;
    void* refMT;
    void* ret;
    void* ref;           // the stored object (t3/arena-measure)
    int64_t seq;         // global sequence number; 0 while the entry is being written
    uint32_t thread;     // OS id of the storing thread
    uint8_t oldEscape;   // the escape byte of the reference's region before the store
    uint8_t path;        // ARENA_TRACE_PATH_*
    uint8_t dstEscape;   // the escape byte of the destination's region (0: not an arena region)
    uint8_t dstGen;      // the region table byte of the destination (0xFF: outside the heap)
};
#define ARENA_ESCAPE_TRACE_MAX 64
// t3/arena-measure: the trace is one global ring (every thread), read by sequence number.
#define ARENA_ESCAPE_RING_SIZE (1 << 18)
#define ARENA_ESCAPE_FLOW_MAX 4096
// Called by the arena write barrier (only when GCArenaEscapeTrace patched it
// in, every register saved) and the C++ store paths. info: byte 0 the old
// escape byte, byte 1 the path. Allocates nothing and takes no lock.
extern "C" void ArenaEscapeTraceRecord(Object** dst, Object* ref, void* ret, uint32_t info);
// Takes the current thread's records (cooperative mode); returns how many,
// and the number dropped since the last take.
// Copies the entries with a sequence number above fromSeq (at most max, the newest kept);
// *dropped counts those overwritten or not taken.
int ArenaEscapeTraceTake(ArenaEscapeTraceEntry* entries, int max, int64_t fromSeq, int* dropped);
int64_t ArenaEscapeTraceSeq();
void ArenaEscapeTraceMark(uint8_t kind, uint32_t token, void* before, void* after);
#endif // TARGET_AMD64 && TARGET_UNIX && !DACCESS_COMPILE

void PublishFrozenObject(Object*& orObject);

#endif // _GCHELPERS_H_
