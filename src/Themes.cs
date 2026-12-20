using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;

namespace SkreetOs;

public enum AppearanceMode { System, Light, Dark }

// The colours of the agent status tones (Working, NeedsYou, Review, Error). Not the highlight colour.
public enum AccentStyle { Muted, Pastel, NoColor, Vibrant }

// One full set of app colours. App.xaml binds its brushes to Themes.Current.Palette.X, so a new palette restyles live.
// Colours are "#RRGGBB" or "#AARRGGBB" (glass surfaces carry alpha).
public sealed record ThemePalette(string Name, string Page, string Sidebar, string Sunken,
    string Card, string Bubble, string Hover, string UserBubble, string Text, string Muted,
    string Faint, string Accent, string AccentText)
{
    public string Line { get; init; } = "#17FFFFFF";        // border
    public string LineStrong { get; init; } = "#29FFFFFF";  // strong border
    public string Working { get; init; } = "#BCB2FF";       // status tones (AccentStyle)
    public string NeedsYou { get; init; } = "#FF9F0A";
    public string Review { get; init; } = "#30D158";
    public string Error { get; init; } = "#FF453A";
    public string Good { get; init; } = "#30D158";          // semantic colours: always coloured, whatever the AccentStyle
    public string Warning { get; init; } = "#FF9F0A";
    public string Danger { get; init; } = "#FF453A";
    public string OnAccent { get; init; } = "#FFFFFF";      // text drawn on an Accent fill
    public string RowAlt { get; init; } = "#06FFFFFF";      // alternating table rows
    public string Overlay { get; init; }                    // popups and cards that float over content (near-opaque even in glass)
    public string PageSolid { get; init; }                  // drawers that cover the page (near-opaque even in glass)
    public string CardSolid { get; init; }                  // Card flattened to an opaque colour (terminal, tray menu, title bar)
    public bool IsDark { get; init; } = true;
    public bool IsGlass { get; init; }

    public string AccentSoft => "#2E" + Rgb(Accent);
    public string IdleSoft => "#24" + Rgb(Muted);
    public string WorkingSoft => "#2E" + Rgb(Working == AccentText ? Accent : Working);
    public string NeedsYouSoft => "#29" + Rgb(NeedsYou);
    public string ReviewSoft => "#29" + Rgb(Review);
    public string ErrorSoft => "#29" + Rgb(Error);
    public string WarningSoft => "#29" + Rgb(Warning);
    public string DangerSoft => "#29" + Rgb(Danger);

    // Edges of cards and panels (SurfaceLine) and of floating popups (FloatLine), top to bottom. Plain Line / LineStrong
    // except in glass, where they're a specular rim: bright along the top, faint down the sides, catching light at the bottom.
    public string RimTop => !IsGlass ? Line : IsDark ? "#6BFFFFFF" : "#F2FFFFFF";
    public string RimMid => !IsGlass ? Line : IsDark ? "#1CFFFFFF" : "#38FFFFFF";
    public string RimBottom => !IsGlass ? Line : IsDark ? "#2EFFFFFF" : "#21000000";
    public string FloatRimTop => !IsGlass ? LineStrong : IsDark ? "#8CFFFFFF" : "#FFFFFFFF";
    public string FloatRimMid => !IsGlass ? LineStrong : IsDark ? "#26FFFFFF" : "#4DFFFFFF";
    public string FloatRimBottom => !IsGlass ? LineStrong : IsDark ? "#38FFFFFF" : "#2E000000";
    // The selected segment of a segmented control: Page (a recessed look), or in glass a brighter frosted fill.
    public string Raised => !IsGlass ? Page : IsDark ? "#2EFFFFFF" : "#BFFFFFFF";

    static string Rgb(string hex) => hex.Length > 7 ? hex.Substring(3) : hex.Substring(1);
}

// A background choice in Appearance. Dark/Light hold its two palettes; their Accent fields are its default highlight.
public sealed record BackgroundTheme(string Id, string Name, ThemePalette Dark, ThemePalette Light, bool IsGlass);

// A highlight colour. Hex is the dark-mode colour (null for "multicolor" = each background's own default accent).
public sealed record HighlightColor(string Id, string Name, string Hex)
{
    public string LightHex { get; init; }   // the light-mode variant
}

public sealed class Themes : INotifyPropertyChanged
{
    // ---------------- catalog ----------------

    // Today's SkreetOs palette. "neutral" Dark is exactly this, so nothing changes for existing users.
    internal static readonly ThemePalette SkreetOs =
        new("SkreetOs", "#0E0E10", "#131316", "#111113", "#18181B", "#222226", "#2B2B30",
            "#2E2850", "#F4F4F5", "#A1A1AA", "#71717A", "#8B7CF6", "#BCB2FF");

