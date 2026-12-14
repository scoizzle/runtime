// HTTP/1.1 keep-alive load generator: closed loop by default, open loop with --rate.
// Usage: Client --url http://127.0.0.1:5077 --path /json --conc 8 --warmup 10 --duration 20 --out run.json
//        [--count N: measure N requests instead of a duration] [--body N: POST N bytes instead of GET]
//        [--body-file F: POST the bytes of F instead of GET]
//        [--rate R: open loop at R requests per second; --conc is then the largest number of connections]
// Closed loop: --conc workers, each sends its next request when the previous one is answered; the latency
//   is the time from the send to the answer.
// Open loop (--rate): request i is due at start + i / R whatever the server does. One thread per connection
//   waits on an absolute CLOCK_MONOTONIC time for its request's due time, then sends it synchronously. The
//   latency is measured from the DUE time, so the time a request waits behind a slow one (its connection,
//   the socket, the server) is counted: no coordinated omission. A request that is due while --conc
//   connections are busy waits for one, and that wait is in its latency. --conc is thus both the connection
//   cap and the concurrency cap. sendLag* is the time from the due time to the send (the client's own
//   wake-up lateness: large values mean the client, not the server, was the limit).
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Text.Json;
using System.Text.Json.Nodes;

var opts = new Dictionary<string, string>();
for (int i = 0; i + 1 < args.Length; i += 2) opts[args[i].TrimStart('-')] = args[i + 1];
string baseUrl = opts.GetValueOrDefault("url", "http://127.0.0.1:5077");
string path = opts["path"];
int conc = int.Parse(opts.GetValueOrDefault("conc", "8"));
double warmup = double.Parse(opts.GetValueOrDefault("warmup", "10"));
double duration = double.Parse(opts.GetValueOrDefault("duration", "20"));
string? outFile = opts.GetValueOrDefault("out");
long count = long.Parse(opts.GetValueOrDefault("count", "0"));
double rate = double.Parse(opts.GetValueOrDefault("rate", "0"));
byte[]? body = int.TryParse(opts.GetValueOrDefault("body"), out int bodyBytes) && bodyBytes > 0 ? new byte[bodyBytes] : null;
if (opts.GetValueOrDefault("body-file") is string bodyFile) body = File.ReadAllBytes(bodyFile); // POST this file's bytes

HttpClient MakeClient(int maxConn) => new(new SocketsHttpHandler
{
    MaxConnectionsPerServer = maxConn,
    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
    PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
    UseCookies = false,
    AutomaticDecompression = DecompressionMethods.None,
    UseProxy = false,
})
{
    BaseAddress = new Uri(baseUrl),
    DefaultRequestVersion = HttpVersion.Version11,
    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
    Timeout = TimeSpan.FromSeconds(60),
};

var load = MakeClient(conc);
var ctl = MakeClient(2);
if (rate > 0) return await OpenLoop();

// 0 = warm-up, 1 = measured, 2 = stop
int phase = 0;
long measuredCount = 0, non200 = 0, errors = 0, total = 0;
const int PerWorkerCap = 4 * 1024 * 1024;
var lat = new long[conc][];
var latN = new int[conc];

async Task Worker(int w)
{
    lat[w] = new long[Math.Min(PerWorkerCap, 64 * 1024 * 1024 / conc)];
    while (Volatile.Read(ref phase) < 2)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (count > 0 && Volatile.Read(ref phase) == 1 && Interlocked.Read(ref measuredCount) >= count) { await Task.Delay(1); continue; }
            using var resp = body is null
                ? await load.GetAsync(path, HttpCompletionOption.ResponseContentRead)
                : await load.PostAsync(path, new ByteArrayContent(body));
            if (resp.StatusCode != HttpStatusCode.OK) Interlocked.Increment(ref non200);
        }
        catch (Exception) { Interlocked.Increment(ref errors); continue; }
        long dt = Stopwatch.GetTimestamp() - t0;
        Interlocked.Increment(ref total);
        if (Volatile.Read(ref phase) == 1)
        {
            Interlocked.Increment(ref measuredCount);
            if (latN[w] < lat[w].Length) lat[w][latN[w]++] = dt;
        }
    }
}

