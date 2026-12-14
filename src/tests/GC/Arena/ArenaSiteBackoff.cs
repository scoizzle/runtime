// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope: the per-call-site size back-off (experimental GC prototype).
//
// The rule (vm/comutilnative.cpp, GCInterface_EnterArenaScopeFromOpen): a call site of ArenaScope.Open is
// the return address into the method that called Open. Per site, the runtime averages what each window of
// 64 scopes allocated; when the average is under GCArenaSiteBackoffBytes (32,768 in this project; the
// runtime default is off, 0) the site goes inert: its enters open nothing and do not call the GC (counter
// 100), except every 1,024th inert enter on a thread, a probe that opens a real scope (counter 101). A
// probe that allocates at least the threshold re-admits the site (counter 103). Counter 102 counts sites
// that went inert, 104 enters whose site was not found. The counters are process totals from per-thread
// shards (the hot counter writes a thread-private cache line); the probes are per thread, one per 1,024
// of its inert enters.
//
// Each site here is its own dynamic method that calls Open, allocates, and disposes the scope:
//   - small: 4 KB scopes. After one window the site is inert; of the next 4,096 enters exactly 4 are probes
//     and the rest are inert at the site;
//   - large: 100 KB scopes, 512 of them. The site never goes inert;
//   - growing: 4 KB scopes until the site is inert, then 64 KB scopes: the first probe that opens re-admits
//     the site and the enters after it open.
// The checks go by the runtime's own counts of what it did at each site (100 to 104), so an enter the GC
// itself makes inert (a background GC, the wrong-hint bound) does not make the test fail; such an enter
// is simply not a scope that allocated. Sites that hash to the same slot share it; three sites in 1,024
// slots collide rarely, and a collision fails the test with the sites named.
//
// Exits 100 when the checks passed.

