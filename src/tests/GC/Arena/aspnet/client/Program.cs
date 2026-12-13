// Closed-loop HTTP/1.1 keep-alive load generator.
// Usage: Client --url http://127.0.0.1:5077 --path /json --conc 8 --warmup 10 --duration 20 --out run.json
//        [--count N: measure N requests instead of a duration] [--body N: POST N bytes instead of GET]
//        [--body-file F: POST the bytes of F instead of GET]
using System.Diagnostics;
using System.Net;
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
string dump = await ctl.GetStringAsync("/ctl/dump");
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

var server = JsonNode.Parse(dump)!; // throws if the dump is not valid JSON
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
Console.Error.WriteLine($"{path} conc={conc}: client rps={measured / wall:F0} non200={non200} errors={errors} server rps={server["rps"]}");
return (non200 == 0 && errors == 0) ? 0 : 1;
