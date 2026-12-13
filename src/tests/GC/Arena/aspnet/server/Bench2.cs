// Bench2 (t3/arena-bench2): three request shapes that are not the 145 KB synthetic order, to ask how
// much of a real service looks like it. Each has an unscoped endpoint and a -scoped twin that differ
// by the scope only; a twin does the same work on the same data (the per-request variation comes
// from one request counter, so the two see the same distribution, not the same bytes per request).
//
//   /api-orders, /api-orders-scoped   JSON API: a page of 50-100 order DTOs (nested address, 1-6 line
//                                     items, strings) built from in-memory seed data and serialised
//                                     with System.Text.Json (the app's JsonOptions metadata)
//   /api-orders-direct                the same page returned from the handler, so that the framework
//                                     serialises it to the response (the idiomatic minimal API; no
//                                     scoped twin: the serialisation awaits). A reference for what the
//                                     rent-serialise-write shape costs by itself.
//   /fortunes, /fortunes-scoped       the TechEmpower "fortunes" shape: 12 rows materialised from an
//                                     in-memory store (a new row object and a new string per row, as a
//                                     data reader makes them), one added, sorted, HTML-encoded and
//                                     rendered as a table. Small allocation per request.
//   /ingest, /ingest-scoped  (POST)   a JSON request body of about 4 KB (measure/bench2-ingest.json) is
//                                     read from the socket (the await), then parsed, validated,
//                                     priced against the catalogue, merged, sorted and answered in JSON
//
// The scoped twins use the shipped API, System.Runtime.ArenaScope.Open() and Dispose(), through
// ArenaScopeApi (the type is internal to CoreLib, so `using (ArenaScope.Open())` cannot be written in
// an application; the two dynamic methods of ArenaScopeApi are that statement). The scope is opened
// around the synchronous work only, after every await of the request body and before the await of the
// response write, and the buffers are rented before it opens: the rent-serialise-write shape of the
// existing endpoints (Buffered, Heavy), which the unscoped endpoints take as well.
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

static class Bench2
{
    public const int OrdersBufferSize = 256 * 1024;   // a page is 40-90 KB of JSON
    public const int FortunesBufferSize = 16 * 1024;  // the page is about 1.5 KB of HTML
    public const int IngestBodyMax = 64 * 1024;
    public const int IngestBufferSize = 32 * 1024;    // the answer is about 5 KB of JSON

    static JsonTypeInfo<OrdersPage> s_pageInfo = null!;
    static JsonTypeInfo<IngestRequest> s_requestInfo = null!;
    static JsonTypeInfo<IngestResponse> s_responseInfo = null!;
    static long s_seq;

    static Product[] s_products = null!;
    static Dictionary<string, Product> s_bySku = null!;
    static Customer[] s_customers = null!;
    static readonly string[] s_statuses = { "new", "paid", "packed", "shipped", "delivered", "returned" };
    static readonly string[] s_categories = { "tools", "garden", "kitchen", "office", "outdoor", "toys", "audio", "lighting" };
    static readonly string[] s_cities = { "Leeds", "Lyon", "Porto", "Gdansk", "Malmo", "Graz", "Gent", "Turku", "Cork", "Bergen" };
    static readonly string[] s_countries = { "GB", "FR", "PT", "PL", "SE", "AT", "BE", "FI", "IE", "NO" };
    static readonly HashSet<string> s_currencies = new(StringComparer.Ordinal) { "EUR", "GBP", "SEK", "NOK", "PLN" };
    static readonly DateTimeOffset s_epoch = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    // The fortunes of the TechEmpower benchmark's database.
    static readonly (int Id, string Message)[] s_fortunes =
    {
        (1, "fortune: No such file or directory"),
        (2, "A computer scientist is someone who fixes things that aren't broken."),
        (3, "After enough decimal places, nobody gives a damn."),
        (4, "A bad random number generator: 1, 1, 1, 1, 1, 4.33e+67, 1, 1, 1"),
        (5, "A computer program does what you tell it to do, not what you want it to do."),
        (6, "Emacs is a nice operating system, but I prefer UNIX. — Tom Christaensen"),
        (7, "Any program that runs right is obsolete."),
        (8, "A list is only as strong as its weakest link. — Donald Knuth"),
        (9, "Feature: A bug with seniority."),
        (10, "Computers make very fast, very accurate mistakes."),
        (11, "<script>alert(\"This should not be displayed in a browser alert box.\");</script>"),
        (12, "フレームワークのベンチマーク"),
    };