var workers = Enumerable.Range(0, conc).Select(w => Task.Run(() => Worker(w))).ToArray();
await Task.Delay(TimeSpan.FromSeconds(warmup));
(await ctl.GetAsync("/ctl/reset")).EnsureSuccessStatusCode();
var cpu0 = Environment.CpuUsage.TotalTime;
long ts0 = Stopwatch.GetTimestamp();
Volatile.Write(ref phase, 1);
if (count > 0)
    while (Interlocked.Read(ref measuredCount) < count) await Task.Delay(10);
else
    await Task.Delay(TimeSpan.FromSeconds(duration));
string? dump = await TryDump();
Volatile.Write(ref phase, 2);
double wall = Stopwatch.GetElapsedTime(ts0).TotalSeconds;
double clientCpu = (Environment.CpuUsage.TotalTime - cpu0).TotalSeconds;
long measured = Interlocked.Read(ref measuredCount);
await Task.WhenAll(workers);

var all = new List<double>();
double tickUs = 1_000_000.0 / Stopwatch.Frequency;
for (int w = 0; w < conc; w++) for (int i = 0; i < latN[w]; i++) all.Add(lat[w][i] * tickUs);
all.Sort();
double P(double q) => all.Count == 0 ? 0 : all[Math.Clamp((int)Math.Ceiling(q * all.Count) - 1, 0, all.Count - 1)];

var server = dump is null ? null : JsonNode.Parse(dump)!; // throws if the dump is not valid JSON
var result = new JsonObject
{
    ["path"] = path,
    ["conc"] = conc,
    ["warmupS"] = warmup,
    ["durationS"] = duration,
    ["client"] = new JsonObject
    {
        ["requests"] = measured,
        ["rps"] = measured / wall,
        ["totalRequests"] = Interlocked.Read(ref total),
        ["non200"] = Interlocked.Read(ref non200),
        ["errors"] = Interlocked.Read(ref errors),
        ["cpuCores"] = clientCpu / wall,
        ["latP50Us"] = P(0.5),
        ["latP99Us"] = P(0.99),
        ["latP999Us"] = P(0.999),
        ["latMaxUs"] = all.Count > 0 ? all[^1] : 0,
    },
    ["server"] = server,
};
string json = result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
if (outFile is not null) File.WriteAllText(outFile, json); else Console.WriteLine(json);
Console.Error.WriteLine($"{path} conc={conc}: client rps={measured / wall:F0} non200={non200} errors={errors} server rps={server?["rps"]}");
return dump is null ? 2 : (non200 == 0 && errors == 0) ? 0 : 1;

// The server's dump, or null when the server does not answer (it died, e.g. out of memory under a hard limit).
async Task<string?> TryDump()
{
    try { return await ctl.GetStringAsync("/ctl/dump"); }
    catch (Exception e) { Console.Error.WriteLine($"no dump from the server: {e.GetType().Name}: {e.Message}"); return null; }
}

