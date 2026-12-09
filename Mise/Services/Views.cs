using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Blink;

namespace Mise;

/// <summary>The Blink engines: one for the admin portal (templates on disk) and one per storefront theme (templates in the database).</summary>
public sealed partial class Views
{
    private readonly ConcurrentDictionary<long, (DateTimeOffset Version, BlinkEngine Engine)> _themes = new();
    private readonly SettingsStore _settings;
    private readonly bool _dev;

    public Views(string adminDirectory, SettingsStore settings, bool development)
    {
        _settings = settings;
        _dev = development;
        Admin = new BlinkEngine(adminDirectory, new BlinkOptions { AutoReload = development, StrictUndefined = development });
        Register(Admin);
    }

    public BlinkEngine Admin { get; }

    [GeneratedRegex(@"^(layout|home|collection|product|cart|checkout|order|blog|post|404|message)\.html$|^(snippets|assets)/[a-z0-9_\-]+\.(html|css|js)$")]
    private static partial Regex AllowedFile();

    [GeneratedRegex("""\{%-?\s*(?:include|extends|import|from)\s+["']([^"']+)["']""")]
    private static partial Regex Refs();

    public static bool IsAllowedFileName(string name) => name.Length <= 80 && AllowedFile().IsMatch(name);

    public static readonly string[] RequiredFiles = ["layout.html", "home.html", "collection.html", "product.html", "cart.html", "checkout.html", "order.html", "blog.html", "post.html", "404.html", "message.html", "assets/theme.css"];

    /// <summary>Adds the filters every Mise template can use.</summary>
    private void Register(BlinkEngine e)
    {
        e.AddFilter("money", v => v is null or Undefined ? "" : Rt.TryNumber(v, out object n) ? Money.Format(Convert.ToInt64(Rt.ToDouble(n)), _settings.Current.CurrencySymbol) : Rt.ToStr(v));
        e.AddFilter("cents", v => Rt.TryNumber(v, out object n) ? (Rt.ToDouble(n) / 100).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "");
        e.AddFilter("markdown", v => BlinkEngine.Safe(Markdown.ToHtml(Rt.ToStr(v))));
        e.AddFilter("plain", (v, a) => Markdown.ToPlain(Rt.ToStr(v), (int)a.Int(0, "length", 160)));
        e.AddFilter("ago", v => v is DateTimeOffset d ? Ago(d) : v is DateTime dt ? Ago(new DateTimeOffset(dt)) : "");
        e.AddFilter("slug", v => Slugs.From(Rt.ToStr(v)));
        e.AddGlobal("year", DateTime.UtcNow.Year);
    }

    private static string Ago(DateTimeOffset d)
    {
        TimeSpan t = DateTimeOffset.UtcNow - d;
        if (t.TotalSeconds < 60) { return "just now"; }
        if (t.TotalMinutes < 60) { return $"{(int)t.TotalMinutes} min ago"; }
        if (t.TotalHours < 24) { return $"{(int)t.TotalHours} h ago"; }
        if (t.TotalDays < 30) { return $"{(int)t.TotalDays} d ago"; }
        return d.ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }

    private BlinkEngine Build(Dictionary<string, string> files)
    {
        var e = new BlinkEngine(new DictionaryLoader(files), new BlinkOptions { StrictUndefined = false });
        Register(e);
        return e;
    }

    public BlinkEngine ForTheme(ThemeRow theme)
    {
        if (_themes.TryGetValue(theme.Id, out var hit) && hit.Version == theme.UpdatedAt) { return hit.Engine; }
        BlinkEngine engine = Build(theme.Files);
        _themes[theme.Id] = (theme.UpdatedAt, engine);
        return engine;
    }

    /// <summary>Compiles every template of a theme and returns the problems found (empty when the theme is fine).</summary>
    public List<string> Check(Dictionary<string, string> files)
    {
        var problems = new List<string>();
        foreach (string req in RequiredFiles)
        {
            if (!files.ContainsKey(req)) { problems.Add($"Missing required file: {req}"); }
        }

        BlinkEngine engine = Build(files);
        foreach ((string name, string text) in files)
        {
            if (!IsAllowedFileName(name)) { problems.Add($"File name not allowed: {name} (use lowercase letters, digits, - and _, in the root, snippets/ or assets/)."); continue; }
            if (text.Length > 200_000) { problems.Add($"{name} is too large (200 KB maximum)."); continue; }
            if (!name.EndsWith(".html") && !name.EndsWith(".css")) { continue; }
            try { engine.Compile(text, name); }
            catch (BlinkException ex) { problems.Add(ex.Message); }
            foreach (Match m in Refs().Matches(text))
            {
                string target = m.Groups[1].Value;
                if (!files.ContainsKey(target)) { problems.Add($"{name} refers to \"{target}\", which is not in the theme."); }
            }
        }

        return problems;
    }
}
