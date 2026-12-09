// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Generative fuzzer for arena scopes (experimental GC prototype).
//
// From a seed, a generator plans a sequence of scopes. Each scope is a list of
// operations over fuzz objects (classes, arrays of references and of structs
// holding references, boxes, strings, delegates and closures, List,
// Dictionary, ConcurrentQueue, tuples, generic instantiations, exceptions),
// planned *outside* the scope against a shadow model, then executed inside the
// scope by an interpreter. The model knows by construction which objects are
// reachable from outside when the scope closes (statics, thread statics, a
// long-lived heap graph, GC handles of each kind, DependentHandle and
// ConditionalWeakTable, frames above the scope through ref/out parameters and
// return values, exceptions thrown through the scope and fields of outside
// exceptions, closures stored outside, mailboxes read by other threads,
// ThreadLocal, and locks and hash codes). After every close, after later
// scopes that reuse the memory and after GCs, every object the model says is
// reachable is walked together with its model: kind, id, payload, edges and
// object identity must match. Weakly held objects may be gone but never
// corrupt. The runtime is never asked whether an object escaped.
//
// Usage (run with DOTNET_gcServer=0 DOTNET_gcConcurrent=0):
//   ArenaFuzz [--seeds A-B | --seed N] [--scopes N] [--threads N] [--no-scopes]
//             [--only <kind>] [--replay seed:scope] [--reduce] [--digest]
//             [--max-fail-seeds N] [--quiet]
// Kinds for --only: see PlaceNames. Exit code 100 when every seed passed, 1 on
// the first failure (printed with its seed, scope, replay line and trace).
//
// Configurations: DOTNET_GCArenaUnsafeNoBarrier=1 DOTNET_GCArenaReuseAtClose=1
// (unsafe reuse: any escape corrupts, the fuzzer must fail) and with
// DOTNET_GCArenaSafeReset=1 (safe reset: the fuzzer must never fail).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class Api
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    public static readonly Func<nuint, bool> EnterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    public static readonly Action Exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    public static readonly Func<int, long> Counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    public static bool NoScopes;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool Enter(nuint hint) => !NoScopes && EnterSized(hint);
}

// SplitMix64: the same sequence on every runtime.
internal sealed class Rng
{
    private ulong _s;

    public Rng(ulong seed)
    {
        _s = seed ^ 0x9E3779B97F4A7C15UL;
        Next();
    }

