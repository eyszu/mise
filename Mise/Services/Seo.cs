using System.Text.Json;

namespace Mise;

public sealed class Seo
{
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Canonical { get; set; } = "";
    public string Image { get; set; } = "";
    public string Type { get; set; } = "website";
    public bool NoIndex { get; set; }
    public string JsonLd { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The page title and description. A custom SEO value wins; otherwise a sensible default is built.</summary>
    public static Seo Build(StoreSettings s, string baseUrl, string path, string? customTitle, string? fallbackTitle, string? customDescription, string? fallbackDescription, string? image = null, string type = "website")
    {
        string title = !string.IsNullOrWhiteSpace(customTitle) ? customTitle! : string.IsNullOrWhiteSpace(fallbackTitle) ? (s.SeoTitle != "" ? s.SeoTitle : s.StoreName) : $"{fallbackTitle} – {s.StoreName}";
        string desc = !string.IsNullOrWhiteSpace(customDescription) ? customDescription! : !string.IsNullOrWhiteSpace(fallbackDescription) ? Markdown.ToPlain(fallbackDescription, 160) : (s.SeoDescription != "" ? s.SeoDescription : s.Tagline);
        string img = string.IsNullOrEmpty(image) ? "" : image!.StartsWith('/') ? baseUrl + image : image!;
        return new Seo { Title = title, Description = desc, Canonical = baseUrl + path, Image = img, Type = type, NoIndex = !s.RobotsIndex };
    }

    private static string Ser(Dictionary<string, object?> d) => JsonSerializer.Serialize(d.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value), Json);

    public static string ProductJsonLd(Product p, StoreSettings s, string baseUrl, IReadOnlyList<ProductImage>? images = null) => Ser(new Dictionary<string, object?>
    {
        ["@context"] = "https://schema.org",
        ["@type"] = "Product",
        ["name"] = p.Title,
        ["description"] = Markdown.ToPlain(p.Description, 300),
        ["image"] = images is { Count: > 0 } ? images.Select(i => i.Url.StartsWith('/') ? baseUrl + i.Url : i.Url).ToArray()
            : string.IsNullOrEmpty(p.ImageUrl) ? null : (p.ImageUrl.StartsWith('/') ? baseUrl + p.ImageUrl : p.ImageUrl),
        ["sku"] = p.Sku,
        ["offers"] = new Dictionary<string, object?>
        {
            ["@type"] = "Offer", ["price"] = (p.PriceCents / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), ["priceCurrency"] = s.Currency,
            ["availability"] = p.InStock ? "https://schema.org/InStock" : "https://schema.org/OutOfStock", ["url"] = baseUrl + p.Url,
        },
    });

    public static string ArticleJsonLd(BlogPost p, StoreSettings s, string baseUrl) => Ser(new Dictionary<string, object?>
    {
        ["@context"] = "https://schema.org", ["@type"] = "BlogPosting", ["headline"] = p.Title,
        ["datePublished"] = p.PublishedAt?.ToString("o"), ["dateModified"] = p.UpdatedAt.ToString("o"),
        ["author"] = string.IsNullOrEmpty(p.AuthorName) ? null : new Dictionary<string, object?> { ["@type"] = "Person", ["name"] = p.AuthorName },
        ["image"] = string.IsNullOrEmpty(p.ImageUrl) ? null : (p.ImageUrl.StartsWith('/') ? baseUrl + p.ImageUrl : p.ImageUrl),
        ["publisher"] = new Dictionary<string, object?> { ["@type"] = "Organization", ["name"] = s.StoreName },
    });

    /// <summary>The Google tag snippet (gtag.js). Returns "" when no valid tag ID is set. Optionally fires one GA4 event.</summary>
    public static string GtagSnippet(string tagId, string? eventName, object? eventParams)
    {
        if (tagId.Length == 0 || !SettingsStore.IsValidGtag(tagId)) { return ""; }
        string ev = eventName == null ? "" : $"gtag('event','{eventName}',{JsonSerializer.Serialize(eventParams, Json)});";
        return $"<!-- Google tag --><script async src=\"https://www.googletagmanager.com/gtag/js?id={tagId}\" data-mise-gtag></script>" +
               $"<script data-mise-gtag>window.dataLayer=window.dataLayer||[];function gtag(){{dataLayer.push(arguments);}}gtag('js',new Date());gtag('config','{tagId}');{ev}</script>";
    }
}
