using System.Text.RegularExpressions;
using Enigma;

namespace Mise;

/// <summary>Visitor cookie, first-touch traffic source and page-view recording for storefront pages.</summary>
public static partial class Tracking
{
    private static readonly string[] Search = ["google", "bing", "duckduckgo", "yahoo", "baidu", "ecosia", "yandex", "brave"];
    private static readonly string[] Social = ["facebook", "instagram", "twitter", "t.co", "x.com", "linkedin", "pinterest", "reddit", "tiktok", "youtube"];

    [GeneratedRegex("bot|crawl|spider|slurp|preview|monitor|curl|wget|headless", RegexOptions.IgnoreCase)]
    private static partial Regex Bots();

    private static bool IsPage(string path) =>
        !(path.StartsWith("/admin", StringComparison.Ordinal) || path.StartsWith("/assets", StringComparison.Ordinal) || path.StartsWith("/uploads", StringComparison.Ordinal) ||
          path is "/health" or "/robots.txt" or "/sitemap.xml" || path.StartsWith("/api/", StringComparison.Ordinal));

    public static (string Source, string Medium, string Host) Classify(string? utmSource, string? utmMedium, string? referrer, string? ownHost)
    {
        string host = "";
        if (Uri.TryCreate(referrer, UriKind.Absolute, out Uri? u)) { host = u.Host.ToLowerInvariant(); }
        if (host != "" && ownHost != null && host == ownHost.Split(':')[0].ToLowerInvariant()) { host = ""; }
        if (!string.IsNullOrWhiteSpace(utmSource)) { return (Clean(utmSource), string.IsNullOrWhiteSpace(utmMedium) ? "campaign" : Clean(utmMedium), host); }
        if (host == "") { return ("direct", "none", ""); }
        foreach (string s in Search) { if (host.Contains(s)) { return (s, "organic", host); } }
        foreach (string s in Social) { if (host.Contains(s)) { return (s == "t.co" || s == "x.com" ? "twitter" : s, "social", host); } }
        return (host.StartsWith("www.") ? host[4..] : host, "referral", host);
    }

    private static string Clean(string s)
    {
        string v = new([.. s.Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')]);
        return v.Length == 0 ? "unknown" : v.Length > 40 ? v[..40] : v;
    }

    public static Middleware Middleware(Shop shop) => async (req, res, next) =>
    {
        bool page = req.Verb == Method.Get && IsPage(req.Path) && !Bots().IsMatch(req.Header("User-Agent") ?? "bot");
        string vid = "";
        string source = "direct";
        if (page)
        {
            vid = req.Cookie(Shop.VisitorCookie) ?? "";
            if (vid.Length is < 8 or > 40) { vid = Tokens.New()[..16]; res.Cookie(Shop.VisitorCookie, vid, shop.Cookie(TimeSpan.FromDays(365))); }
            var (src, med, host) = Classify(req.Query("utm_source") ?? req.Query("ref"), req.Query("utm_medium"), req.Header("Referer"), req.Host);
            string[] old = (req.Cookie(Shop.SourceCookie) ?? "").Split('|');
            if (old.Length == 3 && src == "direct") { src = old[0]; med = old[1]; host = old[2]; }
            else if (src != "direct" || old.Length != 3) { res.Cookie(Shop.SourceCookie, $"{src}|{med}|{host}", shop.Cookie(TimeSpan.FromDays(30))); }
            source = src;
            req.Set("source", src);
            req.Set("source_host", host);
            if (page) { req.Set("medium", med); }
        }

        await next();
        if (page && res.StatusCode == 200)
        {
            shop.PageViews.Add(new PageView(vid, req.Path.Length > 200 ? req.Path[..200] : req.Path, req.Get<string>("source_host") ?? "", source, req.Get<string>("medium") ?? ""));
        }
    };
}