using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static readonly Type s_scopeType = typeof(object).Assembly.GetType("System.Runtime.ArenaScope", throwOnError: true)!;
    private static readonly Func<int, long> s_counter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Static)!.CreateDelegate(typeof(Func<int, long>));

    // GetArenaCounter ids.
    private const int ScopesEnabled = -2;
    private const int SiteInertEnters = 100;
    private const int SiteProbes = 101;
    private const int SiteBackoffs = 102;
    private const int SiteReadmits = 103;
    private const int SiteUnknown = 104;
    // GetArenaCounter ids (not counters): the arena is armed (escape table and
    // arena write barrier installed at the first Open) and the barrier's
    // flavour is the arena one.
    private const int Armed = -14;
    private const int BarrierInstalled = -7;

    private const int Window = 64;
    private const int ProbeEvery = 1024;

    private static long C(int id) => s_counter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Sink(object o)
    {
    }

    // Allocates about bytes, in arrays of 1 KB on the heap.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Work(int bytes)
    {
        for (int left = bytes; left > 0; left -= 1024)
        {
            Sink(new byte[1000]);
        }
    }

    // A call site: bool site(int bytes) { var s = ArenaScope.Open(); bool open = s.IsActive; Work(bytes); s.Dispose(); return open; }
    private static Func<int, bool> EmitSite(string name)
    {
        var dm = new DynamicMethod(name, typeof(bool), new[] { typeof(int) }, typeof(Program).Module, skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder scope = il.DeclareLocal(s_scopeType);
        LocalBuilder open = il.DeclareLocal(typeof(bool));
        il.Emit(OpCodes.Call, s_scopeType.GetMethod("Open", Static, Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, scope);
        il.Emit(OpCodes.Ldloca, scope);
        il.Emit(OpCodes.Call, s_scopeType.GetMethod("get_IsActive", Instance)!);
        il.Emit(OpCodes.Stloc, open);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(Program).GetMethod(nameof(Work))!);
        il.Emit(OpCodes.Ldloca, scope);
        il.Emit(OpCodes.Call, s_scopeType.GetMethod("Dispose", Instance)!);
        il.Emit(OpCodes.Ldloc, open);
        il.Emit(OpCodes.Ret);
        return (Func<int, bool>)dm.CreateDelegate(typeof(Func<int, bool>));
    }

    private readonly struct Counts
    {
        public readonly long Inert, Probes, Backoffs, Readmits, Unknown;
        public Counts(bool take)
        {
            Inert = C(SiteInertEnters); Probes = C(SiteProbes); Backoffs = C(SiteBackoffs); Readmits = C(SiteReadmits); Unknown = C(SiteUnknown);
        }
        private Counts(long i, long p, long b, long r, long u) { Inert = i; Probes = p; Backoffs = b; Readmits = r; Unknown = u; }
        public Counts Since(Counts before) => new Counts(Inert - before.Inert, Probes - before.Probes, Backoffs - before.Backoffs, Readmits - before.Readmits, Unknown - before.Unknown);
        public override string ToString() => $"site-inert enters (100) {Inert}, probes (101) {Probes}, sites gone inert (102) {Backoffs}, re-admitted (103) {Readmits}, unknown (104) {Unknown}";
    }

    // Runs a site until it has gone inert (one more site in counter 102), at most `cap` enters. Returns the
    // enters it took.
    private static int UntilInert(Func<int, bool> site, int bytes, int cap, string name)
    {
        long backoffs = C(SiteBackoffs);
        for (int i = 1; i <= cap; i++)
        {
            site(bytes);
            if (C(SiteBackoffs) != backoffs)
            {
                return i;
            }
        }
        throw new TestFailure($"{name}: {cap} scopes of {bytes} bytes and the site did not go inert; {new Counts(true)}");
    }

    private static void TestSmall()
    {
        Func<int, bool> site = EmitSite("SmallSite");
        var start = new Counts(true);
        int enters = UntilInert(site, 4096, 64 * Window, "small");
        var d = new Counts(true).Since(start);
        Console.WriteLine($"  small: inert after {enters} enters of 4 KB; {d}");
        Check(d.Inert == 0 && d.Probes == 0 && d.Unknown == 0, $"small: before the site went inert: {d}");
        Check(enters >= Window, $"small: the site went inert after {enters} enters, before a window of {Window} closes");

        const int After = 4 * ProbeEvery;
        start = new Counts(true);
        int opened = 0;
        for (int i = 0; i < After; i++)
        {
            if (site(4096))
            {
                opened++;
            }
        }
        d = new Counts(true).Since(start);
        Console.WriteLine($"  small: {After} enters after: {opened} opened; {d}");
        Check(d.Probes == After / ProbeEvery, $"small: {d.Probes} probes in {After} enters at an inert site, not {After / ProbeEvery}; {d}");
        Check(d.Inert == After - d.Probes, $"small: {d.Inert} of {After} enters were inert at the site, not {After - d.Probes}; {d}");
        Check(opened <= d.Probes, $"small: {opened} scopes opened at an inert site, more than its {d.Probes} probes; {d}");
        Check(d.Readmits == 0 && d.Backoffs == 0 && d.Unknown == 0, $"small: the site changed state; {d}");
    }

    private static void TestLarge()
    {
        Func<int, bool> site = EmitSite("LargeSite");
        var start = new Counts(true);
        int opened = 0;
        const int Scopes = 8 * Window;
        for (int i = 0; i < Scopes; i++)
        {
            if (site(100 * 1024))
            {
                opened++;
            }
        }
        var d = new Counts(true).Since(start);
        Console.WriteLine($"  large: {Scopes} enters of 100 KB: {opened} opened; {d}");
        Check(d.Inert == 0 && d.Probes == 0 && d.Backoffs == 0 && d.Unknown == 0, $"large: a site of 100 KB scopes was backed off; {d}");
        Check(opened > Scopes / 2, $"large: only {opened} of {Scopes} enters opened");
    }

    private static void TestGrowing()
    {
        Func<int, bool> site = EmitSite("GrowingSite");
        int enters = UntilInert(site, 4096, 64 * Window, "growing");
        // The work grows: the first probe that opens allocates 64 KB and re-admits the site.
        var start = new Counts(true);
        int i = 0;
        for (; (i < 8 * ProbeEvery) && (C(SiteReadmits) == start.Readmits); i++)
        {
            site(64 * 1024);
        }
        var d = new Counts(true).Since(start);
        Console.WriteLine($"  growing: inert after {enters} enters of 4 KB; re-admitted after {i} enters of 64 KB; {d}");
        Check(d.Readmits == 1, $"growing: {8 * ProbeEvery} enters of 64 KB at the inert site and it was not re-admitted; {d}");
        Check(i <= 8 * ProbeEvery && d.Probes >= 1, $"growing: re-admitted without a probe; {d}");

        start = new Counts(true);
        int opened = 0;
        const int After = 2 * Window;
        for (int k = 0; k < After; k++)
        {
            if (site(64 * 1024))
            {
                opened++;
            }
        }
        d = new Counts(true).Since(start);
        Console.WriteLine($"  growing: {After} enters of 64 KB after: {opened} opened; {d}");
        Check(d.Inert == 0 && d.Backoffs == 0, $"growing: the re-admitted site was backed off again; {d}");
        Check(opened > After / 2, $"growing: only {opened} of {After} enters opened after the re-admission");
    }

    private static int Main(string[] args)
    {
        if (C(ScopesEnabled) == 0)
        {
            Console.WriteLine("PASS (scopes inert: nothing to check)");
            return 100;
        }
        // Zero-cost gating: nothing is armed until the first Open.
        Check(C(Armed) == 0 && C(BarrierInstalled) == 0, $"armed ({C(Armed)}) or the arena barrier installed ({C(BarrierInstalled)}) before the first Open");
        string only = (args.Length == 2 && args[0] == "--only") ? args[1] : null;
        (string Name, Action Body)[] tests = { ("small", TestSmall), ("large", TestLarge), ("growing", TestGrowing) };
        string current = "";
        try
        {
            foreach ((string name, Action body) in tests)
            {
                if (only != null && only != name)
                {
                    continue;
                }
                current = name;
                body();
            }
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + current + ": " + failure.Message);
            return 1;
        }
        Check(C(Armed) == 1 && C(BarrierInstalled) == 1, $"the first Open did not arm the arena (armed {C(Armed)}, barrier {C(BarrierInstalled)})");
        Console.WriteLine("PASS");
        return 100;
    }
}
