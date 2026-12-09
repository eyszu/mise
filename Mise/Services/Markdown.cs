using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Mise;

/// <summary>A small, safe Markdown subset for blog posts and product text. Raw HTML in the input is always escaped.</summary>
public static partial class Markdown
{
    [GeneratedRegex(@"!\[([^\]]*)\]\(([^)\s]+)\)")]
    private static partial Regex Image();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex Bold();

    [GeneratedRegex(@"(?<![\*\w])\*(?!\s)(.+?)(?<!\s)\*(?!\*)")]
    private static partial Regex Italic();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex Code();

    private static bool SafeUrl(string url) =>
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith('/') && !url.StartsWith("//") || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);

    private static string Inline(string escaped)
    {
        string s = Code().Replace(escaped, "<code>$1</code>");
        s = Image().Replace(s, m => SafeUrl(WebUtility.HtmlDecode(m.Groups[2].Value)) ? $"<img src=\"{m.Groups[2].Value}\" alt=\"{m.Groups[1].Value}\" loading=\"lazy\">" : m.Value);
        s = Link().Replace(s, m => SafeUrl(WebUtility.HtmlDecode(m.Groups[2].Value)) ? $"<a href=\"{m.Groups[2].Value}\">{m.Groups[1].Value}</a>" : m.Groups[1].Value);
        s = Bold().Replace(s, "<strong>$1</strong>");
        return Italic().Replace(s, "<em>$1</em>");
    }

    public static string ToHtml(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return ""; }
        var sb = new StringBuilder();
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        var para = new List<string>();
        string? list = null;

        void FlushPara()
        {
            if (para.Count > 0) { sb.Append("<p>").Append(Inline(WebUtility.HtmlEncode(string.Join("\n", para)))).Append("</p>\n"); para.Clear(); }
        }

        void CloseList()
        {
            if (list != null) { sb.Append(list == "ul" ? "</ul>\n" : "</ol>\n"); list = null; }
        }

        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (line.Trim().Length == 0) { FlushPara(); CloseList(); continue; }
            Match h = Regex.Match(line, @"^(#{1,3})\s+(.*)$");
            Match ul = Regex.Match(line, @"^\s*[-*]\s+(.*)$");
            Match ol = Regex.Match(line, @"^\s*\d+[.)]\s+(.*)$");
            if (h.Success)
            {
                FlushPara(); CloseList();
                int level = h.Groups[1].Length + 1;
                sb.Append($"<h{level}>").Append(Inline(WebUtility.HtmlEncode(h.Groups[2].Value))).Append($"</h{level}>\n");
            }
            else if (line.Trim() is "---" or "***") { FlushPara(); CloseList(); sb.Append("<hr>\n"); }
            else if (line.StartsWith('>')) { FlushPara(); CloseList(); sb.Append("<blockquote>").Append(Inline(WebUtility.HtmlEncode(line.TrimStart('>', ' ')))).Append("</blockquote>\n"); }
            else if (ul.Success || ol.Success)
            {
                FlushPara();
                string kind = ul.Success ? "ul" : "ol";
                if (list != kind) { CloseList(); sb.Append(kind == "ul" ? "<ul>\n" : "<ol>\n"); list = kind; }
                sb.Append("<li>").Append(Inline(WebUtility.HtmlEncode((ul.Success ? ul : ol).Groups[1].Value))).Append("</li>\n");
            }
            else { CloseList(); para.Add(line); }
        }

        FlushPara();
        CloseList();
        return sb.ToString();
    }

    /// <summary>Plain text without markup, for meta descriptions and excerpts.</summary>
    public static string ToPlain(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) { return ""; }
        string t = Regex.Replace(text, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        t = Regex.Replace(t, @"(?m)^\s*(#{1,6}|>|[-*+])\s+", "");
        t = Regex.Replace(t, @"[*_`]+", "");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        if (t.Length <= max) { return t; }
        int cut = t.LastIndexOf(' ', max - 1);
        return t[..(cut > max / 2 ? cut : max - 1)].TrimEnd(',', '.', ' ') + "…";
    }
}
