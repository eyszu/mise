using Enigma;
using Enigma.Postgres;

namespace Mise;

public static partial class AdminRoutes
{
    private static Dictionary<string, object?> DiscountForm(Discount? d) => d == null
        ? D(("kind", "percent"), ("applies_to", "all"), ("active", "on"), ("value", "10"), ("kind_mode", "code"))
        : D(("code", d.Code ?? ""), ("title", d.Title), ("kind", d.Kind), ("value", d.Kind == "fixed" ? Dollars(d.Value) : d.Kind == "percent" ? d.Value.ToString() : "0"), ("applies_to", d.AppliesTo),
            ("target_id", d.TargetId?.ToString() ?? ""), ("min_subtotal", d.MinSubtotalCents > 0 ? Dollars(d.MinSubtotalCents) : ""), ("automatic", d.Automatic ? "on" : ""),
            ("starts_at", d.StartsAt?.ToString("yyyy-MM-dd") ?? ""), ("ends_at", d.EndsAt?.AddDays(-1).ToString("yyyy-MM-dd") ?? ""), ("usage_limit", d.UsageLimit?.ToString() ?? ""), ("active", d.Active ? "on" : ""));

    private static Dictionary<string, object?> PostForm(BlogPost? p) => p == null
        ? D(("status", "draft"))
        : D(("title", p.Title), ("handle", p.Handle), ("excerpt", p.Excerpt), ("body", p.Body), ("category", p.Category), ("tags", string.Join(", ", p.Tags)), ("status", p.Status),
            ("image_url", p.ImageUrl), ("image_alt", p.ImageAlt), ("seo_title", p.SeoTitle), ("seo_description", p.SeoDescription));

