// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scopes prototype (experimental): does an object of a collectible type
// that lives in an open arena scope keep its type's loader alive across an
// ephemeral GC?
//
// On the stock runtime an instance of a collectible type keeps the type's
// LoaderAllocator alive: when the GC marks the instance it also marks the
// loader. Every GC folds every open scope that holds objects into gen0 before
// it marks (gc_heap::arena_on_gc_start), so the instance is then an ordinary
// gen0 object and is marked as on the stock runtime. If the fold did not
// happen, or the GC still treated the instance as an arena object, the young
// loader could be collected while the instance is alive and the type would be
// unloaded under a live object.
//
// Test shape. A collectible assembly is created before a scope opens, so its
// loader is a young ordinary object. The instance is created inside the scope
// and kept in an `object` local of the frame that opened the scope (the scope
// frame), not in a holder object: the only strong reference is that local, and
// the local is reachable only from this thread's stack. Every method that
// creates or drops a reference is NoInlining, so no stack slot or register of
// a live frame keeps the type, the builder or the assembly alive. After the
// builder is dropped the only references left are the instance on the stack
// and two WeakReferences. The scope is closed while the instance is still in
// the frame's local, which records an escape and folds the scope; that is
// stated by the test and does not affect the question, which is about GCs
// while the scope is open.
//
// Exit code is 100 when every selected case behaves as on the stock runtime.

using System;
using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

// Strong references to the emitted assembly and types. Allocated before the
// scope opens and cleared (s_builder = null) inside the scope, after the
// instance exists.
internal sealed class Builder
{
    public readonly AssemblyBuilder Assembly;
    public readonly Type Payload;
    public readonly FieldInfo PayloadInt;
    public readonly FieldInfo PayloadString;
    public readonly Type Value;
    public readonly FieldInfo ValueInt;

    public Builder(AssemblyBuilder assembly, Type payload, FieldInfo payloadInt,
        FieldInfo payloadString, Type value, FieldInfo valueInt)
    {
        Assembly = assembly;
        Payload = payload;
        PayloadInt = payloadInt;
        PayloadString = payloadString;
        Value = value;
        ValueInt = valueInt;
    }
}

internal readonly struct CaseResult
{
    public readonly bool ScopeOpened;
    public readonly int AliveRounds;
    public readonly int Use;
    public readonly int UseAfterClose;
    public readonly int ErrorKind;

    public CaseResult(bool scopeOpened, int aliveRounds, int use, int useAfterClose, int errorKind)
    {
        ScopeOpened = scopeOpened;
        AliveRounds = aliveRounds;
        Use = use;
        UseAfterClose = useAfterClose;
        ErrorKind = errorKind;
    }
}

internal static class Program
{
    private const BindingFlags Statics = BindingFlags.NonPublic | BindingFlags.Static;

