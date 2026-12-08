// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope prototype: red-team attacks on safe reset (U X S).
//
// Each attack opens a scope, leaves a reference to an object allocated in
// it somewhere, and closes the scope. If the scope resets (counter 32
// advances) the attack then runs churn scopes that reuse the region with
// different contents and re-reads the object. A wrong content, a crash or a
// HeapVerify failure means the attack broke safe reset.
//
// Result per attack (one line):
//   BROKEN  the scope reset and the object's contents changed: use-after-free
//   HELD    the scope folded (or did not reset) and the object is intact
//   RESETOK the scope reset and the object is still intact (no reference
//           actually survived, or the churn did not overwrite it)
//
// Usage: corerun RedTeam.dll [--only <name>] [--list]
// Exit: 100 when no attack is BROKEN, 1 otherwise.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ArenaRedTeam;

// The victim: a class with known contents. Every field is checked.
internal sealed class Victim
{
    public long A;
    public long B;
    public byte[] Data;
    public Victim Self;

    public static Victim Make(long seed)
    {
        var v = new Victim { A = seed, B = ~seed, Data = new byte[48] };
        for (int i = 0; i < v.Data.Length; i++)
        {
            v.Data[i] = (byte)(seed + i);
        }
        v.Self = v;
        return v;
    }

    public static bool Intact(object o, long seed)
    {
        if (o is not Victim v)
        {
            return false;
        }
        if (v.A != seed || v.B != ~seed || !ReferenceEquals(v.Self, v) || v.Data == null || v.Data.Length != 48)
        {
            return false;
        }
        for (int i = 0; i < 48; i++)
        {
            if (v.Data[i] != (byte)(seed + i))
            {
                return false;
            }
        }
        return true;
    }
}

// Same shape as Victim, different type: churn allocates these over the
// reset region so a stale Victim reference lands on a Filler.
internal sealed class Filler
{
    public long A;
    public long B;
    public byte[] Data;
    public Filler Self;
}

