using System.Threading.Channels;
using Enigma.Postgres;

namespace Mise;

public sealed record PageView(string Visitor, string Path, string ReferrerHost, string Source, string Medium);

/// <summary>Records page views in the background in batches, so tracking never slows a page down.</summary>
public sealed class PageViewWriter : IAsyncDisposable
{
    private readonly Channel<PageView> _queue = Channel.CreateBounded<PageView>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly PgPool _db;
    private readonly Task _worker;

    public PageViewWriter(PgPool db)
    {
        _db = db;
        _worker = Task.Run(RunAsync);
    }

    public void Add(PageView v) => _queue.Writer.TryWrite(v);

    private async Task RunAsync()
    {
        var batch = new List<PageView>(200);
        while (await _queue.Reader.WaitToReadAsync())
        {
            while (batch.Count < 200 && _queue.Reader.TryRead(out PageView? v)) { batch.Add(v); }
            try { await FlushAsync(batch); }
            catch (Exception ex) { Console.Error.WriteLine("[analytics] could not save page views: " + ex.Message); }
            batch.Clear();
            await Task.Delay(200);
        }
    }

    public Task FlushAsync(List<PageView> b) => b.Count == 0 ? Task.CompletedTask : _db.ExecuteAsync(
        "insert into page_views (visitor, path, referrer_host, source, medium) select * from unnest($1::text[], $2::text[], $3::text[], $4::text[], $5::text[])",
        (object)b.Select(x => x.Visitor).ToArray(), (object)b.Select(x => x.Path).ToArray(), (object)b.Select(x => x.ReferrerHost).ToArray(),
        (object)b.Select(x => x.Source).ToArray(), (object)b.Select(x => x.Medium).ToArray());

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.Complete();
        await Task.WhenAny(_worker, Task.Delay(3000));
    }
}

public sealed record SalesSummary(long Orders, long NetCents);

public sealed record SourceRow(string Source, int Visitors, int Views);

public sealed record LiveStats(int VisitorsNow, int ViewsLast30, int[] PerMinute, List<SourceRow> Sources, List<(string Path, int Views)> Pages);

public static class Analytics
{
    public static async Task<SalesSummary> SalesSinceAsync(IPgExecutor db, DateTimeOffset since) =>
        (await db.QueryFirstOrDefaultAsync("select count(*), coalesce(sum(total_cents - refunded_cents), 0)::bigint from orders where status <> 'cancelled' and created_at >= $1",
            r => new SalesSummary(r.GetLong(0), r.GetLong(1)), since))!;

    public static async Task<LiveStats> LiveAsync(IPgExecutor db)
    {
        Task<int> now = db.ScalarAsync<int>("select count(distinct visitor)::int from page_views where at > now() - interval '5 minutes'");
        Task<List<(int, int)>> perMin = db.QueryAsync("select (extract(epoch from now() - date_trunc('minute', at)) / 60)::int as ago, count(*)::int from page_views where at > now() - interval '30 minutes' group by 1", r => (r.GetInt(0), r.GetInt(1)));
        Task<List<SourceRow>> sources = db.QueryAsync("select source, count(distinct visitor)::int, count(*)::int from page_views where at > now() - interval '30 minutes' group by source order by 2 desc, 1 limit 8", r => new SourceRow(r.GetString(0), r.GetInt(1), r.GetInt(2)));
        Task<List<(string, int)>> pages = db.QueryAsync("select path, count(*)::int from page_views where at > now() - interval '30 minutes' group by path order by 2 desc, 1 limit 8", r => (r.GetString(0), r.GetInt(1)));
        await Task.WhenAll(now, perMin, sources, pages);
        int[] series = new int[30];
        foreach ((int ago, int c) in perMin.Result) { if (ago is >= 0 and < 30) { series[29 - ago] = c; } }
        return new LiveStats(now.Result, series.Sum(), series, sources.Result, pages.Result);
    }
}

public sealed record ReportColumn(string Key, string Title, string Kind);

public sealed record ReportDef(string Key, string Title, string Description, string Sql, ReportColumn[] Columns, bool UsesRange = true, bool UsesGroup = false);

public sealed record ReportResult(ReportDef Def, List<string?[]> Rows);

/// <summary>Reports are fixed SQL with only the date range and a whitelisted group unit passed as parameters.</summary>
public static class Reports
{
    private static ReportColumn T(string k, string t) => new(k, t, "text");
    private static ReportColumn N(string k, string t) => new(k, t, "int");
    private static ReportColumn M(string k, string t) => new(k, t, "money");

