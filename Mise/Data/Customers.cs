using Enigma.Postgres;

namespace Mise;

public static class Customers
{
    private const string Cols = @"c.id, c.email, c.name, c.accepts_marketing, c.unsubscribe_token, c.created_at,
        (select count(*) from orders o where o.customer_id = c.id and o.status <> 'cancelled')::int as orders_count,
        coalesce((select sum(o.total_cents - o.refunded_cents) from orders o where o.customer_id = c.id and o.status <> 'cancelled'), 0)::bigint as spent";

    private static Customer Map(PgRow r) => new(r.GetLong("id"), r.GetString("email"), r.GetString("name"), r.GetBool("accepts_marketing"), r.GetString("unsubscribe_token"),
        r.GetDateTimeOffset("created_at"), r.GetInt("orders_count"), r.GetLong("spent"));

    public static async Task<(List<Customer> Items, long Total)> ListAsync(IPgExecutor db, string? search, bool? marketingOnly, int page, int pageSize)
    {
        var where = new List<string> { "true" };
        var args = new List<object?>();
        if (!string.IsNullOrWhiteSpace(search)) { args.Add(search); where.Add($"(c.email ilike '%' || ${args.Count} || '%' or c.name ilike '%' || ${args.Count} || '%')"); }
        if (marketingOnly == true) { where.Add("c.accepts_marketing"); }
        string w = string.Join(" and ", where);
        object?[] listArgs = [.. args, pageSize, (Math.Max(1, page) - 1) * pageSize];
        int n = args.Count;
        Task<List<Customer>> items = db.QueryAsync($"select {Cols} from customers c where {w} order by c.created_at desc limit ${n + 1} offset ${n + 2}", Map, listArgs);
        Task<long> total = db.ScalarAsync<long>($"select count(*) from customers c where {w}", [.. args]);
        await Task.WhenAll(items, total);
        return (items.Result, total.Result);
    }

    public static Task<List<Customer>> MarketingRecipientsAsync(IPgExecutor db) => db.QueryAsync($"select {Cols} from customers c where c.accepts_marketing order by c.id", Map);

    /// <summary>Newsletter sign-up: adds the address or switches marketing back on for an existing customer.</summary>
    public static Task SubscribeAsync(IPgExecutor db, string email) =>
        db.ExecuteAsync("insert into customers (email, accepts_marketing, unsubscribe_token) values ($1, true, $2) on conflict (lower(email)) do update set accepts_marketing = true",
            email, Tokens.New());

    public static Task<int> UnsubscribeAsync(IPgExecutor db, string token) =>
        db.ExecuteAsync("update customers set accepts_marketing = false where unsubscribe_token = $1", token);

    public static Task<long> CountAsync(IPgExecutor db) => db.ScalarAsync<long>("select count(*) from customers");
}