    public static readonly IReadOnlyList<HighlightColor> HighlightList = new[]
    {
        new HighlightColor("blue", "Blue", "#0A84FF") { LightHex = "#007AFF" },
        new HighlightColor("indigo", "Indigo", "#5E5CE6") { LightHex = "#5856D6" },
        new HighlightColor("purple", "Purple", "#8B7CF6") { LightHex = "#7259F0" },
        new HighlightColor("pink", "Pink", "#FF375F") { LightHex = "#FF2D55" },
        new HighlightColor("red", "Red", "#FF453A") { LightHex = "#FF3B30" },
        new HighlightColor("orange", "Orange", "#FF9F0A") { LightHex = "#FF9500" },
        new HighlightColor("yellow", "Yellow", "#FFD60A") { LightHex = "#FFCC00" },
        new HighlightColor("green", "Green", "#30D158") { LightHex = "#34C759" },
        new HighlightColor("cyan", "Cyan", "#64D2FF") { LightHex = "#32ADE6" },
        new HighlightColor("graphite", "Graphite", "#8E8E93") { LightHex = "#8E8E93" },
        new HighlightColor("multicolor", "Multicolor", null),
    };

    public const string CustomHighlightId = "custom";   // AppearanceSettings.CustomHighlight instead of one from the list

    // Built on first use, so the tables below are initialised first.
    static IReadOnlyList<BackgroundTheme> backgrounds;
    public static IReadOnlyList<BackgroundTheme> BackgroundList => backgrounds ??= BuildBackgrounds();

    public IReadOnlyList<BackgroundTheme> Backgrounds => BackgroundList;
    public IReadOnlyList<HighlightColor> Highlights => HighlightList;

    static HighlightColor HighlightById(string id) => HighlightList.FirstOrDefault(h => h.Id == id);
    static BackgroundTheme BackgroundById(string id) => BackgroundList.FirstOrDefault(b => b.Id == id);

    // Hue, surface saturation (dark, light), surface lightness lift (dark, light) and default highlight per background.
    sealed record Tint(string Id, string Name, double Hue, double SatDark, double SatLight, double LiftDark, double LiftLight, string Accent);

    static readonly Tint[] Tints =
    {
        new("neutral", "Neutral", 240, 0.06, 0.05, 0, 0, "purple"),
    };

    static IReadOnlyList<BackgroundTheme> BuildBackgrounds()
    {
        BackgroundTheme FromTint(Tint t)
        {
            var dark = t.Id == "neutral" ? Finish(SkreetOs, true) : Ladder(t, true);
            return new BackgroundTheme(t.Id, t.Name, dark, Ladder(t, false), false);
        }
        var tints = Tints.ToDictionary(t => t.Id);
        var neutral = FromTint(tints["neutral"]);
        var list = new List<BackgroundTheme> { neutral };
        list.Add(new BackgroundTheme("liquid-glass", "Liquid Glass",
            Glassify(neutral.Dark, true, 0.55, "blue"), Glassify(neutral.Light, false, 0.55, "blue"), true));
        list.Add(new BackgroundTheme("black-and-white", "Black & White", BlackAndWhite(true), BlackAndWhite(false), false));
        list.Add(new BackgroundTheme("custom", "Custom", Custom(AppearanceSettings.DefaultCustomBase, true),
            Custom(AppearanceSettings.DefaultCustomBase, false), false));
        return list;
    }

    // Dark: near-black ladder (Page darkest, Hover lightest). Light: Apple-style off-white page with white cards.
    static ThemePalette Ladder(Tint t, bool dark) => LadderFrom(t.Name, t.Hue, dark ? t.SatDark : t.SatLight, dark,
        dark ? t.LiftDark : t.LiftLight, t.Accent, pageL: null);

    static ThemePalette LadderFrom(string name, double h, double s, bool dark, double lift, string accentId, double? pageL)
    {
        string S(double l, double sat) => Hsl(h, sat, Math.Clamp(l, 0, 100) / 100);
        double ts = s * (dark ? 0.4 : 0.5);
        ThemePalette p;
        if (dark)
        {
            double o = pageL.HasValue ? pageL.Value - 5.9 : lift;
            p = new ThemePalette(name, S(5.9 + o, s), S(8.2 + o, s), S(7.0 + o, s), S(10.0 + o, s), S(14.0 + o, s), S(18.0 + o, s),
                null, S(96, ts), S(66, ts), S(47, ts), null, null);
        }
        else
        {
            double o = pageL.HasValue ? 96.5 - pageL.Value : lift;
            p = new ThemePalette(name, S(96.5 - o, s), S(94.0 - o, s), S(93.0 - o, s), S(99.4 - o * 0.5, s * 0.6), S(95.5 - o, s), S(91.5 - o, s),
                null, S(11, ts), S(38, ts), S(54, ts), null, null);
        }
        var hl = HighlightById(accentId) ?? HighlightById("purple");
        return Finish(WithAccent(p with { IsDark = dark }, dark ? hl.Hex : hl.LightHex), dark);
    }

