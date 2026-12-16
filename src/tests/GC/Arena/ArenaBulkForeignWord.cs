// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Arena scope test (experimental GC prototype): a bulk copy out of a scope
// must not mark another thread's idle cached region as escaped.
//
// The escape scan of a bulk copy (ArenaNoteBulkCopyEscapes) reads every word
// of the copied range as a possible reference, non-reference fields of value
// types included. A word whose bits happen to fall inside an arena region is
// not necessarily a reference, and a reference to a CLEAN region that the
// copying thread can hold points into its own open scope (an idle cached
// region holds no objects, and another thread's scope is reachable only after
// a recording store marked its region). So the scan may only mark a region of
// the copying thread's open scope, whatever the source (a heap array, a stack
// local, or none). If it marks a region that another thread holds as its idle
// cached region, that thread's next enter stops the process with
//   ARENA FATAL: cached region ... at enter: its escape byte is not clean
//
// Thread A opens a scope, notes the address of one of its objects as a long
// (no reference leaves the scope), and closes it: the scope resets and its
// region becomes A's cached region. The main thread then copies, inside its
// own scope, value types whose non-reference field holds that address
// (Array.Copy of a struct array, the entry copy of Dictionary<long, string>
// growth, whose key is the address, and a store of a struct local with 16
// object fields to a heap array element, which the JIT lowers to the bulk
// write barrier helper with a stack source). Thread A then enters again. No
// collection may run between A's exit and its next enter: a collection can
// release the cached region, and the case would then prove nothing, so the
// test fails instead of passing silently.
//
// Without DOTNET_GCArenaScopes=1 the test prints SKIP and passes.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class Node
{
    public long Value;
}

internal struct Pair
{
    public object Ref;
    public long Word;
}

internal struct Big
{
    public object R0, R1, R2, R3, R4, R5, R6, R7, R8, R9, R10, R11, R12, R13, R14, R15;
    public long Word;
}

internal static class Program
{
    private static readonly Big[] s_bigs = new Big[4];
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<bool> s_enter =
        (Func<bool>)typeof(GC).GetMethod("_EnterArenaScope", Flags)!.CreateDelegate(typeof(Func<bool>));
    private static readonly Action s_exit =
        (Action)typeof(GC).GetMethod("_ExitArenaScope", Flags)!.CreateDelegate(typeof(Action));
    private static readonly Func<int, long> s_getCounter =
        (Func<int, long>)typeof(GC).GetMethod("_GetArenaCounter", Flags)!.CreateDelegate(typeof(Func<int, long>));

    private const int RegionsResetAtClose = 32;

    private static long s_address;
    private static string s_failure;

    private static readonly SemaphoreSlim s_cached = new SemaphoreSlim(0);
    private static readonly SemaphoreSlim s_copied = new SemaphoreSlim(0);
    private static readonly SemaphoreSlim s_reentered = new SemaphoreSlim(0);

    private static void Fail(string what)
    {
        s_failure ??= what;
    }

    // Thread A: allocates one object in a scope and notes its address as a long.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long NoteAddress(long value)
    {
        Node node = new Node { Value = value };
        return (long)Unsafe.As<Node, nint>(ref node);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AllocateSome(long value)
    {
        Node node = new Node { Value = value };
        return node.Value;
    }

    // The copies, inside the main thread's scope.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CopyStructs(long word)
    {
        Pair[] source = new Pair[8];
        for (int i = 0; i < source.Length; i++)
        {
            source[i].Word = word;
        }
        Pair[] destination = new Pair[8];
        Array.Copy(source, destination, source.Length);
        return destination[7].Word;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long GrowDictionary(long word)
    {
        var map = new Dictionary<long, string>();
        for (int i = 0; i < 40; i++)
        {
            map.Add(word + i * 8, null);
        }
        return map.Count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Big MakeBig(long word)
    {
        Big big = default;
        big.R0 = s_bigs;
        big.R15 = s_bigs;
        big.Word = word;
        return big;
    }

    // The struct local is copied to the heap element by the bulk write
    // barrier helper, with the stack as its source.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CopyStackStruct(long word)
    {
        Big local = MakeBig(word);
        Big[] heap = new Big[2];
        heap[1] = local;
        return heap[1].Word;
    }

    private static void ThreadA(int rounds)
    {
        AllocateSome(0);
        NoteAddress(0);
        for (int round = 0; round < rounds; round++)
        {
            long before = s_getCounter(RegionsResetAtClose);
            if (!s_enter())
            {
                Fail($"round {round}: thread A's scope did not open");
                s_cached.Release();
                return;
            }
            s_address = NoteAddress(round);
            s_exit();
            int collections = GC.CollectionCount(0);
            if (s_getCounter(RegionsResetAtClose) == before)
            {
                Fail($"round {round}: thread A's scope did not reset, so it has no cached region");
            }
            s_cached.Release();
            s_copied.Wait();
            if (GC.CollectionCount(0) != collections)
            {
                Fail($"round {round}: a collection ran between thread A's exit and its next enter, " +
                     "so its cached region may have been released before the copy");
            }

            // The cached region's check runs here.
            if (!s_enter())
            {
                Fail($"round {round}: thread A's second scope did not open");
                s_reentered.Release();
                return;
            }
            AllocateSome(round);
            s_exit();
            s_reentered.Release();
        }
    }

    private static int Main()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_GCArenaScopes") != "1")
        {
            Console.WriteLine("SKIP: needs DOTNET_GCArenaScopes=1");
            return 100;
        }

        CopyStructs(0);
        GrowDictionary(0);
        CopyStackStruct(0);
        Func<long, long>[] copies = { CopyStructs, GrowDictionary, CopyStackStruct };
        string[] names = { "struct array copy", "dictionary growth", "stack struct copy" };

        var a = new Thread(() => ThreadA(copies.Length));
        a.Start();
        for (int c = 0; c < copies.Length; c++)
        {
            s_cached.Wait();
            if (s_failure != null)
            {
                break;
            }
            long address = s_address;
            if (!s_enter())
            {
                Fail($"{names[c]}: the main thread's scope did not open");
                s_copied.Release();
                break;
            }
            copies[c](address);
            s_exit();
            s_copied.Release();
            s_reentered.Wait();
            Console.WriteLine($"{names[c]}: word {address:x} copied; thread A entered again");
        }
        a.Join();

        if (s_failure != null)
        {
            Console.WriteLine("FAIL: " + s_failure);
            return 1;
        }
        Console.WriteLine("PASS");
        return 100;
    }
}
