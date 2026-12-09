using System.Net;
using System.Text;
using Enigma;
using Enigma.Postgres;

namespace Mise;

public static class Storefront
{
    private const int PageSize = 12;

    public static void Map(EnigmaApp app, Shop shop)
    {
        PgPool db = shop.Db;
        Seo S(Request req, string? title, string? fallbackTitle, string? desc, string? fallbackDesc, string? image = null, string type = "website") =>
            Seo.Build(shop.Store, shop.BaseUrl, req.Path, title, fallbackTitle, desc, fallbackDesc, image, type);
        int PageOf(Request req) => Math.Clamp(req.Query("page", 1), 1, 10_000);
        int Pages(long total) => (int)Math.Max(1, (total + PageSize - 1) / PageSize);

        // ---- pages ----------------------------------------------------------------------------------------------
        app.Get("/", async (req, res) =>
        {
            var (products, _) = await Catalog.ListProductsAsync(db, "active", null, null, "newest", 1, 8);
            var (posts, _) = await Blog.ListAsync(db, true, null, null, 1, 3);
            await shop.Render(req, res, "home.html", new { products, posts }, S(req, shop.Store.SeoTitle, null, shop.Store.SeoDescription, shop.Store.Tagline));
        });

        async ValueTask Listing(Request req, Response res, string title, string description, string basePath, long? collectionId, string? search, Seo seo)
        {
            int page = PageOf(req);
            string sort = req.Query("sort") ?? "newest";
            var (products, total) = await Catalog.ListProductsAsync(db, "active", search, collectionId, sort, page, PageSize);
            await shop.Render(req, res, "collection.html", new { title, description, products, showSort = true, sort, q = search ?? "", page, totalPages = Pages(total), @base = basePath }, seo);
        }

        app.Get("/products", (req, res) => Listing(req, res, "All products", "", "/products", null, null, S(req, null, "All products", null, null)));

        app.Get("/search", (req, res) =>
        {
            string q = (req.Query("q") ?? "").Trim();
            if (q.Length > 100) { q = q[..100]; }
            Seo seo = S(req, null, q == "" ? "Search" : $"Search: {q}", null, null);
            seo.NoIndex = true;
            return Listing(req, res, q == "" ? "Search" : $"Search results for “{q}”", "", "/search?q=" + Uri.EscapeDataString(q), null, q == "" ? null : q, seo);
        });

        app.Get("/collections/:handle", async (req, res) =>
        {
            Collection c = await Catalog.CollectionByHandleAsync(db, req.Param("handle")!) ?? throw new HttpException(404, "Collection not found.");
            await Listing(req, res, c.Title, c.Description, c.Url + "?", c.Id, null, S(req, c.SeoTitle, c.Title, c.SeoDescription, c.Description, c.ImageUrl));
        });

        app.Get("/products/:handle", async (req, res) =>
        {
            Product p = await Catalog.ProductByHandleAsync(db, req.Param("handle")!) ?? throw new HttpException(404, "Product not found.");
            if (p.Status != "active") { throw new HttpException(404, "Product not found."); }
            var (related, _) = await Catalog.ListProductsAsync(db, "active", null, null, "newest", 1, 5);
            Seo seo = S(req, p.SeoTitle, p.Title, p.SeoDescription, p.Description, p.ImageUrl, "product");
            List<ProductImage> images = await Catalog.ImagesAsync(db, p.Id);
            seo.JsonLd = Seo.ProductJsonLd(p, shop.Store, shop.BaseUrl, images);
            req.Set("ga_event", new GaEvent("view_item", new { currency = shop.Store.Currency, value = p.PriceCents / 100m, items = new[] { new { item_id = p.Sku ?? p.Handle, item_name = p.Title, price = p.PriceCents / 100m } } }));
            await shop.Render(req, res, "product.html", new { product = p, images, related = related.Where(x => x.Id != p.Id).Take(4).ToList() }, seo);
        });

        // ---- blog -----------------------------------------------------------------------------------------------
        app.Get("/blog", async (req, res) =>
        {
            string? category = req.Query("category"), tag = req.Query("tag");
            int page = PageOf(req);
            var (posts, total) = await Blog.ListAsync(db, true, category, tag, page, 9);
            string b = category != null ? "/blog?category=" + Uri.EscapeDataString(category) + "&" : tag != null ? "/blog?tag=" + Uri.EscapeDataString(tag) + "&" : "/blog?";
            await shop.Render(req, res, "blog.html", new
            {
                posts, categories = await Blog.CategoriesAsync(db), tags = await Blog.TagsAsync(db), category = category ?? "", tag = tag ?? "", page,
                totalPages = (int)Math.Max(1, (total + 8) / 9), @base = b,
            }, S(req, null, "Journal", null, shop.Store.Tagline));
        });

        app.Get("/blog/:handle", async (req, res) =>
        {
            BlogPost p = await Blog.ByHandleAsync(db, req.Param("handle")!) ?? throw new HttpException(404, "Post not found.");
            if (p.Status != "published" || p.PublishedAt > DateTimeOffset.UtcNow) { throw new HttpException(404, "Post not found."); }
            Seo seo = S(req, p.SeoTitle, p.Title, p.SeoDescription, p.Excerpt != "" ? p.Excerpt : p.Body, p.ImageUrl, "article");
            seo.JsonLd = Seo.ArticleJsonLd(p, shop.Store, shop.BaseUrl);
            await shop.Render(req, res, "post.html", new { post = p }, seo);
        });

        // ---- cart -----------------------------------------------------------------------------------------------
        app.Get("/cart", async (req, res) =>
        {
            PricedCart cart = await shop.LoadCartAsync(req);
            req.Set("cart", cart);
            Seo seo = S(req, null, "Your cart", null, null);
            seo.NoIndex = true;
            if (!cart.IsEmpty)
            {
                req.Set("ga_event", new GaEvent("view_cart", GaCart(shop, cart)));
            }

            await shop.Render(req, res, "cart.html", new { cart }, seo);
        });

        app.Post("/cart/add", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            long id = f.Long("product_id") ?? 0;
            int qty = Math.Clamp(f.Int("qty", 1), 1, 99);
            Product? p = await Catalog.ProductByIdAsync(db, id);
            if (p == null || p.Status != "active") { shop.SetNotice(res, "error", "That product is not available."); await Back(shop, req, res, "/products"); return; }
            if (!p.InStock) { shop.SetNotice(res, "error", $"“{p.Title}” is sold out."); await Back(shop, req, res, p.Url); return; }
            Dictionary<long, int> cart = Shop.ParseCart(req.Cookie(Shop.CartCookie));
            int now = Math.Min(99, cart.GetValueOrDefault(id) + qty);
            string msg = $"Added “{p.Title}” to your cart.";
            if (p.TrackInventory && now > p.Stock) { now = p.Stock; msg = $"Only {p.Stock} of “{p.Title}” in stock; your cart has {p.Stock}."; }
            cart[id] = now;
            shop.SaveCart(res, cart);
            shop.SetNotice(res, "ok", msg);
            await res.Redirect("/cart", 303);
        });

