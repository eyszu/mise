using Enigma;
using Enigma.Postgres;

namespace Mise;

/// <summary>The admin portal: sign-in, dashboard and order management. Catalog, marketing and store pages are in the other partial files.</summary>
public static partial class AdminRoutes
{
    public const int PageSize = 20;

    public static void Map(EnigmaApp app, Shop shop)
    {
        PgPool db = shop.Db;

        // ---- guard: everything under /admin needs a session, except sign-in and first-time setup -------------------
        app.Use("/admin", async (req, res, next) =>
        {
            res.Header("X-Frame-Options", "DENY");
            res.Header("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; img-src 'self' data: https:; frame-ancestors 'none'; form-action 'self'");
            res.Header("Cache-Control", "no-store");
            if (req.Verb is not (Method.Get or Method.Head))
            {
                // Cookies are SameSite=Lax, and on top of that a form post must come from this same site.
                string? origin = req.Header("Origin");
                if (origin != null && !string.Equals(new Uri(origin).Authority, req.Host, StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpException(403, "Cross-site form posts are not allowed.");
                }
            }

            string path = req.Path;
            bool open = path is "/admin/login" or "/admin/setup";
            string? token = req.Cookie(Shop.AdminCookie);
            if (!string.IsNullOrEmpty(token) && token.Length <= 100)
            {
                AdminUser? u = await AdminUsers.FindBySessionAsync(db, Tokens.Hash(token));
                if (u != null) { req.Set("admin", u); }
            }

            if (req.Get<AdminUser>("admin") == null && !open)
            {
                if (path.StartsWith("/admin/api/", StringComparison.Ordinal)) { throw new ApiException(401, "unauthenticated", "Sign in first."); }
                await res.Redirect("/admin/login?next=" + Uri.EscapeDataString(req.Url), 303);
                return;
            }

            await next();
        });

        // ---- sign in / out ------------------------------------------------------------------------------------------
        async Task SignIn(Response res, long userId)
        {
            string token = Tokens.New();
            await AdminUsers.CreateSessionAsync(db, Tokens.Hash(token), userId, DateTimeOffset.UtcNow.Add(shop.Config.SessionTtl));
            res.Cookie(Shop.AdminCookie, token, shop.Cookie(shop.Config.SessionTtl));
        }

        static string SafeNext(string? next) => next != null && next.StartsWith("/admin", StringComparison.Ordinal) && !next.StartsWith("//") && !next.Contains('\\') ? next : "/admin";

        app.Get("/admin/login", async (req, res) =>
        {
            if (req.Get<AdminUser>("admin") != null) { await res.Redirect("/admin", 303); return; }
            await shop.AdminPage(req, res, "login.html", new { next = req.Query("next") ?? "", needsSetup = await AdminUsers.CountAsync(db) == 0, email = "", error = "" });
        });

        app.Post("/admin/login", shop.Limiter.For("admin-login", 10), async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            string email = f.Str("email", 254).ToLowerInvariant();
            var found = await AdminUsers.FindAsync(db, email);
            bool ok = await shop.Hasher.VerifyAsync(f.Body("password", 200), found?.Hash);
            if (!ok || found == null)
            {
                res.Status(401);
                await shop.AdminPage(req, res, "login.html", new { next = f.Str("next", 300), needsSetup = false, email, error = "Wrong email or password." });
                return;
            }

            await SignIn(res, found.Value.User.Id);
            await res.Redirect(SafeNext(f.Str("next", 300)), 303);
        });

        app.Get("/admin/setup", async (req, res) =>
        {
            if (await AdminUsers.CountAsync(db) > 0) { await res.Redirect("/admin/login", 303); return; }
            await shop.AdminPage(req, res, "setup.html", new { f = new Dictionary<string, object?>(), errors = new Dictionary<string, string>() });
        });

        app.Post("/admin/setup", shop.Limiter.For("admin-setup", 10), async (req, res) =>
        {
            if (await AdminUsers.CountAsync(db) > 0) { throw new HttpException(403, "An admin account already exists."); }
            FormInput f = FormInput.Of(req);
            try
            {
                var v = new Validator();
                string email = v.Email("email", f.Str("email", 254));
                string name = v.Text("name", f.Str("name", 100), 1, 100, "Name");
                string password = v.Password("password", f.Body("password", 200));
                v.ThrowIfInvalid();
                long id = await AdminUsers.CreateAsync(db, email, await shop.Hasher.HashAsync(password), name);
                await SignIn(res, id);
                await res.Redirect("/admin", 303);
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                await shop.Invalid(req, res, "setup.html", new Dictionary<string, object?>(), ex);
            }
        });

        app.Post("/admin/logout", async (req, res) =>
        {
            string? token = req.Cookie(Shop.AdminCookie);
            if (token != null) { await AdminUsers.DeleteSessionAsync(db, Tokens.Hash(token)); }
            res.ClearCookie(Shop.AdminCookie);
            await res.Redirect("/admin/login", 303);
        });

        // ---- dashboard ------------------------------------------------------------------------------------------------
        app.Get("/admin", async (req, res) =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Task<SalesSummary> today = Analytics.SalesSinceAsync(db, now.Date);
            Task<SalesSummary> week = Analytics.SalesSinceAsync(db, now.AddDays(-7));
            Task<SalesSummary> month = Analytics.SalesSinceAsync(db, now.AddDays(-30));
            Task<long> toConfirm = db.ScalarAsync<long>("select count(*) from orders where status = 'pending'");
            Task<long> toShip = db.ScalarAsync<long>("select count(*) from orders where status <> 'cancelled' and fulfillment_status = 'unfulfilled'");
            Task<long> openReturns = db.ScalarAsync<long>("select count(*) from returns where status in ('requested','approved')");
            Task<List<Product>> low = Catalog.LowStockAsync(db, 5);
            Task<(List<Order> Items, long Total)> recent = Orders.ListAsync(db, new OrderFilter(null, null, null), 1, 8);
            Task<LiveStats> live = Analytics.LiveAsync(db);
            await Task.WhenAll(today, week, month, toConfirm, toShip, openReturns, low, recent, live);
            await shop.AdminPage(req, res, "dashboard.html", new
            {
                today = today.Result, week = week.Result, month = month.Result, toConfirm = toConfirm.Result, toShip = toShip.Result, openReturns = openReturns.Result,
                lowStock = low.Result, recent = recent.Result.Items, live = live.Result, maxPerMinute = Math.Max(1, live.Result.PerMinute.Max()),
            });
        });

