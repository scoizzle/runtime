// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/*============================================================
** File:  COMUtilNative
**
** Purpose: A dumping ground for classes which aren't large
** enough to get their own file in the EE.
===========================================================*/

#include "common.h"
#include "object.h"
#include "excep.h"
#include "vars.hpp"
#include "comutilnative.h"
#include "arenaclosecheck.h"
#include "callhelpers.h"

#include "utilcode.h"
#include "frames.h"
#include "field.h"
#include "winwrap.h"
#include "gcheaputilities.h"
#include "fcall.h"
#include "invokeutil.h"
#include "eeconfig.h"
#include "typestring.h"
#include "finalizerthread.h"
#include "threadsuspend.h"
#include <minipal/memorybarrierprocesswide.h>
#include "string.h"
#include "sstring.h"
#include "array.h"
#include "eepolicy.h"
#include <minipal/cpuid.h>
#ifdef HOST_UNIX
#include <dlfcn.h> // dladdr: GCArenaEscapeTrace diagnostics
#endif

#ifdef FEATURE_COMINTEROP
    #include "comcallablewrapper.h"
    #include "comcache.h"
#endif // FEATURE_COMINTEROP

#include "arraynative.inl"

//
//
// EXCEPTION NATIVE
//
//
FCIMPL1(FC_BOOL_RET, Exception_IsImmutableException, Object* pExceptionUNSAFE)
{
    FCALL_CONTRACT;

    ASSERT(pExceptionUNSAFE != NULL);

    OBJECTREF pException = (OBJECTREF) pExceptionUNSAFE;

    FC_RETURN_BOOL(CLRException::IsPreallocatedExceptionObject(pException));
}
FCIMPLEND

// This FCall sets a flag against the thread exception state to indicate to
// IL_Throw and the StackTraceInfo implementation to account for the fact
// that we have restored a foreign exception dispatch details.
//
// Refer to the respective methods for details on how they use this flag.
FCIMPL0(VOID, Exception_PrepareForForeignExceptionRaise)
{
    FCALL_CONTRACT;

    PTR_ThreadExceptionState pCurTES = GetThread()->GetExceptionState();

    // Set a flag against the TES to indicate this is a foreign exception raise.
    pCurTES->SetRaisingForeignException();
}
FCIMPLEND

// Given an exception object, this method will mark its stack trace as frozen and return it to the caller.
// Frozen stack traces are immutable, when a thread attempts to add a frame to it, the stack trace is cloned first.
extern "C" void QCALLTYPE ExceptionNative_GetFrozenStackTrace(QCall::ObjectHandleOnStack exception, QCall::ObjectHandleOnStack ret, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    GCX_COOP();

    _ASSERTE(exception.Get() != NULL);

    struct
    {
        StackTraceArray stackTrace;
        EXCEPTIONREF refException = NULL;
        PTRARRAYREF keepAliveArray = NULL; // Object array of Managed Resolvers / AssemblyLoadContexts
    } gc;
    GCPROTECT_BEGIN(gc);

    // Get the exception object reference
    gc.refException = (EXCEPTIONREF)exception.Get();

    gc.refException->GetStackTrace(gc.stackTrace, &gc.keepAliveArray);

    gc.stackTrace.MarkAsFrozen();

    if (gc.keepAliveArray != NULL)
    {
        ret.Set(gc.keepAliveArray);
    }
    else
    {
        ret.Set(gc.stackTrace.Get());
    }
    GCPROTECT_END();

    END_QCALL;
}

#ifdef FEATURE_COMINTEROP

static BSTR GetExceptionDescription(OBJECTREF objException)
{
    CONTRACTL
    {
        THROWS;
        GC_TRIGGERS;
        MODE_COOPERATIVE;
        PRECONDITION( IsException(objException->GetMethodTable()) );
    }
    CONTRACTL_END;

    BSTR bstrDescription;

    GCPROTECT_BEGIN(objException)
    {
        UnmanagedCallersOnlyCaller getDescriptionBstr(METHOD__EXCEPTION__GET_DESCRIPTION_BSTR);
        bstrDescription = getDescriptionBstr.InvokeThrowing_Ret<BSTR>(&objException);
    }
    GCPROTECT_END();

    return bstrDescription;
}

static BSTR GetExceptionSource(OBJECTREF objException)
{
    CONTRACTL
    {
        THROWS;
        GC_TRIGGERS;
        MODE_COOPERATIVE;
        PRECONDITION( IsException(objException->GetMethodTable()) );
    }
    CONTRACTL_END;
    
    BSTR bstrSource;

    GCPROTECT_BEGIN(objException)
    {
        UnmanagedCallersOnlyCaller getSourceBstr(METHOD__EXCEPTION__GET_SOURCE_BSTR);
        bstrSource = getSourceBstr.InvokeThrowing_Ret<BSTR>(&objException);
    }
    GCPROTECT_END();

    return bstrSource;
}

static void GetExceptionHelp(OBJECTREF objException, BSTR *pbstrHelpFile, DWORD *pdwHelpContext)
{
    CONTRACTL
    {
        THROWS;
        GC_TRIGGERS;
        MODE_COOPERATIVE;
        PRECONDITION(IsException(objException->GetMethodTable()));
        PRECONDITION(CheckPointer(pbstrHelpFile));
        PRECONDITION(CheckPointer(pdwHelpContext));
    }
    CONTRACTL_END;

    GCPROTECT_BEGIN(objException)
    {
        UnmanagedCallersOnlyCaller getHelpContextBstr(METHOD__EXCEPTION__GET_HELP_CONTEXT_BSTR);
        getHelpContextBstr.InvokeThrowing(&objException, pbstrHelpFile, pdwHelpContext);
    }
    GCPROTECT_END();
}

// NOTE: caller cleans up any partially initialized BSTRs in pED
void ExceptionNative::GetExceptionData(OBJECTREF objException, ExceptionData *pED)
{
    CONTRACTL
    {
        THROWS;
        GC_TRIGGERS;
        MODE_COOPERATIVE;
        PRECONDITION(IsException(objException->GetMethodTable()));
        PRECONDITION(CheckPointer(pED));
    }
    CONTRACTL_END;

    ZeroMemory(pED, sizeof(ExceptionData));

    GCPROTECT_BEGIN(objException);
    pED->hr = GetExceptionHResult(objException);
    pED->bstrDescription = GetExceptionDescription(objException);
    pED->bstrSource = GetExceptionSource(objException);
    GetExceptionHelp(objException, &pED->bstrHelpFile, &pED->dwHelpContext);
    GCPROTECT_END();
    return;
}

HRESULT SimpleComCallWrapper::IErrorInfo_hr()
{
    WRAPPER_NO_CONTRACT;
    return GetExceptionHResult(this->GetObjectRef());
}

BSTR SimpleComCallWrapper::IErrorInfo_bstrDescription()
{
    WRAPPER_NO_CONTRACT;
    return GetExceptionDescription(this->GetObjectRef());
}

BSTR SimpleComCallWrapper::IErrorInfo_bstrSource()
{
    WRAPPER_NO_CONTRACT;
    return GetExceptionSource(this->GetObjectRef());
}

BSTR SimpleComCallWrapper::IErrorInfo_bstrHelpFile()
{
    WRAPPER_NO_CONTRACT;
    BSTR  bstrHelpFile;
    DWORD dwHelpContext;
    GetExceptionHelp(this->GetObjectRef(), &bstrHelpFile, &dwHelpContext);
    return bstrHelpFile;
}

DWORD SimpleComCallWrapper::IErrorInfo_dwHelpContext()
{
    WRAPPER_NO_CONTRACT;
    BSTR  bstrHelpFile;
    DWORD dwHelpContext;
    GetExceptionHelp(this->GetObjectRef(), &bstrHelpFile, &dwHelpContext);
    SysFreeString(bstrHelpFile);
    return dwHelpContext;
}

GUID SimpleComCallWrapper::IErrorInfo_guid()
{
    LIMITED_METHOD_CONTRACT;
    return GUID_NULL;
}

#endif // FEATURE_COMINTEROP

FCIMPL0(EXCEPTION_POINTERS*, Marshal_GetExceptionPointers)
{
    FCALL_CONTRACT;

    EXCEPTION_POINTERS* retVal = NULL;

    Thread *pThread = GetThread();
    if (pThread->IsExceptionInProgress())
    {
        retVal = pThread->GetExceptionState()->GetExceptionPointers();
    }

    return retVal;
}
FCIMPLEND

FCIMPL0(INT32, Marshal_GetExceptionCode)
{
    FCALL_CONTRACT;

    INT32 retVal = 0;

    Thread *pThread = GetThread();
    if (pThread->IsExceptionInProgress())
    {
        retVal = pThread->GetExceptionState()->GetExceptionCode();
    }

    return retVal;
}
FCIMPLEND

extern uint32_t g_exceptionCount;
FCIMPL0(UINT32, Exception_GetExceptionCount)
{
    FCALL_CONTRACT;
    return g_exceptionCount;
}
FCIMPLEND


//
// This must be implemented as an FCALL because managed code cannot
// swallow a thread abort exception without resetting the abort,
// which we don't want to do.  Additionally, we can run into deadlocks
// if we use the ResourceManager to do resource lookups - it requires
// taking managed locks when initializing Globalization & Security,
// but a thread abort on a separate thread initializing those same
// systems would also do a resource lookup via the ResourceManager.
// We've deadlocked in CompareInfo.GetCompareInfo &
// Environment.GetResourceString.  It's not practical to take all of
// our locks within CER's to avoid this problem - just use the CLR's
// unmanaged resources.
//
extern "C" void QCALLTYPE ExceptionNative_GetMessageFromNativeResources(ExceptionMessageKind kind, QCall::StringHandleOnStack retMesg, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    SString buffer;
    HRESULT hr = S_OK;
    const WCHAR * wszFallbackString = NULL;

    switch(kind) {
    case ExceptionMessageKind::ThreadAbort:
        hr = buffer.LoadResourceAndReturnHR(IDS_EE_THREAD_ABORT);
        if (FAILED(hr)) {
            wszFallbackString = W("Thread was being aborted.");
        }
        break;

    case ExceptionMessageKind::ThreadInterrupted:
        hr = buffer.LoadResourceAndReturnHR(IDS_EE_THREAD_INTERRUPTED);
        if (FAILED(hr)) {
            wszFallbackString = W("Thread was interrupted from a waiting state.");
        }
        break;

    case ExceptionMessageKind::OutOfMemory:
        hr = buffer.LoadResourceAndReturnHR(IDS_EE_OUT_OF_MEMORY);
        if (FAILED(hr)) {
            wszFallbackString = W("Insufficient memory to continue the execution of the program.");
        }
        break;

    default:
        _ASSERTE(!"Unknown ExceptionMessageKind value!");
    }
    if (FAILED(hr)) {
        STRESS_LOG1(LF_BCL, LL_ALWAYS, "LoadResource error: %x", hr);
        _ASSERTE(wszFallbackString != NULL);
        retMesg.Set(wszFallbackString);
    }
    else {
        retMesg.Set(buffer);
    }

    END_QCALL;
}

extern "C" void QCALLTYPE ExceptionNative_GetMethodFromStackTrace(QCall::ObjectHandleOnStack stacktrace, QCall::ObjectHandleOnStack retMethodInfo, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    GCX_COOP();

    MethodDesc* pMD = NULL;
    // See ExceptionObject::GetStackTrace() and ExceptionObject::SetStackTrace()
    // for details on the stacktrace array.
    {
        ARRAYBASEREF arrayBaseRef = (ARRAYBASEREF)stacktrace.Get();
        _ASSERTE(arrayBaseRef != NULL);

        // The stacktrace can be either sbyte[] or Object[]. In the latter case,
        // the first entry is the actual stack trace sbyte[], the rest are pointers
        // to the method info objects. We only care about the first entry here.
        CorElementType elemType = arrayBaseRef->GetArrayElementType();
        if (elemType != ELEMENT_TYPE_I1)
        {
            _ASSERTE(elemType == ELEMENT_TYPE_CLASS); // object[]
            PTRARRAYREF ptrArrayRef = (PTRARRAYREF)arrayBaseRef;
            arrayBaseRef = (ARRAYBASEREF)OBJECTREFToObject(ptrArrayRef->GetAt(0));
        }

        I1ARRAYREF arrayRef = (I1ARRAYREF)arrayBaseRef;
        StackTraceArray stackArray(arrayRef);
        _ASSERTE(stackArray.Size() > 0);
        pMD = stackArray[0].pFunc;
    }

    // The managed stack trace classes always return typical method definition,
    // so we don't need to bother providing exact instantiation.
    MethodDesc* pMDTypical = pMD->LoadTypicalMethodDefinition();
    retMethodInfo.Set(pMDTypical->AllocateStubMethodInfo());
    _ASSERTE(pMDTypical->IsRuntimeMethodHandle());

    END_QCALL;
}