    private static void MapMarketing(EnigmaApp app, Shop shop)
    {
        PgPool db = shop.Db;

        // ---- discounts & offers -----------------------------------------------------------------------------------------
        DiscountInput ReadDiscount(FormInput f)
        {
            var v = new Validator();
            string title = v.Text("title", f.Str("title", 120), 1, 120, "Title");
            string kind = f.Str("kind", 20);
            v.OneOf("kind", kind, "percent", "fixed", "free_shipping");
            string applies = f.Str("applies_to", 20);
            v.OneOf("applies_to", applies, "all", "collection", "product");
            bool automatic = f.Bool("automatic");
            string code = f.Str("code", 40).ToUpperInvariant();
            if (!automatic && code.Length < 3) { v.Add("code", "A discount code needs at least 3 characters (or make it an automatic offer)."); }
            else if (code != "" && !code.All(c => char.IsLetterOrDigit(c) || c is '-' or '_')) { v.Add("code", "Use letters, digits, - and _ only."); }
            long value = 0;
            if (kind == "percent") { value = f.Int("value", -1); if (value is < 1 or > 100) { v.Add("value", "Percent must be between 1 and 100."); } }
            else if (kind == "fixed") { long? c = f.Cents("value"); if (c is null or <= 0) { v.Add("value", "Enter an amount like 5.00."); } else { value = c.Value; } }
            long? target = applies == "all" ? null : f.Long("target_id");
            if (applies != "all" && target == null) { v.Add("target_id", "Choose which " + applies + " this applies to."); }
            long min = 0;
            if (f.Str("min_subtotal", 20) != "") { long? m = f.Cents("min_subtotal"); if (m == null) { v.Add("min_subtotal", "Enter an amount like 50.00, or leave empty."); } else { min = m.Value; } }
            int? limit = null;
            if (f.Str("usage_limit", 10) != "") { int l = f.Int("usage_limit", -1); if (l < 1) { v.Add("usage_limit", "Usage limit must be 1 or more, or empty."); } else { limit = l; } }
            DateTimeOffset? starts = f.Str("starts_at", 20) == "" ? null : f.Date("starts_at"), ends = f.Str("ends_at", 20) == "" ? null : f.Date("ends_at")?.AddDays(1);
            if (f.Str("starts_at", 20) != "" && starts == null) { v.Add("starts_at", "Enter a date like 2026-12-31."); }
            if (f.Str("ends_at", 20) != "" && ends == null) { v.Add("ends_at", "Enter a date like 2026-12-31."); }
            v.ThrowIfInvalid();
            return new DiscountInput(code == "" ? null : code, title, kind, value, applies, target, min, automatic, starts, ends, limit, f.Bool("active"));
        }

        async Task<Dictionary<string, object?>> DiscountModel(Discount? d) => D(("discount", d), ("f", DiscountForm(d)), ("errors", new Dictionary<string, string>()),
            ("collections", await Catalog.CollectionsAsync(db)), ("products", (await Catalog.ListProductsAsync(db, null, null, null, "title", 1, 500)).Items));

        app.Get("/admin/discounts", async (req, res) => await shop.AdminPage(req, res, "discounts.html", new { discounts = await Discounts.ListAsync(db), now = DateTimeOffset.UtcNow }));
        app.Get("/admin/discounts/new", async (req, res) => await shop.AdminPage(req, res, "discount-form.html", await DiscountModel(null)));
        app.Get("/admin/discounts/:id", async (req, res) =>
        {
            Discount d = await Discounts.ByIdAsync(db, Id(req)) ?? throw new HttpException(404, "Discount not found.");
            await shop.AdminPage(req, res, "discount-form.html", await DiscountModel(d));
        });

        async Task SaveDiscount(Request req, Response res, long? id)
        {
            Discount? existing = id == null ? null : await Discounts.ByIdAsync(db, id.Value) ?? throw new HttpException(404, "Discount not found.");
            try
            {
                DiscountInput i = ReadDiscount(FormInput.Of(req));
                try
                {
                    Discount d = id == null ? await Discounts.CreateAsync(db, i) : await Discounts.UpdateAsync(db, id.Value, i);
                    await shop.Redirect(res, "/admin/discounts", "ok", $"Discount “{d.Title}” saved.");
                }
                catch (PgException ex) when (ex.SqlState == "23505") { throw new ApiException(422, "duplicate_code", "That code is already used.", new Dictionary<string, string> { ["code"] = "That code is already used." }); }
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                await shop.Invalid(req, res, "discount-form.html", await DiscountModel(existing), ex);
            }
        }

        app.Post("/admin/discounts", (req, res) => new ValueTask(SaveDiscount(req, res, null)));
        app.Post("/admin/discounts/:id", (req, res) => new ValueTask(SaveDiscount(req, res, Id(req))));
        app.Post("/admin/discounts/:id/delete", async (req, res) =>
        {
            await Discounts.DeleteAsync(db, Id(req));
            await shop.Redirect(res, "/admin/discounts", "ok", "Discount deleted.");
        });

        // ---- blog (one category and up to 5 tags per post, on purpose) -----------------------------------------------------
        PostInput ReadPost(FormInput f)
        {
            var v = new Validator();
            string title = v.Text("title", f.Str("title", 200), 1, 200, "Title");
            string body = v.Text("body", f.Body("body", 100_000), 1, 100_000, "Body");
            string excerpt = v.Text("excerpt", f.Str("excerpt", 400), 0, 300, "Excerpt");
            string category = v.Text("category", f.Str("category", 60), 0, 40, "Category");
            string[] tags = [.. f.Str("tags", 300).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => t.ToLowerInvariant()).Where(t => t.Length > 0).Distinct()];
            if (tags.Length > 5) { v.Add("tags", "Use at most 5 tags."); }
            else if (tags.Any(t => t.Length > 30)) { v.Add("tags", "A tag can be at most 30 characters."); }
            string status = f.Str("status", 20);
            v.OneOf("status", status, "draft", "published");
            v.Text("seo_title", f.Str("seo_title", 200), 0, 70, "SEO title");
            v.Text("seo_description", f.Str("seo_description", 400), 0, 160, "Meta description");
            v.ThrowIfInvalid();
            return new PostInput(title, f.Str("handle", 100) is { Length: > 0 } h ? h : null, excerpt, body, category, tags, status, f.Str("image_url", 500), f.Str("image_alt", 200), f.Str("seo_title", 200), f.Str("seo_description", 400));
        }

        async Task<PostInput> ReadPostWithImage(FormInput f)
        {
            PostInput i = ReadPost(f);
            return f.File("image") is UploadedFile file ? i with { ImageUrl = await Uploads.SaveImageAsync(file, shop.Config.UploadsDir) } : i;
        }

        app.Get("/admin/blog", async (req, res) =>
        {
            int page = PageOf(req);
            var (posts, total) = await Blog.ListAsync(db, false, null, null, page, PageSize);
            await shop.AdminPage(req, res, "blog.html", new { posts, paging = Paging(page, total) });
        });
        app.Get("/admin/blog/new", async (req, res) => await shop.AdminPage(req, res, "post-form.html", D(("post", null), ("f", PostForm(null)), ("errors", new Dictionary<string, string>()), ("categories", await Blog.CategoriesAsync(db)))));
        app.Get("/admin/blog/:id", async (req, res) =>
        {
            BlogPost p = await Blog.ByIdAsync(db, Id(req)) ?? throw new HttpException(404, "Post not found.");
            await shop.AdminPage(req, res, "post-form.html", D(("post", p), ("f", PostForm(p)), ("errors", new Dictionary<string, string>()), ("categories", await Blog.CategoriesAsync(db))));
        });