    public ulong Next()
    {
        ulong z = (_s += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public int N(int n) => (int)(Next() % (ulong)n);
    public bool P(int percent) => N(100) < percent;
    public long L() => (long)(Next() >> 20);

    public static ulong Mix(ulong a, ulong b) => new Rng(a * 0x100000001B3UL ^ (b + 0x632BE59BD9B4E019UL)).Next();
}

internal static class H
{
    public static long Mix(long h, long v)
    {
        ulong x = (ulong)h ^ ((ulong)v + 0x9E3779B97F4A7C15UL + ((ulong)h << 6) + ((ulong)h >> 2));
        x = (x ^ (x >> 31)) * 0x7FB5D329728EA185UL;
        return (long)(x ^ (x >> 27));
    }
}

// ---------------------------------------------------------------------------
// Fuzz object types. Every fuzz object carries a content id (Id / Cid) and a
// payload, either in fields or in its first element.

internal sealed class FNode
{
    public long Id;
    public long Pay;
    public object A, B, C;
    public byte[] Data;
    // RuntimeHelpers.GetHashCode(this) when taken inside a scope; 0 when never taken.
    public int HashCode;
}

internal struct FStruct
{
    public long Id;
    public object Ref;
    public long Pay2;
}

internal sealed class FClosure
{
    public long Id, Pay;
    public object Cap;

    public object Get(int k) => (k == 0) ? Cap : (k == 1) ? (object)Id : (object)Pay;
}

internal interface IFGen
{
    long Id { get; }
    long Pay { get; }
    object Ref { get; set; }
    int Variant { get; }
    // The reference held by Value (variants 0 and 3), else null.
    object ValueRef { get; }
    long ValueSum();
}

internal struct M4 { public long X; }
internal struct M5 { public long X; public int Y; }
internal struct M6 { public long X; public object O; }
internal struct M7 { public long X; public long Z; }
internal sealed class C8 { public long X; }
internal sealed class C9 { public long X; }
internal sealed class C10 { public long X; }
internal sealed class C11 { public long X; }

internal sealed class FGen<T> : IFGen
{
    public long GId, GPay;
    public object R;
    public T Value;
    public int V;

    public long Id => GId;
    public long Pay => GPay;
    public object Ref { get => R; set => R = value; }
    public int Variant => V;
    public object ValueRef => GenVal.Ref(Value);
    public long ValueSum() => GenVal.Sum(Value);
}

internal static class GenVal
{
    public static object Ref<T>(T v)
    {
        if (typeof(T) == typeof(object)) return (object)v;
        if (typeof(T) == typeof(FStruct)) return ((FStruct)(object)v).Ref;
        return null;
    }

    public static long Sum<T>(T v)
    {
        if (typeof(T) == typeof(object)) return 0;
        if (typeof(T) == typeof(string)) { string s = (string)(object)v; return (s == null) ? -1 : Str.Sum(s); }
        if (typeof(T) == typeof(long)) return (long)(object)v;
        if (typeof(T) == typeof(FStruct)) { var f = (FStruct)(object)v; return H.Mix(f.Id, f.Pay2); }
        if (typeof(T) == typeof(M4)) return ((M4)(object)v).X;
        if (typeof(T) == typeof(M5)) { var m = (M5)(object)v; return m.X + m.Y; }
        if (typeof(T) == typeof(M6)) { var m = (M6)(object)v; return m.X + ((m.O == null) ? 0 : 1); }
        if (typeof(T) == typeof(M7)) { var m = (M7)(object)v; return m.X ^ m.Z; }
        if (typeof(T) == typeof(C8)) return ((C8)(object)v)?.X ?? -1;
        if (typeof(T) == typeof(C9)) return ((C9)(object)v)?.X ?? -1;
        if (typeof(T) == typeof(C10)) return ((C10)(object)v)?.X ?? -1;
        if (typeof(T) == typeof(C11)) return ((C11)(object)v)?.X ?? -1;
        return -2;
    }

    public const int Variants = 12;

    // The value sum the model expects for a variant (no allocation).
    public static long Expected(int variant, long cid, long pay)
    {
        switch (variant)
        {
            case 0: return 0;
            case 1: return Str.Sum(Str.GenString(cid));
            case 2: return pay * 7;
            case 3: return H.Mix(cid + 1, pay);
            case 4: return pay + 4;
            case 5: return (pay + 5) + 5;
            case 6: return (pay + 6) + 0;
            case 7: return (pay + 7) ^ pay;
            default: return pay + variant;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IFGen Make(int variant, long cid, long pay, object r, object v)
    {
        switch (variant)
        {
            case 0: return new FGen<object> { GId = cid, GPay = pay, R = r, Value = v, V = 0 };
            case 1: return new FGen<string> { GId = cid, GPay = pay, R = r, Value = Str.GenString(cid), V = 1 };
            case 2: return new FGen<long> { GId = cid, GPay = pay, R = r, Value = pay * 7, V = 2 };
            case 3: return new FGen<FStruct> { GId = cid, GPay = pay, R = r, Value = new FStruct { Id = cid + 1, Ref = v, Pay2 = pay }, V = 3 };
            case 4: return new FGen<M4> { GId = cid, GPay = pay, R = r, Value = new M4 { X = pay + 4 }, V = 4 };
            case 5: return new FGen<M5> { GId = cid, GPay = pay, R = r, Value = new M5 { X = pay + 5, Y = 5 }, V = 5 };
            case 6: return new FGen<M6> { GId = cid, GPay = pay, R = r, Value = new M6 { X = pay + 6 }, V = 6 };
            case 7: return new FGen<M7> { GId = cid, GPay = pay, R = r, Value = new M7 { X = pay + 7, Z = pay }, V = 7 };
            case 8: return new FGen<C8> { GId = cid, GPay = pay, R = r, Value = new C8 { X = pay + 8 }, V = 8 };
            case 9: return new FGen<C9> { GId = cid, GPay = pay, R = r, Value = new C9 { X = pay + 9 }, V = 9 };
            case 10: return new FGen<C10> { GId = cid, GPay = pay, R = r, Value = new C10 { X = pay + 10 }, V = 10 };
            default: return new FGen<C11> { GId = cid, GPay = pay, R = r, Value = new C11 { X = pay + 11 }, V = 11 };
        }
    }
}

internal sealed class FuzzException : Exception
{
    public long Id, Pay;
    public object Payload;

    public FuzzException(long id, long pay, object payload) : base(Str.ExcMessage(id))
    {
        Id = id;
        Pay = pay;
        Payload = payload;
    }
}

// A failure found by a check (thrown on the checking thread, outside scopes).
internal sealed class FuzzFail : Exception
{
    public FuzzFail(string message) : base(message) { }
}

internal static class Str
{
    public static string Make(long cid, long pay) => "S" + cid.ToString() + ":" + pay.ToString();
    public static string GenString(long cid) => "G" + cid.ToString();
    public static string ExcMessage(long id) => "E" + id.ToString();

    public static long Sum(string s)
    {
        long h = s.Length;
        for (int i = 0; i < s.Length; i++)
        {
            h = (h * 31) + s[i];
        }
        return h;
    }

    // String operations (the model computes the same result outside the scope).
    public static string Apply(int variant, string a, string b, long p)
    {
        switch (variant)
        {
            case 0: return string.Concat(a, b ?? "");
            case 1: return a.Substring(1);
            case 2: return string.Join("|", a, b ?? "-");
            case 3: return a.ToUpperInvariant();
            case 4: return a.Replace('S', 'T');
            default: return $"{a}/{p}";
        }
    }
}

// ---------------------------------------------------------------------------
// Kinds, places and plans.

internal enum K : byte { Node, ObjArr, StructArr, Boxed, Str, LongArr, Del, List, Dict, CQueue, Tuple, Gen, Exc, Count }

// Places outside a scope that can keep a scope object reachable.
internal enum PK : byte
{
    Static, ThreadStatic, Heap, HNormal, HWeak, HWeakTrack, HPinned, Dependent, Cwt,
    Local, Out, Return, Exception, ExcField, Closure, Mailbox, ThreadLocal, Lock, Count,
}

internal static class Places
{
    public static readonly string[] Names =
    {
        "static", "threadstatic", "heap", "handle-normal", "handle-weak", "handle-weaktrack", "handle-pinned",
        "dependent", "cwt", "local", "out", "return", "exception", "exc-field", "closure", "mailbox",
        "threadlocal", "lock",
    };

    // Number of slots of each place kind held in the model (0: not a model place).
    public static int Slots(PK k)
    {
        switch (k)
        {
            case PK.Static: return 16;
            case PK.Heap: return 16;
            case PK.ThreadStatic:
            case PK.HNormal:
            case PK.HWeak:
            case PK.HWeakTrack:
            case PK.HPinned:
            case PK.Dependent:
            case PK.Cwt:
            case PK.Closure:
            case PK.ThreadLocal:
                return 4;
            default:
                return 0;
        }
    }

    public static bool Weak(PK k) => (k == PK.HWeak) || (k == PK.HWeakTrack);

    // Places a scope body can read back into a register.
    public static bool Loadable(PK k) =>
        (k == PK.Static) || (k == PK.ThreadStatic) || (k == PK.Heap) || (k == PK.HNormal) || (k == PK.HPinned) ||
        (k == PK.Dependent) || (k == PK.Cwt) || (k == PK.Closure) || (k == PK.ThreadLocal);

    // Places addressed by a ref (stores can use every 'via').
    public static bool RefPlace(PK k) => (k == PK.Static) || (k == PK.ThreadStatic) || (k == PK.Heap);

    public static int Parse(string name)
    {
        for (int i = 0; i < Names.Length; i++)
        {
            if (Names[i] == name)
            {
                return i;
            }
        }
        return -1;
    }
}

internal enum OC : byte
{
    Alloc, Link, Append, Load, Store, Clear, Move, CopyRange, Clone, Unbox, StructCopy, Linq, StrOp,
    Hash, LockOut, ThrowIn, ThrowOutside, Gc, Nested, Deep, FinallyRead, Check, SetLocal, SetOut, SetRet,
    ThrowThrough, Send, Receive, Forward, Garbage,
}

internal struct Op
{
    public OC Code;
    public int A, B, C, D, E, F, Via;
    public long P, Q;

    public override string ToString()
    {
        switch (Code)
        {
            case OC.Alloc: return $"Alloc r{A} = new {(K)B}(var={C}, n={D}, init=r{E},r{F}, cid={Q}, pay={P})";
            case OC.Link: return $"Link r{A}.slot[{B}] = {(C < 0 ? "null" : "r" + C)} via={Via}";
            case OC.Append: return $"Append r{A}.Add(r{C})";
            case OC.Load: return $"Load r{A} = {Places.Names[B]}[{C}]";
            case OC.Store: return $"Store {Places.Names[B]}[{C}] = r{A} via={Via}";
            case OC.Clear: return $"Clear {Places.Names[B]}[{C}] via={Via}";
            case OC.Move: return $"Move {Places.Names[B]}[{C}] -> {Places.Names[D]}[{E}], clear first";
            case OC.CopyRange: return $"CopyRange r{A}[{C}..+{E}] -> r{B}[{D}] method={Via}";
            case OC.Clone: return $"Clone r{B} = r{A}.Clone() cid={Q}";
            case OC.Unbox: return $"Unbox r{B}[{C}] = (FStruct)r{A}";
            case OC.StructCopy: return $"StructCopy r{B}[{D}] = r{A}[{C}]";
            case OC.Linq: return $"Linq r{B} = r{A} variant={Via} cid={Q}";
            case OC.StrOp: return $"StrOp r{C} = op{Via}(r{A}, r{B}, {P})";
            case OC.Hash: return $"Hash r{A} lock={Via}";
            case OC.LockOut: return $"LockOutside target[{A}] wait={Via}";
            case OC.ThrowIn: return $"ThrowIn payload=r{A} -> r{B} cid={Q}";
            case OC.ThrowOutside: return $"ThrowOutside excs[{A}]";
            case OC.Gc: return $"GC.Collect({A}) mode={Via}";
            case OC.Nested: return $"Nested scope over next {A} ops";
            case OC.Deep: return $"Deep depth={A} over next {B} ops style={Via}";
            case OC.FinallyRead: return $"FinallyRead r{A} over next {B} ops expect={P}";
            case OC.Check: return $"Check r{A} expect={P}";
            case OC.SetLocal: return $"SetLocal local{A} = r{C}";
            case OC.SetOut: return $"SetOut out = r{C}";
            case OC.SetRet: return $"SetRet return r{C}";
            case OC.ThrowThrough: return (Via == 1) ? $"ThrowThrough outside excs[{C}]" : $"ThrowThrough payload=r{A} data=r{B} cid={Q}";
            case OC.Send: return $"Send mailbox[{C}] = r{A} hash={Q}";
            case OC.Receive: return "Receive";
            case OC.Forward: return $"Forward inbox[{A}]";
            case OC.Garbage: return $"Garbage {A} KB";
            default: return Code.ToString();
        }
    }
}

internal sealed class Plan
{
    public int Scope;
    public bool Scoped;
    public int Shape;
    public nuint Hint;
    public int Depth;
    public bool FilterChurn;
    public int Hold;
    public int Draws;
    public List<Op> Ops = new List<Op>();
    // Model uids of the stack outputs: local0, local1, out, return, exception (-1: none).
    public int[] Held = { -1, -1, -1, -1, -1 };
    public bool Throws;

    public static readonly string[] ShapeNames =
        { "plain", "finally", "catch-exit", "filter-exit", "split-frames", "noopt", "generic", "deep-opener" };

    public string Text()
    {
        var sb = new StringBuilder();
        sb.Append($"  scope {Scope}: {(Scoped ? "scoped" : "outside")} shape={ShapeNames[Shape]} hint={Hint} depth={Depth} hold={Hold} filterChurn={FilterChurn}\n");
        for (int i = 0; i < Ops.Count; i++)
        {
            sb.Append($"    [{i}] {Ops[i]}\n");
        }
        return sb.ToString();
    }
}

// ---------------------------------------------------------------------------
// Shared outside places (statics are partitioned between worker threads).

internal static class S
{
    public static object S0, S1, S2, S3, S4, S5, S6, S7, S8, S9, S10, S11, S12, S13, S14, S15;
    [ThreadStatic] public static object T0;
    [ThreadStatic] public static object T1;
    [ThreadStatic] public static object T2;
    [ThreadStatic] public static object T3;

    public static ref object Static(int i)
    {
        switch (i)
        {
            case 0: return ref S0;
            case 1: return ref S1;
            case 2: return ref S2;
            case 3: return ref S3;
            case 4: return ref S4;
            case 5: return ref S5;
            case 6: return ref S6;
            case 7: return ref S7;
            case 8: return ref S8;
            case 9: return ref S9;
            case 10: return ref S10;
            case 11: return ref S11;
            case 12: return ref S12;
            case 13: return ref S13;
            case 14: return ref S14;
            default: return ref S15;
        }
    }

    public static ref object TS(int i)
    {
        switch (i)
        {
            case 0: return ref T0;
            case 1: return ref T1;
            case 2: return ref T2;
            default: return ref T3;
        }
    }

    public static FieldInfo[] StaticFields = Enumerable.Range(0, 16)
        .Select(i => typeof(S).GetField("S" + i, BindingFlags.Public | BindingFlags.Static)).ToArray();

    public static ThreadLocal<object>[] TL = Enumerable.Range(0, 4).Select(_ => new ThreadLocal<object>()).ToArray();
    public static ConditionalWeakTable<object, object>[] Cwt =
        Enumerable.Range(0, 4).Select(_ => new ConditionalWeakTable<object, object>()).ToArray();

    public static object[] LockTargets = Enumerable.Range(0, 4).Select(_ => new object()).ToArray();
    public static int[] LockHashes = LockTargets.Select(o => RuntimeHelpers.GetHashCode(o)).ToArray();

    // Mailboxes: worker t sends in slots [t * 8, t * 8 + 8); any thread receives.
    // State 0 empty, 1 full, 2 being received.
    public const int MailSlots = 128;
    public static object[] MailObj = new object[MailSlots];
    public static long[] MailHash = new long[MailSlots];
    public static long[] MailTag = new long[MailSlots];
    public static int[] MailState = new int[MailSlots];
}

// Per worker thread: outside places and the in-scope bookkeeping (primitive
// fields only, so writing them inside a scope is not an escape).
internal sealed class Ctx
{
    public int T, NThreads;
    public long Seed;
    public object[] Heap = new object[16];
    public GCHandle[][] Handles = new GCHandle[4][];
    public DependentHandle[] Dep = new DependentHandle[4];
    public FNode[] Anchors = new FNode[4];
    public FuzzException[] Excs = new FuzzException[4];
    public Action<object>[] ClosSet = new Action<object>[4];
    public Func<object>[] ClosGet = new Func<object>[4];
    public object[] Inbox = new object[8];
    public long[] InboxHash = new long[8];
    public long[] InboxTag = new long[8];
    public long Received, Forwarded;

    public long Acc;
    public int BadOp = -1;
    public int BadCode;
    public long BadGot, BadWant;
    public string BadText;
    public Plan Plan;
    public int CurScope;

    public static readonly GCHandleType[] HandleTypes =
        { GCHandleType.Normal, GCHandleType.Weak, GCHandleType.WeakTrackResurrection, GCHandleType.Pinned };

    public Ctx(int t, int nthreads, long seed)
    {
        T = t;
        NThreads = nthreads;
        Seed = seed;
        for (int k = 0; k < 4; k++)
        {
            Handles[k] = new GCHandle[4];
            for (int i = 0; i < 4; i++)
            {
                Handles[k][i] = GCHandle.Alloc(null, HandleTypes[k]);
            }
        }
        for (int i = 0; i < 4; i++)
        {
            Anchors[i] = new FNode { Id = -1 - i };
            Dep[i] = new DependentHandle(Anchors[i], null);
            Excs[i] = new FuzzException(-1, 0, null);
            Excs[i].Data["p"] = null;
            MakeClosure(out ClosSet[i], out ClosGet[i]);
        }
    }

    private static void MakeClosure(out Action<object> set, out Func<object> get)
    {
        object cell = null;
        set = v => cell = v;
        get = () => cell;
    }

    public void Bad(int op, int code, long got, long want)
    {
        if (BadOp < 0)
        {
            BadOp = op;
            BadCode = code;
            BadGot = got;
            BadWant = want;
        }
    }

    public void Release()
    {
        for (int k = 0; k < 4; k++)
        {
            for (int i = 0; i < 4; i++)
            {
                Handles[k][i].Free();
            }
        }
        for (int i = 0; i < 4; i++)
        {
            Dep[i].Dispose();
            S.Cwt[i].Remove(Anchors[i]);
        }
    }
}

// ---------------------------------------------------------------------------
// Shadow model.

internal sealed class MObj
{
    public int Uid;
    public K Kind;
    public long Cid, Pay;
    public int Var;
    public int Birth;          // scope number, -1 outside any scope
    public bool Frozen;        // handed to another thread: never mutated again
    public List<int> Slots = new List<int>();
    public string S;           // Str
    public long[] EIds, EPay2; // StructArr elements
    public int Len;            // ObjArr length

    public override string ToString() =>
        $"uid {Uid} {Kind}{(Kind == K.Gen ? "<v" + Var + ">" : "")} cid={Cid} pay={Pay} born in {(Birth < 0 ? "no scope" : "scope " + Birth)}";

    public bool Mutable =>
        !Frozen && ((Kind == K.Node) || (Kind == K.ObjArr) || (Kind == K.StructArr) || (Kind == K.List) ||
                    (Kind == K.Dict) || (Kind == K.CQueue) || (Kind == K.Gen) || (Kind == K.Exc));

    // Slots a Link can set (CQueue only appends).
    public int SettableSlots => Mutable && (Kind != K.CQueue) ? ((Kind == K.Gen) ? 1 : Slots.Count) : 0;
}

internal sealed class Model
{
    public readonly Dictionary<int, MObj> Objs = new Dictionary<int, MObj>();
    public readonly int[][] Places = new int[(int)PK.Count][];
    // Uids held by frames above the scopes (stack outputs being held).
    public readonly List<int> Stack = new List<int>();
    public readonly int[] ExcRoots = new int[4];
    private int _nextUid = 1;
    private long _nextCid;

    public Model(int thread)
    {
        _nextCid = ((long)(thread + 1) << 40) + 1;
        for (int k = 0; k < (int)PK.Count; k++)
        {
            Places[k] = Enumerable.Repeat(-1, Places_Slots((PK)k)).ToArray();
        }
    }

    private static int Places_Slots(PK k) => global::Places.Slots(k);

    public MObj New(K kind, int birth, long pay)
    {
        var o = new MObj { Uid = _nextUid++, Kind = kind, Cid = _nextCid++, Pay = pay, Birth = birth };
        Objs[o.Uid] = o;
        return o;
    }

    public MObj Get(int uid) => (uid < 0) ? null : Objs[uid];

    public IEnumerable<int> StrongRoots()
    {
        for (int k = 0; k < (int)PK.Count; k++)
        {
            if (global::Places.Weak((PK)k))
            {
                continue;
            }
            foreach (int u in Places[k])
            {
                if (u >= 0) yield return u;
            }
        }
        foreach (int u in ExcRoots)
        {
            if (u >= 0) yield return u;
        }
        foreach (int u in Stack)
        {
            if (u >= 0) yield return u;
        }
    }

    public HashSet<int> Reach(IEnumerable<int> roots)
    {
        var seen = new HashSet<int>();
        var work = new Stack<int>();
        foreach (int r in roots)
        {
            if (r >= 0 && seen.Add(r)) work.Push(r);
        }
        while (work.Count > 0)
        {
            MObj o = Objs[work.Pop()];
            foreach (int s in o.Slots)
            {
                if (s >= 0 && seen.Add(s)) work.Push(s);
            }
        }
        return seen;
    }

    // Drops model objects no root (strong or weak) reaches.
    public void Prune(IEnumerable<int> extraRoots)
    {
        var roots = new List<int>(StrongRoots());
        roots.AddRange(Places[(int)PK.HWeak]);
        roots.AddRange(Places[(int)PK.HWeakTrack]);
        roots.AddRange(extraRoots);
        HashSet<int> live = Reach(roots);
        var dead = Objs.Keys.Where(u => !live.Contains(u)).ToList();
        foreach (int u in dead)
        {
            Objs.Remove(u);
        }
    }

    public void Freeze(int uid)
    {
        foreach (int u in Reach(new[] { uid }))
        {
            Objs[u].Frozen = true;
        }
    }

    // ---- Expected values -------------------------------------------------

    public static int DataSum(long pay)
    {
        int s = 0;
        for (int i = 0; i < 16; i++) s += (byte)(pay + (i * 7));
        return s;
    }

    // Shallow value of an object (no edges): what Walk.Shallow returns.
    public long Shallow(int uid)
    {
        MObj o = Get(uid);
        if (o == null) return 1;
        switch (o.Kind)
        {
            case K.Node: return H.Mix(H.Mix(10, o.Cid), o.Pay + DataSum(o.Pay));
            case K.ObjArr: return H.Mix(H.Mix(11, o.Len), o.Cid);
            case K.StructArr: return H.Mix(H.Mix(12, o.EIds.Length), o.EIds[0] + o.EPay2[0]);
            case K.Boxed: return H.Mix(H.Mix(13, o.Cid), o.Pay);
            case K.Str: return H.Mix(14, Str.Sum(o.S));
            case K.LongArr: return H.Mix(H.Mix(15, o.Cid), o.Pay);
            case K.Del: return H.Mix(H.Mix(16, o.Cid), o.Pay);
            case K.List: return H.Mix(H.Mix(17, o.Slots.Count + 1), o.Cid);
            case K.Dict: return H.Mix(H.Mix(18, o.Slots.Count + 1), o.Cid);
            case K.CQueue: return H.Mix(H.Mix(19, o.Slots.Count + 1), o.Cid);
            case K.Tuple: return H.Mix(20, o.Cid);
            case K.Gen: return H.Mix(H.Mix(H.Mix(21, o.Cid), o.Pay), GenVal.Expected(o.Var, o.Cid, o.Pay));
            case K.Exc: return H.Mix(H.Mix(22, o.Cid), o.Pay);
            default: return -1;
        }
    }

    // Deep hash of the model graph from uid; equals Walk.DeepHash of the
    // objects when they are intact.
    public long DeepHash(int uid)
    {
        var seen = new Dictionary<int, int>();
        return DeepHash(uid, seen);
    }

    private long DeepHash(int uid, Dictionary<int, int> seen)
    {
        if (uid < 0) return 1;
        MObj o = Objs[uid];
        // Strings by value: string operations may return an existing instance.
        if (o.Kind == K.Str) return Shallow(uid);
        if (seen.TryGetValue(uid, out int idx)) return H.Mix(2, idx);
        seen[uid] = seen.Count;
        long h = Shallow(uid);
        if (o.Kind == K.StructArr)
        {
            for (int i = 0; i < o.EIds.Length; i++)
            {
                h = H.Mix(H.Mix(h, o.EIds[i]), o.EPay2[i]);
                h = H.Mix(h, DeepHash(o.Slots[i], seen));
            }
            return h;
        }
        if (o.Kind == K.Gen && o.Var != 0 && o.Var != 3)
        {
            return H.Mix(H.Mix(h, DeepHash(o.Slots[0], seen)), 1);
        }
        foreach (int s in o.Slots)
        {
            h = H.Mix(h, DeepHash(s, seen));
        }
        return h;
    }
}

// ---------------------------------------------------------------------------
// Reading actual objects.

internal static class Walk
{
    public static int DataSum(byte[] d)
    {
        if (d == null || d.Length != 16) return -1;
        int s = 0;
        for (int i = 0; i < d.Length; i++) s += d[i];
        return s;
    }

    private static long Id0(object o) => (o is long l) ? l : -7;

    // Shallow value (no edges). Throws on objects too corrupt to read.
    public static long Shallow(object a)
    {
        switch (a)
        {
            case null: return 1;
            case FNode n: return H.Mix(H.Mix(10, n.Id), n.Pay + DataSum(n.Data));
            case object[] arr: return H.Mix(H.Mix(11, arr.Length), arr.Length > 0 ? Id0(arr[0]) : -8);
            case FStruct[] sa: return H.Mix(H.Mix(12, sa.Length), sa.Length > 0 ? sa[0].Id + sa[0].Pay2 : -8);
            case FStruct b: return H.Mix(H.Mix(13, b.Id), b.Pay2);
            case string s: return H.Mix(14, Str.Sum(s));
            case long[] la: return (la.Length == 4 && la[2] == la[1] * 3 && la[3] == ~la[1]) ? H.Mix(H.Mix(15, la[0]), la[1]) : -15;
            case Func<int, object> d: return H.Mix(H.Mix(16, Id0(d(1))), Id0(d(2)));
            case List<object> l: return H.Mix(H.Mix(17, l.Count), l.Count > 0 ? Id0(l[0]) : -8);
            case Dictionary<long, object> dd: return H.Mix(H.Mix(18, dd.Count), dd.TryGetValue(0, out object z) ? Id0(z) : -8);
            case ConcurrentQueue<object> q: { object first; q.TryPeek(out first); return H.Mix(H.Mix(19, q.Count), Id0(first)); }
            case Tuple<long, object, object> t: return H.Mix(20, t.Item1);
            case IFGen g: return H.Mix(H.Mix(H.Mix(21, g.Id), g.Pay), g.ValueSum());
            case FuzzException e: return (e.Message == Str.ExcMessage(e.Id)) ? H.Mix(H.Mix(22, e.Id), e.Pay) : -22;
            default: return H.Mix(99, a.GetType().Name.Length);
        }
    }

    // Edges in model slot order.
    public static object[] Edges(object a)
    {
        switch (a)
        {
            case FNode n: return new[] { n.A, n.B, n.C };
            case object[] arr: return arr.Skip(1).ToArray();
            case FStruct[] sa: return sa.Select(e => e.Ref).ToArray();
            case FStruct b: return new[] { b.Ref };
            case Func<int, object> d: return new[] { d(0) };
            case List<object> l: return l.Skip(1).ToArray();
            case Dictionary<long, object> dd:
            {
                var r = new object[Math.Max(0, dd.Count - 1)];
                for (int i = 0; i < r.Length; i++) r[i] = dd.TryGetValue(i + 1, out object v) ? v : Missing;
                return r;
            }
            case ConcurrentQueue<object> q: return q.ToArray().Skip(1).ToArray();
            case Tuple<long, object, object> t: return new[] { t.Item2, t.Item3 };
            case IFGen g: return (g.Variant == 0 || g.Variant == 3) ? new[] { g.Ref, g.ValueRef } : new[] { g.Ref };
            case FuzzException e: return new[] { e.Payload, e.Data.Contains("p") ? e.Data["p"] : null };
            default: return Array.Empty<object>();
        }
    }

    public static readonly object Missing = new object();

    public static long DeepHash(object a)
    {
        var seen = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        return DeepHash(a, seen);
    }

    private static long DeepHash(object a, Dictionary<object, int> seen)
    {
        if (a == null) return 1;
        if (a is string) return Shallow(a);
        if (seen.TryGetValue(a, out int idx)) return H.Mix(2, idx);
        seen[a] = seen.Count;
        long h = Shallow(a);
        if (a is FStruct[] sa)
        {
            for (int i = 0; i < sa.Length; i++)
            {
                h = H.Mix(H.Mix(h, sa[i].Id), sa[i].Pay2);
                h = H.Mix(h, DeepHash(sa[i].Ref, seen));
            }
            return h;
        }
        if (a is IFGen g && g.Variant != 0 && g.Variant != 3)
        {
            return H.Mix(H.Mix(h, DeepHash(g.Ref, seen)), 1);
        }
        foreach (object e in Edges(a))
        {
            h = H.Mix(h, DeepHash(e, seen));
        }
        return h;
    }
}

// Walks actual objects together with the model: kind, ids, payloads, edges
// and identity (one model object is one actual object, and back).
internal sealed class Verifier
{
    private readonly Model _m;
    private readonly Dictionary<int, object> _byUid = new Dictionary<int, object>();
    private readonly Dictionary<object, int> _byObj = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
    public long Digest = 17;
    public int Objects;

    public Verifier(Model m) { _m = m; }

    private void Fail(string path, MObj o, string what) =>
        throw new FuzzFail($"{path}: {what}; model: {(o == null ? "null" : o.ToString())}");

    public void Check(object a, int uid, string path, bool digest)
    {
        MObj o = _m.Get(uid);
        if (o == null)
        {
            if (a != null) Fail(path, null, $"expected null, found a {a.GetType().Name}");
            if (digest) Digest = H.Mix(Digest, 1);
            return;
        }
        if (a == null) Fail(path, o, "expected an object, found null");
        if (o.Kind == K.Str)
        {
            // Strings are immutable and string operations may return an
            // existing instance (ToUpperInvariant, Replace, Concat with ""), so
            // a string is checked by value, not by identity.
            if (!(a is string str) || str != o.S) Fail(path, o, $"string {(a is string s2 ? "\"" + s2 + "\"" : a.GetType().Name)} != \"{o.S}\"");
            if (digest) Digest = H.Mix(Digest, Str.Sum(o.S));
            return;
        }
        if (_byUid.TryGetValue(uid, out object prev))
        {
            if (!ReferenceEquals(prev, a)) Fail(path, o, "a second object stands for one model object (identity lost)");
            if (digest) Digest = H.Mix(Digest, uid);
            return;
        }
        if (_byObj.TryGetValue(a, out int other))
        {
            Fail(path, o, $"the object also stands for model uid {other} ({_m.Get(other)})");
        }
        _byUid[uid] = a;
        _byObj[a] = uid;
        Objects++;

        if (!TypeMatches(a, o)) Fail(path, o, $"wrong type {a.GetType()}");
        long got = Walk.Shallow(a);
        long want = _m.Shallow(uid);
        if (got != want) Fail(path, o, $"contents differ: {Describe(a)}");
        if (a is FNode n && n.HashCode != 0 && RuntimeHelpers.GetHashCode(n) != n.HashCode)
        {
            Fail(path, o, $"hash code changed: {RuntimeHelpers.GetHashCode(n)} != {n.HashCode}");
        }
        if (a is string s && s != o.S) Fail(path, o, $"string \"{s}\" != \"{o.S}\"");
        if (digest) Digest = H.Mix(H.Mix(Digest, got), o.Kind == K.Str ? 0 : o.Cid);

        if (o.Kind == K.StructArr)
        {
            var sa = (FStruct[])a;
            if (sa.Length != o.EIds.Length) Fail(path, o, "length");
            for (int i = 0; i < sa.Length; i++)
            {
                if (sa[i].Id != o.EIds[i] || sa[i].Pay2 != o.EPay2[i]) Fail(path + $"[{i}]", o, $"element ({sa[i].Id},{sa[i].Pay2}) != ({o.EIds[i]},{o.EPay2[i]})");
                Check(sa[i].Ref, o.Slots[i], path + $"[{i}].Ref", digest);
            }
            return;
        }
        if (o.Kind == K.ObjArr && ((object[])a).Length != o.Len) Fail(path, o, "length");
        object[] edges = Walk.Edges(a);
        if (edges.Length != o.Slots.Count) Fail(path, o, $"{edges.Length} edges, model has {o.Slots.Count}");
        for (int i = 0; i < edges.Length; i++)
        {
            if (ReferenceEquals(edges[i], Walk.Missing)) Fail(path, o, $"key {i + 1} missing");
            Check(edges[i], o.Slots[i], path + "." + i, digest);
        }
    }

    private static bool TypeMatches(object a, MObj o)
    {
        switch (o.Kind)
        {
            case K.Node: return a is FNode;
            case K.ObjArr: return a.GetType() == typeof(object[]);
            case K.StructArr: return a is FStruct[];
            case K.Boxed: return a is FStruct;
            case K.Str: return a is string;
            case K.LongArr: return a is long[];
            case K.Del: return a is Func<int, object>;
            case K.List: return a is List<object>;
            case K.Dict: return a is Dictionary<long, object>;
            case K.CQueue: return a is ConcurrentQueue<object>;
            case K.Tuple: return a is Tuple<long, object, object>;
            case K.Gen: return a is IFGen g && g.Variant == o.Var;
            case K.Exc: return a is FuzzException;
            default: return false;
        }
    }

    private static string Describe(object a)
    {
        try
        {
            switch (a)
            {
                case FNode n: return $"FNode Id={n.Id} Pay={n.Pay} DataSum={Walk.DataSum(n.Data)} (want {Model.DataSum(n.Pay)})";
                case IFGen g: return $"FGen v{g.Variant} Id={g.Id} Pay={g.Pay} ValueSum={g.ValueSum()}";
                case FuzzException e: return $"FuzzException Id={e.Id} Pay={e.Pay} Message={e.Message}";
                case string s: return $"string \"{s}\"";
                default: return $"{a.GetType().Name} shallow={Walk.Shallow(a)}";
            }
        }
        catch (Exception e)
        {
            return $"unreadable ({e.GetType().Name})";
        }
    }
}

// ---------------------------------------------------------------------------
// Generator: plans one scope at a time against the model. Draws never touch
// the model; Apply updates it, so a dropped operation (reduction) leaves the
// model consistent with what runs.

internal sealed class Options
{
    public int Scopes = 40;
    public int Threads = 1;
    public int Only = -1;
    public bool NoScopes;
    public int StopAfter = -1;
    public bool Quiet;
    public HashSet<int> DropScopes = new HashSet<int>();
    public HashSet<long> DropOps = new HashSet<long>();
    // Percent of scopes that escape on purpose, and that hand objects to frames above.
    public int EscapePct = 35;
    public int StackPct = 12;
    public bool Warmup;
    public bool NoLoh;

    public bool Allowed(PK k) => (Only < 0) || (Only == (int)k);
}

internal sealed class Gen
{
    public const int Regs = 12;

    public readonly Model M;
    private readonly Options _o;
    private readonly int _t;
    private readonly long _seed;
    private Rng _r;
    private int[] _regs = new int[Regs];
    private Plan _p;
    private int _scope;
    private bool _escapy;
    private int _opIndex;
    private readonly int[] _ownedStatics;
    public int[] OwnedStatics => _ownedStatics;

    // --only <kind> other than heap: no op that mutates an outside object in a
    // way that may allocate inside the scope (an unplanned escape).
    private bool Clean => _o.Only >= 0 && _o.Only != (int)PK.Heap;

    public Gen(Options o, int thread, long seed)
    {
        _o = o;
        _t = thread;
        _seed = seed;
        M = new Model(thread);
        _ownedStatics = Enumerable.Range(0, 16).Where(i => (i % Math.Max(1, o.Threads)) == thread % 16).ToArray();
        if (_ownedStatics.Length == 0) _ownedStatics = new[] { thread % 16 };
    }

    private int Uid(int reg) => (reg < 0) ? -1 : _regs[reg];
    private MObj Obj(int reg) => M.Get(Uid(reg));

    private bool Current(int uid)
    {
        MObj o = M.Get(uid);
        return (o != null) && _p.Scoped && (o.Birth == _scope);
    }

    private int AnyReg(Func<MObj, bool> pred)
    {
        int start = _r.N(Regs);
        for (int i = 0; i < Regs; i++)
        {
            int r = (start + i) % Regs;
            MObj o = Obj(r);
            if (o != null && pred(o)) return r;
        }
        return -1;
    }

    private int NonEmptyOrNull(int pct) => _r.P(pct) ? AnyReg(_ => true) : -1;

    private int PlaceIndex(PK k) => (k == PK.Static) ? _ownedStatics[_r.N(_ownedStatics.Length)] : _r.N(Places.Slots(k));

    // A value may go to an outside place: always when it is not an object of
    // this scope, else only in an escaping scope and for an allowed kind.
    private bool MayEscape(int uid, PK kind) => !Current(uid) || (_escapy && _o.Allowed(kind));

    public Plan Next(int scope, bool scoped)
    {
        _scope = scope;
        _r = new Rng(Rng.Mix((ulong)_seed, (ulong)((scope * 131) + _t)));
        _p = new Plan { Scope = scope, Scoped = scoped };
        for (int i = 0; i < Regs; i++) _regs[i] = -1;
        _opIndex = 0;

        nuint[] hints = { 0, 4096, 65536, 1 << 20 };
        _p.Hint = hints[_r.N(hints.Length)];
        _p.Shape = _r.N(Plan.ShapeNames.Length);
        _p.Depth = _r.N(6);
        _p.FilterChurn = _r.P(60);
        bool stackOnly = _o.Only >= 0 && (_o.Only == (int)PK.Local || _o.Only == (int)PK.Out || _o.Only == (int)PK.Return || _o.Only == (int)PK.Exception);
        _escapy = _r.P((_o.Only >= 0) ? 75 : _o.EscapePct);
        bool stacky = _r.P(stackOnly ? 80 : (_o.Only >= 0 ? 0 : _o.StackPct));
        int n = 3 + _r.N(28);

        if (_o.DropScopes.Contains(scope))
        {
            return _p;
        }

        Block(n, 0);

        if (stacky)
        {
            StackOutputs();
        }
        _p.Draws = _opIndex;
        return _p;
    }

    private bool Dropped() => _o.DropOps.Contains(((long)_scope << 20) | (long)_opIndex);

    // Generates count draws; returns the number of ops emitted.
    private int Block(int count, int nesting)
    {
        int emitted = 0;
        for (int i = 0; i < count; i++)
        {
            emitted += One(nesting);
        }
        return emitted;
    }

    private int Emit(Op op)
    {
        bool dropped = Dropped();
        _opIndex++;
        if (dropped) return 0;
        Apply(ref op);
        _p.Ops.Add(op);
        return 1;
    }

    private int One(int nesting)
    {
        int w = _r.N(100);
        Op op = default;
        if (w < 26) return Alloc();
        if (w < 46) return Link();
        if (w < 50) { op.Code = OC.Append; op.A = AnyReg(o => o.Mutable && (o.Kind == K.List || o.Kind == K.CQueue) && !(Clean && !Current(o.Uid))); op.C = NonEmptyOrNull(90); return ValidLink(op.A, op.C) ? Emit(op) : 0; }
        if (w < 57) return Load();
        if (w < 67) return Store();
        if (w < 70) { op.Code = OC.Clear; op.B = StorableKind(); if (op.B < 0) return 0; op.C = PlaceIndex((PK)op.B); op.Via = _r.N(2); return Emit(op); }
        if (w < 72) return Move();
        if (w < 75) return CopyRange();
        if (w < 77) { op.Code = OC.Clone; op.A = AnyReg(o => o.Kind == K.ObjArr && o.Len < 64); op.B = _r.N(Regs); return op.A < 0 ? 0 : Emit(op); }
        if (w < 79) return StructOp();
        if (w < 81) { op.Code = OC.Linq; op.A = AnyReg(o => (o.Kind == K.ObjArr && o.Len < 64) || o.Kind == K.List); op.B = _r.N(Regs); op.Via = _r.N(3); return op.A < 0 ? 0 : Emit(op); }
        if (w < 84) return StrOp();
        if (w < 86) { op.Code = OC.Hash; op.A = AnyReg(o => o.Kind == K.Node); op.Via = (_escapy && _o.Allowed(PK.Lock) && _r.P(50)) ? 1 + _r.N(2) : 0; return op.A < 0 ? 0 : Emit(op); }
        if (w < 87) { if (!(_escapy && _o.Allowed(PK.Lock))) return 0; op.Code = OC.LockOut; op.A = _r.N(4); op.Via = _r.N(2); return Emit(op); }
        if (w < 88) return ThrowIn();
        if (w < 89) { if (!(_escapy && _o.Allowed(PK.ExcField))) return 0; op.Code = OC.ThrowOutside; op.A = _r.N(4); return Emit(op); }
        if (w < 90) { if (_o.Only >= 0 && !_r.P(20)) return 0; op.Code = OC.Gc; op.A = _r.N(3); op.Via = _r.N(2); return Emit(op); }
        if (w < 91 && nesting < 3) return BlockOp(OC.Nested, nesting);
        if (w < 94 && nesting < 3) return BlockOp(OC.Deep, nesting);
        if (w < 95 && nesting < 3) return BlockOp(OC.FinallyRead, nesting);
        if (w < 97) { op.Code = OC.Check; op.A = AnyReg(_ => true); return op.A < 0 ? 0 : Emit(op); }
        if (w < 98) return Send();
        if (w < 99 && _o.Threads > 1) { op.Code = _r.P(75) ? OC.Receive : OC.Forward; op.A = _r.N(8); return Emit(op); }
        if (_o.Only < 0 && _r.P(30)) { op.Code = OC.Garbage; op.A = _r.P(3) ? 5000 : 1 + _r.N(64); return Emit(op); }
        return 0;
    }

    private static readonly K[] AllocKinds =
    {
        K.Node, K.Node, K.Node, K.ObjArr, K.ObjArr, K.StructArr, K.Boxed, K.Str, K.LongArr, K.Del, K.List,
        K.Dict, K.CQueue, K.Tuple, K.Gen, K.Gen, K.Exc,
    };

    private int Alloc()
    {
        Op op = default;
        op.Code = OC.Alloc;
        op.A = _r.N(Regs);
        op.B = (int)AllocKinds[_r.N(AllocKinds.Length)];
        op.E = NonEmptyOrNull(50);
        op.F = NonEmptyOrNull(40);
        op.P = _r.L();
        switch ((K)op.B)
        {
            // --no-loh: 10000 elements (80 KB) stays under the LOH threshold;
            // 12000 (96 KB) is a large object, which a big size hint lets the
            // allocation fast path place in the scope's region (failure F1).
            case K.ObjArr: op.D = _r.P(3) ? (_o.NoLoh ? 10000 : 12000) : 2 + _r.N(8); break;
            case K.StructArr: op.D = 1 + _r.N(4); break;
            case K.Dict: op.D = _r.N(4); break;
            case K.Gen: op.C = _r.N(_o.Warmup ? 4 : GenVal.Variants); break;
            case K.Del: op.C = _r.N(2); break;
        }
        return Emit(op);
    }

    private bool ValidLink(int dstReg, int srcReg)
    {
        if (dstReg < 0) return false;
        MObj d = Obj(dstReg);
        if (d == null || !d.Mutable) return false;
        if (Current(d.Uid)) return true;
        // Into an object outside this scope: the heap graph (or an outside
        // exception's fields).
        PK kind = (d.Birth < 0 && d.Kind == K.Exc && M.ExcRoots.Contains(d.Uid)) ? PK.ExcField : PK.Heap;
        return MayEscape(Uid(srcReg), kind);
    }

    private int Link()
    {
        Op op = default;
        op.Code = OC.Link;
        op.A = AnyReg(o => o.SettableSlots > 0);
        if (op.A < 0) return 0;
        op.B = _r.N(Obj(op.A).SettableSlots);
        op.C = NonEmptyOrNull(90);
        op.Via = _r.N(8);
        return ValidLink(op.A, op.C) ? Emit(op) : 0;
    }

    private int Load()
    {
        Op op = default;
        op.Code = OC.Load;
        op.A = _r.N(Regs);
        if (_r.P(15))
        {
            op.B = (int)PK.ExcField;
            op.C = _r.N(4);
            return Emit(op);
        }
        PK[] kinds = { PK.Static, PK.ThreadStatic, PK.Heap, PK.Heap, PK.HNormal, PK.HPinned, PK.Dependent, PK.Cwt, PK.Closure, PK.ThreadLocal };
        PK k = kinds[_r.N(kinds.Length)];
        op.B = (int)k;
        op.C = PlaceIndex(k);
        if (M.Places[op.B][op.C] < 0) return 0;
        return Emit(op);
    }

    private static readonly PK[] StoreKinds =
    {
        PK.Static, PK.ThreadStatic, PK.Heap, PK.HNormal, PK.HWeak, PK.HWeakTrack, PK.HPinned, PK.Dependent,
        PK.Cwt, PK.Closure, PK.ThreadLocal,
    };

    private int StorableKind()
    {
        if (_o.Only >= 0)
        {
            return Array.IndexOf(StoreKinds, (PK)_o.Only) >= 0 ? _o.Only : -1;
        }
        return (int)StoreKinds[_r.N(StoreKinds.Length)];
    }

    private int Store()
    {
        int kind = StorableKind();
        if (kind < 0)
        {
            // --only for a kind that is not a plain store.
            if (_o.Only == (int)PK.Heap || _o.Only == (int)PK.ExcField) return Link();
            if (_o.Only == (int)PK.Mailbox) return Send();
            if (_o.Only == (int)PK.Lock) { Op l = default; l.Code = OC.LockOut; l.A = _r.N(4); l.Via = _r.N(2); return _escapy ? Emit(l) : 0; }
            if (_o.Only == (int)PK.Exception) return ThrowIn();
            return 0;
        }
        PK k = (PK)kind;
        Op op = default;
        op.Code = OC.Store;
        op.B = kind;
        op.C = PlaceIndex(k);
        op.A = (k == PK.HPinned)
            ? AnyReg(o => o.Kind == K.Str || o.Kind == K.LongArr)
            : AnyReg(o => true);
        if (op.A < 0) return 0;
        if (!MayEscape(Uid(op.A), k)) return 0;
        op.Via = (k == PK.Static) ? _r.N(8) : Places.RefPlace(k) ? _r.N(7) : _r.N(2);
        int emitted = Emit(op);
        // Transient: store and clear again before the close.
        if (emitted > 0 && _r.P(25))
        {
            int more = Block(1 + _r.N(3), 2);
            Op clear = default;
            clear.Code = OC.Clear;
            clear.B = kind;
            clear.C = op.C;
            clear.Via = _r.N(2);
            emitted += more + Emit(clear);
        }
        return emitted;
    }

    private int Move()
    {
        PK[] kinds = { PK.Static, PK.ThreadStatic, PK.Heap };
        PK a = kinds[_r.N(3)], b = kinds[_r.N(3)];
        if (_o.Only >= 0 && !(_o.Only == (int)a && _o.Only == (int)b)) return 0;
        Op op = default;
        op.Code = OC.Move;
        op.B = (int)a;
        op.C = PlaceIndex(a);
        op.D = (int)b;
        op.E = PlaceIndex(b);
        if (op.B == op.D && op.C == op.E) return 0;
        int uid = M.Places[op.B][op.C];
        if (uid < 0 || !MayEscape(uid, b)) return 0;
        return Emit(op);
    }

    private int CopyRange()
    {
        Op op = default;
        op.Code = OC.CopyRange;
        op.A = AnyReg(o => o.Kind == K.ObjArr && o.Len < 64);
        if (op.A < 0) return 0;
        MObj src = Obj(op.A);
        op.Via = _r.N(4);
        op.B = (op.Via == 2) ? AnyReg(o => o.Mutable && o.Kind == K.List) : AnyReg(o => o.Mutable && o.Kind == K.ObjArr);
        if (op.B < 0) return 0;
        MObj dst = Obj(op.B);
        if (op.Via == 2 && Clean && !Current(dst.Uid)) return 0;
        int srcSlots = src.Slots.Count;
        int dstSlots = (op.Via == 2) ? int.MaxValue : dst.Slots.Count;
        op.E = 1 + _r.N(Math.Min(srcSlots, Math.Min(dstSlots, 8)));
        op.C = _r.N(srcSlots - op.E + 1);
        op.D = (op.Via == 2) ? 0 : _r.N(dstSlots - op.E + 1);
        if (!Current(dst.Uid))
        {
            PK kind = PK.Heap;
            for (int i = 0; i < op.E; i++)
            {
                if (!MayEscape(src.Slots[op.C + i], kind)) return 0;
            }
        }
        return Emit(op);
    }

    private int StructOp()
    {
        Op op = default;
        int dst = AnyReg(o => o.Mutable && o.Kind == K.StructArr);
        if (dst < 0) return 0;
        MObj d = Obj(dst);
        op.B = dst;
        int value;
        if (_r.P(50))
        {
            op.Code = OC.Unbox;
            op.A = AnyReg(o => o.Kind == K.Boxed);
            if (op.A < 0) return 0;
            op.C = _r.N(d.EIds.Length);
            value = Obj(op.A).Slots[0];
        }
        else
        {
            op.Code = OC.StructCopy;
            op.A = AnyReg(o => o.Kind == K.StructArr);
            if (op.A < 0) return 0;
            MObj s = Obj(op.A);
            op.C = _r.N(s.EIds.Length);
            op.D = _r.N(d.EIds.Length);
            value = s.Slots[op.C];
        }
        if (!Current(d.Uid) && !MayEscape(value, PK.Heap)) return 0;
        return Emit(op);
    }

    private int StrOp()
    {
        Op op = default;
        op.Code = OC.StrOp;
        op.A = AnyReg(o => o.Kind == K.Str);
        if (op.A < 0) return 0;
        op.B = _r.P(50) ? AnyReg(o => o.Kind == K.Str) : -1;
        op.C = _r.N(Regs);
        // Interpolation goes through ArrayPool (an incidental escape).
        op.Via = _r.N((_escapy && _o.Only < 0) ? 6 : 5);
        op.P = _r.N(1000);
        if (op.Via == 1 && Obj(op.A).S.Length < 2) op.Via = 0;
        return Emit(op);
    }

    private int ThrowIn()
    {
        if (!(_escapy && _o.Allowed(PK.Exception))) return 0;
        Op op = default;
        op.Code = OC.ThrowIn;
        op.A = NonEmptyOrNull(80);
        op.B = _r.P(60) ? _r.N(Regs) : -1;
        op.P = _r.L();
        return Emit(op);
    }

    private int Send()
    {
        if (!_o.Allowed(PK.Mailbox)) return 0;
        Op op = default;
        op.Code = OC.Send;
        op.A = AnyReg(o => true);
        if (op.A < 0) return 0;
        if (!MayEscape(Uid(op.A), PK.Mailbox)) return 0;
        op.C = (_t % 16) * 8 + _r.N(8);
        return Emit(op);
    }

    private int BlockOp(OC code, int nesting)
    {
        Op op = default;
        op.Code = code;
        if (code == OC.FinallyRead)
        {
            op.A = AnyReg(_ => true);
            if (op.A < 0) return 0;
        }
        op.Via = _r.N(7);
        int depth = 1 + _r.N(6);
        bool dropped = Dropped();
        _opIndex++;
        if (dropped)
        {
            return Block(1 + _r.N(4), nesting + 1);
        }
        int at = _p.Ops.Count;
        _p.Ops.Add(op);
        int inner = Block(1 + _r.N(4), nesting + 1);
        op = _p.Ops[at];
        switch (code)
        {
            case OC.Nested: op.A = inner; break;
            case OC.Deep: op.A = depth; op.B = inner; break;
            case OC.FinallyRead: op.B = inner; op.P = M.Shallow(Uid(op.A)); break;
        }
        _p.Ops[at] = op;
        return 1 + inner;
    }

    // Stack outputs: objects handed to the frames above the scope.
    private void StackOutputs()
    {
        var kinds = new List<PK>();
        foreach (PK k in new[] { PK.Local, PK.Out, PK.Return, PK.Exception })
        {
            if (_o.Allowed(k)) kinds.Add(k);
        }
        int count = 1 + _r.N(2);
        var chosen = new List<PK>();
        for (int i = 0; i < count && kinds.Count > 0; i++)
        {
            chosen.Add(kinds[_r.N(kinds.Count)]);
        }
        if (chosen.Contains(PK.Exception))
        {
            // The throw is last, and nothing is returned.
            chosen.RemoveAll(k => k == PK.Exception || k == PK.Return);
            chosen.Add(PK.Exception);
        }
        foreach (PK k in chosen)
        {
            Op op = default;
            switch (k)
            {
                case PK.Local:
                    op.Code = OC.SetLocal; op.A = _r.N(2); op.C = AnyReg(_ => true);
                    if (op.C < 0) continue;
                    break;
                case PK.Out:
                    op.Code = OC.SetOut; op.C = AnyReg(_ => true);
                    if (op.C < 0) continue;
                    break;
                case PK.Return:
                    op.Code = OC.SetRet; op.C = AnyReg(_ => true);
                    if (op.C < 0) continue;
                    break;
                default:
                    if (_p.Throws) continue;
                    op.Code = OC.ThrowThrough; op.A = NonEmptyOrNull(90); op.B = NonEmptyOrNull(50); op.P = _r.L();
                    // Via 1: throw an outside exception (no scope object in flight).
                    op.Via = _r.P(35) ? 1 : 0;
                    op.C = _r.N(4);
                    if (_p.Shape < 1 || _p.Shape > 3) _p.Shape = 1 + _r.N(3);
                    break;
            }
            if (op.Code == OC.ThrowThrough && _p.Shape == 3 && _r.P(60))
            {
                // A finally in the body that reads a scope object after the
                // opener's filter closed the scope (first pass), and maybe
                // after another scope reused its memory.
                Op fin = default;
                fin.Code = OC.FinallyRead;
                fin.A = AnyReg(_ => true);
                fin.B = 1;
                if (fin.A >= 0 && !Dropped())
                {
                    fin.P = M.Shallow(Uid(fin.A));
                    _opIndex++;
                    _p.Ops.Add(fin);
                    if (Emit(op) == 0)
                    {
                        _p.Ops.RemoveAt(_p.Ops.Count - 1);
                    }
                    continue;
                }
            }
            Emit(op);
        }
        bool held = _p.Held.Any(u => u >= 0);
        _p.Hold = held ? _r.N(4) : 0;
    }

    // Model side of one op.
    private void Apply(ref Op op)
    {
        switch (op.Code)
        {
            case OC.Alloc:
            {
                K kind = (K)op.B;
                MObj o = M.New(kind, _p.Scoped ? _scope : -1, op.P);
                op.Q = o.Cid;
                int e = Uid(op.E), f = Uid(op.F);
                switch (kind)
                {
                    case K.Node: o.Slots.AddRange(new[] { e, f, -1 }); break;
                    case K.ObjArr: o.Len = op.D; o.Slots.AddRange(Enumerable.Repeat(-1, op.D - 1)); o.Slots[0] = e; break;
                    case K.StructArr:
                        o.EIds = new long[op.D]; o.EPay2 = new long[op.D];
                        for (int i = 0; i < op.D; i++) { o.EIds[i] = o.Cid + i; o.EPay2[i] = o.Pay ^ i; o.Slots.Add(i == 0 ? e : -1); }
                        break;
                    case K.Boxed: o.Slots.Add(e); break;
                    case K.Str: o.S = Str.Make(o.Cid, o.Pay); break;
                    case K.LongArr: break;
                    case K.Del: o.Var = op.C; o.Slots.Add(e); break;
                    case K.List: case K.CQueue: if (op.E >= 0) o.Slots.Add(e); break;
                    case K.Dict: for (int i = 0; i < op.D; i++) o.Slots.Add(i == 0 ? e : -1); break;
                    case K.Tuple: o.Slots.Add(e); o.Slots.Add(f); break;
                    case K.Gen: o.Var = op.C; o.Slots.Add(e); if (o.Var == 0 || o.Var == 3) o.Slots.Add(f); break;
                    case K.Exc: o.Slots.Add(e); o.Slots.Add(f); break;
                }
                _regs[op.A] = o.Uid;
                break;
            }
            case OC.Link:
                Obj(op.A).Slots[op.B] = Uid(op.C);
                break;
            case OC.Append:
                Obj(op.A).Slots.Add(Uid(op.C));
                break;
            case OC.Load:
                _regs[op.A] = (op.B == (int)PK.ExcField) ? M.ExcRoots[op.C] : M.Places[op.B][op.C];
                break;
            case OC.Store:
                M.Places[op.B][op.C] = Uid(op.A);
                break;
            case OC.Clear:
                M.Places[op.B][op.C] = -1;
                break;
            case OC.Move:
                M.Places[op.D][op.E] = M.Places[op.B][op.C];
                M.Places[op.B][op.C] = -1;
                break;
            case OC.CopyRange:
            {
                MObj s = Obj(op.A), d = Obj(op.B);
                int[] vals = s.Slots.GetRange(op.C, op.E).ToArray();
                if (op.Via == 2) d.Slots.AddRange(vals);
                else for (int i = 0; i < vals.Length; i++) d.Slots[op.D + i] = vals[i];
                break;
            }
            case OC.Clone:
            {
                MObj s = Obj(op.A);
                MObj o = M.New(K.ObjArr, _p.Scoped ? _scope : -1, s.Pay);
                o.Cid = s.Cid;
                o.Len = s.Len;
                o.Slots.AddRange(s.Slots);
                op.Q = o.Cid;
                _regs[op.B] = o.Uid;
                break;
            }
            case OC.Unbox:
            {
                MObj b = Obj(op.A), d = Obj(op.B);
                d.EIds[op.C] = b.Cid; d.EPay2[op.C] = b.Pay; d.Slots[op.C] = b.Slots[0];
                break;
            }
            case OC.StructCopy:
            {
                MObj s = Obj(op.A), d = Obj(op.B);
                d.EIds[op.D] = s.EIds[op.C]; d.EPay2[op.D] = s.EPay2[op.C]; d.Slots[op.D] = s.Slots[op.C];
                break;
            }
            case OC.Linq:
            {
                MObj s = Obj(op.A);
                MObj o = M.New(K.List, _p.Scoped ? _scope : -1, 0);
                op.Q = o.Cid;
                IEnumerable<int> seq = s.Slots;
                switch (op.Via)
                {
                    case 0: seq = seq.Where(u => u >= 0); break;
                    case 1: seq = seq.Reverse(); break;
                    default: seq = seq.Take(2); break;
                }
                o.Slots.AddRange(seq.ToList());
                _regs[op.B] = o.Uid;
                break;
            }
            case OC.StrOp:
            {
                MObj a = Obj(op.A), b = Obj(op.B);
                MObj o = M.New(K.Str, _p.Scoped ? _scope : -1, 0);
                o.S = Str.Apply(op.Via, a.S, b?.S, op.P);
                op.Q = o.Cid;
                _regs[op.C] = o.Uid;
                break;
            }
            case OC.ThrowIn:
            {
                MObj o = M.New(K.Exc, _p.Scoped ? _scope : -1, op.P);
                op.Q = o.Cid;
                o.Slots.Add(Uid(op.A));
                o.Slots.Add(-1);
                if (op.B >= 0) _regs[op.B] = o.Uid;
                break;
            }
            case OC.Check:
                op.P = M.Shallow(Uid(op.A));
                break;
            case OC.Send:
                M.Freeze(Uid(op.A));
                op.Q = M.DeepHash(Uid(op.A));
                break;
            case OC.SetLocal:
                _p.Held[op.A] = Uid(op.C);
                break;
            case OC.SetOut:
                _p.Held[2] = Uid(op.C);
                break;
            case OC.SetRet:
                _p.Held[3] = Uid(op.C);
                break;
            case OC.ThrowThrough when op.Via == 1:
                _p.Held[4] = M.ExcRoots[op.C];
                _p.Throws = true;
                break;
            case OC.ThrowThrough:
            {
                MObj o = M.New(K.Exc, _p.Scoped ? _scope : -1, op.P);
                op.Q = o.Cid;
                o.Slots.Add(Uid(op.A));
                o.Slots.Add(Uid(op.B));
                _p.Held[4] = o.Uid;
                _p.Throws = true;
                break;
            }
        }
    }

    // The scope closed: its registers are gone; stack outputs become roots
    // of the frames above until the hold ends.
    public void Closed(Plan p)
    {
        foreach (int u in p.Held)
        {
            M.Stack.Add(u);
        }
        M.Prune(Array.Empty<int>());
    }

    // The hold of p's stack outputs ends: each goes to a place or is dropped.
    // Returns (output index, place kind, place index) for the runner.
    public List<(int Held, PK Kind, int Index)> EndHold(Plan p)
    {
        var moves = new List<(int, PK, int)>();
        var r = new Rng(Rng.Mix((ulong)_seed ^ 0xABCDEF, (ulong)p.Scope));
        for (int i = 0; i < p.Held.Length; i++)
        {
            int u = p.Held[i];
            if (u < 0) continue;
            M.Stack.Remove(u);
            if (_o.Only < 0 && r.P(40))
            {
                PK[] kinds = { PK.Static, PK.ThreadStatic, PK.Heap };
                PK k = kinds[r.N(3)];
                int idx = (k == PK.Static) ? _ownedStatics[r.N(_ownedStatics.Length)] : r.N(Places.Slots(k));
                M.Places[(int)k][idx] = u;
                moves.Add((i, k, idx));
            }
        }
        M.Prune(Array.Empty<int>());
        return moves;
    }

    // Sets up the model of the outside exceptions (born outside any scope).
    public void InitExceptions()
    {
        for (int i = 0; i < 4; i++)
        {
            MObj o = M.New(K.Exc, -1, 0);
            o.Cid = -1;
            o.Slots.Add(-1);
            o.Slots.Add(-1);
            M.ExcRoots[i] = o.Uid;
        }
    }
}

// ---------------------------------------------------------------------------
// Executor: runs a plan's ops. Everything here may run inside a scope; it
// writes outside objects only where an op says so (and primitives of Ctx).

internal interface IStorer
{
    void Store(ref object slot, object v);
}

internal abstract class StorerBase
{
    public abstract void VStore(ref object slot, object v);
}

internal sealed class Storer : StorerBase, IStorer
{
    public void Store(ref object slot, object v) => Volatile.Write(ref slot, v);
    public override void VStore(ref object slot, object v) => slot = v;
}

internal delegate void StoreDel(ref object slot, object v);

internal delegate object DeepDel(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to);

internal interface IDeep
{
    object Down(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to);
}

internal abstract class DeepBase
{
    public abstract object VDown(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to);
}

internal sealed class Deeper : DeepBase, IDeep
{
    public object Down(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to) =>
        Exec.Deep(style, depth - 1, c, regs, ops, from, to);

    public override object VDown(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to) =>
        Exec.Deep(style, depth - 1, c, regs, ops, from, to);
}

internal static class Thrower
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Throw(Exception e) => throw e;
}

internal static class Exec
{
    private static readonly IStorer s_iface = new Storer();
    private static readonly StorerBase s_virt = new Storer();
    private static readonly StoreDel s_del = (ref object s, object v) => s = v;
    private static readonly FieldInfo[] s_nodeFields =
        { typeof(FNode).GetField("A")!, typeof(FNode).GetField("B")!, typeof(FNode).GetField("C")! };
    private static readonly IDeep s_deepIface = new Deeper();
    private static readonly DeepBase s_deepVirt = new Deeper();
    private static readonly DeepDel s_deepDel = Deep;
    private static readonly MethodInfo s_deepMi = typeof(Exec).GetMethod(nameof(Deep), BindingFlags.Public | BindingFlags.Static)!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void StoreRef(ref object slot, object v, int via)
    {
        switch (via)
        {
            case 0: slot = v; break;
            case 1: Volatile.Write(ref slot, v); break;
            case 2: Interlocked.Exchange(ref slot, v); break;
            case 3: Interlocked.CompareExchange(ref slot, v, Volatile.Read(ref slot)); break;
            case 4: s_iface.Store(ref slot, v); break;
            case 5: s_virt.VStore(ref slot, v); break;
            default: s_del(ref slot, v); break;
        }
    }

