using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace SkreetOs
{
    // Settings → Appearance: mode, background theme, highlight colour, status colors and options.
    // Every change clones Themes.Current.Settings, edits the clone and hands it to Themes.Current.Apply, which re-themes
    // the app and saves. Themes.Current.Changed brings the page back in line (previews, checked states, labels).
    public partial class MainWindow
    {
        static readonly Regex HexColor = new(@"^#[0-9A-Fa-f]{6}$");
        static readonly string[] CustomQuickColors = { "#121214", "#0F1420", "#16121C", "#101612", "#F5F5F7", "#FBF7F0" };

        bool appearanceHooked, appearanceSyncing, appearanceDirty = true, appearanceRefreshQueued;
        string previewKey;   // the settings the theme cards and swatches were last drawn for (PreviewKey)
        readonly Dictionary<string, (RadioButton Card, Border Preview)> themeCards = new();
        readonly Dictionary<string, RadioButton> highlightSwatches = new();
        DispatcherTimer appearanceSaveTimer;
        AppearanceSettings appearancePending;   // last unsaved slider change; saved when the slider settles

        void AppearanceSettings_Click(object sender, RoutedEventArgs e) => ShowAppearancePage();

        void ShowAppearancePage(bool focusCustom = false)
        {
            bool wasVisible = AppearanceScroll.IsVisible;
            Tabs.SelectedItem = AppearanceTab;
            if (wasVisible) RefreshAppearance();   // otherwise IsVisibleChanged builds it
            if (focusCustom) FocusCustomEditor();
        }

        void AppearancePage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!AppearanceScroll.IsVisible) return;
            HookAppearance();
            if (appearanceDirty) RefreshAppearance();
        }

        void HookAppearance()
        {
            if (appearanceHooked) return;
            appearanceHooked = true;
            // A slider drag raises Changed many times a second: queue one refresh, not one per change.
            Themes.Current.Changed += (_, _) =>
            {
                appearanceDirty = true;
                if (appearanceRefreshQueued) return;
                appearanceRefreshQueued = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    appearanceRefreshQueued = false;
                    if (AppearanceScroll.IsVisible && appearanceDirty) RefreshAppearance();
                }));
            };
            // The slider change is already applied (unsaved); once it settles, just write it to config.json.
            appearanceSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            appearanceSaveTimer.Tick += (_, _) =>
            {
                appearanceSaveTimer.Stop();
                if (appearancePending != null) { appearancePending = null; Themes.Current.Save(); }
            };
            foreach (var hex in CustomQuickColors) ApCustomQuick.Children.Add(CustomQuickSwatch(hex));
        }

        // ---------- changes ----------

        static AppearanceSettings CloneAppearance(AppearanceSettings s) => s?.Clone() ?? new AppearanceSettings();

        // Applies one change now. live: a slider drag; the theme updates at once but the save waits until it settles.
        void ApplyAppearance(Action<AppearanceSettings> change, bool live = false)
        {
            // Not before the page is first shown: sliders raise ValueChanged while the window is still loading.
            if (appearanceSyncing || !appearanceHooked) return;
            var s = CloneAppearance(appearancePending ?? Themes.Current.Settings);
            change(s);
            if (live)
            {
                appearancePending = s;
                Themes.Current.Apply(s, save: false);
                appearanceSaveTimer?.Stop();
                appearanceSaveTimer?.Start();
                return;
            }
            appearancePending = null;
            appearanceSaveTimer?.Stop();
            Themes.Current.Apply(s);
        }

        void ApMode_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string mode }) ApplyAppearance(s => s.Mode = mode);
        }

        void ApAccent_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string style }) ApplyAppearance(s => s.AccentStyle = style);
        }

        void ApDensity_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string density }) ApplyAppearance(s => s.Density = density);
        }

        void ApGlass_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ApGlassValue != null) ApGlassValue.Text = Math.Round(e.NewValue * 100) + "%";
            ApplyAppearance(s => s.GlassOpacity = Math.Round(e.NewValue, 2), live: true);
        }

        void ApCorner_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ApCornerValue != null) ApCornerValue.Text = Math.Round(e.NewValue * 100) + "%";
            ApplyAppearance(s => s.CornerScale = Math.Round(e.NewValue, 2), live: true);
        }

        void ApReduceTransparency_Click(object sender, RoutedEventArgs e) =>
            ApplyAppearance(s => s.ReduceTransparency = ApReduceTransparency.IsChecked == true);

        void ApReset_Click(object sender, RoutedEventArgs e)
        {
            TermCfg.ResetLook();
            ApplyTerminalLook();
            ApplyAppearance(s =>
            {
                var d = new AppearanceSettings();
                s.Mode = d.Mode; s.Background = d.Background; s.Highlight = d.Highlight; s.AccentStyle = d.AccentStyle;
                s.GlassOpacity = d.GlassOpacity; s.ReduceTransparency = d.ReduceTransparency; s.CustomBase = d.CustomBase;
                s.CornerScale = d.CornerScale; s.Density = d.Density; s.CustomHighlight = d.CustomHighlight;
            });
        }

        // Custom background colour: applied on Enter, on leaving the box, or from a quick swatch. Picking a colour
        // also selects the Custom background, since that's the only place it shows.
        void ApCustomHex_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (appearanceSyncing) return;
            var text = NormalizeHex(ApCustomHex.Text);
            bool ok = HexColor.IsMatch(text);
            ApCustomError.Visibility = ok || ApCustomHex.Text.Trim().Length < 7 ? Visibility.Collapsed : Visibility.Visible;
            if (ok) ApCustomChip.Background = BrushFrom(text);
        }

        void ApCustomHex_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            CommitCustomHex(selectCustom: true);
            e.Handled = true;
        }

        void ApCustomHex_LostFocus(object sender, RoutedEventArgs e) => CommitCustomHex();

        // selectCustom: Enter also switches to the Custom background when the colour is unchanged; merely leaving the
        // box only applies an edited colour.
        void CommitCustomHex(bool selectCustom = false)
        {
            if (appearanceSyncing) return;
            var text = NormalizeHex(ApCustomHex.Text);
            if (!HexColor.IsMatch(text))
            {
                if (ApCustomHex.Text.Trim().Length > 0) ApCustomError.Visibility = Visibility.Visible;
                return;
            }
            ApCustomError.Visibility = Visibility.Collapsed;
            text = text.ToUpperInvariant();
            var cur = Themes.Current.Settings;
            bool same = string.Equals(cur.CustomBase, text, StringComparison.OrdinalIgnoreCase);
            if (same && (!selectCustom || cur.Background == "custom")) return;
            ApplyAppearance(s => { s.CustomBase = text; s.Background = "custom"; });
        }

        // Custom highlight colour: applied on Enter or on leaving the box, which also selects the Custom swatch.
        void ApHighlightHex_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (appearanceSyncing) return;
            bool ok = ParseHex(ApHighlightHex.Text) != null;
            ApHighlightError.Visibility = ok || ApHighlightHex.Text.Trim().Length < 7 ? Visibility.Collapsed : Visibility.Visible;
        }

        void ApHighlightHex_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            CommitHighlightHex(selectCustom: true);
            e.Handled = true;
        }

        void ApHighlightHex_LostFocus(object sender, RoutedEventArgs e) => CommitHighlightHex();

        // selectCustom: as in CommitCustomHex, Enter selects Custom even when the colour is unchanged.
        void CommitHighlightHex(bool selectCustom = false)
        {
            if (appearanceSyncing) return;
            var hex = ParseHex(ApHighlightHex.Text);
            if (hex == null)
            {
                if (ApHighlightHex.Text.Trim().Length > 0) ApHighlightError.Visibility = Visibility.Visible;
                return;
            }
            ApHighlightError.Visibility = Visibility.Collapsed;
            var cur = Themes.Current.Settings;
            if (cur.CustomHighlight == hex && (!selectCustom || cur.Highlight == Themes.CustomHighlightId)) return;
            ApplyAppearance(s => { s.CustomHighlight = hex; s.Highlight = Themes.CustomHighlightId; });
        }

        // "#RRGGBB" in upper case from what was typed (the # is optional), or null when it isn't a six-digit hex colour.
        internal static string ParseHex(string text)
        {
            text = NormalizeHex(text);
            return HexColor.IsMatch(text) ? text.ToUpperInvariant() : null;
        }

        static string NormalizeHex(string text)
        {
            text = (text ?? "").Trim();
            return text.StartsWith("#") ? text : "#" + text;
        }

        Button CustomQuickSwatch(string hex)
        {
            var b = new Button
            {
                Width = 22, Height = 22, Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand, ToolTip = hex,
                Template = SwatchButtonTemplate(), Background = BrushFrom(hex)
            };
            AutomationPropertiesName(b, "Custom background " + hex);
            b.Click += (_, _) =>
            {
                appearanceSyncing = true;
                ApCustomHex.Text = hex;
                appearanceSyncing = false;
                ApCustomError.Visibility = Visibility.Collapsed;
                ApplyAppearance(s => { s.CustomBase = hex; s.Background = "custom"; });
            };
            return b;
        }

        static ControlTemplate swatchButtonTemplate;
        static ControlTemplate SwatchButtonTemplate()
        {
            if (swatchButtonTemplate != null) return swatchButtonTemplate;
            var grid = new FrameworkElementFactory(typeof(Grid));
            var dot = new FrameworkElementFactory(typeof(Ellipse));
            dot.SetValue(Shape.FillProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            dot.SetResourceReference(Shape.StrokeProperty, "LineStrong");
            dot.SetValue(Shape.StrokeThicknessProperty, 1.0);
            grid.AppendChild(dot);
            var focus = new FrameworkElementFactory(typeof(Ellipse), "Focus");
            focus.SetValue(FrameworkElement.MarginProperty, new Thickness(-3));
            focus.SetResourceReference(Shape.StrokeProperty, "AccentText");
            focus.SetValue(Shape.StrokeThicknessProperty, 1.5);
            focus.SetValue(UIElement.OpacityProperty, 0.0);
            grid.AppendChild(focus);
            var t = new ControlTemplate(typeof(Button)) { VisualTree = grid };
            var kb = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            kb.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "Focus"));
            t.Triggers.Add(kb);
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85));
            t.Triggers.Add(hover);
            t.Seal();
            return swatchButtonTemplate = t;
        }

        void FocusCustomEditor()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                ApCustomEditor.BringIntoView();
                ApCustomHex.Focus();
                ApCustomHex.SelectAll();
            }));
        }

        static void AutomationPropertiesName(DependencyObject d, string name) =>
            System.Windows.Automation.AutomationProperties.SetName(d, name);

        // ---------- syncing the page to the current theme ----------

        void RefreshAppearance()
        {
            appearanceDirty = false;
            var t = Themes.Current;
            var s = appearancePending ?? t.Settings;
            appearanceSyncing = true;
            try
            {
                (s.Mode switch { "Light" => ApModeLight, "System" => ApModeSystem, _ => ApModeDark }).IsChecked = true;
                (s.AccentStyle switch { "Muted" => ApAccentMuted, "Pastel" => ApAccentPastel, "NoColor" => ApAccentNoColor, _ => ApAccentVibrant }).IsChecked = true;
                (s.Density == "Compact" ? ApDensityCompact : ApDensityComfortable).IsChecked = true;


                // Redraw the previews only when something they show changed (not for corners, density or a save).
                var key = string.Join("|", t.IsDark, s.Background, s.Highlight, s.AccentStyle, s.CustomBase, s.CustomHighlight, s.GlassOpacity, s.ReduceTransparency);
                bool redraw = key != previewKey;
                previewKey = key;
                BuildThemeCards(t, s, redraw);
                BuildHighlightSwatches(t, s);
                BuildStatusLegend(t);

                ApPreviewButtonText.Foreground = BrushFrom(t.Palette.OnAccent);

                bool glass = t.Backgrounds.FirstOrDefault(b => b.Id == s.Background)?.IsGlass == true;
                ApGlassSlider.Value = Math.Clamp(s.GlassOpacity, ApGlassSlider.Minimum, ApGlassSlider.Maximum);
                ApGlassValue.Text = Math.Round(ApGlassSlider.Value * 100) + "%";
                ApGlassSlider.IsEnabled = glass && !s.ReduceTransparency;
                ApGlassValue.Opacity = ApGlassSlider.IsEnabled ? 1 : 0.5;
                // Only says something when the slider is unavailable.
                ApGlassNote.Text = !glass ? "Liquid Glass only." : s.ReduceTransparency ? "Off while Reduce transparency is on." : "";
                ApGlassNote.Visibility = ApGlassNote.Text == "" ? Visibility.Collapsed : Visibility.Visible;
                ApReduceTransparency.IsChecked = s.ReduceTransparency;

                if (!ApCustomHex.IsKeyboardFocused) ApCustomHex.Text = s.CustomBase ?? "";
                ApCustomChip.Background = BrushFrom(s.CustomBase);
                ApCustomError.Visibility = Visibility.Collapsed;

                ApCornerSlider.Value = Math.Clamp(s.CornerScale, ApCornerSlider.Minimum, ApCornerSlider.Maximum);
                ApCornerValue.Text = Math.Round(ApCornerSlider.Value * 100) + "%";

                if (!ApHighlightHex.IsKeyboardFocused) ApHighlightHex.Text = s.CustomHighlight;
                ApHighlightError.Visibility = Visibility.Collapsed;
                SyncTerminalLook();   // MainWindow.Terminals.cs
            }
            finally { appearanceSyncing = false; }
        }

        // ---------- background theme cards ----------

        void BuildThemeCards(Themes t, AppearanceSettings s, bool redraw)
        {
            var ids = t.Backgrounds.Select(b => b.Id).ToList();
            if (!ids.SequenceEqual(themeCards.Keys))
            {
                redraw = true;
                themeCards.Clear();
                ApThemeCards.Children.Clear();
                foreach (var bg in t.Backgrounds)
                {
                    var theme = bg;
                    var preview = new Border { Height = 64, CornerRadius = new CornerRadius(8) };
                    // Clip the mini window to its rounded corners (ClipToBounds alone leaves them square).
                    preview.SizeChanged += (_, e) => preview.Clip = new RectangleGeometry(new Rect(e.NewSize), 8, 8);
                    var name = new TextBlock
                    {
                        Text = theme.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 7, 0, 0),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
                    var content = new StackPanel();
                    content.Children.Add(preview);
                    content.Children.Add(name);
                    var card = new RadioButton { GroupName = "ApBackground", Content = content, Tag = theme.Id };
                    card.SetResourceReference(StyleProperty, "ApThemeCard");
                    AutomationPropertiesName(card, theme.Name + " background");
                    card.ToolTip = theme.Name;
                    card.Checked += (_, _) =>
                    {
                        if (appearanceSyncing) return;
                        ApplyAppearance(x => x.Background = theme.Id);
                        if (theme.Id == "custom") FocusCustomEditor();
                    };
                    // Clicking Custom again (already selected) still opens its colour editor.
                    if (theme.Id == "custom")
                        card.PreviewMouseLeftButtonUp += (_, _) => { if (card.IsChecked == true) FocusCustomEditor(); };
                    themeCards[theme.Id] = (card, preview);
                    ApThemeCards.Children.Add(card);
                }
            }
            foreach (var bg in t.Backgrounds)
            {
                var (card, preview) = themeCards[bg.Id];
                if (redraw)
                {
                    ThemePalette p;
                    try { p = t.Preview(bg.Id, t.IsDark); }
                    catch { p = t.IsDark ? bg.Dark : bg.Light; }
                    preview.Child = MiniPreview(p, bg.IsGlass || p.IsGlass);
                }
                card.IsChecked = bg.Id == s.Background;
            }
        }

        // A tiny window: sidebar strip with three menu lines, and a task card ("KAI-131 / Fix tab order / ● Working · 2 agents").
        static FrameworkElement MiniPreview(ThemePalette p, bool glass)
        {
            var root = new Grid();
            byte pageAlpha = 255, sideAlpha = 255, cardAlpha = 255;
            if (glass)
            {
                root.Children.Add(GlassBackdrop(p.IsDark));
                pageAlpha = 0x80; sideAlpha = 0x70; cardAlpha = 0x99;
            }

            var page = new Border { Background = BrushFrom(p.Page, pageAlpha) };
            root.Children.Add(page);

            var layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            layout.ColumnDefinitions.Add(new ColumnDefinition());
            root.Children.Add(layout);

            // sidebar
            var side = new Border { Background = BrushFrom(p.Sidebar, sideAlpha), BorderBrush = BrushFrom(p.Line), BorderThickness = new Thickness(0, 0, 1, 0) };
            var lines = new StackPanel { Margin = new Thickness(7, 8, 0, 0) };
            for (int i = 0; i < 3; i++)
                lines.Children.Add(new Border { Width = 10, Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 0, 0, 3),
                    HorizontalAlignment = HorizontalAlignment.Left, Background = BrushFrom(p.Muted) });
            side.Child = lines;
            layout.Children.Add(side);

            // task card
            var card = new Border
            {
                Background = BrushFrom(p.Card, cardAlpha), BorderBrush = BrushFrom(p.LineStrong), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Margin = new Thickness(6, 7, 0, 7), Padding = new Thickness(6, 3, 0, 3)
            };
            Grid.SetColumn(card, 1);
            var mono = new FontFamily("Cascadia Mono, Consolas");
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = "KAI-131", FontFamily = mono, FontSize = 7.5, Foreground = BrushFrom(p.Faint) });
            body.Children.Add(new TextBlock { Text = "Fix tab order", FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = BrushFrom(p.Text),
                Margin = new Thickness(0, 1, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis });
            var status = new TextBlock { FontSize = 8, TextWrapping = TextWrapping.NoWrap };
            status.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = BrushFrom(p.Working) });
            status.Inlines.Add(new System.Windows.Documents.Run("Working") { Foreground = BrushFrom(p.Working) });
            status.Inlines.Add(new System.Windows.Documents.Run(" · 2 agents") { Foreground = BrushFrom(p.Muted) });
            body.Children.Add(status);
            card.Child = body;

            if (glass)
            {
                // Glass: a specular rim (bright top-left, fading, catching light again bottom-right) and a soft top sheen.
                card.BorderBrush = SpecularRim(0.75);
                var sheen = new Border
                {
                    CornerRadius = new CornerRadius(5), Margin = card.Margin, IsHitTestVisible = false,
                    Background = new LinearGradientBrush(Color.FromArgb(0x38, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90)
                };
                Grid.SetColumn(sheen, 1);
                layout.Children.Add(card);
                layout.Children.Add(sheen);
                side.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255));
                root.Children.Add(new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = SpecularRim(0.55), IsHitTestVisible = false });
            }
            else layout.Children.Add(card);
            return root;
        }

        // The colourful, blurred scene behind the Liquid Glass preview.
        static FrameworkElement GlassBackdrop(bool dark)
        {
            var canvas = new Canvas { ClipToBounds = true };
            canvas.Background = new LinearGradientBrush(
                dark ? Color.FromRgb(0x1C, 0x22, 0x3A) : Color.FromRgb(0xDD, 0xE6, 0xF7),
                dark ? Color.FromRgb(0x2A, 0x1A, 0x30) : Color.FromRgb(0xF6, 0xE2, 0xEE), 30);
            void Blob(double x, double y, double w, double h, Color c)
            {
                var e = new Ellipse { Width = w, Height = h, Fill = new SolidColorBrush(c), Effect = new BlurEffect { Radius = 16 } };
                Canvas.SetLeft(e, x); Canvas.SetTop(e, y);
                canvas.Children.Add(e);
            }
            byte a = (byte)(dark ? 0xCC : 0xB0);
            Blob(-12, -14, 60, 50, Color.FromArgb(a, 0x5B, 0x8C, 0xFF));
            Blob(58, 22, 62, 52, Color.FromArgb(a, 0xFF, 0x6F, 0xA8));
            Blob(30, -20, 44, 36, Color.FromArgb(a, 0x58, 0xE0, 0xD0));
            Blob(96, -10, 40, 34, Color.FromArgb(a, 0xFF, 0xC2, 0x5C));
            return canvas;
        }

        static Brush SpecularRim(double strength)
        {
            byte hi = (byte)(255 * strength), lo = (byte)(255 * strength * 0.15), mid = (byte)(255 * strength * 0.45);
            var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            b.GradientStops.Add(new GradientStop(Color.FromArgb(hi, 255, 255, 255), 0));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(lo, 255, 255, 255), 0.45));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(lo, 255, 255, 255), 0.7));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(mid, 255, 255, 255), 1));
            b.Freeze();
            return b;
        }

        // ---------- highlight colour swatches ----------

        void BuildHighlightSwatches(Themes t, AppearanceSettings s)
        {
            var all = t.Highlights.Append(new HighlightColor(Themes.CustomHighlightId, "Custom", s.CustomHighlight)).ToList();
            var ids = all.Select(h => h.Id).ToList();
            if (!ids.SequenceEqual(highlightSwatches.Keys))
            {
                highlightSwatches.Clear();
                ApSwatches.Children.Clear();
                foreach (var h in all)
                {
                    var hl = h;
                    var sw = new RadioButton
                    {
                        GroupName = "ApHighlight", Tag = hl.Id, ToolTip = hl.Name,
                    };
                    sw.SetResourceReference(StyleProperty, "ApSwatch");
                    AutomationPropertiesName(sw, hl.Name);
                    sw.Checked += (_, _) =>
                    {
                        ApHighlightName.Text = hl.Name;
                        if (!appearanceSyncing) ApplyAppearance(x => x.Highlight = hl.Id);
                    };
                    highlightSwatches[hl.Id] = sw;
                    ApSwatches.Children.Add(sw);
                }
            }
            foreach (var h in all)
            {
                var sw = highlightSwatches[h.Id];
                sw.Background = h.Hex == null ? RainbowBrush() : BrushFrom(t.IsDark ? h.Hex : h.LightHex ?? h.Hex);
                sw.IsChecked = h.Id == s.Highlight;
            }
            ApHighlightName.Text = all.FirstOrDefault(h => h.Id == s.Highlight)?.Name ?? "";
        }

        // WPF has no conic gradient, so the wheel is drawn pixel by pixel: hue around the circle, softening toward a
        // pale centre like the macOS multicolour swatch. The swatch's ellipse clips it round.
        static Brush rainbow;
        static Brush RainbowBrush()
        {
            if (rainbow != null) return rainbow;
            const int n = 64;
            var px = new byte[n * n * 4];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double dx = x + 0.5 - n / 2.0, dy = y + 0.5 - n / 2.0;
                    double hue = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360;   // red at the top, clockwise
                    double r = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / (n / 2.0));
                    var c = FromHue(hue, 0.25 + 0.65 * Math.Sqrt(r));
                    int i = (y * n + x) * 4;
                    px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255;
                }
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(n, n, 96, 96, PixelFormats.Bgra32, null, px, n * 4);
            bmp.Freeze();
            var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
            brush.Freeze();
            return rainbow = brush;
        }

        // A fully bright colour of hue h (degrees) at saturation s (0 = white).
        static Color FromHue(double h, double s)
        {
            double x = 1 - Math.Abs(h / 60 % 2 - 1);
            var (r, g, b) = (int)(h / 60) switch
            {
                0 => (1.0, x, 0.0), 1 => (x, 1.0, 0.0), 2 => (0.0, 1.0, x),
                3 => (0.0, x, 1.0), 4 => (x, 0.0, 1.0), _ => (1.0, 0.0, x)
            };
            byte B(double v) => (byte)Math.Round(255 * (1 - s + s * v));
            return Color.FromRgb(B(r), B(g), B(b));
        }

        // ---------- status legend ----------

        void BuildStatusLegend(Themes t)
        {
            ApLegend.Children.Clear();
            var p = t.Palette;
            foreach (var (label, hex) in new[] { ("Working", p.Working), ("Needs you", p.NeedsYou), ("Ready for review", p.Review), ("Error", p.Error) })
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 4) };
                item.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = BrushFrom(hex), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
                var text = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
                text.SetResourceReference(TextBlock.ForegroundProperty, "Text");
                item.Children.Add(text);
                ApLegend.Children.Add(item);
            }
        }

        // ---------- colour helpers ----------

        static Brush BrushFrom(string hex, byte? maxAlpha = null)
        {
            Color c;
            try { c = (Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(hex) ? "#00000000" : hex); }
            catch { c = Colors.Transparent; }
            if (maxAlpha is byte m && c.A > m) c.A = m;
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
