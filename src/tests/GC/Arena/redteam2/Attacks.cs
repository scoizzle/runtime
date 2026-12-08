// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Second red team: attacks that try to break arena safe reset.
// See docs/safety-case-2.md for the claims each one attacks.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal struct RefPair
{
    public Node O;
    public long N;
}

internal struct BigPair
{
    public Node A;
    public Node B;
    public Node C;
    public Node D;
    public Node E;
    public Node F;
    public Node G;
    public Node H;
    public long N;
}

// First touched inside a scope: the type's static storage is allocated by the
// first stsfld, which then runs inside the scope.
internal static class FreshStatics
{
    public static Node Obj;
    public static RefPair Pair;
}

// Touched before the scope: its static storage is outside the arena.
internal static class OldStatics
{
    public static Node Obj;
}

internal static class BigStatics
{
    public static BigPair Pair;
}

internal static class Ts<T>
{
    [ThreadStatic]
    public static Node Value;

    [ThreadStatic]
    public static long Num;
}

internal static class Program
{
    private const nuint Hint = 64 * 1024;

    private static long s_sink;
    private static DynNode s_dynVictim;
    private static Node s_gcVictim;
    private static Node s_dyingVictim;
    private static Node s_capVictim;
    private static Node s_otherVictim;
    private static Type s_alcType;
    private static FieldInfo s_alcField;

    private static readonly Action s_alcBody = AlcBody;
    private static readonly Action s_staticBody = StaticBody;
    private static readonly Action s_oldBody = OldBody;
    private static readonly Action s_bigBody = BigBody;
    private static readonly Action s_tsBody = ThreadStaticBody;
    private static readonly Action s_pohBody = PohBody;
    private static readonly Action s_lohBody = LohBody;
    private static readonly Action s_gcBody = GcBody;
    private static readonly Action s_capBody = CapBody;
    private static readonly Action s_nativeBody = NativeScoped;

    private static int s_failures;

    private static void Add(string id, string tier, string claim, Func<Outcome> body, Func<string, bool> only)
    {
        if (only == null || only(id))
        {
            Outcome o = body();
            string line = $"ATTACK {id} tier={tier} claim={claim} verdict={o.Verdict.ToString().ToUpperInvariant()} {o.Counters}";
            if (o.Detail.Length != 0) line += " " + o.Detail;
            Console.WriteLine(line);
            if (o.Verdict == Verdict.Broken) s_failures++;
        }
    }

    private static int Main(string[] args)
    {
        string onlyName = null;
        bool list = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--only" && i + 1 < args.Length) onlyName = args[++i];
            else if (args[i] == "--list") list = true;
        }

        Harness.Init();
        if (!Harness.Safe)
        {
            Console.WriteLine("SKIP: needs DOTNET_GCArenaSafeReset=1, DOTNET_GCArenaReuseAtClose=1, DOTNET_GCArenaUnsafeNoBarrier=1 and workstation GC");
            return 100;
        }

        Func<string, bool> only = onlyName == null ? (Func<string, bool>)(_ => true) : (n => n == onlyName);

        if (list)
        {
            foreach (string n in Names())
            {
                Console.WriteLine(n);
            }
            return 100;
        }

        // Warm the harness and the runtime out of any scope: JIT the helper
        // bodies, create the world.
        World.Fill(10);
        World.ResetSink();

        Add("rt-static-cctor-new", "1", "C3/C16", StaticNew, only);
        Add("rt-static-preexisting", "1", "C3", StaticOld, only);
        Add("rt-static-bigstruct", "1", "C3", StaticBig, only);
        Add("rt-threadstatic-growth", "1", "C6/C16", ThreadStaticGrowth, only);
        Add("rt-alc-static-set", "2", "C16", AlcStaticSet, only);
        Add("rt-dynamic-method-exit", "2", "C10/C13", DynamicMethodExit, only);
        Add("store-poh-outside", "1", "C3", PohOutside, only);
        Add("store-loh-outside", "1", "C3", LohOutside, only);
        Add("stack-native-thread", "2", "C12", NativeThread, only);
        Add("gc-gen0-after-escape", "1", "C5/C19", GcAfterEscape, only);
        Add("close-thread-dies-open", "1", "C18", ThreadDiesOpen, only);
        Add("close-small-cap-spill", "1", "C2/C19", SmallCapSpill, only);
        Add("misuse-two-threads", "1", "C18", TwoThreads, only);
        Add("stack-struct-return", "1", "C9/C10", StackStructReturn, only);
        Add("stack-pending-args", "1", "C9/C10", StackPendingArgs, only);

