// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope test of Regex (experimental GC prototype).
//
// Inside an open reuse-mode arena scope (GC._InArenaScope) Regex creates its
// runner fresh and does not put it back in its cache, so the input and the
// Match a runner holds while it runs stay scope-local and the scope can be
// reset at close (DOTNET_GCArenaSafeReset=1). Outside a scope nothing changes.
//
// Sub-tests:
//   results: IsMatch, Match, Matches, Replace, Split, Count and EnumerateMatches
//     give identical results inside and outside scopes over 10,000 varied
//     inputs, for the interpreter, Compiled and NonBacktracking, instance and
//     static methods (digests per input, computed outside, inside, outside).
//   threads: one Regex per engine used from 8 threads at once, half of them
//     inside scopes and half outside.
//   kept: a Match kept in a local past the scope's close makes that scope fold
//     (safe reset only), and its values stay correct across GCs and later scopes.
//   reset: scopes that only match (IsMatch, Match, Count, EnumerateMatches) on a
//     cached Regex are reset, not folded (safe reset only).
// Then counters 52 (oracle misses) and 53 (safe reset misses) must be 0.
//
// Without arena scopes (no DOTNET_GCArenaUnsafeNoBarrier=1) every enter is
// inert and the results/threads sub-tests still compare results; the
// counter checks need DOTNET_GCArenaSafeReset=1 and are skipped otherwise.
//
// Scope bodies follow the rules of ArenaReuse.cs: [MethodImpl(NoInlining)],
// return only primitives (or store them into outside arrays), and are called
// from a frame that holds no reference from the scope (except "kept").

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<nuint, bool> s_enterSized =
        (Func<nuint, bool>)typeof(GC).GetMethod("_EnterArenaScopeSized", Flags)!.CreateDelegate(typeof(Func<nuint, bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));
    private static readonly Func<bool> s_inScope =
        (Func<bool>)typeof(GC).GetMethod("_InArenaScope", Flags)?.CreateDelegate(typeof(Func<bool>));

    private const int OpenOnContext = 0;
    private const int ScopesClosed = 2;
    private const int RegionsResetAtClose = 32;
    private const int EscapedCloses = 42;
    private const int CheckFolds = 47;
    private const int CheckMisses = 52;
    private const int SafeMisses = 53;

    private const nuint Hint = 64 * 1024;
    private const int Inputs = 10000;

    private static readonly string[] s_patterns =
    {
        @"(\w+)@(\w+)\.com",
        @"\d{2,4}-\d{2}",
        @"ab+c|x[yz]*",
        @"\b[A-Z][a-z]+\b",
        @"(a|b)*c",
        @"x*",
        @"(?<word>[a-z]{3})\s(?<num>\d+)",
        @"[^aeiou\s]{2,}",
    };

    private static readonly RegexOptions[] s_engines =
    {
        RegexOptions.None,
        RegexOptions.Compiled,
        RegexOptions.NonBacktracking,
    };

    private static readonly string[] s_engineNames = { "interpreter", "compiled", "nonbacktracking" };

    private static string s_test = "";
    private static bool s_active;
    private static bool s_safe;
    private static string[] s_inputs;
    private static Regex[][] s_regexes; // [engine][pattern]

    private static long C(int id) => s_getCounter(id);

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new TestFailure(what);
        }
    }

    private static int Main(string[] args)
    {
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[++i];
            }
            else
            {
                Console.WriteLine("FAIL: args: unknown argument " + args[i]);
                return 1;
            }
        }

        s_active =
            Environment.GetEnvironmentVariable("DOTNET_GCArenaUnsafeNoBarrier") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaForceGen0") != "1" &&
            !GCSettings.IsServerGC;
        s_safe = s_active &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1" &&
            Environment.GetEnvironmentVariable("DOTNET_GCArenaSafeReset") == "1";

        (string Name, Action Body)[] tests =
        {
            ("query", TestQuery),
            ("results", TestResults),
            ("threads", TestThreads),
            ("kept", TestKept),
            ("reset", TestReset),
        };

        int run = 0;
        try
        {
            s_test = "setup";
            Check(s_inScope != null, "GC._InArenaScope is missing (old System.Private.CoreLib)");
            Setup();

            foreach ((string name, Action body) in tests)
            {
                if ((only != null) && (name != only))
                {
                    continue;
                }

                s_test = name;
                Check(C(OpenOnContext) == 0, "a scope was open before the test started");
                body();
                Check(C(OpenOnContext) == 0, "a scope was left open by the test");
                run++;
            }

            s_test = "args";
            Check(run > 0, "no test named " + only);
            if (s_safe)
            {
                s_test = "misses";
                Check(C(CheckMisses) == 0, $"counter 52 (oracle misses) is {C(CheckMisses)}");
                Check(C(SafeMisses) == 0, $"counter 53 (safe reset misses) is {C(SafeMisses)}");
            }
        }
        catch (TestFailure failure)
        {
            Console.WriteLine("FAIL: " + s_test + ": " + failure.Message);
            return 1;
        }

        Console.WriteLine($"PASS active={s_active} safe={s_safe} tests={run} closes={C(ScopesClosed)} resets={C(RegionsResetAtClose)} " +
            $"escapedCloses={C(EscapedCloses)} checkFolds={C(CheckFolds)} c52={C(CheckMisses)} c53={C(SafeMisses)}");
        return 100;
    }

    // ---------------------------------------------------------------------
    // Inputs and regexes, all built outside any scope.

    private static void Setup()
    {
        const string alphabet = "abcxyzABCDEFqrstuvw0123456789@.-_ \t";
        string[] words = { "alice", "bob", "carol", "dave", "Erin", "Frank", "example", "test", "mail", "xyz", "abbbc", "abc" };
        var rng = new Random(12345);
        s_inputs = new string[Inputs];
        var sb = new StringBuilder();
        for (int i = 0; i < Inputs; i++)
        {
            sb.Clear();
            int pieces = rng.Next(0, 12);
            for (int p = 0; p < pieces; p++)
            {
                switch (rng.Next(6))
                {
                    case 0:
                        sb.Append(words[rng.Next(words.Length)]).Append('@').Append(words[rng.Next(words.Length)]).Append(".com");
                        break;
                    case 1:
                        sb.Append(rng.Next(0, 100000)).Append('-').Append(rng.Next(0, 1000));
                        break;
                    case 2:
                        sb.Append(words[rng.Next(words.Length)]);
                        break;
                    default:
                        int n = rng.Next(1, 8);
                        for (int k = 0; k < n; k++)
                        {
                            sb.Append(alphabet[rng.Next(alphabet.Length)]);
                        }
                        break;
                }
                sb.Append(rng.Next(3) == 0 ? ' ' : (rng.Next(2) == 0 ? ";" : ""));
            }
            s_inputs[i] = sb.ToString();
        }

        s_regexes = new Regex[s_engines.Length][];
        for (int e = 0; e < s_engines.Length; e++)
        {
            s_regexes[e] = new Regex[s_patterns.Length];
            for (int p = 0; p < s_patterns.Length; p++)
            {
                s_regexes[e][p] = new Regex(s_patterns[p], s_engines[e]);
            }
        }
    }

    // ---------------------------------------------------------------------
    // Digests of every operation over one input (only primitives escape).

    private const ulong FnvOffset = 14695981039346656037ul;
    private const ulong FnvPrime = 1099511628211ul;

    private static ulong Mix(ulong h, long v)
    {
        h ^= (ulong)v;
        h *= FnvPrime;
        return h;
    }

    private static ulong Mix(ulong h, string s)
    {
        if (s == null)
        {
            return Mix(h, -7);
        }
        h = Mix(h, s.Length);
        foreach (char c in s)
        {
            h = Mix(h, c);
        }
        return h;
    }

    private static ulong MixMatch(ulong h, Match m)
    {
        h = Mix(h, m.Success ? 1 : 0);
        h = Mix(h, m.Index);
        h = Mix(h, m.Length);
        h = Mix(h, m.Value);
        GroupCollection groups = m.Groups;
        h = Mix(h, groups.Count);
        for (int g = 0; g < groups.Count; g++)
        {
            Group group = groups[g];
            h = Mix(h, group.Success ? 1 : 0);
            h = Mix(h, group.Index);
            h = Mix(h, group.Length);
            h = Mix(h, group.Name);
            h = Mix(h, group.Captures.Count);
        }
        return h;
    }

    // Every operation, instance (isStatic false) or static (Regex's own cache).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Digest(Regex r, string pattern, RegexOptions options, bool isStatic, string input)
    {
        ulong h = FnvOffset;

        h = Mix(h, (isStatic ? Regex.IsMatch(input, pattern, options) : r.IsMatch(input)) ? 1 : 0);
        h = Mix(h, (isStatic ? Regex.IsMatch(input.AsSpan(), pattern, options) : r.IsMatch(input.AsSpan())) ? 1 : 0);

        Match m = isStatic ? Regex.Match(input, pattern, options) : r.Match(input);
        int chain = 0;
        while (m.Success && chain < 64)
        {
            h = MixMatch(h, m);
            m = m.NextMatch();
            chain++;
        }
        h = MixMatch(h, m);

        MatchCollection all = isStatic ? Regex.Matches(input, pattern, options) : r.Matches(input);
        h = Mix(h, all.Count);
        foreach (Match each in all)
        {
            h = MixMatch(h, each);
        }

        h = Mix(h, isStatic ? Regex.Replace(input, pattern, "[$0]", options) : r.Replace(input, "[$0]"));
        h = Mix(h, isStatic
            ? Regex.Replace(input, pattern, static x => x.Length.ToString(), options)
            : r.Replace(input, static x => x.Index + ":" + x.Value));

        string[] parts = isStatic ? Regex.Split(input, pattern, options) : r.Split(input);
        h = Mix(h, parts.Length);
        foreach (string part in parts)
        {
            h = Mix(h, part);
        }

        h = Mix(h, isStatic ? Regex.Count(input, pattern, options) : r.Count(input));
        h = Mix(h, isStatic ? Regex.Count(input.AsSpan(), pattern, options) : r.Count(input.AsSpan()));

        foreach (ValueMatch vm in isStatic ? Regex.EnumerateMatches(input, pattern, options) : r.EnumerateMatches(input))
        {
            h = Mix(h, vm.Index);
            h = Mix(h, vm.Length);
        }

        return h;
    }

    // One scope around one digest; stores the digest (a primitive) into an outside array.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ScopedDigest(int engine, int pattern, bool isStatic, string input, ulong[] into, int index)
    {
        bool entered = s_enterSized(Hint);
        try
        {
            if (s_safe)
            {
                Check(entered && s_inScope(), "enter did not open a reuse-mode scope");
            }
            into[index] = Digest(s_regexes[engine][pattern], s_patterns[pattern], s_engines[engine], isStatic, input);
        }
        finally
        {
            if (entered)
            {
                s_exit();
            }
        }
        if (s_inScope())
        {
            throw new TestFailure("_InArenaScope is true after the scope closed");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PlainDigest(int engine, int pattern, bool isStatic, string input, ulong[] into, int index)
    {
        into[index] = Digest(s_regexes[engine][pattern], s_patterns[pattern], s_engines[engine], isStatic, input);
    }

    private static ulong[] DigestAll(int engine, bool isStatic, bool scoped)
    {
        var digests = new ulong[Inputs];
        for (int i = 0; i < Inputs; i++)
        {
            int pattern = i % s_patterns.Length;
            if (scoped)
            {
                ScopedDigest(engine, pattern, isStatic, s_inputs[i], digests, i);
            }
            else
            {
                PlainDigest(engine, pattern, isStatic, s_inputs[i], digests, i);
            }
        }
        return digests;
    }

    private static ulong[][] s_reference; // [engine * 2 + static]

    // ---------------------------------------------------------------------

    private static void TestQuery()
    {
        Check(!s_inScope(), "_InArenaScope is true outside any scope");
        bool entered = s_enterSized(Hint);
        bool inside = s_inScope();
        bool nested = false;
        bool insideNested = false;
        if (entered)
        {
            nested = s_enterSized(Hint);
            insideNested = s_inScope();
            s_exit();
        }
        bool after = s_inScope();
        // Reuse mode (GCArenaReuseAtClose) decides whether an open scope counts.
        bool reuse = s_active && Environment.GetEnvironmentVariable("DOTNET_GCArenaReuseAtClose") == "1";
        Check(!nested, "a nested enter opened a scope");
        Check(entered == s_active, $"enter returned {entered}, arena scopes active={s_active}");
        Check(inside == (entered && reuse) && insideNested == inside,
            $"entered={entered} reuse={reuse} inside={inside} insideNested={insideNested}");
        Check(!after, "_InArenaScope is true after the exit");
    }

    private static void TestResults()
    {
        s_reference = new ulong[s_engines.Length * 2][];
        for (int e = 0; e < s_engines.Length; e++)
        {
            for (int s = 0; s < 2; s++)
            {
                bool isStatic = s == 1;
                string what = s_engineNames[e] + (isStatic ? "/static" : "/instance");
                ulong[] outside = DigestAll(e, isStatic, scoped: false);
                ulong[] inside = DigestAll(e, isStatic, scoped: true);
                ulong[] outsideAgain = DigestAll(e, isStatic, scoped: false);
                for (int i = 0; i < Inputs; i++)
                {
                    Check(outside[i] == inside[i],
                        $"{what}: input {i} (pattern {s_patterns[i % s_patterns.Length]}, \"{s_inputs[i]}\"): digest {inside[i]:x} inside a scope, {outside[i]:x} outside");
                    Check(outside[i] == outsideAgain[i],
                        $"{what}: input {i}: digest {outsideAgain[i]:x} outside after the scoped pass, {outside[i]:x} before");
                }
                s_reference[e * 2 + s] = outside;
            }
        }
        Console.WriteLine($"results: {Inputs} inputs x {s_engines.Length} engines x instance/static identical inside and outside scopes");
    }

    private static void TestThreads()
    {
        if (s_reference == null)
        {
            s_reference = new ulong[s_engines.Length * 2][];
            for (int e = 0; e < s_engines.Length; e++)
            {
                s_reference[e * 2] = DigestAll(e, false, scoped: false);
            }
        }

        const int Threads = 8;
        const int PerThread = 1500;
        // One Regex per engine for the pattern under test, shared by all threads.
        for (int e = 0; e < s_engines.Length; e++)
        {
            int engine = e;
            ulong[] reference = s_reference[e * 2];
            var failures = new string[Threads];
            var barrier = new Barrier(Threads);
            var threads = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                int id = t;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        bool scoped = (id % 2) == 0;
                        var digests = new ulong[1];
                        barrier.SignalAndWait();
                        for (int k = 0; k < PerThread; k++)
                        {
                            int i = (id * 7919 + k * 13) % Inputs;
                            int pattern = i % s_patterns.Length;
                            if (scoped)
                            {
                                ScopedDigest(engine, pattern, false, s_inputs[i], digests, 0);
                            }
                            else
                            {
                                PlainDigest(engine, pattern, false, s_inputs[i], digests, 0);
                            }
                            if (digests[0] != reference[i])
                            {
                                failures[id] = $"thread {id} (scoped={scoped}) input {i}: digest {digests[0]:x}, expected {reference[i]:x}";
                                return;
                            }
                        }
                        if (C(OpenOnContext) != 0)
                        {
                            failures[id] = $"thread {id}: a scope was left open";
                        }
                    }
                    catch (Exception ex)
                    {
                        failures[id] = $"thread {id}: {ex}";
                    }
                });
                threads[t].Start();
            }
            foreach (Thread thread in threads)
            {
                thread.Join();
            }
            foreach (string failure in failures)
            {
                Check(failure == null, s_engineNames[engine] + ": " + failure);
            }
        }
        Console.WriteLine($"threads: 8 threads (4 scoped) x {PerThread} inputs x {s_engines.Length} engines agree with the reference");
    }

    // ---------------------------------------------------------------------
    // A Match kept in a local past the scope's close.

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Match MatchIn(Regex r, string input) => r.Match(input);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Churn(int bytes)
    {
        long sum = 0;
        bool entered = s_enterSized(Hint);
        try
        {
            for (int i = 0; i < bytes / 64; i++)
            {
                var a = new long[6];
                a[0] = i;
                a[5] = ~i;
                sum += a[0] + a[5];
            }
        }
        finally
        {
            if (entered)
            {
                s_exit();
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void KeptOnce(int engine, string input, string expectedValue, int expectedIndex, string expectedGroup1, string expectedGroup2)
    {
        Regex r = s_regexes[engine][0]; // (\w+)@(\w+)\.com
        long resets0 = C(RegionsResetAtClose);
        long folds0 = C(CheckFolds) + C(EscapedCloses);

        bool entered = s_enterSized(Hint);
        Match kept = MatchIn(r, input);
        if (entered)
        {
            s_exit();
        }

        long resets1 = C(RegionsResetAtClose);
        long folds1 = C(CheckFolds) + C(EscapedCloses);
        if (s_safe)
        {
            Check(resets1 == resets0, $"{s_engineNames[engine]}: the scope holding a kept Match was reset (counter 32 {resets0} -> {resets1})");
            Check(folds1 > folds0, $"{s_engineNames[engine]}: the scope holding a kept Match did not fold (counters 42+47 {folds0} -> {folds1})");
        }

        // Reuse whatever the region would be, collect, and check the kept Match.
        for (int round = 0; round < 4; round++)
        {
            Churn(256 * 1024);
            GC.Collect(0);
            Check(kept.Success, $"{s_engineNames[engine]}: kept Match lost Success");
            Check(kept.Value == expectedValue, $"{s_engineNames[engine]}: kept Match value \"{kept.Value}\", expected \"{expectedValue}\"");
            Check(kept.Index == expectedIndex, $"{s_engineNames[engine]}: kept Match index {kept.Index}, expected {expectedIndex}");
            Check(kept.Groups[1].Value == expectedGroup1 && kept.Groups[2].Value == expectedGroup2,
                $"{s_engineNames[engine]}: kept Match groups \"{kept.Groups[1].Value}\" \"{kept.Groups[2].Value}\"");
        }
        GC.Collect();
        Match next = kept.NextMatch();
        Check(next.Success && next.Value == "carol@mail.com", $"{s_engineNames[engine]}: NextMatch of the kept Match is \"{next.Value}\"");
    }

    private static void TestKept()
    {
        string input = "  hello bob@example.com and carol@mail.com  ";
        for (int e = 0; e < s_engines.Length; e++)
        {
            // Warm the Regex and its cached runner outside any scope.
            Check(s_regexes[e][0].Match(input).Value == "bob@example.com", "warmup");
            for (int k = 0; k < 3; k++)
            {
                KeptOnce(e, input, "bob@example.com", 8, "bob", "example");
            }
        }
        Console.WriteLine("kept: a Match kept past the close stays correct" + (s_safe ? " and its scope folds" : ""));
    }

    // ---------------------------------------------------------------------
    // Scopes that only match on a cached Regex are reset.

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MatchOnly(Regex r, string input)
    {
        long sum = r.IsMatch(input) ? 1 : 0;
        Match m = r.Match(input);
        while (m.Success)
        {
            sum = sum * 31 + m.Index + m.Groups.Count;
            m = m.NextMatch();
        }
        sum += r.Count(input);
        foreach (ValueMatch vm in r.EnumerateMatches(input))
        {
            sum += vm.Length;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ScopedMatchOnly(Regex r, string input)
    {
        bool entered = s_enterSized(Hint);
        long sum;
        try
        {
            sum = MatchOnly(r, input);
        }
        finally
        {
            if (entered)
            {
                s_exit();
            }
        }
        return sum;
    }

    private static void TestReset()
    {
        if (!s_safe)
        {
            Console.WriteLine("reset: skipped (needs safe reset)");
            return;
        }

        const int Scopes = 600;
        for (int e = 0; e < s_engines.Length; e++)
        {
            for (int i = 0; i < 50; i++)
            {
                ScopedMatchOnly(s_regexes[e][i % s_patterns.Length], s_inputs[i]);
            }

            long closes0 = C(ScopesClosed);
            long resets0 = C(RegionsResetAtClose);
            for (int i = 0; i < Scopes; i++)
            {
                int pattern = i % s_patterns.Length;
                long expected = MatchOnly(s_regexes[e][pattern], s_inputs[i]);
                Check(ScopedMatchOnly(s_regexes[e][pattern], s_inputs[i]) == expected, $"{s_engineNames[e]}: input {i}: scoped result differs");
            }
            long closes = C(ScopesClosed) - closes0;
            long resets = C(RegionsResetAtClose) - resets0;
            Console.WriteLine($"reset: {s_engineNames[e]}: {resets} of {closes} closes reset");
            Check(closes == Scopes, $"{s_engineNames[e]}: {closes} closes, expected {Scopes}");
            Check(resets * 100 >= closes * 95, $"{s_engineNames[e]}: only {resets} of {closes} closes reset");
        }
    }
}