    public static readonly ReportDef[] All =
    [
        new("sales", "Sales over time", "Orders, revenue, discounts, shipping and refunds per period (cancelled orders excluded).",
            "select date_trunc($3::text, created_at)::date::text, count(*), sum(subtotal_cents), sum(discount_cents), sum(shipping_cents), sum(refunded_cents), sum(total_cents - refunded_cents) from orders where status <> 'cancelled' and created_at >= $1 and created_at < $2 group by 1 order by 1",
            [T("period", "Period"), N("orders", "Orders"), M("gross", "Gross sales"), M("discounts", "Discounts"), M("shipping", "Shipping"), M("refunds", "Refunds"), M("net", "Net revenue")], true, true),
        new("products", "Sales by product", "Units sold and revenue for each product.",
            "select i.title, sum(i.quantity), sum(i.price_cents * i.quantity) from order_items i join orders o on o.id = i.order_id where o.status <> 'cancelled' and o.created_at >= $1 and o.created_at < $2 group by i.title order by 3 desc, 1",
            [T("product", "Product"), N("units", "Units sold"), M("revenue", "Revenue")]),
        new("collections", "Sales by collection", "Revenue grouped by the collections products belong to.",
            "select c.title, sum(i.quantity), sum(i.price_cents * i.quantity) from order_items i join orders o on o.id = i.order_id join collection_products cp on cp.product_id = i.product_id join collections c on c.id = cp.collection_id where o.status <> 'cancelled' and o.created_at >= $1 and o.created_at < $2 group by c.title order by 3 desc, 1",
            [T("collection", "Collection"), N("units", "Units sold"), M("revenue", "Revenue")]),
        new("order-sources", "Orders by traffic source", "Where buyers came from (first visit source).",
            "select source, count(*), sum(total_cents) from orders where status <> 'cancelled' and created_at >= $1 and created_at < $2 group by source order by 3 desc, 1",
            [T("source", "Source"), N("orders", "Orders"), M("revenue", "Revenue")]),
        new("order-status", "Orders by status", "How many orders are in each state.",
            "select status || ' / ' || fulfillment_status, count(*), sum(total_cents) from orders where created_at >= $1 and created_at < $2 group by 1 order by 2 desc, 1",
            [T("status", "Status / fulfillment"), N("orders", "Orders"), M("value", "Value")]),
        new("discounts", "Discount usage", "Orders and money given away per discount code.",
            "select coalesce(discount_code, '(automatic offer)'), count(*), sum(discount_cents) from orders where status <> 'cancelled' and discount_cents > 0 and created_at >= $1 and created_at < $2 group by 1 order by 3 desc, 1",
            [T("code", "Code"), N("orders", "Orders"), M("amount", "Discounted")]),
        new("traffic", "Traffic by source", "Visitors and page views per traffic source.",
            "select source, count(distinct visitor), count(*) from page_views where at >= $1 and at < $2 group by source order by 2 desc, 1",
            [T("source", "Source"), N("visitors", "Visitors"), N("views", "Page views")]),
        new("pages", "Top pages", "The most viewed storefront pages.",
            "select path, count(*), count(distinct visitor) from page_views where at >= $1 and at < $2 group by path order by 2 desc, 1 limit 200",
            [T("page", "Page"), N("views", "Page views"), N("visitors", "Visitors")]),
        new("customers", "Top customers", "Customers ranked by what they spent.",
            "select c.email, count(o.id), sum(o.total_cents - o.refunded_cents) from customers c join orders o on o.customer_id = c.id where o.status <> 'cancelled' and o.created_at >= $1 and o.created_at < $2 group by c.email order by 3 desc, 1 limit 200",
            [T("email", "Customer"), N("orders", "Orders"), M("spent", "Spent")]),
        new("inventory", "Inventory", "Stock levels and the value of stock on hand (no date range).",
            "select title, coalesce(sku, ''), status, stock, stock * price_cents from products where status <> 'archived' order by stock, title",
            [T("product", "Product"), T("sku", "SKU"), T("status", "Status"), N("stock", "In stock"), M("value", "Stock value")], false),
    ];

    public static ReportDef? Find(string key) => All.FirstOrDefault(r => r.Key == key);

    public static async Task<ReportResult> RunAsync(IPgExecutor db, ReportDef def, DateTimeOffset from, DateTimeOffset to, string group)
    {
        if (group is not ("day" or "week" or "month")) { group = "day"; }
        int cols = def.Columns.Length;
        object?[] args = def.UsesGroup ? [from, to, group] : def.UsesRange ? [from, to] : [];
        List<string?[]> rows = await db.QueryAsync(def.Sql, r =>
        {
            var row = new string?[cols];
            for (int i = 0; i < cols; i++) { row[i] = r.GetStringOrNull(i); }
            return row;
        }, args);
        return new ReportResult(def, rows);
    }
}