extern "C" void QCALLTYPE ExceptionNative_ThrowAmbiguousResolutionException(
    MethodTable* pTargetClass,
    MethodTable* pInterfaceMT,
    MethodDesc* pInterfaceMD,
    QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    ThrowAmbiguousResolutionException(pTargetClass, pInterfaceMT, pInterfaceMD);

    END_QCALL;
}

extern "C" void QCALLTYPE ExceptionNative_ThrowEntryPointNotFoundException(
    MethodTable* pTargetClass,
    MethodTable* pInterfaceMT,
    MethodDesc* pInterfaceMD,
    QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    ThrowEntryPointNotFoundException(pTargetClass, pInterfaceMT, pInterfaceMD);

    END_QCALL;
}

extern "C" void QCALLTYPE ExceptionNative_ThrowMethodAccessException(MethodDesc* caller, MethodDesc* callee, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    _ASSERTE(caller != NULL);
    AccessCheckContext accessContext(caller);
    ThrowMethodAccessException(&accessContext, callee);

    END_QCALL;
}

extern "C" void QCALLTYPE ExceptionNative_ThrowFieldAccessException(MethodDesc* caller, FieldDesc* callee, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    _ASSERTE(caller != NULL);
    AccessCheckContext accessContext(caller);
    ThrowFieldAccessException(&accessContext, callee);

    END_QCALL;
}

extern "C" void QCALLTYPE ExceptionNative_ThrowClassAccessException(MethodDesc* caller, EnregisteredTypeHandle callee, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    _ASSERTE(caller != NULL);
    AccessCheckContext accessContext(caller);
    ThrowTypeAccessException(&accessContext, TypeHandle::FromPtr(callee).GetMethodTable());

    END_QCALL;
}

FCIMPL3(VOID, Buffer_BulkMoveWithWriteBarrierInternal, void *dst, void *src, size_t byteCount)
{
    FCALL_CONTRACT;

    if (dst != src && byteCount != 0)
        InlinedMemmoveGCRefsHelper(dst, src, byteCount);
}
FCIMPLEND

//
// GCInterface
//
FCIMPL0(INT64, GC_GetCurrentObjSize)
{
    FCALL_CONTRACT;

    return static_cast<INT64>(GCHeapUtilities::GetGCHeap()->GetCurrentObjSize());
}
FCIMPLEND

FCIMPL0(INT64, GC_GetGCNow)
{
    FCALL_CONTRACT;

    return static_cast<INT64>(GCHeapUtilities::GetGCHeap()->GetNow());
}
FCIMPLEND

FCIMPL0(INT64, GC_GetLastGCStartTime)
{
    FCALL_CONTRACT;

    return static_cast<INT64>(GCHeapUtilities::GetGCHeap()->GetLastGCStartTime(2));
}
FCIMPLEND

FCIMPL0(INT64, GC_GetLastGCDuration)
{
    FCALL_CONTRACT;

    return static_cast<INT64>(GCHeapUtilities::GetGCHeap()->GetLastGCDuration(2));
}
FCIMPLEND

FCIMPL0(INT64, GC__GetTotalPauseDuration)
{
    FCALL_CONTRACT;

    return GCHeapUtilities::GetGCHeap()->GetTotalPauseDuration();
}
FCIMPLEND

FCIMPL2(void, GC_GetMemoryInfo, Object* objUNSAFE, int kind)
{
    FCALL_CONTRACT;

    GCMEMORYINFODATAREF objGCMemoryInfo = (GCMEMORYINFODATAREF)(ObjectToOBJECTREF (objUNSAFE));

    UINT64* genInfoRaw = (UINT64*)&(objGCMemoryInfo->generationInfo[0]);
    UINT64* pauseInfoRaw = (UINT64*)&(objGCMemoryInfo->pauseDurations[0]);

    return GCHeapUtilities::GetGCHeap()->GetMemoryInfo(
        &(objGCMemoryInfo->highMemLoadThresholdBytes),
        &(objGCMemoryInfo->totalAvailableMemoryBytes),
        &(objGCMemoryInfo->lastRecordedMemLoadBytes),
        &(objGCMemoryInfo->lastRecordedHeapSizeBytes),
        &(objGCMemoryInfo->lastRecordedFragmentationBytes),
        &(objGCMemoryInfo->totalCommittedBytes),
        &(objGCMemoryInfo->promotedBytes),
        &(objGCMemoryInfo->pinnedObjectCount),
        &(objGCMemoryInfo->finalizationPendingCount),
        &(objGCMemoryInfo->index),
        &(objGCMemoryInfo->generation),
        &(objGCMemoryInfo->pauseTimePercent),
        (bool*)&(objGCMemoryInfo->isCompaction),
        (bool*)&(objGCMemoryInfo->isConcurrent),
        genInfoRaw,
        pauseInfoRaw,
        kind);
}
FCIMPLEND

FCIMPL0(int, GCSettings_GetGCLatencyMode)
{
    FCALL_CONTRACT;

    int result = (INT32)GCHeapUtilities::GetGCHeap()->GetGcLatencyMode();
    return result;
}
FCIMPLEND

FCIMPL1(int, GCSettings_SetGCLatencyMode, int newLatencyMode)
{
    FCALL_CONTRACT;

    return GCHeapUtilities::GetGCHeap()->SetGcLatencyMode(newLatencyMode);
}
FCIMPLEND

FCIMPL0(int, GCSettings_GetLOHCompactionMode)
{
    FCALL_CONTRACT;

    int result = (INT32)GCHeapUtilities::GetGCHeap()->GetLOHCompactionMode();
    return result;
}
FCIMPLEND

FCIMPL1(void, GCSettings_SetLOHCompactionMode, int newLOHCompactionyMode)
{
    FCALL_CONTRACT;

    GCHeapUtilities::GetGCHeap()->SetLOHCompactionMode(newLOHCompactionyMode);
}
FCIMPLEND


FCIMPL2(FC_BOOL_RET, GC__RegisterForFullGCNotification, UINT32 gen2Percentage, UINT32 lohPercentage)
{
    FCALL_CONTRACT;

    FC_RETURN_BOOL(GCHeapUtilities::GetGCHeap()->RegisterForFullGCNotification(gen2Percentage, lohPercentage));
}
FCIMPLEND

FCIMPL0(FC_BOOL_RET, GC__CancelFullGCNotification)
{
    FCALL_CONTRACT;

    FC_RETURN_BOOL(GCHeapUtilities::GetGCHeap()->CancelFullGCNotification());
}
FCIMPLEND

extern "C" int QCALLTYPE GCInterface_WaitForFullGCApproach(int millisecondsTimeout, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    int result = 0;

    BEGIN_QCALL;

    GCX_COOP();

    DWORD dwMilliseconds = ((millisecondsTimeout == -1) ? INFINITE : millisecondsTimeout);
    result = GCHeapUtilities::GetGCHeap()->WaitForFullGCApproach(dwMilliseconds);

    END_QCALL;

    return result;
}

extern "C" int QCALLTYPE GCInterface_WaitForFullGCComplete(int millisecondsTimeout, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    int result = 0;

    BEGIN_QCALL;

    GCX_COOP();

    DWORD dwMilliseconds = ((millisecondsTimeout == -1) ? INFINITE : millisecondsTimeout);
    result = GCHeapUtilities::GetGCHeap()->WaitForFullGCComplete(dwMilliseconds);

    END_QCALL;

    return result;
}

/*================================GetGenerationInternal=================================
**Action: Returns the generation in which args->obj is found.
**Returns: The generation in which args->obj is found.
**Arguments: args->obj -- The object to locate.
==============================================================================*/
FCIMPL1(int, GC_GetGenerationInternal, Object* objUNSAFE)
{
    FCALL_CONTRACT;
    _ASSERTE(objUNSAFE != NULL);
    return (INT32)GCHeapUtilities::GetGCHeap()->WhichGeneration(objUNSAFE);
}
FCIMPLEND

/*================================GetSegmentSize========-=======================
**Action: Returns the maximum GC heap segment size
**Returns: The maximum segment size of either the normal heap or the large object heap, whichever is bigger
==============================================================================*/
FCIMPL0(UINT64, GC_GetSegmentSize)
{
    FCALL_CONTRACT;

    IGCHeap * pGC = GCHeapUtilities::GetGCHeap();
    size_t segment_size = pGC->GetValidSegmentSize(false);
    size_t large_segment_size = pGC->GetValidSegmentSize(true);
    _ASSERTE(segment_size < SIZE_T_MAX && large_segment_size < SIZE_T_MAX);
    if (segment_size < large_segment_size)
        segment_size = large_segment_size;
    return (UINT64) segment_size;
}
FCIMPLEND

/*================================CollectionCount=================================
**Action: Returns the number of collections for this generation since the beginning of the life of the process
**Returns: The collection count.
**Arguments: args->generation -- The generation
**Exceptions: Argument exception if args->generation is < 0 or > GetMaxGeneration();
==============================================================================*/
FCIMPL2(int, GC__CollectionCount, INT32 generation, INT32 getSpecialGCCount)
{
    FCALL_CONTRACT;

    //We've already checked this in GC.cs, so we'll just assert it here.
    _ASSERTE(generation >= 0);

    //We don't need to check the top end because the GC will take care of that.
    return (INT32)GCHeapUtilities::GetGCHeap()->CollectionCount(generation, getSpecialGCCount);
}
FCIMPLEND

extern "C" int QCALLTYPE GCInterface_StartNoGCRegion(INT64 totalSize, BOOL lohSizeKnown, INT64 lohSize, BOOL disallowFullBlockingGC, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    int retVal = 0;

    BEGIN_QCALL;

    GCX_COOP();

    retVal = GCHeapUtilities::GetGCHeap()->StartNoGCRegion((ULONGLONG)totalSize,
                                                  !!lohSizeKnown,
                                                  (ULONGLONG)lohSize,
                                                  !!disallowFullBlockingGC);

    END_QCALL;

    return retVal;
}

extern "C" int QCALLTYPE GCInterface_EndNoGCRegion(QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    int retVal = FALSE;

    BEGIN_QCALL;

    retVal = GCHeapUtilities::GetGCHeap()->EndNoGCRegion();

    END_QCALL;

    return retVal;
}

// Enter back-off (DOTNET_GCArenaEnterBackoff, on by default; only while
// GCArenaSafeReset is in effect). A scope that folds costs more than no scope
// at all, so a call site whose scopes keep folding stops opening them: its
// enters return false without calling the GC (the caller then skips the exit
// and allocates in gen0 as usual), and every Kth enter opens a real scope as a
// probe. Back-off only ever makes an enter inert; the decision to reset a
// scope that is opened is the GC's and the close check's, unchanged.
//
// Site: the caller-supplied id of GCInterface_EnterArenaScopeAt (the enters
// without one are never backed off). Per thread, a small table of sites:
//   learning: the outcomes of the last W closes (a bit per close, 1 = fold).
//     Once W are known and more than T% of them folded, the site goes inert.
//   inert: K enters out of K are inert but the last, a probe. A probe that
//     folds doubles K (up to the cap); one that resets makes the next enter a
//     probe too, and R consecutive resetting probes end the back-off (the
//     window starts empty).
// Thread-local: no synchronization on any enter or exit, and each thread's
// outcomes are its own; the price is that every thread learns a site on its
// own (W folded scopes per thread and site, then one probe per K enters).
namespace
{
    // Ids of the back-off counters, after the GC's (gc/gcpriv.h arena_counter_id,
    // which ends at 66; arena_cnt_count is 67). Read through the same QCall as
    // the GC's (GCInterface_GetArenaCounter).
    const int ARENA_CNT_BACKOFF_INERT_ENTERS = 67;
    const int ARENA_CNT_BACKOFF_PROBES = 68;
    const int ARENA_CNT_BACKOFF_PROBE_RESETS = 69;
    const int ARENA_CNT_BACKOFF_SITES = 70;

    int64_t volatile s_arenaBackoffCounters[4];

    void ArenaBackoffCount(int id, int64_t value)
    {
        LIMITED_METHOD_CONTRACT;
        InterlockedExchangeAdd64(&s_arenaBackoffCounters[id - ARENA_CNT_BACKOFF_INERT_ENTERS], value);
    }

    struct ArenaBackoffConfig
    {
        uint32_t window;        // W, 1 to 64
        uint32_t threshold;     // T, percent
        uint32_t probe;         // initial K
        uint32_t probeCap;      // largest K
        uint32_t recover;       // R
    };

    // -1 unknown, 0 off, 1 on.
    int s_arenaBackoff = -1;
    ArenaBackoffConfig s_arenaBackoffConfig;

