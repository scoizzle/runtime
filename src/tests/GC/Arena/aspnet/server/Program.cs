// GC / request-flow measurement server, copied from flow-measure (M1-M4) and retargeted to
// net12.0 for the arena runtime build. Ordinary ASP.NET Core minimal API.
// Env:
//   INSTR=0   -> instrumentation middleware reduced to a request counter (ablation: middleware cost)
//   M3=1      -> after each request the middleware forces a blocking gen0 GC and records its promoted bytes
// Arena additions (src/tests/GC/Arena/aspnet):
//   /json-buf, /sync-buf       the work of /json and /sync, serialised into a buffer rented from
//                              ArrayPool<byte>.Shared, then written with Response.Body.WriteAsync
//   /json-scoped, /sync-scoped the same, with the work and the serialisation inside an arena scope
//                              (GC._EnterArenaScope / GC._ExitArenaScope, bound by reflection);
//                              the scope is closed before the first await
//   /ctl/dump                  also reports the arena counters (deltas over the measured window)
//   /heavy-sync-open, /heavy-late-open   /heavy-sync-scoped and /heavy-late-scoped through the shipped
//                              API instead of the raw calls: System.Runtime.ArenaScope.Open() and Dispose()
//                              (ArenaScopeApi, bound by reflection; the type is internal to CoreLib)
using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new DiscardLoggerProvider());
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("System", LogLevel.Warning);
builder.Services.AddScoped<OrderService>();

var app = builder.Build();

ArenaApi.Bind();
// ARENA_PROBE=0: no start-up probe at all. The zero-cost states must open no scope (state B has the
// switches on and the application never calls Open); the probes would open one real scope each, so
// their counters would no longer be zero.
bool probe = Environment.GetEnvironmentVariable("ARENA_PROBE") != "0";
Console.WriteLine($"ARENA API: _EnterArenaScope {(ArenaApi.Present ? "found" : "NOT found")}; " +
    $"site back-off {(ArenaApi.SiteBackoff ? "present" : "absent")}; " +
    $"probe enter={(probe && ArenaApi.Probe())} switches=[{ArenaApi.Switches()}] runtime={System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()}");
ArenaScopeApi.Bind();
Console.WriteLine($"ARENA SCOPE: ArenaScope.Open {(ArenaScopeApi.Present ? "found" : "NOT found")}; probe open={(probe && ArenaScopeApi.Probe())}");

// The same serializer options and type metadata the minimal-API result writer uses, resolved
// at startup as RequestDelegateFactory does when it builds the endpoint.
var jsonOptions = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
Buffered.Init(
    (JsonTypeInfo<List<Item>>)jsonOptions.GetTypeInfo(typeof(List<Item>)),
    (JsonTypeInfo<Order>)jsonOptions.GetTypeInfo(typeof(Order)));
Heavy.Init((JsonTypeInfo<Order>)jsonOptions.GetTypeInfo(typeof(Order)));

Instr.Init();
// The GC settings the runtime really uses (bench3): the largest gen0 budget and the heap hard limit as the
// GC reports them after its own adjustments, and the gen0 budget in force now (GC.GetGenerationBudget).
Console.WriteLine($"GC CONFIG: {Instr.GcConfigLine()}");
// Flow arenas (System.Runtime.ArenaFlowScope): /heavy-work-flow and /work-flow run inside a flow
// begun by this middleware, outermost in the pipeline; the request's top-level Task is created
// before the flow begins (FlowMiddleware).
FlowMiddleware.Bind();
Console.WriteLine($"ARENA FLOW: {(FlowMiddleware.Present ? "found" : "NOT found")}, enabled={FlowMiddleware.Enabled}");
app.Use(static (ctx, next) => FlowMiddleware.Invoke(ctx, next));
app.Use(static (ctx, next) => Instr.Invoke(ctx, next));

// /json: a few dozen small objects, returned as JSON (TechEmpower-style).
app.MapGet("/json", static () =>
{
    var list = new List<Item>(40);
    for (int i = 0; i < 40; i++)
        list.Add(new Item(i, "item-" + i.ToString(), i * 1.5, (i & 1) == 0));
    return list;
});

// /work: scoped service, structured logging, a real suspension, then JSON.
app.MapGet("/work", static async (OrderService svc, ILogger<OrderService> log) =>
{
    var order = svc.Build(customerId: 42);
    log.LogInformation("Built order {OrderId} with {Count} lines for customer {Customer}", order.OrderId, order.Lines.Count, order.Customer);
    await Task.Delay(2); // simulated I/O: genuinely suspends (timer completion on another thread)
    order.Status = "reserved";
    log.LogInformation("Reserved inventory for order {OrderId} total {Total}", order.OrderId, order.Total);
    return order;
});

// /sync: identical work without the suspension.
app.MapGet("/sync", static (OrderService svc, ILogger<OrderService> log) =>
{
    var order = svc.Build(customerId: 42);
    log.LogInformation("Built order {OrderId} with {Count} lines for customer {Customer}", order.OrderId, order.Lines.Count, order.Customer);
    order.Status = "reserved";
    log.LogInformation("Reserved inventory for order {OrderId} total {Total}", order.OrderId, order.Total);
    return order;
});

// The same work with the rent-serialise-write shape. The only difference between a -buf endpoint
// and its -scoped twin is the scope enter and exit around the synchronous part.
app.MapGet("/json-buf", static (HttpContext ctx) => Buffered.Json(ctx, scoped: false));
app.MapGet("/json-scoped", static (HttpContext ctx) => Buffered.Json(ctx, scoped: true));
app.MapGet("/sync-buf", static (HttpContext ctx, OrderService svc, ILogger<OrderService> log) => Buffered.Sync(ctx, svc, log, scoped: false));
app.MapGet("/sync-scoped", static (HttpContext ctx, OrderService svc, ILogger<OrderService> log) => Buffered.Sync(ctx, svc, log, scoped: true));

// Heavy requests (results/heavy-matrix.md): about 140 KB of small objects (Heavy.Build) reachable
// for the whole request. The unscoped endpoints take the same rent-serialise-write path as their
// -scoped twins; the scope enter and exit are the only difference.
//   /heavy-work   build, await Task.Delay(5) with the order held, then touch every line and write a summary
//   /heavy-sync   the same without the await
//   /heavy-json   build, touch, and serialise the whole order with System.Text.Json (no await)
app.MapGet("/heavy-work", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Work(ctx, log));
app.MapGet("/heavy-work-flow", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Work(ctx, log));
app.MapGet("/work-flow", static async (OrderService svc, ILogger<OrderService> log) =>
{
    var order = svc.Build(customerId: 42);
    log.LogInformation("Built order {OrderId} with {Count} lines for customer {Customer}", order.OrderId, order.Lines.Count, order.Customer);
    await Task.Delay(2);
    order.Status = "reserved";
    log.LogInformation("Reserved inventory for order {OrderId} total {Total}", order.OrderId, order.Total);
    return order;
});
// Escape measurement (t3/arena-measure): each endpoint awaits one kind of operation inside the
// flow FlowMiddleware begins (the path ends in -flow); a small array allocated before the await
// is used after it, so the suspended frame holds a flow object.
Measure.Init();
app.MapGet("/delay-flow", static async () => { var held = new int[8]; await Task.Delay(1); return held.Length; });
app.MapGet("/http-flow", static async () => { var held = new int[8]; string s = await Measure.Http.GetStringAsync("/ctl/ping"); return held.Length + s.Length; });
app.MapGet("/file-flow", static async () => { var held = new int[8]; byte[] b = await File.ReadAllBytesAsync(Measure.FilePath); return held.Length + b.Length; });
app.MapGet("/tcs-flow", static async () => { var held = new int[8]; int r = await Measure.CompleteElsewhere(); return held.Length + r; });
app.MapGet("/whenall-flow", static async () => { var held = new int[8]; await Task.WhenAll(Task.Delay(1), Task.Delay(1), Task.Delay(1), Task.Delay(1)); return held.Length; });
app.MapPost("/body-flow", static (HttpContext ctx) => Measure.Echo(ctx));
app.MapGet("/heavy-late-flow", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.WorkLate(ctx, log));
app.MapGet("/heavy-work-old-flow", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.WorkOld(ctx, log));
app.MapGet("/fire-flow", static () => { var held = new int[8]; _ = Measure.Background(held); return held.Length; });
app.MapGet("/heavy-sync", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Sync(ctx, log, scoped: false));
app.MapGet("/heavy-sync-scoped", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Sync(ctx, log, scoped: true));
app.MapGet("/heavy-late", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Late(ctx, log, scoped: false));
app.MapGet("/heavy-late-scoped", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Late(ctx, log, scoped: true));
app.MapGet("/heavy-sync-open", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.SyncOpen(ctx, log));
app.MapGet("/heavy-late-open", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.LateOpen(ctx, log));
app.MapGet("/heavy-json", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Json(ctx, log, scoped: false));
app.MapGet("/heavy-json-scoped", static (HttpContext ctx, ILogger<OrderService> log) => Heavy.Json(ctx, log, scoped: true));

// Bench2 (Bench2.cs): a JSON API page, the fortunes page and a JSON ingest, each with a twin inside
// `using (ArenaScope.Open())` (through ArenaScopeApi).
Bench2.Init(jsonOptions);
app.MapGet("/api-orders", static (HttpContext ctx) => Bench2.Orders(ctx, scoped: false));
app.MapGet("/api-orders-scoped", static (HttpContext ctx) => Bench2.Orders(ctx, scoped: true));
app.MapGet("/api-orders-direct", static () => Bench2.BuildOrdersPage(Bench2.NextSeed()));
app.MapGet("/fortunes", static (HttpContext ctx) => Bench2.Fortunes(ctx, scoped: false));
app.MapGet("/fortunes-scoped", static (HttpContext ctx) => Bench2.Fortunes(ctx, scoped: true));
app.MapPost("/ingest", static (HttpContext ctx) => Bench2.Ingest(ctx, scoped: false));
app.MapPost("/ingest-scoped", static (HttpContext ctx) => Bench2.Ingest(ctx, scoped: true));

