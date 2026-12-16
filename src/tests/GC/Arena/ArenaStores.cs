// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): a catalogue of every kind of store of
// an object reference that real C# code can perform, used to check two
// properties of arena scopes.
//
//   young   An object D is allocated in an open scope's region. A reference to
//           a young ordinary object Y (not in any arena) is stored into D. A GC
//           that runs while the scope is open must keep Y alive and, if it
//           moves Y, update the slot in D. Every GC folds every open scope
//           that holds objects before it marks, so D is then an ordinary gen0
//           object; the catalogue keeps every store path checked against
//           that, and is the list a later change that kept open scopes in
//           place across a GC would have to cover again.
//
//   outside A reference to an arena object A is stored somewhere outside its
//           region. When the scope closes the runtime must fold it (hand the
//           region to the ordinary heap) so the holder still reads the right
//           contents. A reset in that situation is a use-after-free.
//
// Each case names one store kind and runs the two directions where the
// operation allows them. Every line looks like
//
//   CASE <group>/<name> dir=<young|outside> d-in-arena=<yes|no>
//        gc-folded=<yes|no|n/a> closed=<reset|fold|n/a>
//        read=<ok|WRONG|exception:Type> :: <variant or note>
//
// followed by SUMMARY and PASS (exit 100) or FAIL (exit 1).
//
// How the three evidence fields are decided, from the counters the other arena
// tests use (ids in src/coreclr/gc/gcpriv.h):
//
//   d-in-arena  The scope entry returned true, counter 0 (open on context) is
//               1, and the arena object's memory came from the scope: either
//               the enter handed out the scope's first quantum in its cached
//               region (counter 75 grew across the enter; the arena object is
//               the scope's first allocation, well within that quantum), or
//               counter 34 (allocations served by the arena slow path) grew
//               while the arena object was created (an enter with no cached
//               region hands out nothing). With scopes inert (the control
//               run) neither moves, so those lines print d-in-arena=no.
//   gc-folded   Counter 8 (regions folded at a GC) grew across two rounds of
//               GC.Collect(0) followed by GC.Collect(1, Forced, blocking,
//               compacting) with the scope still open: every GC folds every
//               open scope that holds objects before it marks
//               (gc_heap::arena_on_gc_start), so D is an ordinary gen0 object
//               when the GC traces Y through it. Before that rule an
//               ephemeral GC left the scope in place and walked it (counter
//               10, removed).
//   closed      Snapshot before enter, read after exit: counter 32 (regions
//               reset at close) grew -> reset; otherwise a fold counter grew
//               (6 folded at exit, 7 at the cap, 8 at a GC, 37 a violating
//               close, 42 an escaped close, 46 an escaped fold at a GC start,
//               47 a close-check fold, 50 a root fold) -> fold; otherwise n/a.
//
// A case with no direction at all is still listed by --list and carries the
// reason in its line's note field; nothing is silently dropped.
//
// A case is not exercised when the arena object did not come from a region,
// an ephemeral GC did not walk an open scope, the scope did not open, or the
// plain control scope did not reset after warm-up. Not exercised makes the run
// fail.
//
// Scope bodies follow the rules of ArenaReuse.cs and ArenaEscape.cs: the
// method that opens the scope holds no reference from the scope and only
// consults primitive statics; the body is [MethodImpl(NoInlining)] and
// [AggressiveOptimization]; every method that creates or drops a reference is
// NoInlining, so no stale stack slot of a live frame keeps the stored object
// alive. Each case-direction is warmed at least 200 times before its measured
// run (Thread.Sleep(1) every 30 calls), which also compiles its bodies outside
// any scope so library caches (reflection, Activator, LINQ, delegates, static
// constructors, string formatting) fill before the measured scope opens.
//
// The `raw` group is outside the safe-reset contract. It is never selected by
// a plain run; run it with `--only raw` (each case in its own process) and
// read its lines as observations only. A crash there does not affect the
// other groups.
//
// Every scope that may fold (each outside-direction scope, warm or measured,
// and each young-direction scope, which a GC escalated to gen2 spills) is
// followed by seven plain control scopes that reset: the product's wrong-hint
// bound (gc_heap::arena_note_close) pauses a thread more than 2 of whose last
// 16 closes folded, so at most 2 of any 16 closes here fold. With scopes on the run fails if
// that bound made any enter inert (counter 74): a paused run would leave
// cases not exercised rather than check them.
//
// Exit code is 100 when every selected case behaved as required and every
// precondition held (or, with scopes inert, when every case read back
// correctly).
//
// Scopes on with DOTNET_UseGCWriteBarrierCopy=0: the runtime opens no scope by
// design (the reference-store helpers then in use do not record escapes). A
// case "not exercised" is a failure only when scopes are supposed to be
// active; here the run checks the inert contract instead: the GC reports that
// no scope can open, every enter was inert, nothing came from an arena region,
// nothing was reset or folded, and every store read back intact.

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// ---------------------------------------------------------------------------
// The stored object. Every case stores either a Payload or a string; a case
// whose value must be another type says so in its definition.

internal sealed class Payload
{
    public long Value;
    public byte[] Data;

    public override string ToString() => "P" + Value;

    public object Self() => this;
}

internal static class Values
{
    public const int DataLength = 16;

    public static Payload NewPayload(long value)
    {
        Payload p = new Payload();
        p.Value = value;
        byte[] data = new byte[DataLength];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(value + i);
        }
        p.Data = data;
        return p;
    }

    public static string NewText(long value)
    {
        // 24 characters that depend on the seed.
        char c = (char)('a' + (int)(value % 26));
        return new string(c, 24);
    }

    public static bool IsPayload(object o, long value)
    {
        if (!(o is Payload p) || p.Value != value || p.Data == null || p.Data.Length != DataLength)
        {
            return false;
        }
        for (int i = 0; i < p.Data.Length; i++)
        {
            if (p.Data[i] != (byte)(value + i))
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsText(object o, long value)
    {
        if (!(o is string s) || s.Length != 24)
        {
            return false;
        }
        char c = (char)('a' + (int)(value % 26));
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != c)
            {
                return false;
            }
        }
        return true;
    }

    // The value checked by every read-back. Cases that store a delegate make
    // their Read return the Payload it closes over, not the delegate.
    public static bool Matches(object o, long value) => IsPayload(o, value) || IsText(o, value);
}

// ---------------------------------------------------------------------------
// Destination types used by more than one case.

internal sealed class Holder
{
    public object Ref;
}

internal sealed class BigHolder
{
    public BigStruct S;
}

internal sealed class NullStructHolder
{
    public SmallStruct? N;
}

internal sealed class TupleHolder
{
    public (object, object) T;
}

internal sealed class RefTupleHolder
{
    public Tuple<object> T;
}

internal sealed class GCHandleHolder
{
    public GCHandle Handle;
}

internal sealed class DepHolder
{
    public DependentHandle Handle;
}

internal sealed record RecordValue(object Ref);

internal sealed class PropHolder
{
    public object Ref { get; set; }
}

internal sealed class ReadonlyHolder
{
    public readonly object Ref;

    public ReadonlyHolder(object value)
    {
        Ref = value;
    }
}

internal sealed class StructHolder
{
    public SmallStruct S;
}

internal sealed class NestedHolder
{
    public MidStruct M;
}

internal struct MidStruct
{
    public InnerStruct I;
}

internal struct InnerStruct
{
    public object Ref;
}

internal struct SmallStruct
{
    public object Ref;
}

internal struct BigStruct
{
    public object A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P;
    public long Number;
}

internal sealed class GenericHolder<T>
{
    public T Ref;
}

internal sealed class GenericStructHolder<T> where T : struct
{
    public T Value;
}

[StructLayout(LayoutKind.Explicit)]
internal sealed class ExplicitHolder
{
    [FieldOffset(0)] public object Ref;
    [FieldOffset(8)] public long Number;
}

internal sealed class RefStructHolder
{
    public ref struct Slots
    {
        public ref object Slot;

        public Slots(ref object slot)
        {
            Slot = ref slot;
        }
    }
}

internal sealed class ArrayHolder
{
    public object[] Items;
}

internal sealed class SortHolder
{
    public int[] Keys;
    public object[] Items;
}

internal sealed class MemoryHolder
{
    public object[] Items;
    public Memory<object> Memory;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal sealed class PtrClass
{
    [MarshalAs(UnmanagedType.LPWStr)]
    public string Text;
}

internal sealed class CtorHolder
{
    public object Ref;

    public CtorHolder(object value)
    {
        Ref = value;
    }
}

internal sealed class Template
{
    public object Ref;
    public long Number = 5;

    public Template Clone() => (Template)MemberwiseClone();
}

internal sealed class MyException : Exception
{
    public MyException(string message, Exception inner) : base(message, inner) { }
}

internal sealed class Ctx
{
    public object Ref;

    public Func<object> Make(object value)
    {
        Ref = value;
        return () => Ref;
    }
}

// ---------------------------------------------------------------------------

internal enum Direction
{
    Young,
    Outside,
}

[Flags]
internal enum Variants
{
    None = 0,
    Promoted = 1,
    Young = 2,
    StaticHolder = 4,
    OtherThread = 8,
    All = Promoted | Young | StaticHolder | OtherThread,
}

// One store kind.
//
// Young, normal form:   D = YoungDest(); Store(D, Y);   Read(D) == Y
// Young, fill form:     D = Fill(Y);                    ReadFill(D) == Y
// The fill form is for mechanisms that allocate the container themselves
// (boxing, cloning, object initialisers, state machines, ...).
//
// Outside form:         dest is prepared outside; A = Value(); Store(dest, A);
//                       Read(dest) == A (or ReadStatic when StaticStore is set).
internal sealed class Case
{
    public string Group;
    public string Name;
    public Func<long, object> Value;

    public bool HasYoung = true;
    public bool HasOutside = true;

    // Normal young form.
    public Func<long, object> YoungDest;
    public Action<object, object> Store;
    public Func<object, object> Read;

    // Fill young form (overrides YoungDest/Store for the young direction).
    public Func<object, object> Fill;
    public Func<object, object> ReadFill;

    // Outside destination factory (defaults to YoungDest) and variant bits.
    public Func<long, object> OutsideDest;
    public Variants OutsideVariants = Variants.All;
    public Action<object, object> StaticStore;
    public Func<object> StaticRead;

    // Read-back check (default: the value is the case's Payload or string).
    public Func<object, long, bool> Check;

    // A control stores no arena reference (string building, concat, a struct
    // of nulls): the outside scope must reset, not fold, and ControlCheck
    // verifies the operation's result inside the scope.
    public bool Control;
    public Func<object, object, bool> ControlCheck;
    public bool ExpectReset;

    // Called after a successful outside read (free a handle, return a pool
    // array, clear a thread static).
    public Action<object> Cleanup;

    public bool Raw;

    public string Note = "";