    uint32_t ArenaBackoffSetting(LPCWSTR name, uint32_t defaultValue, uint32_t lo, uint32_t hi)
    {
        WRAPPER_NO_CONTRACT;
        CLRConfig::ConfigDWORDInfo info = { name, defaultValue, CLRConfig::LookupOptions::ParseIntegerAsBase10 };
        uint32_t value = (uint32_t)CLRConfig::GetConfigValue(info);
        return min(max(value, lo), hi);
    }

    bool ArenaBackoffEnabled(gc_alloc_context* acontext)
    {
        WRAPPER_NO_CONTRACT;
        int state = VolatileLoad(&s_arenaBackoff);
        if (state < 0)
        {
            ArenaBackoffConfig* c = &s_arenaBackoffConfig;
            c->window = ArenaBackoffSetting(W("GCArenaBackoffWindow"), 32, 1, 64);
            c->threshold = ArenaBackoffSetting(W("GCArenaBackoffThreshold"), 50, 0, 99);
            c->probe = ArenaBackoffSetting(W("GCArenaBackoffProbe"), 16, 2, 1u << 20);
            c->probeCap = ArenaBackoffSetting(W("GCArenaBackoffProbeCap"), 1024, c->probe, 1u << 24);
            c->recover = ArenaBackoffSetting(W("GCArenaBackoffRecover"), 4, 1, 1000);
            static const CLRConfig::ConfigDWORDInfo info = { W("GCArenaEnterBackoff"), 1, CLRConfig::LookupOptions::Default };
            state = ((CLRConfig::GetConfigValue(info) != 0) && ArenaCloseCheck::IsEnabled(acontext)) ? 1 : 0;
            VolatileStore(&s_arenaBackoff, state);
        }
        return (state != 0);
    }

    struct ArenaEnterSite
    {
        INT_PTR key;            // the site id; 0 = empty
        uint64_t history;       // learning: the last closes, newest in bit 0, 1 = folded
        uint32_t count;         // learning: closes in history (up to W)
        uint32_t interval;      // inert: K
        uint32_t countdown;     // inert: enters until the next probe
        uint32_t resets;        // inert: consecutive probes that reset
        bool inert;
    };

    const unsigned ARENA_ENTER_SITE_BITS = 5;
    const unsigned ARENA_ENTER_SITE_WAYS = 4;

    PLATFORM_THREAD_LOCAL ArenaEnterSite t_arenaEnterSites[1 << ARENA_ENTER_SITE_BITS];
    PLATFORM_THREAD_LOCAL uint8_t t_arenaEnterVictim;
    // The scope this thread has open through an enter with a site id: the
    // site (0 = none) and whether the scope is a probe.
    PLATFORM_THREAD_LOCAL INT_PTR t_arenaOpenSite;
    PLATFORM_THREAD_LOCAL bool t_arenaOpenProbe;

    ArenaEnterSite* ArenaFindSite(INT_PTR key, bool add)
    {
        LIMITED_METHOD_CONTRACT;
        const unsigned mask = (1u << ARENA_ENTER_SITE_BITS) - 1;
        unsigned home = (unsigned)(((TADDR)key * (TADDR)0x9E3779B97F4A7C15ull) >> (64 - ARENA_ENTER_SITE_BITS));
        ArenaEnterSite* empty = NULL;
        for (unsigned i = 0; i < ARENA_ENTER_SITE_WAYS; i++)
        {
            ArenaEnterSite* s = &t_arenaEnterSites[(home + i) & mask];
            if (s->key == key)
            {
                return s;
            }
            if ((s->key == 0) && (empty == NULL))
            {
                empty = s;
            }
        }
        if (!add)
        {
            return NULL;
        }
        if (empty == NULL)
        {
            empty = &t_arenaEnterSites[(home + (t_arenaEnterVictim++ % ARENA_ENTER_SITE_WAYS)) & mask];
            if (empty->inert)
            {
                ArenaBackoffCount(ARENA_CNT_BACKOFF_SITES, -1);
            }
        }
        memset(empty, 0, sizeof(*empty));
        empty->key = key;
        return empty;
    }

    // Before the enter: false when this enter is inert. *probe is set when
    // the site is backed off and this enter is its probe.
    bool ArenaBackoffEnter(INT_PTR key, bool* probe)
    {
        LIMITED_METHOD_CONTRACT;
        ArenaEnterSite* s = ArenaFindSite(key, true);
        *probe = false;
        if (!s->inert)
        {
            return true;
        }
        if (--s->countdown != 0)
        {
            ArenaBackoffCount(ARENA_CNT_BACKOFF_INERT_ENTERS, 1);
            return false;
        }
        // The countdown restarts when the probe closes; a probe the GC made
        // inert (a scope already open) probes again on the next enter.
        s->countdown = 1;
        *probe = true;
        ArenaBackoffCount(ARENA_CNT_BACKOFF_PROBES, 1);
        return true;
    }

    // After the exit of a scope a site opened: reset says whether the GC reset it.
    void ArenaBackoffClosed(INT_PTR key, bool probe, bool reset)
    {
        LIMITED_METHOD_CONTRACT;
        ArenaEnterSite* s = ArenaFindSite(key, false);
        if (s == NULL)
        {
            return;     // evicted while open
        }
        const ArenaBackoffConfig* c = &s_arenaBackoffConfig;
        if (s->inert)
        {
            if (!probe)
            {
                return;
            }
            if (reset)
            {
                ArenaBackoffCount(ARENA_CNT_BACKOFF_PROBE_RESETS, 1);
                if (++s->resets >= c->recover)
                {
                    s->inert = false;
                    s->history = 0;
                    s->count = 0;
                    ArenaBackoffCount(ARENA_CNT_BACKOFF_SITES, -1);
                }
                else
                {
                    s->countdown = 1;
                }
            }
            else
            {
                s->resets = 0;
                s->interval = min(s->interval * 2, c->probeCap);
                s->countdown = s->interval;
            }
            return;
        }

        s->history = (s->history << 1) | (reset ? 0 : 1);
        if (s->count < c->window)
        {
            s->count++;
        }
        if (s->count < c->window)
        {
            return;
        }
        uint64_t windowMask = (c->window == 64) ? ~(uint64_t)0 : (((uint64_t)1 << c->window) - 1);
        uint32_t folds = 0;
        for (uint64_t bits = s->history & windowMask; bits != 0; bits &= bits - 1)
        {
            folds++;
        }
        if ((uint64_t)folds * 100 > (uint64_t)c->threshold * c->window)
        {
            s->inert = true;
            s->interval = c->probe;
            s->countdown = c->probe;
            s->resets = 0;
            ArenaBackoffCount(ARENA_CNT_BACKOFF_SITES, 1);
        }
    }
}

extern "C" BOOL QCALLTYPE GCInterface_EnterArenaScope(QCallExceptionStatus* qcallError)
{
    return GCInterface_EnterArenaScopeAt(0, 0, qcallError);
}

extern "C" BOOL QCALLTYPE GCInterface_EnterArenaScopeSized(SIZE_T sizeHint, QCallExceptionStatus* qcallError)
{
    return GCInterface_EnterArenaScopeAt(sizeHint, 0, qcallError);
}

extern "C" BOOL QCALLTYPE GCInterface_EnterArenaScopeAt(SIZE_T sizeHint, INT_PTR site, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BOOL retVal = FALSE;

    BEGIN_QCALL;

    ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
    bool backoff = (site != 0) && GCHeapUtilities::IsArenaScopeSupported() &&
        ArenaBackoffEnabled(&pEEAllocContext->m_GCAllocContext);
    bool probe = false;
    // An inert enter returns without the switch to cooperative mode.
    if (!backoff || ArenaBackoffEnter(site, &probe))
    {
        GCX_COOP();

        if (GCHeapUtilities::IsArenaScopeSupported())
        {
            // Auto-scope stress mode: the explicit scope replaces the thread's
            // auto scope, which is closed first (see arenaclosecheck.cpp). An
            // enter the back-off made inert returned above and leaves the auto
            // scope open: the caller then allocates as if it had no scope.
            if (ArenaCloseCheck::IsAutoScopeEnabled(&pEEAllocContext->m_GCAllocContext))
            {
                ArenaCloseCheck::AutoScopeClose(&pEEAllocContext->m_GCAllocContext);
            }
            retVal = GCHeapUtilities::GetGCHeap()->EnterArenaScope(&pEEAllocContext->m_GCAllocContext, (size_t)sizeHint) ? TRUE : FALSE;
        }
        pEEAllocContext->UpdateCombinedLimit(ee_alloc_context::IsRandomizedSamplingEnabled());

        if (retVal)
        {
            t_arenaOpenSite = backoff ? site : 0;
            t_arenaOpenProbe = probe;
        }
    }

    END_QCALL;

    return retVal;
}

// Attribution mode of the arena scope oracle (GCArenaVerifyClose=3). The GC
// records each reference it found into a closing scope as raw pointers (see
// gc_arena_escape); the exit QCall takes them right after the exit and prints
// one "ARENA ESCAPE" line per reference to stderr. Method tables and method
// descs stay valid; object addresses are only compared, never dereferenced
// (a GC may run between the check and the report).
namespace
{
    // Set once the GC says attribution mode is off.
    bool s_arenaEscapesOff = false;

    // What the exit QCall resolves in cooperative mode, right after taking
    // the escapes, about the current thread's thread statics.
    struct ArenaEscapeExtra
    {
        int32_t threadStaticIndex;       // heap: the holder is the thread static base at this TLS index (-1: none)
        bool threadStaticTable;          // heap: the holder is the thread static table; stack: the table's root
        bool selfThread;                 // stack: the root is on the closing thread
        bool inStack;                    // stack: the slot is in the closing thread's stack
    };

    // Cooperative mode, no GC since the oracle's check: holders and slots
    // recorded by the check still name the same objects unless a GC ran
    // (pacing after the fold); then nothing matches and nothing is claimed.
    void ArenaResolveEscapesCoop(gc_arena_escape* escapes, ArenaEscapeExtra* extra, int count)
    {
        CONTRACTL
        {
            NOTHROW;
            GC_NOTRIGGER;
            MODE_COOPERATIVE;
        }
        CONTRACTL_END;

        Thread* pThread = GetThread();
        PTR_ThreadLocalData pTld = pThread->GetThreadLocalDataPtr();
        TADDR tlsArray = (pTld != NULL) ? dac_cast<TADDR>(pTld->pNonCollectibleTlsArrayData) : 0;
        _UNCHECKED_OBJECTREF* tlsData = NULL;
        int32_t tlsCount = 0;
        if (tlsArray != 0)
        {
            tlsData = reinterpret_cast<_UNCHECKED_OBJECTREF*>(tlsArray + offsetof(PtrArray, m_Array));
            int32_t length = (int32_t)((ArrayBase*)tlsArray)->GetNumComponents();
            tlsCount = min(pTld->cNonCollectibleTlsData - NUMBER_OF_TLSOFFSETS_NOT_USED_IN_NONCOLLECTIBLE_ARRAY, length);
        }

        for (int i = 0; i < count; i++)
        {
            gc_arena_escape* e = &escapes[i];
            ArenaEscapeExtra* x = &extra[i];
            x->threadStaticIndex = -1;
            x->threadStaticTable = false;
            x->selfThread = false;
            x->inStack = false;

            if (e->kind == 1 && tlsArray != 0)
            {
                TADDR holder = (TADDR)e->holder;
                if (holder == tlsArray)
                {
                    // The scope object is a class's thread static base.
                    x->threadStaticTable = true;
                    TADDR slot = (TADDR)e->slot;
                    if (slot >= (TADDR)tlsData)
                    {
                        int32_t index = (int32_t)((slot - (TADDR)tlsData) / sizeof(OBJECTREF));
                        if (index < tlsCount)
                        {
                            x->threadStaticIndex = index + NUMBER_OF_TLSOFFSETS_NOT_USED_IN_NONCOLLECTIBLE_ARRAY;
                        }
                    }
                }
                else
                {
                    for (int32_t index = 0; index < tlsCount; index++)
                    {
                        if ((TADDR)tlsData[index] == holder)
                        {
                            x->threadStaticIndex = index + NUMBER_OF_TLSOFFSETS_NOT_USED_IN_NONCOLLECTIBLE_ARRAY;
                            break;
                        }
                    }
                }
            }
            else if (e->kind == 2)
            {
                x->selfThread = (e->holder == (void*)pThread);
                if (x->selfThread)
                {
                    x->threadStaticTable = (pTld != NULL) && (e->slot == (void*)&pTld->pNonCollectibleTlsArrayData);
                    x->inStack = !!pThread->IsAddressInStack((PTR_VOID)e->slot);
                }
            }
        }
    }