app.MapGet("/ctl/ping", static () => "ok");
app.MapGet("/ctl/gc", static () => { GC.Collect(0); return "gc"; });
app.MapGet("/ctl/reset", static () => { Instr.Reset(); return "reset"; });
app.MapGet("/ctl/dump", static () =>
{
    // Under GCHeapHardLimit the measurement's own arrays leave little room, so the full dump's per-GC and
    // request-level derivation (which allocate tens of megabytes) can push a nearly full heap over the
    // limit and turn the dump into a 500 - exactly the rows that compare configurations under the limit.
    // Use the compact dump there (the campaign reads the scalar and arena counters) and, if even that
    // throws, collect and retry once.
    bool limited = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit") is not null;
    string json;
    try { json = Instr.Dump(compact: limited); }
    catch (OutOfMemoryException)
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        json = Instr.Dump(compact: true);
    }
    return Results.Text(json, "application/json");
});

app.Run();

public sealed record Item(int Id, string Name, double Value, bool Flag);

// Rent-serialise-write endpoints. The buffer is rented before the scope opens (so the pool never
// hands out, or takes back, an array allocated in the scope); the body runs in its own
// non-inlined frame, so when the scope closes no local of the closing thread refers into it;
// only the pooled array and the byte count cross the boundary; the response is written after the
// scope has closed. Nothing is awaited while a scope is open.
// Escape measurement helpers (t3/arena-measure). Everything here is created at startup, outside
// any flow, so that a flow's escapes are its own.
static class Measure
{
    public static HttpClient Http = null!;
    public static string FilePath = null!;
    static readonly System.Collections.Concurrent.BlockingCollection<TaskCompletionSource<int>> s_pending = new();

    public static void Init()
    {
        string url = (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://127.0.0.1:5077").Split(';')[0];
        Http = new HttpClient { BaseAddress = new Uri(url) };
        FilePath = Path.Combine(Path.GetTempPath(), "arena-measure-" + Environment.ProcessId + ".txt");
        File.WriteAllBytes(FilePath, new byte[2048]);
        var t = new Thread(Complete) { IsBackground = true, Name = "tcs completer" };
        t.Start();
    }

    // Completes each pending source on this thread about 1 ms after it was queued.
    static void Complete()
    {
        while (true)
        {
            var tcs = s_pending.Take();
            Thread.Sleep(1);
            tcs.SetResult(1);
            while (s_pending.TryTake(out tcs)) tcs.SetResult(1);
        }
    }

    public static Task<int> CompleteElsewhere()
    {
        var tcs = new TaskCompletionSource<int>();
        s_pending.Add(tcs);
        return tcs.Task;
    }

    // /body-flow: read the whole request body from Kestrel's pipe, write its length back through it.
    public static async Task Echo(HttpContext ctx)
    {
        long n = 0;
        while (true)
        {
            var r = await ctx.Request.BodyReader.ReadAsync();
            n += r.Buffer.Length;
            ctx.Request.BodyReader.AdvanceTo(r.Buffer.End);
            if (r.IsCompleted) break;
        }
        var w = ctx.Response.BodyWriter;
        System.Buffers.Text.Utf8Formatter.TryFormat(n, w.GetSpan(32), out int len);
        w.Advance(len);
        await w.FlushAsync();
    }

    // /fire-flow: started inside the flow and not awaited; still suspended when the flow closes.
    public static async Task Background(int[] held)
    {
        await Task.Delay(5);
        held[0]++;
    }
}

static class Buffered
{
    public const int BufferSize = 16 * 1024; // responses are about 2.5-3.5 KB
    static JsonTypeInfo<List<Item>> s_listInfo = null!;
    static JsonTypeInfo<Order> s_orderInfo = null!;

    public static void Init(JsonTypeInfo<List<Item>> listInfo, JsonTypeInfo<Order> orderInfo)
    {
        s_listInfo = listInfo;
        s_orderInfo = orderInfo;
    }

    public static Task Json(HttpContext ctx, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(BufferSize);
        int len;
        if (scoped)
        {
            ArenaApi.Enter();
            try { len = JsonBody(buf); }
            finally { ArenaApi.Exit(); }
        }
        else
        {
            len = JsonBody(buf);
        }
        return Write(ctx, buf, len);
    }

    public static Task Sync(HttpContext ctx, OrderService svc, ILogger<OrderService> log, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(BufferSize);
        int len;
        if (scoped)
        {
            ArenaApi.Enter();
            try { len = SyncBody(buf, svc, log); }
            finally { ArenaApi.Exit(); }
        }
        else
        {
            len = SyncBody(buf, svc, log);
        }
        return Write(ctx, buf, len);
    }

    // The work of /json.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int JsonBody(byte[] buf)
    {
        var list = new List<Item>(40);
        for (int i = 0; i < 40; i++)
            list.Add(new Item(i, "item-" + i.ToString(), i * 1.5, (i & 1) == 0));
        return Serialize(buf, list, s_listInfo);
    }

    // The work of /sync.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SyncBody(byte[] buf, OrderService svc, ILogger<OrderService> log)
    {
        var order = svc.Build(customerId: 42);
        log.LogInformation("Built order {OrderId} with {Count} lines for customer {Customer}", order.OrderId, order.Lines.Count, order.Customer);
        order.Status = "reserved";
        log.LogInformation("Reserved inventory for order {OrderId} total {Total}", order.OrderId, order.Total);
        return Serialize(buf, order, s_orderInfo);
    }

    internal static int Serialize<T>(byte[] buf, T value, JsonTypeInfo<T> info)
    {
        var sink = new FixedBufferWriter(buf);
        using (var w = new Utf8JsonWriter(sink))
        {
            JsonSerializer.Serialize(w, value, info);
        }
        return sink.Written;
    }