        app.Post("/cart/update", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            Dictionary<long, int> cart = Shop.ParseCart(req.Cookie(Shop.CartCookie));
            long remove = f.Long("remove") ?? 0;
            foreach (long id in cart.Keys.ToList())
            {
                if (id == remove) { cart.Remove(id); continue; }
                string raw = f.Str($"qty_{id}", 5);
                if (raw != "" && int.TryParse(raw, out int q)) { if (q <= 0) { cart.Remove(id); } else { cart[id] = Math.Min(q, 99); } }
            }

            shop.SaveCart(res, cart);
            await res.Redirect("/cart", 303);
        });

        app.Post("/cart/discount", async (req, res) =>
        {
            string code = FormInput.Of(req).Str("code", 40);
            if (code == "") { res.ClearCookie(Shop.CodeCookie); }
            else { res.Cookie(Shop.CodeCookie, Uri.EscapeDataString(code), shop.Cookie(TimeSpan.FromDays(7))); }
            await res.Redirect("/cart", 303);
        });

        // ---- checkout -------------------------------------------------------------------------------------------
        async ValueTask CheckoutPage(Request req, Response res, PricedCart cart, Dictionary<string, object?> f, List<string> errors)
        {
            req.Set("cart", cart);
            Seo seo = S(req, null, "Checkout", null, null);
            seo.NoIndex = true;
            req.Set("ga_event", new GaEvent("begin_checkout", GaCart(shop, cart)));
            StoreSettings st = shop.Store;
            await shop.Render(req, res, "checkout.html", new { cart, f, errors, standardCents = st.ShippingStandardCents, expressCents = st.ShippingExpressCents, freeOver = st.FreeShippingOverCents }, seo);
        }

        app.Get("/checkout", async (req, res) =>
        {
            PricedCart cart = await shop.LoadCartAsync(req);
            if (cart.IsEmpty) { shop.SetNotice(res, "error", "Your cart is empty."); await res.Redirect("/cart", 303); return; }
            await CheckoutPage(req, res, cart, new Dictionary<string, object?> { ["country"] = "" }, []);
        });

        app.Post("/checkout", shop.Limiter.For("checkout", 20), async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            string shipping = f.Str("shipping", 10) == "express" ? "express" : "standard";
            PricedCart cart = await shop.LoadCartAsync(req, shipping);
            if (cart.IsEmpty) { shop.SetNotice(res, "error", "Your cart is empty."); await res.Redirect("/cart", 303); return; }

            var v = new Validator();
            string email = v.Email("email", f.Str("email", 254));
            string name = v.Text("name", f.Str("name", 120), 1, 120, "Name");
            string line1 = v.Text("line1", f.Str("line1", 200), 3, 200, "Address");
            string city = v.Text("city", f.Str("city", 100), 1, 100, "City");
            string postal = v.Text("postal", f.Str("postal", 20), 2, 20, "Postal code");
            string country = v.Text("country", f.Str("country", 100), 2, 100, "Country");
            var errors = new List<string>();
            try { v.ThrowIfInvalid(); }
            catch (ApiException ex) { errors.AddRange(ex.Fields!.Values); }
            if (errors.Count > 0)
            {
                res.Status(422);
                await CheckoutPage(req, res, cart, f.Echo(), errors);
                return;
            }

            var input = new Checkout(email, name, f.Str("phone", 40), line1, f.Str("line2", 200), city, f.Str("region", 100), postal, country, f.Bool("marketing"), f.Str("note", 1000));
            var (source, host) = Shop.SourceOf(req);
            Order order;
            try { order = await Orders.PlaceAsync(db, input, cart, source, host); }
            catch (Exception ex) when (ex is StockException or OrderStateException)
            {
                res.Status(409);
                await CheckoutPage(req, res, cart, f.Echo(), [ex.Message + " Please review your cart."]);
                return;
            }

            List<OrderItem> items = await Orders.ItemsAsync(db, order.Id);
            StoreSettings st = shop.Store;
            shop.Mail.Enqueue(Emails.OrderToSeller(order, items, st, $"{shop.BaseUrl}/admin/orders/{order.Id}"));
            shop.Mail.Enqueue(Emails.OrderToCustomer(order, items, st, $"{shop.BaseUrl}/orders/{order.PublicToken}"));
            res.ClearCookie(Shop.CartCookie);
            res.ClearCookie(Shop.CodeCookie);
            await res.Redirect($"/orders/{order.PublicToken}?placed=1", 303);
        });

        app.Get("/orders/:token", async (req, res) =>
        {
            string token = req.Param("token")!;
            Order o = (token.Length is >= 20 and <= 80 ? await Orders.ByTokenAsync(db, token) : null) ?? throw new HttpException(404, "Order not found.");
            bool placed = req.Query("placed") == "1";
            Seo seo = S(req, null, $"Order #{o.Number}", null, null);
            seo.NoIndex = true;
            if (placed)
            {
                req.Set("ga_event", new GaEvent("purchase", new { transaction_id = o.Number.ToString(), currency = shop.Store.Currency, value = o.TotalCents / 100m, shipping = o.ShippingCents / 100m }));
            }

            await shop.Render(req, res, "order.html", new { order = o, items = await Orders.ItemsAsync(db, o.Id), returns = await Orders.ReturnsAsync(db, o.Id), justPlaced = placed, canReturn = o.FulfillmentStatus is "shipped" or "delivered" }, seo);
        });

        app.Post("/orders/:token/return", shop.Limiter.For("return", 10), async (req, res) =>
        {
            string token = req.Param("token")!;
            Order o = (token.Length is >= 20 and <= 80 ? await Orders.ByTokenAsync(db, token) : null) ?? throw new HttpException(404, "Order not found.");
            string reason = FormInput.Of(req).Str("reason", 500);
            try
            {
                await Orders.RequestReturnAsync(db, o.Id, reason, true);
                shop.SetNotice(res, "ok", "Your return request was sent. We will get back to you by email.");
                shop.Mail.Enqueue(new EmailMessage(shop.Store.SellerEmail, $"Return requested for order #{o.Number}", $"{o.Name} asked to return order #{o.Number}.\n\nReason: {reason}\n\n{shop.BaseUrl}/admin/orders/{o.Id}", $"<p>{WebUtility.HtmlEncode(o.Name)} asked to return order #{o.Number}.</p><p>Reason: {WebUtility.HtmlEncode(reason)}</p>"));
            }
            catch (OrderStateException ex) { shop.SetNotice(res, "error", ex.Message); }

            await res.Redirect($"/orders/{token}", 303);
        });

        // ---- email list -----------------------------------------------------------------------------------------
        app.Post("/subscribe", shop.Limiter.For("subscribe", 10), async (req, res) =>
        {
            var v = new Validator();
            string email = v.Email("email", FormInput.Of(req).Str("email", 254));
            try { v.ThrowIfInvalid(); }
            catch (ApiException) { shop.SetNotice(res, "error", "Enter a valid email address."); await Back(shop, req, res, "/"); return; }
            await Customers.SubscribeAsync(db, email);
            shop.SetNotice(res, "ok", "Thanks! You are on the list.");
            await Back(shop, req, res, "/");
        });

        app.Get("/unsubscribe/:token", async (req, res) =>
        {
            int n = await Customers.UnsubscribeAsync(db, req.Param("token")!);
            await shop.Message(req, res, n > 0 ? "You are unsubscribed" : "Link not recognised", n > 0 ? "You will not get marketing emails from us any more." : "This unsubscribe link is not valid.");
        });

        // ---- theme assets, SEO files ------------------------------------------------------------------------------
        var cssCache = new System.Collections.Concurrent.ConcurrentDictionary<(long, DateTimeOffset, string), string>();
        app.Get("/assets/:name", async (req, res) =>
        {
            string name = "assets/" + req.Param("name");
            ThemeRow theme = await shop.ActiveThemeAsync();
            if (!theme.Files.TryGetValue(name, out string? text)) { throw new HttpException(404, "Asset not found."); }
            if (name.EndsWith(".css"))
            {
                text = cssCache.GetOrAdd((theme.Id, theme.UpdatedAt, name), _ => shop.Views.ForTheme(theme).Render(name, null, new Dictionary<string, object?> { ["theme"] = theme.Config, ["store"] = shop.Store }));
                if (cssCache.Count > 50) { cssCache.Clear(); }
            }

            res.Header("Cache-Control", "public, max-age=300").Type(name.EndsWith(".css") ? "text/css; charset=utf-8" : "text/javascript; charset=utf-8");
            await res.Send(text);
        });

        app.Get("/robots.txt", async (req, res) =>
        {
            string body = shop.Store.RobotsIndex
                ? $"User-agent: *\nDisallow: /admin\nDisallow: /cart\nDisallow: /checkout\nDisallow: /orders/\nSitemap: {shop.BaseUrl}/sitemap.xml\n"
                : "User-agent: *\nDisallow: /\n";
            res.Type("text/plain; charset=utf-8");
            await res.Send(body);
        });

        app.Get("/sitemap.xml", async (req, res) =>
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
            void Add(string path, DateTimeOffset? at = null) =>
                sb.Append("<url><loc>").Append(WebUtility.HtmlEncode(shop.BaseUrl + path)).Append("</loc>").Append(at != null ? $"<lastmod>{at:yyyy-MM-dd}</lastmod>" : "").Append("</url>\n");
            Add("/"); Add("/products"); Add("/blog");
            foreach (Collection c in await Catalog.CollectionsAsync(db)) { Add(c.Url); }
            var (products, _) = await Catalog.ListProductsAsync(db, "active", null, null, "newest", 1, 5000);
            foreach (Product p in products) { Add(p.Url); }
            var (posts, _) = await Blog.ListAsync(db, true, null, null, 1, 5000);
            foreach (BlogPost p in posts) { Add(p.Url, p.UpdatedAt); }
            sb.Append("</urlset>\n");
            res.Type("application/xml; charset=utf-8");
            await res.Send(sb.ToString());
        });
    }

    private static object GaCart(Shop shop, PricedCart cart) => new
    {
        currency = shop.Store.Currency,
        value = cart.TotalCents / 100m,
        items = cart.Lines.Select(l => new { item_id = l.Product.Sku ?? l.Product.Handle, item_name = l.Product.Title, price = l.Product.PriceCents / 100m, quantity = l.Quantity }).ToArray(),
    };

    /// <summary>Redirects to the page the shopper came from when it is on this site, otherwise to a fallback.</summary>
    internal static async Task<bool> Back(Shop shop, Request req, Response res, string fallback)
    {
        string target = fallback;
        if (Uri.TryCreate(req.Header("Referer"), UriKind.Absolute, out Uri? u) && string.Equals(u.Authority, req.Host, StringComparison.OrdinalIgnoreCase)) { target = u.PathAndQuery; }
        await res.Redirect(target, 303);
        return true;
    }
}
