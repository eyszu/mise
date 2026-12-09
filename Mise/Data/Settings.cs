using System.Text.RegularExpressions;
using Enigma.Postgres;

namespace Mise;

public sealed record StoreSettings(string StoreName, string Tagline, string Announcement, string SellerEmail, string Currency, string CurrencySymbol, string GtagId,
    string SeoTitle, string SeoDescription, bool RobotsIndex, string ActiveTheme, long ShippingStandardCents, long ShippingExpressCents, long FreeShippingOverCents)
{
    public static readonly StoreSettings Defaults = new("My Mise Store", "Good things, simply sold.", "", "owner@example.com", "USD", "$", "",
        "", "A small online shop built on Mise.", true, "classic", 500, 1500, 7500);
}

/// <summary>Store settings kept in the settings table, cached in memory. Call <see cref="SaveAsync"/> to change them.</summary>
public sealed partial class SettingsStore(PgPool db)
{
    public StoreSettings Current { get; private set; } = StoreSettings.Defaults;

    [GeneratedRegex(@"^(G|GT|AW|UA|DC)-[A-Z0-9]{4,20}$")]
    private static partial Regex GtagPattern();

    /// <summary>Only a real Google tag ID may be stored: it is printed inside a script, so it must never carry anything else.</summary>
    public static bool IsValidGtag(string id) => id.Length == 0 || GtagPattern().IsMatch(id);

    public async Task LoadAsync()
    {
        Dictionary<string, string> kv = (await db.QueryAsync("select key, value from settings", r => (r.GetString(0), r.GetString(1)))).ToDictionary(x => x.Item1, x => x.Item2);
        StoreSettings d = StoreSettings.Defaults;
        string S(string k, string fallback) => kv.TryGetValue(k, out string? v) ? v : fallback;
        long L(string k, long fallback) => kv.TryGetValue(k, out string? v) && long.TryParse(v, out long n) ? n : fallback;
        Current = new StoreSettings(S("store_name", d.StoreName), S("tagline", d.Tagline), S("announcement", d.Announcement), S("seller_email", d.SellerEmail), S("currency", d.Currency),
            S("currency_symbol", d.CurrencySymbol), S("gtag_id", d.GtagId), S("seo_title", d.SeoTitle), S("seo_description", d.SeoDescription), S("robots_index", "true") == "true",
            S("active_theme", d.ActiveTheme), L("shipping_standard_cents", d.ShippingStandardCents), L("shipping_express_cents", d.ShippingExpressCents), L("free_shipping_over_cents", d.FreeShippingOverCents));
    }

    public async Task SaveAsync(StoreSettings s)
    {
        var pairs = new Dictionary<string, string>
        {
            ["store_name"] = s.StoreName, ["tagline"] = s.Tagline, ["announcement"] = s.Announcement, ["seller_email"] = s.SellerEmail, ["currency"] = s.Currency,
            ["currency_symbol"] = s.CurrencySymbol, ["gtag_id"] = s.GtagId, ["seo_title"] = s.SeoTitle, ["seo_description"] = s.SeoDescription,
            ["robots_index"] = s.RobotsIndex ? "true" : "false", ["active_theme"] = s.ActiveTheme, ["shipping_standard_cents"] = s.ShippingStandardCents.ToString(),
            ["shipping_express_cents"] = s.ShippingExpressCents.ToString(), ["free_shipping_over_cents"] = s.FreeShippingOverCents.ToString(),
        };
        await using PgTransaction tx = await db.BeginTransactionAsync();
        foreach ((string k, string v) in pairs)
        {
            await tx.ExecuteAsync("insert into settings (key, value) values ($1, $2) on conflict (key) do update set value = excluded.value, updated_at = now()", k, v);
        }

        await tx.CommitAsync();
        Current = s;
    }
}

public static class AdminUsers
{
    public static Task<int> CountAsync(IPgExecutor db) => db.ScalarAsync<int>("select count(*)::int from users");

    public static Task<long> CreateAsync(IPgExecutor db, string email, string hash, string name) =>
        db.ScalarAsync<long>("insert into users (email, password_hash, name) values ($1,$2,$3) returning id", email, hash, name);

    public static Task<(AdminUser User, string Hash)?> FindAsync(IPgExecutor db, string email) =>
        db.QueryFirstOrDefaultAsync<(AdminUser, string)?>("select id, email, name, password_hash from users where lower(email) = lower($1)",
            r => (new AdminUser(r.GetLong(0), r.GetString(1), r.GetString(2)), r.GetString(3)), email);

    public static async Task CreateSessionAsync(IPgExecutor db, string tokenHash, long userId, DateTimeOffset expires)
    {
        await db.ExecuteAsync("insert into admin_sessions (token_hash, user_id, expires_at) values ($1,$2,$3)", tokenHash, userId, expires);
        await db.ExecuteAsync("delete from admin_sessions where expires_at < now()");
    }

    public static Task<AdminUser?> FindBySessionAsync(IPgExecutor db, string tokenHash) =>
        db.QueryFirstOrDefaultAsync("select u.id, u.email, u.name from admin_sessions s join users u on u.id = s.user_id where s.token_hash = $1 and s.expires_at > now()",
            r => new AdminUser(r.GetLong(0), r.GetString(1), r.GetString(2)), tokenHash);

    public static Task DeleteSessionAsync(IPgExecutor db, string tokenHash) => db.ExecuteAsync("delete from admin_sessions where token_hash = $1", tokenHash);

    public static Task UpdatePasswordAsync(IPgExecutor db, long id, string hash) => db.ExecuteAsync("update users set password_hash = $2 where id = $1", id, hash);
}