    // Common derived fields: lines, semantic colours, solid variants, readable text. Keeps colours that already pass.
    static ThemePalette Finish(ThemePalette p, bool dark)
    {
        p = p with { IsDark = dark };
        if (!p.IsGlass)
            p = p with
            {
                Line = dark ? "#17FFFFFF" : "#1A000000",
                LineStrong = dark ? "#29FFFFFF" : "#2E000000",
                RowAlt = dark ? "#06FFFFFF" : "#05000000",
            };
        var card = SolidCard(p);
        p = p with
        {
            CardSolid = card,
            Overlay = p.Overlay ?? p.Card,
            PageSolid = p.PageSolid ?? p.Page,
            Text = EnsureContrast(p.Text, card, 7.0, dark),
            Muted = EnsureContrast(p.Muted, card, 4.6, dark),
            Faint = EnsureContrast(p.Faint, card, 3.0, dark),
        };
        if (p.Accent != null && (p.AccentText == null || p.UserBubble == null)) p = WithAccent(p, p.Accent);
        return WithStatus(p, "Vibrant");
    }

    static ThemePalette BlackAndWhite(bool dark)
    {
        var p = dark
            ? new ThemePalette("Black & White", "#000000", "#000000", "#000000", "#000000", "#141414", "#262626",
                "#2A2A2A", "#FFFFFF", "#C7C7C7", "#9A9A9A", "#FFFFFF", "#FFFFFF")
            : new ThemePalette("Black & White", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#F0F0F0", "#E0E0E0",
                "#E6E6E6", "#000000", "#3D3D3D", "#6B6B6B", "#000000", "#000000");
        p = Finish(p with { OnAccent = dark ? "#000000" : "#FFFFFF" }, dark);
        return p with
        {
            Line = dark ? "#4DFFFFFF" : "#40000000",
            LineStrong = dark ? "#80FFFFFF" : "#73000000",
            RowAlt = dark ? "#0DFFFFFF" : "#08000000",
        };
    }

    // The Custom background: the whole ladder from one colour. Its hue and (capped) saturation tint every surface; a dark
    // base in dark mode (or a light one in light mode) becomes the page itself, with lighter/darker steps from it.
    internal static ThemePalette Custom(string baseHex, bool dark)
    {
        if (!TryParse(baseHex, out var c)) TryParse(AppearanceSettings.DefaultCustomBase, out c);
        ToHsl(c.R, c.G, c.B, out double h, out double s, out double l);
        s = Math.Min(s, dark ? 0.45 : 0.40);
        double? pageL = null;
        if (dark && l < 0.30) pageL = Math.Max(l * 100, 2.0);
        if (!dark && l > 0.80) pageL = Math.Min(l * 100, 99.0);
        return LadderFrom("Custom", h, s, dark, 0, "purple", pageL);
    }

    // Liquid Glass: neutral tint with alpha. Page is the most transparent layer; cards and bubbles stack on it a bit
    // more opaque so depth reads like layered glass. Lines are bright specular edges; text is pure white / black.
    static ThemePalette Glassify(ThemePalette neutral, bool dark, double opacity, string accentId)
    {
        double o = Math.Clamp(opacity, 0.2, 1.0);
        string A(string hex, double a) => WithAlpha(hex, Math.Clamp(a, 0, 1));
        var page = dark ? "#0E0E10" : "#F5F5F7";
        var side = dark ? "#131316" : "#EFEFF2";
        var sunk = dark ? "#0B0B0D" : "#E9E9EC";
        var card = dark ? "#1C1C20" : "#FFFFFF";
        var bubble = dark ? "#2A2A2F" : "#FFFFFF";
        var p = neutral with
        {
            Name = "Liquid Glass",
            Page = A(page, Math.Max(Math.Pow(o, 1.6), 0.12)),   // never fully clear: white text keeps AA over mid-gray
            Sidebar = A(side, Math.Pow(o, 1.2)),
            Sunken = A(sunk, Math.Pow(o, 1.4)),
            Card = A(card, Math.Pow(o, 0.75)),
            Bubble = A(bubble, Math.Pow(o, dark ? 0.9 : 1.1)),
            Hover = dark ? "#1FFFFFFF" : "#14000000",
            Text = dark ? "#FFFFFF" : "#000000",
            Muted = dark ? "#C7C7CC" : "#3C3C43",
            Faint = dark ? "#98989F" : "#6E6E73",
            Line = dark ? "#3DFFFFFF" : "#1F000000",
            LineStrong = dark ? "#4DFFFFFF" : "#33000000",
            RowAlt = dark ? "#0AFFFFFF" : "#08000000",
            Overlay = A(dark ? "#1C1C20" : "#FBFBFD", Math.Max(0.86, o)),
            PageSolid = A(page, Math.Max(0.94, o)),
            IsGlass = true,
            IsDark = dark,
            Accent = null, AccentText = null, UserBubble = null, CardSolid = null,
        };
        var hl = HighlightById(accentId) ?? HighlightById("blue");
        p = Finish(WithAccent(p with { IsDark = dark }, dark ? hl.Hex : hl.LightHex), dark);
        // Gray text also sits straight on the page, the thinnest layer. Keep it readable over a busy mid-gray desktop
        // (the worst case behind the glass), moving it toward white (dark) or black (light) only as far as needed.
        var worst = Flatten(p.Page, GlassBackdropWorst);
        string Readable(string c, double ratio)
        {
            for (double t = 0; t <= 1.0001; t += 0.05)
            {
                var m = Mix(Opaque(c), dark ? "#FFFFFF" : "#000000", t);
                if (Contrast(m, worst) >= ratio) return m;
            }
            return dark ? "#FFFFFF" : "#000000";
        }
        return p with { Muted = Readable(p.Muted, 4.5), Faint = Readable(p.Faint, 3.0) };
    }

