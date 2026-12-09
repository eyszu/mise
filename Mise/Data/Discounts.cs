using Enigma.Postgres;

namespace Mise;

public sealed record DiscountInput(string? Code, string Title, string Kind, long Value, string AppliesTo, long? TargetId, long MinSubtotalCents, bool Automatic,
    DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, int? UsageLimit, bool Active);

public static class Discounts
{
    private const string Cols = "id, code, title, kind, value, applies_to, target_id, min_subtotal_cents, automatic, starts_at, ends_at, usage_limit, used_count, active, created_at";

    private static Discount Map(PgRow r) => new(r.GetLong("id"), r.GetStringOrNull("code"), r.GetString("title"), r.GetString("kind"), r.GetLong("value"), r.GetString("applies_to"),
        r.GetLongOrNull("target_id"), r.GetLong("min_subtotal_cents"), r.GetBool("automatic"), r.GetDateTimeOffsetOrNull("starts_at"), r.GetDateTimeOffsetOrNull("ends_at"),
        r.GetIntOrNull("usage_limit"), r.GetInt("used_count"), r.GetBool("active"), r.GetDateTimeOffset("created_at"));

    public static Task<List<Discount>> ListAsync(IPgExecutor db) => db.QueryAsync($"select {Cols} from discounts order by created_at desc", Map);

    public static Task<Discount?> ByIdAsync(IPgExecutor db, long id) => db.QueryFirstOrDefaultAsync($"select {Cols} from discounts where id = $1", Map, id);

    public static Task<Discount?> ByCodeAsync(IPgExecutor db, string code) => db.QueryFirstOrDefaultAsync($"select {Cols} from discounts where lower(code) = lower($1)", Map, code.Trim());

    public static Task<List<Discount>> AutomaticAsync(IPgExecutor db) => db.QueryAsync($"select {Cols} from discounts where automatic and active", Map);

    public static async Task<Discount> CreateAsync(IPgExecutor db, DiscountInput i)
    {
        long id = await db.ScalarAsync<long>("insert into discounts (code, title, kind, value, applies_to, target_id, min_subtotal_cents, automatic, starts_at, ends_at, usage_limit, active) values ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12) returning id",
            i.Code, i.Title, i.Kind, i.Value, i.AppliesTo, i.TargetId, i.MinSubtotalCents, i.Automatic, i.StartsAt, i.EndsAt, i.UsageLimit, i.Active);
        return (await ByIdAsync(db, id))!;
    }

    public static async Task<Discount> UpdateAsync(IPgExecutor db, long id, DiscountInput i)
    {
        await db.ExecuteAsync("update discounts set code=$2, title=$3, kind=$4, value=$5, applies_to=$6, target_id=$7, min_subtotal_cents=$8, automatic=$9, starts_at=$10, ends_at=$11, usage_limit=$12, active=$13 where id=$1",
            id, i.Code, i.Title, i.Kind, i.Value, i.AppliesTo, i.TargetId, i.MinSubtotalCents, i.Automatic, i.StartsAt, i.EndsAt, i.UsageLimit, i.Active);
        return (await ByIdAsync(db, id))!;
    }

    public static Task<int> DeleteAsync(IPgExecutor db, long id) => db.ExecuteAsync("delete from discounts where id = $1", id);
}

public sealed record CartLine(Product Product, int Quantity, bool Limited)
{
    public long LineCents => Product.PriceCents * Quantity;
}

public sealed record AppliedOffer(string Title, string Kind, long AmountCents);

public sealed record PricedCart(List<CartLine> Lines, long SubtotalCents, long DiscountCents, long ShippingCents, long TotalCents, List<AppliedOffer> Offers, Discount? CodeDiscount,
    string? CodeProblem, string ShippingMethod, bool FreeShipping)
{
    public int ItemCount => Lines.Sum(l => l.Quantity);

    public bool IsEmpty => Lines.Count == 0;
}

/// <summary>Turns cart lines into prices. Pure: it only needs the discount candidates, collection membership and shipping settings.</summary>
public static class Pricing
{
    public static PricedCart Price(List<CartLine> lines, IEnumerable<Discount> automatic, Discount? code, string? codeText, Dictionary<long, HashSet<long>> membership,
        StoreSettings s, string shippingMethod, DateTimeOffset now)
    {
        long subtotal = lines.Sum(l => l.LineCents);
        string? problem = null;
        var candidates = new List<Discount>(automatic);
        if (code != null)
        {
            if (!code.IsValidNow(now)) { problem = "This discount code is not valid right now."; }
            else if (subtotal < code.MinSubtotalCents) { problem = $"This code needs a subtotal of at least {Money.Format(code.MinSubtotalCents, s.CurrencySymbol)}."; }
            else { candidates.Add(code); }
        }
        else if (!string.IsNullOrWhiteSpace(codeText)) { problem = "That discount code was not found."; }

        long best = 0;
        Discount? bestD = null;
        bool freeShip = false;
        var offers = new List<AppliedOffer>();
        foreach (Discount d in candidates.Where(d => d.IsValidNow(now) && subtotal >= d.MinSubtotalCents))
        {
            long eligible = lines.Where(l => d.AppliesTo == "all"
                    || (d.AppliesTo == "product" && l.Product.Id == d.TargetId)
                    || (d.AppliesTo == "collection" && d.TargetId != null && membership.TryGetValue(l.Product.Id, out HashSet<long>? cs) && cs.Contains(d.TargetId.Value)))
                .Sum(l => l.LineCents);
            if (d.Kind == "free_shipping") { if (eligible > 0 || d.AppliesTo == "all") { freeShip = true; offers.Add(new AppliedOffer(d.Title, d.Kind, 0)); } continue; }
            long amount = d.Kind == "percent" ? eligible * Math.Min(100, d.Value) / 100 : Math.Min(d.Value, eligible);
            if (amount > best) { best = amount; bestD = d; }
        }

        if (bestD != null) { offers.Insert(0, new AppliedOffer(bestD.Title, bestD.Kind, best)); }
        long shipping = shippingMethod == "express" ? s.ShippingExpressCents : s.ShippingStandardCents;
        if (s.FreeShippingOverCents > 0 && subtotal - best >= s.FreeShippingOverCents && shippingMethod != "express") { shipping = 0; }
        if (freeShip) { shipping = 0; }
        if (lines.Count == 0) { shipping = 0; }
        long total = Math.Max(0, subtotal - best) + shipping;
        return new PricedCart(lines, subtotal, best, shipping, total, offers, code != null && candidates.Contains(code) ? code : null, problem, shippingMethod, shipping == 0 && lines.Count > 0);
    }
}