    internal static async Task Write(HttpContext ctx, byte[] buf, int len)
    {
        try
        {
            var resp = ctx.Response;
            resp.StatusCode = 200;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength = len;
            await resp.Body.WriteAsync(buf.AsMemory(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

// Heavy requests: an order of Lines small objects (an OrderLine and its description string each,
// about 125 bytes per line), built in the OrderService.Build shape and held for the whole request.
// The output is deterministic (fixed id, timestamp and tags), so a -scoped twin returns the same
// bytes as its unscoped endpoint.
static class Heavy
{
    public static readonly int Lines = int.TryParse(Environment.GetEnvironmentVariable("HEAVY_LINES"), out int n) ? n : 1080;
    public const int SummaryBufferSize = 4 * 1024;
    public const int JsonBufferSize = 256 * 1024; // the whole order as JSON is about 90 KB
    static readonly Guid s_orderId = new("6f1c2b0e-4d1a-4c6b-9a57-1e2d3c4b5a69");
    static readonly DateTimeOffset s_created = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    static JsonTypeInfo<Order> s_orderInfo = null!;

    public static void Init(JsonTypeInfo<Order> orderInfo) => s_orderInfo = orderInfo;

    public static Order Build(int customerId)
    {
        var o = new Order
        {
            OrderId = s_orderId,
            Customer = "customer-" + customerId.ToString(),
            Created = s_created,
            Status = "new",
            Lines = new List<OrderLine>(Lines),
        };
        decimal total = 0;
        for (int i = 0; i < Lines; i++)
        {
            var line = new OrderLine { Sku = 1000 + i, Description = $"Widget {i} for {o.Customer}", Quantity = 1 + (i % 4), Price = 9.99m + (i % 50) };
            total += line.Price * line.Quantity;
            o.Lines.Add(line);
        }
        o.Total = total;
        o.Tags["scope"] = "request";
        o.Tags["region"] = "eu-west";
        o.Tags["channel"] = "web";
        return o;
    }

    // Reads every line (so the whole order must still be reachable), recomputes the total and
    // marks the order reserved. Returns a checksum over the lines.
    static long Touch(Order o)
    {
        long sum = 0;
        decimal total = 0;
        foreach (var l in o.Lines)
        {
            sum += l.Sku * (long)l.Quantity + l.Description.Length;
            total += l.Price * l.Quantity;
        }
        if (total != o.Total)
            throw new InvalidOperationException("order total changed");
        o.Status = "reserved";
        return sum;
    }

    // The summary response of /heavy-work and /heavy-sync, about 200 bytes.
    static int Summarise(byte[] buf, Order o, long checksum)
    {
        var sink = new FixedBufferWriter(buf);
        using (var w = new Utf8JsonWriter(sink))
        {
            w.WriteStartObject();
            w.WriteString("orderId", o.OrderId);
            w.WriteString("customer", o.Customer);
            w.WriteString("status", o.Status);
            w.WriteNumber("lines", o.Lines.Count);
            w.WriteNumber("total", o.Total);
            w.WriteNumber("checksum", checksum);
            w.WriteEndObject();
        }
        return sink.Written;
    }

    static void LogBuilt(ILogger log, Order o) =>
        log.LogInformation("Built order {OrderId} with {Count} lines for customer {Customer}", o.OrderId, o.Lines.Count, o.Customer);

    static void LogReserved(ILogger log, Order o) =>
        log.LogInformation("Reserved inventory for order {OrderId} total {Total}", o.OrderId, o.Total);

    // /heavy-work: the order is a local used after the await, so it is held by the state machine
    // across the suspension.
    // HEAVY_SLOW_EVERY=n, HEAVY_SLOW_MS=ms: one request in n waits ms instead of 5 ms (a slow
    // flow among fast ones: its arena stays open that long).
    static readonly int SlowEvery = int.TryParse(Environment.GetEnvironmentVariable("HEAVY_SLOW_EVERY"), out int e) ? e : 0;
    static readonly int SlowMs = int.TryParse(Environment.GetEnvironmentVariable("HEAVY_SLOW_MS"), out int m) ? m : 2000;
    static long s_requests;

    public static async Task Work(HttpContext ctx, ILogger<OrderService> log)
    {
        var order = Build(customerId: 42);
        LogBuilt(log, order);
        bool slow = SlowEvery > 0 && (Interlocked.Increment(ref s_requests) % SlowEvery) == 0;
        await Task.Delay(slow ? SlowMs : 5);
        long checksum = Touch(order);
        LogReserved(log, order);
        byte[] buf = ArrayPool<byte>.Shared.Rent(SummaryBufferSize);
        int len = Summarise(buf, order, checksum);
        await Buffered.Write(ctx, buf, len);
    }

    // /heavy-late-flow (store-and-restore check): the I/O first (Task.Delay(1)), then the same work as
    // /heavy-work, built after the resume.
    public static async Task WorkLate(HttpContext ctx, ILogger<OrderService> log)
    {
        await Task.Delay(1);
        var order = Build(customerId: 42);
        LogBuilt(log, order);
        long checksum = Touch(order);
        LogReserved(log, order);
        byte[] buf = ArrayPool<byte>.Shared.Rent(SummaryBufferSize);
        int len = Summarise(buf, order, checksum);
        await Buffered.Write(ctx, buf, len);
    }

    // /heavy-work-old-flow: Work compiled as a compiler state machine even when the project
    // builds runtime-async methods (RUNTIME_ASYNC=1).
    [System.Runtime.CompilerServices.RuntimeAsyncMethodGeneration(false)]
    public static async Task WorkOld(HttpContext ctx, ILogger<OrderService> log)
    {
        var order = Build(customerId: 42);
        LogBuilt(log, order);
        await Task.Delay(5);
        long checksum = Touch(order);
        LogReserved(log, order);
        byte[] buf = ArrayPool<byte>.Shared.Rent(SummaryBufferSize);
        int len = Summarise(buf, order, checksum);
        await Buffered.Write(ctx, buf, len);
    }

    public static Task Sync(HttpContext ctx, ILogger<OrderService> log, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(SummaryBufferSize);
        int len;
        if (scoped)
        {
            ArenaApi.Enter();
            try { len = SyncBody(buf, log); }
            finally { ArenaApi.Exit(); }
        }
        else
        {
            len = SyncBody(buf, log);
        }
        return Buffered.Write(ctx, buf, len);
    }

    // /heavy-late, /heavy-late-scoped (final campaign): the I/O first (Task.Delay(1)), then /heavy-sync's
    // work after the resume. The scope opens after the resume, so it is a serial scope.
    public static async Task Late(HttpContext ctx, ILogger<OrderService> log, bool scoped)
    {
        await Task.Delay(1);
        await Sync(ctx, log, scoped);
    }

    // /heavy-sync-open: /heavy-sync-scoped with `using (ArenaScope.Open())` in place of the raw enter
    // and exit calls. Open returns the scope's token; Dispose closes the scope only when the token is
    // the thread's (and does nothing for a scope that opened nothing), as the using statement would.
    public static Task SyncOpen(HttpContext ctx, ILogger<OrderService> log)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(SummaryBufferSize);
        int len;
        ulong scope = ArenaScopeApi.Open();
        try { len = SyncBody(buf, log); }
        finally { ArenaScopeApi.Dispose(scope); }
        return Buffered.Write(ctx, buf, len);
    }

    // /heavy-late-open: /heavy-late-scoped through the same API.
    public static async Task LateOpen(HttpContext ctx, ILogger<OrderService> log)
    {
        await Task.Delay(1);
        await SyncOpen(ctx, log);
    }

    public static Task Json(HttpContext ctx, ILogger<OrderService> log, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(JsonBufferSize);
        int len;
        if (scoped)
        {
            ArenaApi.Enter();
            try { len = JsonBody(buf, log); }
            finally { ArenaApi.Exit(); }
        }
        else
        {
            len = JsonBody(buf, log);
        }
        return Buffered.Write(ctx, buf, len);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SyncBody(byte[] buf, ILogger log)
    {
        var order = Build(customerId: 42);
        LogBuilt(log, order);
        long checksum = Touch(order);
        LogReserved(log, order);
        return Summarise(buf, order, checksum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int JsonBody(byte[] buf, ILogger log)
    {
        var order = Build(customerId: 42);
        LogBuilt(log, order);
        Touch(order);
        LogReserved(log, order);
        return Buffered.Serialize(buf, order, s_orderInfo);
    }
}

// An IBufferWriter over one pre-rented array. It never grows: growing would rent (and later
// return) an array allocated inside the scope.
sealed class FixedBufferWriter : IBufferWriter<byte>
{
    readonly byte[] _buf;
    int _pos;
    public FixedBufferWriter(byte[] buf) => _buf = buf;
    public int Written => _pos;
    public void Advance(int count) => _pos += count;
    public Memory<byte> GetMemory(int sizeHint = 0) { Check(sizeHint); return _buf.AsMemory(_pos); }
    public Span<byte> GetSpan(int sizeHint = 0) { Check(sizeHint); return _buf.AsSpan(_pos); }
    void Check(int sizeHint)
    {
        if (_buf.Length - _pos < Math.Max(sizeHint, 1))
            throw new InvalidOperationException($"response larger than the {_buf.Length}-byte buffer");
    }
}

// Internal arena API, bound by reflection as src/tests/GC/Arena/ArenaWork.cs (ArenaApi.Bind) does.
static class FlowMiddleware
{
    public static bool Present;
    public static bool Enabled;
    static Func<IDisposable?> s_begin = static () => null;
    // Size hints (ArenaFlowScope.BeginSized): per path, the largest size the path's flows
    // reached lately (FLOW_HINT=0 withholds them: every flow starts shared).
    static Func<long, IDisposable?>? s_beginSized;
    static Func<IDisposable, long>? s_bytes;
    static readonly bool s_hints = Environment.GetEnvironmentVariable("FLOW_HINT") != "0";
    static readonly bool s_clear = Environment.GetEnvironmentVariable("FLOW_CLEAR") != "0";
    static readonly bool s_measure = Environment.GetEnvironmentVariable("MEASURE_TRACE") == "1";
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> s_pathBytes = new();

    public static void Bind()
    {
        Type? t = typeof(object).Assembly.GetType("System.Runtime.ArenaFlowScope");
        MethodInfo? begin = t?.GetMethod("Begin", BindingFlags.NonPublic | BindingFlags.Static);
        if (begin != null)
        {
            s_begin = (Func<IDisposable?>)begin.CreateDelegate(typeof(Func<IDisposable?>));
            MethodInfo? sized = t!.GetMethod("BeginSized", BindingFlags.NonPublic | BindingFlags.Static);
            PropertyInfo? bytes = t.GetProperty("BytesAllocated", BindingFlags.NonPublic | BindingFlags.Instance);
            if (sized != null && bytes != null)
            {
                var beginSized = (Func<long, object?>)sized.CreateDelegate(typeof(Func<long, object?>));
                s_beginSized = hint => (IDisposable?)beginSized(hint);
                MethodInfo getter = bytes.GetGetMethod(nonPublic: true)!;
                try
                {
                    var p = System.Linq.Expressions.Expression.Parameter(typeof(IDisposable));
                    s_bytes = System.Linq.Expressions.Expression.Lambda<Func<IDisposable, long>>(
                        System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Convert(p, t), getter), p).Compile();
                    using (IDisposable? probeSized = s_beginSized(0))
                    {
                        if (probeSized != null)
                        {
                            s_bytes(probeSized);
                        }
                    }
                }
                catch (Exception)
                {
                    s_bytes = scope => (long)getter.Invoke(scope, null)!;
                }
            }
            Present = true;
            using IDisposable? probe = s_begin();
            Enabled = probe != null;
        }
    }

    static bool IsFlowPath(HttpContext ctx)
    {
        string? path = ctx.Request.Path.Value;
        return path != null && path.EndsWith("-flow", StringComparison.Ordinal);
    }

    public static Task Invoke(HttpContext ctx, RequestDelegate next)
    {
        if (!Enabled || !IsFlowPath(ctx))
        {
            return next(ctx);
        }
        // Created before the flow begins: the request's Task, held by Kestrel and Hosting frames
        // that outlive the flow, is not one of its objects.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#if RUNTIME_ASYNC
        _ = RunInFlow(ctx, next, done);
#else
        RunInFlow(ctx, next, done);
#endif
        return done.Task;
    }

    // RUNTIME_ASYNC: async void has no runtime-async form, so the method that owns the flow is
    // async Task there (its Task is discarded; it never throws).
#if RUNTIME_ASYNC
    static async Task RunInFlow(HttpContext ctx, RequestDelegate next, TaskCompletionSource done)
#else
    static async void RunInFlow(HttpContext ctx, RequestDelegate next, TaskCompletionSource done)
#endif
    {
        Exception? error = null;
        string path = ctx.Request.Path.Value ?? "";
        long hint = (s_hints && s_beginSized != null && s_pathBytes.TryGetValue(path, out long seen)) ? seen : 0;
        IDisposable? scope = (hint != 0) ? s_beginSized!(hint) : s_begin();
        bool suspended = false;
        try
        {
            try
            {
                Task pipeline = next(ctx);
                suspended = !pipeline.IsCompleted;
                await pipeline;
            }
            catch (Exception e)
            {
                error = e;
            }
        }
        finally
        {
            scope?.Dispose();
        }
        if (s_measure)
        {
            // MEASURE_TRACE=1 (t3/arena-measure): one line after the runtime's ARENA FLOW-CLOSE line.
            Console.Error.WriteLine($"APP FLOW path={path} suspended={(suspended ? 1 : 0)}");
        }
        if (scope != null && s_bytes != null)
        {
            // The largest size of the path's recent flows: a new maximum at once, a
            // smaller one decays it by an eighth per flow.
            long bytes = s_bytes(scope);
            s_pathBytes.AddOrUpdate(path, bytes, (_, old) => bytes >= old ? bytes : old - ((old - bytes) >> 3));
        }
        if (s_clear)
        {
            // The state machine of this method outlives the flow briefly (until the
            // response completes): it should not keep the scope (FLOW_CLEAR=0 keeps it).
            scope = null;
        }
        if (error != null)
        {
            done.SetException(error);
        }
        else
        {
            done.SetResult();
        }
    }
}

// The shipped API: System.Runtime.ArenaScope (an internal struct of CoreLib holding one ulong token).
// Two dynamic methods stand in for `using (ArenaScope.Open())`: Open calls ArenaScope.Open() and returns
// the struct's token, Dispose rebuilds the struct from the token and calls its Dispose(). Each is one
// delegate call, as ArenaApi.Enter and ArenaApi.Exit are, so the two variants differ by the API only.
static class ArenaScopeApi
{
    public static bool Present;
    public static Func<ulong> Open = static () => 0;
    public static Action<ulong> Dispose = static _ => { };

    public static void Bind()
    {
        Type? t = typeof(object).Assembly.GetType("System.Runtime.ArenaScope");
        MethodInfo? open = t?.GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
        MethodInfo? dispose = t?.GetMethod("Dispose", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        FieldInfo? token = t?.GetField("_token", BindingFlags.NonPublic | BindingFlags.Instance);
        if (open == null || dispose == null || token == null || token.FieldType != typeof(ulong))
        {
            return;
        }
        var o = new System.Reflection.Emit.DynamicMethod("ArenaScopeOpen", typeof(ulong), Type.EmptyTypes, typeof(ArenaScopeApi).Module, skipVisibility: true);
        var il = o.GetILGenerator();
        il.DeclareLocal(t!);
        il.Emit(System.Reflection.Emit.OpCodes.Call, open);
        il.Emit(System.Reflection.Emit.OpCodes.Stloc_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloca_S, (byte)0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, token);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var d = new System.Reflection.Emit.DynamicMethod("ArenaScopeDispose", typeof(void), new[] { typeof(ulong) }, typeof(ArenaScopeApi).Module, skipVisibility: true);
        il = d.GetILGenerator();
        il.DeclareLocal(t!);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloca_S, (byte)0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Stfld, token);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloca_S, (byte)0);
        il.Emit(System.Reflection.Emit.OpCodes.Call, dispose);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        Open = (Func<ulong>)o.CreateDelegate(typeof(Func<ulong>));
        Dispose = (Action<ulong>)d.CreateDelegate(typeof(Action<ulong>));
        Present = true;
    }

    // Whether ArenaScope.Open() really opens a scope on this thread (a zero token opened nothing).
    public static bool Probe()
    {
        ulong scope = Open();
        Dispose(scope);
        return scope != 0;
    }
}

static class ArenaApi
{
    public static bool Present;
    // The fixes branch's per-call-site size back-off: ArenaScope.Open calls a separate enter QCall,
    // and counters 100-104 (EE-side) report it.
    public static bool SiteBackoff;
    public static Func<bool> Enter = static () => false;
    public static Action Exit = static () => { };
    public static Func<int, long> Counter = static _ => 0;
    public const int CounterCount = 210; // arena_cnt_total in src/coreclr/gc/gcpriv.h

    public static void Bind()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo? enter = typeof(GC).GetMethod("_EnterArenaScope", flags);
        MethodInfo? exit = typeof(GC).GetMethod("_ExitArenaScope", flags);
        MethodInfo? counter = typeof(GC).GetMethod("_GetArenaCounter", flags);
        SiteBackoff = typeof(GC).GetMethod("_EnterArenaScopeFromOpen", flags) != null;
        if (enter != null && exit != null && counter != null)
        {
            Enter = (Func<bool>)enter.CreateDelegate(typeof(Func<bool>));
            Exit = (Action)exit.CreateDelegate(typeof(Action));
            Counter = (Func<int, long>)counter.CreateDelegate(typeof(Func<int, long>));
            RuntimeHelpers.PrepareMethod(enter.MethodHandle);
            RuntimeHelpers.PrepareMethod(exit.MethodHandle);
            RuntimeHelpers.PrepareMethod(counter.MethodHandle);
            Present = true;
        }
    }

    // Whether a scope actually opens on this thread (false when the API is missing, the switches
    // are off, or the GC configuration makes scopes inert, e.g. concurrent GC).
    public static bool Probe()
    {
        bool opened = Enter();
        Exit();
        return opened;
    }

    public static string Switches() => string.Join(" ",
        Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("DOTNET_GC", StringComparison.OrdinalIgnoreCase) || k.StartsWith("DOTNET_gc", StringComparison.Ordinal))
            .OrderBy(k => k).Select(k => $"{k}={Environment.GetEnvironmentVariable(k)}"));

    public static long[] Snapshot()
    {
        var a = new long[CounterCount];
        if (Present)
            for (int i = 0; i < CounterCount; i++) a[i] = Counter(i);
        return a;
    }
}

public sealed class OrderLine
{
    public int Sku { get; set; }
    public string Description { get; set; } = "";
    public int Quantity { get; set; }
    public decimal Price { get; set; }
}

public sealed class Order
{
    public Guid OrderId { get; set; }
    public string Customer { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public string Status { get; set; } = "";
    public decimal Total { get; set; }
    public List<OrderLine> Lines { get; set; } = new();
    public Dictionary<string, string> Tags { get; set; } = new();
}

public sealed class OrderService
{
    private readonly ILogger<OrderService> _log;
    private readonly Guid _scopeId = Guid.NewGuid();
    public OrderService(ILogger<OrderService> log) => _log = log;

    public Order Build(int customerId)
    {
        var o = new Order
        {
            OrderId = Guid.NewGuid(),
            Customer = "customer-" + customerId.ToString(),
            Created = DateTimeOffset.UtcNow,
            Status = "new",
        };
        decimal total = 0;
        for (int i = 0; i < 24; i++)
        {
            var line = new OrderLine { Sku = 1000 + i, Description = $"Widget {i} for {o.Customer}", Quantity = 1 + (i % 4), Price = 9.99m + i };
            total += line.Price * line.Quantity;
            o.Lines.Add(line);
        }
        o.Total = total;
        o.Tags["scope"] = _scopeId.ToString("N");
        o.Tags["region"] = "eu-west";
        o.Tags["channel"] = "web";
        _log.LogDebug("not enabled {X}", 1); // filtered out (min level Information)
        return o;
    }
}

// Formats every message, then discards it.
public sealed class DiscardLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new DiscardLogger();
    public void Dispose() { }
}

public sealed class DiscardLogger : ILogger
{
    public static int Sink;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        string s = formatter(state, exception);
        Volatile.Write(ref Sink, s.Length);
    }
}

// Sentinel: a fresh unreachable finalizable object; its finalizer runs after the next GC of any generation,
// records that GC (and any others since the previous callback) and allocates the next sentinel.
sealed class GcSentinel
{
    ~GcSentinel()
    {
        if (Environment.HasShutdownStarted) return;
        // Under GCHeapHardLimit an allocation (even the next sentinel) can fail; a finalizer that lets an
        // exception escape aborts the process, which loses the whole row. Sampling stops if it cannot go on.
        try { Instr.OnGc(); _ = new GcSentinel(); }
        catch (OutOfMemoryException) { }
    }
}

struct GcRec
{
    public long Index;
    public int Gen;
    public int Kind; // 0 ephemeral, 1 full blocking, 2 background
    public int InFlight;
    public long Promoted;
    public double PauseMs;
    public long Gen1SizeBefore, Gen1SizeAfter, Gen1FragBefore, Gen1FragAfter;
}

static class Instr
{
    const int ReqCap = 8 * 1024 * 1024;
    const int GcCap = 1024 * 1024;
    // Under GCHeapHardLimit the default catalogues (a 72 MB GcRec array and a 72 MB request-latency array)
    // would consume most of the limit themselves, leaving the application a few tens of MB and making the
    // process die at the limit for the harness's sake. Limited rows keep the same measurement (the campaign
    // reads GC counts, pauses, memory and arena counters) with catalogues sized for their window.
    static readonly bool s_limited = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit") is not null;
    const int ReqCapLimited = 128 * 1024;
    const int GcCapLimited = 64 * 1024;
    const int M3Cap = 1024 * 1024;

    static bool s_enabled;
    static bool s_m3;
    static bool s_m3Release = Environment.GetEnvironmentVariable("M3REL") == "1";
    static volatile bool s_measuring;

    static int s_inFlight;
    static int s_n;            // requests recorded in measured window
    static long s_reqTotal;    // all non-ctl requests completed since start
    static long[] s_lat = null!;
    static byte[] s_flags = null!; // bit0: gen0 GC during request, bit1: finished on another thread

    // per-GC
    static readonly object s_gcLock = new();
    static GcRec[] s_gc = null!;
    static int s_gcN;
    static long s_lastSeenIndex;
    static long s_missed;
    static long s_lastEph, s_lastFull, s_lastBg;
    static long s_peakCommitted; // largest GCMemoryInfo.TotalCommittedBytes seen at a GC in the measured window
    // bench3: the gen0 budget in force (GC.GetGenerationBudget(0), heap 0's desired gen0 allocation), read at
    // every observed GC of the measured window; and the OutOfMemoryExceptions thrown (first chance).
    static Func<int, long>? s_budget;
    static long s_budgetMin, s_budgetMax, s_budgetSum, s_budgetN;
    static long s_oom, s_oom0;

    // baselines
    static long s_t0, s_alloc0, s_pause0Ticks, s_req0;
    static int s_c0, s_c1, s_c2;
    static TimeSpan s_cpu0;
    static long[] s_arena0 = new long[ArenaApi.CounterCount];

    // M3
    static long[] s_m3Prom = null!, s_m3AllocWin = null!, s_m3AllocBetween = null!, s_m3Gen = null!;
    static int s_m3N;
    static readonly long[] s_m3StartProm = new long[50], s_m3StartAllocWin = new long[50], s_m3StartAllocBetween = new long[50], s_m3StartGen = new long[50];
    static int s_m3StartN;
    static long s_m3EntryAlloc, s_m3LastAfterGc;
    // v2 diagnostics: gen0 live after the forced GC, gen1 growth during it, and new survivors
    // (promoted minus what was already live in gen0 after the previous forced GC)
    static long[] s_m3Gen0Live = null!, s_m3Gen1Growth = null!, s_m3New = null!;
    static readonly long[] s_m3StartGen0Live = new long[50], s_m3StartGen1Growth = new long[50], s_m3StartNew = new long[50];
    static long s_m3PrevGen0Live;

    public static void Init()
    {
        s_enabled = Environment.GetEnvironmentVariable("INSTR") != "0";
        s_m3 = Environment.GetEnvironmentVariable("M3") == "1";
        s_lat = new long[s_limited ? ReqCapLimited : ReqCap];
        s_flags = new byte[s_limited ? ReqCapLimited : ReqCap];
        s_gc = new GcRec[s_limited ? GcCapLimited : GcCap];
        Array.Fill(s_lat, 0); Array.Fill(s_flags, (byte)0);
        if (s_m3)
        {
            s_m3Prom = new long[M3Cap]; s_m3Gen = new long[M3Cap]; s_m3Gen0Live = new long[M3Cap]; s_m3Gen1Growth = new long[M3Cap]; s_m3New = new long[M3Cap]; s_m3AllocWin = new long[M3Cap]; s_m3AllocBetween = new long[M3Cap];
            s_m3LastAfterGc = GC.GetTotalAllocatedBytes(true);
        }
        s_lastSeenIndex = GC.GetGCMemoryInfo(GCKind.Any).Index;
        s_budget = typeof(GC).GetMethod("GetGenerationBudget", BindingFlags.NonPublic | BindingFlags.Static)?.CreateDelegate<Func<int, long>>();
        AppDomain.CurrentDomain.FirstChanceException += static (_, e) => { if (e.Exception is OutOfMemoryException) Interlocked.Increment(ref s_oom); };
        // In M3 mode the sentinel is off: its finalizable object would itself be promoted by every forced GC.
        if (!s_m3) _ = new GcSentinel();
    }

    public static Task Invoke(HttpContext ctx, RequestDelegate next)
    {
        if (ctx.Request.Path.StartsWithSegments("/ctl"))
            return next(ctx);
        if (!s_enabled)
        {
            Interlocked.Increment(ref s_reqTotal);
            return next(ctx);
        }
        long t0 = Stopwatch.GetTimestamp();
        int g0 = GC.CollectionCount(0);
        int th = Environment.CurrentManagedThreadId;
        if (s_m3) s_m3EntryAlloc = GC.GetTotalAllocatedBytes(true);
        Interlocked.Increment(ref s_inFlight);
        Task t;
        try { t = next(ctx); }
        catch { Interlocked.Decrement(ref s_inFlight); throw; }
        if (t.IsCompletedSuccessfully)
        {
            Complete(t0, g0, th);
            return Task.CompletedTask;
        }
        return Awaited(t, t0, g0, th);
    }

    static async Task Awaited(Task t, long t0, int g0, int th)
    {
        try { await t.ConfigureAwait(false); }
        finally
        {
            // M3REL=1: drop this frame's reference to the completed inner task before measuring,
            // so the forced GC does not see the endpoint's completed state machine through the middleware.
            if (s_m3Release) t = null!;
            Complete(t0, g0, th);
        }
    }

    static void Complete(long t0, int g0, int th)
    {
        long t1 = Stopwatch.GetTimestamp();
        int g1 = GC.CollectionCount(0);
        int th1 = Environment.CurrentManagedThreadId;
        Interlocked.Decrement(ref s_inFlight);
        Interlocked.Increment(ref s_reqTotal);
        if (s_measuring)
        {
            int i = Interlocked.Increment(ref s_n) - 1;
            if (i < s_lat.Length)
            {
                s_lat[i] = t1 - t0;
                s_flags[i] = (byte)((g1 != g0 ? 1 : 0) | (th1 != th ? 2 : 0));
            }
        }
        if (s_m3) M3Collect();
    }

    static void M3Collect()
    {
        long before = GC.GetTotalAllocatedBytes(true);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        var mi = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        long prom = mi.PromotedBytes;
        int gen = mi.Generation; // the GC may escalate a requested gen0 collection to gen1
        var gi = mi.GenerationInfo;
        long gen0Live = gi[0].SizeAfterBytes - gi[0].FragmentationAfterBytes;
        long gen1Growth = (gi[1].SizeAfterBytes - gi[1].FragmentationAfterBytes) - (gi[1].SizeBeforeBytes - gi[1].FragmentationBeforeBytes);
        long newSurv = Math.Max(0, prom - s_m3PrevGen0Live);
        s_m3PrevGen0Live = gen0Live;
        long win = before - s_m3EntryAlloc;
        long between = before - s_m3LastAfterGc;
        s_m3LastAfterGc = GC.GetTotalAllocatedBytes(true);
        if (s_m3StartN < 50)
        {
            s_m3StartProm[s_m3StartN] = prom; s_m3StartGen[s_m3StartN] = gen; s_m3StartGen0Live[s_m3StartN] = gen0Live; s_m3StartGen1Growth[s_m3StartN] = gen1Growth; s_m3StartNew[s_m3StartN] = newSurv; s_m3StartAllocWin[s_m3StartN] = win; s_m3StartAllocBetween[s_m3StartN] = between;
            s_m3StartN++;
        }
        if (s_measuring && s_m3N < M3Cap)
        {
            s_m3Prom[s_m3N] = prom; s_m3Gen[s_m3N] = gen; s_m3Gen0Live[s_m3N] = gen0Live; s_m3Gen1Growth[s_m3N] = gen1Growth; s_m3New[s_m3N] = newSurv; s_m3AllocWin[s_m3N] = win; s_m3AllocBetween[s_m3N] = between;
            s_m3N++;
        }
    }

    public static long Gen0Budget() => s_budget?.Invoke(0) ?? -1;

    public static string GcConfigLine()
    {
        var cfg = GC.GetConfigurationVariables();
        string V(string k) => cfg.TryGetValue(k, out var v) ? v.ToString()! : "absent";
        return $"server={GCSettings.IsServerGC} Gen0Size={V("Gen0Size")} GCGen0MaxBudget={V("GCGen0MaxBudget")} " +
            $"GCHeapHardLimit={V("GCHeapHardLimit")} HeapCount={V("HeapCount")} " +
            $"GCDynamicAdaptationMode={V("GCDynamicAdaptationMode")} gen0Budget={Gen0Budget()} " +
            $"env.GCgen0size={Environment.GetEnvironmentVariable("DOTNET_GCgen0size") ?? "unset"} " +
            $"env.GCGen0MaxBudget={Environment.GetEnvironmentVariable("DOTNET_GCGen0MaxBudget") ?? "unset"} " +
            $"env.GCHeapHardLimit={Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit") ?? "unset"} " +
            $"env.GCArenaSiteBackoffBytes={Environment.GetEnvironmentVariable("DOTNET_GCArenaSiteBackoffBytes") ?? "unset"} " +
            $"siteBackoff={(ArenaApi.SiteBackoff ? "present" : "absent")}";
    }