    // Accent, AccentText (readable on the card), UserBubble (accent over the card) and OnAccent for a highlight colour.
    static ThemePalette WithAccent(ThemePalette p, string accent)
    {
        bool dark = p.IsDark;
        var card = SolidCard(p);
        string text;
        if (dark)
        {
            text = Mix(accent, "#FFFFFF", 0.4);
            for (double t = 0.45; Contrast(text, card) < 4.5 && t <= 1.0; t += 0.05) text = Mix(accent, "#FFFFFF", t);
        }
        else
        {
            text = accent;
            for (double t = 0.05; Contrast(text, card) < 4.5 && t <= 1.0; t += 0.05) text = Mix(accent, "#000000", t);
        }
        Parse(p.Card, out _, out _, out _, out byte cardAlpha);
        var bubble = WithAlpha(Mix(Opaque(p.Card), accent, dark ? 0.2 : 0.14), cardAlpha / 255.0);
        bool whiteOk = Contrast("#FFFFFF", accent) >= 3.0;
        return p with { Accent = accent, AccentText = text, UserBubble = bubble, OnAccent = whiteOk ? "#FFFFFF" : "#000000" };
    }

    // ---------------- status colours ----------------

    static readonly (string N, string R, string E) VibrantDark = ("#FF9F0A", "#30D158", "#FF453A");
    static readonly (string N, string R, string E) VibrantLight = ("#FF9500", "#34C759", "#FF3B30");

    // The status tone colours for a style. Working follows the highlight; here it is the default (purple) one.
    public static (string Working, string NeedsYou, string Review, string Error) StatusColors(string accentStyle, bool dark)
        => StatusColors(accentStyle, dark, dark ? "#BCB2FF" : "#5B3FE0");

    // Same, with Working derived from a given accent colour (the palette's AccentText).
    public static (string Working, string NeedsYou, string Review, string Error) StatusColors(string accentStyle, bool dark, string accentText)
    {
        var v = dark ? VibrantDark : VibrantLight;
        switch (NormalizeStyle(accentStyle))
        {
            case "NoColor":
                return dark ? ("#8E8E93", "#D1D1D6", "#AEAEB2", "#FFFFFF") : ("#6E6E73", "#3A3A3C", "#545458", "#000000");
            case "Muted":
                return (Desaturate(accentText, 0.35, 0), Desaturate(v.N, 0.35, dark ? 0.05 : 0), Desaturate(v.R, 0.35, dark ? 0.05 : 0),
                    Desaturate(v.E, 0.35, dark ? 0.05 : 0));
            case "Pastel":
                return (Desaturate(accentText, 0.75, dark ? 0.1 : 0), Desaturate(v.N, 0.75, dark ? 0.16 : 0.0),
                    Desaturate(v.R, 0.75, dark ? 0.16 : 0.0), Desaturate(v.E, 0.75, dark ? 0.16 : 0.0));
            default:
                return (accentText, v.N, v.R, v.E);
        }
    }