        app.Post("/admin/blog", async (req, res) =>
        {
            try
            {
                BlogPost p = await Blog.CreateAsync(db, req.Get<AdminUser>("admin")!.Id, await ReadPostWithImage(FormInput.Of(req)));
                await shop.Redirect(res, $"/admin/blog/{p.Id}", "ok", p.Status == "published" ? "Post published." : "Draft saved.");
            }
            catch (ApiException ex) when (ex.Fields != null || ex.Code is "image_type" or "image_too_large")
            {
                await shop.Invalid(req, res, "post-form.html", D(("post", null), ("categories", await Blog.CategoriesAsync(db))), ex);
            }
        });

        app.Post("/admin/blog/:id", async (req, res) =>
        {
            long id = Id(req);
            BlogPost existing = await Blog.ByIdAsync(db, id) ?? throw new HttpException(404, "Post not found.");
            try
            {
                await Blog.UpdateAsync(db, id, await ReadPostWithImage(FormInput.Of(req)));
                await shop.Redirect(res, $"/admin/blog/{id}", "ok", "Post saved.");
            }
            catch (ApiException ex) when (ex.Fields != null || ex.Code is "image_type" or "image_too_large")
            {
                await shop.Invalid(req, res, "post-form.html", D(("post", existing), ("categories", await Blog.CategoriesAsync(db))), ex);
            }
        });

        app.Post("/admin/blog/:id/delete", async (req, res) =>
        {
            await Blog.DeleteAsync(db, Id(req));
            await shop.Redirect(res, "/admin/blog", "ok", "Post deleted.");
        });

        // ---- customers & email marketing ------------------------------------------------------------------------------------
        app.Get("/admin/customers", async (req, res) =>
        {
            int page = PageOf(req);
            string q = req.Query("q") ?? "";
            bool? marketing = req.Query("marketing") == "1" ? true : null;
            var (items, total) = await Customers.ListAsync(db, q == "" ? null : q, marketing, page, PageSize);
            await shop.AdminPage(req, res, "customers.html", new { customers = items, q, marketing = marketing == true, paging = Paging(page, total) });
        });

        app.Get("/admin/marketing", async (req, res) =>
        {
            var campaigns = await db.QueryAsync("select subject, recipients, created_at from campaigns order by id desc limit 20", r => new { subject = r.GetString(0), recipients = r.GetInt(1), createdAt = r.GetDateTimeOffset(2) });
            await shop.AdminPage(req, res, "marketing.html", D(("recipients", (await Customers.MarketingRecipientsAsync(db)).Count), ("campaigns", campaigns), ("f", D()), ("errors", new Dictionary<string, string>())));
        });

        app.Post("/admin/marketing", shop.Limiter.For("campaign", 5), async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            try
            {
                var v = new Validator();
                string subject = v.Text("subject", f.Str("subject", 200), 1, 200, "Subject");
                string body = v.Text("body", f.Body("body", 20_000), 1, 20_000, "Message");
                v.ThrowIfInvalid();
                List<Customer> to = await Customers.MarketingRecipientsAsync(db);
                if (f.Str("test", 5) == "1")
                {
                    AdminUser me = req.Get<AdminUser>("admin")!;
                    shop.Mail.Enqueue(Emails.Campaign(new Customer(0, me.Email, me.Name, true, "test", DateTimeOffset.UtcNow, 0, 0), "[Test] " + subject, body, shop.Store, shop.BaseUrl + "/unsubscribe/test"));
                    await shop.Redirect(res, "/admin/marketing", "ok", $"A test email was sent to {me.Email}.");
                    return;
                }

                foreach (Customer c in to) { shop.Mail.Enqueue(Emails.Campaign(c, subject, body, shop.Store, $"{shop.BaseUrl}/unsubscribe/{c.UnsubscribeToken}")); }
                await db.ExecuteAsync("insert into campaigns (subject, body, recipients) values ($1,$2,$3)", subject, body, to.Count);
                await shop.Redirect(res, "/admin/marketing", "ok", $"Campaign queued for {to.Count} {(to.Count == 1 ? "customer" : "customers")}.");
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                var campaigns = await db.QueryAsync("select subject, recipients, created_at from campaigns order by id desc limit 20", r => new { subject = r.GetString(0), recipients = r.GetInt(1), createdAt = r.GetDateTimeOffset(2) });
                await shop.Invalid(req, res, "marketing.html", D(("recipients", (await Customers.MarketingRecipientsAsync(db)).Count), ("campaigns", campaigns)), ex);
            }
        });
    }
}