    // The static field of pMT whose GC statics slot is slot, or that holds
    // the box at address box (0: none). Returns NULL when there is none.
    FieldDesc* ArenaStaticFieldAt(MethodTable* pMT, TADDR slot, TADDR box)
    {
        if (!pMT->IsDynamicStatics() || pMT->IsSharedByGenericInstantiations())
        {
            return NULL;
        }
        PTR_OBJECTREF base = pMT->GetDynamicStaticsInfo()->GetGCStaticsPointer();
        if (base == NULL)
        {
            return NULL;
        }
        TADDR lo = dac_cast<TADDR>(base);
        TADDR hi = lo + (TADDR)pMT->GetNumHandleRegularStatics() * sizeof(OBJECTREF);
        TADDR offset = (TADDR)-1;
        if (slot >= lo && slot < hi)
        {
            offset = slot - lo;
        }
        else if (box != 0)
        {
            for (TADDR p = lo; p < hi; p += sizeof(OBJECTREF))
            {
                if (VolatileLoadWithoutBarrier((TADDR*)p) == box)
                {
                    offset = p - lo;
                    break;
                }
            }
        }
        if (offset == (TADDR)-1)
        {
            return NULL;
        }

        ApproxFieldDescIterator fields(pMT, ApproxFieldDescIterator::STATIC_FIELDS);
        FieldDesc* pFD;
        while ((pFD = fields.Next()) != NULL)
        {
            if (pFD->IsStatic() && !pFD->IsSpecialStatic() && !pFD->IsRVA() &&
                (pFD->IsObjRef() || pFD->IsByValue()) && (TADDR)pFD->GetOffset() == offset)
            {
                return pFD;
            }
        }
        // A slot of this class with no field found (should not happen): still name the class.
        return (FieldDesc*)-1;
    }

    // Finds the class (and field) whose regular static is the slot (holder in
    // a statics table) or holds the box. Non-collectible assemblies only;
    // generic instantiations through the modules' param type tables.
    MethodTable* ArenaFindStaticOwner(TADDR slot, TADDR box, FieldDesc** ppFD)
    {
        *ppFD = NULL;
        AppDomain::AssemblyIterator i = AppDomain::GetCurrentDomain()->IterateAssembliesEx(
            (AssemblyIterationFlags)(kIncludeLoaded | kIncludeExecution | kExcludeCollectible));
        CollectibleAssemblyHolder pAssembly;
        while (i.Next(&pAssembly))
        {
            Module* pModule = pAssembly->GetModule();
            ULONG count = pModule->GetMDImport()->GetCountWithTokenKind(mdtTypeDef);
            for (ULONG rid = 1; rid <= count; rid++)
            {
                TypeHandle th = pModule->LookupTypeDef(TokenFromRid(rid, mdtTypeDef));
                if (!th.IsNull() && !th.IsTypeDesc())
                {
                    FieldDesc* pFD = ArenaStaticFieldAt(th.AsMethodTable(), slot, box);
                    if (pFD != NULL)
                    {
                        *ppFD = pFD;
                        return th.AsMethodTable();
                    }
                }
            }

            EETypeHashTable* paramTypes = pModule->GetAvailableParamTypes();
            CrstHolder ch(pModule->GetClassLoader()->GetAvailableTypesLock());
            EETypeHashTable::Iterator it(paramTypes);
            EETypeHashEntry* pEntry;
            while (paramTypes->FindNext(&it, &pEntry))
            {
                TypeHandle th = pEntry->GetTypeHandle();
                if (!th.IsTypeDesc())
                {
                    FieldDesc* pFD = ArenaStaticFieldAt(th.AsMethodTable(), slot, box);
                    if (pFD != NULL)
                    {
                        *ppFD = pFD;
                        return th.AsMethodTable();
                    }
                }
            }
        }
        return NULL;
    }

    // Per thread: holders in gen2 or the pinned heap already looked up (an
    // entry is valid until the next gen2 GC, which may move the holder).
    struct ArenaStaticCacheEntry
    {
        TADDR holder;
        size_t gen2Count;
        MethodTable* pOwner;
        FieldDesc* pFD;
    };
    const int ArenaStaticCacheSize = 32;
    PLATFORM_THREAD_LOCAL ArenaStaticCacheEntry t_arenaStaticCache[ArenaStaticCacheSize];
    PLATFORM_THREAD_LOCAL int t_arenaStaticCacheNext;

    // The static field (non-collectible types) that refers to the holder
    // object directly, cached per thread.
    MethodTable* ArenaFindStaticHolding(TADDR holder, FieldDesc** ppFD)
    {
        size_t gen2Count = (size_t)GCHeapUtilities::GetGCHeap()->CollectionCount(2);
        for (int i = 0; i < ArenaStaticCacheSize; i++)
        {
            ArenaStaticCacheEntry* c = &t_arenaStaticCache[i];
            if (c->holder == holder && c->gen2Count == gen2Count)
            {
                *ppFD = c->pFD;
                return c->pOwner;
            }
        }
        MethodTable* pOwner = ArenaFindStaticOwner(0, holder, ppFD);
        ArenaStaticCacheEntry* c = &t_arenaStaticCache[t_arenaStaticCacheNext];
        t_arenaStaticCacheNext = (t_arenaStaticCacheNext + 1) % ArenaStaticCacheSize;
        c->holder = holder;
        c->gen2Count = gen2Count;
        c->pOwner = pOwner;
        c->pFD = *ppFD;
        return pOwner;
    }

    void ArenaAppendType(SString& s, void* pMT)
    {
        if (pMT == NULL)
        {
            s.AppendUTF8("<free>");
            return;
        }
        TypeString::AppendType(s, TypeHandle((MethodTable*)pMT), TypeString::FormatNamespace);
    }

    void ArenaAppendStatic(SString& s, MethodTable* pOwner, FieldDesc* pFD)
    {
        ArenaAppendType(s, pOwner);
        if (pFD != NULL && pFD != (FieldDesc*)-1)
        {
            s.AppendUTF8("::");
            s.AppendUTF8(pFD->GetName());
        }
    }

    // Preemptive mode: names everything and prints one line per escape.
    void ArenaReportEscapes(gc_arena_escape* escapes, ArenaEscapeExtra* extra, int count, int dropped)
    {
        DWORD threadId = GetThread()->GetThreadId();
        for (int i = 0; i < count; i++)
        {
            gc_arena_escape* e = &escapes[i];
            ArenaEscapeExtra* x = &extra[i];
            const char* kind = "unknown";
            SString obj;
            SString holder;
            SString more;
            ArenaAppendType(obj, e->obj_mt);

            switch (e->kind)
            {
            case 1:
            {
                kind = "heap";
                ArenaAppendType(holder, e->holder_mt);
                MethodTable* pHolderMT = (MethodTable*)e->holder_mt;
                if (x->threadStaticIndex >= 0)
                {
                    holder.AppendUTF8(x->threadStaticTable ? "@threadstatic-base-of:" : "@threadstatic:");
                    ArenaAppendType(holder, LookupMethodTableForThreadStaticKnownToBeAllocated(
                        TLSIndex(TLSIndexType::NonCollectible, x->threadStaticIndex)));
                }
                else if (x->threadStaticTable)
                {
                    holder.AppendUTF8("@threadstatic-table");
                }
                else if (pHolderMT != NULL)
                {
                    // A statics table (an object[] of the pinned handle table,
                    // gen2 or pinned heap): the static whose slot it is.
                    FieldDesc* pFD = NULL;
                    MethodTable* pOwner = NULL;
                    bool longLived = (e->flags == 2 || e->flags == 4);
                    if (longLived && pHolderMT->IsArray() &&
                        pHolderMT->GetArrayElementTypeHandle() == TypeHandle(g_pObjectClass))
                    {
                        pOwner = ArenaFindStaticOwner((TADDR)e->slot, 0, &pFD);
                        if (pOwner != NULL)
                        {
                            holder.AppendUTF8("@static:");
                            ArenaAppendStatic(holder, pOwner, pFD);
                        }
                    }
                    // A static box (any generation), or a long-lived object a
                    // static refers to directly: that static.
                    if (pOwner == NULL && (longLived || pHolderMT->IsValueType()))
                    {
                        pOwner = ArenaFindStaticHolding((TADDR)e->holder, &pFD);
                        if (pOwner != NULL)
                        {
                            holder.AppendUTF8(pHolderMT->IsValueType() ? "@static-box:" : "@in-static:");
                            ArenaAppendStatic(holder, pOwner, pFD);
                        }
                    }
                }
                const char* gen;
                switch (e->flags)
                {
                case 0: gen = "gen0"; break;
                case 1: gen = "gen1"; break;
                case 2: gen = "gen2"; break;
                case 3: gen = "loh"; break;
                case 4: gen = "poh"; break;
                case GC_ARENA_ESCAPE_GEN_ARENA: gen = "other-scope"; break;
                default: gen = "other"; break;
                }
                more.Printf(" where=%s", gen);
                break;
            }
            case 2:
            {
                kind = "stack";
                if (x->threadStaticTable)
                {
                    holder.AppendUTF8("<thread-static-table-root>");
                }
                else if (x->selfThread && !x->inStack)
                {
                    holder.AppendUTF8("<non-stack-root>");
                }
                else if (e->method != NULL)
                {
                    TypeString::AppendMethodInternal(holder, (MethodDesc*)e->method, TypeString::FormatNamespace);
                }
                else
                {
                    holder.AppendUTF8("<frame-without-method>");
                }
                more.Printf(" root=%s%s%s", x->selfThread ? "self" : "other-thread",
                    (e->flags & GC_CALL_INTERIOR) ? ",interior" : "", (e->flags & GC_CALL_PINNED) ? ",pinned" : "");
                break;
            }
            case 3:
            {
                kind = "handle";
                uint32_t f = e->flags;
                const char* h = (f & GC_ARENA_ESCAPE_DEPENDENT) ? "dependent-handle" :
                                ((f & kEtwGCRootFlagsPinning) ? "pinned-handle" :
                                 ((f & kEtwGCRootFlagsRefCounted) ? "refcounted-handle" :
                                  ((f & kEtwGCRootFlagsWeakRef) ? "weak-handle" : "strong-handle")));
                holder.AppendUTF8(h);
                if (f & GC_ARENA_ESCAPE_SECONDARY)
                {
                    holder.AppendUTF8("(secondary)");
                }
                break;
            }
            case 4:
                kind = "syncblock";
                ArenaAppendType(holder, e->obj_mt);
                break;
            }

            // One write per line (stderr is unbuffered and fprintf may split
            // a line into several writes that other threads' lines interleave).
            SString line;
            // A reference into a scope safe reset decided to reset is a miss.
            line.Printf("%s close=%llu thread=%u kind=%s obj=%s holder=%s%s\n",
                e->miss ? "ARENA MISS" : "ARENA ESCAPE", (unsigned long long)e->close, (unsigned)threadId, kind,
                obj.GetUTF8(), holder.GetUTF8(), more.GetUTF8());
            const UTF8* text = line.GetUTF8();
            fwrite(text, 1, strlen(text), stderr);
        }
        if (dropped > 0)
        {
            SString line;
            line.Printf("ARENA ESCAPE-DROPPED thread=%u count=%d\n", (unsigned)threadId, dropped);
            const UTF8* text = line.GetUTF8();
            fwrite(text, 1, strlen(text), stderr);
        }
        fflush(stderr);
    }
}