    static void NoteBudget()
    {
        long b = Gen0Budget();
        if (b < 0) return;
        lock (s_gcLock)
        {
            if (s_budgetN == 0 || b < s_budgetMin) s_budgetMin = b;
            if (s_budgetN == 0 || b > s_budgetMax) s_budgetMax = b;
            s_budgetSum += b; s_budgetN++;
        }
    }

    public static void OnGc()
    {
        // GC.GetGCMemoryInfo allocates its generation and pause arrays; on a heap held at GCHeapHardLimit it
        // throws OutOfMemoryException, and from the sentinel's finalizer that aborts the process (observed as
        // a silent SIGABRT during the warm-up of limited rows). A skipped sample is a missed GC, not a fault.
        try { OnGcCore(); }
        catch (OutOfMemoryException)
        {
            lock (s_gcLock) s_missed++;
        }
    }

    static void OnGcCore()
    {
        int inFlight = Volatile.Read(ref s_inFlight);
        if (s_measuring) NoteBudget();
        var eph = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        var bg = GC.GetGCMemoryInfo(GCKind.Background);
        if (s_measuring)
        {
            long committed = Math.Max(eph.TotalCommittedBytes, Math.Max(full.TotalCommittedBytes, bg.TotalCommittedBytes));
            if (committed > Volatile.Read(ref s_peakCommitted)) Volatile.Write(ref s_peakCommitted, committed);
        }
        lock (s_gcLock)
        {
            long maxIndex = Math.Max(eph.Index, Math.Max(full.Index, bg.Index));
            long newSeen = 0;
            Span<(long idx, int kind)> cand = stackalloc (long, int)[3];
            int nc = 0;
            if (eph.Index > s_lastEph) { cand[nc++] = (eph.Index, 0); s_lastEph = eph.Index; }
            if (full.Index > s_lastFull) { cand[nc++] = (full.Index, 1); s_lastFull = full.Index; }
            if (bg.Index > s_lastBg) { cand[nc++] = (bg.Index, 2); s_lastBg = bg.Index; }
            // sort by index
            for (int a = 0; a < nc; a++)
                for (int b = a + 1; b < nc; b++)
                    if (cand[b].idx < cand[a].idx) (cand[a], cand[b]) = (cand[b], cand[a]);
            for (int k = 0; k < nc; k++)
            {
                if (cand[k].idx <= s_lastSeenIndex) continue;
                newSeen++;
                var info = cand[k].kind switch { 0 => eph, 1 => full, _ => bg };
                if (s_measuring && s_gcN < s_gc.Length)
                {
                    var g = info.GenerationInfo;
                    double pause = 0;
                    foreach (var p in info.PauseDurations) pause += p.TotalMilliseconds;
                    s_gc[s_gcN++] = new GcRec
                    {
                        Index = info.Index,
                        Gen = info.Generation,
                        Kind = cand[k].kind,
                        InFlight = inFlight,
                        Promoted = info.PromotedBytes,
                        PauseMs = pause,
                        Gen1SizeBefore = g[1].SizeBeforeBytes,
                        Gen1SizeAfter = g[1].SizeAfterBytes,
                        Gen1FragBefore = g[1].FragmentationBeforeBytes,
                        Gen1FragAfter = g[1].FragmentationAfterBytes,
                    };
                }
            }
            if (maxIndex > s_lastSeenIndex)
            {
                if (s_measuring) s_missed += (maxIndex - s_lastSeenIndex) - newSeen;
                s_lastSeenIndex = maxIndex;
            }
        }
    }

