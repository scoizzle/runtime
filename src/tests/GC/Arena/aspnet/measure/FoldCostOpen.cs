// FoldCostM4 (the scratch benchmark of measurement 4, artifacts/arena/m4/FoldCostM4.cs) with two additions
// for the final campaign; the loop body and every other mode are unchanged:
//   --mix reset-open   the reset loop through the shipped API: System.Runtime.ArenaScope.Open() and
//                      Dispose() (two dynamic methods, one delegate call each, as the raw calls are)
//   bgcSeen, lastBgcIndex in the RESULT line: background GCs seen by the main thread's 50 ms poll of
//                      GC.GetGCMemoryInfo(GCKind.Background) (a lower bound), and the last one's index
// Built by final.py prepare into artifacts/arena/final/FoldCostOpen.dll.
//
// Where the time of an arena fold goes, and the break-even.
//
// Workers run ArenaFoldPressure's loop, timed per part with Stopwatch timestamps taken back to back, so
// the parts add up to each worker's wall time:
//   enter-open / enter-inert   the enter call, split by whether it opened a scope
//   body                       the folding scope's work (garbage, the kept object, its store)
//   exit                       the exit call of the folding scope
//   controls                   the control scopes (enter, work, exit) of --mix alt
//   other                      everything else in the iteration (checks, ordinary allocation)
// Modes (--mix):
//   all        every scope folds (ArenaFoldPressure --mix all)
//   alt        one folding scope and --controls resetting scopes per iteration (ArenaFoldPressure --mix alt)
//   reset      --bytes of small arrays in a scope that resets, nothing kept (break-even)
//   fold       the same bytes in a scope that keeps one small object in an older array: it folds (break-even)
//   plain-reset, plain-fold   the same work with no enter or exit call at all (break-even baselines)
//   reset-open                reset, with ArenaScope.Open() and Dispose() in place of the raw enter and exit
// Output: one RESULT line (per-worker means in ms, counts, GC counts and pause time, arena counters).
// Args: --mix M --threads N --iters N (per worker) --seconds cap --controls C --bytes S
using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed class Kept
{
    public long Value;
    public int[] Data;
    public static Kept Make(long value)
    {
        var k = new Kept { Value = value, Data = new int[16] };
        for (int i = 0; i < k.Data.Length; i++) k.Data[i] = (int)(value * 31 + i);
        return k;
    }
}

internal sealed class Junk
{
    public Junk Next;
    public long Value;
    public byte[] Payload;
}

