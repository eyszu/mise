using Enigma.Postgres;

namespace Mise;

public sealed record ProductInput(string Title, string? Handle, string Description, long PriceCents, long? CompareAtCents, string? Sku, int Stock, bool TrackInventory,
    string Status, string ImageUrl, string ImageAlt, string SeoTitle, string SeoDescription);

public sealed record CollectionInput(string Title, string? Handle, string Description, string ImageUrl, string ImageAlt, string SeoTitle, string SeoDescription);

public static class Catalog
{
    private const string PCols = "p.id, p.handle, p.title, p.description, p.price_cents, p.compare_at_cents, p.sku, p.stock, p.track_inventory, p.status, p.image_url, p.image_alt, p.seo_title, p.seo_description, p.created_at";

    public static Product MapProduct(PgRow r) => new(r.GetLong("id"), r.GetString("handle"), r.GetString("title"), r.GetString("description"), r.GetLong("price_cents"),
        r.GetLongOrNull("compare_at_cents"), r.GetStringOrNull("sku"), r.GetInt("stock"), r.GetBool("track_inventory"), r.GetString("status"), r.GetString("image_url"),
        r.GetString("image_alt"), r.GetString("seo_title"), r.GetString("seo_description"), r.GetDateTimeOffset("created_at"));

    private static Collection MapCollection(PgRow r) => new(r.GetLong("id"), r.GetString("handle"), r.GetString("title"), r.GetString("description"), r.GetString("image_url"),
        r.GetString("image_alt"), r.GetString("seo_title"), r.GetString("seo_description"), r.GetInt("product_count"));

    /// <summary>Products with optional filters. Storefront passes status "active"; admin passes null for all.</summary>
    public static async Task<(List<Product> Items, long Total)> ListProductsAsync(IPgExecutor db, string? status, string? search, long? collectionId, string sort, int page, int pageSize)
    {
        var where = new List<string> { "true" };
        var args = new List<object?>();
        if (status != null) { args.Add(status); where.Add($"p.status = ${args.Count}"); }
        if (!string.IsNullOrWhiteSpace(search)) { args.Add(search); where.Add($"(to_tsvector('english', p.title || ' ' || p.description) @@ plainto_tsquery('english', ${args.Count}) or p.title ilike '%' || ${args.Count} || '%')"); }
        if (collectionId != null) { args.Add(collectionId.Value); where.Add($"exists (select 1 from collection_products cp where cp.product_id = p.id and cp.collection_id = ${args.Count}::bigint)"); }
        string order = sort switch
        {
            "price-asc" => "p.price_cents asc, p.id",
            "price-desc" => "p.price_cents desc, p.id",
            "title" => "p.title asc, p.id",
            "stock" => "p.stock asc, p.id",
            _ => "p.created_at desc, p.id desc",
        };
        string w = string.Join(" and ", where);
        int n = args.Count;
        object?[] listArgs = [.. args, pageSize, (Math.Max(1, page) - 1) * pageSize];
        Task<List<Product>> items = db.QueryAsync($"select {PCols} from products p where {w} order by {order} limit ${n + 1} offset ${n + 2}", MapProduct, listArgs);
        Task<long> total = db.ScalarAsync<long>($"select count(*) from products p where {w}", [.. args]);
        await Task.WhenAll(items, total);
        return (items.Result, total.Result);
    }

    public static Task<Product?> ProductByHandleAsync(IPgExecutor db, string handle) => db.QueryFirstOrDefaultAsync($"select {PCols} from products p where p.handle = $1", MapProduct, handle);

    public static Task<Product?> ProductByIdAsync(IPgExecutor db, long id) => db.QueryFirstOrDefaultAsync($"select {PCols} from products p where p.id = $1", MapProduct, id);

    public static Task<List<Product>> ProductsByIdsAsync(IPgExecutor db, long[] ids) =>
        ids.Length == 0 ? Task.FromResult(new List<Product>()) : db.QueryAsync($"select {PCols} from products p where p.id = any($1::bigint[])", MapProduct, (object)ids);

    public static Task<List<Product>> LowStockAsync(IPgExecutor db, int threshold) =>
        db.QueryAsync($"select {PCols} from products p where p.track_inventory and p.status <> 'archived' and p.stock <= $1 order by p.stock, p.title limit 20", MapProduct, threshold);

    public static async Task<Product> CreateProductAsync(IPgExecutor db, ProductInput i)
    {
        string handle = await Handles.UniqueAsync(db, "products", string.IsNullOrWhiteSpace(i.Handle) ? i.Title : i.Handle);
        long id = await db.ScalarAsync<long>(
            "insert into products (handle, title, description, price_cents, compare_at_cents, sku, stock, track_inventory, status, image_url, image_alt, seo_title, seo_description) values ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13) returning id",
            handle, i.Title, i.Description, i.PriceCents, i.CompareAtCents, i.Sku, i.Stock, i.TrackInventory, i.Status, i.ImageUrl, i.ImageAlt, i.SeoTitle, i.SeoDescription);
        return (await ProductByIdAsync(db, id))!;
    }

    public static async Task<Product> UpdateProductAsync(IPgExecutor db, long id, ProductInput i)
    {
        string handle = await Handles.UniqueAsync(db, "products", string.IsNullOrWhiteSpace(i.Handle) ? i.Title : i.Handle, id);
        await db.ExecuteAsync(
            "update products set handle=$2, title=$3, description=$4, price_cents=$5, compare_at_cents=$6, sku=$7, stock=$8, track_inventory=$9, status=$10, image_url=$11, image_alt=$12, seo_title=$13, seo_description=$14, updated_at=now() where id=$1",
            id, handle, i.Title, i.Description, i.PriceCents, i.CompareAtCents, i.Sku, i.Stock, i.TrackInventory, i.Status, i.ImageUrl, i.ImageAlt, i.SeoTitle, i.SeoDescription);
        return (await ProductByIdAsync(db, id))!;
    }