    public static void Reset()
    {
        s_measuring = false;
        lock (s_gcLock) { s_gcN = 0; s_missed = 0; s_budgetN = 0; s_budgetSum = 0; s_budgetMin = s_budgetMax = 0; }
        s_oom0 = Interlocked.Read(ref s_oom);
        NoteBudget();
        try { s_peakCommitted = GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes; }
        catch (OutOfMemoryException) { s_peakCommitted = 0; }
        s_n = 0; s_m3N = 0;
        s_c0 = GC.CollectionCount(0); s_c1 = GC.CollectionCount(1); s_c2 = GC.CollectionCount(2);
        s_pause0Ticks = GC.GetTotalPauseDuration().Ticks;
        s_cpu0 = Environment.CpuUsage.TotalTime;
        s_req0 = Interlocked.Read(ref s_reqTotal);
        s_alloc0 = GC.GetTotalAllocatedBytes(true);
        s_arena0 = ArenaApi.Snapshot();
        s_t0 = Stopwatch.GetTimestamp();
        s_measuring = true;
    }

    public static string Dump(bool compact = false)
    {
        s_measuring = false;
        long t1 = Stopwatch.GetTimestamp();
        long alloc1 = GC.GetTotalAllocatedBytes(true);
        long req1 = Interlocked.Read(ref s_reqTotal);
        int c0 = GC.CollectionCount(0) - s_c0, c1 = GC.CollectionCount(1) - s_c1, c2 = GC.CollectionCount(2) - s_c2;
        double pauseMs = TimeSpan.FromTicks(GC.GetTotalPauseDuration().Ticks - s_pause0Ticks).TotalMilliseconds;
        double cpuMs = (Environment.CpuUsage.TotalTime - s_cpu0).TotalMilliseconds;
        double wallMs = Stopwatch.GetElapsedTime(s_t0, t1).TotalMilliseconds;
        long requests = req1 - s_req0;

        var cfg = GC.GetConfigurationVariables();
        var d = new Dictionary<string, object?>
        {
            ["gcConfig"] = new Dictionary<string, object?>
            {
                ["isServerGC"] = GCSettings.IsServerGC,
                ["latencyMode"] = GCSettings.LatencyMode.ToString(),
                ["concurrent"] = cfg.TryGetValue("ConcurrentGC", out var cc) ? cc : null,
                ["all"] = cfg.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()),
                ["heapCount"] = cfg.TryGetValue("HeapCount", out var hc) ? hc : null,
                ["processorCount"] = Environment.ProcessorCount,
                ["instr"] = s_enabled,
                ["m3"] = s_m3,
            },
            ["wallMs"] = wallMs,
            ["cpuMs"] = cpuMs,
            ["cpuPerRequestUs"] = requests > 0 ? cpuMs * 1000.0 / requests : 0,
            ["requests"] = requests,
            ["rps"] = requests / (wallMs / 1000.0),
            ["allocatedBytes"] = alloc1 - s_alloc0,
            ["bytesPerRequest"] = requests > 0 ? (double)(alloc1 - s_alloc0) / requests : 0,
            ["gen0Count"] = c0 - c1,          // GCs that condemned gen0 only
            ["gen1Count"] = c1 - c2,          // GCs that condemned gen1
            ["gen2Count"] = c2,               // GCs that condemned gen2
            ["collectionCount0"] = c0,        // GC.CollectionCount(0) delta (all GCs)
            ["pauseTotalMs"] = pauseMs,
            ["pauseShareWall"] = pauseMs / wallMs,
            ["pauseShareCpu"] = cpuMs > 0 ? pauseMs / cpuMs : 0,
        };