async Task<int> OpenLoop()
{
    // Two parts, because neither a central dispatcher nor one blocking thread per connection worked:
    //  - one scheduler thread sleeps on an absolute CLOCK_MONOTONIC time for each request's due time (no spin,
    //    no thread pool) and writes the request's index to a channel. That is the request's place in the
    //    schedule: it is fixed in advance, so a late answer never moves a later request;
    //  - --conc asynchronous senders take indices from the channel, send with the same HttpClient path as the
    //    closed loop, and take the next one. At most --conc requests are in flight, so a request whose due
    //    time arrives while its connection is busy waits, and that wait is in its latency. Latency is measured
    //    from the due time, so no request is lost from the percentiles (no coordinated omission).
    // Starting a request on a blocking thread per connection was 4x the client CPU of the async path and fell
    // behind; a dispatcher handing one thread-pool work item per request could not start them fast enough.
    double nsPer = 1_000_000_000.0 / rate;
    long slots = (long)(rate * (warmup + duration + 2)) + 1024;
    var latN = new long[slots];   // answer - due, ns; 0: not answered
    var lagN = new long[slots];   // start - due, ns (channel wait included: the client's own lateness)
    var schN = new long[slots];   // the scheduler's own wake-up lateness, ns (diagnoses a starved scheduler)
    var bad = new byte[slots];    // 1: an exception instead of an answer
    long non200o = 0, errorsO = 0, stop = long.MaxValue, scheduled = 0;
    long t0 = Clock.NowNs() + 200_000_000;  // 200 ms of lead for the senders to start
    long Due(long i) => t0 + (long)(i * nsPer);

    async Task Answer(long i, long due)
    {
        long start = Clock.NowNs();
        try
        {
            // With a body the shape is a POST (ingest); GET with a body would be routed to no endpoint and
            // answered 405, which is what the first fixed-load ingest rows did.
            using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path)
            {
                Content = body is null ? null : new ByteArrayContent(body),
            };
            // Drain the body into Stream.Null with a pooled buffer rather than ResponseContentRead, which
            // materialises a byte array per response: at tens of thousands of 11 KB responses a second that
            // allocation made the client's own gen0/gen2 pauses a visible part of the latency.
            using var resp = await load.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (resp.StatusCode != HttpStatusCode.OK) Interlocked.Increment(ref non200o);
            await resp.Content.CopyToAsync(Stream.Null);
            latN[i] = Math.Max(1, Clock.NowNs() - due);
        }
        catch (Exception) { Interlocked.Increment(ref errorsO); bad[i] = 1; }
        lagN[i] = start - due;
    }

    var queue = Channel.CreateBounded<long>(1 << 20);
    var senders = new Task[Math.Max(1, conc)];
    for (int s = 0; s < senders.Length; s++)
        senders[s] = Task.Run(async () =>
        {
            while (await queue.Reader.WaitToReadAsync().ConfigureAwait(false))
                while (queue.Reader.TryRead(out long i))
                    await Answer(i, Due(i)).ConfigureAwait(false);
        });
    var scheduler = new Thread(() =>
    {
        long i = 0;
        while (true)
        {
            long due = Due(i);
            if (due >= Volatile.Read(ref stop)) break;
            Clock.SleepUntilNs(due);
            schN[i] = Math.Max(0, Clock.NowNs() - due);
            while (!queue.Writer.TryWrite(i)) Thread.Yield();  // the senders are behind by a whole queue
            i++;
        }
        scheduled = i;
        queue.Writer.Complete();
    }) { IsBackground = true, Name = "scheduler" };
    scheduler.Start();

    await Task.Delay(TimeSpan.FromSeconds(warmup));
    (await ctl.GetAsync("/ctl/reset")).EnsureSuccessStatusCode();
    var cpu0 = Environment.CpuUsage.TotalTime;
    var gcPause0 = GC.GetTotalPauseDuration();
    int gc0 = GC.CollectionCount(0);
    long mStart = Clock.NowNs(), mEnd = mStart + (long)(duration * 1e9);
    Volatile.Write(ref stop, mEnd);
    await Task.Delay(TimeSpan.FromSeconds(duration));
    while (Clock.NowNs() < mEnd) await Task.Yield();
    string? dump = await TryDump();
    double clientCpu = (Environment.CpuUsage.TotalTime - cpu0).TotalSeconds;
    double gcPauseMs = (GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds;
    int gcs = GC.CollectionCount(0) - gc0;
    scheduler.Join();
    await Task.WhenAll(senders);  // the channel completes after the schedule; this drains what is in flight

    long first = Math.Max(0, (long)Math.Ceiling((mStart - t0) / nsPer)), end = Math.Min(scheduled, slots);
    while (first < end && Due(first) < mStart) first++;
    double nsUs = 1e-3;
    var lat = new List<double>(); var lag = new List<double>(); var sch = new List<double>();
    long unanswered = 0, failed = 0;
    for (long i = first; i < end; i++)
    {
        if (bad[i] == 1) { failed++; continue; }
        if (latN[i] == 0) { unanswered++; continue; }
        lat.Add(latN[i] * nsUs); lag.Add(lagN[i] * nsUs); sch.Add(schN[i] * nsUs);
    }
    lat.Sort(); lag.Sort(); sch.Sort();
    static double Q(List<double> xs, double q) => xs.Count == 0 ? 0 : xs[Math.Clamp((int)Math.Ceiling(q * xs.Count) - 1, 0, xs.Count - 1)];
    long dueCount = end - first;
    var server = dump is null ? null : JsonNode.Parse(dump)!;
    var result = new JsonObject
    {
        ["path"] = path,
        ["conc"] = conc,
        ["warmupS"] = warmup,
        ["durationS"] = duration,
        ["client"] = new JsonObject
        {
            ["mode"] = "open",
            ["rate"] = rate,
            ["due"] = dueCount,                  // requests due in the measured window
            ["requests"] = lat.Count,            // of them, answered
            ["rps"] = lat.Count / duration,
            ["non200"] = Interlocked.Read(ref non200o),
            ["errors"] = Interlocked.Read(ref errorsO),
            ["failedInWindow"] = failed,
            ["unanswered"] = unanswered,
            ["shed"] = 0,
            ["cpuCores"] = clientCpu / duration,
            ["gcPauseMs"] = gcPauseMs,
            ["gcCount"] = gcs,
            ["latP50Us"] = Q(lat, 0.5),
            ["latP99Us"] = Q(lat, 0.99),
            ["latP999Us"] = Q(lat, 0.999),
            ["latMaxUs"] = lat.Count > 0 ? lat[^1] : 0,
            ["sendLagP50Us"] = Q(lag, 0.5),
            ["sendLagP99Us"] = Q(lag, 0.99),
            ["sendLagMaxUs"] = lag.Count > 0 ? lag[^1] : 0,
            ["schedLagP50Us"] = Q(sch, 0.5),
            ["schedLagP99Us"] = Q(sch, 0.99),
            ["schedLagMaxUs"] = sch.Count > 0 ? sch[^1] : 0,
        },
        ["server"] = server,
    };
    string json = result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    if (outFile is not null) File.WriteAllText(outFile, json); else Console.WriteLine(json);
    Console.Error.WriteLine($"{path} rate={rate:F0} conc={conc}: answered {lat.Count}/{dueCount} p50={Q(lat, 0.5):F0}us p99={Q(lat, 0.99):F0}us max={(lat.Count > 0 ? lat[^1] : 0):F0}us " +
        $"sendLag p99={Q(lag, 0.99):F0}us non200={non200o} errors={errorsO} unanswered={unanswered} server rps={server?["rps"]}");
    bool clean = non200o == 0 && errorsO == 0 && unanswered == 0;
    return dump is null ? 2 : clean ? 0 : 1;
}

