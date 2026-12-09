using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Enigma;
using Enigma.Postgres;

namespace Mise;

public static partial class AdminRoutes
{
    private static readonly JsonSerializerOptions BundleJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();

    private static Dictionary<string, object?> ThemeForm(ThemeRow t) => D(("name", t.Name), ("description", t.Description), ("bg", t.Config.Bg), ("surface", t.Config.Surface), ("fg", t.Config.Fg), ("muted", t.Config.Muted),
        ("border", t.Config.Border), ("accent", t.Config.Accent), ("accent_text", t.Config.AccentText), ("font", t.Config.Font), ("heading_font", t.Config.HeadingFont), ("radius", t.Config.Radius.ToString()),
        ("grid_columns", t.Config.GridColumns.ToString()), ("header", t.Config.Header), ("card_style", t.Config.CardStyle), ("hero_text", t.Config.HeroText));

    private static Dictionary<string, object?> StoreForm(StoreSettings s) => D(("store_name", s.StoreName), ("tagline", s.Tagline), ("announcement", s.Announcement), ("seller_email", s.SellerEmail),
        ("currency", s.Currency), ("currency_symbol", s.CurrencySymbol), ("gtag_id", s.GtagId), ("seo_title", s.SeoTitle), ("seo_description", s.SeoDescription), ("robots_index", s.RobotsIndex ? "on" : ""),
        ("shipping_standard", Dollars(s.ShippingStandardCents)), ("shipping_express", Dollars(s.ShippingExpressCents)), ("free_over", Dollars(s.FreeShippingOverCents)));

    private static string Csv(string s, bool text) => "\"" + (text && s.Length > 0 && s[0] is '=' or '+' or '-' or '@' ? "'" + s : s).Replace("\"", "\"\"") + "\"";

    private static void MapStore(EnigmaApp app, Shop shop)
    {
        PgPool db = shop.Db;

        // ================================================ themes ==============================================================
        async Task ThemesPage(Request req, Response res, Dictionary<string, object?>? extra = null)
        {
            var m = D(("themes", await Themes.ListAsync(db)), ("active", shop.Store.ActiveTheme), ("errors", new List<string>()), ("styles", ThemeGen.Styles), ("g", D(("brand", "#1f5f5b"), ("mode", "light"), ("style", "classic"))));
            if (extra != null) { foreach (var kv in extra) { m[kv.Key] = kv.Value; } }
            await shop.AdminPage(req, res, "themes.html", m);
        }

        async Task<ThemeRow> Theme(Request req) => await Themes.ByIdAsync(db, Id(req)) ?? throw new HttpException(404, "Theme not found.");

        app.Get("/admin/themes", async (req, res) => await ThemesPage(req, res));

        app.Post("/admin/themes/:id/activate", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            await shop.Settings.SaveAsync(shop.Store with { ActiveTheme = t.Slug });
            shop.InvalidateCaches();
            await shop.Redirect(res, "/admin/themes", "ok", $"“{t.Name}” is now your storefront theme.");
        });