    public static Task<int> DeleteProductAsync(IPgExecutor db, long id) => db.ExecuteAsync("delete from products where id = $1", id);

    /// <summary>Changes stock by a delta, never below zero. Returns the new stock, or null if the product doesn't exist.</summary>
    public static Task<int?> AdjustStockAsync(IPgExecutor db, long id, int delta) =>
        db.QueryFirstOrDefaultAsync<int?>("update products set stock = greatest(0, stock + $2), updated_at = now() where id = $1 returning stock", r => r.GetInt(0), id, delta);

    // ---- collections --------------------------------------------------------------------------------------

    private const string CCols = "c.id, c.handle, c.title, c.description, c.image_url, c.image_alt, c.seo_title, c.seo_description, (select count(*) from collection_products cp join products p on p.id = cp.product_id where cp.collection_id = c.id and p.status = 'active')::int as product_count";

    public static Task<List<Collection>> CollectionsAsync(IPgExecutor db) => db.QueryAsync($"select {CCols} from collections c order by c.title", MapCollection);

    public static Task<Collection?> CollectionByHandleAsync(IPgExecutor db, string handle) => db.QueryFirstOrDefaultAsync($"select {CCols} from collections c where c.handle = $1", MapCollection, handle);

    public static Task<Collection?> CollectionByIdAsync(IPgExecutor db, long id) => db.QueryFirstOrDefaultAsync($"select {CCols} from collections c where c.id = $1", MapCollection, id);

    public static async Task<Collection> CreateCollectionAsync(IPgExecutor db, CollectionInput i)
    {
        string handle = await Handles.UniqueAsync(db, "collections", string.IsNullOrWhiteSpace(i.Handle) ? i.Title : i.Handle);
        long id = await db.ScalarAsync<long>("insert into collections (handle, title, description, image_url, image_alt, seo_title, seo_description) values ($1,$2,$3,$4,$5,$6,$7) returning id",
            handle, i.Title, i.Description, i.ImageUrl, i.ImageAlt, i.SeoTitle, i.SeoDescription);
        return (await CollectionByIdAsync(db, id))!;
    }

    public static async Task<Collection> UpdateCollectionAsync(IPgExecutor db, long id, CollectionInput i)
    {
        string handle = await Handles.UniqueAsync(db, "collections", string.IsNullOrWhiteSpace(i.Handle) ? i.Title : i.Handle, id);
        await db.ExecuteAsync("update collections set handle=$2, title=$3, description=$4, image_url=$5, image_alt=$6, seo_title=$7, seo_description=$8 where id=$1",
            id, handle, i.Title, i.Description, i.ImageUrl, i.ImageAlt, i.SeoTitle, i.SeoDescription);
        return (await CollectionByIdAsync(db, id))!;
    }

    public static Task<int> DeleteCollectionAsync(IPgExecutor db, long id) => db.ExecuteAsync("delete from collections where id = $1", id);

    public static async Task<long[]> CollectionIdsOfProductAsync(IPgExecutor db, long productId) =>
        [.. await db.QueryAsync("select collection_id from collection_products where product_id = $1", r => r.GetLong(0), productId)];

    public static async Task<long[]> ProductIdsOfCollectionAsync(IPgExecutor db, long collectionId) =>
        [.. await db.QueryAsync("select product_id from collection_products where collection_id = $1 order by position, product_id", r => r.GetLong(0), collectionId)];

    public static async Task SetProductCollectionsAsync(PgPool db, long productId, long[] collectionIds)
    {
        await using PgTransaction tx = await db.BeginTransactionAsync();
        await tx.ExecuteAsync("delete from collection_products where product_id = $1", productId);
        if (collectionIds.Length > 0)
        {
            await tx.ExecuteAsync("insert into collection_products (collection_id, product_id) select c.id, $1::bigint from collections c where c.id = any($2::bigint[]) on conflict do nothing", productId, (object)collectionIds);
        }

        await tx.CommitAsync();
    }

    public static async Task SetCollectionProductsAsync(PgPool db, long collectionId, long[] productIds)
    {
        await using PgTransaction tx = await db.BeginTransactionAsync();
        await tx.ExecuteAsync("delete from collection_products where collection_id = $1", collectionId);
        if (productIds.Length > 0)
        {
            await tx.ExecuteAsync("insert into collection_products (collection_id, product_id, position) select $1::bigint, p.id, 0 from products p where p.id = any($2::bigint[]) on conflict do nothing", collectionId, (object)productIds);
        }

        await tx.CommitAsync();
    }

    /// <summary>For each product id, the collection ids it belongs to (used to apply collection discounts).</summary>
    public static async Task<Dictionary<long, HashSet<long>>> MembershipAsync(IPgExecutor db, long[] productIds)
    {
        var map = new Dictionary<long, HashSet<long>>();
        if (productIds.Length == 0) { return map; }
        foreach ((long p, long c) in await db.QueryAsync("select product_id, collection_id from collection_products where product_id = any($1::bigint[])", r => (r.GetLong(0), r.GetLong(1)), (object)productIds))
        {
            if (!map.TryGetValue(p, out HashSet<long>? set)) { map[p] = set = []; }
            set.Add(c);
        }

        return map;
    }
}