#ifdef FEATURE_ARENA_ESCAPE_BARRIER
namespace
{
    // Diagnostics (GCArenaEscapeTrace): one "ARENA STORE-ESCAPE" line per
    // recorded escaping store of the scope that just closed. Preemptive mode.
    void ArenaReportStoreEscapes(ArenaEscapeTraceEntry* entries, MethodDesc** methods, DWORD* offsets, int count, int dropped, uint32_t token)
    {
        static const char* const paths[] = { "jit", "erect", "bulk", "syncblock" };
        DWORD threadId = GetThread()->GetThreadId();
        for (int i = 0; i < count; i++)
        {
            ArenaEscapeTraceEntry* e = &entries[i];
            if (e->path >= ARENA_TRACE_MARK_SWITCH)
            {
                SString mark;
                mark.Printf("ARENA FLOW-MARK token=%u seq=%lld thread=%u kind=%s to=%u before=%p after=%p\n",
                    (unsigned)token, (long long)e->seq, (unsigned)e->thread, (e->path == ARENA_TRACE_MARK_END) ? "end" : "switch",
                    (unsigned)(size_t)e->refMT, e->dst, e->ref);
                const UTF8* markText = mark.GetUTF8();
                fwrite(markText, 1, strlen(markText), stderr);
                continue;
            }
            SString where;
            if (methods[i] != NULL)
            {
                TypeString::AppendMethodInternal(where, methods[i], TypeString::FormatNamespace);
                SString off;
                off.Printf("+0x%x", (unsigned)offsets[i]);
                where.Append(off);
            }
            else
            {
                Dl_info info;
                SString nat;
                if ((e->ret != NULL) && (dladdr(e->ret, &info) != 0) && (info.dli_fname != NULL))
                {
                    const char* name = strrchr(info.dli_fname, '/');
                    nat.Printf("native:%s+0x%llx", (name != NULL) ? name + 1 : info.dli_fname,
                        (unsigned long long)((BYTE*)e->ret - (BYTE*)info.dli_fbase));
                }
                else
                {
                    nat.Printf("native:%p", e->ret);
                }
                where.Append(nat);
            }
            SString stored;
            ArenaAppendType(stored, e->refMT);
            const char* dst;
            char genName[16];
            if (e->dstGen == 0xFF)
            {
                dst = (e->path == ARENA_TRACE_PATH_SYNCBLOCK) ? "syncblock" : "nonheap";
            }
            else if (e->dstEscape != GC_ARENA_ESC_NONE)
            {
                dst = "arena";
            }
            else
            {
                sprintf_s(genName, sizeof(genName), "gen%d", e->dstGen & 3);
                dst = genName;
            }
            SString line;
            line.Printf("ARENA STORE-ESCAPE token=%u seq=%lld thread=%u path=%s first=%d method=%s stored=%s dst=%s ref=%p dstaddr=%p\n",
                (unsigned)token, (long long)e->seq, (unsigned)e->thread, paths[e->path & 3], (e->oldEscape == GC_ARENA_ESC_CLEAN) ? 1 : 0,
                where.GetUTF8(), stored.GetUTF8(), dst, e->ref, e->dst);
            const UTF8* text = line.GetUTF8();
            fwrite(text, 1, strlen(text), stderr);
        }
        if (dropped > 0)
        {
            SString line;
            line.Printf("ARENA STORE-ESCAPE-DROPPED thread=%u count=%d\n", (unsigned)threadId, dropped);
            const UTF8* text = line.GetUTF8();
            fwrite(text, 1, strlen(text), stderr);
        }
        fflush(stderr);
    }
}
#endif // FEATURE_ARENA_ESCAPE_BARRIER

extern "C" void QCALLTYPE GCInterface_ExitArenaScope(QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    gc_arena_escape escapes[GC_ARENA_ESCAPES_MAX];
    ArenaEscapeExtra extra[GC_ARENA_ESCAPES_MAX];
    int escapeCount = 0;
    int dropped = 0;
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    ArenaEscapeTraceEntry trace[ARENA_ESCAPE_TRACE_MAX];
    MethodDesc* traceMethods[ARENA_ESCAPE_TRACE_MAX];
    DWORD traceOffsets[ARENA_ESCAPE_TRACE_MAX];
    int traceCount = 0;
    int traceDropped = 0;
#endif // FEATURE_ARENA_ESCAPE_BARRIER

    {
        GCX_COOP();

        ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
        if (GCHeapUtilities::IsArenaScopeSupported())
        {
            // Safe reset: check this thread's roots and close (see arenaclosecheck.cpp).
            gc_alloc_context* pGCAllocContext = &pEEAllocContext->m_GCAllocContext;
            // Enter back-off: the site that opened the scope, if any (a probe
            // always runs the close check, so that a site can come back).
            INT_PTR openSite = t_arenaOpenSite;
            bool openProbe = t_arenaOpenProbe;
            t_arenaOpenSite = 0;
            if (!ArenaCloseCheck::IsEnabled(pGCAllocContext) ||
                !ArenaCloseCheck::CheckAndExit(pGCAllocContext, (TADDR)openSite, openProbe))
            {
                GCHeapUtilities::GetGCHeap()->ExitArenaScope(pGCAllocContext);
            }
            if (openSite != 0)
            {
                bool reset = GCHeapUtilities::GetGCHeap()->GetArenaCounter(pGCAllocContext, GC_ARENA_LAST_CLOSE_RESET) != 0;
                ArenaBackoffClosed(openSite, openProbe, reset);
            }
            if (!s_arenaEscapesOff)
            {
                escapeCount = GCHeapUtilities::GetGCHeap()->TakeArenaEscapes(
                    pGCAllocContext, escapes, GC_ARENA_ESCAPES_MAX, &dropped);
                if (escapeCount < 0)
                {
                    s_arenaEscapesOff = true;
                    escapeCount = 0;
                }
                else
                {
                    ArenaResolveEscapesCoop(escapes, extra, escapeCount);
                }
            }
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
            if (g_arena_escape_trace != 0)
            {
                // t3/arena-measure: the trace is a global ring read by the flow close; a
                // synchronous scope's exit no longer prints it.
                traceCount = 0;
                for (int i = 0; i < traceCount; i++)
                {
                    traceMethods[i] = NULL;
                    traceOffsets[i] = 0;
                    if (trace[i].path == ARENA_TRACE_PATH_JIT)
                    {
                        EECodeInfo codeInfo((PCODE)trace[i].ret);
                        if (codeInfo.IsValid())
                        {
                            traceMethods[i] = codeInfo.GetMethodDesc();
                            traceOffsets[i] = codeInfo.GetRelOffset();
                        }
                    }
                }
            }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
        }
        pEEAllocContext->UpdateCombinedLimit(ee_alloc_context::IsRandomizedSamplingEnabled());
    }

    if ((escapeCount > 0) || (dropped > 0))
    {
        ArenaReportEscapes(escapes, extra, escapeCount, dropped);
    }
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    if ((traceCount > 0) || (traceDropped > 0))
    {
        ArenaReportStoreEscapes(trace, traceMethods, traceOffsets, traceCount, traceDropped, 0);
    }
#endif // FEATURE_ARENA_ESCAPE_BARRIER

    END_QCALL;
}

// Flow arenas (GCArenaFlow). The switch is an FCall because it runs at every
// ExecutionContext change of a thread while flows are enabled: it only takes
// spin locks held in cooperative mode and never triggers a GC.
FCIMPL1(INT32, GC__ArenaFlowSwitch, UINT32 token)
{
    FCALL_CONTRACT;

    ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    void* before = pEEAllocContext->m_GCAllocContext.alloc_ptr;
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    INT32 result = GCHeapUtilities::GetGCHeap()->ArenaFlowSwitch(&pEEAllocContext->m_GCAllocContext, token, false);
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    if (g_arena_escape_trace != 0)
    {
        ArenaEscapeTraceMark(ARENA_TRACE_MARK_SWITCH, token, before, pEEAllocContext->m_GCAllocContext.alloc_ptr);
    }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    // The GC may have swapped the context's block: the fast path compares
    // against the combined limit.
    pEEAllocContext->UpdateCombinedLimit(ee_alloc_context::IsRandomizedSamplingEnabled());
    return result;
}
FCIMPLEND

#ifdef FEATURE_ARENA_ESCAPE_BARRIER
// t3/arena-measure: the trace sequence number at each flow's begin, by token. The close prints
// the entries since then (exact only when one flow is open at a time).
#define ARENA_FLOW_SEQ_SLOTS 4096
static int64_t s_arenaFlowBeginSeq[ARENA_FLOW_SEQ_SLOTS];
#endif // FEATURE_ARENA_ESCAPE_BARRIER

extern "C" UINT32 QCALLTYPE GCInterface_ArenaFlowBegin(INT64 sizeHint, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    UINT32 token = 0;

    BEGIN_QCALL;

    GCX_COOP();
    if (GCHeapUtilities::IsArenaScopeSupported())
    {
        ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
        token = GCHeapUtilities::GetGCHeap()->ArenaFlowBegin(&pEEAllocContext->m_GCAllocContext, (sizeHint > 0) ? (size_t)sizeHint : 0);
        pEEAllocContext->UpdateCombinedLimit(ee_alloc_context::IsRandomizedSamplingEnabled());
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
        if ((token != 0) && (g_arena_escape_trace != 0))
        {
            VolatileStore(&s_arenaFlowBeginSeq[token % ARENA_FLOW_SEQ_SLOTS], ArenaEscapeTraceSeq());
        }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    }

    END_QCALL;

    return token;
}

extern "C" int QCALLTYPE GCInterface_ArenaFlowSwitchSlow(UINT32 token, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    int result = 0;

    BEGIN_QCALL;

    GCX_COOP();
    if (GCHeapUtilities::IsArenaScopeSupported())
    {
        ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
        void* before = pEEAllocContext->m_GCAllocContext.alloc_ptr;
#endif // FEATURE_ARENA_ESCAPE_BARRIER
        result = GCHeapUtilities::GetGCHeap()->ArenaFlowSwitch(&pEEAllocContext->m_GCAllocContext, token, true);
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
        if (g_arena_escape_trace != 0)
        {
            ArenaEscapeTraceMark(ARENA_TRACE_MARK_SWITCH, token, before, pEEAllocContext->m_GCAllocContext.alloc_ptr);
        }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
        pEEAllocContext->UpdateCombinedLimit(ee_alloc_context::IsRandomizedSamplingEnabled());
    }

    END_QCALL;

    return result;
}

// Closes the flow of token. When the flow was only ever run by this thread,
// its roots are checked first as at a synchronous scope's close (the
// synchronous fast path); otherwise the flow's arena is retired for the next
// GC to decide.
extern "C" int QCALLTYPE GCInterface_ArenaFlowClose(UINT32 token, INT64* bytes, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    *bytes = 0;

    int result = 0;

    BEGIN_QCALL;

#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    NewArrayHolder<ArenaEscapeTraceEntry> trace;
    NewArrayHolder<MethodDesc*> traceMethods;
    NewArrayHolder<DWORD> traceOffsets;
    int traceCount = 0;
    int traceDropped = 0;
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    {
    GCX_COOP();
    if (GCHeapUtilities::IsArenaScopeSupported())
    {
        ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
        gc_alloc_context* pGCAllocContext = &pEEAllocContext->m_GCAllocContext;
        uint32_t flags = 0;
        if (ArenaCloseCheck::IsEnabled(pGCAllocContext))
        {
            flags = ArenaCloseCheck::CheckFlowClose(pGCAllocContext, token);
        }
        size_t flowBytes = 0;
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
        if (g_arena_escape_trace != 0)
        {
            ArenaEscapeTraceMark(ARENA_TRACE_MARK_END, token, pGCAllocContext->alloc_ptr, pGCAllocContext->alloc_ptr);
        }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
        result = GCHeapUtilities::GetGCHeap()->ArenaFlowClose(pGCAllocContext, token, flags, &flowBytes);
        *bytes = (INT64)flowBytes;
        pEEAllocContext->UpdateCombinedLimit(ee_alloc_context::IsRandomizedSamplingEnabled());
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
        if ((g_arena_escape_trace != 0) && (result != 0))
        {
            trace = new ArenaEscapeTraceEntry[ARENA_ESCAPE_FLOW_MAX];
            traceMethods = new MethodDesc*[ARENA_ESCAPE_FLOW_MAX];
            traceOffsets = new DWORD[ARENA_ESCAPE_FLOW_MAX];
            traceCount = ArenaEscapeTraceTake(trace, ARENA_ESCAPE_FLOW_MAX,
                VolatileLoad(&s_arenaFlowBeginSeq[token % ARENA_FLOW_SEQ_SLOTS]), &traceDropped);
            for (int i = 0; i < traceCount; i++)
            {
                EECodeInfo codeInfo((PCODE)trace[i].ret);
                traceMethods[i] = (trace[i].path == ARENA_TRACE_PATH_JIT) && codeInfo.IsValid() ? codeInfo.GetMethodDesc() : NULL;
                traceOffsets[i] = (traceMethods[i] != NULL) ? codeInfo.GetRelOffset() : 0;
            }
        }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    }
    }
#ifdef FEATURE_ARENA_ESCAPE_BARRIER
    if ((g_arena_escape_trace != 0) && (result != 0))
    {
        ArenaReportStoreEscapes(trace, traceMethods, traceOffsets, traceCount, 0, token);
        fprintf(stderr, "ARENA FLOW-CLOSE token=%u reset=%d attached=%d maxattached=%d bytes=%lld escapes=%d lost=%d\n",
            (unsigned)token, (result >> 1) & 1, (result >> 8) & 0xFF, (result >> 16) & 0xFF, (long long)*bytes, traceCount, traceDropped);
        fflush(stderr);
    }
#endif // FEATURE_ARENA_ESCAPE_BARRIER
    result &= 1;

    END_QCALL;

    return result;
}

extern "C" INT64 QCALLTYPE GCInterface_GetArenaCounter(int id, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    INT64 retVal = 0;

    BEGIN_QCALL;

    GCX_COOP();

    if ((id >= ARENA_CNT_BACKOFF_INERT_ENTERS) && (id <= ARENA_CNT_BACKOFF_SITES))
    {
        retVal = InterlockedExchangeAdd64(&s_arenaBackoffCounters[id - ARENA_CNT_BACKOFF_INERT_ENTERS], 0);
    }
    else if (GCHeapUtilities::IsArenaScopeSupported())
    {
        ee_alloc_context* pEEAllocContext = &t_runtime_thread_locals.alloc_context;
        retVal = GCHeapUtilities::GetGCHeap()->GetArenaCounter(&pEEAllocContext->m_GCAllocContext, id);
    }

    END_QCALL;

    return retVal;
}

