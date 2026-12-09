using Enigma;
using Enigma.Postgres;

namespace Mise;

public static partial class AdminRoutes
{
    internal static Dictionary<string, object?> D(params (string Key, object? Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    private static string Dollars(long? cents) => cents == null ? "" : (cents.Value / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> ProductForm(Product? p) => p == null
        ? D(("status", "draft"), ("track_inventory", "on"), ("stock", "0"))
        : D(("title", p.Title), ("handle", p.Handle), ("description", p.Description), ("price", Dollars(p.PriceCents)), ("compare_at", Dollars(p.CompareAtCents)), ("sku", p.Sku ?? ""),
            ("stock", p.Stock.ToString()), ("track_inventory", p.TrackInventory ? "on" : ""), ("status", p.Status), ("seo_title", p.SeoTitle), ("seo_description", p.SeoDescription));

    private static Dictionary<string, object?> CollectionForm(Collection? c) => c == null
        ? D()
        : D(("title", c.Title), ("handle", c.Handle), ("description", c.Description), ("image_url", c.ImageUrl), ("image_alt", c.ImageAlt), ("seo_title", c.SeoTitle), ("seo_description", c.SeoDescription));

    private static void MapCatalog(EnigmaApp app, Shop shop)
    {
        PgPool db = shop.Db;

        // ---- products -------------------------------------------------------------------------------------------------
        async Task<ProductInput> ReadProduct(FormInput f)
        {
            var v = new Validator();
            string title = v.Text("title", f.Str("title", 200), 1, 200, "Title");
            string description = v.Text("description", f.Body("description", 20_000), 0, 20_000, "Description");
            long? price = f.Cents("price");
            if (price == null) { v.Add("price", "Enter a price like 19.99."); }
            long? compare = null;
            if (f.Str("compare_at", 20) != "") { compare = f.Cents("compare_at"); if (compare == null) { v.Add("compare_at", "Enter a price like 24.99, or leave empty."); } }
            int stock = f.Int("stock", 0);
            if (stock < 0) { v.Add("stock", "Stock cannot be negative."); }
            string status = f.Str("status", 20);
            v.OneOf("status", status, "draft", "active", "archived");
            string sku = f.Str("sku", 60);
            v.Text("seo_title", f.Str("seo_title", 200), 0, 70, "SEO title");
            v.Text("seo_description", f.Str("seo_description", 400), 0, 160, "Meta description");
            v.ThrowIfInvalid();
            return new ProductInput(title, f.Str("handle", 100) is { Length: > 0 } h ? h : null, description, price!.Value, compare, sku == "" ? null : sku, stock, f.Bool("track_inventory"), status, "", "",
                f.Str("seo_title", 200), f.Str("seo_description", 400));
        }

        // Checks every new picture and the total before anything is saved, so a bad file never leaves a half-saved product.
        List<UploadedFile> CheckImages(FormInput f, int existing, int removing)
        {
            List<UploadedFile> files = f.Files("images");
            foreach (UploadedFile file in files) { Uploads.Check(file); }
            if (existing - removing + files.Count > Catalog.MaxImages)
            {
                string msg = $"A product can have at most {Catalog.MaxImages} pictures.";
                throw new ApiException(422, "too_many_images", msg, new Dictionary<string, string> { ["images"] = msg });
            }

            return files;
        }

        async Task SaveImages(FormInput f, long productId, List<ProductImage> existing, List<UploadedFile> files)
        {
            var alts = existing.ToDictionary(i => i.Id, i => f.Str($"alt_{i.Id}", 200));
            string newAlt = f.Str("new_alt", 200);
            var added = new List<(string, string)>();
            foreach (UploadedFile file in files) { added.Add((await Uploads.SaveImageAsync(file, shop.Config.UploadsDir), newAlt)); }
            long[] remove = [.. f.Longs("remove").Where(id => alts.ContainsKey(id))];
            long? cover = f.Long("cover") is { } c && alts.ContainsKey(c) && !remove.Contains(c) ? c : null;
            foreach (string url in await Catalog.UpdateImagesAsync(shop.Db, productId, alts, remove, cover, added)) { Uploads.Delete(url, shop.Config.UploadsDir); }
        }

        async Task ProductPage(Request req, Response res, Dictionary<string, object?> f, Product? p, long[] selected, List<ProductImage> images)
        {
            await shop.AdminPage(req, res, "product-form.html", new Dictionary<string, object?>
            {
                ["product"] = p, ["f"] = f, ["errors"] = new Dictionary<string, string>(), ["collections"] = await Catalog.CollectionsAsync(db), ["selected"] = selected, ["images"] = images, ["maxImages"] = Catalog.MaxImages,
            });
        }

        app.Get("/admin/products", async (req, res) =>
        {
            int page = PageOf(req);
            string q = req.Query("q") ?? "", status = req.Query("status") ?? "", sort = req.Query("sort") ?? "newest";
            var (items, total) = await Catalog.ListProductsAsync(db, status == "" ? null : status, q == "" ? null : q, null, sort, page, PageSize);
            await shop.AdminPage(req, res, "products.html", new { products = items, q, status, sort, paging = Paging(page, total) });
        });

        app.Get("/admin/products/new", async (req, res) => await ProductPage(req, res, ProductForm(null), null, [], []));
        app.Get("/admin/products/:id", async (req, res) =>
        {
            Product p = await Catalog.ProductByIdAsync(db, Id(req)) ?? throw new HttpException(404, "Product not found.");
            await ProductPage(req, res, ProductForm(p), p, await Catalog.CollectionIdsOfProductAsync(db, p.Id), await Catalog.ImagesAsync(db, p.Id));
        });

        app.Post("/admin/products", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            try
            {
                ProductInput input = await ReadProduct(f);
                List<UploadedFile> files = CheckImages(f, 0, 0);
                Product p = await Catalog.CreateProductAsync(db, input);
                await Catalog.SetProductCollectionsAsync(db, p.Id, f.Longs("collections"));
                await SaveImages(f, p.Id, [], files);
                shop.InvalidateCaches();
                await shop.Redirect(res, $"/admin/products/{p.Id}", "ok", "Product created.");
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                await shop.Invalid(req, res, "product-form.html", D(("product", null), ("collections", await Catalog.CollectionsAsync(db)), ("selected", f.Longs("collections")), ("images", new List<ProductImage>()), ("maxImages", Catalog.MaxImages)), ex);
            }
        });

        app.Post("/admin/products/:id", async (req, res) =>
        {
            long id = Id(req);
            Product existing = await Catalog.ProductByIdAsync(db, id) ?? throw new HttpException(404, "Product not found.");
            FormInput f = FormInput.Of(req);
            try
            {
                ProductInput input = await ReadProduct(f);
                List<ProductImage> current = await Catalog.ImagesAsync(db, id);
                List<UploadedFile> files = CheckImages(f, current.Count, f.Longs("remove").Count(r => current.Any(i => i.Id == r)));
                await Catalog.UpdateProductAsync(db, id, input);
                await Catalog.SetProductCollectionsAsync(db, id, f.Longs("collections"));
                await SaveImages(f, id, current, files);
                shop.InvalidateCaches();
                await shop.Redirect(res, $"/admin/products/{id}", "ok", "Product saved.");
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                await shop.Invalid(req, res, "product-form.html", D(("product", existing), ("collections", await Catalog.CollectionsAsync(db)), ("selected", f.Longs("collections")), ("images", await Catalog.ImagesAsync(db, id)), ("maxImages", Catalog.MaxImages)), ex);
            }
        });

        app.Post("/admin/products/:id/stock", async (req, res) =>
        {
            long id = Id(req);
            FormInput f = FormInput.Of(req);
            int? now = await Catalog.AdjustStockAsync(db, id, f.Int("delta", 0));
            shop.SetFlash(res, now == null ? "error" : "ok", now == null ? "Stock cannot go below zero." : $"Stock is now {now}.");
            await Storefront.Back(shop, req, res, "/admin/products");
        });

        app.Post("/admin/products/:id/delete", async (req, res) =>
        {
            long pid = Id(req);
            List<ProductImage> pics = await Catalog.ImagesAsync(db, pid);
            await Catalog.DeleteProductAsync(db, pid);
            foreach (ProductImage pic in pics) { Uploads.Delete(pic.Url, shop.Config.UploadsDir); }
            shop.InvalidateCaches();
            await shop.Redirect(res, "/admin/products", "ok", "Product deleted. Past orders keep their item names and prices.");
        });

        // ---- collections ----------------------------------------------------------------------------------------------
        CollectionInput ReadCollection(FormInput f)
        {
            var v = new Validator();
            string title = v.Text("title", f.Str("title", 120), 1, 120, "Title");
            v.Text("seo_title", f.Str("seo_title", 200), 0, 70, "SEO title");
            v.Text("seo_description", f.Str("seo_description", 400), 0, 160, "Meta description");
            v.ThrowIfInvalid();
            return new CollectionInput(title, f.Str("handle", 100) is { Length: > 0 } h ? h : null, f.Body("description", 5000), f.Str("image_url", 500), f.Str("image_alt", 200), f.Str("seo_title", 200), f.Str("seo_description", 400));
        }

        async Task<Dictionary<string, object?>> CollectionModel(Collection? c, long[]? selected = null) => D(
            ("collection", c), ("f", CollectionForm(c)), ("errors", new Dictionary<string, string>()),
            ("products", (await Catalog.ListProductsAsync(db, null, null, null, "title", 1, 500)).Items),
            ("selected", selected ?? (c == null ? [] : await Catalog.ProductIdsOfCollectionAsync(db, c.Id))));

        app.Get("/admin/collections", async (req, res) => await shop.AdminPage(req, res, "collections.html", new { collections = await Catalog.CollectionsAsync(db) }));
        app.Get("/admin/collections/new", async (req, res) => await shop.AdminPage(req, res, "collection-form.html", await CollectionModel(null)));
        app.Get("/admin/collections/:id", async (req, res) =>
        {
            Collection c = await Catalog.CollectionByIdAsync(db, Id(req)) ?? throw new HttpException(404, "Collection not found.");
            await shop.AdminPage(req, res, "collection-form.html", await CollectionModel(c));
        });

        app.Post("/admin/collections", async (req, res) =>
        {
            FormInput f = FormInput.Of(req);
            try
            {
                Collection c = await Catalog.CreateCollectionAsync(db, ReadCollection(f));
                await Catalog.SetCollectionProductsAsync(db, c.Id, f.Longs("products"));
                shop.InvalidateCaches();
                await shop.Redirect(res, $"/admin/collections/{c.Id}", "ok", "Collection created.");
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                Dictionary<string, object?> m = await CollectionModel(null, f.Longs("products"));
                await shop.Invalid(req, res, "collection-form.html", m, ex);
            }
        });

        app.Post("/admin/collections/:id", async (req, res) =>
        {
            long id = Id(req);
            Collection existing = await Catalog.CollectionByIdAsync(db, id) ?? throw new HttpException(404, "Collection not found.");
            FormInput f = FormInput.Of(req);
            try
            {
                await Catalog.UpdateCollectionAsync(db, id, ReadCollection(f));
                await Catalog.SetCollectionProductsAsync(db, id, f.Longs("products"));
                shop.InvalidateCaches();
                await shop.Redirect(res, $"/admin/collections/{id}", "ok", "Collection saved.");
            }
            catch (ApiException ex) when (ex.Fields != null)
            {
                Dictionary<string, object?> m = await CollectionModel(existing, f.Longs("products"));
                await shop.Invalid(req, res, "collection-form.html", m, ex);
            }
        });

        app.Post("/admin/collections/:id/delete", async (req, res) =>
        {
            await Catalog.DeleteCollectionAsync(db, Id(req));
            shop.InvalidateCaches();
            await shop.Redirect(res, "/admin/collections", "ok", "Collection deleted. Its products are still in the shop.");
        });
    }
}