        d["peakRssBytes"] = ProcStatusBytes("VmHWM:");
        long peakCommitted = Volatile.Read(ref s_peakCommitted);
        try { peakCommitted = Math.Max(peakCommitted, GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes); }
        catch (OutOfMemoryException) { }
        d["peakCommittedBytes"] = peakCommitted;
        d["rssBytes"] = ProcStatusBytes("VmRSS:");
        lock (s_gcLock)
            d["gen0Budget"] = new Dictionary<string, object?>
            {
                ["now"] = Gen0Budget(), ["min"] = s_budgetMin, ["max"] = s_budgetMax,
                ["mean"] = s_budgetN > 0 ? (double)s_budgetSum / s_budgetN : 0, ["samples"] = s_budgetN,
            };
        d["oomThrown"] = Interlocked.Read(ref s_oom) - s_oom0;
        d["oomThrownSinceStart"] = Interlocked.Read(ref s_oom);
        d["arena"] = ArenaDump();

        // Per-GC counters, read under the lock without a copy (the compact dump needs only these; the full
        // per-GC and request-level derivations below allocate tens of megabytes).
        int gcN, byGen0 = 0, byGen1 = 0, byGen2 = 0, byKind0 = 0, byKind1 = 0, byKind2 = 0;
        long missed;
        lock (s_gcLock)
        {
            gcN = s_gcN; missed = s_missed;
            for (int i = 0; i < gcN; i++)
            {
                GcRec g = s_gc[i];
                if (g.Gen == 0) byGen0++; else if (g.Gen == 1) byGen1++; else byGen2++;
                if (g.Kind == 0) byKind0++; else if (g.Kind == 1) byKind1++; else byKind2++;
            }
        }
        d["gcRecorded"] = gcN;
        d["gcMissed"] = missed;
        d["recordedByGen"] = new[] { byGen0, byGen1, byGen2 };
        // Collections of the measured window by kind: ephemeral, full blocking, background. And the index
        // of the process's last background GC (0: none since the process started).
        d["recordedByKind"] = new[] { byKind0, byKind1, byKind2 };
        try { d["lastBackgroundGcIndex"] = GC.GetGCMemoryInfo(GCKind.Background).Index; }
        catch (OutOfMemoryException) { d["lastBackgroundGcIndex"] = s_lastBg; }
        d["compact"] = compact;
        d["instrCaps"] = new[] { s_lat.Length, s_gc.Length };
        if (compact)
            return JsonSerializer.Serialize(d);
        GcRec[] gcs;
        lock (s_gcLock) { gcs = s_gc.AsSpan(0, s_gcN).ToArray(); }
        var ephProm = gcs.Where(g => g.Kind == 0).Select(g => (double)g.Promoted).ToArray();
        d["promotedPerEphemeralMean"] = Mean(ephProm);
        d["promotedPerEphemeralP99"] = Pct(ephProm, 0.99);
        d["ephemeralRecorded"] = ephProm.Length;
        d["inFlightAtGcMean"] = Mean(gcs.Select(g => (double)g.InFlight).ToArray());
        var pauses = gcs.Select(g => g.PauseMs).ToArray();
        d["pausePerGcP50Ms"] = Pct(pauses, 0.50);
        d["pausePerGcP99Ms"] = Pct(pauses, 0.99);
        d["pausePerGcMaxMs"] = pauses.Length > 0 ? pauses.Max() : 0;

        // M2: transient promotion through gen1, between consecutive observed gen1 GCs with no gap.
        long dead = 0, enteredFromGen0 = 0; int intervals = 0;
        bool haveAnchor = false; long anchorLive = 0, gen0Prom = 0, expectIndex = 0;
        foreach (var g in gcs.OrderBy(x => x.Index))
        {
            if (haveAnchor && g.Index != expectIndex) { haveAnchor = false; } // gap: GC not observed
            if (g.Gen >= 2 || g.Kind != 0) { haveAnchor = false; expectIndex = g.Index + 1; continue; }
            if (g.Gen == 0)
            {
                if (haveAnchor) gen0Prom += g.Promoted;
                expectIndex = g.Index + 1;
                continue;
            }
            // gen1 GC
            long liveAfter1 = g.Gen1SizeAfter - g.Gen1FragAfter;   // gen0 survivors now in gen1
            if (haveAnchor)
            {
                long liveBefore1 = g.Gen1SizeBefore - g.Gen1FragBefore; // everything that entered gen1 since last gen1 GC
                long gen0SurvThisGc = liveAfter1;
                long gen1Surv = Math.Max(0, g.Promoted - gen0SurvThisGc);
                long deadHere = Math.Max(0, liveBefore1 - gen1Surv);
                dead += deadHere;
                enteredFromGen0 += anchorLive + gen0Prom;
                intervals++;
            }
            haveAnchor = true; anchorLive = liveAfter1; gen0Prom = 0; expectIndex = g.Index + 1;
        }
        d["m2Intervals"] = intervals;
        d["m2DeadInGen1Bytes"] = dead;
        d["m2PromotedFromGen0Bytes"] = enteredFromGen0;
        d["m2DeadShare"] = enteredFromGen0 > 0 ? (double)dead / enteredFromGen0 : null;