    // Status tones readable on the card (light mode darkens Apple's light colours until they pass AA).
    static ThemePalette WithStatus(ThemePalette p, string style)
    {
        var card = p.CardSolid ?? SolidCard(p);
        bool dark = p.IsDark;
        var v = dark ? VibrantDark : VibrantLight;
        // Working follows the highlight, unless that would read as another status (green ≈ Review, orange/yellow ≈
        // NeedsYou, red/pink ≈ Error): then the SkreetOs purple.
        var working = p.AccentText ?? p.Muted;
        if (SameHue(working, v.N) || SameHue(working, v.R) || SameHue(working, v.E))
        {
            working = EnsureContrast(dark ? "#BCB2FF" : HighlightById("purple").LightHex, card, 4.5, dark);
        }
        var (w, n, r, e) = StatusColors(style, dark, working);
        string Fix(string c) => EnsureContrast(c, card, 4.5, dark);
        return p with
        {
            Working = w == p.AccentText ? w : Fix(w), NeedsYou = Fix(n), Review = Fix(r), Error = Fix(e),
            Good = Fix(v.R), Warning = Fix(v.N), Danger = Fix(v.E),
        };
    }

    // Two clearly coloured colours within 30° of hue: they'd be mistaken for each other as status tones.
    static bool SameHue(string a, string b)
    {
        Parse(a, out byte ar, out byte ag, out byte ab, out _);
        Parse(b, out byte br, out byte bg, out byte bb, out _);
        ToHsl(ar, ag, ab, out double ha, out double sa, out double la);
        ToHsl(br, bg, bb, out double hb, out double sb, out double lb);
        if (sa < 0.25 || sb < 0.25 || la > 0.95 || lb > 0.95 || la < 0.08 || lb < 0.08) return false;
        double d = Math.Abs(ha - hb) % 360;
        return Math.Min(d, 360 - d) < 30;
    }

    static string NormalizeStyle(string s) =>
        Enum.TryParse<AccentStyle>(s ?? "", true, out var v) ? v.ToString() : nameof(AccentStyle.Vibrant);

    // ---------------- state ----------------

    public static Themes Current { get; } = new();

    AppearanceSettings settings = new AppearanceSettings().Normalized();
    ThemePalette palette = BackgroundList[1].Dark;
    bool isDark = true;
    bool loaded;

    public AppearanceSettings Settings => settings;
    public ThemePalette Palette => palette;
    public bool IsDark => isDark;

    public event PropertyChangedEventHandler PropertyChanged;
    public event EventHandler Changed;