        app.Post("/admin/themes/:id/clone", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            string name = t.Name + " copy";
            ThemeRow c = await Themes.InsertAsync(db, await Themes.UniqueSlugAsync(db, name), name, t.Description, false, t.Config, new Dictionary<string, string>(t.Files));
            await shop.Redirect(res, $"/admin/themes/{c.Id}", "ok", "Theme duplicated. You can edit this copy.");
        });

        app.Post("/admin/themes/:id/delete", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            if (t.Builtin) { await shop.Redirect(res, "/admin/themes", "error", "Built-in themes cannot be deleted."); return; }
            if (t.Slug == shop.Store.ActiveTheme) { await shop.Redirect(res, "/admin/themes", "error", "This theme is in use. Activate another theme first."); return; }
            await Themes.DeleteAsync(db, t.Id);
            await shop.Redirect(res, "/admin/themes", "ok", "Theme deleted.");
        });

        app.Post("/admin/themes/generate", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            string name = f.Str("name", 60), brand = f.Str("brand", 7), mode = f.Str("mode", 10), style = f.Str("style", 10);
            var errors = new List<string>();
            if (name.Length < 2) { errors.Add("Give the theme a name."); }
            if (!HexColor().IsMatch(brand)) { errors.Add("Brand colour must look like #1f5f5b."); }
            if (mode is not ("light" or "dark")) { errors.Add("Mode must be light or dark."); }
            if (!ThemeGen.Styles.Contains(style)) { errors.Add("Choose a style."); }
            if (errors.Count > 0) { res.Status(422); await ThemesPage(req, res, D(("errors", errors), ("g", f.Echo()))); return; }
            ThemeConfig cfg = ThemeGen.FromBrand(brand, mode, style);
            ThemeRow basis = await Themes.BySlugAsync(db, "classic") ?? throw new InvalidOperationException("The Classic theme is missing.");
            ThemeRow t = await Themes.InsertAsync(db, await Themes.UniqueSlugAsync(db, name), name, $"Generated from {brand} ({mode}, {style}).", false, cfg, new Dictionary<string, string>(basis.Files));
            await shop.Redirect(res, $"/admin/themes/{t.Id}", "ok", "Theme generated. Tweak it here, then activate it on the Themes page.");
        });

        // export / import -----------------------------------------------------------------------------------------------------
        app.Get("/admin/themes/:id/export", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            string json = JsonSerializer.Serialize(new { format = "mise-theme", version = 1, name = t.Name, description = t.Description, config = t.Config, files = t.Files }, BundleJson);
            res.Header("Content-Disposition", $"attachment; filename=\"{t.Slug}.mise-theme.json\"").Type("application/json; charset=utf-8");
            await res.Send(json);
        });

        app.Post("/admin/themes/import", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            string text = f.File("bundle") is UploadedFile up ? up.ReadText() : f.Body("json", 800_000);
            var errors = new List<string>();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("format", out JsonElement fmt) == false || fmt.GetString() != "mise-theme") { errors.Add("This is not a Mise theme file (format must be \"mise-theme\")."); }
                else
                {
                    string name = (root.TryGetProperty("name", out JsonElement n) ? n.GetString() : null)?.Trim() ?? "";
                    string desc = (root.TryGetProperty("description", out JsonElement d) ? d.GetString() : null) ?? "";
                    ThemeConfig cfg = root.TryGetProperty("config", out JsonElement c) ? c.Deserialize<ThemeConfig>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new ThemeConfig() : new ThemeConfig();
                    var files = root.TryGetProperty("files", out JsonElement fl) && fl.ValueKind == JsonValueKind.Object
                        ? fl.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "") : [];
                    if (name.Length is < 2 or > 60) { errors.Add("The theme needs a name of 2 to 60 characters."); }
                    errors.AddRange(ThemeGen.Validate(cfg));
                    errors.AddRange(shop.Views.Check(files));
                    if (errors.Count == 0)
                    {
                        ThemeRow t = await Themes.InsertAsync(db, await Themes.UniqueSlugAsync(db, name), name, desc.Length > 300 ? desc[..300] : desc, false, cfg, files);
                        await shop.Redirect(res, $"/admin/themes/{t.Id}", "ok", "Theme imported. Activate it on the Themes page when you are ready.");
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { errors.Add("The file is not valid theme JSON: " + ex.Message); }

            res.Status(422);
            await ThemesPage(req, res, D(("errors", errors)));
        });

        // editor ----------------------------------------------------------------------------------------------------------------
        async Task EditorPage(Request req, Response res, ThemeRow t, Dictionary<string, object?>? f = null, List<string>? errors = null)
        {
            await shop.AdminPage(req, res, "theme-edit.html", D(("theme", t), ("f", f ?? ThemeForm(t)), ("problems", errors ?? []), ("files", t.Files.Keys.OrderBy(k => k).ToList()), ("required", Views.RequiredFiles), ("active", t.Slug == shop.Store.ActiveTheme)));
        }

        app.Get("/admin/themes/:id", async (req, res) => await EditorPage(req, res, await Theme(req)));

        app.Post("/admin/themes/:id", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            if (t.Builtin) { await shop.Redirect(res, $"/admin/themes/{t.Id}", "error", "Built-in themes are read-only. Duplicate it to make changes."); return; }
            FormInput f = FormInput.Of(req);
            var cfg = new ThemeConfig
            {
                Bg = f.Str("bg", 7), Surface = f.Str("surface", 7), Fg = f.Str("fg", 7), Muted = f.Str("muted", 7), Border = f.Str("border", 7), Accent = f.Str("accent", 7), AccentText = f.Str("accent_text", 7),
                Font = f.Str("font", 120), HeadingFont = f.Str("heading_font", 120), Radius = f.Int("radius", 6), GridColumns = f.Int("grid_columns", 3), Header = f.Str("header", 10), CardStyle = f.Str("card_style", 10), HeroText = f.Str("hero_text", 200),
            };
            string name = f.Str("name", 60);
            var errors = ThemeGen.Validate(cfg);
            if (name.Length < 2) { errors.Add("The theme needs a name."); }
            if (errors.Count > 0) { res.Status(422); await EditorPage(req, res, t, f.Echo(), errors); return; }
            shop.InvalidateCaches();
            await Themes.SaveAsync(db, t.Id, name, f.Str("description", 300), cfg, t.Files);
            await shop.Redirect(res, $"/admin/themes/{t.Id}", "ok", "Theme settings saved.");
        });

        async Task FilePage(Request req, Response res, ThemeRow t, string file, string content, List<string>? errors = null)
        {
            await shop.AdminPage(req, res, "theme-file.html", D(("theme", t), ("file", file), ("content", content), ("errors", errors ?? []), ("isNew", false), ("required", Views.RequiredFiles.Contains(file))));
        }

        app.Get("/admin/themes/:id/file", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            string file = req.Query("name") ?? "";
            if (!t.Files.TryGetValue(file, out string? content)) { throw new HttpException(404, "That file is not in this theme."); }
            await FilePage(req, res, t, file, content);
        });

        app.Post("/admin/themes/:id/file", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            if (t.Builtin) { await shop.Redirect(res, $"/admin/themes/{t.Id}", "error", "Built-in themes are read-only. Duplicate it to make changes."); return; }
            FormInput f = FormInput.Of(req);
            string file = f.Str("name", 80), content = f.Body("content", 200_000);
            if (!Views.IsAllowedFileName(file)) { res.Status(422); await FilePage(req, res, t, file, content, [$"File name not allowed: {file}"]); return; }
            var files = new Dictionary<string, string>(t.Files) { [file] = content };
            List<string> problems = shop.Views.Check(files);
            if (problems.Count > 0) { res.Status(422); await FilePage(req, res, t, file, content, problems); return; }
            shop.InvalidateCaches();
            await Themes.SaveAsync(db, t.Id, t.Name, t.Description, t.Config, files);
            await shop.Redirect(res, $"/admin/themes/{t.Id}/file?name={Uri.EscapeDataString(file)}", "ok", $"{file} saved.");
        });

        app.Post("/admin/themes/:id/file/new", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            if (t.Builtin) { await shop.Redirect(res, $"/admin/themes/{t.Id}", "error", "Built-in themes are read-only."); return; }
            string file = FormInput.Of(req).Str("name", 80);
            if (!Views.IsAllowedFileName(file) || t.Files.ContainsKey(file)) { await shop.Redirect(res, $"/admin/themes/{t.Id}", "error", "Use a new file name like snippets/banner.html or assets/extra.css."); return; }
            var files = new Dictionary<string, string>(t.Files) { [file] = file.EndsWith(".css") ? "/* styles */\n" : "" };
            shop.InvalidateCaches();
            await Themes.SaveAsync(db, t.Id, t.Name, t.Description, t.Config, files);
            await shop.Redirect(res, $"/admin/themes/{t.Id}/file?name={Uri.EscapeDataString(file)}", "ok", "File created.");
        });

        app.Post("/admin/themes/:id/file/delete", async (req, res) =>
        {
            ThemeRow t = await Theme(req);
            string file = FormInput.Of(req).Str("name", 80);
            if (t.Builtin || Views.RequiredFiles.Contains(file) || !t.Files.ContainsKey(file)) { await shop.Redirect(res, $"/admin/themes/{t.Id}", "error", "That file cannot be deleted."); return; }
            var files = new Dictionary<string, string>(t.Files);
            files.Remove(file);
            List<string> problems = shop.Views.Check(files);
            if (problems.Count > 0) { await shop.Redirect(res, $"/admin/themes/{t.Id}", "error", "Other templates still use this file: " + problems[0]); return; }
            shop.InvalidateCaches();
            await Themes.SaveAsync(db, t.Id, t.Name, t.Description, t.Config, files);
            await shop.Redirect(res, $"/admin/themes/{t.Id}", "ok", $"{file} deleted.");
        });

        // ================================================ reports =============================================================
        app.Get("/admin/reports", async (req, res) => await shop.AdminPage(req, res, "reports.html", new { reports = Reports.All, report = (object?)null }));

        app.Get("/admin/reports/:key", async (req, res) =>
        {
            ReportDef def = Reports.Find(req.Param("key")!) ?? throw new HttpException(404, "Report not found.");
            DateTimeOffset to = DateTime.TryParse(req.Query("to"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime t1) ? new DateTimeOffset(t1.Date, TimeSpan.Zero) : DateTimeOffset.UtcNow.Date;
            DateTimeOffset from = DateTime.TryParse(req.Query("from"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime f1) ? new DateTimeOffset(f1.Date, TimeSpan.Zero) : to.AddDays(-29);
            string group = req.Query("group") is "week" or "month" ? req.Query("group")! : "day";
            ReportResult result = await Reports.RunAsync(db, def, from, to.AddDays(1), group);
            string sym = shop.Store.CurrencySymbol;

            if (req.Query("format") == "csv")
            {
                var sb = new StringBuilder();
                sb.AppendLine(string.Join(",", def.Columns.Select(c => Csv(c.Title, true))));
                foreach (string?[] row in result.Rows)
                {
                    sb.AppendLine(string.Join(",", def.Columns.Select((c, i) => c.Kind == "money" ? Dollars(long.TryParse(row[i], out long cents) ? cents : 0) : Csv(row[i] ?? "", c.Kind == "text"))));
                }

                res.Header("Content-Disposition", $"attachment; filename=\"{def.Key}-{from:yyyyMMdd}-{to:yyyyMMdd}.csv\"").Type("text/csv; charset=utf-8");
                await res.Send("﻿" + sb);
                return;
            }

            var totals = new long[def.Columns.Length];
            var rows = new List<string[]>();
            foreach (string?[] row in result.Rows)
            {
                var cells = new string[row.Length];
                for (int i = 0; i < row.Length; i++)
                {
                    ReportColumn c = def.Columns[i];
                    long.TryParse(row[i], out long n);
                    if (c.Kind != "text") { totals[i] += n; }
                    cells[i] = c.Kind == "money" ? Money.Format(n, sym) : row[i] ?? "";
                }

                rows.Add(cells);
            }

            string[] totalRow = [.. def.Columns.Select((c, i) => i == 0 ? "Total" : c.Kind == "money" ? Money.Format(totals[i], sym) : c.Kind == "int" ? totals[i].ToString() : "")];
            await shop.AdminPage(req, res, "reports.html", new
            {
                reports = Reports.All, report = def, columns = def.Columns, rows, totalRow, from = from.ToString("yyyy-MM-dd"), to = to.ToString("yyyy-MM-dd"), group,
                csvUrl = $"/admin/reports/{def.Key}?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&group={group}&format=csv",
            });
        });

        // ================================================ settings & SEO =======================================================
        app.Get("/admin/settings", async (req, res) => await shop.AdminPage(req, res, "settings.html", D(("f", StoreForm(shop.Store)), ("errors", new Dictionary<string, string>()))));

        app.Post("/admin/settings", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            try
            {
                var v = new Validator();
                string storeName = v.Text("store_name", f.Str("store_name", 80), 1, 80, "Store name");
                string seller = v.Email("seller_email", f.Str("seller_email", 254));
                string gtag = f.Str("gtag_id", 30).ToUpperInvariant();
                if (!SettingsStore.IsValidGtag(gtag)) { v.Add("gtag_id", "That does not look like a Google tag ID. Use a measurement ID like G-ABC123XYZ."); }
                string symbol = f.Str("currency_symbol", 4);
                if (symbol == "") { v.Add("currency_symbol", "Currency symbol is required."); }
                string currency = f.Str("currency", 3).ToUpperInvariant();
                if (currency.Length != 3) { v.Add("currency", "Use a 3-letter currency code like USD."); }
                long? std = f.Cents("shipping_standard"), exp = f.Cents("shipping_express"), free = f.Str("free_over", 20) == "" ? 0 : f.Cents("free_over");
                if (std == null) { v.Add("shipping_standard", "Enter an amount like 5.00."); }
                if (exp == null) { v.Add("shipping_express", "Enter an amount like 15.00."); }
                if (free == null) { v.Add("free_over", "Enter an amount, or leave empty for no free shipping."); }
                v.Text("seo_title", f.Str("seo_title", 200), 0, 70, "SEO title");
                v.Text("seo_description", f.Str("seo_description", 400), 0, 160, "Meta description");
                v.ThrowIfInvalid();
                await shop.Settings.SaveAsync(shop.Store with
                {
                    StoreName = storeName, Tagline = f.Str("tagline", 200), Announcement = f.Str("announcement", 200), SellerEmail = seller, Currency = currency, CurrencySymbol = symbol, GtagId = gtag,
                    SeoTitle = f.Str("seo_title", 200), SeoDescription = f.Str("seo_description", 400), RobotsIndex = f.Bool("robots_index"),
                    ShippingStandardCents = std!.Value, ShippingExpressCents = exp!.Value, FreeShippingOverCents = free!.Value,
                });
                shop.InvalidateCaches();
                await shop.Redirect(res, "/admin/settings", "ok", "Settings saved.");
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                await shop.Invalid(req, res, "settings.html", D(), ex);
            }
        });

        app.Post("/admin/settings/password", shop.Limiter.For("admin-password", 5), async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            AdminUser me = req.Get<AdminUser>("admin")!;
            var found = await AdminUsers.FindAsync(db, me.Email);
            if (!await shop.Hasher.VerifyAsync(f.Body("current", 200), found?.Hash)) { await shop.Redirect(res, "/admin/settings", "error", "Your current password is not right."); return; }
            string next = f.Body("new", 200);
            if (next.Length is < 8 or > 128) { await shop.Redirect(res, "/admin/settings", "error", "The new password must be 8 to 128 characters."); return; }
            await AdminUsers.UpdatePasswordAsync(db, me.Id, await shop.Hasher.HashAsync(next));
            await shop.Redirect(res, "/admin/settings", "ok", "Password changed.");
        });

        app.Get("/admin/seo", async (req, res) =>
        {
            var (products, _) = await Catalog.ListProductsAsync(db, null, null, null, "title", 1, 500);
            var (posts, _) = await Blog.ListAsync(db, false, null, null, 1, 500);
            HashSet<long> noAlt = await Catalog.ProductsMissingAltAsync(db);
            await shop.AdminPage(req, res, "seo.html", new
            {
                products, posts, noAlt = noAlt.ToList(),
                gtagOn = shop.Store.GtagId != "",
                missingProducts = products.Count(p => p.Status != "archived" && (p.SeoTitle == "" || p.SeoDescription == "" || noAlt.Contains(p.Id))),
                missingPosts = posts.Count(p => p.SeoTitle == "" || p.SeoDescription == "" || (p.ImageUrl != "" && p.ImageAlt == "")),
            });
        });
    }
}