        // Promotion out of gen0, as a share of the bytes allocated in the window: a gen0 GC's
        // promoted bytes, or for a gen1 GC the gen0 survivors it leaves in gen1 (the M2 anchor).
        // Scaled up by the ephemeral GCs the sentinel did not observe. Times the M2 dead share it
        // is the share of allocation that is promoted and then dies in gen1.
        long gen0PromRecorded = 0; int ephRec = 0;
        foreach (var g in gcs)
        {
            if (g.Kind != 0 || g.Gen >= 2) continue;
            ephRec++;
            gen0PromRecorded += g.Gen == 0 ? g.Promoted : g.Gen1SizeAfter - g.Gen1FragAfter;
        }
        int ephTotal = (c0 - c1) + (c1 - c2);
        long allocated = alloc1 - s_alloc0;
        double? promShare = ephRec > 0 && allocated > 0 ? gen0PromRecorded * ((double)Math.Max(ephTotal, ephRec) / ephRec) / allocated : null;
        d["promotedFromGen0RecordedBytes"] = gen0PromRecorded;
        d["promotedShareOfAlloc"] = promShare;
        d["promotedAndDeadShareOfAlloc"] = promShare.HasValue && enteredFromGen0 > 0 ? promShare.Value * dead / enteredFromGen0 : null;

        // request level
        int n = Math.Min(s_n, s_lat.Length);
        d["recordedRequests"] = n;
        if (n > 0)
        {
            double tickUs = 1_000_000.0 / Stopwatch.Frequency;
            var all = new double[n];
            var withGc = new List<double>(); var without = new List<double>();
            int moved = 0;
            for (int i = 0; i < n; i++)
            {
                double us = s_lat[i] * tickUs;
                all[i] = us;
                if ((s_flags[i] & 1) != 0) withGc.Add(us); else without.Add(us);
                if ((s_flags[i] & 2) != 0) moved++;
            }
            Array.Sort(all);
            var wg = withGc.ToArray(); Array.Sort(wg);
            var wo = without.ToArray(); Array.Sort(wo);
            d["latP50Us"] = SPct(all, 0.50); d["latP99Us"] = SPct(all, 0.99); d["latP999Us"] = SPct(all, 0.999); d["latMaxUs"] = all[^1];
            d["gen0DuringShare"] = (double)wg.Length / n;
            d["latWithGcP50Us"] = SPct(wg, 0.50); d["latWithGcP99Us"] = SPct(wg, 0.99);
            d["latNoGcP50Us"] = SPct(wo, 0.50); d["latNoGcP99Us"] = SPct(wo, 0.99);
            d["threadSwitchShare"] = (double)moved / n;
        }

        if (s_m3)
        {
            d["m3"] = M3Stats(s_m3Prom, s_m3AllocWin, s_m3AllocBetween, s_m3Gen, s_m3N);
            d["m3Startup"] = M3Stats(s_m3StartProm, s_m3StartAllocWin, s_m3StartAllocBetween, s_m3StartGen, s_m3StartN);
            d["m3v2"] = new Dictionary<string, object?>
            {
                ["newSurvivors"] = M3Stats(s_m3New, s_m3AllocWin, s_m3AllocBetween, s_m3Gen, s_m3N),
                ["gen1Growth"] = M3Stats(s_m3Gen1Growth, s_m3AllocWin, s_m3AllocBetween, s_m3Gen, s_m3N),
                ["gen0LiveAfter"] = M3Stats(s_m3Gen0Live, s_m3AllocWin, s_m3AllocBetween, s_m3Gen, s_m3N),
                ["startupNewSurvivors"] = M3Stats(s_m3StartNew, s_m3StartAllocWin, s_m3StartAllocBetween, s_m3StartGen, s_m3StartN),
                ["startupGen1Growth"] = M3Stats(s_m3StartGen1Growth, s_m3StartAllocWin, s_m3StartAllocBetween, s_m3StartGen, s_m3StartN),
            };
        }
        return JsonSerializer.Serialize(d);
    }