    // Everything here is made at start-up, outside any scope.
    public static void Init(JsonSerializerOptions options)
    {
        s_pageInfo = (JsonTypeInfo<OrdersPage>)options.GetTypeInfo(typeof(OrdersPage));
        s_requestInfo = (JsonTypeInfo<IngestRequest>)options.GetTypeInfo(typeof(IngestRequest));
        s_responseInfo = (JsonTypeInfo<IngestResponse>)options.GetTypeInfo(typeof(IngestResponse));

        var rng = new Rng(20261213);
        s_products = new Product[500];
        s_bySku = new Dictionary<string, Product>(s_products.Length, StringComparer.Ordinal);
        for (int i = 0; i < s_products.Length; i++)
        {
            string category = s_categories[i % s_categories.Length];
            var p = new Product(1000 + i, $"SKU-{i:D5}", $"{char.ToUpperInvariant(category[0])}{category.AsSpan(1)} item {i} ({(i % 7 == 0 ? "large" : "standard")})",
                category, 1.99m + rng.Next(20000) / 100m);
            s_products[i] = p;
            s_bySku[p.Sku] = p;
        }
        s_customers = new Customer[200];
        for (int i = 0; i < s_customers.Length; i++)
        {
            int city = rng.Next(s_cities.Length);
            s_customers[i] = new Customer(1 + i, $"Customer {i:D3} Ltd", $"orders{i}@customer{i:D3}.example", $"{1 + rng.Next(240)} Market Street",
                s_cities[city], s_countries[city]);
        }
    }

    public static ulong NextSeed() => (ulong)Interlocked.Increment(ref s_seq);

    // ------------------------------------------------------------------ 1. JSON API