// CLOCK_MONOTONIC in nanoseconds and a sleep to an absolute time on it: the open-loop schedule needs better
// than the millisecond granularity of Thread.Sleep. clock_nanosleep returns the error number, and with
// TIMER_ABSTIME does not return before the requested time.
static class Clock
{
    [StructLayout(LayoutKind.Sequential)]
    struct Timespec { public long Sec; public long Nsec; }
    const int CLOCK_MONOTONIC = 1, TIMER_ABSTIME = 1, EINTR = 4;
    [DllImport("libc", SetLastError = true)]
    static extern int clock_gettime(int clockid, out Timespec ts);
    [DllImport("libc", SetLastError = true)]
    static extern int clock_nanosleep(int clockid, int flags, ref Timespec req, IntPtr rem);

    public static long NowNs()
    {
        clock_gettime(CLOCK_MONOTONIC, out var ts);
        return ts.Sec * 1_000_000_000 + ts.Nsec;
    }

    public static void SleepUntilNs(long due)
    {
        var ts = new Timespec { Sec = due / 1_000_000_000, Nsec = due % 1_000_000_000 };
        while (true)
        {
            int rc = clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, ref ts, IntPtr.Zero);
            if (rc != EINTR) return;  // 0: slept; anything else: send now rather than spin on a broken call
        }
    }
}