    // /proc/self/status value in bytes (VmHWM is the peak resident set of the process so far).
    static long ProcStatusBytes(string key)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
                if (line.StartsWith(key, StringComparison.Ordinal))
                    return long.Parse(line.AsSpan(key.Length).Trim().ToString().Split(' ')[0]) * 1024;
        }
        catch (IOException) { }
        return -1;
    }

    // Arena counters (ids in src/coreclr/gc/gcpriv.h, arena_counter_id) over the measured window.
    // Counters 0 and 36 are per allocation context (the dumping thread's), not totals; they are
    // reported raw. Every scope that opens either resets at close (counter 32, one region per
    // reset) or folds; the fold reasons below are the counters that record why.
    static Dictionary<string, object?> ArenaDump()
    {
        long[] now = ArenaApi.Snapshot();
        var delta = new long[now.Length];
        for (int i = 0; i < now.Length; i++) delta[i] = (i == 0 || i == 36) ? now[i] : now[i] - s_arena0[i];
        long opened = delta[1], closed = delta[2], reset = delta[32];
        var r = new Dictionary<string, object?>
        {
            ["present"] = ArenaApi.Present,
            ["scopesOpened"] = opened,
            ["scopesClosed"] = closed,
            ["inertEnters"] = delta[3],
            ["scopesReset"] = reset,
            ["scopesFolded"] = Math.Max(0, closed - reset),
            ["resetShare"] = closed > 0 ? (double)reset / closed : null,
            ["bytesAllocated"] = delta[4],
            ["bytesPerScope"] = opened > 0 ? (double)delta[4] / opened : null,
            ["foldReasons"] = new Dictionary<string, long>
            {
                ["escapedAtClose_42"] = delta[42],
                ["escapedFoldedAtGc_46"] = delta[46],
                ["closeCheckFolds_47"] = delta[47],
                ["closeCheckRootFolds_50"] = delta[50],
                ["closeCheckSkipped_51"] = delta[51],
                ["closeCheckStackHits_48"] = delta[48],
                ["closeCheckStackCleared_49"] = delta[49],
                ["regionsFoldedAtExit_6"] = delta[6],
                ["regionsFoldedAtCap_7"] = delta[7],
                ["regionsFoldedAtGc_8"] = delta[8],
                ["oracleViolatingCloses_37"] = delta[37],
            },
            ["escapesByPath"] = new Dictionary<string, long>
            {
                ["store_43"] = delta[43], ["handle_44"] = delta[44], ["syncblock_45"] = delta[45],
            },
            ["checkMisses_52"] = delta[52],
            ["safeMisses_53"] = delta[53],
            ["checkNanos_54"] = delta[54],
            ["checkNanosPerClose"] = closed > 0 ? (double)delta[54] / closed : null,
            ["siteCounters"] = ArenaApi.SiteBackoff ? new Dictionary<string, long>
            {
                // EE counters (src/coreclr/vm/comutilnative.cpp, the fixes branch): enters made inert at a
                // backed-off call site, probe enters there, sites that went inert, sites a probe re-admitted,
                // and enters whose site could not be found.
                ["inertEnters_100"] = delta[100], ["probes_101"] = delta[101], ["sitesBackedOff_102"] = delta[102],
                ["sitesReadmitted_103"] = delta[103], ["siteUnknown_104"] = delta[104],
                // A site usually goes inert during the warm-up, before the window, so its transition is not
                // in the delta; the absolute count says whether the shape's site is inert now.
                ["sitesInert_102"] = now[102],
            } : null,
            ["regionsAcquired_5"] = delta[5],
            ["regionsFoldedSpill_7"] = delta[7],
            ["lockFreeEnters_31"] = delta[31],
            ["bytesReclaimedClose_33"] = delta[33],
            ["bytesPerReset"] = reset > 0 ? (double)delta[33] / reset : null,
            ["cachedOnContext_36"] = now[36],
            // 576 (the bench2 runtime) ids; later branches reuse some of these numbers.
            ["gcsNoRegion_72"] = delta[72],
            ["spillsNoRegion_73"] = delta[73],
            ["wrongHintInert_74"] = delta[74],
            ["enterQuanta_75"] = delta[75],
            ["recycledEnters_76"] = delta[76],
            ["regionsFoldedSuspend_77"] = delta[77],
            ["sparseFolds_78"] = delta[78],
            ["sparseFoldCompactions_79"] = delta[79],
            ["sparseLeftOlder_80"] = delta[80],
            ["sparseLeftOlderMax_81"] = delta[81],
            ["regionsKept_82"] = delta[82],
            ["regionsKeptNow_83"] = now[83],
            ["suspendSpills_84"] = delta[84],
            ["bgcInert_85"] = delta[85],
            ["bgcBarrierSwitches_86"] = delta[86],
            ["bgcFoldedScopes_87"] = delta[87],
            ["gcsInPlace_9"] = delta[9],
            ["bytesWalked_10"] = delta[10],
            ["flow"] = new Dictionary<string, object?>
            {
                ["begun_71"] = delta[71], ["closed_72"] = delta[72],
                ["reclaimedWhole_73"] = delta[73], ["foldedSurvivors_74"] = delta[74],
                ["foldedParkedGcs_75"] = delta[75], ["foldedParkedCap_76"] = delta[76], ["foldedFullGc_77"] = delta[77], ["foldedSizeCap_78"] = delta[78],
                ["reclaimedWholeShare"] = (delta[73] + delta[74] + delta[78]) > 0 ? (double)delta[73] / (delta[73] + delta[74] + delta[78]) : null,
                ["attaches_79"] = delta[79], ["fanoutAttaches_80"] = delta[80], ["furtherArenas_81"] = delta[81],
                ["walkedBytes_82"] = delta[82], ["inPlaceBytes_83"] = delta[83], ["regionsNoCard_84"] = delta[84], ["regionsWithCard_85"] = delta[85],
                ["pendingBytes_86"] = delta[86], ["gcsWithPending_87"] = delta[87], ["fastCloses_88"] = delta[88], ["gcsByPendingBudget_89"] = delta[89],
                ["regionsReleased_90"] = delta[90], ["regionsFolded_91"] = delta[91], ["bytesReleased_92"] = delta[92],
                ["walkMicros_93"] = delta[93], ["gcsWalked_94"] = delta[94], ["closeAttached_95"] = delta[95], ["detaches_96"] = delta[96],
                ["oracleChecks_97"] = delta[97], ["parkedBytes_98"] = delta[98],
                ["walkedBytesPerGc"] = delta[94] > 0 ? (double)delta[82] / delta[94] : null,
                ["walkMicrosPerGc"] = delta[94] > 0 ? (double)delta[93] / delta[94] : null,
                ["pendingBytesPerGc"] = delta[87] > 0 ? (double)delta[86] / delta[87] : null,
                ["regionsWithCardShare"] = (delta[84] + delta[85]) > 0 ? (double)delta[85] / (delta[84] + delta[85]) : null,
                ["cardedObjectBytes_99"] = delta[99],
                ["cardedObjectBytesPerCardedRegion"] = delta[85] > 0 ? (double)delta[99] / delta[85] : null,
                ["walkedBytesPerRegion"] = (delta[84] + delta[85]) > 0 ? (double)delta[82] / (delta[84] + delta[85]) : null,
                ["overflowRescanned_100"] = delta[100], ["oracleRescues_101"] = delta[101], ["closedParked_102"] = delta[102],
                ["sharedCheckHits_103"] = delta[103], ["sharedCondemned_108"] = delta[108], ["sharedFolded_109"] = delta[109],
                ["sharedRegions_110"] = delta[110], ["sharedBlocks_111"] = delta[111],
                ["hybridFlows_150"] = delta[150], ["hybridRegionsFolded_151"] = delta[151], ["hintedPrivate_152"] = delta[152],
                ["budgetLast_181"] = now[181], ["budgetMin_182"] = now[182], ["budgetMax_183"] = now[183],
                ["declinedBarrier_184"] = delta[184], ["declinedNoGc_185"] = delta[185], ["declinedBackground_186"] = delta[186], ["declinedNoState_187"] = delta[187], ["fallbacks_188"] = delta[188], ["committedTotal_189"] = now[189], ["committedFree_190"] = now[190], ["committedDecommit_191"] = now[191], ["toDecommitSurplus_192"] = delta[192], ["toDecommitAged_193"] = delta[193], ["decommittedStep_194"] = delta[194], ["distFree_196"] = delta[196], ["distBudgetGens_197"] = delta[197], ["distBudgetFlow_198"] = delta[198], ["distSurplus_199"] = delta[199], ["returnedFree_200"] = delta[200],
            },
            // GCArenaFlowTiming=1: calls and nanoseconds per call of the flow entry points.
            ["flowTiming"] = now[148] == 0 ? null : new Dictionary<string, object?>
            {
                ["begin"] = Timing(delta, 136, now[148]), ["close"] = Timing(delta, 138, now[148]),
                ["switch"] = Timing(delta, 140, now[148]), ["newRegion"] = Timing(delta, 142, now[148]),
                ["releaseRegion"] = Timing(delta, 144, now[148]), ["retire"] = Timing(delta, 146, now[148]),
            },
            // GCArenaFlowTiming=1: lock waits and the decision's single-threaded sections;
            // GCArenaFlowFoldDiag=2: what keeps folded retired regions.
            ["flowLocks"] = now[148] == 0 ? null : new Dictionary<string, object?>
            {
                ["mslFlowRefillWaits"] = delta[154],
                ["mslFlowRefillWaitNsPerWait"] = delta[154] > 0 ? delta[155] * 1e9 / now[148] / delta[154] : null,
                ["mslFlowRefillWaitMsTotal"] = delta[155] * 1e3 / now[148],
                ["globalLockAcquired"] = delta[156], ["globalLockContended"] = delta[157],
                ["flowLockAcquired"] = delta[158], ["flowLockContended"] = delta[159],
                ["captureSurvived"] = Timing(delta, 160, now[148]), ["decidePending"] = Timing(delta, 162, now[148]),
            },
            ["foldKeptBy"] = Enumerable.Range(0, 8).Where(i => now[164 + 2 * i] != 0)
                .Select(i => (object)new Dictionary<string, object?> { ["type"] = TypeName(now[164 + 2 * i]), ["regions"] = delta[165 + 2 * i] })
                .Append(new Dictionary<string, object?> { ["type"] = "(other)", ["regions"] = delta[180] }).ToList(),
            // GCArenaCardCensus=1 (the mark-phase walk of arenas left in place): slots under a set
            // card, slots whose child is condemned under a set card and under a clear card, and the
            // referrer -> child type pairs of the slots that need a card (method tables resolved).
            ["cardCensus"] = new Dictionary<string, object?>
            {
                ["slotsUnderSetCard_104"] = delta[104],
                ["needCardCarded_105"] = delta[105],
                ["needCardUncarded_106"] = delta[106],
                ["pairsBeyondTable_107"] = delta[107],
                ["pairs"] = Enumerable.Range(0, 8)
                    .Where(i => now[112 + 3 * i] != 0)
                    .Select(i => (object)new Dictionary<string, object?>
                    {
                        ["referrer"] = TypeName(now[112 + 3 * i]),
                        ["child"] = TypeName(now[113 + 3 * i]),
                        ["slots"] = delta[114 + 3 * i],
                    }).ToList(),
            },
            ["counters"] = delta,
        };
        return r;
    }

    static Dictionary<string, object?> Timing(long[] delta, int id, long frequency) => new Dictionary<string, object?>
    {
        ["calls"] = delta[id],
        ["nsPerCall"] = delta[id] > 0 ? delta[id + 1] * 1e9 / frequency / delta[id] : null,
        ["msTotal"] = delta[id + 1] * 1e3 / frequency,
    };

    static string TypeName(long methodTable)
    {
        try
        {
            return Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr((IntPtr)methodTable))?.ToString() ?? ("mt 0x" + methodTable.ToString("x"));
        }
        catch (Exception)
        {
            return "mt 0x" + methodTable.ToString("x");
        }
    }

    static Dictionary<string, object?> M3Stats(long[] prom, long[] win, long[] between, long[] gens, int n)
    {
        var g0 = Enumerable.Range(0, n).Where(i => gens[i] == 0).Select(i => (double)prom[i]).OrderBy(x => x).ToArray();
        var p = prom.AsSpan(0, n).ToArray().Select(x => (double)x).ToArray();
        var share = new double[n];
        for (int i = 0; i < n; i++) share[i] = between[i] > 0 ? (double)prom[i] / between[i] : 0;
        var ps = (double[])p.Clone(); Array.Sort(ps);
        var ss = (double[])share.Clone(); Array.Sort(ss);
        return new Dictionary<string, object?>
        {
            ["n"] = n,
            ["promotedMean"] = Mean(p), ["promotedP50"] = SPct(ps, 0.5), ["promotedP99"] = SPct(ps, 0.99), ["promotedMax"] = n > 0 ? ps[^1] : 0,
            ["shareMean"] = Mean(share), ["shareP50"] = SPct(ss, 0.5), ["shareP99"] = SPct(ss, 0.99), ["shareMax"] = n > 0 ? ss[^1] : 0,
            ["shareOfTotals"] = n > 0 ? p.Sum() / between.AsSpan(0, n).ToArray().Sum() : 0,
            ["allocWindowMean"] = n > 0 ? win.AsSpan(0, n).ToArray().Average() : 0,
            ["allocBetweenGcMean"] = n > 0 ? between.AsSpan(0, n).ToArray().Average() : 0,
            ["escalatedToGen1"] = n - g0.Length,
            ["gen0OnlyPromotedMean"] = Mean(g0), ["gen0OnlyPromotedP99"] = SPct(g0, 0.99), ["gen0OnlyPromotedMax"] = g0.Length > 0 ? g0[^1] : 0,
        };
    }

    static double Mean(double[] a) => a.Length == 0 ? 0 : a.Average();
    static double Pct(double[] a, double q) { if (a.Length == 0) return 0; var s = (double[])a.Clone(); Array.Sort(s); return SPct(s, q); }
    static double SPct(double[] sorted, double q)
    {
        if (sorted.Length == 0) return 0;
        int i = (int)Math.Ceiling(q * sorted.Length) - 1;
        return sorted[Math.Clamp(i, 0, sorted.Length - 1)];
    }
}

namespace System.Runtime.CompilerServices
{
    // The compiler's opt-out from runtime-async generation, for /heavy-work-old-flow. CoreLib's
    // copy is internal; the compiler recognises the attribute by name.
    [AttributeUsage(AttributeTargets.Method)]
    sealed class RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) : Attribute
    {
        public bool RuntimeAsync { get; } = runtimeAsync;
    }
}