internal static partial class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    internal static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    internal static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    internal static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    internal static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    internal const int Resets = 32;
    internal const int Escaped = 42;
    internal const int EscStore = 43;
    internal const int EscHandle = 44;
    internal const int EscSync = 45;
    internal const int GcFolds = 46;
    internal const int CheckFolds = 47;
    internal const int RootFolds = 50;
    internal const int Skipped = 51;
    internal const int SiteCached = 58;

    internal const nuint Hint = 64 * 1024;

    internal static long C(int id) => s_getCounter(id);

    internal struct Snap
    {
        public long Resets, Escaped, Store, Handle, Sync, GcFolds, CheckFolds, RootFolds, Skipped, Cached;

        // Resets of the churn scopes are left out: only the attack's own
        // scopes count.
        public static Snap Now() => new Snap
        {
            Resets = C(Program.Resets) - s_churnResets,
            Escaped = C(Program.Escaped),
            Store = C(EscStore),
            Handle = C(EscHandle),
            Sync = C(EscSync),
            GcFolds = C(Program.GcFolds),
            CheckFolds = C(Program.CheckFolds),
            RootFolds = C(Program.RootFolds),
            Skipped = C(Program.Skipped),
            Cached = C(SiteCached),
        };

        public Snap Since(Snap b) => new Snap
        {
            Resets = Resets - b.Resets,
            Escaped = Escaped - b.Escaped,
            Store = Store - b.Store,
            Handle = Handle - b.Handle,
            Sync = Sync - b.Sync,
            GcFolds = GcFolds - b.GcFolds,
            CheckFolds = CheckFolds - b.CheckFolds,
            RootFolds = RootFolds - b.RootFolds,
            Skipped = Skipped - b.Skipped,
            Cached = Cached - b.Cached,
        };

        public override string ToString() =>
            $"32={Resets} 42={Escaped} 43={Store} 44={Handle} 45={Sync} 46={GcFolds} 47={CheckFolds} 50={RootFolds} 51={Skipped} 58={Cached}";
    }

    // Reuses the thread's cached region with Filler objects whose fields
    // differ from any Victim, then with byte arrays of a fixed pattern.
    private static long s_churnResets;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Churn(int scopes = 8)
    {
        long before = C(Resets);
        ChurnScopes(scopes);
        long resets = C(Resets) - before;
        s_churnResets += resets;
        if (resets == 0)
        {
            Console.WriteLine("NOTE: no churn scope reset; the region was not reused");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChurnScopes(int scopes)
    {
        for (int s = 0; s < scopes; s++)
        {
            if (!s_enterSized(Hint))
            {
                continue;
            }
            ChurnBody(s);
            s_exit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChurnBody(int s)
    {
        for (int i = 0; i < 400; i++)
        {
            var f = new Filler { A = 0x5A5A5A5A5A5A5A5A, B = 0x5A5A5A5A5A5A5A5A, Data = new byte[48] };
            f.Data.AsSpan().Fill(0x5A);
            f.Self = f;
            if ((s & 1) != 0)
            {
                var g = new byte[32 + (i % 7) * 8];
                g.AsSpan().Fill(0xC3);
            }
        }
    }

    internal sealed class Attack
    {
        public string Name;
        public string Tier;
        public string Claim;
        public Func<Outcome> Run;
    }

    internal enum Verdict { Broken, Held, ResetOk, Skip }

    internal struct Outcome
    {
        public Verdict Verdict;
        public string Detail;
        public Snap Counters;

        public static Outcome Of(Snap d, bool intactAfter, string detail = "")
        {
            Verdict v = intactAfter ? ((d.Resets > 0) ? Verdict.ResetOk : Verdict.Held) : Verdict.Broken;
            return new Outcome { Verdict = v, Counters = d, Detail = detail };
        }
    }

    private static readonly List<Attack> s_attacks = new List<Attack>();

    static partial void RegisterHandles();
    static partial void RegisterRuntime();
    static partial void RegisterStack();
    static partial void RegisterStores();
    static partial void RegisterMisc();
    static partial void RegisterAudit();

    private static void Register()
    {
        RegisterHandles();
        RegisterStores();
        RegisterRuntime();
        RegisterStack();
        RegisterMisc();
        RegisterAudit();
    }

    internal static void Add(string name, string tier, string claim, Func<Outcome> run) =>
        s_attacks.Add(new Attack { Name = name, Tier = tier, Claim = claim, Run = run });

    private static int Main(string[] args)
    {
        string only = null;
        bool list = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
            }
            else if (args[i] == "--list")
            {
                list = true;
            }
            else
            {
                Console.WriteLine("FAIL: unknown argument " + args[i]);
                return 1;
            }
        }

        Register();
        if (list)
        {
            foreach (Attack a in s_attacks)
            {
                Console.WriteLine($"{a.Name} tier={a.Tier} claim={a.Claim}");
            }
            return 100;
        }

        bool safe = Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1" && !GCSettings.IsServerGC;
        if (!safe)
        {
            Console.WriteLine("SKIP: needs U X S and workstation GC");
            return 100;
        }

        // Warm the plumbing: one empty scope and a churn pass.
        Churn(2);
        GC.Collect();

        int broken = 0, ran = 0;
        foreach (Attack a in s_attacks)
        {
            if (only != null && a.Name != only)
            {
                continue;
            }
            ran++;
            Outcome o;
            try
            {
                o = a.Run();
            }
            catch (Exception e)
            {
                o = new Outcome { Verdict = Verdict.Broken, Detail = "exception " + e.GetType().Name + ": " + e.Message };
            }
            if (o.Verdict == Verdict.Broken)
            {
                broken++;
            }
            Console.WriteLine($"{o.Verdict.ToString().ToUpperInvariant()} {a.Name} tier={a.Tier} claim={a.Claim} {o.Counters} {o.Detail}");
        }

        if (ran == 0)
        {
            Console.WriteLine("FAIL: no attack named " + only);
            return 1;
        }
        Console.WriteLine($"DONE ran={ran} broken={broken}");
        return (broken == 0) ? 100 : 1;
    }
}
