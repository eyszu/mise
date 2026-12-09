using System.Text.Json;
using Enigma.Postgres;

namespace Mise;

/// <summary>The look of a theme. These values feed the theme's CSS (assets/theme.css) and layout switches.</summary>
public sealed class ThemeConfig
{
    public string Bg { get; set; } = "#fbfaf7";
    public string Surface { get; set; } = "#ffffff";
    public string Fg { get; set; } = "#1d1d1b";
    public string Muted { get; set; } = "#6b6b66";
    public string Border { get; set; } = "#e4e1d8";
    public string Accent { get; set; } = "#1f5f5b";
    public string AccentText { get; set; } = "#ffffff";
    public string Font { get; set; } = "Georgia, 'Times New Roman', serif";
    public string HeadingFont { get; set; } = "Georgia, 'Times New Roman', serif";
    public int Radius { get; set; } = 6;
    public int GridColumns { get; set; } = 3;
    public string Header { get; set; } = "left";
    public string CardStyle { get; set; } = "plain";
    public string HeroText { get; set; } = "";
}

public sealed record ThemeRow(long Id, string Slug, string Name, string Description, bool Builtin, ThemeConfig Config, Dictionary<string, string> Files, DateTimeOffset UpdatedAt);

public static class Themes
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Cols = "id, slug, name, description, builtin, config::text as config, files::text as files, updated_at";

    private static ThemeRow Map(PgRow r) => new(r.GetLong("id"), r.GetString("slug"), r.GetString("name"), r.GetString("description"), r.GetBool("builtin"),
        JsonSerializer.Deserialize<ThemeConfig>(r.GetString("config"), Json) ?? new ThemeConfig(),
        JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString("files"), Json) ?? [], r.GetDateTimeOffset("updated_at"));

    public static Task<List<ThemeRow>> ListAsync(IPgExecutor db) => db.QueryAsync($"select {Cols} from themes order by builtin desc, id", Map);

    public static Task<ThemeRow?> BySlugAsync(IPgExecutor db, string slug) => db.QueryFirstOrDefaultAsync($"select {Cols} from themes where slug = $1", Map, slug);

    public static Task<ThemeRow?> ByIdAsync(IPgExecutor db, long id) => db.QueryFirstOrDefaultAsync($"select {Cols} from themes where id = $1", Map, id);

    public static async Task<ThemeRow> InsertAsync(IPgExecutor db, string slug, string name, string description, bool builtin, ThemeConfig config, Dictionary<string, string> files)
    {
        long id = await db.ScalarAsync<long>("insert into themes (slug, name, description, builtin, config, files) values ($1,$2,$3,$4,$5::jsonb,$6::jsonb) returning id",
            slug, name, description, builtin, JsonSerializer.Serialize(config, Json), JsonSerializer.Serialize(files, Json));
        return (await ByIdAsync(db, id))!;
    }

    public static Task SaveAsync(IPgExecutor db, long id, string name, string description, ThemeConfig config, Dictionary<string, string> files) =>
        db.ExecuteAsync("update themes set name = $2, description = $3, config = $4::jsonb, files = $5::jsonb, updated_at = now() where id = $1 and not builtin",
            id, name, description, JsonSerializer.Serialize(config, Json), JsonSerializer.Serialize(files, Json));

    /// <summary>Built-in themes are re-installed from disk on every start, so upgrades reach them.</summary>
    public static Task RefreshBuiltinAsync(IPgExecutor db, string slug, string name, string description, ThemeConfig config, Dictionary<string, string> files) =>
        db.ExecuteAsync("update themes set name = $2, description = $3, config = $4::jsonb, files = $5::jsonb, updated_at = now() where slug = $1 and builtin and (files::text <> $5::jsonb::text or config::text <> $4::jsonb::text)",
            slug, name, description, JsonSerializer.Serialize(config, Json), JsonSerializer.Serialize(files, Json));

    public static Task<int> DeleteAsync(IPgExecutor db, long id) => db.ExecuteAsync("delete from themes where id = $1 and not builtin", id);

    /// <summary>A free slug for a new theme name.</summary>
    public static async Task<string> UniqueSlugAsync(IPgExecutor db, string name)
    {
        string baseSlug = Slugs.From(name), slug = baseSlug;
        for (int i = 2; await db.ScalarAsync<bool>("select exists(select 1 from themes where slug = $1)", slug); i++) { slug = $"{baseSlug}-{i}"; }
        return slug;
    }
}
