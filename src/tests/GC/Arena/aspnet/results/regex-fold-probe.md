# Regex inside a scope: string APIs fold, span APIs reset (merged build)

Build `3d91900425e` (Release, Linux x64, the acceptance Core_Root), `DOTNET_GCArenaScopes=1`,
15 December 2026. Compiled with `csc` against the Release root's references, as `acceptance.sh`
compiles the arena tests, plus `-analyzer:` the build's
`microsoft.netcore.app.ref/analyzers/dotnet/cs/System.Text.RegularExpressions.Generator.dll` for the
`[GeneratedRegex]` bodies. Each body runs in its own `corerun` process (argument = body name), under
`DOTNET_gcServer=0` and `=1`: 2,000 warm-up iterations, then 4,000 measured iterations in a scope
each. Counters: 42 = closes that folded because an escape was recorded, 47 = closes the close check
folded, 8 = regions folded by a collection.

Why: `Regex`'s `string` overloads store the input into the cached runner (`Regex.cs:578`,
`runner.runtext = input`) and clear it before returning; an escape record is never withdrawn, so
the scope folds. The span overloads do not store the input. Source generation does not change this:
the generated regex runs through the same `Regex` methods.

## Output (identical under workstation and server GC)

```
control         opened=4000 escapedAtClose(42)=0 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=0.000
regex-instance  opened=12 escapedAtClose(42)=12 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=1.000
regex-static    opened=12 escapedAtClose(42)=12 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=1.000
regex-replace   opened=12 escapedAtClose(42)=12 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=1.000
gen-match       opened=12 escapedAtClose(42)=12 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=1.000
gen-ismatch-string opened=12 escapedAtClose(42)=12 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=1.000
gen-ismatch-span opened=4000 escapedAtClose(42)=0 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=0.000
gen-enumerate-span opened=4000 escapedAtClose(42)=0 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=0.000
gen-count-span  opened=4000 escapedAtClose(42)=0 checkFolds(47)=0 foldedAtGc(8)=0 foldShare=0.000
```

The string-API bodies open only 12 of 4,000 scopes because the wrong-hint rule makes the thread's
enters inert after its scopes keep folding. See "Library code that parks the caller's objects" in
`docs/design/features/arena-scopes.md`.

## Source

```csharp
using System;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class Program
{
    const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Static;
    static readonly Func<bool> Enter = (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", F)!.CreateDelegate(typeof(Func<bool>));
    static readonly Action Exit = (Action)typeof(GC).GetMethod("_ExitArenaScope", F)!.CreateDelegate(typeof(Action));
    static readonly Func<int, long> C = (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", F)!.CreateDelegate(typeof(Func<int, long>));
    static readonly Regex Cached = new Regex(@"(\d+)-(\w+)", RegexOptions.Compiled);
    static long sink;
    [GeneratedRegex(@"(\d+)-(\w+)")] private static partial Regex Gen();
    [GeneratedRegex(@"\d+-abc")] private static partial Regex GenIs();

    static string Input(int i) { var sb = new StringBuilder(); for (int k = 0; k < 20; k++) sb.Append(i + k).Append("-abc "); return sb.ToString(); }

    static void Body(string kind, int i)
    {
        string s = Input(i);
        switch (kind)
        {
            case "control": sink += s.ToUpperInvariant().Length; break;
            case "regex-instance": { var m = Cached.Match(s); sink += m.Success ? m.Groups[1].Length : 0; break; }
            case "regex-static": sink += Regex.IsMatch(s, @"\d+-abc") ? 1 : 0; break;
            case "regex-replace": sink += Regex.Replace(s, @"\d+", "#").Length; break;
            case "gen-match": { var m = Gen().Match(s); sink += m.Success ? m.Groups[1].Length : 0; break; }
            case "gen-ismatch-string": sink += GenIs().IsMatch(s) ? 1 : 0; break;
            case "gen-ismatch-span": sink += GenIs().IsMatch(s.AsSpan()) ? 1 : 0; break;
            case "gen-enumerate-span": foreach (var vm in Gen().EnumerateMatches(s.AsSpan())) sink += vm.Length; break;
            case "gen-count-span": sink += Gen().Count(s.AsSpan()); break;
        }
    }

    static int Main(string[] args)
    {
        const int N = 4000;
        foreach (var kind in args.Length > 0 ? args : new[] { "control", "regex-instance", "regex-static", "regex-replace" })
        {
            for (int i = 0; i < 2000; i++) { if (Enter()) { Body(kind, i); Exit(); } else Body(kind, i); } // warm up (tiering)
            long o0 = C(1), e0 = C(42), k0 = C(47), g0 = C(8);
            int opened = 0;
            for (int i = 0; i < N; i++) { if (Enter()) { opened++; Body(kind, i); Exit(); } else Body(kind, i); }
            long esc = C(42) - e0, chk = C(47) - k0, gcf = C(8) - g0;
            Console.WriteLine($"{kind,-15} opened={opened} escapedAtClose(42)={esc} checkFolds(47)={chk} foldedAtGc(8)={gcf} foldShare={(double)(esc + chk) / Math.Max(1, opened):F3}");
        }
        GC.KeepAlive(sink);
        return 100;
    }
}
```