        app.Get("/admin/api/live", async (req, res) =>
        {
            LiveStats l = await Analytics.LiveAsync(db);
            SalesSummary today = await Analytics.SalesSinceAsync(db, DateTimeOffset.UtcNow.Date);
            long pending = await db.ScalarAsync<long>("select count(*) from orders where status = 'pending'");
            await res.Json(new { visitorsNow = l.VisitorsNow, viewsLast30 = l.ViewsLast30, perMinute = l.PerMinute, sources = l.Sources, pages = l.Pages.Select(p => new { path = p.Path, views = p.Views }), ordersToday = today.Orders, netToday = today.NetCents, pending });
        });

        MapOrders(app, shop);
        MapCatalog(app, shop);
        MapMarketing(app, shop);
        MapStore(app, shop);
    }

    // ---- shared helpers ---------------------------------------------------------------------------------------------
    internal static long Id(Request req) => long.TryParse(req.Param("id"), out long id) ? id : throw new HttpException(404, "Not found.");

    internal static int PageOf(Request req) => Math.Clamp(req.Query("page", 1), 1, 100_000);

    internal static object Paging(int page, long total, int size = PageSize) => new { page, pages = (int)Math.Max(1, (total + size - 1) / size), total };

    /// <summary>Runs an order action. A refused change (wrong state, bad amount) comes back as a message on the order page instead of an error page.</summary>
    internal static async ValueTask OrderAction(Shop shop, Request req, Response res, Func<long, FormInput, Task<string>> action)
    {
        long id = Id(req);
        try { await shop.Redirect(res, $"/admin/orders/{id}", "ok", await action(id, FormInput.Of(req))); }
        catch (OrderStateException ex) { await shop.Redirect(res, $"/admin/orders/{id}", "error", ex.Message); }
    }

    private static void MapOrders(EnigmaApp app, Shop shop)
    {
        PgPool db = shop.Db;

        app.Get("/admin/orders", async (req, res) =>
        {
            int page = PageOf(req);
            string status = req.Query("status") ?? "", fulfillment = req.Query("fulfillment") ?? "", q = req.Query("q") ?? "";
            var (items, total) = await Orders.ListAsync(db, new OrderFilter(status == "" ? null : status, fulfillment == "" ? null : fulfillment, q == "" ? null : q), page, PageSize);
            await shop.AdminPage(req, res, "orders.html", new { orders = items, status, fulfillment, q, paging = Paging(page, total) });
        });

        app.Get("/admin/orders/:id", async (req, res) =>
        {
            Order o = await Orders.ByIdAsync(db, Id(req)) ?? throw new HttpException(404, "Order not found.");
            await shop.AdminPage(req, res, "order.html", new
            {
                order = o, items = await Orders.ItemsAsync(db, o.Id), events = await Orders.EventsAsync(db, o.Id), refunds = await Orders.RefundsAsync(db, o.Id), returns = await Orders.ReturnsAsync(db, o.Id),
            });
        });

        app.Post("/admin/orders/:id/confirm", (req, res) => OrderAction(shop, req, res, async (id, f) => { await Orders.ConfirmAsync(db, id, f.Bool("paid")); return "Order confirmed."; }));
        app.Post("/admin/orders/:id/paid", (req, res) => OrderAction(shop, req, res, async (id, f) => { await Orders.MarkPaidAsync(db, id); return "Marked as paid."; }));
        app.Post("/admin/orders/:id/ship", (req, res) => OrderAction(shop, req, res, async (id, f) =>
        {
            await Orders.ShipAsync(db, id, f.Str("carrier", 60), f.Str("tracking", 100));
            Order o = (await Orders.ByIdAsync(db, id))!;
            shop.Mail.Enqueue(Emails.Shipped(o, shop.Store, $"{shop.BaseUrl}/orders/{o.PublicToken}"));
            return "Order marked as shipped and the customer was emailed.";
        }));
        app.Post("/admin/orders/:id/deliver", (req, res) => OrderAction(shop, req, res, async (id, f) => { await Orders.DeliverAsync(db, id); return "Marked as delivered."; }));
        app.Post("/admin/orders/:id/cancel", (req, res) => OrderAction(shop, req, res, async (id, f) =>
        {
            await Orders.CancelAsync(db, id, f.Str("reason", 300), f.Bool("restock"), f.Bool("refund"));
            Order o = (await Orders.ByIdAsync(db, id))!;
            shop.Mail.Enqueue(Emails.Cancelled(o, shop.Store));
            return "Order cancelled and the customer was emailed.";
        }));
        app.Post("/admin/orders/:id/refund", (req, res) => OrderAction(shop, req, res, async (id, f) =>
        {
            long cents = f.Cents("amount") ?? 0;
            await Orders.RefundAsync(db, id, cents, f.Str("reason", 300));
            Order o = (await Orders.ByIdAsync(db, id))!;
            shop.Mail.Enqueue(Emails.Refunded(o, cents, shop.Store));
            return $"Refunded {Money.Format(cents, shop.Store.CurrencySymbol)}. Remember to send the money back where it came from: Mise does not move money yet.";
        }));
        app.Post("/admin/orders/:id/return", (req, res) => OrderAction(shop, req, res, async (id, f) => { await Orders.RequestReturnAsync(db, id, f.Str("reason", 500), f.Bool("restock")); return "Return recorded."; }));
        app.Post("/admin/orders/:id/returns/:rid", (req, res) => OrderAction(shop, req, res, async (id, f) =>
        {
            await Orders.UpdateReturnAsync(db, id, req.Param<long>("rid"), f.Str("status", 20));
            return "Return updated.";
        }));
        app.Post("/admin/orders/:id/note", (req, res) => OrderAction(shop, req, res, async (id, f) =>
        {
            string note = f.Str("note", 1000);
            if (note == "") { throw new OrderStateException("Write a note first."); }
            await Orders.AddNoteAsync(db, id, note);
            return "Note added.";
        }));
    }
}