FCIMPL0(int, GC_GetLastGCPercentTimeInGC)
{
    FCALL_CONTRACT;

    return GCHeapUtilities::GetGCHeap()->GetLastGCPercentTimeInGC();
}
FCIMPLEND

FCIMPL1(UINT64, GC_GetGenerationSize, int gen)
{
    FCALL_CONTRACT;

    return (UINT64)(GCHeapUtilities::GetGCHeap()->GetLastGCGenerationSize(gen));
}
FCIMPLEND

/*================================GetTotalMemory================================
**Action: Returns the total number of bytes in use
**Returns: The total number of bytes in use
**Arguments: None
**Exceptions: None
==============================================================================*/
extern "C" INT64 QCALLTYPE GCInterface_GetTotalMemory(QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    INT64 iRetVal = 0;

    BEGIN_QCALL;

    GCX_COOP();
    iRetVal = (INT64) GCHeapUtilities::GetGCHeap()->GetTotalBytesInUse();

    END_QCALL;

    return iRetVal;
}

/*==============================Collect=========================================
**Action: Collects all generations <= args->generation
**Returns: void
**Arguments: args->generation:  The maximum generation to collect
**Exceptions: Argument exception if args->generation is < 0 or > GetMaxGeneration();
==============================================================================*/
extern "C" void QCALLTYPE GCInterface_Collect(INT32 generation, INT32 mode, CLR_BOOL lowMemoryPressure, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    //We've already checked this in GC.cs, so we'll just assert it here.
    _ASSERTE(generation >= -1);

    //We don't need to check the top end because the GC will take care of that.

    GCX_COOP();
    GCHeapUtilities::GetGCHeap()->GarbageCollect(generation, lowMemoryPressure, mode);

    END_QCALL;
}

extern "C" void* QCALLTYPE GCInterface_GetNextFinalizableObject(QCall::ObjectHandleOnStack pObj, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    PCODE funcPtr = 0;

    BEGIN_QCALL;

    MethodTable *pTargetMT = NULL;
    {
        GCX_COOP();

        OBJECTREF target = FinalizerThread::GetNextFinalizableObject();

        if (target != NULL)
        {
            pObj.Set(target);

            pTargetMT = target->GetMethodTable();
        }
    }

    if (pTargetMT != NULL)
    {
        funcPtr = pTargetMT->GetRestoredSlot(g_pObjectFinalizerMD->GetSlot());
#ifdef FEATURE_PORTABLE_ENTRYPOINTS
        // RunFinalizers invokes the finalizer via the function pointer, so its portable entrypoint must
        // resolve to real code if possible.
        MethodDesc::EnsurePortableEntryPointIsCallableFromR2R(funcPtr);
#endif // FEATURE_PORTABLE_ENTRYPOINTS
    }

    END_QCALL;

    return (void*)funcPtr;
}

/*==========================WaitForPendingFinalizers============================
**Action: Run all Finalizers that haven't been run.
**Arguments: None
**Exceptions: None
==============================================================================*/
extern "C" void QCALLTYPE GCInterface_WaitForPendingFinalizers(QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    FinalizerThread::FinalizerThreadWait();

    END_QCALL;
}


/*===============================GetMaxGeneration===============================
**Action: Returns the largest GC generation
**Returns: The largest GC Generation
**Arguments: None
**Exceptions: None
==============================================================================*/
FCIMPL0(int, GC_GetMaxGeneration)
{
    FCALL_CONTRACT;

    return(INT32)GCHeapUtilities::GetGCHeap()->GetMaxGeneration();
}
FCIMPLEND

/*===============================IsServerGC===============================
**Action: Returns true if the garbage collector is a server GC
**Returns: True if server GC, false otherwise
**Arguments: None
**Exceptions: None
==============================================================================*/
FCIMPL0(FC_BOOL_RET, GCSettings_get_IsServerGC)
{
    FCALL_CONTRACT;

    FC_RETURN_BOOL(GCHeapUtilities::IsServerHeap());
}
FCIMPLEND

/*===============================GetAllocatedBytesForCurrentThread===============================
**Action: Computes the allocated bytes so far on the current thread
**Returns: The allocated bytes so far on the current thread
**Arguments: None
**Exceptions: None
==============================================================================*/
FCIMPL0(INT64, GC_GetAllocatedBytesForCurrentThread)
{
    FCALL_CONTRACT;

    INT64 currentAllocated = 0;
    Thread *pThread = GetThread();
    gc_alloc_context* ac = &t_runtime_thread_locals.alloc_context.m_GCAllocContext;
    currentAllocated = ac->alloc_bytes + ac->alloc_bytes_uoh - (ac->alloc_limit - ac->alloc_ptr);

    return currentAllocated;
}
FCIMPLEND

/*===============================AllocateNewArray===============================
**Action: Allocates a new array object. Allows passing extra flags
**Arguments: typeHandlePtr -> TypeHandle pointer of array,
**           length -> Number of elements,
**           flags -> Flags that impact allocated memory,
**           ret -> The allocated array.
**Exceptions: IDS_EE_ARRAY_DIMENSIONS_EXCEEDED when size is too large. OOM if can't allocate.
==============================================================================*/
extern "C" void QCALLTYPE GCInterface_AllocateNewArray(void* typeHandlePtr, INT32 length, INT32 flags, QCall::ObjectHandleOnStack ret, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;
    _ASSERTE(typeHandlePtr != NULL);

    BEGIN_QCALL;

    GCX_COOP();

    TypeHandle typeHandle = TypeHandle::FromPtr(typeHandlePtr);
    _ASSERTE(typeHandle.IsArray());

    //Only the following flags are used by GC.cs, so we'll just assert it here.
    _ASSERTE((flags & ~(GC_ALLOC_ZEROING_OPTIONAL | GC_ALLOC_PINNED_OBJECT_HEAP)) == 0);
    ret.Set(AllocateSzArray(typeHandle, length, (GC_ALLOC_FLAGS)flags));

    END_QCALL;
}

FCIMPL0(INT64, GC_GetTotalAllocatedBytesApproximate)
{
    FCALL_CONTRACT;

#ifdef TARGET_64BIT
    uint64_t unused_bytes = Thread::dead_threads_non_alloc_bytes;
#else
    // As it could be noticed we read 64bit values that may be concurrently updated.
    // Such reads are not guaranteed to be atomic on 32bit so extra care should be taken.
    uint64_t unused_bytes = InterlockedCompareExchange64((LONG64*)& Thread::dead_threads_non_alloc_bytes, 0, 0);
#endif

    uint64_t allocated_bytes = GCHeapUtilities::GetGCHeap()->GetTotalAllocatedBytes() - unused_bytes;

    // highest reported allocated_bytes. We do not want to report a value less than that even if unused_bytes has increased.
    static uint64_t high_watermark;

    uint64_t current_high = high_watermark;
    while (allocated_bytes > current_high)
    {
        uint64_t orig = InterlockedCompareExchange64((LONG64*)& high_watermark, allocated_bytes, current_high);
        if (orig == current_high)
            return allocated_bytes;

        current_high = orig;
    }

    return current_high;
}
FCIMPLEND;

extern "C" INT64 QCALLTYPE GCInterface_GetTotalAllocatedBytesPrecise(QCallExceptionStatus* qcallError)
{
    INT64 allocated = 0;

    BEGIN_QCALL;

    GCX_COOP();

    // We need to suspend/restart the EE to get each thread's
    // non-allocated memory from their allocation contexts

    ThreadSuspend::SuspendEE(ThreadSuspend::SUSPEND_OTHER);

    allocated = GCHeapUtilities::GetGCHeap()->GetTotalAllocatedBytes() - Thread::dead_threads_non_alloc_bytes;

    bool arenaScopes = GCHeapUtilities::IsArenaScopeSupported();
    for (Thread *pThread = ThreadStore::GetThreadList(NULL); pThread; pThread = ThreadStore::GetThreadList(pThread))
    {
        gc_alloc_context* ac = pThread->GetAllocContext();
        if (ac != nullptr)
        {
            allocated -= ac->alloc_limit - ac->alloc_ptr;
            if (arenaScopes)
            {
                // An arena size-hint block is not in the total until it is retired.
                allocated += GCHeapUtilities::GetGCHeap()->GetArenaCounter(ac, GC_ARENA_UNCHARGED_BYTES);
                // Nor is the unused part of the quantum an open scope parked.
                allocated -= GCHeapUtilities::GetGCHeap()->GetArenaCounter(ac, GC_ARENA_PARKED_UNUSED_BYTES);
            }
        }
    }

    ThreadSuspend::RestartEE(true /* SuspendSucceeded */);

    END_QCALL;

    return allocated;
}


/*===============================RegisterFrozenSegment===============================
**Action: Registers the frozen segment
**Returns: segment_handle
**Arguments: args-> pointer to section, size of section
**Exceptions: None
==============================================================================*/
extern "C" void* QCALLTYPE GCInterface_RegisterFrozenSegment(void* pSection, SIZE_T sizeSection, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    void* retVal = nullptr;

    BEGIN_QCALL;

    _ASSERTE(pSection != nullptr);
    _ASSERTE(sizeSection > 0);

    GCX_COOP();

    segment_info seginfo;
    seginfo.pvMem           = pSection;
    seginfo.ibFirstObject   = sizeof(ObjHeader);
    seginfo.ibAllocated     = sizeSection;
    seginfo.ibCommit        = seginfo.ibAllocated;
    seginfo.ibReserved      = seginfo.ibAllocated;

    retVal = (void*)GCHeapUtilities::GetGCHeap()->RegisterFrozenSegment(&seginfo);

    END_QCALL;

    return retVal;
}

/*===============================UnregisterFrozenSegment===============================
**Action: Unregisters the frozen segment
**Returns: void
**Arguments: args-> segment handle
**Exceptions: None
==============================================================================*/
extern "C" void QCALLTYPE GCInterface_UnregisterFrozenSegment(void* segment, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    _ASSERTE(segment != nullptr);

    GCX_COOP();

    GCHeapUtilities::GetGCHeap()->UnregisterFrozenSegment((segment_handle)segment);

    END_QCALL;
}


/*==============================SuppressFinalize================================
**Action: Indicate that an object's finalizer should not be run by the system
**Arguments: Object of interest
**Exceptions: None
==============================================================================*/
FCIMPL1(void, GC_SuppressFinalizeInternal, Object *obj)
{
    FCALL_CONTRACT;

    _ASSERTE(obj->GetMethodTable ()->HasFinalizer());
    GCHeapUtilities::GetGCHeap()->SetFinalizationRun(obj);
}
FCIMPLEND


/*============================ReRegisterForFinalize==============================
**Action: Indicate that an object's finalizer should be run by the system.
**Arguments: Object of interest
**Exceptions: None
==============================================================================*/
extern "C" void QCALLTYPE GCInterface_ReRegisterForFinalize(QCall::ObjectHandleOnStack pObj, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    GCX_COOP();

    // Checked by the caller
    _ASSERTE(pObj.Get() != NULL);
    _ASSERTE(pObj.Get()->GetMethodTable()->HasFinalizer());

    if (!GCHeapUtilities::GetGCHeap()->RegisterForFinalization(-1, OBJECTREFToObject(pObj.Get())))
    {
        ThrowOutOfMemory();
    }
    END_QCALL;
}

extern "C" void QCALLTYPE GCInterface_EnumerateConfigurationValues(void* configurationContext, EnumerateConfigurationValuesCallback callback, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;
    GCInterface::EnumerateConfigurationValues(configurationContext, callback);
    END_QCALL;
}

void GCInterface::EnumerateConfigurationValues(void* configurationContext, EnumerateConfigurationValuesCallback callback)
{
    CONTRACTL
    {
        STANDARD_VM_CHECK;
        PRECONDITION(configurationContext != nullptr);
        PRECONDITION(callback != nullptr);
    }
    CONTRACTL_END;

    IGCHeap* pHeap = GCHeapUtilities::GetGCHeap();
    pHeap->EnumerateConfigurationValues(configurationContext, callback);
}

GCHeapHardLimitInfo g_gcHeapHardLimitInfo;
bool g_gcHeapHardLimitInfoSpecified = false;

extern "C" int QCALLTYPE GCInterface_RefreshMemoryLimit(GCHeapHardLimitInfo heapHardLimitInfo, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    int result = 0;

    BEGIN_QCALL;

    g_gcHeapHardLimitInfo = heapHardLimitInfo;
    g_gcHeapHardLimitInfoSpecified = true;
    result = GCInterface::RefreshMemoryLimit();
    END_QCALL;

    return result;
}