    public static Task Orders(HttpContext ctx, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(OrdersBufferSize);
        int len;
        if (scoped)
        {
            ulong scope = ArenaScopeApi.Open();
            try { len = OrdersBody(buf); }
            finally { ArenaScopeApi.Dispose(scope); }
        }
        else
        {
            len = OrdersBody(buf);
        }
        return Write(ctx, buf, len, "application/json; charset=utf-8");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int OrdersBody(byte[] buf)
    {
        OrdersPage page = BuildOrdersPage(NextSeed());
        return Buffered.Serialize(buf, page, s_pageInfo);
    }

    public static OrdersPage BuildOrdersPage(ulong seed)
    {
        var rng = new Rng(seed);
        Customer customer = s_customers[rng.Next(s_customers.Length)];
        int count = 50 + rng.Next(51);
        DateTimeOffset now = s_epoch.AddMinutes(seed % 400_000);
        var orders = new List<OrderDto>(count);
        for (int i = 0; i < count; i++)
        {
            var lines = new List<OrderLineDto>();
            decimal subtotal = 0;
            int lineCount = 1 + rng.Next(6);
            for (int j = 0; j < lineCount; j++)
            {
                Product p = s_products[rng.Next(s_products.Length)];
                int quantity = 1 + rng.Next(5);
                decimal lineTotal = p.Price * quantity;
                subtotal += lineTotal;
                lines.Add(new OrderLineDto { ProductId = p.Id, Sku = p.Sku, Name = p.Name, Quantity = quantity, UnitPrice = p.Price, LineTotal = lineTotal });
            }
            decimal tax = Math.Round(subtotal * 0.2m, 2);
            orders.Add(new OrderDto
            {
                Id = new Guid((uint)rng.Next(int.MaxValue), (ushort)i, (ushort)customer.Id, 0x9a, 0x57, 0x1e, 0x2d, 0x3c, 0x4b, 0x5a, (byte)lineCount),
                Number = $"SO-{now.Year}-{100000 + rng.Next(900000)}",
                PlacedAt = now.AddMinutes(-(i * 37 + rng.Next(30))),
                Status = s_statuses[rng.Next(s_statuses.Length)],
                ShipTo = new AddressDto
                {
                    Name = customer.Name,
                    Line1 = customer.Street,
                    City = customer.City,
                    Country = customer.Country,
                    PostalCode = (10000 + rng.Next(89999)).ToString(),
                },
                Lines = lines,
                Subtotal = subtotal,
                Tax = tax,
                Total = subtotal + tax,
                Note = rng.Next(4) == 0 ? $"Leave with the neighbour at number {1 + rng.Next(200)}" : null,
            });
        }
        return new OrdersPage
        {
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            Email = customer.Email,
            Page = 1 + (int)(seed % 9),
            PageSize = count,
            TotalCount = count * 9 + rng.Next(count),
            Orders = orders,
        };
    }

    // ------------------------------------------------------------------ 2. fortunes

    public static Task Fortunes(HttpContext ctx, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(FortunesBufferSize);
        int len;
        if (scoped)
        {
            ulong scope = ArenaScopeApi.Open();
            try { len = FortunesBody(buf); }
            finally { ArenaScopeApi.Dispose(scope); }
        }
        else
        {
            len = FortunesBody(buf);
        }
        return Write(ctx, buf, len, "text/html; charset=utf-8");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int FortunesBody(byte[] buf)
    {
        List<Fortune> rows = FetchFortunes(NextSeed());
        rows.Add(new Fortune { Id = 0, Message = "Additional fortune added at request time." });
        rows.Sort(static (a, b) => string.CompareOrdinal(a.Message, b.Message));
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><title>Fortunes</title></head><body><table><tr><th>id</th><th>message</th></tr>");
        foreach (Fortune f in rows)
        {
            sb.Append("<tr><td>").Append(f.Id).Append("</td><td>").Append(HtmlEncoder.Default.Encode(f.Message)).Append("</td></tr>");
        }
        sb.Append("</table></body></html>");
        return Encoding.UTF8.GetBytes(sb.ToString(), buf);
    }

    // The rows as a data reader hands them over: a new object and a new string each, in an order that
    // varies with the request (the query has no ORDER BY).
    static List<Fortune> FetchFortunes(ulong seed)
    {
        var rows = new List<Fortune>();
        int start = (int)(seed % (ulong)s_fortunes.Length);
        for (int i = 0; i < s_fortunes.Length; i++)
        {
            (int id, string message) = s_fortunes[(start + i) % s_fortunes.Length];
            rows.Add(new Fortune { Id = id, Message = new string(message.AsSpan()) });
        }
        return rows;
    }

    // ------------------------------------------------------------------ 3. ingest (POST, JSON body)

    public static async Task Ingest(HttpContext ctx, bool scoped)
    {
        long declared = ctx.Request.ContentLength ?? -1;
        if (declared <= 0 || declared > IngestBodyMax)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        int n = (int)declared;
        byte[] body = ArrayPool<byte>.Shared.Rent(n);
        try
        {
            int read = 0;
            while (read < n)
            {
                int r = await ctx.Request.Body.ReadAsync(body.AsMemory(read, n - read));
                if (r == 0) break;
                read += r;
            }
            if (read != n)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            await IngestSync(ctx, body, n, scoped);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(body);
        }
    }

    // After the body has arrived: the synchronous work (in the scope, for the twin), then the write.
    static Task IngestSync(HttpContext ctx, byte[] body, int n, bool scoped)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(IngestBufferSize);
        int len;
        if (scoped)
        {
            ulong scope = ArenaScopeApi.Open();
            try { len = IngestBody(body, n, buf); }
            finally { ArenaScopeApi.Dispose(scope); }
        }
        else
        {
            len = IngestBody(body, n, buf);
        }
        return Write(ctx, buf, len, "application/json; charset=utf-8");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int IngestBody(byte[] body, int n, byte[] buf)
    {
        ulong seed = NextSeed();
        IngestRequest? request = JsonSerializer.Deserialize(body.AsSpan(0, n), s_requestInfo);
        IngestResponse response = Process(request, seed);
        return Buffered.Serialize(buf, response, s_responseInfo);
    }

    // Validate, price against the catalogue, merge the lines of one product, sort, total.
    static IngestResponse Process(IngestRequest? request, ulong seed)
    {
        var errors = new List<string>();
        var response = new IngestResponse { Errors = errors, OrderNumber = $"IN-{seed:D10}" };
        if (request is null)
        {
            errors.Add("body: empty");
            return response;
        }
        Customer? customer = request.CustomerId >= 1 && request.CustomerId <= s_customers.Length ? s_customers[request.CustomerId - 1] : null;
        if (customer is null) errors.Add($"customerId: {request.CustomerId} is not a customer");
        if (request.Currency is null || !s_currencies.Contains(request.Currency)) errors.Add($"currency: '{request.Currency}' is not supported");
        if (request.ShipTo is null) errors.Add("shipTo: required");
        else if (string.IsNullOrWhiteSpace(request.ShipTo.PostalCode)) errors.Add("shipTo.postalCode: required");
        if (request.Items is null || request.Items.Count == 0) errors.Add("items: at least one item is required");
        else if (request.Items.Count > 200) errors.Add($"items: {request.Items.Count} items, at most 200");

        var merged = new Dictionary<string, PricedLine>(StringComparer.Ordinal);
        if (request.Items is not null)
        {
            for (int i = 0; i < request.Items.Count && i < 200; i++)
            {
                IngestItem item = request.Items[i];
                if (item.Sku is null || !s_bySku.TryGetValue(item.Sku, out Product? product))
                {
                    errors.Add($"items[{i}].sku: '{item.Sku}' is not in the catalogue");
                    continue;
                }
                if (item.Quantity < 1 || item.Quantity > 1000)
                {
                    errors.Add($"items[{i}].quantity: {item.Quantity} is out of range for {item.Sku}");
                    continue;
                }
                bool overridden = item.UnitPrice > 0 && item.UnitPrice >= product.Price * 0.5m && item.UnitPrice <= product.Price * 1.5m;
                decimal price = overridden ? item.UnitPrice : product.Price;
                if (item.Note is { Length: > 200 }) errors.Add($"items[{i}].note: {item.Note.Length} characters, at most 200");
                if (merged.TryGetValue(product.Sku, out PricedLine? line))
                {
                    line.Quantity += item.Quantity;
                    line.LineTotal += price * item.Quantity;
                }
                else
                {
                    merged.Add(product.Sku, new PricedLine
                    {
                        ProductId = product.Id,
                        Sku = product.Sku,
                        Name = product.Name,
                        Category = product.Category,
                        Quantity = item.Quantity,
                        UnitPrice = price,
                        ListPrice = product.Price,
                        LineTotal = price * item.Quantity,
                        PriceOverridden = overridden && price != product.Price,
                        Note = string.IsNullOrWhiteSpace(item.Note) ? null : item.Note.Trim().ToUpperInvariant(),
                    });
                }
            }
        }
        var lines = new List<PricedLine>(merged.Values);
        lines.Sort(static (a, b) =>
        {
            int c = string.CompareOrdinal(a.Category, b.Category);
            return c != 0 ? c : string.CompareOrdinal(a.Sku, b.Sku);
        });
        decimal subtotal = 0;
        int itemCount = 0;
        foreach (PricedLine l in lines)
        {
            subtotal += l.LineTotal;
            itemCount += l.Quantity;
        }
        // The per-request variation: one request in four has a coupon tier.
        int tier = (int)(seed % 4);
        decimal discount = tier == 0 ? 0 : Math.Round(subtotal * (0.025m * tier), 2);
        decimal taxRate = customer is null ? 0.2m : 0.17m + (customer.Id % 9) * 0.01m;
        decimal tax = Math.Round((subtotal - discount) * taxRate, 2);
        response.Accepted = lines.Count > 0 && customer is not null;
        response.CustomerId = request.CustomerId;
        response.CustomerName = customer?.Name;
        response.Currency = request.Currency;
        response.Coupon = tier == 0 ? null : $"{request.Coupon ?? "TIER"}-{tier * 25}";
        response.ShipTo = request.ShipTo;
        response.Lines = lines;
        response.ItemCount = itemCount;
        response.Subtotal = subtotal;
        response.Discount = discount;
        response.Tax = tax;
        response.Total = subtotal - discount + tax;
        if (request.Metadata is not null)
        {
            response.Tags = new Dictionary<string, string>(request.Metadata.Count + 1, StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in request.Metadata) response.Tags[kv.Key.ToLowerInvariant()] = kv.Value;
            response.Tags["lines"] = lines.Count.ToString();
        }
        return response;
    }

    // ------------------------------------------------------------------ the write

    static async Task Write(HttpContext ctx, byte[] buf, int len, string contentType)
    {
        try
        {
            HttpResponse resp = ctx.Response;
            resp.StatusCode = 200;
            resp.ContentType = contentType;
            resp.ContentLength = len;
            await resp.Body.WriteAsync(buf.AsMemory(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    struct Rng
    {
        ulong _s;
        public Rng(ulong seed)
        {
            _s = seed * 0x9E3779B97F4A7C15UL + 0xD1B54A32D192ED03UL;
            if (_s == 0) _s = 1;
            Next(2); Next(2);
        }

        public int Next(int n)
        {
            _s ^= _s << 13;
            _s ^= _s >> 7;
            _s ^= _s << 17;
            return (int)((_s >> 33) % (ulong)n);
        }
    }
}

// Seed data (immutable, shared by every request).
public sealed record Product(int Id, string Sku, string Name, string Category, decimal Price);
public sealed record Customer(int Id, string Name, string Email, string Street, string City, string Country);

// 1. JSON API
public sealed class OrdersPage
{
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public string Email { get; set; } = "";
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public List<OrderDto> Orders { get; set; } = null!;
}

public sealed class OrderDto
{
    public Guid Id { get; set; }
    public string Number { get; set; } = "";
    public DateTimeOffset PlacedAt { get; set; }
    public string Status { get; set; } = "";
    public AddressDto ShipTo { get; set; } = null!;
    public List<OrderLineDto> Lines { get; set; } = null!;
    public decimal Subtotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
    public string? Note { get; set; }
}

public sealed class AddressDto
{
    public string Name { get; set; } = "";
    public string Line1 { get; set; } = "";
    public string City { get; set; } = "";
    public string Country { get; set; } = "";
    public string PostalCode { get; set; } = "";
}

public sealed class OrderLineDto
{
    public int ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
}

// 2. fortunes
public sealed class Fortune
{
    public int Id { get; set; }
    public string Message { get; set; } = "";
}

// 3. ingest
public sealed class IngestRequest
{
    public int CustomerId { get; set; }
    public string? Currency { get; set; }
    public string? Coupon { get; set; }
    public AddressDto? ShipTo { get; set; }
    public List<IngestItem>? Items { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
}

public sealed class IngestItem
{
    public string? Sku { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public string? Note { get; set; }
}

public sealed class IngestResponse
{
    public string OrderNumber { get; set; } = "";
    public bool Accepted { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? Currency { get; set; }
    public string? Coupon { get; set; }
    public AddressDto? ShipTo { get; set; }
    public List<string> Errors { get; set; } = null!;
    public List<PricedLine>? Lines { get; set; }
    public int ItemCount { get; set; }
    public decimal Subtotal { get; set; }
    public decimal Discount { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
    public Dictionary<string, string>? Tags { get; set; }
}

public sealed class PricedLine
{
    public int ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal ListPrice { get; set; }
    public decimal LineTotal { get; set; }
    public bool PriceOverridden { get; set; }
    public string? Note { get; set; }
}