internal static class Program
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Func<bool> s_enter =
        (Func<bool>?)typeof(GC).GetMethod("_EnterArenaScope", Flags)?.CreateDelegate(typeof(Func<bool>)) ?? (() => false); // m4: tolerate a runtime without the API
    private static readonly Action s_exit =
        (Action?)typeof(GC).GetMethod("_ExitArenaScope", Flags)?.CreateDelegate(typeof(Action)) ?? (() => { });
    private static readonly Func<int, long> s_counter =
        (Func<int, long>?)typeof(GC).GetMethod("_GetArenaCounter", Flags)?.CreateDelegate(typeof(Func<int, long>)) ?? (_ => 0L);

    // The shipped API (an internal struct of CoreLib holding one ulong token): Open returns the token of
    // ArenaScope.Open(), Dispose rebuilds the struct from the token and calls ArenaScope.Dispose().
    private static Func<ulong> s_open = () => 0UL;
    private static Action<ulong> s_dispose = _ => { };

    private static bool BindScope()
    {
        Type t = typeof(object).Assembly.GetType("System.Runtime.ArenaScope");
        MethodInfo open = t?.GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
        MethodInfo dispose = t?.GetMethod("Dispose", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        FieldInfo token = t?.GetField("_token", BindingFlags.NonPublic | BindingFlags.Instance);
        if (open == null || dispose == null || token == null || token.FieldType != typeof(ulong))
        {
            return false;
        }
        var o = new DynamicMethod("ArenaScopeOpen", typeof(ulong), Type.EmptyTypes, typeof(Program).Module, skipVisibility: true);
        ILGenerator il = o.GetILGenerator();
        il.DeclareLocal(t);
        il.Emit(OpCodes.Call, open);
        il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Ldloca_S, (byte)0);
        il.Emit(OpCodes.Ldfld, token);
        il.Emit(OpCodes.Ret);
        var d = new DynamicMethod("ArenaScopeDispose", typeof(void), new[] { typeof(ulong) }, typeof(Program).Module, skipVisibility: true);
        il = d.GetILGenerator();
        il.DeclareLocal(t);
        il.Emit(OpCodes.Ldloca_S, (byte)0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stfld, token);
        il.Emit(OpCodes.Ldloca_S, (byte)0);
        il.Emit(OpCodes.Call, dispose);
        il.Emit(OpCodes.Ret);
        s_open = (Func<ulong>)o.CreateDelegate(typeof(Func<ulong>));
        s_dispose = (Action<ulong>)d.CreateDelegate(typeof(Action<ulong>));
        return true;
    }

    private enum Part { EnterOpen, EnterInert, Body, Exit, Controls, Other, Count }
    private static long[][] s_ticks;
    private static long[][] s_counts;
    private static long[] s_wall;
    private static long[] s_iters;
    private static Kept[][] s_live;
    private static string s_mix = "all";
    private static int s_controls = 2;
    private static int s_bytes = 1024;
    // --outside N: one ordinary allocation of N bytes (a byte array) after each scope, outside it.
    private static int s_outside;
    private static long s_sink;
    private static Kept[] s_pool;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(object o)
    {
    }

    private static Junk Garbage(Random rng, long seed)
    {
        Junk head = null;
        int count = 1 + rng.Next(4);
        for (int i = 0; i < count; i++)
        {
            head = new Junk { Next = head, Value = seed + i, Payload = new byte[16 + rng.Next(48)] };
        }
        return head;
    }

    // About 'bytes' of small arrays (64 bytes of data each, about 88 with the header), all dropped.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Churn(int bytes)
    {
        long sum = 0;
        for (int b = 0; b < bytes; b += 88)
        {
            byte[] a = new byte[64];
            a[b & 63] = 1;
            Touch(a);
            sum += a.Length;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ControlBody(Random rng, long value)
    {
        Junk j = Garbage(rng, value);
        Touch(j);
        return j.Value;
    }

    private static void Worker(int id, int iters, long deadline)
    {
        var rng = new Random(7100 + id);
        Kept[] slice = s_live[id];
        long[] t = s_ticks[id];
        long[] n = s_counts[id];
        bool scopes = !s_mix.StartsWith("plain", StringComparison.Ordinal) && (s_mix != "stores");
        bool viaScope = s_mix == "reset-open";
        long start = Stopwatch.GetTimestamp();
        int i = 0;
        for (; i < iters; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            if (((i & 63) == 0) && (t0 > deadline))
            {
                break;
            }
            int slot = rng.Next(slice.Length);
            long value = ((long)id << 40) + i;
            long t1 = Stopwatch.GetTimestamp();
            t[(int)Part.Other] += t1 - t0;

            ulong token = 0;
            bool entered;
            if (viaScope)
            {
                token = s_open();
                entered = token != 0;
            }
            else
            {
                entered = scopes && s_enter();
            }
            long t2 = Stopwatch.GetTimestamp();
            if (scopes)
            {
                Part p = entered ? Part.EnterOpen : Part.EnterInert;
                t[(int)p] += t2 - t1;
                n[(int)p]++;
            }

            switch (s_mix)
            {
                case "all":
                case "alt":
                {
                    Junk junk = Garbage(rng, value);
                    Kept kept = Kept.Make(value);
                    slice[slot] = kept;
                    s_sink += junk.Value;
                    break;
                }
                case "reset":
                case "reset-open":
                case "plain-reset":
                    s_sink += Churn(s_bytes);
                    break;
                case "fold":
                case "plain-fold":
                    s_sink += Churn(s_bytes);
                    slice[slot] = new Kept { Value = value };
                    break;
                case "stores":
                {
                    // 16 reference stores into an older array: one young object,
                    // 15 from an old pool (no scope is ever opened in this mode).
                    Kept fresh = new Kept { Value = value };
                    for (int k = 0; k < 16; k++)
                    {
                        slice[(slot + k) & (2048 - 1)] = (k == 0) ? fresh : s_pool[(slot + k) & 63];
                    }
                    break;
                }
            }
            long t3 = Stopwatch.GetTimestamp();
            t[(int)Part.Body] += t3 - t2;
            n[(int)Part.Body]++;

            if (viaScope)
            {
                s_dispose(token); // as the using statement: always, and a zero token does nothing
            }
            else if (entered)
            {
                s_exit();
            }
            long t4 = Stopwatch.GetTimestamp();
            if (scopes)
            {
                t[(int)Part.Exit] += t4 - t3;
                n[(int)Part.Exit]++;
            }
            if (s_outside > 0)
            {
                Touch(new byte[s_outside]);
            }

            if (s_mix == "alt")
            {
                for (int k = 0; k < s_controls; k++)
                {
                    bool e = s_enter();
                    s_sink += ControlBody(rng, value + k);
                    if (e)
                    {
                        s_exit();
                    }
                }
            }
            long t5 = Stopwatch.GetTimestamp();
            t[(int)Part.Controls] += t5 - t4;

            if ((i & 7) == 0)
            {
                GC.KeepAlive(new byte[64 + rng.Next(512)]);
            }
            t[(int)Part.Other] += Stopwatch.GetTimestamp() - t5;
        }
        s_wall[id] = Stopwatch.GetTimestamp() - start;
        s_iters[id] = i;
    }

    private static int Main(string[] args)
    {
        int threads = 16, iters = 30000, seconds = 20;
        for (int a = 0; a < args.Length; a++)
        {
            switch (args[a])
            {
                case "--mix": s_mix = args[++a]; break;
                case "--threads": threads = int.Parse(args[++a], CultureInfo.InvariantCulture); break;
                case "--iters": iters = int.Parse(args[++a], CultureInfo.InvariantCulture); break;
                case "--seconds": seconds = int.Parse(args[++a], CultureInfo.InvariantCulture); break;
                case "--controls": s_controls = int.Parse(args[++a], CultureInfo.InvariantCulture); break;
                case "--bytes": s_bytes = int.Parse(args[++a], CultureInfo.InvariantCulture); break;
                case "--outside": s_outside = int.Parse(args[++a], CultureInfo.InvariantCulture); break;
                default: Console.WriteLine("bad argument " + args[a]); return 1;
            }
        }
        // Warm the bodies outside the measurement.
        var warm = new Random(1);
        Churn(256); ControlBody(warm, 1); Garbage(warm, 1); Kept.Make(1);
        bool active;
        if (s_mix == "reset-open")
        {
            if (!BindScope()) { Console.WriteLine("System.Runtime.ArenaScope not found"); return 2; }
            ulong probe = s_open();
            s_dispose(probe);
            active = probe != 0;
        }
        else
        {
            active = s_enter();
            if (active) s_exit();
        }

        s_ticks = new long[threads][];
        s_counts = new long[threads][];
        s_wall = new long[threads];
        s_iters = new long[threads];
        s_live = new Kept[threads][];
        for (int k = 0; k < threads; k++)
        {
            s_ticks[k] = new long[(int)Part.Count];
            s_counts[k] = new long[(int)Part.Count];
            s_live[k] = new Kept[2048];
        }
        s_pool = new Kept[64];
        for (int k = 0; k < s_pool.Length; k++) s_pool[k] = new Kept { Value = k };
        GC.Collect();
        GC.Collect();
        int[] ids = { 1, 2, 6, 8, 14, 32, 74, 79, 80, 81 };
        long[] c0 = Array.ConvertAll(ids, id => s_counter(id));
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        TimeSpan pause0 = GC.GetTotalPauseDuration();
        long deadline = Stopwatch.GetTimestamp() + (long)seconds * Stopwatch.Frequency;
        var sw = Stopwatch.StartNew();
        var workers = new Thread[threads];
        for (int k = 0; k < threads; k++)
        {
            int id = k;
            workers[k] = new Thread(() => Worker(id, iters, deadline));
            workers[k].Start();
        }
        long peakCommitted = 0;
        long bgcLast = GC.GetGCMemoryInfo(GCKind.Background).Index, bgcSeen = 0;
        foreach (Thread w in workers)
        {
            while (!w.Join(50))
            {
                peakCommitted = Math.Max(peakCommitted, GC.GetGCMemoryInfo().TotalCommittedBytes);
                long bgc = GC.GetGCMemoryInfo(GCKind.Background).Index;
                if (bgc != bgcLast) { bgcSeen++; bgcLast = bgc; }
            }
        }
        long elapsed = sw.ElapsedMilliseconds;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        peakCommitted = Math.Max(peakCommitted, GC.GetGCMemoryInfo().TotalCommittedBytes);
        long hwm = -1;
        foreach (string line in System.IO.File.ReadAllLines("/proc/self/status"))
        {
            if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
            {
                hwm = long.Parse(line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
            }
        }
        double pauseMs = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;

        double ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        double Mean(Func<int, double> f) { double s = 0; for (int k = 0; k < threads; k++) s += f(k); return s / threads; }
        string parts = "";
        for (int p = 0; p < (int)Part.Count; p++)
        {
            int pp = p;
            parts += string.Format(CultureInfo.InvariantCulture, " {0}={1:F1}ms/{2:F0}", ((Part)p).ToString(), Mean(k => ms(s_ticks[k][pp])), Mean(k => s_counts[k][pp]));
        }
        double wall = Mean(k => ms(s_wall[k]));
        double sumParts = 0;
        for (int p = 0; p < (int)Part.Count; p++) { int pp = p; sumParts += Mean(k => ms(s_ticks[k][pp])); }
        long total = 0; foreach (long x in s_iters) total += x;
        string ctr = "";
        for (int k = 0; k < ids.Length; k++) ctr += $" c{ids[k]}={s_counter(ids[k]) - c0[k]}";
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "RESULT mix={0} controls={1} bytes={2} threads={3} server={4} active={5} iters={6} elapsedMs={7} wallPerWorkerMs={8:F1} sumOfPartsMs={9:F1}{10} gcs={11}/{12}/{13} gcPauseMs={14:F1}{15} peakCommittedMB={16} peakResidentMB={17} bgcSeen={18} lastBgcIndex={19}",
            s_mix, s_controls, s_bytes, threads, System.Runtime.GCSettings.IsServerGC ? 1 : 0, active ? 1 : 0, total, elapsed, wall, sumParts, parts,
            GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2, pauseMs, ctr, peakCommitted >> 20, hwm, bgcSeen, GC.GetGCMemoryInfo(GCKind.Background).Index));
        GC.KeepAlive(s_live);
        return 100;
    }
}