int GCInterface::RefreshMemoryLimit()
{
    STANDARD_VM_CONTRACT;

    return GCHeapUtilities::GetGCHeap()->RefreshMemoryLimit();
}

extern "C" enable_no_gc_region_callback_status QCALLTYPE GCInterface_EnableNoGCRegionCallback(NoGCRegionCallbackFinalizerWorkItem* callback, INT64 totalSize, QCallExceptionStatus* qcallError)
{
    enable_no_gc_region_callback_status status = enable_no_gc_region_callback_status::succeed;
    QCALL_CONTRACT;

    BEGIN_QCALL;
    status = GCInterface::EnableNoGCRegionCallback(callback, totalSize);
    END_QCALL;
    return status;
}

enable_no_gc_region_callback_status GCInterface::EnableNoGCRegionCallback(NoGCRegionCallbackFinalizerWorkItem* callback, INT64 totalSize)
{
    STANDARD_VM_CONTRACT;

    return GCHeapUtilities::GetGCHeap()->EnableNoGCRegionCallback(callback, totalSize);
}

extern "C" uint64_t QCALLTYPE GCInterface_GetGenerationBudget(int generation, QCallExceptionStatus* qcallError)
{
    uint64_t result = 0;
    QCALL_CONTRACT;

    BEGIN_QCALL;
    result = GCInterface::GetGenerationBudget(generation);
    END_QCALL;

    return result;
}

uint64_t GCInterface::GetGenerationBudget(int generation)
{
    STANDARD_VM_CONTRACT;

    return GCHeapUtilities::GetGCHeap()->GetGenerationBudget(generation);
}

//
// EnvironmentNative
//
extern "C" VOID QCALLTYPE Environment_Exit(INT32 exitcode, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    // The exit code for the process is communicated in one of two ways.  If the
    // entrypoint returns an 'int' we take that.  Otherwise we take a latched
    // process exit code.  This can be modified by the app via setting
    // Environment's ExitCode property.
    SetLatchedExitCode(exitcode);

    ForceEEShutdown();

    END_QCALL;
}

FCIMPL1(VOID,Environment_set_ExitCode,INT32 exitcode)
{
    FCALL_CONTRACT;

    // The exit code for the process is communicated in one of two ways.  If the
    // entrypoint returns an 'int' we take that.  Otherwise we take a latched
    // process exit code.  This can be modified by the app via setting
    // Environment's ExitCode property.
    SetLatchedExitCode(exitcode);
}
FCIMPLEND

FCIMPL0(INT32, Environment_get_ExitCode)
{
    FCALL_CONTRACT;

    // Return whatever has been latched so far.  This is uninitialized to 0.
    return GetLatchedExitCode();
}
FCIMPLEND

extern "C" INT32 QCALLTYPE Environment_GetProcessorCount(QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    INT32 processorCount = 0;

    BEGIN_QCALL;

    processorCount = GetCurrentProcessCpuCount();

    END_QCALL;

    return processorCount;
}

struct FindFailFastCallerStruct {
    StackCrawlMark* pStackMark;
    UINT_PTR        retAddress;
};

// This method is called by the GetMethod function and will crawl backward
//  up the stack for integer methods.
static StackWalkAction FindFailFastCallerCallback(CrawlFrame* frame, VOID* data) {
    CONTRACTL
    {
        NOTHROW;
        GC_NOTRIGGER;
        MODE_ANY;
    }
    CONTRACTL_END;

    FindFailFastCallerStruct* pFindCaller = (FindFailFastCallerStruct*) data;

    // The check here is between the address of a local variable
    // (the stack mark) and a pointer to the EIP for a frame
    // (which is actually the pointer to the return address to the
    // function from the previous frame). So we'll actually notice
    // which frame the stack mark was in one frame later. This is
    // fine since we only implement LookForMyCaller.
    _ASSERTE(*pFindCaller->pStackMark == LookForMyCaller);
    if (!frame->IsInCalleesFrames(pFindCaller->pStackMark))
        return SWA_CONTINUE;

    pFindCaller->retAddress = GetControlPC(frame->GetRegisterSet());
    return SWA_ABORT;
}

static thread_local int8_t alreadyFailing = 0;

extern "C" void QCALLTYPE Environment_FailFast(QCall::StackCrawlMarkHandle mark, PCWSTR message, QCall::ObjectHandleOnStack exception, PCWSTR errorSource, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    GCX_COOP();

    FindFailFastCallerStruct findCallerData;
    findCallerData.pStackMark = mark;
    findCallerData.retAddress = 0;
    GetThread()->StackWalkFrames(FindFailFastCallerCallback, &findCallerData, FUNCTIONSONLY | QUICKUNWIND);

    if (message == NULL || message[0] == W('\0'))
    {
        OutputDebugString(W("CLR: Managed code called FailFast without specifying a reason.\r\n"));
    }
    else
    {
        OutputDebugString(W("CLR: Managed code called FailFast.\r\n"));
        OutputDebugString(message);
        OutputDebugString(W("\r\n"));
    }

    LPCWSTR argExceptionString = NULL;
    StackSString msg;
    // Because Environment_FailFast should kill the process, any subsequent calls are likely nested call from managed while formatting the exception message or the stack trace.
    // Only collect exception string if this is the first attempt to fail fast on this thread.
    alreadyFailing++;
    if (alreadyFailing != 1)
    {
        argExceptionString = W("Environment.FailFast called recursively.");
    }
    else if (exception.Get() != NULL)
    {
        GetExceptionMessage(exception.Get(), msg);
        argExceptionString = msg.GetUnicode();
    }

    Thread *pThread = GetThread();

#ifndef TARGET_UNIX
    // If we have the exception object, then try to setup
    // the watson bucket if it has any details.
    // On CoreCLR, Watson may not be enabled. Thus, we should
    // skip this, if required.
    if (IsWatsonEnabled())
    {
        if ((exception.Get() == NULL) || !SetupWatsonBucketsForFailFast((EXCEPTIONREF)exception.Get()))
        {
            PTR_EHWatsonBucketTracker pUEWatsonBucketTracker = pThread->GetExceptionState()->GetUEWatsonBucketTracker();
            _ASSERTE(pUEWatsonBucketTracker != NULL);
            pUEWatsonBucketTracker->SaveIpForWatsonBucket(findCallerData.retAddress);
            pUEWatsonBucketTracker->CaptureUnhandledInfoForWatson(TypeOfReportedError::FatalError, pThread, NULL);
            if (pUEWatsonBucketTracker->RetrieveWatsonBuckets() == NULL)
            {
                pUEWatsonBucketTracker->ClearWatsonBucketDetails();
            }
        }
    }
#endif // !TARGET_UNIX

    // stash the user-provided exception object. this will be used as
    // the inner exception object to the FatalExecutionEngineException.
    if (exception.Get() != NULL)
        pThread->SetLastThrownObject(exception.Get());

    EEPolicy::HandleFatalError(COR_E_FAILFAST, findCallerData.retAddress, message, NULL, errorSource, argExceptionString);

    END_QCALL;
}

//
// ObjectNative
//
extern "C" INT32 QCALLTYPE ObjectNative_GetHashCodeSlow(QCall::ObjectHandleOnStack objHandle, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    INT32 idx = 0;

    BEGIN_QCALL;

    GCX_COOP();

    _ASSERTE(objHandle.Get() != NULL);
    idx = objHandle.Get()->GetHashCodeEx();

    END_QCALL;

    return idx;
}

FCIMPL1(INT32, RuntimeHelpers_TryGetHashCode, Object* obj)
{
    FCALL_CONTRACT;

    if (obj == NULL)
        return 0;

    OBJECTREF objRef = ObjectToOBJECTREF(obj);
    return objRef->TryGetHashCode();
}
FCIMPLEND

FCIMPL2(FC_BOOL_RET, RuntimeHelpers_ContentEquals, Object *pThisRef, Object *pCompareRef)
{
    FCALL_CONTRACT;

    // Should be ensured by caller
    _ASSERTE(pThisRef != NULL);
    _ASSERTE(pCompareRef != NULL);
    _ASSERTE(pThisRef->GetMethodTable() == pCompareRef->GetMethodTable());

    MethodTable *pThisMT = pThisRef->GetMethodTable();

    // Compare the contents
    BOOL ret = memcmp(
        pThisRef->GetData(),
        pCompareRef->GetData(),
        pThisMT->GetNumInstanceFieldBytes()) == 0;

    FC_RETURN_BOOL(ret);
}
FCIMPLEND

extern "C" void QCALLTYPE ObjectNative_AllocateUninitializedClone(QCall::ObjectHandleOnStack objHandle, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BEGIN_QCALL;

    GCX_COOP();

    OBJECTREF refClone = objHandle.Get();
    _ASSERTE(refClone != NULL); // Should be handled at managed side
    MethodTable* pMT = refClone->GetMethodTable();

    // assert that String has overloaded the Clone() method
    _ASSERTE(pMT != g_pStringClass);

    if (pMT->IsArray())
    {
        objHandle.Set(DupArrayForCloning((BASEARRAYREF)refClone));
    }
    else
    {
        // We don't need to call the <cinit> because we know
        //  that it has been called....(It was called before this was created)
        objHandle.Set(AllocateObject(pMT));
    }

    END_QCALL;
}

//
//
// COMInterlocked
//

#include <optsmallperfcritical.h>

FCIMPL2(INT32,Interlocked_Exchange32, INT32 *location, INT32 value)
{
    FCALL_CONTRACT;

    return InterlockedExchange((LONG *) location, value);
}
FCIMPLEND

FCIMPL2_IV(INT64,Interlocked_Exchange64, INT64 *location, INT64 value)
{
    FCALL_CONTRACT;

    return InterlockedExchange64((INT64 *) location, value);
}
FCIMPLEND

FCIMPL3(INT32, Interlocked_CompareExchange32, INT32* location, INT32 value, INT32 comparand)
{
    FCALL_CONTRACT;

    return InterlockedCompareExchange((LONG*)location, value, comparand);
}
FCIMPLEND

#ifdef TARGET_WASMARCH
extern "C" decltype(Interlocked_CompareExchange32) Interlocked_CompareExchange32Pointer
    __attribute__((alias("Interlocked_CompareExchange32")));
#endif // TARGET_WASMARCH

FCIMPL3_IVV(INT64, Interlocked_CompareExchange64, INT64* location, INT64 value, INT64 comparand)
{
    FCALL_CONTRACT;

    return InterlockedCompareExchange64((INT64*)location, value, comparand);
}
FCIMPLEND

FCIMPL2(LPVOID,Interlocked_ExchangeObject, LPVOID*location, LPVOID value)
{
    FCALL_CONTRACT;

    LPVOID ret = InterlockedExchangeT(location, value);
#ifdef _DEBUG
    Thread::ObjectRefAssign((OBJECTREF *)location);
#endif
    ErectWriteBarrier((OBJECTREF*) location, ObjectToOBJECTREF((Object*) value));
    return ret;
}
FCIMPLEND

FCIMPL3(LPVOID,Interlocked_CompareExchangeObject, LPVOID *location, LPVOID value, LPVOID comparand)
{
    FCALL_CONTRACT;

    // <TODO>@todo: only set ref if is updated</TODO>
    LPVOID ret = InterlockedCompareExchangeT(location, value, comparand);
    if (ret == comparand) {
#ifdef _DEBUG
        Thread::ObjectRefAssign((OBJECTREF *)location);
#endif
        ErectWriteBarrier((OBJECTREF*) location, ObjectToOBJECTREF((Object*) value));
    }
    return ret;
}
FCIMPLEND

FCIMPL2(INT32,Interlocked_ExchangeAdd32, INT32 *location, INT32 value)
{
    FCALL_CONTRACT;

    return InterlockedExchangeAdd((LONG *) location, value);
}
FCIMPLEND

FCIMPL2_IV(INT64,Interlocked_ExchangeAdd64, INT64 *location, INT64 value)
{
    FCALL_CONTRACT;

    return InterlockedExchangeAdd64((INT64 *) location, value);
}
FCIMPLEND

#include <optdefault.h>

static BOOL HasOverriddenMethod(MethodTable* mt, MethodTable* classMT, WORD methodSlot)
{
    CONTRACTL{
        THROWS;
        GC_NOTRIGGER;
        MODE_ANY;
    } CONTRACTL_END;

    _ASSERTE(mt != NULL);
    _ASSERTE(classMT != NULL);
    _ASSERTE(methodSlot != 0);

    PCODE actual = mt->GetRestoredSlot(methodSlot);
    PCODE base = classMT->GetRestoredSlot(methodSlot);

    if (actual == base)
    {
        return FALSE;
    }

    // If CoreLib is JITed, the slots can be patched and thus we need to compare the actual MethodDescs
    // to detect match reliably
    if (NonVirtualEntry2MethodDesc(actual) == NonVirtualEntry2MethodDesc(base))
    {
        return FALSE;
    }

    return TRUE;
}