    // The same reflection binding the other arena tests use.
    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Statics)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Statics)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Statics)!.CreateDelegate(typeof(Func<int, long>));

    // Counter ids (contract with the GC).
    private const int OpenOnContext = 0;
    private const int RegionsFoldedGc = 8;

    private static readonly string[] s_cases =
    {
        "instance", "array", "generic", "boxed-struct", "delegate", "many"
    };

    // Strong references held between steps 1 and 3 only.
    private static Builder s_builder;

    // The only references to the type and the assembly after step 3.
    private static WeakReference s_typeWeak;
    private static WeakReference s_assemblyWeak;

    // Exception type seen by the last use; a corelib type, cleared per case.
    private static Type s_exceptionType;

    private const int UseOk = 0;
    private const int UseWrong = 1;
    private const int UseException = 2;

    private const int ErrorNone = 0;
    private const int ErrorThrew = 1;
    private const int ErrorScopeCounter = 2;
    private const int ErrorNoGcFold = 3;

    // Control scopes that reset (small arrays passed to a method that is not
    // inlined, so the JIT cannot allocate them on the stack: an empty close is
    // not a reset). They keep a thread's folds within the wrong-hint bound
    // (gc_heap::arena_note_close: more than 2 of the last 16 closes folded
    // pauses the thread).
    private static void ControlScopes(int count)
    {
        for (int i = 0; i < count; i++)
        {
            ControlScope(i);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlScope(int i)
    {
        bool entered = s_enter();
        for (int k = 0; k < 4; k++)
        {
            ControlTouch(new byte[64 + ((i + k) & 15)]);
        }
        if (entered)
        {
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControlTouch(object o)
    {
    }

    public static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--list")
            {
                foreach (string c in s_cases)
                {
                    Console.WriteLine(c);
                }
                return 100;
            }
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
                break;
            }
        }

        bool arenaActive =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") == "1";

        string failure = null;
        int ran = 0;

        foreach (string name in s_cases)
        {
            if ((only != null) && (only != name))
            {
                continue;
            }
            ran++;

            CaseResult result;
            try
            {
                result = RunCase(name);
            }
            catch (Exception e)
            {
                Console.WriteLine($"CASE {name} scope=inert alive-rounds=0 of 3 use=exception:{e.GetType().Name} unloaded-at-end=no");
                if (failure == null)
                {
                    failure = $"{name}: escaped exception {e.GetType().Name}: {e.Message}";
                }
                continue;
            }

            // Each case's scope folds; 15 control scopes keep the cases'
            // folds from sharing a window of 16 closes.
            ControlScopes(15);
            bool unloaded = FinalUnload();

            string scope = result.ScopeOpened ? "opened" : "inert";
            string use = result.Use switch
            {
                UseOk => "ok",
                UseWrong => "wrong",
                _ => "exception:" + (s_exceptionType?.Name ?? "Unknown")
            };
            Console.WriteLine($"CASE {name} scope={scope} alive-rounds={result.AliveRounds} of 3 use={use} unloaded-at-end={(unloaded ? "yes" : "no")}");

            if (failure == null)
            {
                if (result.ScopeOpened != arenaActive)
                {
                    failure = $"{name}: scope {(result.ScopeOpened ? "opened" : "inert")}, expected {(arenaActive ? "opened" : "inert")}";
                }
                else if (arenaActive && (result.ErrorKind == ErrorScopeCounter))
                {
                    failure = $"{name}: enter returned true but OpenOnContext counter is not 1";
                }
                else if (result.ErrorKind == ErrorNoGcFold)
                {
                    failure = $"{name}: the GCs did not fold the open scope (counter 8 did not move)";
                }
                else if (result.ErrorKind == ErrorThrew)
                {
                    failure = $"{name}: threw {s_exceptionType?.Name ?? "an exception"}";
                }
                else if (result.AliveRounds != 3)
                {
                    failure = $"{name}: type weak reference died after {result.AliveRounds} of 3 rounds";
                }
                else if (result.Use != UseOk)
                {
                    failure = $"{name}: use after the GCs was {use}";
                }
                else if (result.UseAfterClose != UseOk)
                {
                    failure = $"{name}: use after close was {(result.UseAfterClose == UseWrong ? "wrong" : "exception")}";
                }
                else if (!unloaded)
                {
                    failure = $"{name}: type was not collected after the instance was dropped";
                }
            }
        }

        if (ran == 0)
        {
            Console.WriteLine("FAIL: no case selected");
            return 1;
        }

        if (failure != null)
        {
            Console.WriteLine("FAIL: " + failure);
            return 1;
        }

        // The wrong-hint bound (gc_heap::arena_note_close) pauses a thread
        // more than 2 of whose last 16 closes folded; the test must never have been paused.
        if (s_getCounter(74) != 0)
        {
            Console.WriteLine($"FAIL: the wrong-hint bound made {s_getCounter(74)} enters inert (counter 74)");
            return 1;
        }

        Console.WriteLine("PASS");
        return 100;
    }

    // The scope frame: it calls _EnterArenaScope/_ExitArenaScope and holds the
    // instance in its `object inst` local. The instance is live across every
    // GC in step 4 because it is used again in steps 5 and 6, so the JIT
    // reports the local (or its register) as a root of this frame only.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CaseResult RunCase(string name)
    {
        bool entered = false;
        bool scopeOpened = false;
        int aliveRounds = 0;
        int use = UseWrong;
        int useAfterClose = UseWrong;
        int errorKind = ErrorNone;
        object inst = null;

        try
        {
            Setup(name);
            WeakReference typeWeak = s_typeWeak;

            // Warm the runtime's creation caches outside the scope. The first
            // reflection creation may allocate a factory delegate or a
            // constructed type and store it in a cache on the type (outside
            // the arena); doing that inside the scope would record an escape
            // (a fold for another reason than the GC this case is about).
            WarmUp(name);

            entered = s_enter();
            bool counterSet = !entered || (s_getCounter(OpenOnContext) == 1);
            scopeOpened = entered && counterSet;
            if (entered && !counterSet)
            {
                errorKind = ErrorScopeCounter;
            }

            // Step 2: instance created inside the scope; its only strong
            // reference is `inst` in this frame.
            inst = CreateInstance(name);

            // Step 3: drop the builder, the type and the assembly.
            DropBuilder();

            // Step 4: three rounds of gen0 then gen1, with the scope open. The
            // first GC folds the scope (counter 8 proves it did), so the
            // instance is an ordinary gen0 object from then on.
            long foldedBefore = s_getCounter(RegionsFoldedGc);
            aliveRounds = CollectRounds(typeWeak);
            if (scopeOpened && (s_getCounter(RegionsFoldedGc) <= foldedBefore))
            {
                errorKind = ErrorNoGcFold;
            }

            // Step 5: use the instance while the scope is still open.
            use = UseInstance(name, inst);

            // Step 6: close, use once more (the instance is on the stack, so
            // an active scope records an escape and folds), then let this
            // frame die; FinalUnload collects and asks whether the type went.
            if (entered)
            {
                s_exit();
                entered = false;
            }
            useAfterClose = UseInstance(name, inst);
            GC.KeepAlive(inst);
        }
        catch (Exception e)
        {
            s_exceptionType = e.GetType();
            errorKind = ErrorThrew;
            if (entered)
            {
                try
                {
                    s_exit();
                }
                catch
                {
                    // The result is already a failure; a throw here is recorded
                    // by the process if it is fatal.
                }
            }
        }

        return new CaseResult(scopeOpened, aliveRounds, use, useAfterClose, errorKind);
    }

    // Step 1: create the collectible assembly before the scope opens. The
    // strong references go into s_builder; the weak ones are the observation.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Setup(string name)
    {
        s_exceptionType = null;

        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("ArenaCollectible_" + name + "_" + Guid.NewGuid().ToString("N")),
            AssemblyBuilderAccess.RunAndCollect);
        ModuleBuilder module = assembly.DefineDynamicModule("m");

        TypeBuilder payloadBuilder = module.DefineType(
            "Payload", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit);
        FieldBuilder payloadInt = payloadBuilder.DefineField("I", typeof(int), FieldAttributes.Public);
        FieldBuilder payloadString = payloadBuilder.DefineField("S", typeof(string), FieldAttributes.Public);

        // TypeBuilder does not add a default constructor.
        ConstructorBuilder payloadCtor = payloadBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        ILGenerator ctorIl = payloadCtor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
        ctorIl.Emit(OpCodes.Ret);

        // int Compute() { return I + 7; }
        MethodBuilder compute = payloadBuilder.DefineMethod(
            "Compute",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            typeof(int), Type.EmptyTypes);
        ILGenerator il = compute.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, payloadInt);
        il.Emit(OpCodes.Ldc_I4, 7);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ret);

        // static int StaticCompute() { return 99; }
        MethodBuilder staticCompute = payloadBuilder.DefineMethod(
            "StaticCompute",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            typeof(int), Type.EmptyTypes);
        ILGenerator sil = staticCompute.GetILGenerator();
        sil.Emit(OpCodes.Ldc_I4, 99);
        sil.Emit(OpCodes.Ret);

        // The boxed-struct case needs a collectible value type, not the class.
        TypeBuilder valueBuilder = module.DefineType(
            "Val",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
            typeof(ValueType));
        FieldBuilder valueInt = valueBuilder.DefineField("I", typeof(int), FieldAttributes.Public);
        MethodBuilder valueCompute = valueBuilder.DefineMethod(
            "Compute", MethodAttributes.Public | MethodAttributes.HideBySig, typeof(int), Type.EmptyTypes);
        ILGenerator vil = valueCompute.GetILGenerator();
        vil.Emit(OpCodes.Ldarg_0);
        vil.Emit(OpCodes.Ldfld, valueInt);
        vil.Emit(OpCodes.Ldc_I4, 7);
        vil.Emit(OpCodes.Add);
        vil.Emit(OpCodes.Ret);

        Type payload = payloadBuilder.CreateType();
        Type value = valueBuilder.CreateType();

        // The builders are not usable for reflection; take the runtime fields from
        // the created types.
        s_builder = new Builder(assembly, payload, payload.GetField("I"), payload.GetField("S"), value, value.GetField("I"));
        s_typeWeak = new WeakReference(payload);
        s_assemblyWeak = new WeakReference(assembly);
    }

    // Warm the creation path once, outside the scope; the results are dead on
    // return and nothing of them is kept.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WarmUp(string name)
    {
        Builder b = s_builder;
        switch (name)
        {
            case "instance":
            {
                object o = Activator.CreateInstance(b.Payload);
                b.PayloadInt.SetValue(o, 0);
                b.PayloadString.SetValue(o, "");
                break;
            }
            case "array":
                Array.CreateInstance(b.Payload, 1);
                break;
            case "generic":
                Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(b.Payload));
                break;
            case "boxed-struct":
            {
                object o = Activator.CreateInstance(b.Value);
                b.ValueInt.SetValue(o, 0);
                break;
            }
            case "delegate":
                Delegate.CreateDelegate(typeof(Func<int>),
                    b.Payload.GetMethod("StaticCompute", BindingFlags.Public | BindingFlags.Static));
                break;
            case "many":
            {
                object o = Activator.CreateInstance(b.Payload);
                b.PayloadInt.SetValue(o, 0);
                b.PayloadString.SetValue(o, "many");
                break;
            }
        }
    }

    // Step 2: create the case's object inside the open scope. This frame dies
    // on return; the caller keeps only the returned object.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object CreateInstance(string name)
    {
        Builder b = s_builder;
        switch (name)
        {
            case "instance":
            {
                object o = Activator.CreateInstance(b.Payload);
                b.PayloadInt.SetValue(o, 42);
                b.PayloadString.SetValue(o, "hello");
                return o;
            }
            case "array":
                // The array's own method table is collectible.
                return Array.CreateInstance(b.Payload, 4);
            case "generic":
                // A constructed generic type over a collectible argument is
                // itself collectible, in the same loader.
                return Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(b.Payload));
            case "boxed-struct":
            {
                object o = Activator.CreateInstance(b.Value);
                b.ValueInt.SetValue(o, 42);
                return o;
            }
            case "delegate":
            {
                MethodInfo target = b.Payload.GetMethod("StaticCompute", BindingFlags.Public | BindingFlags.Static);
                // The delegate's _helperObject field is filled with the
                // loader allocator of the collectible target method.
                return Delegate.CreateDelegate(typeof(Func<int>), target);
            }
            case "many":
            {
                object[] items = new object[2000];
                for (int i = 0; i < items.Length; i++)
                {
                    object o = Activator.CreateInstance(b.Payload);
                    b.PayloadInt.SetValue(o, i);
                    b.PayloadString.SetValue(o, "many");
                    items[i] = o;
                }
                return items;
            }
            default:
                throw new ArgumentException("unknown case " + name);
        }
    }

    // Step 3: drop the last strong reference to the type, the builder and the
    // assembly. No local of this frame survives the return.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropBuilder()
    {
        s_builder = null;
    }

    // Step 4: gen0, then gen1, three rounds, with the scope still open.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CollectRounds(WeakReference typeWeak)
    {
        int alive = 0;
        for (int round = 0; round < 3; round++)
        {
            GC.Collect(0);
            GC.WaitForPendingFinalizers();
            GC.Collect(1);
            GC.WaitForPendingFinalizers();
            if (typeWeak.IsAlive)
            {
                alive++;
            }
        }
        return alive;
    }

    // Steps 5 and 6: use the instance only through reflection obtained from
    // the instance itself, so this frame uses no cached Type or MethodInfo.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int UseInstance(string name, object inst)
    {
        try
        {
            Type type = inst.GetType();
            switch (name)
            {
                case "instance":
                {
                    int i = (int)type.GetField("I").GetValue(inst);
                    string s = (string)type.GetField("S").GetValue(inst);
                    int c = (int)type.GetMethod("Compute").Invoke(inst, null);
                    return (i == 42 && s == "hello" && c == 49) ? UseOk : UseWrong;
                }
                case "array":
                {
                    Array array = (Array)inst;
                    return (array.Length == 4 && type.GetElementType() != null) ? UseOk : UseWrong;
                }
                case "generic":
                {
                    IList list = (IList)inst;
                    return list.Count == 0 ? UseOk : UseWrong;
                }
                case "boxed-struct":
                {
                    int i = (int)type.GetField("I").GetValue(inst);
                    int c = (int)type.GetMethod("Compute").Invoke(inst, null);
                    return (i == 42 && c == 49) ? UseOk : UseWrong;
                }
                case "delegate":
                {
                    Delegate d = (Delegate)inst;
                    int r = (int)d.DynamicInvoke();
                    return (r == 99 && d.Target == null) ? UseOk : UseWrong;
                }
                case "many":
                {
                    object[] items = (object[])inst;
                    if (items.Length != 2000)
                    {
                        return UseWrong;
                    }
                    return (CheckPayload(items[0], 0) && CheckPayload(items[1999], 1999)) ? UseOk : UseWrong;
                }
                default:
                    return UseWrong;
            }
        }
        catch (Exception e)
        {
            s_exceptionType = e.GetType();
            return UseException;
        }
    }

    private static bool CheckPayload(object o, int expectedI)
    {
        Type type = o.GetType();
        int i = (int)type.GetField("I").GetValue(o);
        string s = (string)type.GetField("S").GetValue(o);
        int c = (int)type.GetMethod("Compute").Invoke(o, null);
        return i == expectedI && s == "many" && c == expectedI + 7;
    }

    // Step 6, after the scope frame is gone: two full collections and a weak
    // test. The type must be collected on any runtime once nothing refers to
    // it; this shows the test can see an unload.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FinalUnload()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        // The assembly weak reference is observed too; the type is the result.
        _ = s_assemblyWeak.IsAlive;
        return !s_typeWeak.IsAlive;
    }
}