    // Applies the saved appearance (App.Config.Appearance) without saving, and starts following Windows' light/dark
    // setting for System mode. Call at startup before the main window is shown.
    public void Load()
    {
        var saved = App.Config?.Appearance ?? new AppearanceSettings();
        if (!loaded)
        {
            loaded = true;
            if (Application.Current != null)
            {
                EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                    new RoutedEventHandler((s, e) => { if (s is Window w) ApplyWindowEffects(w); }));
                try { SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; } catch { }
            }
        }
        Apply(saved, save: false);
    }

    void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            // System mode follows Windows; glass availability follows Windows' "Transparency effects". Windows sends
            // these often (wallpaper, accent, …): re-apply only when the palette would actually change.
            bool dark = ResolveDark(settings);
            if (Compute(settings, settings.Background, dark, settings.Highlight, settings.AccentStyle, preview: false) != palette || dark != isDark)
                Apply(settings, save: false);
        }));
    }

    // Recomputes the palette and applies it everywhere: brushes (App.xaml bindings), the Fluent light/dark controls,
    // radii and row height, the Liquid Glass backdrop on every window. Saves to config.json when save is true.
    // An unchanged palette (record equality: a radius or density change) keeps the old instance, so the brushes and
    // window backdrops aren't redone.
    public void Apply(AppearanceSettings s, bool save = true)
    {
        settings = (s ?? new AppearanceSettings()).Normalized();
        bool dark = ResolveDark(settings);
        isDark = dark;
        var next = Compute(settings, settings.Background, dark, settings.Highlight, settings.AccentStyle, preview: false);
        bool paletteChanged = next != palette;
        if (paletteChanged) palette = next;

        var app = Application.Current;
        if (app != null && app.Dispatcher.CheckAccess())
        {
            SwapFluent(app, dark);
            UpdateResources(app.Resources);
            if (paletteChanged) foreach (Window w in app.Windows) ApplyWindowEffects(w);
        }

        if (save) Save();
        else if (App.Config != null) App.Config.Appearance = settings;

        if (paletteChanged) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Palette)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Settings)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDark)));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Writes the current settings to config.json (no re-theming): used once a live slider change settles.
    public void Save()
    {
        if (App.Config == null) return;
        App.Config.Appearance = settings;
        if (App.Snapshot) return;
        App.Config.CompactRows = settings.Density == "Compact";
        try { App.Config.Save(); } catch { }
    }

    // The palette a background would have, for preview cards, without applying anything. Unset arguments use the
    // current settings. Liquid Glass previews always show the glass palette (at the current GlassOpacity).
    public ThemePalette Preview(string backgroundId, bool dark, string highlightId = null, string accentStyle = null)
        => Compute(settings, backgroundId ?? settings.Background, dark, highlightId ?? settings.Highlight,
            accentStyle ?? settings.AccentStyle, preview: true);

    static ThemePalette Compute(AppearanceSettings s, string backgroundId, bool dark, string highlightId, string style, bool preview)
    {
        var bg = BackgroundById(backgroundId) ?? BackgroundById("neutral");
        var neutral = BackgroundById("neutral");
        ThemePalette p;
        if (bg.IsGlass)
            p = preview || (GlassSupported && !s.ReduceTransparency)
                ? Glassify(dark ? neutral.Dark : neutral.Light, dark, s.GlassOpacity, "blue")
                : (dark ? neutral.Dark : neutral.Light) with { Name = bg.Name };
        else if (bg.Id == "custom") p = Custom(s.CustomBase, dark);
        else p = dark ? bg.Dark : bg.Light;

        var hl = HighlightById(highlightId);
        // Your own colour is used as it is, unless it would all but vanish against the cards (black on dark, white on light).
        if (highlightId == CustomHighlightId) p = WithAccent(p, EnsureContrast(s.CustomHighlight, SolidCard(p), 1.4, dark));
        else if (hl != null && hl.Hex != null)
        {
            var accent = dark ? hl.Hex : hl.LightHex ?? hl.Hex;
            if (!string.Equals(accent, p.Accent, StringComparison.OrdinalIgnoreCase)) p = WithAccent(p, accent);
        }
        else if (bg.IsGlass && !p.IsGlass)
            p = WithAccent(p, dark ? HighlightById("blue").Hex : HighlightById("blue").LightHex);
        return WithStatus(p, style);
    }

    static bool ResolveDark(AppearanceSettings s) => s.Mode switch
    {
        "Light" => false,
        "System" => SystemIsDark(),
        _ => true,
    };

    // Windows' app mode: HKCU\...\Themes\Personalize\AppsUseLightTheme (0 = dark). Missing = dark.
    public static bool SystemIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v == 0;
        }
        catch { return true; }
    }

    // Liquid Glass needs Windows 11 22H2 (system backdrops) and Windows' "Transparency effects" on.
    public static bool GlassSupported
    {
        get
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("EnableTransparency") is not int v || v != 0;
            }
            catch { return true; }
        }
    }

    // ---------------- applying ----------------

    const string FluentPrefix = "pack://application:,,,/PresentationFramework.Fluent;component/Themes/";

    static void SwapFluent(Application app, bool dark)
    {
        try
        {
            var mode = dark ? ThemeMode.Dark : ThemeMode.Light;
            if (app.ThemeMode != mode) app.ThemeMode = mode;   // title bars, window chrome, and usually the dictionary
        }
        catch { }
        // Make sure exactly the right Fluent dictionary is merged (App.xaml merges Fluent.Dark.xaml).
        var want = FluentPrefix + (dark ? "Fluent.Dark.xaml" : "Fluent.Light.xaml");
        var merged = app.Resources.MergedDictionaries;
        int found = -1;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var src = merged[i].Source?.OriginalString ?? "";
            if (!src.StartsWith(FluentPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            bool right = src.Equals(want, StringComparison.OrdinalIgnoreCase)
                         || src.EndsWith("/Fluent.xaml", StringComparison.OrdinalIgnoreCase);   // follows ThemeMode itself
            if (right && found < 0) { found = i; continue; }
            if (found < 0) { merged[i] = new ResourceDictionary { Source = new Uri(want, UriKind.Absolute) }; found = i; }
            else merged.RemoveAt(i);
        }
        if (found < 0) merged.Insert(0, new ResourceDictionary { Source = new Uri(want, UriKind.Absolute) });
    }

    // Resources that aren't plain palette bindings: radii, row height, glass highlight and shadow. Consumers must use
    // DynamicResource for these keys.
    void UpdateResources(ResourceDictionary r)
    {
        double k = settings.CornerScale;
        r["RadiusSm"] = new CornerRadius(Math.Round(6 * k, 1));
        r["Radius"] = new CornerRadius(Math.Round(10 * k, 1));
        r["RadiusCard"] = new CornerRadius(Math.Round(16 * k, 1));
        r["GridRowHeight"] = settings.Density == "Compact" ? 25.0 : 31.0;

        bool dark = palette.IsDark, glass = palette.IsGlass;
        // A soft sheen down from the top edge of glass surfaces; transparent otherwise, so other themes are unchanged.
        byte top = (byte)(glass ? (dark ? 0x14 : 0x59) : 0);
        var hl = new LinearGradientBrush(Color.FromArgb(top, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90);
        hl.Freeze();
        r["GlassHighlight"] = hl;
        var shadow = dark ? Color.FromArgb(0x66, 0, 0, 0) : Color.FromArgb(0x26, 0, 0, 0);
        r["GlassShadow"] = shadow;
        // Floating glass (popups, the transcript drawer) casts a large, soft, diffuse shadow. Other themes get none:
        // the key is removed, so Effect="{DynamicResource FloatShadow}" falls back to no effect at all.
        if (glass)
        {
            var fx = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(0, 0, 0), BlurRadius = 28, ShadowDepth = 6, Direction = 270,
                Opacity = dark ? 0.45 : 0.18, RenderingBias = System.Windows.Media.Effects.RenderingBias.Quality,
            };
            fx.Freeze();
            r["FloatShadow"] = fx;
        }
        else r.Remove("FloatShadow");
    }

    sealed class GlassState
    {
        public object Background;
        public Thickness? Frame;
        public Color CompositionBackground;
        public bool SysMenuRemoved;   // WS_SYSMENU taken off while glass is on (see SetNativeCaptionButtons)
    }

    // A window that draws its own title bar (WindowChrome without Aero caption buttons) has its frame extended over the
    // whole client area under glass, and DWM then paints Windows' own minimise/maximise/close buttons in the top-right
    // corner, showing through the translucent app as a second set under ours. Those buttons belong to the system menu
    // style, so it is removed while glass is on and put back afterwards. Returns whether it changed anything.
    static bool SetNativeCaptionButtons(IntPtr hwnd, bool visible)
    {
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        bool has = (style & WS_SYSMENU) != 0;
        if (has == visible) return false;
        style = visible ? style | WS_SYSMENU : style & ~WS_SYSMENU;
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        return true;
    }

    const int GWL_STYLE = -16;
    const long WS_SYSMENU = 0x00080000;
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    static readonly ConditionalWeakTable<Window, GlassState> glassStates = new();

    // Dark/light title bar, caption colours and the Liquid Glass backdrop for one window. Safe to call repeatedly.
    public void ApplyWindowEffects(Window w)
    {
        if (w == null) return;
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var p = palette;
            int dark = p.IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            var src = HwndSource.FromHwnd(hwnd);
            var chrome = WindowChrome.GetWindowChrome(w);

            if (p.IsGlass)
            {
                if (!glassStates.TryGetValue(w, out var state))
                {
                    state = new GlassState
                    {
                        Background = w.ReadLocalValue(Window.BackgroundProperty),
                        Frame = chrome?.GlassFrameThickness,
                        CompositionBackground = src?.CompositionTarget?.BackgroundColor ?? Colors.Transparent,
                    };
                    glassStates.Add(w, state);
                }
                w.Background = Brushes.Transparent;
                if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
                if (chrome != null && !chrome.IsFrozen) chrome.GlassFrameThickness = new Thickness(-1);
                if (chrome != null && !chrome.UseAeroCaptionButtons && SetNativeCaptionButtons(hwnd, false)) state.SysMenuRemoved = true;
                var m = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref m);
                int backdrop = DWMSBT_TRANSIENTWINDOW;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
                int none = unchecked((int)0xFFFFFFFE);   // DWMWA_COLOR_NONE: let the backdrop show through the caption
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref none, sizeof(int));
            }
            else
            {
                if (glassStates.TryGetValue(w, out var state))
                {
                    glassStates.Remove(w);
                    if (state.SysMenuRemoved) SetNativeCaptionButtons(hwnd, true);
                    int backdrop = DWMSBT_NONE;
                    DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
                    if (state.Background == DependencyProperty.UnsetValue) w.ClearValue(Window.BackgroundProperty);
                    else w.SetValue(Window.BackgroundProperty, state.Background);
                    if (chrome != null && !chrome.IsFrozen && state.Frame.HasValue) chrome.GlassFrameThickness = state.Frame.Value;
                    else
                    {
                        var m = new MARGINS();
                        DwmExtendFrameIntoClientArea(hwnd, ref m);
                    }
                    if (src?.CompositionTarget != null && chrome == null) src.CompositionTarget.BackgroundColor = state.CompositionBackground;
                }
                int caption = ColorRef(Opaque(p.PageSolid ?? p.Page));
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            }
            int border = ColorRef(Flatten(p.Hover, p.CardSolid ?? "#000000")), text = ColorRef(p.Muted);
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            int round = 2;   // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch { }   // older Windows: keep the default frame
    }

    static int ColorRef(string hex)
    {
        Parse(hex, out byte r, out byte g, out byte b, out _);
        return r | (g << 8) | (b << 16);   // COLORREF is 0x00BBGGRR
    }

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_BORDER_COLOR = 34,
        DWMWA_CAPTION_COLOR = 35, DWMWA_TEXT_COLOR = 36, DWMWA_SYSTEMBACKDROP_TYPE = 38;
    const int DWMSBT_NONE = 1, DWMSBT_TRANSIENTWINDOW = 3;

    [StructLayout(LayoutKind.Sequential)]
    struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    // ---------------- colour maths ----------------

    // Assumed backdrop under glass when flattening for contrast checks (Windows acrylic tint, dark / light).
    const string GlassBackdropDark = "#202020", GlassBackdropLight = "#F3F3F3", GlassBackdropWorst = "#808080";

    static string SolidCard(ThemePalette p)
    {
        if (p.Card.Length <= 7) return p.Card;
        var under = Flatten(p.Page, p.IsDark ? GlassBackdropDark : GlassBackdropLight);
        return Flatten(p.Card, under);
    }

    // WCAG contrast ratio between two colours (alpha ignored).
    public static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    // Contrast of a palette's colour against its card, flattening glass alpha over the assumed backdrop.
    public static double ContrastOnCard(ThemePalette p, string color) => Contrast(Flatten(color, SolidCard(p)), SolidCard(p));

    static double Luminance(string hex)
    {
        Parse(hex, out byte r, out byte g, out byte b, out _);
        static double L(byte c) { double v = c / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * L(r) + 0.7152 * L(g) + 0.0722 * L(b);
    }

    // Moves a colour toward white (dark mode) or black (light mode) until it reaches the ratio against bg.
    static string EnsureContrast(string color, string bg, double ratio, bool dark)
    {
        if (color == null) return null;
        var c = Opaque(color);
        if (Contrast(c, bg) >= ratio) return color;
        var target = Luminance(bg) < 0.4 ? "#FFFFFF" : "#000000";
        for (double t = 0.05; t <= 1.0001; t += 0.05)
        {
            var m = Mix(c, target, t);
            if (Contrast(m, bg) >= ratio) return m;
        }
        return target;
    }

    static string Desaturate(string hex, double keep, double lighten)
    {
        Parse(hex, out byte r, out byte g, out byte b, out _);
        ToHsl(r, g, b, out double h, out double s, out double l);
        return Hsl(h, s * keep, Math.Clamp(l + lighten, 0, 1));
    }

    public static string Mix(string a, string b, double t)
    {
        Parse(a, out byte ar, out byte ag, out byte ab, out _);
        Parse(b, out byte br, out byte bg, out byte bb, out _);
        byte M(byte x, byte y) => (byte)Math.Round(x + (y - x) * Math.Clamp(t, 0, 1));
        return Hex(M(ar, br), M(ag, bg), M(ab, bb));
    }

    // Paints a colour with alpha over an opaque one.
    public static string Flatten(string top, string under)
    {
        Parse(top, out byte r, out byte g, out byte b, out byte a);
        if (a == 255) return Hex(r, g, b);
        return Mix(Opaque(under), Hex(r, g, b), a / 255.0);
    }

    static string Opaque(string hex) { Parse(hex, out byte r, out byte g, out byte b, out _); return Hex(r, g, b); }

    static string WithAlpha(string hex, double a)
    {
        Parse(hex, out byte r, out byte g, out byte b, out _);
        byte al = (byte)Math.Round(Math.Clamp(a, 0, 1) * 255);
        return al == 255 ? Hex(r, g, b) : "#" + al.ToString("X2") + Hex(r, g, b).Substring(1);
    }

    static string Hex(byte r, byte g, byte b) => "#" + r.ToString("X2") + g.ToString("X2") + b.ToString("X2");

    internal static bool TryParse(string hex, out (byte R, byte G, byte B) c)
    {
        c = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim().TrimStart('#');
        if (s.Length is not (6 or 8) || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)) return false;
        c = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    static void Parse(string hex, out byte r, out byte g, out byte b, out byte a)
    {
        var s = (hex ?? "#000000").TrimStart('#');
        uint v = uint.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        a = s.Length == 8 ? (byte)(v >> 24) : (byte)255;
        r = (byte)(v >> 16); g = (byte)(v >> 8); b = (byte)v;
    }

    static void ToHsl(byte rb, byte gb, byte bb, out double h, out double s, out double l)
    {
        double r = rb / 255.0, g = gb / 255.0, b = bb / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2;
        if (max == min) { h = s = 0; return; }
        double d = max - min;
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        h *= 60;
    }

    static string Hsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360.0;
        double r, g, b;
        if (s <= 0) r = g = b = l;
        else
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            static double F(double p, double q, double t)
            {
                if (t < 0) t += 1;
                if (t > 1) t -= 1;
                if (t < 1.0 / 6) return p + (q - p) * 6 * t;
                if (t < 0.5) return q;
                if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
                return p;
            }
            r = F(p, q, h + 1.0 / 3); g = F(p, q, h); b = F(p, q, h - 1.0 / 3);
        }
        byte B(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return Hex(B(r), B(g), B(b));
    }
}
