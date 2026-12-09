using System.Globalization;
using System.Text.RegularExpressions;

namespace Mise;

public static partial class ThemeGen
{
    [GeneratedRegex(@"^#[0-9a-fA-F]{6}$")]
    private static partial Regex Hex6();

    [GeneratedRegex(@"^#[0-9a-fA-F]{3,8}$")]
    private static partial Regex Color();

    [GeneratedRegex(@"^[A-Za-z0-9 ,'""\-]{1,120}$")]
    private static partial Regex FontStack();

    public static readonly string[] Styles = ["classic", "modern", "bold"];

    public static (double H, double S, double L) ToHsl(string hex)
    {
        double r = int.Parse(hex[1..3], NumberStyles.HexNumber) / 255.0, g = int.Parse(hex[3..5], NumberStyles.HexNumber) / 255.0, b = int.Parse(hex[5..7], NumberStyles.HexNumber) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, h = 0, s = 0;
        if (max != min)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h *= 60;
        }

        return (h, s, l);
    }

    public static string FromHsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        (double r, double g, double b) = h switch { < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x), < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x) };
        return $"#{(int)Math.Round((r + m) * 255):x2}{(int)Math.Round((g + m) * 255):x2}{(int)Math.Round((b + m) * 255):x2}";
    }

    public static double Luminance(string hex)
    {
        double Lin(string part) { double v = int.Parse(part, NumberStyles.HexNumber) / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(hex[1..3]) + 0.7152 * Lin(hex[3..5]) + 0.0722 * Lin(hex[5..7]);
    }

    /// <summary>The text colour (white or near-black) with the better contrast on this background.</summary>
    public static string TextOn(string hex) => Luminance(hex) > 0.4 ? "#111111" : "#ffffff";

    public static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Builds a complete, readable theme from one brand colour, a light/dark mode and a style.</summary>
    public static ThemeConfig FromBrand(string brandHex, string mode, string style)
    {
        if (!Hex6().IsMatch(brandHex)) { brandHex = "#1f5f5b"; }
        (double h, double s, _) = ToHsl(brandHex);
        bool dark = mode == "dark";
        string accent = brandHex;
        if (Contrast(accent, dark ? "#111111" : "#ffffff") < 3)
        {
            // too close to the background: nudge the lightness until it can be seen
            (double ah, double asat, double al) = ToHsl(accent);
            for (int i = 0; i < 20 && Contrast(accent, dark ? "#111111" : "#ffffff") < 3; i++) { al += dark ? 0.04 : -0.04; accent = FromHsl(ah, asat, al); }
        }

        var cfg = new ThemeConfig
        {
            Accent = accent,
            AccentText = TextOn(accent),
            Bg = dark ? FromHsl(h, Math.Min(s, 0.25), 0.07) : FromHsl(h, Math.Min(s, 0.35), 0.975),
            Surface = dark ? FromHsl(h, Math.Min(s, 0.25), 0.11) : "#ffffff",
            Fg = dark ? FromHsl(h, 0.15, 0.93) : FromHsl(h, Math.Min(s, 0.3), 0.1),
            Muted = dark ? FromHsl(h, 0.1, 0.65) : FromHsl(h, 0.08, 0.4),
            Border = dark ? FromHsl(h, Math.Min(s, 0.2), 0.2) : FromHsl(h, Math.Min(s, 0.2), 0.88),
        };
        switch (style)
        {
            case "modern": cfg.Font = "system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif"; cfg.HeadingFont = cfg.Font; cfg.Radius = 12; cfg.GridColumns = 4; cfg.Header = "centered"; cfg.CardStyle = "shadow"; break;
            case "bold": cfg.Font = "'Trebuchet MS', 'Helvetica Neue', Arial, sans-serif"; cfg.HeadingFont = "Impact, 'Arial Black', sans-serif"; cfg.Radius = 0; cfg.GridColumns = 3; cfg.Header = "left"; cfg.CardStyle = "bordered"; break;
            default: cfg.Font = "Georgia, 'Times New Roman', serif"; cfg.HeadingFont = cfg.Font; cfg.Radius = 6; cfg.GridColumns = 3; cfg.Header = "left"; cfg.CardStyle = "plain"; break;
        }

        return cfg;
    }

    /// <summary>Returns the problems with a config (empty when fine). Values go into CSS, so they are checked strictly.</summary>
    public static List<string> Validate(ThemeConfig c)
    {
        var errors = new List<string>();
        void C(string name, string v) { if (!Color().IsMatch(v)) { errors.Add($"{name} must be a colour like #1f5f5b."); } }
        C("Background", c.Bg); C("Surface", c.Surface); C("Text", c.Fg); C("Muted text", c.Muted); C("Border", c.Border); C("Accent", c.Accent); C("Accent text", c.AccentText);
        if (!FontStack().IsMatch(c.Font)) { errors.Add("Body font may only contain letters, digits, spaces, commas, quotes and dashes."); }
        if (!FontStack().IsMatch(c.HeadingFont)) { errors.Add("Heading font may only contain letters, digits, spaces, commas, quotes and dashes."); }
        if (c.Radius is < 0 or > 40) { errors.Add("Corner radius must be between 0 and 40."); }
        if (c.GridColumns is < 1 or > 6) { errors.Add("Product columns must be between 1 and 6."); }
        if (c.Header is not ("left" or "centered")) { errors.Add("Header must be left or centered."); }
        if (c.CardStyle is not ("plain" or "bordered" or "shadow")) { errors.Add("Card style must be plain, bordered or shadow."); }
        if (c.HeroText.Length > 200) { errors.Add("Hero text must be at most 200 characters."); }
        return errors;
    }

    public static readonly ThemeConfig Classic = FromBrand("#1f5f5b", "light", "classic");

    public static readonly ThemeConfig Modern = FromBrand("#7c5cff", "dark", "modern");

    public static readonly ThemeConfig Bold = new()
    {
        Bg = "#ffe14d", Surface = "#ffffff", Fg = "#111111", Muted = "#444444", Border = "#111111", Accent = "#ff3d6e", AccentText = "#ffffff",
        Font = "'Trebuchet MS', 'Helvetica Neue', Arial, sans-serif", HeadingFont = "Impact, 'Arial Black', sans-serif", Radius = 0, GridColumns = 3, Header = "left", CardStyle = "bordered",
    };
}
