using Enigma.Postgres;

namespace Mise;

public sealed record PostInput(string Title, string? Handle, string Excerpt, string Body, string Category, string[] Tags, string Status, string ImageUrl, string ImageAlt,
    string SeoTitle, string SeoDescription);

public static class Blog
{
    private const string Cols = "p.id, p.handle, p.title, p.excerpt, p.body, p.category, array_to_string(p.tags, ',') as tags, p.status, p.published_at, coalesce(u.name, '') as author, p.image_url, p.image_alt, p.seo_title, p.seo_description, p.updated_at";

    private static BlogPost Map(PgRow r) => new(r.GetLong("id"), r.GetString("handle"), r.GetString("title"), r.GetString("excerpt"), r.GetString("body"), r.GetString("category"),
        r.GetString("tags").Length == 0 ? [] : r.GetString("tags").Split(','), r.GetString("status"), r.GetDateTimeOffsetOrNull("published_at"), r.GetString("author"),
        r.GetString("image_url"), r.GetString("image_alt"), r.GetString("seo_title"), r.GetString("seo_description"), r.GetDateTimeOffset("updated_at"));

    public static async Task<(List<BlogPost> Items, long Total)> ListAsync(IPgExecutor db, bool publishedOnly, string? category, string? tag, int page, int pageSize)
    {
        var where = new List<string> { publishedOnly ? "p.status = 'published' and p.published_at <= now()" : "true" };
        var args = new List<object?>();
        if (!string.IsNullOrEmpty(category)) { args.Add(category); where.Add($"lower(p.category) = lower(${args.Count})"); }
        if (!string.IsNullOrEmpty(tag)) { args.Add(tag); where.Add($"${args.Count} = any(p.tags)"); }
        string w = string.Join(" and ", where);
        int n = args.Count;
        object?[] listArgs = [.. args, pageSize, (Math.Max(1, page) - 1) * pageSize];
        Task<List<BlogPost>> items = db.QueryAsync($"select {Cols} from blog_posts p left join users u on u.id = p.author_id where {w} order by coalesce(p.published_at, p.created_at) desc, p.id desc limit ${n + 1} offset ${n + 2}", Map, listArgs);
        Task<long> total = db.ScalarAsync<long>($"select count(*) from blog_posts p where {w}", [.. args]);
        await Task.WhenAll(items, total);
        return (items.Result, total.Result);
    }

    public static Task<BlogPost?> ByHandleAsync(IPgExecutor db, string handle) => db.QueryFirstOrDefaultAsync($"select {Cols} from blog_posts p left join users u on u.id = p.author_id where p.handle = $1", Map, handle);

    public static Task<BlogPost?> ByIdAsync(IPgExecutor db, long id) => db.QueryFirstOrDefaultAsync($"select {Cols} from blog_posts p left join users u on u.id = p.author_id where p.id = $1", Map, id);

    public static Task<List<Facet>> CategoriesAsync(IPgExecutor db) => db.QueryAsync(
        "select category, count(*)::int from blog_posts where status = 'published' and category <> '' group by category order by category", r => new Facet(r.GetString(0), r.GetInt(1)));

    public static Task<List<Facet>> TagsAsync(IPgExecutor db) => db.QueryAsync(
        "select t, count(*)::int from blog_posts, unnest(tags) as t where status = 'published' group by t order by count(*) desc, t limit 30", r => new Facet(r.GetString(0), r.GetInt(1)));

    public static async Task<BlogPost> CreateAsync(IPgExecutor db, long? authorId, PostInput i)
    {
        string handle = await Handles.UniqueAsync(db, "blog_posts", string.IsNullOrWhiteSpace(i.Handle) ? i.Title : i.Handle);
        long id = await db.ScalarAsync<long>(
            "insert into blog_posts (handle, title, excerpt, body, category, tags, status, published_at, author_id, image_url, image_alt, seo_title, seo_description) values ($1,$2,$3,$4,$5,$6::text[],$7::text,case when $7::text = 'published' then now() end,$8,$9,$10,$11,$12) returning id",
            handle, i.Title, i.Excerpt, i.Body, i.Category, (object)i.Tags, i.Status, authorId, i.ImageUrl, i.ImageAlt, i.SeoTitle, i.SeoDescription);
        return (await ByIdAsync(db, id))!;
    }

    public static async Task<BlogPost> UpdateAsync(IPgExecutor db, long id, PostInput i)
    {
        string handle = await Handles.UniqueAsync(db, "blog_posts", string.IsNullOrWhiteSpace(i.Handle) ? i.Title : i.Handle, id);
        await db.ExecuteAsync(
            "update blog_posts set handle=$2, title=$3, excerpt=$4, body=$5, category=$6, tags=$7::text[], status=$8::text, published_at = case when $8::text = 'published' then coalesce(published_at, now()) else published_at end, image_url=$9, image_alt=$10, seo_title=$11, seo_description=$12, updated_at=now() where id=$1",
            id, handle, i.Title, i.Excerpt, i.Body, i.Category, (object)i.Tags, i.Status, i.ImageUrl, i.ImageAlt, i.SeoTitle, i.SeoDescription);
        return (await ByIdAsync(db, id))!;
    }

    public static Task<int> DeleteAsync(IPgExecutor db, long id) => db.ExecuteAsync("delete from blog_posts where id = $1", id);
}