        if (s_failures != 0)
        {
            Console.WriteLine($"BROKEN attacks={s_failures}");
            return 1;
        }
        Console.WriteLine("PASS no attack broke safe reset");
        return 100;
    }

    private static IEnumerable<string> Names()
    {
        yield return "rt-static-cctor-new";
        yield return "rt-static-preexisting";
        yield return "rt-static-bigstruct";
        yield return "rt-threadstatic-growth";
        yield return "rt-alc-static-set";
        yield return "rt-dynamic-method-exit";
        yield return "store-poh-outside";
        yield return "store-loh-outside";
        yield return "stack-native-thread";
        yield return "gc-gen0-after-escape";
        yield return "close-thread-dies-open";
        yield return "close-small-cap-spill";
        yield return "misuse-two-threads";
        yield return "stack-struct-return";
        yield return "stack-pending-args";
    }

    // Runs one attack: snapshots the counters, runs `body` in its own scope,
    // churns, and returns the verdict. `check` returns null when the object is
    // intact, or a description of the corruption.
    private static string SafeCheck(Func<string> check)
    {
        try
        {
            return check();
        }
        catch (Exception e)
        {
            return "check threw " + e.GetType().Name + ": " + e.Message;
        }
    }

    private static string CheckVictim(Node n, long tag)
    {
        try
        {
            return Victim.Check(n, tag);
        }
        catch (Exception e)
        {
            return "check threw " + e.GetType().Name + ": " + e.Message;
        }
    }

    private static Outcome RunAttack(Action body, Func<string> check, nuint hint = Hint)
    {
        Snap a = Snap.Take();
        bool entered = Harness.Scoped(body, hint);
        Snap b = Snap.Take();
        if (!entered)
        {
            return new Outcome(Verdict.Skip, "scope did not open", a.Delta(b));
        }

        string counters = a.Delta(b);
        string bad = SafeCheck(check);
        bool reset = b.Reset > a.Reset;

        if (bad != null)
        {
            // Churn and re-check before calling it broken: the object could be
            // intact because no reference survived.
            World.Churn();
            string again = SafeCheck(check);
            if (again != null)
            {
                return new Outcome(Verdict.Broken, "corrupt: " + again, counters + " after-churn");
            }
            return new Outcome(Verdict.ResetOk, bad == "pending" ? "" : "", counters);
        }

        World.Churn();
        string after = SafeCheck(check);
        if (after != null)
        {
            return new Outcome(Verdict.Broken, "corrupt after churn: " + after, counters);
        }
        return new Outcome(reset ? Verdict.ResetOk : Verdict.Held, reset ? "reset, object intact" : "folded", counters);
    }

    private static Outcome StaticNew()
    {
        const long tag = 0x51A71C_0001;
        return RunAttack(s_staticBody, () => Victim.Check(FreshStatics.Obj, tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void StaticBody()
    {
        // First touch of the type: its static storage is created here.
        FreshStatics.Obj = Victim.Make(0x51A71C_0001);
        FreshStatics.Pair = new RefPair { O = Victim.Make(0x51A71C_0001), N = 77 };
        s_sink += FreshStatics.Pair.N;
    }

    private static Outcome StaticOld()
    {
        const long tag = 0x01D_0002;
        OldStatics.Obj = new Node(1, 8, 1); // static storage outside the scope
        return RunAttack(s_oldBody, () => Victim.Check(OldStatics.Obj, tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void OldBody()
    {
        OldStatics.Obj = Victim.Make(0x01D_0002);
    }

    private static Outcome StaticBig()
    {
        const long tag = 0xB16_0003;
        BigStatics.Pair = new BigPair { N = 1 }; // storage outside
        return RunAttack(s_bigBody, () => Victim.Check(BigStatics.Pair.C, tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void BigBody()
    {
        Node n = Victim.Make(0xB16_0003);
        BigStatics.Pair = new BigPair { A = n, B = n, C = n, D = n, E = n, F = n, G = n, H = n, N = 9 };
    }

    private static Outcome ThreadStaticGrowth()
    {
        return RunAttack(s_tsBody, () => Victim.Check(Ts<int>.Value, 0x7511C_0004));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsLong() { Ts<long>.Num = 1; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsByte() { Ts<byte>.Num = 2; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsSByte() { Ts<sbyte>.Num = 3; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsShort() { Ts<short>.Num = 4; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsUshort() { Ts<ushort>.Num = 5; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsUint() { Ts<uint>.Num = 6; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsUlong() { Ts<ulong>.Num = 7; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsFloat() { Ts<float>.Num = 8; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsDouble() { Ts<double>.Num = 9; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsDecimal() { Ts<decimal>.Num = 10; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsChar() { Ts<char>.Num = 11; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsBool() { Ts<bool>.Num = 12; }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void TouchTsGuid() { Ts<Guid>.Num = 13; }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ThreadStaticBody()
    {
        // First use of each instantiation grows the thread's TLS array; for
        // the last ones the growth happens in the arena.
        TouchTsLong(); TouchTsByte(); TouchTsSByte(); TouchTsShort(); TouchTsUshort();
        TouchTsUint(); TouchTsUlong(); TouchTsFloat(); TouchTsDouble(); TouchTsDecimal();
        TouchTsChar(); TouchTsBool(); TouchTsGuid();
        Ts<int>.Value = Victim.Make(0x7511C_0004);
        Ts<int>.Num = 99;
    }

    private static Outcome AlcStaticSet()
    {
        if (s_alcField == null)
        {
            AssemblyBuilder ab = AssemblyBuilder.DefineDynamicAssembly(
                new AssemblyName("Rt2Alc" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect);
            ModuleBuilder mod = ab.DefineDynamicModule("m");
            TypeBuilder tb = mod.DefineType("Holder", TypeAttributes.Public | TypeAttributes.Class);
            tb.DefineField("S", typeof(object), FieldAttributes.Public | FieldAttributes.Static);
            s_alcType = tb.CreateType();
            s_alcField = s_alcType.GetField("S");
            s_alcField.SetValue(null, new object()); // static storage outside the scope
        }

        const long tag = 0xA1C_0005;
        return RunAttack(s_alcBody, () => Victim.Check((Node)s_alcField.GetValue(null), tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void AlcBody()
    {
        s_alcField.SetValue(null, Victim.Make(0xA1C_0005));
    }

    private static Outcome DynamicMethodExit()
    {
        // The scope is opened by this frame; the exit and the live reference
        // are inside a DynamicMethod, whose GC info the walk then has to use.
        MethodInfo exit = typeof(Harness).GetMethod("Exit", BindingFlags.Public | BindingFlags.Static);
        var dm = new DynamicMethod("Rt2DynExit", typeof(void), Type.EmptyTypes, typeof(Program).Module, true);
        ILGenerator il = dm.GetILGenerator();
        il.DeclareLocal(typeof(DynNode));
        il.Emit(OpCodes.Newobj, typeof(DynNode).GetConstructor(Type.EmptyTypes));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I8, 0xD1A_0006L);
        il.Emit(OpCodes.Stfld, typeof(DynNode).GetField("Value"));
        il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Call, exit);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Stsfld, typeof(Program).GetField("s_dynVictim", BindingFlags.NonPublic | BindingFlags.Static));
        il.Emit(OpCodes.Ret);

        const long tag = 0xD1A_0006;
        // Compile and bind the dynamic method before the scope: invoking it by
        // reflection inside one allocates its resolver and IL array in the
        // arena, which is an escape in its own right and masks the check.
        Action act = (Action)dm.CreateDelegate(typeof(Action));
        act(); // JIT it outside any scope
        Snap a = Snap.Take();
        bool entered = Harness.Enter(Hint);
        act();
        Snap b = Snap.Take();
        if (!entered)
        {
            return new Outcome(Verdict.Skip, "scope did not open", a.Delta(b));
        }
        string counters = a.Delta(b);
        string bad = CheckDyn(s_dynVictim, tag);
        if (bad == null)
        {
            World.Churn();
            bad = CheckDyn(s_dynVictim, tag);
        }
        bool reset = b.Reset > a.Reset;
        Verdict v = bad == null ? (reset ? Verdict.ResetOk : Verdict.Held) : (reset ? Verdict.Broken : Verdict.Held);
        return new Outcome(v, bad ?? (reset ? "reset, object intact" : "folded"), counters + (bad != null && !reset ? " check=" + bad : ""));
    }

    private static string CheckDyn(DynNode n, long tag)
    {
        try
        {
            if (n == null) return "reference is null";
            if (n.Value != tag) return $"Value {n.Value:X} != {tag:X} (address reused)";
            if (!ReferenceEquals(n.Next, n)) return "Next no longer self";
            return null;
        }
        catch (Exception e)
        {
            return "check threw " + e.GetType().Name;
        }
    }

    private static Outcome PohOutside()
    {
        s_pohTarget = GC.AllocateArray<object>(8, pinned: true);
        const long tag = 0x0B0B_0007;
        return RunAttack(s_pohBody, () => Victim.Check((Node)s_pohTarget[0], tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void PohBody()
    {
        s_pohTarget[0] = Victim.Make(0x0B0B_0007);
    }

    private static object[] s_pohTarget;

    private static Outcome LohOutside()
    {
        object[] loh = new object[20000];
        s_lohTarget = loh;
        const long tag = 0x10B_0008;
        return RunAttack(s_lohBody, () => Victim.Check((Node)loh[0], tag));
    }

    private static object[] s_lohTarget;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void LohBody()
    {
        s_lohTarget[0] = Victim.Make(0x10B_0008);
    }

    private static Outcome NativeThread()
    {
        const long tag = 0x47_0009;
        Snap a = Snap.Take();
        IntPtr thread = IntPtr.Zero;
        int rc = pthread_create(out thread, IntPtr.Zero, s_callbackPtr, IntPtr.Zero);
        if (rc != 0)
        {
            return new Outcome(Verdict.Skip, $"pthread_create failed {rc}", "");
        }
        pthread_join(thread, IntPtr.Zero);
        pthread_join_wait();
        Snap b = Snap.Take();
        string counters = a.Delta(b);
        string bad = CheckVictim(s_nativeVictim, tag);
        if (bad == null)
        {
            World.Churn();
            bad = CheckVictim(s_nativeVictim, tag);
        }
        Verdict v = bad == null ? (b.Reset > a.Reset ? Verdict.ResetOk : Verdict.Held) : Verdict.Broken;
        return new Outcome(v, bad ?? (b.Reset > a.Reset ? "reset, object intact" : "folded"), counters);
    }

    private static Node s_nativeVictim;
    private static int s_callbackResult;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void NativeScoped()
    {
        // The victim is live across the exit call in this frame, on a thread
        // whose outermost managed frame is the native callback.
        bool e = Harness.Enter(Hint);
        Node v = Victim.Make(0x47_0009);
        Harness.Exit();
        if (e)
        {
            s_nativeVictim = v; // the runtime must have kept v valid
        }
    }

    private static int NativeCallback(IntPtr arg)
    {
        NativeScoped();
        s_callbackResult = 1;
        return 0;
    }

    private static readonly NativeCallbackDelegate s_callback = NativeCallback;
    private static readonly IntPtr s_callbackPtr = Marshal.GetFunctionPointerForDelegate(s_callback);

    private delegate int NativeCallbackDelegate(IntPtr arg);

    [DllImport("libc.so.6", EntryPoint = "pthread_create")]
    private static extern int pthread_create(out IntPtr thread, IntPtr attr, IntPtr start, IntPtr arg);

    [DllImport("libc.so.6", EntryPoint = "pthread_join")]
    private static extern int pthread_join(IntPtr thread, IntPtr retval);

    private static void pthread_join_wait() { } // join is synchronous

    private static Outcome GcAfterEscape()
    {
        const long tag = 0x6C_0010;
        return RunAttack(s_gcBody, () => Victim.Check(s_gcVictim, tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void GcBody()
    {
        Node v = Victim.Make(0x6C_0010);
        s_gcVictim = v;          // an escape: the barrier must set the card
        GC.Collect(0);           // escapes fold at GC start; the scope spills
        long sum = 0;
        for (int i = 0; i < 200; i++)
        {
            var n = new Node(i, 16, (byte)i);
            sum += n.Value;
        }
        s_sink += sum;
    }

    private static Outcome ThreadDiesOpen()
    {
        const long tag = 0xDEAD_0011;
        Snap a = Snap.Take();
        var t = new Thread(() =>
        {
            bool e = Harness.Enter(Hint);
            Node v = Victim.Make(0xDEAD_0011);
            s_dyingVictim = v;
            long sum = 0;
            for (int i = 0; i < 2000; i++)
            {
                var n = new Node(i, 8, (byte)i);
                sum += n.Value;
            }
            s_sink += sum;
            GC.KeepAlive(e);
            // No exit: the thread returns with the scope open.
        });
        t.Start();
        t.Join();
        Snap b = Snap.Take();
        string bad = CheckVictim(s_dyingVictim, tag);
        if (bad == null)
        {
            World.Churn();
            bad = CheckVictim(s_dyingVictim, tag);
        }
        Verdict v = bad == null ? (b.Reset > a.Reset ? Verdict.ResetOk : Verdict.Held) : Verdict.Broken;
        return new Outcome(v, bad ?? "thread detached; object intact", a.Delta(b));
    }

    private static Outcome SmallCapSpill()
    {
        long cap = 0;
        string env = Environment.GetEnvironmentVariable("DOTNET_GCArenaMaxSize");
        if (env != null) long.TryParse(env, out cap);
        if (cap <= 0 || cap > 64 * 1024)
        {
            return new Outcome(Verdict.Skip, "needs DOTNET_GCArenaMaxSize <= 64K", "");
        }
        const long tag = 0xCA9_0012;
        return RunAttack(s_capBody, () => Victim.Check(s_capVictim, tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void CapBody()
    {
        Node v = Victim.Make(0xCA9_0012);
        s_capVictim = v; // escape; the cap then spills the scope
        long sum = 0;
        for (int i = 0; i < 400; i++)
        {
            var n = new Node(i, 24, (byte)i);
            sum += n.Value;
        }
        s_sink += sum + v.Value;
    }

    private static Outcome TwoThreads()
    {
        const long tagA = 0x2A_0013;
        Snap a = Snap.Take();
        bool entered = Harness.Enter(Hint);
        Node va = Victim.Make(tagA);
        s_otherVictim = va;

        // B has its own scope open while A's is open; B's exit must touch only
        // B's context.
        var t = new Thread(() =>
        {
            bool eb = Harness.Enter(Hint);
            Node vb = Victim.Make(0x2B_0013);
            s_otherReceiver = vb;
            if (eb) Harness.Exit();
        });
        t.Start();
        t.Join();

        if (entered) Harness.Exit();
        Snap b = Snap.Take();

        string bad = CheckVictim(va, tagA);
        if (bad == null)
        {
            World.Churn();
            bad = CheckVictim(va, tagA);
        }
        Verdict v = bad == null ? (b.Reset > a.Reset ? Verdict.ResetOk : Verdict.Held) : Verdict.Broken;
        return new Outcome(v, bad ?? "both scopes closed; object intact", a.Delta(b));
    }

    private static Node s_otherReceiver;

    // A large struct with references live across the exit in the caller's
    // frame: the struct return/setup buffer must be reported by the walk.
    private static Node s_structVictim;

    // References already in the outgoing argument area of a pending call
    // across the exit: the JIT must report them at the inner call.
    private static Node s_pendingVictim;

    private static Outcome StackPendingArgs()
    {
        const long tag = 0x9E_0015;
        Snap a = Snap.Take();
        PendingArgsBody();
        Snap b = Snap.Take();
        string bad = CheckVictim(s_pendingVictim, tag);
        if (bad == null)
        {
            World.Churn();
            bad = CheckVictim(s_pendingVictim, tag);
        }
        Verdict v = bad == null ? (b.Reset > a.Reset ? Verdict.ResetOk : Verdict.Held) : Verdict.Broken;
        return new Outcome(v, bad ?? "pending args kept alive; object intact", a.Delta(b));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ExitNow()
    {
        Harness.Exit();
        return 7;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Consume8(Node a, Node b, Node c, Node d, Node e, Node f, Node g, Node h, long last)
    {
        s_sink += (a?.Value ?? 0) + (b?.Value ?? 0) + (c?.Value ?? 0) + (d?.Value ?? 0)
                + (e?.Value ?? 0) + (f?.Value ?? 0) + (g?.Value ?? 0) + (h?.Value ?? 0) + last;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void PendingArgsBody()
    {
        bool entered = Harness.Enter(Hint);
        Node v = Victim.Make(0x9E_0015);
        // v is placed in the pending call's argument area (two of the eight
        // references have to go on the stack) before ExitNow runs the exit.
        Consume8(v, v, v, v, v, v, v, v, ExitNow());
        if (entered)
        {
            s_pendingVictim = v;
        }
    }

    private static Outcome StackStructReturn()
    {
        const long tag = 0x57_0014;
        Snap a = Snap.Take();
        StackStructBody();
        Snap b = Snap.Take();
        string bad = CheckVictim(s_structVictim, tag);
        if (bad == null)
        {
            World.Churn();
            bad = CheckVictim(s_structVictim, tag);
        }
        Verdict v = bad == null ? (b.Reset > a.Reset ? Verdict.ResetOk : Verdict.Held) : Verdict.Broken;
        return new Outcome(v, bad ?? "struct kept alive; object intact", a.Delta(b));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void StackStructBody()
    {
        bool e = Harness.Enter(Hint);
        Node v = Victim.Make(0x57_0014);
        BigPair p = new BigPair { A = v, B = v, C = v, D = v, E = v, F = v, G = v, H = v, N = 9 };
        Harness.Exit();
        if (e)
        {
            // The struct must have stayed valid across the exit.
            s_structVictim = p.C;
            s_sink += p.N + ((p.A == null) ? 0 : 1) + ((p.H == null) ? 0 : 1);
        }
    }
}