BOOL CanCompareBitsOrUseFastGetHashCode(MethodTable* mt)
{
    CONTRACTL
    {
        THROWS;
        GC_TRIGGERS;
        MODE_ANY;
    } CONTRACTL_END;

    _ASSERTE(mt != NULL);

    if (mt->HasCheckedCanCompareBitsOrUseFastGetHashCode())
    {
        return mt->CanCompareBitsOrUseFastGetHashCode();
    }

    if (mt->ContainsGCPointers()
        || mt->IsNotTightlyPacked()
        || mt->GetClass()->IsInlineArray())
    {
        mt->SetHasCheckedCanCompareBitsOrUseFastGetHashCode();
        return FALSE;
    }

    MethodTable* valueTypeMT = CoreLibBinder::GetClass(CLASS__VALUE_TYPE);
    WORD slotEquals = CoreLibBinder::GetMethod(METHOD__VALUE_TYPE__EQUALS)->GetSlot();
    WORD slotGetHashCode = CoreLibBinder::GetMethod(METHOD__VALUE_TYPE__GET_HASH_CODE)->GetSlot();

    // Check the input type.
    if (HasOverriddenMethod(mt, valueTypeMT, slotEquals)
        || HasOverriddenMethod(mt, valueTypeMT, slotGetHashCode))
    {
        mt->SetHasCheckedCanCompareBitsOrUseFastGetHashCode();

        // If overridden Equals or GetHashCode found, stop searching further.
        return FALSE;
    }

    BOOL canCompareBitsOrUseFastGetHashCode = TRUE;

    // The type itself did not override Equals or GetHashCode, go for its fields.
    ApproxFieldDescIterator iter = ApproxFieldDescIterator(mt, ApproxFieldDescIterator::INSTANCE_FIELDS);
    for (FieldDesc* pField = iter.Next(); pField != NULL; pField = iter.Next())
    {
        if (pField->GetFieldType() == ELEMENT_TYPE_VALUETYPE)
        {
            // Check current field type.
            MethodTable* fieldMethodTable = pField->GetApproxFieldTypeHandleThrowing().GetMethodTable();
            if (!CanCompareBitsOrUseFastGetHashCode(fieldMethodTable))
            {
                canCompareBitsOrUseFastGetHashCode = FALSE;
                break;
            }
        }
        else if (pField->GetFieldType() == ELEMENT_TYPE_R8
                || pField->GetFieldType() == ELEMENT_TYPE_R4)
        {
            // We have double/single field, cannot compare in fast path.
            canCompareBitsOrUseFastGetHashCode = FALSE;
            break;
        }
    }

    // We've gone through all instance fields. It's time to cache the result.
    // Note SetCanCompareBitsOrUseFastGetHashCode(BOOL) ensures the checked flag
    // and canCompare flag being set atomically to avoid race.
    mt->SetCanCompareBitsOrUseFastGetHashCode(canCompareBitsOrUseFastGetHashCode);

    return canCompareBitsOrUseFastGetHashCode;
}

extern "C" BOOL QCALLTYPE MethodTable_CanCompareBitsOrUseFastGetHashCode(MethodTable* mt, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BOOL ret = FALSE;

    BEGIN_QCALL;

    if (mt->GetClass()->IsInlineArray())
        COMPlusThrow(kNotSupportedException, W("NotSupported_InlineArrayEqualsGetHashCode"));

    ret = CanCompareBitsOrUseFastGetHashCode(mt);

    END_QCALL;

    return ret;
}

enum ValueTypeHashCodeStrategy
{
    None,
    ReferenceField,
    DoubleField,
    SingleField,
    FastGetHashCode,
    ValueTypeOverride,
};

static ValueTypeHashCodeStrategy GetHashCodeStrategy(MethodTable* mt, QCall::ObjectHandleOnStack objHandle, UINT32* fieldOffset, UINT32* fieldSize, MethodTable** fieldMTOut)
{
    STANDARD_VM_CONTRACT;

    // Should be handled by caller
    _ASSERTE(!mt->CanCompareBitsOrUseFastGetHashCode());

    ValueTypeHashCodeStrategy ret = ValueTypeHashCodeStrategy::None;

    // Grab the first non-null field and return its hash code or 'it' as hash code
    ApproxFieldDescIterator fdIterator(mt, ApproxFieldDescIterator::INSTANCE_FIELDS);

    FieldDesc *field;
    while ((field = fdIterator.Next()) != NULL)
    {
        _ASSERTE(!field->IsRVA());
        if (field->IsObjRef())
        {
            GCX_COOP();
            // if we get an object reference we get the hash code out of that
            if (*(Object**)((BYTE *)objHandle.Get()->UnBox() + *fieldOffset + field->GetOffsetUnsafe()) != NULL)
            {
                *fieldOffset += field->GetOffsetUnsafe();
                ret = ValueTypeHashCodeStrategy::ReferenceField;
            }
            else
            {
                // null object reference, try next
                continue;
            }
        }
        else
        {
            CorElementType fieldType = field->GetFieldType();
            if (fieldType == ELEMENT_TYPE_R8)
            {
                *fieldOffset += field->GetOffsetUnsafe();
                ret = ValueTypeHashCodeStrategy::DoubleField;
            }
            else if (fieldType == ELEMENT_TYPE_R4)
            {
                *fieldOffset += field->GetOffsetUnsafe();
                ret = ValueTypeHashCodeStrategy::SingleField;
            }
            else if (fieldType != ELEMENT_TYPE_VALUETYPE)
            {
                *fieldOffset += field->GetOffsetUnsafe();
                *fieldSize = field->LoadSize();
                ret = ValueTypeHashCodeStrategy::FastGetHashCode;
            }
            else
            {
                // got another value type. Get the type
                // The type itself may be generic. We need to get the instantiated
                // type for the field to properly call its method.
                TypeHandle fieldTH = field->GetExactFieldType(TypeHandle(mt));
                _ASSERTE(!fieldTH.IsNull());
                _ASSERTE(!fieldTH.IsSharedByGenericInstantiations());
                MethodTable* fieldMT = fieldTH.GetMethodTable();
                if (CanCompareBitsOrUseFastGetHashCode(fieldMT))
                {
                    *fieldOffset += field->GetOffsetUnsafe();
                    *fieldSize = field->LoadSize();
                    ret = ValueTypeHashCodeStrategy::FastGetHashCode;
                }
                else if (HasOverriddenMethod(fieldMT,
                                             CoreLibBinder::GetClass(CLASS__VALUE_TYPE),
                                             CoreLibBinder::GetMethod(METHOD__VALUE_TYPE__GET_HASH_CODE)->GetSlot()))
                {
                    *fieldOffset += field->GetOffsetUnsafe();
                    *fieldMTOut = fieldMT;
                    ret = ValueTypeHashCodeStrategy::ValueTypeOverride;
                }
                else
                {
                    *fieldOffset += field->GetOffsetUnsafe();
                    ret = GetHashCodeStrategy(fieldMT, objHandle, fieldOffset, fieldSize, fieldMTOut);
                }
            }
        }
        break;
    }

    return ret;
}

extern "C" INT32 QCALLTYPE ValueType_GetHashCodeStrategy(MethodTable* mt, QCall::ObjectHandleOnStack objHandle, UINT32* fieldOffset, UINT32* fieldSize, MethodTable** fieldMT, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    *fieldOffset = 0;
    *fieldSize = 0;
    *fieldMT = NULL;

    ValueTypeHashCodeStrategy ret = ValueTypeHashCodeStrategy::None;

    BEGIN_QCALL;

    ret = GetHashCodeStrategy(mt, objHandle, fieldOffset, fieldSize, fieldMT);

    END_QCALL;

    return ret;
}

FCIMPL1(UINT32, MethodTable_GetNumInstanceFieldBytes, MethodTable* mt)
{
    FCALL_CONTRACT;
    return mt->GetNumInstanceFieldBytes();
}
FCIMPLEND

FCIMPL1(CorElementType, MethodTable_GetPrimitiveCorElementType, MethodTable* mt)
{
    FCALL_CONTRACT;

    _ASSERTE(mt->IsPrimitive());

    // MethodTable::GetInternalCorElementType has unnecessary overhead for primitives and enums
    // Call EEClass::GetInternalCorElementType directly to avoid it
    return mt->GetClass()->GetInternalCorElementType();
}
FCIMPLEND

FCIMPL2(MethodTable*, MethodTable_GetMethodTableMatchingParentClass, MethodTable *mt, MethodTable* parent)
{
    FCALL_CONTRACT;

    return mt->GetMethodTableMatchingParentClass(parent);
}
FCIMPLEND

FCIMPL1(OBJECTHANDLE, MethodTable_GetLoaderAllocatorHandle, MethodTable *mt)
{
    FCALL_CONTRACT;

    return mt->GetLoaderAllocatorObjectHandle();
}
FCIMPLEND

extern "C" BOOL QCALLTYPE MethodTable_AreTypesEquivalent(MethodTable* mta, MethodTable* mtb, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BOOL bResult = FALSE;

    BEGIN_QCALL;

    bResult = mta->IsEquivalentTo(mtb);

    END_QCALL;

    return bResult;
}

extern "C" BOOL QCALLTYPE TypeHandle_CanCastTo_NoCacheLookup(void* fromTypeHnd, void* toTypeHnd, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;

    BOOL ret = false;

    BEGIN_QCALL;

    // Cache lookup and trivial cases are already handled at managed side. Call the uncached versions directly.
    _ASSERTE(fromTypeHnd != toTypeHnd);

    GCX_COOP();

    TypeHandle fromTH = TypeHandle::FromPtr(fromTypeHnd);
    TypeHandle toTH = TypeHandle::FromPtr(toTypeHnd);

    if (fromTH.IsTypeDesc())
    {
        ret = fromTH.AsTypeDesc()->CanCastTo(toTH, NULL);
    }
    else
    {
        ret = fromTH.AsMethodTable()->CanCastTo(toTH.AsMethodTable(), NULL);
    }

    END_QCALL;

    return ret;
}

extern "C" INT32 QCALLTYPE TypeHandle_GetCorElementType(void* typeHnd)
{
    QCALL_CONTRACT_NO_GC_TRANSITION;

    return (INT32)TypeHandle::FromPtr(typeHnd).GetSignatureCorElementType();
}

static bool HasOverriddenStreamMethod(MethodTable* streamMT, MethodTable* pMT, WORD slot)
{
    CONTRACTL
    {
        STANDARD_VM_CHECK;
        PRECONDITION(streamMT != NULL);
        PRECONDITION(pMT != NULL);
    } CONTRACTL_END;

    PCODE actual = pMT->GetRestoredSlot(slot);
    PCODE base = streamMT->GetRestoredSlot(slot);

    // If the PCODEs match, then there is no override.
    if (actual == base)
        return false;

    // If CoreLib is JITed, the slots can be patched and thus we need to compare
    // the actual MethodDescs to detect match reliably.
    return NonVirtualEntry2MethodDesc(actual) != NonVirtualEntry2MethodDesc(base);
}

extern "C" BOOL QCALLTYPE Stream_HasOverriddenSlow(MethodTable* pMT, BOOL isRead, QCallExceptionStatus* qcallError)
{
    QCALL_CONTRACT;
    _ASSERTE(pMT != NULL);

    BOOL readOverride = FALSE;
    BOOL writeOverride = FALSE;

    BEGIN_QCALL;

    MethodTable* pStreamMT = CoreLibBinder::GetClass(CLASS__STREAM);
    WORD slotBeginRead = CoreLibBinder::GetMethod(METHOD__STREAM__BEGIN_READ)->GetSlot();
    WORD slotEndRead = CoreLibBinder::GetMethod(METHOD__STREAM__END_READ)->GetSlot();
    WORD slotBeginWrite = CoreLibBinder::GetMethod(METHOD__STREAM__BEGIN_WRITE)->GetSlot();
    WORD slotEndWrite = CoreLibBinder::GetMethod(METHOD__STREAM__END_WRITE)->GetSlot();

    // Check the current MethodTable for Stream overrides and set state on the MethodTable.
    readOverride = HasOverriddenStreamMethod(pStreamMT, pMT, slotBeginRead) || HasOverriddenStreamMethod(pStreamMT, pMT, slotEndRead);
    writeOverride = HasOverriddenStreamMethod(pStreamMT, pMT, slotBeginWrite) || HasOverriddenStreamMethod(pStreamMT, pMT, slotEndWrite);
    pMT->GetAuxiliaryDataForWrite()->SetStreamOverrideState(readOverride, writeOverride);

    END_QCALL;

    return isRead ? readOverride : writeOverride;
}