    public static ref object PlaceRef(Ctx c, PK k, int idx)
    {
        switch (k)
        {
            case PK.Static: return ref S.Static(idx);
            case PK.ThreadStatic: return ref S.TS(idx);
            default: return ref c.Heap[idx];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Store(Ctx c, PK k, int idx, object v, int via)
    {
        switch (k)
        {
            case PK.Static:
                if (via == 7) S.StaticFields[idx].SetValue(null, v);
                else StoreRef(ref S.Static(idx), v, via);
                break;
            case PK.ThreadStatic: StoreRef(ref S.TS(idx), v, via); break;
            case PK.Heap: StoreRef(ref c.Heap[idx], v, via); break;
            case PK.HNormal:
            case PK.HWeak:
            case PK.HWeakTrack:
            case PK.HPinned:
            {
                int h = k - PK.HNormal;
                if (via == 0)
                {
                    c.Handles[h][idx].Target = v;
                }
                else
                {
                    c.Handles[h][idx].Free();
                    c.Handles[h][idx] = GCHandle.Alloc(v, Ctx.HandleTypes[h]);
                }
                break;
            }
            case PK.Dependent:
                if (via == 0)
                {
                    c.Dep[idx].Dependent = v;
                }
                else
                {
                    c.Dep[idx].Dispose();
                    c.Dep[idx] = new DependentHandle(c.Anchors[idx], v);
                }
                break;
            case PK.Cwt:
                if (v == null) S.Cwt[idx].Remove(c.Anchors[idx]);
                else S.Cwt[idx].AddOrUpdate(c.Anchors[idx], v);
                break;
            case PK.Closure: c.ClosSet[idx](v); break;
            case PK.ThreadLocal: S.TL[idx].Value = v; break;
        }
    }

    public static object Load(Ctx c, PK k, int idx)
    {
        switch (k)
        {
            case PK.Static: return S.Static(idx);
            case PK.ThreadStatic: return S.TS(idx);
            case PK.Heap: return c.Heap[idx];
            case PK.HNormal: return c.Handles[0][idx].Target;
            case PK.HWeak: return c.Handles[1][idx].Target;
            case PK.HWeakTrack: return c.Handles[2][idx].Target;
            case PK.HPinned: return c.Handles[3][idx].Target;
            case PK.Dependent: return c.Dep[idx].Dependent;
            case PK.Cwt: return S.Cwt[idx].TryGetValue(c.Anchors[idx], out object v) ? v : null;
            case PK.Closure: return c.ClosGet[idx]();
            case PK.ThreadLocal: return S.TL[idx].Value;
            case PK.ExcField: return c.Excs[idx];
            default: return null;
        }
    }

    private static void Link(object dst, int slot, object v, int via)
    {
        switch (dst)
        {
            case FNode n:
                if (via == 7) s_nodeFields[slot].SetValue(n, v);
                else StoreRef(ref (slot == 0) ? ref n.A : ref (slot == 1) ? ref n.B : ref n.C, v, via);
                break;
            case object[] a: StoreRef(ref a[1 + slot], v, via % 7); break;
            case FStruct[] sa: StoreRef(ref sa[slot].Ref, v, via % 7); break;
            case List<object> l: l[1 + slot] = v; break;
            case Dictionary<long, object> d: d[slot + 1] = v; break;
            case IFGen g: g.Ref = v; break;
            case FuzzException e:
                if (slot == 0) StoreRef(ref e.Payload, v, via % 7);
                else e.Data["p"] = v;
                break;
            default: throw new InvalidOperationException("link into " + dst.GetType());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Func<int, object> MakeDel(object cap, long cid, long pay) =>
        k => (k == 0) ? cap : (k == 1) ? (object)cid : (object)pay;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Alloc(in Op op, object[] regs)
    {
        object e = (op.E >= 0) ? regs[op.E] : null;
        object f = (op.F >= 0) ? regs[op.F] : null;
        long cid = op.Q, pay = op.P;
        switch ((K)op.B)
        {
            case K.Node:
            {
                var n = new FNode { Id = cid, Pay = pay, A = e, B = f, Data = new byte[16] };
                for (int i = 0; i < 16; i++) n.Data[i] = (byte)(pay + (i * 7));
                return n;
            }
            case K.ObjArr:
            {
                var a = new object[op.D];
                a[0] = cid;
                a[1] = e;
                return a;
            }
            case K.StructArr:
            {
                var s = new FStruct[op.D];
                for (int i = 0; i < s.Length; i++)
                {
                    s[i].Id = cid + i;
                    s[i].Pay2 = pay ^ i;
                }
                s[0].Ref = e;
                return s;
            }
            case K.Boxed: return new FStruct { Id = cid, Ref = e, Pay2 = pay };
            case K.Str: return Str.Make(cid, pay);
            case K.LongArr: return new long[] { cid, pay, pay * 3, ~pay };
            case K.Del:
                return (op.C == 0) ? MakeDel(e, cid, pay) : new Func<int, object>(new FClosure { Id = cid, Pay = pay, Cap = e }.Get);
            case K.List:
            {
                var l = new List<object> { cid };
                if (op.E >= 0) l.Add(e);
                return l;
            }
            case K.Dict:
            {
                var d = new Dictionary<long, object>();
                d[0] = cid;
                for (int i = 0; i < op.D; i++) d[i + 1] = (i == 0) ? e : null;
                return d;
            }
            case K.CQueue:
            {
                var q = new ConcurrentQueue<object>();
                q.Enqueue(cid);
                if (op.E >= 0) q.Enqueue(e);
                return q;
            }
            case K.Tuple: return new Tuple<long, object, object>(cid, e, f);
            case K.Gen: return GenVal.Make(op.C, cid, pay, e, f);
            case K.Exc:
            {
                var x = new FuzzException(cid, pay, e);
                x.Data["p"] = f;
                return x;
            }
            default: return null;
        }
    }

    // Scope body: the registers live in the scope.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object Body(Ctx c, Plan p, ref object l0, ref object l1, ref object ov)
    {
        var regs = new object[Gen.Regs];
        try
        {
            return Run(c, p, regs, p.Ops, 0, p.Ops.Count, ref l0, ref l1, ref ov);
        }
        catch (Exception e) when (!(e is FuzzException))
        {
            c.Bad(-2, 1, e.HResult, 0);
            c.BadText = e.ToString();
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object Run(Ctx c, Plan p, object[] regs, List<Op> ops, int from, int to, ref object l0, ref object l1, ref object ov)
    {
        object ret = null;
        for (int i = from; i < to; i++)
        {
            Op op = ops[i];
            switch (op.Code)
            {
                case OC.Alloc: regs[op.A] = Alloc(op, regs); break;
                case OC.Link: Link(regs[op.A], op.B, (op.C < 0) ? null : regs[op.C], op.Via); break;
                case OC.Append:
                {
                    object v = (op.C < 0) ? null : regs[op.C];
                    if (regs[op.A] is List<object> l) l.Add(v);
                    else ((ConcurrentQueue<object>)regs[op.A]).Enqueue(v);
                    break;
                }
                case OC.Load: regs[op.A] = Load(c, (PK)op.B, op.C); break;
                case OC.Store: Store(c, (PK)op.B, op.C, regs[op.A], op.Via); break;
                case OC.Clear: Store(c, (PK)op.B, op.C, null, Places.RefPlace((PK)op.B) ? 1 : op.Via); break;
                case OC.Move:
                {
                    ref object a = ref PlaceRef(c, (PK)op.B, op.C);
                    ref object b = ref PlaceRef(c, (PK)op.D, op.E);
                    object tmp = Volatile.Read(ref a);
                    Volatile.Write(ref b, tmp);
                    a = null;
                    break;
                }
                case OC.CopyRange:
                {
                    var src = (object[])regs[op.A];
                    switch (op.Via)
                    {
                        case 0: Array.Copy(src, 1 + op.C, (object[])regs[op.B], 1 + op.D, op.E); break;
                        case 1: new Span<object>(src, 1 + op.C, op.E).CopyTo(new Span<object>((object[])regs[op.B], 1 + op.D, op.E)); break;
                        case 2: ((List<object>)regs[op.B]).AddRange(new ArraySegment<object>(src, 1 + op.C, op.E)); break;
                        default:
                        {
                            var dst = (object[])regs[op.B];
                            // memmove semantics, as the model (the ranges may overlap in one array).
                            if (ReferenceEquals(src, dst) && op.D > op.C)
                            {
                                for (int j = op.E - 1; j >= 0; j--) Volatile.Write(ref dst[1 + op.D + j], src[1 + op.C + j]);
                            }
                            else
                            {
                                for (int j = 0; j < op.E; j++) Volatile.Write(ref dst[1 + op.D + j], src[1 + op.C + j]);
                            }
                            break;
                        }
                    }
                    break;
                }
                case OC.Clone: regs[op.B] = ((object[])regs[op.A]).Clone(); break;
                case OC.Unbox: ((FStruct[])regs[op.B])[op.C] = (FStruct)regs[op.A]; break;
                case OC.StructCopy:
                {
                    FStruct v = ((FStruct[])regs[op.A])[op.C];
                    ((FStruct[])regs[op.B])[op.D] = v;
                    break;
                }
                case OC.Linq:
                {
                    IEnumerable<object> seq = (regs[op.A] is object[] arr) ? arr.Skip(1) : ((List<object>)regs[op.A]).Skip(1);
                    switch (op.Via)
                    {
                        case 0: seq = seq.Where(x => x != null); break;
                        case 1: seq = seq.Reverse(); break;
                        default: seq = seq.Select(x => x).Take(2); break;
                    }
                    var l = new List<object> { op.Q };
                    l.AddRange(seq.ToList());
                    regs[op.B] = l;
                    break;
                }
                case OC.StrOp:
                    regs[op.C] = Str.Apply(op.Via, (string)regs[op.A], (op.B >= 0) ? (string)regs[op.B] : null, op.P);
                    break;
                case OC.Hash:
                {
                    var n = (FNode)regs[op.A];
                    int h = RuntimeHelpers.GetHashCode(n);
                    if (n.HashCode != 0 && n.HashCode != h) c.Bad(i, 4, h, n.HashCode);
                    n.HashCode = h;
                    if (op.Via == 1)
                    {
                        lock (n) { c.Acc++; }
                    }
                    else if (op.Via == 2)
                    {
                        lock (n) { Monitor.Wait(n, 0); }
                    }
                    break;
                }
                case OC.LockOut:
                {
                    object t = S.LockTargets[op.A];
                    lock (t)
                    {
                        if (op.Via == 1) Monitor.Wait(t, 0);
                    }
                    break;
                }
                case OC.ThrowIn:
                {
                    var x = new FuzzException(op.Q, op.P, (op.A >= 0) ? regs[op.A] : null);
                    x.Data["p"] = null;
                    try
                    {
                        Thrower.Throw(x);
                    }
                    catch (FuzzException y)
                    {
                        if (op.B >= 0) regs[op.B] = y;
                    }
                    break;
                }
                case OC.ThrowOutside:
                    try
                    {
                        Thrower.Throw(c.Excs[op.A]);
                    }
                    catch (FuzzException)
                    {
                    }
                    break;
                case OC.Gc:
                    if (op.Via == 0) GC.Collect(op.A);
                    else GC.Collect(op.A, GCCollectionMode.Forced, true, true);
                    break;
                case OC.Nested:
                {
                    // Inert while this plan's scope is open (nested enters return false).
                    bool entered = p.Scoped && Api.Enter(4096);
                    Run(c, p, regs, ops, i + 1, i + 1 + op.A, ref l0, ref l1, ref ov);
                    if (entered) Api.Exit();
                    i += op.A;
                    break;
                }
                case OC.Deep:
                    Deep(op.Via, op.A, c, regs, ops, i + 1, i + 1 + op.B);
                    i += op.B;
                    break;
                case OC.FinallyRead:
                {
                    int at = i;
                    try
                    {
                        ret = Run(c, p, regs, ops, i + 1, i + 1 + op.B, ref l0, ref l1, ref ov) ?? ret;
                    }
                    finally
                    {
                        long got = Walk.Shallow(regs[op.A]);
                        c.Acc = H.Mix(c.Acc, got);
                        if (got != op.P) c.Bad(at, 3, got, op.P);
                    }
                    i += op.B;
                    break;
                }
                case OC.Check:
                {
                    long got = Walk.Shallow(regs[op.A]);
                    c.Acc = H.Mix(c.Acc, got);
                    if (got != op.P) c.Bad(i, 2, got, op.P);
                    break;
                }
                case OC.SetLocal:
                    if (op.A == 0) l0 = regs[op.C];
                    else l1 = regs[op.C];
                    break;
                case OC.SetOut: ov = regs[op.C]; break;
                case OC.SetRet: ret = regs[op.C]; break;
                case OC.ThrowThrough:
                {
                    if (op.Via == 1) Thrower.Throw(c.Excs[op.C]);
                    var x = new FuzzException(op.Q, op.P, (op.A >= 0) ? regs[op.A] : null);
                    x.Data["p"] = (op.B >= 0) ? regs[op.B] : null;
                    Thrower.Throw(x);
                    break;
                }
                case OC.Send: Mail.Send(c, op.C, regs[op.A], op.Q); break;
                case OC.Receive: Mail.Receive(c, true); break;
                case OC.Forward: Mail.Forward(c, op.A); break;
                case OC.Garbage:
                {
                    object keep = null;
                    for (int k = 0; k < op.A; k++)
                    {
                        var chunk = new object[126];
                        chunk[0] = keep;
                        keep = ((k & 15) == 15) ? null : chunk;
                    }
                    GC.KeepAlive(keep);
                    break;
                }
            }
        }
        return ret;
    }

    // Runs ops [from, to) depth frames down, through the given call style.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object Deep(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to)
    {
        if (depth <= 0)
        {
            object l0 = null, l1 = null, ov = null;
            return Run(c, c.Plan, regs, ops, from, to, ref l0, ref l1, ref ov);
        }
        switch (style)
        {
            case 0: return Deep(style, depth - 1, c, regs, ops, from, to);
            case 1: return s_deepIface.Down(style, depth, c, regs, ops, from, to);
            case 2: return s_deepVirt.VDown(style, depth, c, regs, ops, from, to);
            case 3: return s_deepDel(style, depth - 1, c, regs, ops, from, to);
            case 4: return s_deepMi.Invoke(null, new object[] { style, depth - 1, c, regs, ops, from, to });
            case 5: return DeepNoOpt(style, depth - 1, c, regs, ops, from, to);
            default:
                return ((depth & 1) == 0)
                    ? DeepG<string>(style, depth - 1, c, regs, ops, from, to, "x")
                    : DeepG<FStruct>(style, depth - 1, c, regs, ops, from, to, default);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static object DeepNoOpt(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to)
    {
        object local = regs;
        object r = Deep(style, depth, c, regs, ops, from, to);
        GC.KeepAlive(local);
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object DeepG<T>(int style, int depth, Ctx c, object[] regs, List<Op> ops, int from, int to, T t)
    {
        object r = Deep(style, depth, c, regs, ops, from, to);
        GC.KeepAlive(t);
        return r;
    }

    // Allocates over the memory a wrongly reset scope would have left behind.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Churn(long seed)
    {
        bool entered = !Api.NoScopes && Api.EnterSized(65536);
        long sum = ChurnBody(seed);
        if (entered) Api.Exit();
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ChurnBody(long seed)
    {
        long sum = 0;
        object prev = null;
        for (int i = 0; i < 400; i++)
        {
            var n = new FNode { Id = -999, Pay = seed + i, A = prev, B = "churn", Data = new byte[16] };
            n.Data[i & 15] = 0xEE;
            var junk = new long[6] { -1, -2, -3, -4, -5, -6 };
            sum += n.Pay + junk[i % 6];
            prev = ((i & 7) == 0) ? null : n;
        }
        return sum;
    }
}

// Mailboxes between threads. A message is sealed: its graph is frozen in the
// sender's model, and the slot carries the model's deep hash, so any thread
// can check it without the sender's model.
internal static class Mail
{
    public static string FailText;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Send(Ctx c, int slot, object o, long hash)
    {
        if (Volatile.Read(ref S.MailState[slot]) != 0) return;
        S.MailHash[slot] = hash;
        S.MailTag[slot] = (c.Seed << 24) | ((long)c.T << 16) | (long)(c.CurScope & 0xFFFF);
        Volatile.Write(ref S.MailObj[slot], o);
        Volatile.Write(ref S.MailState[slot], 1);
    }

    // Takes one message not sent by c's thread (any message when c is null),
    // checks it, and keeps it in c's inbox. Returns false when none was found.
    public static bool Receive(Ctx c, bool inScope)
    {
        int own = (c == null) ? -1 : c.T % 16;
        int start = (int)((c?.Received ?? 0) * 7 % S.MailSlots);
        for (int k = 0; k < S.MailSlots; k++)
        {
            int s = (start + k) % S.MailSlots;
            if ((s / 8) == own) continue;
            if (Volatile.Read(ref S.MailState[s]) != 1) continue;
            if (Interlocked.CompareExchange(ref S.MailState[s], 2, 1) != 1) continue;
            object o = Volatile.Read(ref S.MailObj[s]);
            long hash = S.MailHash[s];
            long tag = S.MailTag[s];
            S.MailObj[s] = null;
            Volatile.Write(ref S.MailState[s], 0);
            Check(o, hash, tag, c, inScope, "received");
            if (c != null)
            {
                int i = (int)(c.Received % c.Inbox.Length);
                c.Inbox[i] = o;
                c.InboxHash[i] = hash;
                c.InboxTag[i] = tag;
                c.Received++;
            }
            return true;
        }
        return false;
    }

    public static void Check(object o, long hash, long tag, Ctx c, bool inScope, string what)
    {
        long got;
        try
        {
            got = Walk.DeepHash(o);
        }
        catch (Exception e)
        {
            got = e.HResult;
        }
        if (got != hash)
        {
            string text = $"mailbox: {what} message from seed {tag >> 24} thread {(tag >> 16) & 0xFF} scope {tag & 0xFFFF} is corrupt (hash {got} != {hash})";
            if (c != null && inScope) c.Bad(-3, 5, got, hash);
            Interlocked.CompareExchange(ref FailText, text, null);
        }
    }

    public static void Forward(Ctx c, int i)
    {
        object o = c.Inbox[i];
        if (o == null) return;
        int slot = (c.T % 16) * 8 + (int)(c.Forwarded % 8);
        if (Volatile.Read(ref S.MailState[slot]) != 0) return;
        S.MailHash[slot] = c.InboxHash[i];
        S.MailTag[slot] = c.InboxTag[i];
        Volatile.Write(ref S.MailObj[slot], o);
        Volatile.Write(ref S.MailState[slot], 1);
        c.Inbox[i] = null;
        c.Forwarded++;
    }

    public static void CheckInbox(Ctx c)
    {
        for (int i = 0; i < c.Inbox.Length; i++)
        {
            if (c.Inbox[i] != null) Check(c.Inbox[i], c.InboxHash[i], c.InboxTag[i], c, false, "held");
        }
    }

    public static void Clear()
    {
        for (int s = 0; s < S.MailSlots; s++)
        {
            if (Interlocked.CompareExchange(ref S.MailState[s], 2, 1) == 1)
            {
                Check(S.MailObj[s], S.MailHash[s], S.MailTag[s], null, false, "undelivered");
                S.MailObj[s] = null;
                Volatile.Write(ref S.MailState[s], 0);
            }
        }
    }
}

// Openers: different frame shapes around the enter and the exit.
internal static class Openers
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object Dispatch(Ctx c, Plan p, int depth, ref object l0, ref object l1, out object ov)
    {
        if (depth > 0)
        {
            object r = Dispatch(c, p, depth - 1, ref l0, ref l1, out ov);
            GC.KeepAlive(c);
            return r;
        }
        switch (p.Shape)
        {
            case 0: return Plain(c, p, ref l0, ref l1, out ov);
            case 1: return Finally(c, p, ref l0, ref l1, out ov);
            case 2: return CatchExit(c, p, ref l0, ref l1, out ov);
            case 3: return FilterExit(c, p, ref l0, ref l1, out ov);
            case 4: return Split(c, p, ref l0, ref l1, out ov);
            case 5: return NoOpt(c, p, ref l0, ref l1, out ov);
            case 6: return ((p.Scope & 1) == 0) ? Generic<string>(c, p, ref l0, ref l1, out ov) : Generic<FStruct>(c, p, ref l0, ref l1, out ov);
            default: return Plain(c, p, ref l0, ref l1, out ov);
        }
    }

    private static bool Enter(Plan p) => p.Scoped && Api.Enter(p.Hint);

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static object Plain(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        bool e = Enter(p);
        object r = Exec.Body(c, p, ref l0, ref l1, ref ov);
        if (e) Api.Exit();
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Finally(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        bool e = Enter(p);
        try
        {
            return Exec.Body(c, p, ref l0, ref l1, ref ov);
        }
        finally
        {
            if (e) Api.Exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object CatchExit(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        bool e = Enter(p);
        object r;
        try
        {
            r = Exec.Body(c, p, ref l0, ref l1, ref ov);
        }
        catch (FuzzException)
        {
            if (e)
            {
                e = false;
                Api.Exit();
            }
            throw;
        }
        if (e) Api.Exit();
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object FilterExit(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        bool e = Enter(p);
        object r;
        try
        {
            r = Exec.Body(c, p, ref l0, ref l1, ref ov);
        }
        catch (FuzzException) when (ExitInFilter(c, p, ref e))
        {
            throw;
        }
        if (e) Api.Exit();
        return r;
    }

    // Runs in the first pass: the body's frames (and their finallys) are
    // still on the stack below.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExitInFilter(Ctx c, Plan p, ref bool e)
    {
        if (e)
        {
            e = false;
            Api.Exit();
            if (p.FilterChurn)
            {
                c.Acc += Exec.Churn(p.Scope) * 0;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Split(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        bool e = EnterAt(p, p.Depth);
        object r = Exec.Body(c, p, ref l0, ref l1, ref ov);
        ExitAt(e, (p.Depth + 3) % 5);
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EnterAt(Plan p, int depth) => (depth <= 0) ? Enter(p) : EnterAt(p, depth - 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExitAt(bool e, int depth)
    {
        if (depth > 0)
        {
            ExitAt(e, depth - 1);
            return;
        }
        if (e) Api.Exit();
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static object NoOpt(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        bool e = Enter(p);
        object r = Exec.Body(c, p, ref l0, ref l1, ref ov);
        if (e) Api.Exit();
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Generic<T>(Ctx c, Plan p, ref object l0, ref object l1, out object ov)
    {
        ov = null;
        T dummy = default;
        bool e = Enter(p);
        object r = Exec.Body(c, p, ref l0, ref l1, ref ov);
        if (e) Api.Exit();
        GC.KeepAlive(dummy);
        return r;
    }
}

// ---------------------------------------------------------------------------
// Runner: one worker thread's sequence of scopes for one seed.

internal sealed class Abort : Exception
{
}

internal sealed class Runner
{
    public static string Fail;
    public static readonly string[] HeldNames = { "local0 (ref)", "local1 (ref)", "out parameter", "return value", "exception thrown through" };

    private readonly Options _o;
    public readonly Ctx C;
    public readonly Gen G;
    private readonly long _seed;
    private readonly int _t;
    private readonly int _limit;
    private int _next;
    public readonly Dictionary<int, Plan> History = new Dictionary<int, Plan>();
    public long Opened, Resets, ScopedPlans;
    public long Digest;

    public Runner(Options o, long seed, int t)
    {
        _o = o;
        _seed = seed;
        _t = t;
        C = new Ctx(t, o.Threads, seed);
        G = new Gen(o, t, seed);
        G.InitExceptions();
        _limit = (o.StopAfter >= 0) ? Math.Min(o.Scopes, o.StopAfter + 1) : o.Scopes;
    }

    private FuzzFail Failure(int scope, string what)
    {
        var sb = new StringBuilder();
        sb.Append($"FAIL seed {_seed} thread {_t} scope {scope}: {what}\n");
        sb.Append($"replay: --replay {_seed}:{scope}{Program.ReplayArgs(_o)}\n");
        sb.Append("trace:\n");
        var shown = new SortedSet<int>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(what, @"(?:born in scope|scope) (\d+)"))
        {
            shown.Add(int.Parse(m.Groups[1].Value));
        }
        shown.Add(scope);
        foreach (int s in shown)
        {
            if (History.TryGetValue(s, out Plan p))
            {
                sb.Append(p.Text());
            }
        }
        return new FuzzFail(sb.ToString());
    }

    public void RunAll()
    {
        try
        {
            RunCount(int.MaxValue);
            Verifier v = VerifyAll("at the end", _next - 1, true);
            Digest = H.Mix(v.Digest, C.Acc);
        }
        catch (FuzzFail f)
        {
            Interlocked.CompareExchange(ref Fail, f.Message, null);
        }
        catch (Abort)
        {
        }
        finally
        {
            Cleanup();
        }
    }

    private void Cleanup()
    {
        C.Release();
        foreach (int i in G.OwnedStatics) S.Static(i) = null;
        for (int i = 0; i < 4; i++)
        {
            S.TS(i) = null;
            S.TL[i].Value = null;
        }
    }

    private void RunCount(int count)
    {
        for (int k = 0; k < count && _next < _limit; k++)
        {
            if (Fail != null) throw new Abort();
            if (Mail.FailText != null) throw Failure(_next, Mail.FailText);

            int s = _next++;
            bool scoped = (Rng.Mix((ulong)_seed, (ulong)s * 7 + 3) % 100) >= 12;
            Plan p = G.Next(s, scoped);
            History[s] = p;
            if (scoped) ScopedPlans++;
            C.Plan = p;
            C.CurScope = s;
            C.BadOp = -1;
            C.BadText = null;

            object l0 = null, l1 = null, ov = null, ret = null;
            FuzzException caught = null;
            long o0 = Api.Counter(1), r0 = Api.Counter(32);
            try
            {
                ret = Openers.Dispatch(C, p, (p.Shape == 7) ? p.Depth : (p.Depth & 1), ref l0, ref l1, out ov);
            }
            catch (FuzzException e)
            {
                caught = e;
            }
            Opened += Api.Counter(1) - o0;
            Resets += Api.Counter(32) - r0;

            if (Api.Counter(0) != 0) throw Failure(s, "the scope was left open");
            if (C.BadOp != -1)
            {
                throw Failure(s, $"in-scope check failed at op {C.BadOp} (code {C.BadCode}: got {C.BadGot}, want {C.BadWant}) {C.BadText}");
            }
            if (p.Throws != (caught != null))
            {
                throw Failure(s, p.Throws ? "the planned exception did not reach the frame above the scope" : "an exception left the scope: " + caught);
            }

            G.Closed(p);
            VerifyAll($"after the close of scope {s}", s, false);

            var rb = new Rng(Rng.Mix((ulong)_seed ^ 0x5555, (ulong)(s * 16 + _t)));
            if (rb.P(12))
            {
                int gen = rb.N(3);
                GC.Collect(gen);
                VerifyAll($"after GC.Collect({gen}) following scope {s}", s, false);
            }
            if (_o.Threads > 1 && rb.P(50))
            {
                Mail.Receive(C, false);
            }

            if (p.Held.Any(u => u >= 0))
            {
                object[] held = { l0, l1, ov, ret, caught };
                CheckHeld(p, held, "right after the close");
                // Later scopes reuse the memory while the frame above holds the objects.
                RunCount(p.Hold);
                CheckHeld(p, held, $"after {p.Hold} more scopes");
                foreach ((int i, PK kind, int idx) in G.EndHold(p))
                {
                    Exec.Store(C, kind, idx, held[i], 0);
                }
            }
        }
    }

    private void CheckHeld(Plan p, object[] held, string when)
    {
        var v = new Verifier(G.M);
        for (int i = 0; i < held.Length; i++)
        {
            if (p.Held[i] < 0) continue;
            string path = $"{HeldNames[i]} of scope {p.Scope}, held by the frame above, {when}";
            try
            {
                v.Check(held[i], p.Held[i], path, false);
            }
            catch (FuzzFail f)
            {
                throw Failure(p.Scope, f.Message);
            }
            catch (Exception e)
            {
                throw Failure(p.Scope, $"{path}: reading it threw {e.GetType().Name}: {e.Message}");
            }
        }
    }

    public Verifier VerifyAll(string label, int scope, bool digest)
    {
        var v = new Verifier(G.M);
        Model m = G.M;
        string path = label;
        try
        {
            for (int k = 0; k < (int)PK.Count; k++)
            {
                PK kind = (PK)k;
                int slots = Places.Slots(kind);
                if (slots == 0 || Places.Weak(kind)) continue;
                for (int i = 0; i < slots; i++)
                {
                    if (kind == PK.Static && !G.OwnedStatics.Contains(i)) continue;
                    path = $"{label}: {Places.Names[k]}[{i}]";
                    v.Check(Exec.Load(C, kind, i), m.Places[k][i], path, digest);
                }
            }
            for (int i = 0; i < 4; i++)
            {
                path = $"{label}: outside exception [{i}]";
                v.Check(C.Excs[i], m.ExcRoots[i], path, digest);
                string st = C.Excs[i].StackTrace;
                if (st != null && !st.Contains("Throw")) throw new FuzzFail($"{path}: stack trace corrupt: {st}");
            }
            foreach (PK kind in new[] { PK.HWeak, PK.HWeakTrack })
            {
                for (int i = 0; i < 4; i++)
                {
                    path = $"{label}: {Places.Names[(int)kind]}[{i}]";
                    object a = Exec.Load(C, kind, i);
                    if (a != null) v.Check(a, m.Places[(int)kind][i], path + " (weak, alive)", false);
                }
            }
            for (int i = 0; i < 4; i++)
            {
                path = $"{label}: lock target [{i}]";
                object t = S.LockTargets[i];
                if (!Monitor.TryEnter(t, 5000)) throw new FuzzFail($"{path}: Monitor.TryEnter timed out");
                Monitor.Exit(t);
                if (RuntimeHelpers.GetHashCode(t) != S.LockHashes[i]) throw new FuzzFail($"{path}: hash code changed");
            }
            path = $"{label}: inbox";
            Mail.CheckInbox(C);
        }
        catch (FuzzFail f)
        {
            throw Failure(scope, f.Message);
        }
        catch (Exception e)
        {
            throw Failure(scope, $"{path}: reading the objects threw {e.GetType().Name}: {e.Message}");
        }
        if (Mail.FailText != null) throw Failure(scope, Mail.FailText);
        return v;
    }
}

internal static class Program
{
    private static Options s_opts;
    private static int s_reduceBudget = 250;
    private static string[] s_args;

    public static string ReplayArgs(Options o)
    {
        var sb = new StringBuilder();
        if (o.Threads > 1) sb.Append($" --threads {o.Threads}");
        if (o.Only >= 0) sb.Append($" --only {Places.Names[o.Only]}");
        if (o.Scopes != 40) sb.Append($" --scopes {o.Scopes}");
        if (o.EscapePct != 35) sb.Append($" --escape-pct {o.EscapePct}");
        if (o.StackPct != 12) sb.Append($" --stack-pct {o.StackPct}");
        if (o.NoScopes) sb.Append(" --no-scopes");
        if (o.NoLoh) sb.Append(" --no-loh");
        return sb.ToString();
    }

    private static volatile bool s_echoStop;

    // Single-threaded mode: another thread reads the mailboxes.
    private static void Echo()
    {
        while (!s_echoStop)
        {
            if (!Mail.Receive(null, false))
            {
                Thread.Sleep(0);
            }
        }
    }

    private static int Main(string[] args)
    {
        s_args = args;
        var o = new Options();
        long first = 1, last = 1;
        int replayScope = -1;
        bool reduce = false, printAll = false, warmup = true;
        int timeLimit = 0;
        var clock = Stopwatch.StartNew();
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string Next() => args[++i];
                switch (a)
                {
                    case "--seeds":
                    {
                        string[] r = Next().Split('-');
                        first = long.Parse(r[0]);
                        last = long.Parse(r[1]);
                        break;
                    }
                    case "--seed": first = last = long.Parse(Next()); break;
                    case "--scopes": o.Scopes = int.Parse(Next()); break;
                    case "--threads": o.Threads = int.Parse(Next()); break;
                    case "--no-scopes": o.NoScopes = true; break;
                    case "--no-loh": o.NoLoh = true; break;
                    case "--only":
                        o.Only = Places.Parse(Next());
                        if (o.Only < 0) throw new ArgumentException("unknown kind; kinds: " + string.Join(", ", Places.Names));
                        break;
                    case "--replay":
                    {
                        string[] r = Next().Split(':');
                        first = last = long.Parse(r[0]);
                        replayScope = int.Parse(r[1]);
                        o.StopAfter = replayScope;
                        break;
                    }
                    case "--reduce": reduce = true; break;
                    case "--reduce-budget": s_reduceBudget = int.Parse(Next()); break;
                    case "--quiet": o.Quiet = true; break;
                    case "--print-all": printAll = true; break;
                    case "--no-warmup": warmup = false; break;
                    case "--time-limit": timeLimit = int.Parse(Next()); break;
                    case "--escape-pct": o.EscapePct = int.Parse(Next()); break;
                    case "--stack-pct": o.StackPct = int.Parse(Next()); break;
                    case "--drop-scopes":
                        foreach (string s in Next().Split(',', StringSplitOptions.RemoveEmptyEntries)) o.DropScopes.Add(int.Parse(s));
                        break;
                    case "--drop-ops":
                        foreach (string s in Next().Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            string[] q = s.Split(':');
                            o.DropOps.Add(((long)int.Parse(q[0]) << 20) | (long)int.Parse(q[1]));
                        }
                        break;
                    default: throw new ArgumentException("unknown argument " + a);
                }
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("FAIL: args: " + e.Message);
            return 1;
        }
        s_opts = o;

        Console.WriteLine($"ArenaFuzz seeds {first}-{last} threads={o.Threads} scopes={o.Scopes} only={(o.Only < 0 ? "all" : Places.Names[o.Only])} noScopes={o.NoScopes} " +
            $"U={Env("DOTNET_GCArenaUnsafeNoBarrier")} X={Env("DOTNET_GCArenaReuseAtClose")} S={Env("DOTNET_GCArenaSafeReset")} V={Env("DOTNET_GCArenaVerifyClose")}");

        if (reduce)
        {
            // Driver mode: plan the replay in-process without scopes (plans do
            // not depend on execution) and shrink it through child processes,
            // which also survive crashes and runtime asserts.
            if (replayScope < 0)
            {
                Console.WriteLine("FAIL: args: --reduce needs --replay seed:scope");
                return 1;
            }
            Api.NoScopes = true;
            bool childNoScopes = o.NoScopes;
            o.NoScopes = true;
            Runner.Fail = null;
            Runner[] planned = RunSeed(o, first, out _);
            o.NoScopes = childNoScopes;
            Reduce(o, first, replayScope, planned[0]);
            return 100;
        }

        if (warmup)
        {
            Warmup();
        }
        Api.NoScopes = o.NoScopes;

        Thread echo = null;
        if (o.Threads == 1 && o.Allowed(PK.Mailbox))
        {
            echo = new Thread(Echo) { IsBackground = true };
            echo.Start();
        }

        long c1 = Api.Counter(1), c2 = Api.Counter(2), c32 = Api.Counter(32), c42 = Api.Counter(42),
            c46 = Api.Counter(46), c47 = Api.Counter(47), c51 = Api.Counter(51), c7 = Api.Counter(7), c6 = Api.Counter(6);
        long seeds = 0, plans = 0, opened = 0, resets = 0;
        string failure = null;
        Runner lastRunner = null;
        for (long seed = first; seed <= last; seed++)
        {
            if (timeLimit > 0 && clock.Elapsed.TotalSeconds > timeLimit)
            {
                Console.WriteLine($"STOPPED before seed {seed} (time limit)");
                break;
            }
            if (!o.Quiet) Console.WriteLine($"RUN seed {seed}");
            Runner.Fail = null;
            Mail.FailText = null;
            long digest;
            Runner[] runners = RunSeed(o, seed, out digest);
            lastRunner = runners[0];
            Mail.Clear();
            if (Runner.Fail == null && Mail.FailText != null)
            {
                Runner.Fail = $"FAIL seed {seed}: {Mail.FailText}\nreplay: --replay {seed}:{o.Scopes - 1}{ReplayArgs(o)}\n";
            }
            seeds++;
            foreach (Runner r in runners)
            {
                plans += r.ScopedPlans;
                opened += r.Opened;
                resets += r.Resets;
            }
            if (Runner.Fail != null)
            {
                failure = Runner.Fail;
                break;
            }
            if (!o.Quiet || replayScope >= 0)
            {
                string share = (o.Threads == 1)
                    ? $" opened={runners[0].Opened} resets={runners[0].Resets}"
                    : "";
                Console.WriteLine($"SEED {seed} ok digest={digest:x16} plans={runners.Sum(r => r.ScopedPlans)}{share}");
            }
        }
        s_echoStop = true;
        echo?.Join();

        if (printAll && lastRunner != null)
        {
            foreach (Plan p in lastRunner.History.Values.OrderBy(p => p.Scope))
            {
                if (!o.DropScopes.Contains(p.Scope)) Console.Write(p.Text());
            }
        }

        Console.WriteLine($"COUNTERS seeds={seeds} scopedPlans={plans} opened(1)={Api.Counter(1) - c1} closed(2)={Api.Counter(2) - c2} " +
            $"resets(32)={Api.Counter(32) - c32} escapedCloses(42)={Api.Counter(42) - c42} gcFolds(46)={Api.Counter(46) - c46} " +
            $"checkFolds(47)={Api.Counter(47) - c47} skipped(51)={Api.Counter(51) - c51} exitFoldedRegions(6)={Api.Counter(6) - c6} spilledRegions(7)={Api.Counter(7) - c7}" +
            (o.Threads == 1 ? $" mainOpened={opened} mainResets={resets}" : ""));

        if (failure != null)
        {
            Console.WriteLine(failure);
            return 1;
        }
        Console.WriteLine($"PASS seeds={seeds}");
        return 100;
    }

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "-";

    private static Runner[] RunSeed(Options o, long seed, out long digest)
    {
        var runners = new Runner[o.Threads];
        if (o.Threads == 1)
        {
            runners[0] = new Runner(o, seed, 0);
            runners[0].RunAll();
            digest = runners[0].Digest;
            return runners;
        }
        var threads = new Thread[o.Threads];
        for (int t = 0; t < o.Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    runners[id] = new Runner(o, seed, id);
                    runners[id].RunAll();
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref Runner.Fail, $"FAIL seed {seed} thread {id}: unexpected {e}", null);
                }
            });
            threads[t].Start();
        }
        foreach (Thread t in threads) t.Join();
        digest = 0;
        foreach (Runner r in runners) digest = H.Mix(digest, r?.Digest ?? 0);
        return runners;
    }

    // Compiles and runs every code path outside any scope (no marker
    // instantiations: those stay first-touched inside scopes).
    private static void Warmup()
    {
        Api.NoScopes = true;
        var w = new Options { Scopes = 60, Quiet = true, Warmup = true };
        for (long s = 1000001; s <= 1000003; s++)
        {
            Runner.Fail = null;
            RunSeed(w, s, out _);
            if (Runner.Fail != null)
            {
                Console.WriteLine("FAIL: warmup: " + Runner.Fail);
                Environment.Exit(1);
            }
        }
        Exec.Churn(1);
        Mail.Clear();
        GC.Collect();
        Api.NoScopes = false;
    }

    // Shrinks a failing replay by running child processes that drop scopes,
    // then ops, while the failure stays.
    private static void Reduce(Options o, long seed, int scope, Runner r)
    {
        string corerun = Environment.ProcessPath;
        string dll = typeof(Program).Assembly.Location;
        var dropScopes = new SortedSet<int>(o.DropScopes);
        var dropOps = new SortedSet<long>(o.DropOps);
        int runs = 0;
        int Budget = s_reduceBudget;

        string Child(string extra, out int exit)
        {
            runs++;
            string ds = string.Join(",", dropScopes);
            string dop = string.Join(",", dropOps.Select(k => $"{k >> 20}:{k & 0xFFFFF}"));
            var psi = new ProcessStartInfo(corerun)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(dll);
            foreach (string a in $"--replay {seed}:{scope}{ReplayArgs(o)} --quiet {extra}".Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);
            if (ds.Length > 0) { psi.ArgumentList.Add("--drop-scopes"); psi.ArgumentList.Add(ds); }
            if (dop.Length > 0) { psi.ArgumentList.Add("--drop-ops"); psi.ArgumentList.Add(dop); }
            using Process p = Process.Start(psi);
            var err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            exit = p.ExitCode;
            return output + err.Result;
        }

        // The failure's signature: a runtime assert's expression, a fatal
        // error, or the fuzzer's own check (its location kind).
        string Signature(string output, int exit)
        {
            if (exit == 100) return null;
            foreach (string line in output.Split('\n'))
            {
                if (line.Contains("Expression:") || line.Contains("ARENA SAFE RESET MISS") || line.StartsWith("System.") || line.Contains("Fatal error")) return line.Trim();
            }
            return (exit == 1) ? "FAIL" : "exit " + exit;
        }

        string want = Signature(Child("", out int exit0), exit0);
        Console.WriteLine($"REDUCE: the full replay fails with: {want ?? "(passes)"}");
        if (want == null)
        {
            Console.WriteLine("REDUCE: nothing to reduce");
            return;
        }

        bool Fails() => Signature(Child("", out int e), e) == want;

        Console.WriteLine("REDUCE: dropping scopes");
        for (int s = scope - 1; s >= 0 && runs < Budget; s--)
        {
            if (dropScopes.Contains(s)) continue;
            dropScopes.Add(s);
            if (!Fails()) dropScopes.Remove(s);
        }
        Console.WriteLine("REDUCE: dropping ops");
        foreach (Plan p in r.History.Values.OrderByDescending(p => p.Scope))
        {
            if (dropScopes.Contains(p.Scope) || p.Scope > scope) continue;
            for (int i = p.Draws - 1; i >= 0 && runs < Budget; i--)
            {
                long key = ((long)p.Scope << 20) | (long)i;
                if (dropOps.Contains(key)) continue;
                dropOps.Add(key);
                if (!Fails()) dropOps.Remove(key);
            }
        }
        string dsFinal = string.Join(",", dropScopes);
        string dopFinal = string.Join(",", dropOps.Select(k => $"{k >> 20}:{k & 0xFFFFF}"));
        Console.WriteLine($"REDUCED after {runs} runs: --replay {seed}:{scope}{ReplayArgs(o)}" +
            (dsFinal.Length > 0 ? $" --drop-scopes {dsFinal}" : "") + (dopFinal.Length > 0 ? $" --drop-ops {dopFinal}" : ""));
        // The reduced operation list (planned without scopes, so it prints).
        string plan = Child("--no-scopes --print-all", out _);
        Console.WriteLine("REDUCED TRACE:");
        foreach (string line in plan.Split('\n'))
        {
            if (line.StartsWith("  ")) Console.WriteLine(line);
        }
    }
}