    public string Id => Group + "/" + Name;
}

internal static class Program
{
    private const BindingFlags Statics = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Statics)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Statics)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Statics)!.CreateDelegate(typeof(Func<int, long>));

    // Counter ids (contract with the GC, src/coreclr/gc/gcpriv.h).
    private const int OpenOnContext = 0;
    private const int BytesAllocated = 4;
    private const int RegionsFoldedExit = 6;
    private const int RegionsFoldedCap = 7;
    private const int RegionsFoldedGc = 8;
    private const int RegionsResetAtClose = 32;
    private const int WrongHintInert = 74;
    private const int SlowPathAllocs = 34;
    // Scopes whose first quantum was handed out at enter (no slow path).
    private const int EnterQuanta = 75;
    // The enter just before the body handed out the scope's first quantum.
    private static bool s_enterQuantum;
    private const int ViolatingCloses = 37;
    private const int EscapedCloses = 42;
    private const int EscapedGcFolds = 46;
    private const int CheckFolds = 47;
    private const int RootFolds = 50;

    private const int WarmCalls = 220;
    private const int ChurnScopes = 1000;
    private const int ChurnBytes = 64 * 1024;
    private const long SeedBase = 1_000_000;

    private static long C(int id) => s_getCounter(id);

    private static long FoldSum() =>
        C(RegionsFoldedExit) + C(RegionsFoldedCap) + C(RegionsFoldedGc) +
        C(ViolatingCloses) + C(EscapedCloses) + C(EscapedGcFolds) +
        C(CheckFolds) + C(RootFolds);

    private static bool s_active;
    // Scopes are on (DOTNET_GCArenaScopes=1) but the runtime is configured so that none may open
    // (DOTNET_UseGCWriteBarrierCopy=0: the reference-store helpers that stay in use do not record
    // escapes). The run then checks the inert contract: see Main.
    private static bool s_inertByDesign;
    // Every enter this program made, and those that opened a scope.
    private static long s_enters, s_opened;

    private static bool Enter()
    {
        bool e = s_enter();
        Interlocked.Increment(ref s_enters);
        if (e)
        {
            Interlocked.Increment(ref s_opened);
        }
        return e;
    }

    private static bool s_server;
    private static bool s_poison;
    private static bool s_walkReliable;
    private static bool s_controlReset;

    // Values handed from the setup frame to the body, and observations handed
    // back. All primitives or references created inside the measured scope; no
    // reference from a scope is kept in a static.
    private static object s_pending;
    private static object s_staticDest;
    private static bool s_entered;
    private static bool s_dInArena;
    private static bool s_walked;
    private static long s_resetDelta;
    private static long s_foldDelta;
    private static long s_gcFoldDelta;
    private static long s_checkFoldDelta;
    private static long s_escapeFoldDelta;
    private static long s_bytesDelta;
    private static long s_storeEscDelta;
    private static long s_handleEscDelta;
    private static long s_syncEscDelta;
    private static int s_readStatus;
    private static bool s_controlReadOk;
    private static Type s_exceptionType;


    // ---------------------------------------------------------------------
    // Case table.

    private static readonly Case[] s_cases = DefineCases();

    private static Case[] DefineCases()
    {
        var cases = new List<Case>();

        // -----------------------------------------------------------------
        // field: an ordinary instance field store and its close relatives.

        Add(cases, new Case
        {
            Group = "field",
            Name = "instance",
            Value = Values.NewPayload,
            YoungDest = _ => new Holder(),
            Store = static (d, v) => ((Holder)d).Ref = v,
            Read = static d => ((Holder)d).Ref,
            OutsideDest = _ => new Holder(),
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "struct-in-class",
            Value = Values.NewPayload,
            YoungDest = _ => new StructHolder(),
            Store = static (d, v) => ((StructHolder)d).S.Ref = v,
            Read = static d => ((StructHolder)d).S.Ref,
            OutsideDest = _ => new StructHolder(),
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "nested-struct",
            Value = Values.NewPayload,
            YoungDest = _ => new NestedHolder(),
            Store = static (d, v) => ((NestedHolder)d).M.I.Ref = v,
            Read = static d => ((NestedHolder)d).M.I.Ref,
            OutsideDest = _ => new NestedHolder(),
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "readonly-ctor",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = v => new ReadonlyHolder(v),
            ReadFill = static d => ((ReadonlyHolder)d).Ref,
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "auto-property",
            Value = Values.NewPayload,
            YoungDest = _ => new PropHolder(),
            Store = static (d, v) => ((PropHolder)d).Ref = v,
            Read = static d => ((PropHolder)d).Ref,
            OutsideDest = _ => new PropHolder(),
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "record-with",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = v => new RecordValue(null) with { Ref = v },
            ReadFill = static d => ((RecordValue)d).Ref,
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "generic-class",
            Value = Values.NewPayload,
            YoungDest = _ => new GenericHolder<object>(),
            Store = static (d, v) => ((GenericHolder<object>)d).Ref = v,
            Read = static d => ((GenericHolder<object>)d).Ref,
            OutsideDest = _ => new GenericHolder<object>(),
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "generic-struct-field",
            Value = Values.NewPayload,
            YoungDest = _ => new GenericStructHolder<SmallStruct>(),
            Store = static (d, v) =>
            {
                GenericStructHolder<SmallStruct> g = (GenericStructHolder<SmallStruct>)d;
                g.Value = new SmallStruct { Ref = v };
            },
            Read = static d => ((GenericStructHolder<SmallStruct>)d).Value.Ref,
            OutsideDest = _ => new GenericStructHolder<SmallStruct>(),
        });

        Add(cases, new Case
        {
            Group = "field",
            Name = "explicit-layout",
            Value = Values.NewPayload,
            YoungDest = _ => new ExplicitHolder(),
            Store = static (d, v) =>
            {
                ExplicitHolder h = (ExplicitHolder)d;
                h.Ref = v;
                h.Number = 42;
            },
            Read = static d => ((ExplicitHolder)d).Ref,
            OutsideDest = _ => new ExplicitHolder(),
        });

        // A true static slot: the store target is the static field itself, not
        // an object reached from a static. There is no arena destination, so
        // only the outside direction exists.
        Add(cases, new Case
        {
            Group = "field",
            Name = "static-slot",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideVariants = Variants.StaticHolder,
            StaticStore = static (_, v) => s_staticValue = v,
            StaticRead = static () => s_staticValue,
            Note = "store to a static field",
        });

        DefineArrayCases(cases);
        DefineRefCases(cases);
        DefineValueCases(cases);
        DefineBulkCases(cases);
        DefineFreshCases(cases);
        DefineAtomicCases(cases);
        DefineReflectCases(cases);
        DefineRuntimeCases(cases);
        DefineRawCases(cases);

        return cases.ToArray();
    }

    private static void Simple(List<Case> cases, string group, string name, Func<long, object> value,
        Func<long, object> dest, Action<object, object> store, Func<object, object> read,
        string note = "")
    {
        Add(cases, new Case
        {
            Group = group,
            Name = name,
            Value = value,
            YoungDest = dest,
            Store = store,
            Read = read,
            OutsideDest = dest,
            Note = note,
        });
    }

    // ---------------------------------------------------------------------
    private static void DefineArrayCases(List<Case> cases)
    {
        Simple(cases, "array", "object-element", Values.NewPayload,
            _ => new object[2],
            static (d, v) => ((object[])d)[1] = v,
            static d => ((object[])d)[1]);

        Simple(cases, "array", "covariant", Values.NewText,
            _ => (object[])new string[2],
            static (d, v) => ((object[])d)[1] = v,
            static d => ((object[])d)[1],
            "string[] held as object[]");

        Simple(cases, "array", "generic-shared", Values.NewPayload,
            _ => new object[1],
            static (d, v) => SetShared<object>((object[])d, v),
            static d => ((object[])d)[0],
            "T[] in a shared generic method");

        Simple(cases, "array", "struct-stelem", Values.NewPayload,
            _ => new SmallStruct[2],
            static (d, v) => ((SmallStruct[])d)[1] = new SmallStruct { Ref = v },
            static d => ((SmallStruct[])d)[1].Ref,
            "whole-struct stelem");

        Simple(cases, "array", "struct-ref-element", Values.NewPayload,
            _ => new SmallStruct[2],
            static (d, v) =>
            {
                ref SmallStruct r = ref ((SmallStruct[])d)[1];
                r.Ref = v;
            },
            static d => ((SmallStruct[])d)[1].Ref,
            "store through ref to the element");

        Simple(cases, "array", "jagged", Values.NewPayload,
            _ => new object[][]
            {
                new object[1],
                new object[1],
            },
            static (d, v) => ((object[][])d)[1][0] = v,
            static d => ((object[][])d)[1][0]);

        Simple(cases, "array", "2d-indexer", Values.NewPayload,
            _ => new object[2, 2],
            static (d, v) => ((object[,])d)[1, 1] = v,
            static d => ((object[,])d)[1, 1]);

        Simple(cases, "array", "2d-setvalue", Values.NewPayload,
            _ => new object[2, 2],
            static (d, v) => ((Array)d).SetValue(v, 1, 1),
            static d => ((object[,])d)[1, 1]);

        Add(cases, new Case
        {
            Group = "array",
            Name = "initializer",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new object[] { null, v },
            ReadFill = static d => ((object[])d)[1],
            Note = "array initialiser",
        });

        Add(cases, new Case
        {
            Group = "array",
            Name = "collection-expression",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v =>
            {
                object[] a = [null, v];
                return a;
            },
            ReadFill = static d => ((object[])d)[1],
            Note = "collection expression",
        });

        Add(cases, new Case
        {
            Group = "array",
            Name = "params",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => ParamsArray(null, v),
            ReadFill = static d => ((object[])d)[1],
            Note = "params array",
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void SetShared<T>(T[] array, T value)
    {
        array[0] = value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object[] ParamsArray(params object[] items) => items;

    // ---------------------------------------------------------------------
    private static void DefineRefCases(List<Case> cases)
    {
        Simple(cases, "ref", "local", Values.NewPayload,
            _ => new Holder(),
            static (d, v) =>
            {
                ref object r = ref ((Holder)d).Ref;
                r = v;
            },
            static d => ((Holder)d).Ref);

        Simple(cases, "ref", "param", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => StoreRef(ref ((Holder)d).Ref, v),
            static d => ((Holder)d).Ref);

        Simple(cases, "ref", "out-param", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => StoreOut(out ((Holder)d).Ref, v),
            static d => ((Holder)d).Ref);

        Simple(cases, "ref", "return", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => GetRef((Holder)d) = v,
            static d => ((Holder)d).Ref,
            "ref return");

        Simple(cases, "ref", "ref-field", Values.NewPayload,
            _ => new Holder(),
            static (d, v) =>
            {
                RefStructHolder.Slots slots = new RefStructHolder.Slots(ref ((Holder)d).Ref);
                slots.Slot = v;
            },
            static d => ((Holder)d).Ref,
            "ref field of a ref struct");

        Simple(cases, "ref", "span-indexer", Values.NewPayload,
            _ => new object[2],
            static (d, v) => ((object[])d).AsSpan()[1] = v,
            static d => ((object[])d)[1]);

        Simple(cases, "ref", "span-fill", Values.NewPayload,
            _ => new object[3],
            static (d, v) => ((object[])d).AsSpan().Fill(v),
            static d => ((object[])d)[0],
            "Span<T>.Fill");

        Simple(cases, "ref", "span-copyto", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                object[] src = new object[] { v };
                src.AsSpan().CopyTo(((object[])d).AsSpan());
            },
            static d => ((object[])d)[0],
            "Span<T>.CopyTo");

        Simple(cases, "ref", "span-slice", Values.NewPayload,
            _ => new object[2],
            static (d, v) => ((object[])d).AsSpan().Slice(0, 2)[1] = v,
            static d => ((object[])d)[1],
            "Slice then store");

        Simple(cases, "ref", "memory-span", Values.NewPayload,
            _ =>
            {
                object[] items = new object[1];
                return new MemoryHolder { Items = items, Memory = items };
            },
            static (d, v) => ((MemoryHolder)d).Memory.Span[0] = v,
            static d => ((MemoryHolder)d).Items[0],
            "Memory<T>.Span");

        Simple(cases, "ref", "collections-marshal", Values.NewPayload,
            _ => new List<object> { null },
            static (d, v) => CollectionsMarshal.AsSpan((List<object>)d)[0] = v,
            static d => ((List<object>)d)[0],
            "CollectionsMarshal.AsSpan");

        Simple(cases, "ref", "memorymarshal-createspan", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                Span<object> s = MemoryMarshal.CreateSpan(
                    ref MemoryMarshal.GetArrayDataReference((object[])d), 1);
                s[0] = v;
            },
            static d => ((object[])d)[0]);

        Simple(cases, "ref", "getarraydatareference", Values.NewPayload,
            _ => new object[1],
            static (d, v) =>
            {
                ref object r = ref MemoryMarshal.GetArrayDataReference((object[])d);
                Unsafe.Add(ref r, 0) = v;
            },
            static d => ((object[])d)[0],
            "MemoryMarshal.GetArrayDataReference + Unsafe.Add");

        Simple(cases, "ref", "unsafe-as", Values.NewPayload,
            _ => new Holder(),
            static (d, v) =>
            {
                ref object r = ref Unsafe.As<object, object>(ref ((Holder)d).Ref);
                r = v;
            },
            static d => ((Holder)d).Ref,
            "Unsafe.As on a ref then store");

        Simple(cases, "ref", "unsafe-write", Values.NewPayload,
            _ => new Holder(),
            static (d, v) =>
            {
                // Unsafe.Write in this CoreLib has only the void* overload;
                // through a ref it is written as a ref store via Unsafe.AsRef.
                unsafe
                {
                    ref object r = ref Unsafe.AsRef<object>(Unsafe.AsPointer(ref ((Holder)d).Ref));
                    r = v;
                }
            },
            static d => ((Holder)d).Ref,
            "Unsafe.Write(pointer) as a ref store");

        Simple(cases, "ref", "unsafe-copy", Values.NewPayload,
            _ => new StructHolder(),
            static (d, v) =>
            {
                SmallStruct src = new SmallStruct { Ref = v };
                unsafe
                {
                    ref SmallStruct r = ref Unsafe.AsRef<SmallStruct>(
                        Unsafe.AsPointer(ref ((StructHolder)d).S));
                    r = src;
                }
            },
            static d => ((StructHolder)d).S.Ref,
            "Unsafe.Copy of a struct with references through a ref");

        Add(cases, new Case
        {
            Group = "ref",
            Name = "typed-reference",
            Value = Values.NewPayload,
            HasYoung = false,
            HasOutside = false,
            Note = "TypedReference.SetTypedReference throws NotSupportedException on this runtime, so the store cannot be expressed",
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreRef(ref object slot, object value) => slot = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreOut(out object slot, object value) => slot = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref object GetRef(Holder holder) => ref holder.Ref;

    // ---------------------------------------------------------------------
    private static void DefineValueCases(List<Case> cases)
    {
        Simple(cases, "value", "small-struct", Values.NewPayload,
            _ => new StructHolder(),
            static (d, v) => ((StructHolder)d).S = new SmallStruct { Ref = v },
            static d => ((StructHolder)d).S.Ref,
            "one reference");

        Simple(cases, "value", "large-struct", Values.NewPayload,
            _ => new BigHolder(),
            static (d, v) =>
            {
                BigStruct b = MakeBig(v);
                ((BigHolder)d).S = b;
            },
            static d => ((BigHolder)d).S.A,
            "16 references plus ints");

        Add(cases, new Case
        {
            Group = "value",
            Name = "default",
            Value = Values.NewPayload,
            YoungDest = _ => new StructHolder(),
            Store = static (d, v) => ((StructHolder)d).S = default,
            Read = static _ => null,
            Check = static (read, _) => read == null,
            OutsideDest = _ => new StructHolder(),
            ExpectReset = true,
            Note = "default assignment writes null references",
        });

        Simple(cases, "value", "box-unbox", Values.NewPayload,
            _ => new StructHolder(),
            static (d, v) =>
            {
                object box = new SmallStruct { Ref = v };
                ((StructHolder)d).S = (SmallStruct)box;
            },
            static d => ((StructHolder)d).S.Ref,
            "boxing then unboxing into a field");

        Simple(cases, "value", "nullable", Values.NewPayload,
            _ => new NullStructHolder(),
            static (d, v) => ((NullStructHolder)d).N = new SmallStruct { Ref = v },
            static d => ((NullStructHolder)d).N!.Value.Ref,
            "Nullable<T> of a struct with a reference");

        Simple(cases, "value", "valuetuple", Values.NewPayload,
            _ => new TupleHolder(),
            static (d, v) => ((TupleHolder)d).T = (v, null),
            static d => ((TupleHolder)d).T.Item1,
            "ValueTuple");

        Simple(cases, "value", "tuple", Values.NewPayload,
            _ => new RefTupleHolder(),
            static (d, v) => ((RefTupleHolder)d).T = Tuple.Create(v),
            static d => ((RefTupleHolder)d).T.Item1,
            "Tuple");

        Simple(cases, "value", "method-return", Values.NewPayload,
            _ => new BigHolder(),
            static (d, v) => ((BigHolder)d).S = MakeBig(v),
            static d => ((BigHolder)d).S.A,
            "large struct returned directly into a field");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static BigStruct MakeBig(object value)
    {
        BigStruct b = new BigStruct
        {
            A = value, B = value, C = value, D = value,
            E = value, F = value, G = value, H = value,
            I = value, J = value, K = value, L = value,
            M = value, N = value, O = value, P = value,
            Number = 3,
        };
        return b;
    }

    // ---------------------------------------------------------------------
    private static void DefineBulkCases(List<Case> cases)
    {
        Simple(cases, "bulk", "array-copy", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                object[] src = new object[] { null, v };
                Array.Copy(src, 1, (object[])d, 0, 1);
            },
            static d => ((object[])d)[0],
            "Array.Copy same type");

        Simple(cases, "bulk", "array-copy-covariant", Values.NewText,
            _ => new object[2],
            static (d, v) =>
            {
                string[] src = new string[] { null, (string)v };
                Array.Copy(src, 1, (object[])d, 0, 1);
            },
            static d => ((object[])d)[0],
            "Array.Copy string[] into object[]");

        Simple(cases, "bulk", "array-copy-overlap", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                object[] a = (object[])d;
                a[0] = v;
                Array.Copy(a, 0, a, 1, 1);
            },
            static d => ((object[])d)[1],
            "overlapping within one array");

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "array-copy-same-statement",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v =>
            {
                object[] dest = new object[1];
                Array.Copy(new object[] { v }, 0, dest, 0, 1);
                return dest;
            },
            ReadFill = static d => ((object[])d)[0],
            Note = "destination allocated in the same statement",
        });

        Simple(cases, "bulk", "constrained-copy", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                object[] src = new object[] { null, v };
                Array.ConstrainedCopy(src, 1, (object[])d, 0, 1);
            },
            static d => ((object[])d)[0]);

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "clone",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => ((object[])new object[] { null, v }).Clone(),
            ReadFill = static d => ((object[])d)[1],
            Note = "Array.Clone",
        });

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "resize",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v =>
            {
                object[] a = new object[] { v };
                Array.Resize(ref a, 2);
                return a;
            },
            ReadFill = static d => ((object[])d)[0],
            Note = "Array.Resize copies into a new array",
        });

        Simple(cases, "bulk", "fill", Values.NewPayload,
            _ => new object[3],
            static (d, v) => Array.Fill((object[])d, v),
            static d => ((object[])d)[0]);

        Simple(cases, "bulk", "reverse", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                object[] a = (object[])d;
                a[0] = v;
                Array.Reverse(a);
            },
            static d => ((object[])d)[1]);

        Simple(cases, "bulk", "sort-keys-items", Values.NewPayload,
            _ => new SortHolder
            {
                Keys = new int[] { 1, 0 },
                Items = new object[2],
            },
            static (d, v) =>
            {
                SortHolder s = (SortHolder)d;
                s.Items[1] = v;
                Array.Sort(s.Keys, s.Items);
            },
            static d => ((SortHolder)d).Items[0],
            "Array.Sort with keys and items");

        Simple(cases, "bulk", "list-add", Values.NewPayload,
            _ => new List<object>(),
            static (d, v) => ((List<object>)d).Add(v),
            static d => ((List<object>)d)[0]);

        Simple(cases, "bulk", "list-insert", Values.NewPayload,
            _ => new List<object> { null },
            static (d, v) => ((List<object>)d).Insert(0, v),
            static d => ((List<object>)d)[0]);

        Simple(cases, "bulk", "list-addrange", Values.NewPayload,
            _ => new List<object>(),
            static (d, v) => ((List<object>)d).AddRange(new object[] { v }),
            static d => ((List<object>)d)[0]);

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "list-toarray",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new List<object> { v }.ToArray(),
            ReadFill = static d => ((object[])d)[0],
            Note = "List<T>.ToArray",
        });

        Simple(cases, "bulk", "list-growth", Values.NewPayload,
            _ => new List<object>(1),
            static (d, v) =>
            {
                List<object> list = (List<object>)d;
                for (int i = 0; i < 64; i++)
                {
                    list.Add(i == 63 ? v : null);
                }
            },
            static d =>
            {
                List<object> list = (List<object>)d;
                return list[list.Count - 1];
            },
            "growth past capacity");

        Simple(cases, "bulk", "dictionary-add", Values.NewPayload,
            _ => new Dictionary<int, object>(),
            static (d, v) => ((Dictionary<int, object>)d).Add(0, v),
            static d => ((Dictionary<int, object>)d)[0]);

        Simple(cases, "bulk", "dictionary-resize", Values.NewPayload,
            _ => new Dictionary<int, object>(1),
            static (d, v) =>
            {
                Dictionary<int, object> map = (Dictionary<int, object>)d;
                for (int i = 0; i < 100; i++)
                {
                    map.Add(i, i == 99 ? v : null);
                }
            },
            static d => ((Dictionary<int, object>)d)[99],
            "resize while adding");

        Simple(cases, "bulk", "queue", Values.NewPayload,
            _ => new Queue<object>(),
            static (d, v) => ((Queue<object>)d).Enqueue(v),
            static d => ((Queue<object>)d).Peek());

        Simple(cases, "bulk", "stack", Values.NewPayload,
            _ => new Stack<object>(),
            static (d, v) => ((Stack<object>)d).Push(v),
            static d => ((Stack<object>)d).Peek());

        Simple(cases, "bulk", "concurrent-queue", Values.NewPayload,
            _ => new ConcurrentQueue<object>(),
            static (d, v) => ((ConcurrentQueue<object>)d).Enqueue(v),
            static d =>
            {
                ((ConcurrentQueue<object>)d).TryPeek(out object value);
                return value;
            });

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "linq-toarray",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new object[] { v }.Select(x => x).ToArray(),
            ReadFill = static d => ((object[])d)[0],
            Note = "LINQ ToArray",
        });

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "linq-tolist",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new object[] { v }.Select(x => x).ToList(),
            ReadFill = static d => ((List<object>)d)[0],
            Note = "LINQ ToList",
        });

        Add(cases, new Case
        {
            Group = "bulk",
            Name = "string-concat-control",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new Holder(),
            Control = true,
            ControlCheck = static (d, v) => string.Concat(v) == "P" + ((Payload)v).Value,
            Note = "control: string.Concat(object) stores no reference",
        });
    }

    // ---------------------------------------------------------------------
    private static void DefineFreshCases(List<Case> cases)
    {
        Add(cases, new Case
        {
            Group = "fresh",
            Name = "memberwise-clone",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new Template { Ref = v }.Clone(),
            ReadFill = static d => ((Template)d).Ref,
            Note = "MemberwiseClone",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "boxing",
            Value = Values.NewPayload,
            Fill = static v => (object)new SmallStruct { Ref = v },
            ReadFill = static d => ((SmallStruct)d).Ref,
            OutsideDest = _ => (object)new SmallStruct(),
            Store = static (d, v) =>
            {
                ref SmallStruct s = ref Unsafe.Unbox<SmallStruct>(d);
                s.Ref = v;
            },
            Read = static d => ((SmallStruct)d).Ref,
            Note = "fill by boxing; outside through an unbox ref",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "uninitialized-object",
            Value = Values.NewPayload,
            Fill = static v =>
            {
                object o = RuntimeHelpers.GetUninitializedObject(typeof(Holder));
                s_holderRef.SetValue(o, v);
                return o;
            },
            ReadFill = static d => ((Holder)d).Ref,
            OutsideDest = _ => RuntimeHelpers.GetUninitializedObject(typeof(Holder)),
            Store = static (d, v) => s_holderRef.SetValue(d, v),
            Read = static d => ((Holder)d).Ref,
            Note = "GetUninitializedObject then reflection sets",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "activator",
            Value = Values.NewPayload,
            HasYoung = false,
            HasOutside = false,
            Note = "young direction not expressible: Activator.CreateInstance holds a GC handle to the destination while filling it, so the scope correctly folds before any walk",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "object-initializer",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new Holder { Ref = v },
            ReadFill = static d => ((Holder)d).Ref,
            Note = "object initialiser",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "collection-initializer",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new List<object> { v },
            ReadFill = static d => ((List<object>)d)[0],
            Note = "collection initialiser",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "lambda-capture-local",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v =>
            {
                Func<object> f = () => v;
                return f;
            },
            ReadFill = static d => ((Func<object>)d)(),
            Note = "display class capturing a local",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "lambda-capture-this",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new Ctx().Make(v),
            ReadFill = static d => ((Func<object>)d)(),
            Note = "display class capturing this",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "delegate-instance",
            Value = Values.NewPayload,
            HasYoung = false,
            HasOutside = false,
            Note = "young direction not expressible: Delegate.CreateDelegate holds a GC handle to the new delegate while filling it, so the scope correctly folds before any walk",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "delegate-closed",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => Delegate.CreateDelegate(
                typeof(Func<object>), v, typeof(Program).GetMethod(
                    "ClosedTarget", BindingFlags.NonPublic | BindingFlags.Static)),
            ReadFill = static d => ((Func<object>)d)(),
            Note = "delegate closed over a first argument",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "delegate-combine",
            Value = static s =>
            {
                Payload p = Values.NewPayload(s);
                Func<object> f = () => p;
                return f;
            },
            HasOutside = false,
            Fill = static v => Delegate.Combine((Delegate)v, s_otherDelegate),
            ReadFill = static d =>
            {
                Delegate first = ((Delegate)d).GetInvocationList()[0];
                return ((Func<object>)first)();
            },
            Note = "Delegate.Combine",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "anonymous-type",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => new { Ref = v },
            ReadFill = static d => d.GetType().GetProperty("Ref").GetValue(d),
            Note = "anonymous type",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "iterator",
            Value = Values.NewPayload,
            Fill = static v =>
            {
                IEnumerator<object> e = IteratorOne(v);
                e.MoveNext();
                return e;
            },
            ReadFill = static d => ((IEnumerator<object>)d).Current,
            OutsideDest = _ => IteratorFromStatic(),
            Store = static (d, v) =>
            {
                s_pending = v;
                ((IEnumerator<object>)d).MoveNext();
                s_pending = null;
            },
            Read = static d => ((IEnumerator<object>)d).Current,
            Note = "iterator with a hoisted reference local",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "async-sync",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v => AsyncSync(v),
            ReadFill = static d => ((Task<object>)d).Result,
            Note = "async with a synchronously completing await",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "async-yield",
            Value = Values.NewPayload,
            HasOutside = false,
            Fill = static v =>
            {
                AsyncLedger ledger = new AsyncLedger();
                ledger.Tcs = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                ledger.Task = AsyncWait(v, ledger.Tcs.Task);
                return ledger;
            },
            ReadFill = static d =>
            {
                AsyncLedger ledger = (AsyncLedger)d;
                ledger.Tcs.SetResult(true);
                return ledger.Task.Result;
            },
            Note = "async state machine box, await Task.Yield-like",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "tcs-other-thread",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new TaskCompletionSource<object>(
                TaskCreationOptions.RunContinuationsAsynchronously),
            Store = static (d, v) =>
            {
                TaskCompletionSource<object> tcs = (TaskCompletionSource<object>)d;
                Thread t = new Thread(() => tcs.SetResult(v));
                t.Start();
                t.Join();
            },
            Read = static d => ((TaskCompletionSource<object>)d).Task.Result,
            Note = "TaskCompletionSource.SetResult from another thread; young direction not expressible because the second thread holding the arena TCS is itself an escape",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "exception-inner",
            Value = static s => new MyException("inner" + s, null),
            HasOutside = false,
            Fill = static v => new MyException("outer", (Exception)v),
            ReadFill = static d => ((MyException)d).InnerException,
            Check = static (read, s) => read is MyException e && e.Message == "inner" + s,
            Note = "exception InnerException",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "exception-data",
            Value = Values.NewPayload,
            Fill = static v =>
            {
                Exception e = new Exception("x");
                e.Data["k"] = v;
                return e;
            },
            ReadFill = static d => ((Exception)d).Data["k"],
            OutsideDest = _ => new Exception("x"),
            Store = static (d, v) => ((Exception)d).Data["k"] = v,
            Read = static d => ((Exception)d).Data["k"],
            Note = "exception Data dictionary",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "lazy",
            Value = Values.NewPayload,
            Fill = static v => new Lazy<object>(() => v),
            ReadFill = static d => ((Lazy<object>)d).Value,
            OutsideDest = _ => new Lazy<object>(LazyFromPending),
            Store = static (d, v) =>
            {
                s_pending = v;
                _ = ((Lazy<object>)d).Value;
                s_pending = null;
            },
            Read = static d => ((Lazy<object>)d).Value,
            Note = "Lazy<T> box",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "thread-local",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new ThreadLocal<object>(),
            Store = static (d, v) => ((ThreadLocal<object>)d).Value = v,
            Read = static d => ((ThreadLocal<object>)d).Value,
            Cleanup = static d => ((ThreadLocal<object>)d).Dispose(),
            Note = "[ThreadLocal<T>] runtime value slot",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "async-local",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new AsyncLocal<object>(),
            Store = static (d, v) => ((AsyncLocal<object>)d).Value = v,
            Read = static d => ((AsyncLocal<object>)d).Value,
            Note = "AsyncLocal<T> value",
        });

        Add(cases, new Case
        {
            Group = "fresh",
            Name = "string-builder",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new StringBuilder(),
            Control = true,
            ControlCheck = static (d, v) =>
            {
                StringBuilder sb = (StringBuilder)d;
                sb.Clear();
                sb.Append(v);
                return sb.ToString() == "P" + ((Payload)v).Value;
            },
            Cleanup = static d => ((StringBuilder)d).Clear(),
            Note = "control: StringBuilder.Append(object) copies text, stores no reference",
        });

        Simple(cases, "fresh", "allocate-uninitialized-array", Values.NewPayload,
            _ => GC.AllocateUninitializedArray<object>(2),
            static (d, v) => ((object[])d)[0] = v,
            static d => ((object[])d)[0]);

        Simple(cases, "fresh", "allocate-array", Values.NewPayload,
            _ => GC.AllocateArray<object>(2),
            static (d, v) => ((object[])d)[0] = v,
            static d => ((object[])d)[0]);
    }

    private static readonly Func<object> s_otherDelegate = static () => null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object ClosedTarget(object value) => value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IEnumerator<object> IteratorOne(object value)
    {
        yield return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IEnumerator<object> IteratorFromStatic()
    {
        yield return s_pending;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object LazyFromPending() => s_pending;

    private static async Task<object> AsyncSync(object value)
    {
        await Task.CompletedTask;
        return value;
    }

    private static async Task<object> AsyncWait(object value, Task wait)
    {
        await wait;
        return value;
    }

    private sealed class AsyncLedger
    {
        public TaskCompletionSource<bool> Tcs;
        public Task<object> Task;
    }

    // ---------------------------------------------------------------------
    private static void DefineAtomicCases(List<Case> cases)
    {
        Simple(cases, "atomic", "exchange-field", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => Interlocked.Exchange(ref ((Holder)d).Ref, v),
            static d => ((Holder)d).Ref);

        Simple(cases, "atomic", "compare-exchange-field", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => Interlocked.CompareExchange(ref ((Holder)d).Ref, v, null),
            static d => ((Holder)d).Ref);

        Simple(cases, "atomic", "exchange-array-element", Values.NewPayload,
            _ => new object[2],
            static (d, v) => Interlocked.Exchange(ref ((object[])d)[1], v),
            static d => ((object[])d)[1]);

        Simple(cases, "atomic", "exchange-generic", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => Interlocked.Exchange<object>(ref ((Holder)d).Ref, v),
            static d => ((Holder)d).Ref,
            "generic overload");

        Simple(cases, "atomic", "volatile-write", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => Volatile.Write(ref ((Holder)d).Ref, v),
            static d => Volatile.Read(ref ((Holder)d).Ref));

        Simple(cases, "atomic", "ref-from-method", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => Interlocked.Exchange(ref GetRef((Holder)d), v),
            static d => ((Holder)d).Ref,
            "ref passed from another method");
    }

    // ---------------------------------------------------------------------
    private static void DefineReflectCases(List<Case> cases)
    {
        Simple(cases, "reflect", "fieldinfo-setvalue", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => s_holderRef.SetValue(d, v),
            static d => ((Holder)d).Ref,
            "FieldInfo.SetValue");

        Simple(cases, "reflect", "fieldinfo-setvaluedirect", Values.NewPayload,
            _ => new StructHolder(),
            static (d, v) =>
            {
                TypedReference tr = __makeref(((StructHolder)d).S);
                s_smallRef.SetValueDirect(tr, v);
            },
            static d => ((StructHolder)d).S.Ref,
            "FieldInfo.SetValueDirect");

        Simple(cases, "reflect", "propertyinfo-setvalue", Values.NewPayload,
            _ => new PropHolder(),
            static (d, v) => s_holderProp.SetValue(d, v),
            static d => ((PropHolder)d).Ref,
            "PropertyInfo.SetValue");

        Simple(cases, "reflect", "methodinfo-invoke-ref", Values.NewPayload,
            _ => new object[2],
            static (d, v) =>
            {
                object[] args = (object[])d;
                args[1] = v;
                s_setRefMethod.Invoke(null, args);
            },
            static d => ((object[])d)[0],
            "MethodInfo.Invoke with a ref argument copied back");

        Simple(cases, "reflect", "expression-tree", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => s_assignHolder((Holder)d, v),
            static d => ((Holder)d).Ref,
            "compiled expression tree assigning a field");

        Simple(cases, "reflect", "dynamicmethod-stfld", Values.NewPayload,
            _ => new Holder(),
            static (d, v) => s_ilStfld((Holder)d, v),
            static d => ((Holder)d).Ref);

        Simple(cases, "reflect", "dynamicmethod-stelem", Values.NewPayload,
            _ => new object[2],
            static (d, v) => s_ilStelem((object[])d, v),
            static d => ((object[])d)[1]);

        Simple(cases, "reflect", "dynamicmethod-stobj", Values.NewPayload,
            _ => new StructHolder(),
            static (d, v) => s_ilStobj(ref ((StructHolder)d).S, v),
            static d => ((StructHolder)d).S.Ref);

        Simple(cases, "reflect", "dynamicmethod-cpobj", Values.NewPayload,
            _ => new StructHolder(),
            static (d, v) =>
            {
                SmallStruct src = new SmallStruct { Ref = v };
                s_ilCpobj(ref ((StructHolder)d).S, ref src);
            },
            static d => ((StructHolder)d).S.Ref);

        Simple(cases, "reflect", "dynamicmethod-stind", Values.NewPayload,
            _ => new Holder(),
            static (d, v) =>
            {
                ref object slot = ref ((Holder)d).Ref;
                s_ilStind(ref slot, v);
            },
            static d => ((Holder)d).Ref);

        Add(cases, new Case
        {
            Group = "reflect",
            Name = "dynamic-member",
            Value = Values.NewPayload,
            HasYoung = false,
            HasOutside = false,
            Note = "dynamic requires Microsoft.CSharp.dll, which the one-line csc command does not reference",
        });
    }

    private static FieldInfo s_holderRef;
    private static FieldInfo s_smallRef;
    private static PropertyInfo s_holderProp;
    private static MethodInfo s_setRefMethod;
    private static Action<Holder, object> s_assignHolder;
    private static StfldDelegate s_ilStfld;
    private static StelemDelegate s_ilStelem;
    private static StobjDelegate s_ilStobj;
    private static CpobjDelegate s_ilCpobj;
    private static StindDelegate s_ilStind;

    private delegate void StfldDelegate(Holder target, object value);

    private delegate void StelemDelegate(object[] array, object value);

    private delegate void StobjDelegate(ref SmallStruct target, object value);

    private delegate void CpobjDelegate(ref SmallStruct target, ref SmallStruct source);

    private delegate void StindDelegate(ref object target, object value);

    private static void InitIl()
    {
        s_holderRef = typeof(Holder).GetField("Ref");
        s_smallRef = typeof(SmallStruct).GetField("Ref");
        s_holderProp = typeof(PropHolder).GetProperty("Ref");
        s_setRefMethod = typeof(Program).GetMethod("StoreRef", Statics);

        ParameterExpression holder = Expression.Parameter(typeof(Holder), "h");
        ParameterExpression value = Expression.Parameter(typeof(object), "v");
        s_assignHolder = Expression.Lambda<Action<Holder, object>>(
            Expression.Assign(Expression.Field(holder, "Ref"), value),
            holder, value).Compile();

        DynamicMethod stfld = new DynamicMethod("arena_stfld", typeof(void),
            new[] { typeof(Holder), typeof(object) }, typeof(Program).Module);
        ILGenerator il = stfld.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, s_holderRef);
        il.Emit(OpCodes.Ret);
        s_ilStfld = (StfldDelegate)stfld.CreateDelegate(typeof(StfldDelegate));

        DynamicMethod stelem = new DynamicMethod("arena_stelem", typeof(void),
            new[] { typeof(object[]), typeof(object) }, typeof(Program).Module);
        il = stelem.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ret);
        s_ilStelem = (StelemDelegate)stelem.CreateDelegate(typeof(StelemDelegate));

        DynamicMethod stobj = new DynamicMethod("arena_stobj", typeof(void),
            new[] { typeof(SmallStruct).MakeByRefType(), typeof(object) }, typeof(Program).Module);
        il = stobj.GetILGenerator();
        il.DeclareLocal(typeof(SmallStruct));
        il.Emit(OpCodes.Ldloca_S, 0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, s_smallRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Stobj, typeof(SmallStruct));
        il.Emit(OpCodes.Ret);
        s_ilStobj = (StobjDelegate)stobj.CreateDelegate(typeof(StobjDelegate));

        DynamicMethod cpobj = new DynamicMethod("arena_cpobj", typeof(void),
            new[] { typeof(SmallStruct).MakeByRefType(), typeof(SmallStruct).MakeByRefType() },
            typeof(Program).Module);
        il = cpobj.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Cpobj, typeof(SmallStruct));
        il.Emit(OpCodes.Ret);
        s_ilCpobj = (CpobjDelegate)cpobj.CreateDelegate(typeof(CpobjDelegate));

        DynamicMethod stind = new DynamicMethod("arena_stind", typeof(void),
            new[] { typeof(object).MakeByRefType(), typeof(object) }, typeof(Program).Module);
        il = stind.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ret);
        s_ilStind = (StindDelegate)stind.CreateDelegate(typeof(StindDelegate));
    }

    // ---------------------------------------------------------------------
    private static void DefineRuntimeCases(List<Case> cases)
    {
        Add(cases, new Case
        {
            Group = "runtime",
            Name = "gchandle",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new GCHandleHolder(),
            Store = static (d, v) =>
                ((GCHandleHolder)d).Handle = GCHandle.Alloc(v, GCHandleType.Normal),
            Read = static d => ((GCHandleHolder)d).Handle.Target,
            Cleanup = static d =>
            {
                GCHandleHolder h = (GCHandleHolder)d;
                if (h.Handle.IsAllocated)
                {
                    h.Handle.Free();
                }
            },
            Note = "GCHandle.Alloc then Target read",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "weakreference-set",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new WeakReference<object>(null),
            Store = static (d, v) => ((WeakReference<object>)d).SetTarget(v),
            Read = static d =>
            {
                ((WeakReference<object>)d).TryGetTarget(out object value);
                return value;
            },
            Check = static (read, s) => read == null || Values.IsPayload(read, s),
            Note = "WeakReference<T>.SetTarget; a weak target may be collected",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "weakreference-target",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new WeakReference(null),
            Store = static (d, v) => ((WeakReference)d).Target = v,
            Read = static d => ((WeakReference)d).Target,
            Check = static (read, s) => read == null || Values.IsPayload(read, s),
            Note = "WeakReference.Target; a weak target may be collected",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "conditional-weak-table",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new ConditionalWeakTable<object, object>(),
            Store = static (d, v) => ((ConditionalWeakTable<object, object>)d).Add(v, s_marker),
            Read = static d =>
            {
                foreach (KeyValuePair<object, object> kv in (ConditionalWeakTable<object, object>)d)
                {
                    if (ReferenceEquals(kv.Value, s_marker))
                    {
                        return kv.Key;
                    }
                }
                return null;
            },
            Check = static (read, s) => read == null || Values.IsPayload(read, s),
            Note = "ConditionalWeakTable.Add; the key is held weakly, so a missing entry is correct",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "dependent-handle",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new DepHolder(),
            Store = static (d, v) => ((DepHolder)d).Handle = new DependentHandle(s_marker, v),
            Read = static d => ((DepHolder)d).Handle.Dependent,
            Check = static (read, s) => read == null || Values.IsPayload(read, s),
            Note = "DependentHandle (the arena object is the dependent, kept alive by a static target)",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "array-pool",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new ArrayHolder { Items = ArrayPool<object>.Shared.Rent(4) },
            Store = static (d, v) => ((ArrayHolder)d).Items[0] = v,
            Read = static d => ((ArrayHolder)d).Items[0],
            Cleanup = static d =>
            {
                ArrayHolder h = (ArrayHolder)d;
                if (h.Items != null)
                {
                    ArrayPool<object>.Shared.Return(h.Items);
                    h.Items = null;
                }
            },
            Note = "ArrayPool<object>.Shared rent, store, return",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "thread-static",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new Holder(),
            Store = static (d, v) => s_threadStatic = v,
            Read = static _ => s_threadStatic,
            Cleanup = static _ => s_threadStatic = null,
            Note = "[ThreadStatic] field",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "monitor-control",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new Holder(),
            Store = static (d, v) =>
            {
                _ = v.GetHashCode();
                lock (v)
                {
                    s_monitorOk = true;
                }
            },
            Read = static _ => s_monitorOk ? (object)true : null,
            Check = static (read, _) => read is bool ok && ok,
            Cleanup = static _ => s_monitorOk = false,
            Note = "control: Monitor.Enter on an arena object, no reference stored; the sync block folds the scope",
        });

        Add(cases, new Case
        {
            Group = "runtime",
            Name = "ptr-to-structure",
            Value = Values.NewText,
            HasYoung = false,
            HasOutside = false,
            Note = "young direction not expressible: Marshal.PtrToStructure holds a GC handle to the class it fills, so the scope correctly folds before any walk",
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PtrClass PtrToStruct(string text)
    {
        IntPtr native = Marshal.StringToHGlobalUni(text);
        IntPtr buffer = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(buffer, native);
            return Marshal.PtrToStructure<PtrClass>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(native);
        }
    }

    private static object s_marker = Values.NewPayload(-1);
    private static object s_threadStatic;
    private static bool s_monitorOk;

    // ---------------------------------------------------------------------
    private static void DefineRawCases(List<Case> cases)
    {
        // Outside the safe-reset contract: record only. The store writes the
        // reference bits with no write barrier, so the runtime does not record
        // an escape and may reset the scope. The read reports what it sees.
        Add(cases, new Case
        {
            Group = "raw",
            Name = "copyblock",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new object[2],
            Store = static (d, v) =>
            {
                object[] src = new object[] { v };
                ref object s = ref MemoryMarshal.GetArrayDataReference(src);
                ref object t = ref MemoryMarshal.GetArrayDataReference((object[])d);
                Unsafe.CopyBlock(
                    ref Unsafe.As<object, byte>(ref t),
                    ref Unsafe.As<object, byte>(ref s),
                    (uint)IntPtr.Size);
            },
            Read = static d => ((object[])d)[0],
            Raw = true,
            Note = "outside-contract: Unsafe.CopyBlock over an array of references",
        });

        Add(cases, new Case
        {
            Group = "raw",
            Name = "memorycopy",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new object[2],
            Store = static (d, v) =>
            {
                object[] src = new object[] { v };
                ref object s = ref MemoryMarshal.GetArrayDataReference(src);
                ref object t = ref MemoryMarshal.GetArrayDataReference((object[])d);
                unsafe
                {
                    Buffer.MemoryCopy(
                        Unsafe.AsPointer(ref s), Unsafe.AsPointer(ref t),
                        IntPtr.Size, IntPtr.Size);
                }
            },
            Read = static d => ((object[])d)[0],
            Raw = true,
            Note = "outside-contract: Buffer.MemoryCopy over a reference",
        });

        Add(cases, new Case
        {
            Group = "raw",
            Name = "native-copy",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new object[2],
            Store = static (d, v) =>
            {
                object[] src = new object[] { v };
                ref object s = ref MemoryMarshal.GetArrayDataReference(src);
                ref object t = ref MemoryMarshal.GetArrayDataReference((object[])d);
                unsafe
                {
                    NativeMemory.Copy(Unsafe.AsPointer(ref s), Unsafe.AsPointer(ref t),
                        (nuint)IntPtr.Size);
                }
            },
            Read = static d => ((object[])d)[0],
            Raw = true,
            Note = "outside-contract: NativeMemory.Copy over a reference",
        });

        Add(cases, new Case
        {
            Group = "raw",
            Name = "pointer-write",
            Value = Values.NewPayload,
            HasYoung = false,
            OutsideDest = _ => new object[2],
            Store = static (d, v) =>
            {
                ref object t = ref MemoryMarshal.GetArrayDataReference((object[])d);
                unsafe
                {
                    Unsafe.Write(Unsafe.AsPointer(ref t), v);
                }
            },
            Read = static d => ((object[])d)[0],
            Raw = true,
            Note = "outside-contract: reference written through a pointer",
        });
    }

    private static void Add(List<Case> list, Case c)
    {
        if (c.YoungDest == null && c.Fill == null)
        {
            c.HasYoung = false;
        }
        if (c.StaticStore == null)
        {
            c.OutsideDest ??= c.YoungDest;
        }
        list.Add(c);
    }

    private static object s_staticValue;

    // ---------------------------------------------------------------------
    // Entry point.

    private static int Main(string[] args)
    {
        string only = null;
        string dir = "both";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--list")
            {
                foreach (Case c in s_cases)
                {
                    Console.WriteLine(c.Id);
                }
                return 100;
            }
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
            }
            else if (args[i] == "--dir" && i + 1 < args.Length)
            {
                dir = args[++i];
            }
            else
            {
                Console.WriteLine("FAIL: unknown argument " + args[i]);
                return 1;
            }
        }

        if (dir != "young" && dir != "outside" && dir != "both")
        {
            Console.WriteLine("FAIL: --dir must be young, outside or both");
            return 1;
        }

        // Scopes are supposed to be active when they are switched on and nothing in the configuration
        // makes them inert by design. That is decided from the configuration, not from what the GC
        // reports, so a runtime that wrongly opens no scope still fails as "not exercised".
        bool scopesOn = Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1";
        s_inertByDesign = scopesOn && (Environment.GetEnvironmentVariable("DOTNET_UseGCWriteBarrierCopy") == "0");
        s_active = scopesOn && !s_inertByDesign;
        s_server = Environment.GetEnvironmentVariable("DOTNET_gcServer") == "1";
        // Counter 8 is reliable under server GC too.
        s_walkReliable = true;
        // Poison mode detects a stale read by itself (the reset region is
        // poisoned or decommitted and a stale use aborts); the 1000-scope
        // overwrite churn is then unnecessary and would quarantine a region
        // on every churn close.
        string poisonText = Environment.GetEnvironmentVariable("DOTNET_GCArenaPoisonReset");
        // Poison mode exists only in Checked and Debug runtimes (counter id -6).
        s_poison = !string.IsNullOrEmpty(poisonText) && poisonText != "0" && (C(-6) != 0);

        bool runYoung = dir != "outside";
        bool runOutside = dir != "young";

        // Select cases.
        var selected = new List<Case>();
        foreach (Case c in s_cases)
        {
            bool isRaw = c.Group == "raw";
            if (isRaw)
            {
                // Never part of a plain run; only an explicit --only names it.
                if (only == null || (only != "raw" && only != c.Id))
                {
                    continue;
                }
            }
            if (only != null && !Matches(c, only))
            {
                continue;
            }
            selected.Add(c);
        }

        if (selected.Count == 0)
        {
            Console.WriteLine("FAIL: no case selected");
            return 1;
        }

        bool onlyRaw = selected.TrueForAll(c => c.Group == "raw");

        // Warm the runtime paths that allocate or cache outside a scope, and
        // the churn method. All of this runs before any measured scope.
        try
        {
            GlobalWarmup();
        }
        catch (Exception e)
        {
            Console.WriteLine("FAIL: warmup threw " + e.GetType().Name + ": " + e.Message);
            return 1;
        }

        // Fact 2: the first use of reflection, Activator, a generic
        // instantiation, a delegate creation, a marshaller or a static
        // constructor can store an object in a runtime cache. Run each
        // case's operation once with no scope open first, so those caches
        // fill outside any arena and the measured scope is not folded by a
        // library cache.
        foreach (Case c in selected)
        {
            if (runYoung && c.HasYoung)
            {
                DryRunYoung(c);
            }
            if (runOutside && c.HasOutside)
            {
                DryRunOutside(c);
            }
        }

        // Warm every selected case-direction, then measure.
        foreach (Case c in selected)
        {
            if (runYoung && c.HasYoung)
            {
                WarmYoung(c);
            }
            if (runOutside && c.HasOutside)
            {
                WarmOutside(c);
            }
        }

        // Start measurement from a settled heap (a full GC releases cached
        // regions and clears any spill state left by the warm-ups).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // The control: with scopes on, a plain scope that stores no reference
        // must reset. Everything about the outside direction depends on it.
        s_controlReset = true;
        if (s_active)
        {
            s_controlReset = ControlResets();
            Console.WriteLine("CONTROL plain-scope closed=" + (s_controlReset ? "reset" : "not-reset"));
        }

        int lines = 0, ok = 0, wrong = 0, notExercised = 0;
        var failures = new List<string>();

        foreach (Case c in selected)
        {
            long seed = SeedBase + (lines * 31) + 7;

            if (runYoung && c.HasYoung)
            {
                lines++;
                long s = SeedBase + lines + 11;
                LineResult r = RunYoung(c, s);
                Print(c, Direction.Young, r, "");
                Tally(r, c, Direction.Young, ref ok, ref wrong, ref notExercised, failures);
            }

            if (runOutside && c.HasOutside)
            {
                Variants v = c.OutsideVariants;
                foreach (Variants one in VariantOrder)
                {
                    if ((v & one) == 0)
                    {
                        continue;
                    }
                    lines++;
                    long s = SeedBase + lines + 11;
                    LineResult r = RunOutside(c, s, one);
                    Print(c, Direction.Outside, r, VariantName(one));
                    Tally(r, c, Direction.Outside, ref ok, ref wrong, ref notExercised, failures);
                }
            }
            _ = seed;
        }

        Console.WriteLine($"SUMMARY cases={lines} ok={ok} wrong={wrong} not-exercised={notExercised} wrongHintInert(c74)={C(WrongHintInert)}");
        if (s_active && (C(WrongHintInert) != 0))
        {
            Console.WriteLine($"FAIL: the wrong-hint bound made {C(WrongHintInert)} enters inert (counter 74): more than 2 of a window of 16 closes folded");
            return 1;
        }

        if (s_inertByDesign)
        {
            // The inert contract: the GC says no scope can open (id -2), every enter of this run was
            // inert (none opened; the GC counted each one, counter 3), nothing was allocated from an
            // arena region, nothing was reset or folded, and every store read back intact.
            long scopesEnabled = C(-2), opened = C(1), inert = C(3), bytes = C(BytesAllocated);
            long resets = C(RegionsResetAtClose), folds = C(RegionsFoldedExit) + C(RegionsFoldedCap) + C(RegionsFoldedGc);
            Console.WriteLine($"INERT BY DESIGN (DOTNET_UseGCWriteBarrierCopy=0): scopes enabled (id -2) {scopesEnabled}, enters {s_enters}, " +
                              $"opened {s_opened} (counter 1: {opened}), inert (counter 3) {inert}, arena bytes (counter 4) {bytes}, " +
                              $"resets (counter 32) {resets}, folds (counters 6+7+8) {folds}, cases read back wrong {wrong}");
            string broken =
                (scopesEnabled != 0) ? "the GC reports that scopes can open (id -2)" :
                (s_enters == 0) ? "no enter was made" :
                ((s_opened != 0) || (opened != 0)) ? $"{Math.Max(s_opened, opened)} enters opened a scope" :
                (inert != s_enters) ? $"the GC counted {inert} inert enters (counter 3) for {s_enters} enters" :
                (bytes != 0) ? $"{bytes} bytes were allocated from arena regions (counter 4)" :
                (resets != 0) ? $"{resets} regions were reset (counter 32)" :
                (folds != 0) ? $"{folds} regions were folded (counters 6, 7, 8)" :
                ((wrong != 0) || (notExercised != 0)) ? $"{wrong} cases read back wrong ({notExercised} not run)" : null;
            if (broken == null)
            {
                Console.WriteLine("PASS (scopes inert by design: every enter inert, nothing reset, every store read back intact)");
                return 100;
            }
            Console.WriteLine("FAIL: scopes are inert by design (DOTNET_UseGCWriteBarrierCopy=0), but " + broken);
            return 1;
        }

        if (!s_active && !onlyRaw)
        {
            if (wrong == 0 && notExercised == 0)
            {
                Console.WriteLine("PASS (scopes inert)");
                return 100;
            }
            Console.WriteLine("FAIL: scopes inert but a case read back wrong");
            return 1;
        }

        if (wrong == 0 && notExercised == 0)
        {
            Console.WriteLine("PASS");
            return 100;
        }

        if (!s_active && onlyRaw)
        {
            // Raw is never counted as wrong; report as observed.
            Console.WriteLine("PASS (raw, scopes inert)");
            return 100;
        }

        string first = failures.Count > 0 ? failures[0] : "unknown";
        Console.WriteLine("FAIL: " + first + (failures.Count > 1 ? $" (+{failures.Count - 1} more)" : ""));
        return 1;
    }

    private static bool Matches(Case c, string only)
    {
        return only == c.Id || only == c.Group;
    }

    private static readonly Variants[] VariantOrder =
    {
        Variants.Promoted, Variants.Young, Variants.StaticHolder, Variants.OtherThread,
    };

    private static string VariantName(Variants v) => v switch
    {
        Variants.Promoted => "promoted",
        Variants.Young => "young",
        Variants.StaticHolder => "static-holder",
        Variants.OtherThread => "other-thread",
        _ => "?",
    };

    private sealed class LineResult
    {
        public bool Entered;
        public bool InArena;
        public bool Walked;
        public long Reset;
        public long Fold;
        public int Read;       // 0 ok, 1 wrong, 2 exception
        public Type Exception;
        public string Note = "";
        public string Diag = "";

        public bool Exercised => !s_active || (Entered && InArena && (Walked || !s_walkReliable));
        public bool ReadOk => Read == 0;
    }

    private static void Tally(LineResult r, Case c, Direction dir, ref int ok, ref int wrong,
        ref int notExercised, List<string> failures)
    {
        bool raw = c.Group == "raw";
        if (raw)
        {
            // Outside the contract: record only, never counted as wrong and
            // never as a failed precondition.
            ok++;
            return;
        }
        if (!r.Exercised)
        {
            notExercised++;
            failures.Add($"{c.Id} dir={DirName(dir)} not exercised: {Why(r)}");
            return;
        }
        if (dir == Direction.Outside && s_active)
        {
            bool expectsReset = c.Control || c.ExpectReset;
            if (r.Reset > 0 && !expectsReset)
            {
                // A reset with an outside holder is the serious finding.
                wrong++;
                failures.Add($"{c.Id} dir=outside reset with a live outside reference ({r.Note}); read={ReadName(r)}");
                return;
            }
            if (r.Reset == 0 && expectsReset)
            {
                // The operation stores no arena reference; a fold means the
                // runtime recorded an escape it should not have.
                wrong++;
                failures.Add($"{c.Id} dir=outside expected a reset (no reference stored) but closed with a fold ({r.Note}); read={ReadName(r)}");
                return;
            }
            if (r.Reset == 0 && !expectsReset && r.Fold == 0)
            {
                // The outside direction requires a fold: the scope neither
                // reset nor folded, so the escape contract was not observed.
                wrong++;
                failures.Add($"{c.Id} dir=outside closed with neither reset nor fold ({r.Note}); read={ReadName(r)}");
                return;
            }
        }
        if (!r.ReadOk)
        {
            wrong++;
            failures.Add($"{c.Id} dir={DirName(dir)} read={ReadName(r)} ({r.Note})");
            return;
        }
        ok++;
    }

    private const string ControlNotReset = "control scope did not reset";

    private static string Why(LineResult r)
    {
        if (r.Note == ControlNotReset)
        {
            return "not run: the plain control scope did not reset (every close folds here), so a fold proves nothing";
        }
        if (!r.Entered)
        {
            return "the scope did not open";
        }
        if (!r.InArena)
        {
            return "the arena object was not served by the scope";
        }
        if (!r.Walked && s_walkReliable)
        {
            return "no GC folded the open scope (counter 8)";
        }
        return "?";
    }

    private static void Print(Case c, Direction dir, LineResult r, string variant)
    {
        string note = r.Note;
        if (!string.IsNullOrEmpty(variant))
        {
            note = string.IsNullOrEmpty(note) ? variant : variant + "; " + note;
        }
        if (!string.IsNullOrEmpty(c.Note))
        {
            note = string.IsNullOrEmpty(note) ? c.Note : note + "; " + c.Note;
        }
        if (dir == Direction.Young && s_active && !r.Walked && r.Diag.Length > 0)
        {
            note = note.Length == 0 ? r.Diag : note + "; " + r.Diag;
        }
        string closed = r.Reset > 0 ? "reset" : (r.Fold > 0 ? "fold" : "n/a");
        if (!s_active)
        {
            closed = "n/a";
        }
        string walked = !s_active ? "n/a" : (dir == Direction.Outside ? "n/a" : (r.Walked ? "yes" : "no"));
        Console.WriteLine(
            $"CASE {c.Id} dir={DirName(dir)} d-in-arena={(r.InArena ? "yes" : "no")} " +
            $"gc-folded={walked} closed={closed} read={ReadName(r)}" +
            (note.Length > 0 ? " :: " + note : ""));
    }

    private static string DirName(Direction d) => d == Direction.Young ? "young" : "outside";

    private static string ReadName(LineResult r) => r.Read switch
    {
        0 => "ok",
        1 => "WRONG",
        _ => "exception:" + (r.Exception?.Name ?? "Unknown"),
    };

    // ---------------------------------------------------------------------
    // Warming. Each case-direction is run at least 200 times with the same
    // scope-opening method and body shape used by the measured run (the body
    // skips its GCs and churn on warm calls), with a pause every 30 calls.

    private static void WarmYoung(Case c)
    {
        for (int i = 0; i < WarmCalls; i++)
        {
            PrepareValue(c, SeedBase + 3);
            ScopeYoung(c, SeedBase + 3, measure: false);
            ControlScope(i);
            if ((i % 30) == 0)
            {
                Thread.Sleep(1);
            }
        }
        // A measured shape once more without the counters being read.
        PrepareValue(c, SeedBase + 3);
        ScopeYoung(c, SeedBase + 3, measure: false);
        ControlScope(0);
    }

    private static void WarmOutside(Case c)
    {
        for (int i = 0; i < WarmCalls; i++)
        {
            Variants warmVariant = (c.OutsideVariants & Variants.Young) != 0
                ? Variants.Young
                : (c.OutsideVariants & Variants.StaticHolder);
            object dest = NewOutside(c, SeedBase + 5, warmVariant);
            s_staticDest = dest;
            ScopeOutside(c, SeedBase + 5, dest, warmVariant == Variants.StaticHolder, measure: false);
            s_staticDest = null;
            ControlScope(i);
            if ((i % 30) == 0)
            {
                Thread.Sleep(1);
            }
        }
        if (!s_poison)
        {
            ScopeChurn(globalWarm: true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrepareValue(Case c, long seed)
    {
        s_pending = c.Value(seed);
    }

    // One run of the case's operation with no scope open (library caches).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DryRunYoung(Case c)
    {
        PrepareValue(c, SeedBase + 1);
        try
        {
            if (c.Fill != null)
            {
                object d = c.Fill(s_pending);
                _ = c.ReadFill(d);
            }
            else
            {
                object d = c.YoungDest(SeedBase + 1);
                object y = s_pending;
                c.Store(d, y);
                _ = c.Read(d);
            }
        }
        catch
        {
            // A dry run is only a cache warmer; a failure here is reported by
            // the measured run.
        }
        s_pending = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DryRunOutside(Case c)
    {
        if (c.Control || c.OutsideVariants == Variants.None)
        {
            return;
        }
        try
        {
            object dest = NewOutside(c, SeedBase + 2, Variants.Young);
            object a = c.Value(SeedBase + 2);
            if (c.StaticStore != null)
            {
                c.StaticStore(dest, a);
                _ = c.StaticRead();
            }
            else
            {
                c.Store(dest, a);
                _ = c.Read(dest);
            }
            c.Cleanup?.Invoke(dest);
        }
        catch
        {
            // Only a cache warmer.
        }
        finally
        {
            s_pending = null;
            s_staticDest = null;
            s_staticValue = null;
        }
    }

    // ---------------------------------------------------------------------
    // Young direction.

    private static LineResult RunYoung(Case c, long seed)
    {
        LineResult r = new LineResult();
        try
        {
            // The GC must fold the open scope (counter 8): that is the
            // precondition of the young direction. Retry with a fresh scope
            // (up to three times) if it did not; a case whose scope is never
            // folded by a GC is not exercised.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                // A gen1 GC left over budget is escalated to a gen2 GC, which
                // spills the scope before the walk. Start each attempt with a
                // full collection so the gen1 budget is fresh.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                PrepareValue(c, seed);
                ScopeYoung(c, seed, measure: true);
                r.Entered = s_entered;
                r.InArena = s_dInArena;
                r.Walked = s_walked;
                r.Reset = s_resetDelta;
                r.Fold = s_foldDelta;
                r.Read = s_readStatus;
                r.Exception = s_exceptionType;
                r.Diag = $"bytes={s_bytesDelta} gcFolds={s_gcFoldDelta} checkFolds={s_checkFoldDelta} escapedFolds={s_escapeFoldDelta} escStore={s_storeEscDelta} escHandle={s_handleEscDelta} escSync={s_syncEscDelta}";
                ControlScope(attempt);
                if (s_walked || !s_walkReliable || s_readStatus != 0)
                {
                    break;
                }
                if (attempt < 2)
                {
                    r.Note = "retried after a GC spilled the scope";
                }
            }
        }
        catch (Exception e)
        {
            s_pending = null;
            r.Read = 2;
            r.Exception = e.GetType();
            r.Note = "body threw " + e.GetType().Name;
        }
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ScopeYoung(Case c, long seed, bool measure)
    {
        long r0 = C(RegionsResetAtClose);
        long f0 = FoldSum();
        long g0 = C(RegionsFoldedGc);
        long c0 = C(CheckFolds);
        long e0 = C(EscapedGcFolds) + C(EscapedCloses);
        long b0 = C(BytesAllocated);
        long es0 = C(43), eh0 = C(44), ey0 = C(45);
        long q0 = C(EnterQuanta);
        bool e = Enter();
        s_enterQuantum = C(EnterQuanta) > q0;
        s_entered = e;
        YoungBody(c, seed, measure);
        if (e)
        {
            s_exit();
        }
        s_resetDelta = C(RegionsResetAtClose) - r0;
        s_foldDelta = FoldSum() - f0;
        s_gcFoldDelta = C(RegionsFoldedGc) - g0;
        s_checkFoldDelta = C(CheckFolds) - c0;
        s_escapeFoldDelta = C(EscapedGcFolds) + C(EscapedCloses) - e0;
        s_bytesDelta = C(BytesAllocated) - b0;
        s_storeEscDelta = C(43) - es0;
        s_handleEscDelta = C(44) - eh0;
        s_syncEscDelta = C(45) - ey0;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void YoungBody(Case c, long seed, bool measure)
    {
        s_exceptionType = null;
        s_readStatus = 0;

        long c34 = C(SlowPathAllocs);

        object d;
        if (c.Fill != null)
        {
            object y = s_pending;
            d = c.Fill(y);
        }
        else
        {
            d = c.YoungDest(seed);
        }

        s_dInArena = C(OpenOnContext) == 1 && (s_enterQuantum || ((C(SlowPathAllocs) - c34) >= 1));

        if (c.Fill == null)
        {
            object y = s_pending;
            c.Store(d, y);
        }
        s_pending = null;

        if (!measure)
        {
            return;
        }

        long w0 = C(RegionsFoldedGc);
        CollectTwice();
        s_walked = C(RegionsFoldedGc) > w0;

        try
        {
            object read = c.Fill != null ? c.ReadFill(d) : c.Read(d);
            Func<object, long, bool> check = c.Check ?? Values.Matches;
            s_readStatus = check(read, seed) ? 0 : 1;
        }
        catch (Exception e)
        {
            s_exceptionType = e.GetType();
            s_readStatus = 2;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectTwice()
    {
        for (int round = 0; round < 2; round++)
        {
            GC.Collect(0);
            GC.Collect(1, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }

    // ---------------------------------------------------------------------
    // Outside direction.

    private static LineResult RunOutside(Case c, long seed, Variants variant)
    {
        LineResult r = new LineResult();
        if (s_active && !s_controlReset)
        {
            // Not run: without a resetting control nothing could tell this
            // case's fold from every scope's fold. Why() says so.
            r.Note = ControlNotReset;
            return r;
        }
        object dest = null;
        try
        {
            dest = NewOutside(c, seed, variant);
            s_staticDest = variant == Variants.StaticHolder ? dest : null;

            ScopeOutside(c, seed, dest, variant == Variants.StaticHolder, measure: true);

            r.Entered = s_entered;
            r.InArena = s_dInArena;
            // The outside direction needs no GC while the scope is open, so a
            // GC fold is not a precondition; Print shows gc-folded=n/a for it.
            r.Walked = true;
            r.Reset = s_resetDelta;
            r.Fold = s_foldDelta;
            r.Read = s_readStatus;
            r.Exception = s_exceptionType;
            ControlScope(0);

            // Churn after the close: later scopes reuse a wrongly reset region
            // and overwrite it. Then read through the holder. The read happens
            // whether the close reset or folded; a reset is the finding unless
            // the case stored no arena reference (a control).
            if (s_active && !s_poison)
            {
                ScopeChurn(globalWarm: false);
            }
            GC.Collect();
            GC.Collect();
            r.Read = c.Control
                ? (s_controlReadOk ? 0 : (s_exceptionType != null ? 2 : 1))
                : ReadAfterClose(c, dest, variant, seed);
            if (r.Read == 2)
            {
                r.Exception = s_exceptionType;
            }
        }
        catch (Exception e)
        {
            r.Read = 2;
            r.Exception = e.GetType();
            r.Note = e.GetType().Name;
        }
        finally
        {
            if (c.Cleanup != null)
            {
                try
                {
                    c.Cleanup(dest);
                }
                catch
                {
                    // Cleanup must not change the observation.
                }
            }
            s_staticDest = null;
            s_staticValue = null;
        }
        return r;
    }

    private static int ReadAfterClose(Case c, object dest, Variants variant, long seed)
    {
        try
        {
            object value = (variant == Variants.StaticHolder && c.StaticStore != null)
                ? c.StaticRead()
                : c.Read(dest);
            Func<object, long, bool> check = c.Check ?? Values.Matches;
            return check(value, seed) ? 0 : 1;
        }
        catch (Exception e)
        {
            s_exceptionType = e.GetType();
            return 2;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object NewOutside(Case c, long seed, Variants variant)
    {
        if (variant == Variants.StaticHolder && c.StaticStore != null)
        {
            return null;
        }
        Func<long, object> factory = c.OutsideDest ?? c.YoungDest;
        if (factory == null)
        {
            return null;
        }
        object dest = factory(seed);
        switch (variant)
        {
            case Variants.Promoted:
                GC.Collect();
                GC.Collect();
                break;
            case Variants.OtherThread:
                dest = MakeOnOtherThread(factory, seed);
                break;
        }
        return dest;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object MakeOnOtherThread(Func<long, object> factory, long seed)
    {
        object result = null;
        Thread t = new Thread(() => { result = factory(seed); });
        t.Start();
        t.Join();
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ScopeOutside(Case c, long seed, object dest, bool staticVariant, bool measure)
    {
        long r0 = C(RegionsResetAtClose);
        long f0 = FoldSum();
        long q0 = C(EnterQuanta);
        bool e = Enter();
        s_enterQuantum = C(EnterQuanta) > q0;
        s_entered = e;
        OutsideBody(c, seed, dest, staticVariant, measure);
        if (e)
        {
            s_exit();
        }
        s_resetDelta = C(RegionsResetAtClose) - r0;
        s_foldDelta = FoldSum() - f0;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void OutsideBody(Case c, long seed, object dest, bool staticVariant, bool measure)
    {
        s_exceptionType = null;
        s_readStatus = 0;

        long c34 = C(SlowPathAllocs);
        object a = c.Value(seed);
        s_dInArena = C(OpenOnContext) == 1 && (s_enterQuantum || ((C(SlowPathAllocs) - c34) >= 1));

        s_controlReadOk = false;
        if (c.Control)
        {
            try
            {
                s_controlReadOk = c.ControlCheck(dest, a);
            }
            catch (Exception e)
            {
                s_exceptionType = e.GetType();
            }
        }
        else if (staticVariant && c.StaticStore != null)
        {
            c.StaticStore(dest, a);
        }
        else
        {
            c.Store(dest, a);
        }

        if (!measure)
        {
            return;
        }

        // The outside direction needs no GC while the scope is open; the
        // close itself decides reset against fold. Nothing to read here.
    }

    // ---------------------------------------------------------------------
    // Churn: scopes that fill about 64 KB, so a region wrongly reset by an
    // outside case is overwritten before it is read back.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ScopeChurn(bool globalWarm)
    {
        // The warm calls use one scope; the measured ones use 1000. The same
        // method body does both, so the measured run executes optimized code.
        int count = globalWarm ? 1 : ChurnScopes;
        for (int i = 0; i < count; i++)
        {
            bool e = Enter();
            ChurnBody(i);
            if (e)
            {
                s_exit();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ChurnBody(int i)
    {
        byte[] b = new byte[ChurnBytes];
        b.AsSpan().Fill((byte)(i * 7));
        b[i % ChurnBytes] = 1;
        GC.KeepAlive(b);
    }

    // ---------------------------------------------------------------------
    // Control: a plain scope with no stored reference must reset.

    private static bool ControlResets()
    {
        for (int i = 0; i < 20; i++)
        {
            long r0 = C(RegionsResetAtClose);
            bool e = Enter();
            long f0 = FoldSum();
            ControlBody(i);
            if (e)
            {
                s_exit();
            }
            long reset = C(RegionsResetAtClose) - r0;
            long fold = FoldSum() - f0;
            if (e && reset > 0 && fold == 0)
            {
                return true;
            }
            if ((i % 30) == 0)
            {
                Thread.Sleep(1);
            }
        }
        return false;
    }

    // Seven plain scopes (the control's body): they reset. Follow every scope
    // that may fold, so that at most 2 of any 16 closes fold.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlScope(int i)
    {
        for (int k = 0; k < 7; k++)
        {
            bool e = Enter();
            ControlBody(i + k);
            if (e)
            {
                s_exit();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ControlBody(int i)
    {
        Holder h = new Holder();
        h.Ref = null;
        GC.KeepAlive(h);
    }

    // ---------------------------------------------------------------------
    // Global warm-up: every library path used by a later case runs once
    // outside a scope, and the churn method tiers up.

    private static void GlobalWarmup()
    {
        // The churn method: 300 single-scope calls so it and its body are
        // optimized before any measured churn.
        for (int i = 0; i < 300; i++)
        {
            bool e = Enter();
            ChurnBody(i);
            if (e)
            {
                s_exit();
            }
            if ((i % 30) == 0)
            {
                Thread.Sleep(1);
            }
        }

        // Control body, so the control itself runs optimized.
        for (int i = 0; i < 220; i++)
        {
            ControlBody(i);
            if ((i % 30) == 0)
            {
                Thread.Sleep(1);
            }
        }

        // Touch the values and types used by the cases.
        Payload p = Values.NewPayload(1);
        _ = Values.Matches(p, 1);
        _ = Values.NewText(1);
        _ = typeof(Holder).GetField("Ref");
        _ = typeof(PropHolder).GetProperty("Ref");
        _ = new List<object>();
        _ = new Dictionary<int, object>();
        _ = new Queue<object>();
        _ = new Stack<object>();
        _ = new ConcurrentQueue<object>();
        _ = new StringBuilder();
        _ = new Exception("warm");
        _ = new Version(1, 0);
        _ = Enumerable.Range(0, 1).ToArray();
        _ = Enumerable.Range(0, 1).ToList();
        _ = new int[1].AsSpan();
        _ = GCHandle.Alloc(p);
        GCHandle.Alloc(p).Free();
        _ = new WeakReference<object>(p);
        _ = new ConditionalWeakTable<object, object>();
        _ = ArrayPool<object>.Shared.Rent(1);
        _ = GC.AllocateUninitializedArray<object>(1);
        _ = GC.AllocateArray<object>(1);
        _ = RuntimeHelpers.GetUninitializedObject(typeof(Holder));
        _ = Activator.CreateInstance(typeof(CtorHolder), p);
        _ = new MyException("warm", null);
        _ = new Lazy<object>(() => p).Value;
        _ = new ThreadLocal<object>();
        _ = new AsyncLocal<object>();
        _ = new TaskCompletionSource<object>();
        _ = PtrToStruct("warm");

        // Reflection, IL and expression paths used inside measured scopes.
        InitIl();
        Holder h = new Holder();
        SmallStruct s = new SmallStruct { Ref = p };
        s_holderRef.SetValue(h, p);
        s_holderProp.SetValue(new PropHolder(), p);
        TypedReference tr = __makeref(s);
        s_smallRef.SetValueDirect(tr, p);
        s_assignHolder(h, p);
        s_ilStfld(h, p);
        s_ilStelem(new object[2], p);
        s_ilStobj(ref s, p);
        s_ilCpobj(ref s, ref s);
        ref object slot = ref h.Ref;
        s_ilStind(ref slot, p);
        _ = ClosedTarget(p);
        IEnumerator<object> iter1 = IteratorOne(p);
        iter1.MoveNext();
        _ = iter1.Current;
        s_pending = p;
        IEnumerator<object> iter2 = IteratorFromStatic();
        iter2.MoveNext();
        _ = iter2.Current;
        s_pending = null;
        _ = new Lazy<object>(LazyFromPending);
        _ = AsyncSync(p).Result;
        GC.KeepAlive(p);
        h = null;
        GC.Collect();
        GC.Collect();
    }
}
