using Blink;
using Enigma;
using Enigma.Postgres;

namespace Mise;

/// <summary>Everything the route handlers share: database, settings, templates, mail, caches and cookie helpers.</summary>
public sealed record GaEvent(string Name, object? Params);

public sealed class Shop(PgPool db, AppConfig config, SettingsStore settings, Views views, EmailQueue mail, PasswordHasher hasher, PageViewWriter pageViews, RateLimiter limiter, bool development)
{
    public const string CartCookie = "mise_cart", CodeCookie = "mise_code", VisitorCookie = "mise_vid", SourceCookie = "mise_src", NoticeCookie = "mise_notice", FlashCookie = "mise_flash", AdminCookie = "mise_admin";

    public PgPool Db { get; } = db;
    public AppConfig Config { get; } = config;
    public SettingsStore Settings { get; } = settings;
    public Views Views { get; } = views;
    public EmailQueue Mail { get; } = mail;
    public PasswordHasher Hasher { get; } = hasher;
    public PageViewWriter PageViews { get; } = pageViews;
    public RateLimiter Limiter { get; } = limiter;
    public bool Development { get; } = development;
    public StoreSettings Store => Settings.Current;
    public string BaseUrl => Config.BaseUrl;

    private ThemeRow? _active;
    private long _activeAt;
    private List<Collection>? _nav;
    private long _navAt;

    // ---- theme + navigation caches ---------------------------------------------------------------------------

    public async Task<ThemeRow> ActiveThemeAsync()
    {
        ThemeRow? t = _active;
        if (t != null && Environment.TickCount64 - _activeAt < 5000) { return t; }
        t = await Themes.BySlugAsync(Db, Store.ActiveTheme) ?? await Themes.BySlugAsync(Db, "classic") ?? throw new InvalidOperationException("No theme is installed. Run the app once so it can install the built-in themes.");
        _active = t;
        _activeAt = Environment.TickCount64;
        return t;
    }

    public void InvalidateCaches()
    {
        _active = null;
        _nav = null;
    }

    public async Task<List<Collection>> NavAsync()
    {
        List<Collection>? n = _nav;
        if (n != null && Environment.TickCount64 - _navAt < 10_000) { return n; }
        n = await Catalog.CollectionsAsync(Db);
        _nav = n;
        _navAt = Environment.TickCount64;
        return n;
    }

    // ---- cookies ---------------------------------------------------------------------------------------------

    public CookieOptions Cookie(TimeSpan? age = null, string sameSite = "Lax") => new() { HttpOnly = true, Secure = Config.IsHttps, SameSite = sameSite, MaxAge = age };

    public void SetNotice(Response res, string kind, string text) => res.Cookie(NoticeCookie, Uri.EscapeDataString(kind + "|" + text), Cookie(TimeSpan.FromMinutes(5)));

    public void SetFlash(Response res, string kind, string text) => res.Cookie(FlashCookie, Uri.EscapeDataString(kind + "|" + text), Cookie(TimeSpan.FromMinutes(5), "Strict"));

    private static object? TakeMessage(Request req, Response res, string cookie)
    {
        string? raw = req.Cookie(cookie);
        if (string.IsNullOrEmpty(raw)) { return null; }
        res.ClearCookie(cookie);
        string v;
        try { v = Uri.UnescapeDataString(raw); } catch { return null; }
        int bar = v.IndexOf('|');
        if (bar < 1 || v.Length > 400) { return null; }
        return new { kind = v[..bar] == "error" ? "error" : "ok", text = v[(bar + 1)..] };
    }

    // ---- cart ------------------------------------------------------------------------------------------------

    public static Dictionary<long, int> ParseCart(string? cookie)
    {
        var cart = new Dictionary<long, int>();
        if (string.IsNullOrEmpty(cookie) || cookie.Length > 2000) { return cart; }
        foreach (string part in cookie.Split(','))
        {
            string[] kv = part.Split(':');
            if (kv.Length == 2 && long.TryParse(kv[0], out long id) && id > 0 && int.TryParse(kv[1], out int q) && q > 0 && cart.Count < 50) { cart[id] = Math.Min(q, 99); }
        }

        return cart;
    }

    public static string SerializeCart(Dictionary<long, int> cart) => string.Join(",", cart.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key}:{kv.Value}"));

    public void SaveCart(Response res, Dictionary<long, int> cart)
    {
        if (cart.Count == 0) { res.ClearCookie(CartCookie); }
        else { res.Cookie(CartCookie, SerializeCart(cart), Cookie(TimeSpan.FromDays(30))); }
    }

