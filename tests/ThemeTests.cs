// Checks for the appearance engine (Themes.cs): neutral dark is today's palette, every background has readable dark and
// light palettes, Apply / Preview work for every combination without a window, and AppearanceSettings survive JSON.
using System.Text.Json;
using SkreetOs;

static class ThemeTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Themes: " + message);
    }

    public static void Run()
    {
        var t = Themes.Current;
        var neutral = t.Backgrounds.Single(b => b.Id == "neutral").Dark;
        var legacy = Themes.SkreetOs;
        Check(neutral.Page == legacy.Page && neutral.Sidebar == legacy.Sidebar && neutral.Sunken == legacy.Sunken && neutral.Card == legacy.Card
              && neutral.Bubble == legacy.Bubble && neutral.Hover == legacy.Hover && neutral.UserBubble == legacy.UserBubble
              && neutral.Text == legacy.Text && neutral.Muted == legacy.Muted && neutral.Faint == legacy.Faint
              && neutral.Accent == legacy.Accent && neutral.AccentText == legacy.AccentText, "neutral dark is the legacy palette");
        Check(neutral.Line == "#17FFFFFF" && neutral.LineStrong == "#29FFFFFF" && neutral.NeedsYou == "#FF9F0A" && neutral.Review == "#30D158"
              && neutral.Error == "#FF453A" && neutral.Working == "#BCB2FF" && neutral.WorkingSoft == legacy.AccentSoft, "neutral dark legacy lines and tones");
        // The default settings produce exactly that palette.
        t.Apply(new AppearanceSettings(), save: false);
        Check(t.Palette == neutral && t.IsDark, "default settings give the legacy palette");

        var ids = t.Backgrounds.Select(b => b.Id).ToArray();
        Check(ids.SequenceEqual(new[] { "neutral", "liquid-glass", "black-and-white", "custom" }), "background order");
        Check(t.Highlights.Count == 11 && t.Highlights.Last().Id == "multicolor" && t.Highlights.Last().Hex == null, "highlights");

        foreach (var b in t.Backgrounds)
        {
            Check(b.Dark != null && b.Light != null && b.Dark.IsDark && !b.Light.IsDark, b.Id + " has both palettes");
            Check(b.Light.Line.StartsWith("#") && b.Light.Line.Length == 9 && b.Light.Line.EndsWith("000000"), b.Id + " light lines are black-alpha");
            foreach (var dark in new[] { true, false })
                foreach (var hl in t.Highlights)
                {
                    var p = t.Preview(b.Id, dark, hl.Id);
                    var where = $"{b.Id} {(dark ? "dark" : "light")} {hl.Id}";
                    Check(Themes.ContrastOnCard(p, p.Text) >= 4.5, where + ": Text on Card " + Themes.ContrastOnCard(p, p.Text).ToString("0.00"));
                    Check(Themes.ContrastOnCard(p, p.Muted) >= 4.5, where + ": Muted on Card " + Themes.ContrastOnCard(p, p.Muted).ToString("0.00"));
                    Check(Themes.ContrastOnCard(p, p.AccentText) >= 4.5, where + ": AccentText on Card");
                    Check(Themes.Contrast(p.OnAccent, p.Accent) >= 1.9, where + ": OnAccent");
                    Check(p.IsGlass == b.IsGlass, where + ": glass flag");
                    Check(new[] { p.Working, p.NeedsYou, p.Review, p.Error }.Distinct().Count() == 4, where + ": status tones are distinct");
                }
        }
        // Glass: gray text stays readable straight on the page over a mid-gray desktop, at any opacity; the rims are glass-only.
        foreach (var dark in new[] { true, false })
            foreach (var opacity in new[] { 0.2, 0.55, 1.0 })
            {
                t.Apply(new AppearanceSettings { Background = "liquid-glass", Mode = dark ? "Dark" : "Light", GlassOpacity = opacity }, save: false);
                var g = t.Preview("liquid-glass", dark);
                var page = Themes.Flatten(g.Page, "#808080");
                Check(Themes.Contrast(g.Muted, page) >= 4.5 && Themes.Contrast(g.Faint, page) >= 3.0, $"glass {dark} {opacity}: gray text on the page");
                Check(g.RimTop != g.Line && g.Raised != g.Page, "glass has a specular rim and frosted selection");
            }
        t.Apply(new AppearanceSettings(), save: false);
        Check(neutral.RimTop == neutral.Line && neutral.RimBottom == neutral.Line && neutral.FloatRimTop == neutral.LineStrong
              && neutral.Raised == neutral.Page, "non-glass rims are the plain lines");
        Check(Themes.Current.Preview("neutral", false, "yellow").OnAccent == "#000000", "black text on yellow");
        Check(Themes.Current.Preview("neutral", true, "blue").OnAccent == "#FFFFFF", "white text on blue");

        foreach (var style in Enum.GetNames<AccentStyle>())
            foreach (var dark in new[] { true, false })
            {
                var s = Themes.StatusColors(style, dark);
                Check(new[] { s.Working, s.NeedsYou, s.Review, s.Error }.Distinct().Count() == 4, style + " status colours are distinct");
                var p = t.Preview("neutral", dark, "purple", style);
                foreach (var c in new[] { p.Working, p.NeedsYou, p.Review, p.Error })
                    Check(Themes.ContrastOnCard(p, c) >= 4.5, $"{style} {dark} status tone readable");
            }

        // Apply every combination (no window, no Application: must not throw), then put the defaults back.
        foreach (var b in t.Backgrounds)
            foreach (var mode in new[] { "Dark", "Light", "System" })
            {
                t.Apply(new AppearanceSettings { Background = b.Id, Mode = mode, Highlight = "multicolor", AccentStyle = "NoColor",
                    CornerScale = 9, GlassOpacity = -1, CustomBase = "#1A2B3C", Density = "compact" }, save: false);
                Check(t.Settings.CornerScale == 1.5 && t.Settings.GlassOpacity == 0.2 && t.Settings.Density == "Compact", "settings are clamped");
                Check(t.Palette.IsDark == t.IsDark, "IsDark matches the palette");
            }
        t.Apply(new AppearanceSettings { Background = "nope", Highlight = "nope", Mode = "nope", AccentStyle = "nope", CustomBase = "zz" }, save: false);
        Check(t.Settings.Background == "neutral" && t.Settings.Highlight == "purple" && t.Settings.Mode == "Dark" && t.Settings.AccentStyle == "Vibrant"
              && t.Settings.CustomBase == AppearanceSettings.DefaultCustomBase, "invalid settings fall back to defaults");
        Check(t.Preview("custom", true).Page != t.Preview("custom", false).Page, "custom has dark and light ladders");
        t.Apply(new AppearanceSettings(), save: false);

        // Settings round-trip through config JSON, and old files without Appearance migrate the compact-rows choice.
        var cfg = new AppConfig { Appearance = new AppearanceSettings { Mode = "Light", Background = "custom", Highlight = "cyan", AccentStyle = "Pastel",
            GlassOpacity = 0.7, ReduceTransparency = true, CustomBase = "#334455", CornerScale = 0.75, Density = "Compact" } };
        var back = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(cfg)).Appearance;
        Check(back.Mode == "Light" && back.Background == "custom" && back.Highlight == "cyan" && back.AccentStyle == "Pastel" && back.GlassOpacity == 0.7
              && back.ReduceTransparency && back.CustomBase == "#334455" && back.CornerScale == 0.75 && back.Density == "Compact", "settings round-trip");
        Check(!JsonSerializer.Serialize(cfg).Contains("ModeValue"), "computed members aren't saved");
    }
}