    /// <summary>Loads the cart from the cookie and prices it from the database. The cookie is never trusted for prices or stock.</summary>
    public async Task<PricedCart> LoadCartAsync(Request req, string shippingMethod = "standard")
    {
        Dictionary<long, int> raw = ParseCart(req.Cookie(CartCookie));
        List<Product> products = await Catalog.ProductsByIdsAsync(Db, [.. raw.Keys]);
        var lines = new List<CartLine>();
        foreach ((long id, int qty) in raw)
        {
            Product? p = products.FirstOrDefault(x => x.Id == id && x.Status == "active");
            if (p == null || (p.TrackInventory && p.Stock <= 0)) { continue; }
            int q = p.TrackInventory ? Math.Min(qty, p.Stock) : qty;
            lines.Add(new CartLine(p, q, q < qty));
        }

        string? codeText = req.Cookie(CodeCookie);
        Discount? code = string.IsNullOrWhiteSpace(codeText) ? null : await Discounts.ByCodeAsync(Db, codeText);
        List<Discount> auto = await Discounts.AutomaticAsync(Db);
        Dictionary<long, HashSet<long>> membership = await Catalog.MembershipAsync(Db, [.. lines.Select(l => l.Product.Id)]);
        return Pricing.Price(lines, auto, code, codeText, membership, Store, shippingMethod == "express" ? "express" : "standard", DateTimeOffset.UtcNow);
    }

    // ---- rendering -------------------------------------------------------------------------------------------

    /// <summary>Renders a storefront page with the active theme and injects the Google tag when one is configured.</summary>
    public async ValueTask Render(Request req, Response res, string template, object? model, Seo seo)
    {
        ThemeRow theme = await ActiveThemeAsync();
        BlinkEngine engine = Views.ForTheme(theme);
        StoreSettings s = Store;
        PricedCart? cart = req.Get<PricedCart>("cart");
        var locals = new Dictionary<string, object?>
        {
            ["store"] = s,
            ["nav"] = await NavAsync(),
            ["cart_count"] = cart?.ItemCount ?? ParseCart(req.Cookie(CartCookie)).Values.Sum(),
            ["theme"] = theme.Config,
            ["theme_version"] = theme.UpdatedAt.ToUnixTimeSeconds(),
            ["seo"] = seo,
            ["path"] = req.Path,
            ["base_url"] = BaseUrl,
            ["notice"] = TakeMessage(req, res, NoticeCookie),
            ["gtag_id"] = s.GtagId,
        };
        string html;
        try { html = engine.Render(template, model, locals); }
        catch (BlinkException ex) { throw new HttpException(500, $"Theme '{theme.Name}': " + ex.Summary, ex); }
        GaEvent? ga = req.Get<GaEvent>("ga_event");
        string snippet = Seo.GtagSnippet(s.GtagId, ga?.Name, ga?.Params);
        if (snippet.Length > 0 && !html.Contains("data-mise-gtag", StringComparison.Ordinal))
        {
            int head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            html = head >= 0 ? html.Insert(head, snippet) : snippet + html;
        }

        await res.Html(html);
    }

    public ValueTask Message(Request req, Response res, string title, string text) =>
        Render(req, res, "message.html", new { title, text }, Seo.Build(Store, BaseUrl, req.Path, null, title, null, null));

    /// <summary>The visitor's first-touch traffic source (from the cookie set by the tracking middleware).</summary>
    public static (string Source, string Host) SourceOf(Request req)
    {
        string[] p = (req.Cookie(SourceCookie) ?? "").Split('|');
        return p.Length == 3 ? (p[0], p[2]) : ("direct", "");
    }

    public ValueTask AdminPage(Request req, Response res, string template, object? model = null)
    {
        var locals = new Dictionary<string, object?>
        {
            ["admin"] = req.Get<AdminUser>("admin"),
            ["flash"] = TakeMessage(req, res, FlashCookie),
            ["errors"] = new Dictionary<string, string>(),
            ["f"] = new Dictionary<string, object?>(),
            ["store"] = Store,
            ["path"] = req.Path,
            ["section"] = req.Path.Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: > 1 } seg ? seg[1] : "",
            ["query"] = req.QueryString,
            ["base_url"] = BaseUrl,
        };
        string html;
        try { html = Views.Admin.Render(template, model, locals); }
        catch (BlinkException ex) { throw new HttpException(500, ex.Summary, ex); }
        res.Header("Cache-Control", "no-store");
        return res.Html(html);
    }

    /// <summary>Re-renders an admin form with the errors and what the person typed.</summary>
    public ValueTask Invalid(Request req, Response res, string template, Dictionary<string, object?> model, ApiException ex)
    {
        res.Status(422);
        model["errors"] = ex.Fields ?? new Dictionary<string, string> { ["form"] = ex.Message };
        model["f"] = FormInput.Of(req).Echo();
        return AdminPage(req, res, template, model);
    }

    public ValueTask Redirect(Response res, string url, string? flashKind = null, string? flash = null)
    {
        if (flash != null) { SetFlash(res, flashKind ?? "ok", flash); }
        return res.Redirect(url, 303);
    }
}
