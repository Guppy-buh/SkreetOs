// The built-in terminal's WPF view (Phase 4): draws any ITerminalScreen cell by cell with glyph runs, keeps a scrollback
// viewport with an overlay scrollbar, selects and copies text, and turns keys, mouse, paste and focus changes into the
// bytes a shell expects (Input). TerminalInput holds the pure encoders so the tests can check them without a window.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs;

public sealed class TerminalView : FrameworkElement
{
    const double Pad = 8, DefaultFontSize = 13, MinFontSize = 8, MaxFontSize = 32;
    const CellAttr DecoMask = CellAttr.Underline | CellAttr.DoubleUnderline | CellAttr.Strike;

    // Theme: the app's card (opaque, so ClearType works under Liquid Glass) and text colours, softened Campbell-style ANSI
    // colours (a darker set in light mode), then the xterm cube and greys. Re-read when the appearance changes.
    static uint ThemeBg, ThemeFg, PlaceholderColor, SelectionColor;
    static uint CursorColor;   // the cursor over default-coloured text
    static uint[] Palette;
    static ThemePalette themeSource;

    static void ReadTheme()
    {
        var p = Themes.Current.Palette;
        if (ReferenceEquals(p, themeSource)) return;
        themeSource = p;
        ThemeBg = Hex(p.CardSolid ?? p.Card) | 0xFF000000u;
        ThemeFg = Hex(p.Text);
        PlaceholderColor = Hex(p.Muted);
        CursorColor = Hex(p.AccentText);
        SelectionColor = 0x55000000 | (Hex(p.Accent) & 0xFFFFFF);
        Palette = BuildPalette(p.IsDark);
    }

    static TerminalView() => ReadTheme();

    ITerminalScreen screen;
    double fontSize = DefaultFontSize;
    TermFonts fonts = TermFonts.Default;
    double lineHeight = 1;                        // times the font's own
    CursorShape ownCursor = CursorShape.Block;    // drawn until a program asks for another shape
    bool cursorBlinks = true;
    string placeholder;

    // Cell metrics in DIPs, snapped to device pixels; recomputed when the font size or DPI changes.
    bool metricsValid;
    double ppd = 1, cw, ch, baseline, origin, lineThick, underlineY, underline2Y, strikeY;
    TranslateTransform boldShift;
    readonly Dictionary<int, double[]> advances = new();
    readonly Dictionary<uint, SolidColorBrush> brushes = new();
    readonly Dictionary<(int, uint, int), FormattedText> fallbackCache = new();

    // Per-row scratch, reused every frame.
    uint[] rowFg = new uint[256], rowBg = new uint[256];
    readonly List<ushort> glyphBuf = new(256);
    int runStart = -1, runFace, runSolid;
    uint runFg;
    double runY;

    // Viewport: lines scrolled up from the bottom (0 = live).
    int scrollOffset, wheelAccum;
    long renderedVersion = -1, lastFrameTicks, droppedSeen;

    // Selection in absolute line numbers (scrollback then screen), inclusive at both ends.
    bool selVisible, selecting;
    int selMode;   // 0 cells, 1 words, 2 lines
    (int L, int C) selAnchor, selStart, selEnd, anchorFrom, anchorTo;
    Point lastMouse;

    // Mouse reporting, scrollbar and cursor state.
    int pressedButton = -1;
    (int, int) lastReportCell;
    bool thumbDrag, thumbHot, blinkOn = true;
    double thumbGrab;

    // Size: the last arranged size and whether the screen has been sized to it yet.
    Size viewSize;
    bool sizedOnce;

    readonly DrawingVisual overlay = new();
    readonly ConcurrentQueue<byte[]> pending = new();
    int drainScheduled;
    readonly Action drain;
    readonly DispatcherTimer blinkTimer, resizeTimer, frameTimer, autoScrollTimer;

    public event Action<string> Input;
    public event Action<int, int> TerminalResized;
    public event Action<double> FontSizeChanged;

    public TerminalView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Cursor = Cursors.IBeam;
        AutomationProperties.SetName(this, "Terminal");
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);
        InputMethod.SetIsInputMethodEnabled(this, true);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Fixed);
        RenderOptions.SetClearTypeHint(this, ClearTypeHint.Enabled);
        AddVisualChild(overlay);
        drain = Drain;

        blinkTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(530) };
        blinkTimer.Tick += (_, _) =>
        {
            if (cursorBlinks && screen?.CursorBlink == true) { blinkOn = !blinkOn; UpdateOverlay(); }
            else blinkOn = true;
        };
        resizeTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
        resizeTimer.Tick += (_, _) => { resizeTimer.Stop(); ApplySize(false, false); };
        frameTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        frameTimer.Tick += (_, _) => { frameTimer.Stop(); InvalidateVisual(); };
        autoScrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
        autoScrollTimer.Tick += (_, _) => AutoScroll();
        Unloaded += (_, _) => { blinkTimer.Stop(); resizeTimer.Stop(); frameTimer.Stop(); autoScrollTimer.Stop(); Themes.Current.Changed -= OnThemeChanged; };
        Loaded += (_, _) => { Themes.Current.Changed -= OnThemeChanged; Themes.Current.Changed += OnThemeChanged; OnThemeChanged(null, EventArgs.Empty); };
    }

    // Appearance changed: re-read the colours and redraw everything (cached brushes and text keep the old colours).
    void OnThemeChanged(object sender, EventArgs e)
    {
        ReadTheme();
        if (ReferenceEquals(brushesTheme, themeSource)) return;
        brushesTheme = themeSource;
        brushes.Clear();
        fallbackCache.Clear();
        renderedVersion = -1;
        InvalidateVisual();
        UpdateOverlay();
    }

    ThemePalette brushesTheme = themeSource;   // the theme the cached brushes were made for

    // ---------------- Public API ----------------

    public ITerminalScreen Screen
    {
        get => screen;
        set
        {
            if (screen == value) return;
            screen = value;
            scrollOffset = 0;
            selVisible = selecting = false;
            pressedButton = -1;
            renderedVersion = -1;
            droppedSeen = screen?.LinesDropped ?? 0;
            if (screen != null)
            {
                ApplySize(true, false);
                if (!pending.IsEmpty) ScheduleDrain();
            }
            InvalidateVisual();
        }
    }

    public double FontSize
    {
        get => fontSize;
        set
        {
            if (double.IsNaN(value)) return;
            double v = Math.Clamp(value, MinFontSize, MaxFontSize);
            if (v == fontSize) return;
            fontSize = v;
            metricsValid = false;
            ApplySize(false, false);
            InvalidateVisual();
            FontSizeChanged?.Invoke(v);
        }
    }

    // The font (null = the default), line height and cursor from Settings → Appearance → Terminal.
    public void SetLook(string fontFamily, double height, CursorShape cursor, bool blink)
    {
        var f = TermFonts.For(fontFamily);
        height = double.IsFinite(height) ? Math.Clamp(height, 1, 2) : 1;
        bool cells = f != fonts || height != lineHeight;
        fonts = f; lineHeight = height; ownCursor = cursor; cursorBlinks = blink;
        if (cells)
        {
            metricsValid = false;
            ApplySize(false, false);
            InvalidateVisual();
        }
        ResetBlink();
    }

    internal string FontName => fonts.Family.Source;

    public string Placeholder
    {
        get => placeholder;
        set { placeholder = value; if (screen == null) InvalidateVisual(); }
    }

    // Pty output from any thread: copied and queued, then fed to the screen on the UI thread in batches.
    public void Write(byte[] data, int count)
    {
        if (data == null || count <= 0) return;
        var copy = new byte[count];
        Buffer.BlockCopy(data, 0, copy, 0, count);
        pending.Enqueue(copy);
        ScheduleDrain();
    }

    // Drops output that's queued but not yet fed (TerminalSession.Restart, so the old shell's tail doesn't land on the new screen).
    public void DiscardPending()
    {
        while (pending.TryDequeue(out _)) { }
    }

    public bool HasSelection => selVisible && screen != null;

    public string SelectedText
    {
        get
        {
            if (!HasSelection) return "";
            var s = screen;
            int last = s.ScrollbackCount + s.Rows - 1;
            int sl = Math.Clamp(selStart.L, 0, last), el = Math.Clamp(selEnd.L, 0, last);
            int endCol = selEnd.C + 1;
            var end = s.GetLine(el);
            if (selEnd.C >= 0 && selEnd.C < end.Length && (end[selEnd.C].Attr & CellAttr.Wide) != 0) endCol++;
            return s.GetText(sl, Math.Max(0, selStart.C), el, endCol) ?? "";
        }
    }

    public void Copy()
    {
        var text = SelectedText;
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { }   // the clipboard is busy in another app
    }

    public void Paste()
    {
        var s = screen;
        if (s == null) return;
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (ExternalException) { return; }
        if (string.IsNullOrEmpty(text)) return;
        UserInput(TerminalInput.PrepareText(text, s.BracketedPaste));
    }

    public void SelectAll()
    {
        var s = screen;
        if (s == null) return;
        selMode = 0;
        selAnchor = selStart = (0, 0);
        selEnd = (s.ScrollbackCount + s.Rows - 1, s.Cols - 1);
        selVisible = true;
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        if (!selVisible && !selecting) return;
        selVisible = selecting = false;
        InvalidateVisual();
    }

    public void ScrollToBottom() => SetOffset(0);

    // For tests and integrators: lines scrolled up from the bottom, and scrolling by lines (positive = into history).
    internal int ScrollOffset => scrollOffset;
    internal void ScrollBy(int lines) => SetOffset(scrollOffset + lines);

    // ---------------- Output queue ----------------

    void ScheduleDrain()
    {
        if (Interlocked.Exchange(ref drainScheduled, 1) == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, drain);
    }

    // Feeds up to ~1 MB per pass so input and rendering get a turn under heavy output, then redraws once.
    void Drain()
    {
        Interlocked.Exchange(ref drainScheduled, 0);
        var s = screen;
        if (s == null) return;   // keep the bytes until a screen is set
        int sbBefore = s.ScrollbackCount;
        bool altBefore = s.AltScreen;
        int budget = 1 << 20;
        while (budget > 0 && pending.TryDequeue(out var chunk))
        {
            // an emulator bug on odd input must cost one chunk, not crash the app (and every chat pane with it)
            try { s.Feed(chunk); } catch (Exception ex) { Debug.WriteLine("Terminal feed failed: " + ex); }
            budget -= chunk.Length;
        }
        if (!pending.IsEmpty) ScheduleDrain();
        AfterFeed(sbBefore, altBefore);
    }

    // Keeps the viewport on the same content while scrolled up, and asks for a frame if anything changed.
    void AfterFeed(int sbBefore, bool altBefore)
    {
        var s = screen;
        if (s.AltScreen != altBefore)
        {
            scrollOffset = 0;
            selVisible = selecting = false;
        }
        else
        {
            // lines pushed into the scrollback = its growth + the oldest ones dropped to make room
            int dropped = (int)Math.Min(int.MaxValue, s.LinesDropped - droppedSeen);
            if (scrollOffset > 0) scrollOffset += s.ScrollbackCount - sbBefore + dropped;
            if (dropped > 0 && selVisible)
            {
                selAnchor.L -= dropped; selStart.L -= dropped; selEnd.L -= dropped; anchorFrom.L -= dropped; anchorTo.L -= dropped;
                if (selEnd.L < 0) selVisible = selecting = false;
                else if (selStart.L < 0) selStart = (0, 0);
            }
        }
        droppedSeen = s.LinesDropped;
        scrollOffset = Math.Clamp(scrollOffset, 0, s.ScrollbackCount);
        if (s.Version != renderedVersion) RequestRedraw();
    }

    // At most one frame per ~16 ms while output streams in.
    void RequestRedraw()
    {
        if (Environment.TickCount64 - lastFrameTicks >= 16) InvalidateVisual();
        else if (!frameTimer.IsEnabled) frameTimer.Start();
    }

    // ---------------- Size ----------------

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (finalSize != viewSize)
        {
            viewSize = finalSize;
            if (!sizedOnce) ApplySize(true, true);
            else { resizeTimer.Stop(); resizeTimer.Start(); }
        }
        return finalSize;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        metricsValid = false;
        ApplySize(false, false);
        InvalidateVisual();
    }

    // Fits the screen to the view: cols and rows from the cell size, then Screen.Resize and TerminalResized.
    void ApplySize(bool force, bool inLayout)
    {
        var s = screen;
        if (s == null || viewSize.Width <= 0 || viewSize.Height <= 0) return;
        EnsureMetrics();
        int cols = Math.Max(2, (int)Math.Floor((viewSize.Width - 2 * Pad) / cw));
        int rows = Math.Max(1, (int)Math.Floor((viewSize.Height - 2 * Pad) / ch));
        sizedOnce = true;
        bool changed = cols != s.Cols || rows != s.Rows;
        if (!changed && !force) return;
        if (changed) s.Resize(cols, rows);
        scrollOffset = Math.Clamp(scrollOffset, 0, s.ScrollbackCount);
        TerminalResized?.Invoke(cols, rows);
        if (!inLayout) InvalidateVisual();
    }

    void EnsureMetrics()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0) dpi = 1;
        if (metricsValid && dpi == ppd) return;
        ppd = dpi;
        metricsValid = true;
        var gt = fonts.Faces[0];
        double px = fontSize * ppd;
        double adv = fonts.Maps[0].TryGetValue('0', out ushort zero) && gt.AdvanceWidths.TryGetValue(zero, out double a) ? a : 0.6;
        cw = Math.Max(1, Math.Round(adv * px)) / ppd;
        double heightPx = gt.Height * px;
        double chPx = Math.Max(1, Math.Ceiling(heightPx * lineHeight - 0.01));   // extra height goes evenly above and below
        ch = chPx / ppd;
        baseline = Math.Round(gt.Baseline * px + (chPx - heightPx) / 2) / ppd;
        lineThick = Math.Max(1, Math.Round(gt.UnderlineThickness * px)) / ppd;
        underlineY = Math.Min(ch - lineThick, Math.Round((baseline - gt.UnderlinePosition * fontSize) * ppd) / ppd);
        underline2Y = underlineY + 2 * lineThick;
        if (underline2Y > ch - lineThick) { underline2Y = ch - lineThick; underlineY = underline2Y - 2 * lineThick; }
        strikeY = Math.Round((baseline - gt.StrikethroughPosition * fontSize) * ppd) / ppd;
        origin = Math.Round(Pad * ppd) / ppd;
        boldShift = new TranslateTransform(0.6 / ppd, 0);
        boldShift.Freeze();
        advances.Clear();
        fallbackCache.Clear();
    }

    // ---------------- Rendering ----------------

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? overlay : throw new ArgumentOutOfRangeException(nameof(index));

    protected override void OnRender(DrawingContext dc)
    {
        lastFrameTicks = Environment.TickCount64;
        EnsureMetrics();
        var s = screen;
        uint defFg = s != null && s.ReverseVideo ? ThemeBg : ThemeFg;
        uint defBg = s != null && s.ReverseVideo ? ThemeFg : ThemeBg;
        dc.DrawRectangle(Brush(defBg), null, new Rect(RenderSize));
        if (s == null)
        {
            if (!string.IsNullOrEmpty(placeholder))
            {
                var ft = new FormattedText(placeholder, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    fonts.Typeface, fontSize, Brush(PlaceholderColor), null, TextFormattingMode.Display, ppd);
                dc.DrawText(ft, new Point(Snap((RenderSize.Width - ft.Width) / 2), Snap((RenderSize.Height - ft.Height) / 2)));
            }
            UpdateOverlay();
            return;
        }

        renderedVersion = s.Version;
        int cols = s.Cols, rows = s.Rows, sb = s.ScrollbackCount;
        scrollOffset = Math.Clamp(scrollOffset, 0, sb);
        int top = sb - scrollOffset;
        if (rowFg.Length < cols) { rowFg = new uint[cols]; rowBg = new uint[cols]; }
        var selBrush = Brush(SelectionColor);

        for (int r = 0; r < rows; r++)
        {
            int line = top + r;
            double y = origin + r * ch;
            var cells = s.GetLine(line) ?? Array.Empty<Cell>();
            int n = Math.Min(cells.Length, cols);
            for (int c = 0; c < n; c++) Resolve(in cells[c], defFg, defBg, out rowFg[c], out rowBg[c]);

            // Background runs: adjacent cells with the same colour become one rectangle.
            int bgStart = -1;
            uint bgColor = 0;
            for (int c = 0; c <= n; c++)
            {
                uint bg = c < n ? rowBg[c] : defBg;
                if (bgStart >= 0 && bg != bgColor)
                {
                    dc.DrawRectangle(Brush(bgColor), null, new Rect(origin + bgStart * cw, y, (c - bgStart) * cw, ch));
                    bgStart = -1;
                }
                if (bgStart < 0 && c < n && bg != defBg) { bgStart = c; bgColor = bg; }
            }

            if (selVisible && line >= selStart.L && line <= selEnd.L)
            {
                int from = line == selStart.L ? selStart.C : 0;
                int to = line == selEnd.L ? Math.Min(selEnd.C, cols - 1) : cols - 1;
                if (to >= from) dc.DrawRectangle(selBrush, null, new Rect(origin + from * cw, y, (to - from + 1) * cw, ch));
            }

            DrawText(dc, cells, n, y);
        }
        UpdateOverlay();
    }

    // Text runs grouped by colour and face; blanks inside a run ride along as spaces. Characters the font lacks and
    // wide characters go through FormattedText with fallback fonts, centred in their cells.
    void DrawText(DrawingContext dc, Cell[] cells, int n, double y)
    {
        runStart = -1;
        runY = y;
        glyphBuf.Clear();
        int decoStart = -1;
        uint decoFg = 0;
        CellAttr decoKind = 0;
        for (int c = 0; c < n; c++)
        {
            ref readonly Cell cell = ref cells[c];
            var a = cell.Attr;
            uint fg = rowFg[c];
            bool hidden = (a & CellAttr.Hidden) != 0;

            var deco = hidden ? 0 : a & DecoMask;
            if (decoStart >= 0 && (deco != decoKind || fg != decoFg)) { DrawDeco(dc, decoStart, c, y, decoKind, decoFg); decoStart = -1; }
            if (decoStart < 0 && deco != 0) { decoStart = c; decoKind = deco; decoFg = fg; }

            if ((a & CellAttr.WideTail) != 0) { FlushRun(dc); continue; }
            int rune = cell.Rune;
            if (rune <= ' ' || rune == 0x7F || hidden)
            {
                if (runStart >= 0) glyphBuf.Add(fonts.Space[runFace]);
                continue;
            }
            int face = FaceOf(a);
            if ((a & CellAttr.Wide) == 0 && rune <= 0xFFFF && fonts.Maps[face].TryGetValue(rune, out ushort g))
            {
                if (runStart >= 0 && (face != runFace || fg != runFg)) FlushRun(dc);
                if (runStart < 0) { runStart = c; runFace = face; runFg = fg; }
                glyphBuf.Add(g);
                runSolid = glyphBuf.Count;
            }
            else
            {
                FlushRun(dc);
                DrawFallback(dc, rune, face, fg, origin + c * cw, y, (a & CellAttr.Wide) != 0 ? 2 : 1);
            }
        }
        FlushRun(dc);
        if (decoStart >= 0) DrawDeco(dc, decoStart, n, y, decoKind, decoFg);
    }

    void FlushRun(DrawingContext dc)
    {
        if (runStart < 0) return;
        int count = runSolid;   // trailing blanks are dropped
        if (count > 0)
        {
            var idx = new ushort[count];
            glyphBuf.CopyTo(0, idx, 0, count);
            var run = new GlyphRun(fonts.Faces[runFace], 0, false, fontSize, (float)ppd, idx,
                new Point(origin + runStart * cw, runY + baseline), Advances(count), null, null, null, null, null, null);
            var brush = Brush(runFg);
            dc.DrawGlyphRun(brush, run);
            if (fonts.Synthetic[runFace])
            {
                dc.PushTransform(boldShift);
                dc.DrawGlyphRun(brush, run);
                dc.Pop();
            }
        }
        runStart = -1;
        runSolid = 0;
        glyphBuf.Clear();
    }

    void DrawDeco(DrawingContext dc, int from, int to, double y, CellAttr kind, uint fg)
    {
        var brush = Brush(fg);
        double x = origin + from * cw, w = (to - from) * cw;
        if ((kind & (CellAttr.Underline | CellAttr.DoubleUnderline)) != 0) dc.DrawRectangle(brush, null, new Rect(x, y + underlineY, w, lineThick));
        if ((kind & CellAttr.DoubleUnderline) != 0) dc.DrawRectangle(brush, null, new Rect(x, y + underline2Y, w, lineThick));
        if ((kind & CellAttr.Strike) != 0) dc.DrawRectangle(brush, null, new Rect(x, y + strikeY, w, lineThick));
    }

    void DrawFallback(DrawingContext dc, int rune, int face, uint fg, double x, double y, int cells)
    {
        var key = (rune, fg, face);
        double width = cells * cw;
        if (!fallbackCache.TryGetValue(key, out var ft))
        {
            if (fallbackCache.Count > 4096) fallbackCache.Clear();
            if (rune < 0 || rune > 0x10FFFF || (rune >= 0xD800 && rune <= 0xDFFF)) rune = 0xFFFD;
            var typeface = new Typeface(TermFonts.Fallback, (face & 2) != 0 ? FontStyles.Italic : FontStyles.Normal,
                (face & 1) != 0 ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            ft = new FormattedText(char.ConvertFromUtf32(rune), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, fontSize, Brush(fg), null, TextFormattingMode.Display, ppd);
            double w = ft.WidthIncludingTrailingWhitespace;
            if (w > width * 1.1) ft.SetFontSize(fontSize * width / w);   // keep oversized glyphs inside their cells
            fallbackCache[key] = ft;
        }
        dc.DrawText(ft, new Point(x + Snap((width - ft.WidthIncludingTrailingWhitespace) / 2), y + Snap((ch - ft.Height) / 2)));
    }

    // Cursor and scrollbar live on a child visual so blinking and hovering don't rebuild the text.
    void UpdateOverlay()
    {
        using var dc = overlay.RenderOpen();
        var s = screen;
        if (s == null || !metricsValid) return;
        int cols = s.Cols, rows = s.Rows, sb = s.ScrollbackCount;

        if (scrollOffset == 0 && s.CursorVisible && s.CursorY >= 0 && s.CursorY < rows)
        {
            uint defFg = s.ReverseVideo ? ThemeBg : ThemeFg, defBg = s.ReverseVideo ? ThemeFg : ThemeBg;
            int cx = Math.Clamp(s.CursorX, 0, cols - 1), cy = s.CursorY;
            var cells = s.GetLine(sb + cy) ?? Array.Empty<Cell>();
            if (cx > 0 && cx < cells.Length && (cells[cx].Attr & CellAttr.WideTail) != 0) cx--;
            var cell = cx < cells.Length ? cells[cx] : Cell.Blank;
            Resolve(in cell, defFg, defBg, out uint fg, out uint bg);
            double x = origin + cx * cw, y = origin + cy * ch, w = ((cell.Attr & CellAttr.Wide) != 0 ? 2 : 1) * cw;
            double thick = Math.Max(1, Math.Round(ppd * 2)) / ppd;
            bool focused = IsKeyboardFocused;
            var shape = s.CursorStyleSet ? s.CursorShape : ownCursor;
            // over default-coloured text the cursor takes the theme's accent, with the glyph under it in the background colour
            if (cell.Fg == TermColor.Default && (cell.Attr & CellAttr.Inverse) == 0 && !s.ReverseVideo) { fg = CursorColor; bg = ThemeBg; }
            var brush = Brush(fg);
            if (!focused && shape == CursorShape.Block)
            {
                double t = lineThick;
                dc.DrawRectangle(brush, null, new Rect(x, y, w, t));
                dc.DrawRectangle(brush, null, new Rect(x, y + ch - t, w, t));
                dc.DrawRectangle(brush, null, new Rect(x, y, t, ch));
                dc.DrawRectangle(brush, null, new Rect(x + w - t, y, t, ch));
            }
            else if (!focused || !cursorBlinks || !s.CursorBlink || blinkOn)
            {
                switch (shape)
                {
                    case CursorShape.Underline: dc.DrawRectangle(brush, null, new Rect(x, y + ch - thick, w, thick)); break;
                    case CursorShape.Bar: dc.DrawRectangle(brush, null, new Rect(x, y, thick, ch)); break;
                    default:
                        dc.DrawRectangle(brush, null, new Rect(x, y, w, ch));
                        DrawGlyph(dc, in cell, bg, x, y);
                        break;
                }
            }
        }

        if (sb > 0 && (scrollOffset > 0 || IsMouseOver || thumbDrag) && GetThumb(out var thumb, out _, out _))
            dc.DrawRoundedRectangle(Brush(thumbDrag || thumbHot ? 0x59FFFFFFu : 0x2EFFFFFFu), null, thumb, 3, 3);
    }

    void DrawGlyph(DrawingContext dc, in Cell cell, uint color, double x, double y)
    {
        int rune = cell.Rune;
        if (rune <= ' ' || (cell.Attr & CellAttr.Hidden) != 0) return;
        int face = FaceOf(cell.Attr);
        if ((cell.Attr & CellAttr.Wide) == 0 && rune <= 0xFFFF && fonts.Maps[face].TryGetValue(rune, out ushort g))
        {
            var run = new GlyphRun(fonts.Faces[face], 0, false, fontSize, (float)ppd, new[] { g },
                new Point(x, y + baseline), Advances(1), null, null, null, null, null, null);
            dc.DrawGlyphRun(Brush(color), run);
        }
        else DrawFallback(dc, rune, face, color, x, y, (cell.Attr & CellAttr.Wide) != 0 ? 2 : 1);
    }

    // Effective colours of a cell: bold brightens 0-7, inverse swaps, faint blends 60 % towards the background.
    static void Resolve(in Cell cell, uint defFg, uint defBg, out uint fg, out uint bg)
    {
        var a = cell.Attr;
        int f = cell.Fg;
        if ((a & CellAttr.Bold) != 0 && f >= 0 && f < 8) f += 8;
        fg = f == TermColor.Default ? defFg : ColorOf(f, defFg);
        bg = cell.Bg == TermColor.Default ? defBg : ColorOf(cell.Bg, defBg);
        if ((a & CellAttr.Inverse) != 0) (fg, bg) = (bg, fg);
        if ((a & CellAttr.Faint) != 0) fg = Mix(fg, bg, 0.6);
    }

    static uint ColorOf(int c, uint fallback) =>
        TermColor.IsRgb(c) ? 0xFF000000u | (uint)(c & 0xFFFFFF) : c >= 0 && c < 256 ? Palette[c] : fallback;

    static uint Mix(uint a, uint b, double t)
    {
        uint Ch(int shift) => (uint)Math.Round(((a >> shift) & 0xFF) * t + ((b >> shift) & 0xFF) * (1 - t)) << shift;
        return 0xFF000000u | Ch(16) | Ch(8) | Ch(0);
    }

    static int FaceOf(CellAttr a) => ((a & CellAttr.Bold) != 0 ? 1 : 0) | ((a & CellAttr.Italic) != 0 ? 2 : 0);

    double Snap(double v) => Math.Round(v * ppd) / ppd;

    double[] Advances(int count)
    {
        if (!advances.TryGetValue(count, out var list))
        {
            list = new double[count];
            Array.Fill(list, cw);
            advances[count] = list;
        }
        return list;
    }

    SolidColorBrush Brush(uint c)
    {
        if (!brushes.TryGetValue(c, out var b))
        {
            b = new SolidColorBrush(Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c));
            b.Freeze();
            brushes[c] = b;
        }
        return b;
    }

    static uint Hex(string s)
    {
        uint v = uint.Parse(s.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return s.Length <= 7 ? 0xFF000000u | v : v;
    }

    static uint[] BuildPalette(bool dark = true)
    {
        var p = new uint[256];
        string[] ansi = dark
            ? new[]
            {
                "#3A3A42", "#E8646F", "#8FCF7F", "#E6C07B", "#6BA6F0", "#C390E8", "#5EC4CF", "#C9C9D0",
                "#6C6C76", "#F27F89", "#A8E39B", "#F2D592", "#8DBFF7", "#D7AAF5", "#80D8E0", "#F4F4F5",
            }
            : new[]
            {   // light backgrounds: "white" and "bright white" turn dark so they stay readable
                "#1E1E22", "#C4313B", "#2E8B3A", "#9A6B00", "#1F5FBF", "#8A3FB8", "#11808C", "#6E6E78",
                "#5C5C66", "#D9434D", "#3A9E48", "#B07D00", "#2F73D9", "#9F52CC", "#1795A3", "#1C1C1E",
            };
        for (int i = 0; i < 16; i++) p[i] = Hex(ansi[i]);
        int[] steps = { 0, 95, 135, 175, 215, 255 };
        for (int i = 16; i < 232; i++)
        {
            int n = i - 16;
            p[i] = 0xFF000000u | (uint)(steps[n / 36] << 16) | (uint)(steps[n / 6 % 6] << 8) | (uint)steps[n % 6];
        }
        for (int i = 232; i < 256; i++)
        {
            uint v = (uint)(8 + (i - 232) * 10);
            p[i] = 0xFF000000u | (v << 16) | (v << 8) | v;
        }
        return p;
    }

    // ---------------- Scrolling ----------------

    void SetOffset(int value)
    {
        int max = screen?.ScrollbackCount ?? 0;
        value = Math.Clamp(value, 0, max);
        if (value == scrollOffset) return;
        scrollOffset = value;
        InvalidateVisual();
    }

    bool GetThumb(out Rect thumb, out double trackTop, out double trackH)
    {
        thumb = Rect.Empty;
        trackTop = 4;
        trackH = Math.Max(0, RenderSize.Height - 8);
        var s = screen;
        int sb = s?.ScrollbackCount ?? 0;
        if (sb <= 0 || trackH <= 0) return false;
        double h = Math.Clamp(trackH * s.Rows / (sb + s.Rows), Math.Min(24, trackH), trackH);
        double frac = (sb - scrollOffset) / (double)sb;
        thumb = new Rect(RenderSize.Width - 9, trackTop + (trackH - h) * frac, 6, h);
        return true;
    }

    bool OverScrollbar(Point p) => (screen?.ScrollbackCount ?? 0) > 0 && p.X >= RenderSize.Width - 14;

    void DragThumb(Point p)
    {
        if (!GetThumb(out var thumb, out double trackTop, out double trackH)) return;
        int sb = screen.ScrollbackCount;
        double range = trackH - thumb.Height;
        double frac = range <= 0 ? 1 : Math.Clamp((p.Y - thumbGrab - trackTop) / range, 0, 1);
        SetOffset(sb - (int)Math.Round(frac * sb));
        UpdateOverlay();
    }

    // ---------------- Keyboard ----------------

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed or Key.LeftShift or Key.RightShift
            or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
        var mods = Keyboard.Modifiers;
        if (HandleShortcut(key, mods)) { e.Handled = true; return; }
        var s = screen;
        if (s == null) return;
        if (key == Key.F4 && (mods & ModifierKeys.Alt) != 0) return;   // leave Alt+F4 to the window
        if (key == Key.Escape && mods == ModifierKeys.None && selVisible) { ClearSelection(); e.Handled = true; return; }
        var seq = TerminalInput.EncodeKey(key, mods, s.AppCursorKeys);
        if (seq != null) { UserInput(seq); e.Handled = true; }
    }

    // Clipboard, zoom and scrollback keys that the terminal keeps for itself.
    bool HandleShortcut(Key key, ModifierKeys mods)
    {
        bool ctrl = (mods & ModifierKeys.Control) != 0, shift = (mods & ModifierKeys.Shift) != 0, alt = (mods & ModifierKeys.Alt) != 0;
        if (ctrl && !alt)
        {
            switch (key)
            {
                case Key.C when shift: Copy(); return true;
                case Key.C when HasSelection: Copy(); ClearSelection(); return true;
                case Key.V: Paste(); return true;
                case Key.A when shift: SelectAll(); return true;
                case Key.OemPlus or Key.Add: FontSize += 1; return true;
                case Key.OemMinus or Key.Subtract when !shift: FontSize -= 1; return true;
                case Key.D0 or Key.NumPad0 when !shift: FontSize = DefaultFontSize; return true;
            }
        }
        if (shift && !ctrl && !alt)
        {
            if (key == Key.Insert) { Paste(); return true; }
            if ((key == Key.PageUp || key == Key.PageDown) && screen != null && !screen.AltScreen)
            {
                ScrollBy((key == Key.PageUp ? 1 : -1) * Math.Max(1, screen.Rows - 1));
                return true;
            }
        }
        return false;
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || screen == null) return;
        string text = e.Text;
        if (string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(e.SystemText)) text = "\u001b" + e.SystemText;   // Alt+key
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length == 1 && char.IsControl(text[0])) return;   // control keys are sent from OnPreviewKeyDown
        UserInput(text);
        e.Handled = true;
    }

    // Typing or pasting returns to the live screen, drops the selection and shows the cursor solid.
    void UserInput(string text)
    {
        ResetBlink();
        if (selVisible || selecting || scrollOffset != 0)
        {
            selVisible = selecting = false;
            scrollOffset = 0;
            InvalidateVisual();
        }
        Input?.Invoke(text);
    }

    void ResetBlink()
    {
        blinkOn = true;
        if (blinkTimer.IsEnabled) { blinkTimer.Stop(); blinkTimer.Start(); }
        UpdateOverlay();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (screen?.FocusEvents == true) Input?.Invoke("\u001b[I");
        blinkOn = true;
        blinkTimer.Start();
        UpdateOverlay();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        if (screen?.FocusEvents == true) Input?.Invoke("\u001b[O");
        blinkTimer.Stop();
        blinkOn = true;
        UpdateOverlay();
    }

    // ---------------- Mouse ----------------

    bool Reporting(ModifierKeys mods) => screen != null && screen.Mouse != MouseTracking.Off && (mods & ModifierKeys.Shift) == 0;

    (int Col, int Row) ScreenCell(Point p)
    {
        var s = screen;
        int col = (int)Math.Floor((p.X - origin) / cw), row = (int)Math.Floor((p.Y - origin) / ch);
        return (Math.Clamp(col, 0, Math.Max(0, s.Cols - 1)), Math.Clamp(row, 0, Math.Max(0, s.Rows - 1)));
    }

    (int L, int C) HitCell(Point p)
    {
        var (col, row) = ScreenCell(p);
        return (screen.ScrollbackCount - scrollOffset + row, col);
    }

    void Report(int button, bool release, bool motion, Point p)
    {
        var s = screen;
        var (col, row) = ScreenCell(p);
        var mods = s.Mouse == MouseTracking.X10 ? ModifierKeys.None : Keyboard.Modifiers & ~ModifierKeys.Shift;
        var seq = TerminalInput.EncodeMouse(button, release, motion, mods, col, row, s.SgrMouse);
        if (seq != null) Input?.Invoke(seq);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        var s = screen;
        if (s == null || !metricsValid) return;
        var p = e.GetPosition(this);
        lastMouse = p;
        var mods = Keyboard.Modifiers;
        e.Handled = true;

        if (e.ChangedButton == MouseButton.Left && OverScrollbar(p) && GetThumb(out var thumb, out _, out _))
        {
            thumbDrag = true;
            thumbGrab = p.Y >= thumb.Top && p.Y <= thumb.Bottom ? p.Y - thumb.Top : thumb.Height / 2;
            CaptureMouse();
            DragThumb(p);
            return;
        }

        if (Reporting(mods))
        {
            int b = e.ChangedButton switch { MouseButton.Left => 0, MouseButton.Middle => 1, MouseButton.Right => 2, _ => -1 };
            if (b < 0) return;
            Report(b, false, false, p);
            pressedButton = b;
            lastReportCell = ScreenCell(p);
            CaptureMouse();
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            var pos = HitCell(p);
            if (e.ClickCount >= 3) StartSelection(pos, 2);
            else if (e.ClickCount == 2) StartSelection(pos, 1);
            else if ((mods & ModifierKeys.Shift) != 0 && selVisible) { selecting = true; UpdateSelection(pos); }
            else { selVisible = false; StartSelection(pos, 0); }
            CaptureMouse();
            InvalidateVisual();
        }
        else if (e.ChangedButton == MouseButton.Right)
        {
            if (HasSelection) { Copy(); ClearSelection(); }
            else ShowMenu();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        lastMouse = p;
        if (thumbDrag) { DragThumb(p); return; }
        var s = screen;
        if (s == null || !metricsValid) return;

        bool hot = OverScrollbar(p);
        if (hot != thumbHot)
        {
            thumbHot = hot;
            Cursor = hot ? Cursors.Arrow : Cursors.IBeam;
            UpdateOverlay();
        }

        if (pressedButton >= 0 || (s.Mouse == MouseTracking.AnyEvent && Reporting(Keyboard.Modifiers)))
        {
            if (s.Mouse == MouseTracking.AnyEvent || (s.Mouse == MouseTracking.ButtonEvent && pressedButton >= 0))
            {
                var cell = ScreenCell(p);
                if (cell != lastReportCell)
                {
                    lastReportCell = cell;
                    Report(pressedButton >= 0 ? pressedButton : 3, false, true, p);
                }
            }
            return;
        }

        if (selecting && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateSelection(HitCell(p));
            InvalidateVisual();
            bool outside = p.Y < origin || p.Y > origin + s.Rows * ch;
            if (outside && !autoScrollTimer.IsEnabled) autoScrollTimer.Start();
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        var p = e.GetPosition(this);
        if (thumbDrag) { thumbDrag = false; ReleaseMouseCapture(); UpdateOverlay(); return; }
        if (pressedButton >= 0)
        {
            int b = e.ChangedButton switch { MouseButton.Left => 0, MouseButton.Middle => 1, MouseButton.Right => 2, _ => -1 };
            if (b != pressedButton) return;
            if (screen != null && screen.Mouse != MouseTracking.X10 && screen.Mouse != MouseTracking.Off) Report(b, true, false, p);
            pressedButton = -1;
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }
        if (selecting && e.ChangedButton == MouseButton.Left)
        {
            selecting = false;
            autoScrollTimer.Stop();
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        selecting = thumbDrag = false;
        pressedButton = -1;
        autoScrollTimer.Stop();
    }

    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); UpdateOverlay(); }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        thumbHot = false;
        UpdateOverlay();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        e.Handled = true;
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) != 0) { FontSize += e.Delta > 0 ? 1 : -1; return; }
        var s = screen;
        if (s == null || !metricsValid) return;
        wheelAccum += e.Delta;
        int notches = wheelAccum / 120;   // touchpads send fractions of a notch
        if (notches == 0) return;
        wheelAccum -= notches * 120;
        bool up = notches > 0;
        int count = Math.Abs(notches);
        if (Reporting(mods))
        {
            var p = e.GetPosition(this);
            for (int i = 0; i < count; i++) Report(up ? 64 : 65, false, false, p);
        }
        else if (s.AltScreen && s.Mouse == MouseTracking.Off && (mods & ModifierKeys.Shift) == 0)
        {
            // Full-screen apps without mouse support (less, man) scroll with arrow keys, like other terminals do.
            var arrow = TerminalInput.EncodeKey(up ? Key.Up : Key.Down, ModifierKeys.None, s.AppCursorKeys);
            var sb = new StringBuilder();
            for (int i = 0; i < 3 * count; i++) sb.Append(arrow);
            Input?.Invoke(sb.ToString());
        }
        else ScrollBy((up ? 3 : -3) * count);
    }

    void AutoScroll()
    {
        var s = screen;
        if (!selecting || s == null) { autoScrollTimer.Stop(); return; }
        double topEdge = origin, bottomEdge = origin + s.Rows * ch;
        int lines = 0;
        if (lastMouse.Y < topEdge) lines = 1 + (int)((topEdge - lastMouse.Y) / ch);
        else if (lastMouse.Y > bottomEdge) lines = -(1 + (int)((lastMouse.Y - bottomEdge) / ch));
        if (lines == 0) { autoScrollTimer.Stop(); return; }
        ScrollBy(Math.Clamp(lines, -10, 10));
        UpdateSelection(HitCell(lastMouse));
        InvalidateVisual();
    }

    void ShowMenu()
    {
        var menu = new ContextMenu { PlacementTarget = this };
        MenuItem Item(string header, string gesture, bool enabled, Action action)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        Item("Copy", "Ctrl+Shift+C", HasSelection, Copy);
        Item("Paste", "Ctrl+V", true, Paste);
        Item("Select all", "Ctrl+Shift+A", screen != null, SelectAll);
        menu.IsOpen = true;
    }

    // ---------------- Selection ----------------

    static int Cmp((int L, int C) a, (int L, int C) b) => a.L != b.L ? a.L.CompareTo(b.L) : a.C.CompareTo(b.C);

    void StartSelection((int L, int C) pos, int mode)
    {
        selMode = mode;
        selAnchor = pos;
        selecting = true;
        if (mode == 1) (anchorFrom, anchorTo) = WordAt(pos);
        else if (mode == 2)
        {
            var (first, last) = LogicalLine(pos.L);
            anchorFrom = (first, 0);
            anchorTo = (last, LineEndCol(last));
        }
        if (mode != 0) selVisible = true;
        UpdateSelection(pos);
    }

    void UpdateSelection((int L, int C) pos)
    {
        switch (selMode)
        {
            case 1:
                var (from, to) = WordAt(pos);
                if (Cmp(pos, anchorFrom) < 0) { selStart = from; selEnd = anchorTo; }
                else { selStart = anchorFrom; selEnd = Cmp(to, anchorTo) > 0 ? to : anchorTo; }
                break;
            case 2:
                var (first, last) = LogicalLine(pos.L);
                if (pos.L < anchorFrom.L) { selStart = (first, 0); selEnd = anchorTo; }
                else { selStart = anchorFrom; selEnd = last > anchorTo.L ? (last, LineEndCol(last)) : anchorTo; }
                break;
            default:
                if (Cmp(pos, selAnchor) < 0) { selStart = pos; selEnd = selAnchor; }
                else { selStart = selAnchor; selEnd = pos; }
                if (pos != selAnchor) selVisible = true;
                break;
        }
    }

    ((int L, int C), (int L, int C)) WordAt((int L, int C) pos)
    {
        var cells = LineAt(pos.L);
        if (pos.C >= cells.Length) return (pos, pos);
        var (start, end) = TerminalInput.WordBounds(cells, pos.C);
        return ((pos.L, start), (pos.L, end));
    }

    (int First, int Last) LogicalLine(int line)
    {
        var s = screen;
        int total = s.ScrollbackCount + s.Rows;
        int first = line, last = line;
        while (first > 0 && s.IsWrapped(first - 1)) first--;
        while (last < total - 1 && s.IsWrapped(last)) last++;
        return (first, last);
    }

    int LineEndCol(int line) => Math.Max(screen.Cols, LineAt(line).Length) - 1;

    Cell[] LineAt(int line)
    {
        var s = screen;
        if (line < 0 || line >= s.ScrollbackCount + s.Rows) return Array.Empty<Cell>();
        return s.GetLine(line) ?? Array.Empty<Cell>();
    }
}

// One terminal font in four faces, loaded once per family. The default is Cascadia Mono (else Consolas). A missing bold
// face is drawn twice with a small offset; a missing italic face falls back to the upright one.
sealed class TermFonts
{
    public static readonly FontFamily Fallback = new("Cascadia Mono, Segoe UI Emoji, Segoe UI Symbol, Microsoft YaHei, Malgun Gothic");
    static readonly ConcurrentDictionary<string, TermFonts> loaded = new(StringComparer.OrdinalIgnoreCase);
    public static readonly TermFonts Default = LoadDefault();

    public readonly FontFamily Family;
    public readonly Typeface Typeface;
    public readonly GlyphTypeface[] Faces = new GlyphTypeface[4];   // regular, bold, italic, bold italic
    public readonly IDictionary<int, ushort>[] Maps = new IDictionary<int, ushort>[4];
    public readonly ushort[] Space = new ushort[4];
    public readonly bool[] Synthetic = new bool[4];

    // The font with this name, or the default when it's blank, not installed or not fixed-width (cells need one width).
    public static TermFonts For(string name) => string.IsNullOrWhiteSpace(name) ? Default : loaded.GetOrAdd(name.Trim(), n =>
    {
        var family = Fonts.SystemFontFamilies.FirstOrDefault(f => string.Equals(f.Source, n, StringComparison.OrdinalIgnoreCase));
        return family != null && FixedWidth(family) is GlyphTypeface regular ? new TermFonts(family, regular) : Default;
    });

    // Every installed fixed-width font. It opens each font file, so call it off the UI thread.
    public static List<string> FixedWidthNames() =>
        Fonts.SystemFontFamilies.Where(f => FixedWidth(f) != null).Select(f => f.Source).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    // The regular face when letters, digits and the space are all equally wide, else null.
    static GlyphTypeface FixedWidth(FontFamily family)
    {
        try
        {
            var g = Regular(family);
            if (g == null || g.Symbol) return null;
            double width = 0;
            foreach (char c in "0iWm. ")
            {
                if (!g.CharacterToGlyphMap.TryGetValue(c, out ushort glyph)) return null;
                double w = g.AdvanceWidths[glyph];
                if (width == 0) width = w;
                if (w <= 0 || Math.Abs(w - width) > 0.001) return null;
            }
            return g;
        }
        catch { return null; }   // a damaged font file: not offered
    }

    static TermFonts LoadDefault()
    {
        foreach (var name in new[] { "Cascadia Mono", "Consolas", "Courier New" })
        {
            var family = new FontFamily(name);
            if (family.FamilyTypefaces.Count > 0 && Regular(family) is GlyphTypeface regular) return new TermFonts(family, regular);
        }
        throw new InvalidOperationException("No monospace font found for the terminal.");
    }

    static GlyphTypeface Regular(FontFamily family) => Find(family, false, false)
        ?? (new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var g) ? g : null);

    TermFonts(FontFamily family, GlyphTypeface regular)
    {
        Family = family;
        Faces[0] = regular;
        Typeface = new Typeface(Family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var bold = Find(Family, true, false);
        Faces[1] = bold ?? Faces[0];
        Synthetic[1] = bold == null;
        Faces[2] = Find(Family, false, true) ?? Faces[0];
        var boldItalic = Find(Family, true, true);
        Faces[3] = boldItalic ?? (Faces[2] != Faces[0] ? Faces[2] : Faces[1]);
        Synthetic[3] = boldItalic == null && (Faces[2] != Faces[0] || bold == null);
        for (int i = 0; i < 4; i++)
        {
            Maps[i] = Faces[i].CharacterToGlyphMap;
            Space[i] = Maps[i].TryGetValue(' ', out ushort sp) ? sp : (ushort)0;
        }
    }

    // A real (not simulated) face of the family, preferring the weight closest to Bold or Regular.
    static GlyphTypeface Find(FontFamily family, bool bold, bool italic)
    {
        GlyphTypeface best = null;
        int bestScore = int.MaxValue;
        int target = bold ? 700 : 400;
        foreach (var face in family.FamilyTypefaces)
        {
            if ((face.Style != FontStyles.Normal) != italic || face.Stretch != FontStretches.Normal) continue;
            int weight = face.Weight.ToOpenTypeWeight();
            if (bold ? weight < 600 : weight >= 600) continue;
            int score = Math.Abs(weight - target);
            if (score >= bestScore) continue;
            if (!new Typeface(family, face.Style, face.Weight, face.Stretch).TryGetGlyphTypeface(out var g)) continue;
            if (g.StyleSimulations != StyleSimulations.None) continue;
            best = g;
            bestScore = score;
        }
        return best;
    }
}

// Pure encoders for the view: keys, pasted text and mouse reports as VT sequences, and word boundaries for selection.
internal static class TerminalInput
{
    const string Esc = "\u001b";

    // The sequence a key sends, or null when the key produces ordinary text (OnTextInput sends that) or isn't ours.
    internal static string EncodeKey(Key key, ModifierKeys mods, bool appCursor)
    {
        bool shift = (mods & ModifierKeys.Shift) != 0, alt = (mods & ModifierKeys.Alt) != 0, ctrl = (mods & ModifierKeys.Control) != 0;
        int m = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);   // xterm modifier parameter
        string prefix = alt ? Esc : "";
        switch (key)
        {
            case Key.Enter: return prefix + "\r";
            case Key.Back: return prefix + (ctrl ? "\b" : "\u007f");
            case Key.Tab: return ctrl ? null : shift ? Esc + "[Z" : prefix + "\t";
            case Key.Escape: return prefix + Esc;
            case Key.Up: return Cursor('A', m, appCursor);
            case Key.Down: return Cursor('B', m, appCursor);
            case Key.Right: return Cursor('C', m, appCursor);
            case Key.Left: return Cursor('D', m, appCursor);
            case Key.Home: return Cursor('H', m, appCursor);
            case Key.End: return Cursor('F', m, appCursor);
            case Key.Insert: return Tilde(2, m);
            case Key.Delete: return Tilde(3, m);
            case Key.PageUp: return Tilde(5, m);
            case Key.PageDown: return Tilde(6, m);
            case Key.F1: return Ss3('P', m);
            case Key.F2: return Ss3('Q', m);
            case Key.F3: return Ss3('R', m);
            case Key.F4: return Ss3('S', m);
            case Key.F5: return Tilde(15, m);
            case Key.F6: return Tilde(17, m);
            case Key.F7: return Tilde(18, m);
            case Key.F8: return Tilde(19, m);
            case Key.F9: return Tilde(20, m);
            case Key.F10: return Tilde(21, m);
            case Key.F11: return Tilde(23, m);
            case Key.F12: return Tilde(24, m);
            case Key.Space: return ctrl && !alt ? "\0" : null;
        }
        if (ctrl && alt) return null;   // AltGr on European layouts: let the typed character through
        if (key >= Key.A && key <= Key.Z)
        {
            char letter = (char)('a' + (key - Key.A));
            if (ctrl) return ((char)(letter - 'a' + 1)).ToString();
            if (alt) return Esc + (shift ? char.ToUpperInvariant(letter) : letter);
            return null;
        }
        if (ctrl)
        {
            switch (key)
            {
                case Key.D2: return "\0";                         // Ctrl+@
                case Key.OemOpenBrackets: return Esc;             // Ctrl+[
                case Key.Oem5: return "\u001c";                   // Ctrl+\
                case Key.OemCloseBrackets: return "\u001d";       // Ctrl+]
                case Key.D6: return "\u001e";                     // Ctrl+^
                case Key.OemMinus or Key.Oem2: return "\u001f";   // Ctrl+_ and Ctrl+/
            }
        }
        return null;
    }

    static string Cursor(char c, int m, bool app) => m == 1 ? (app ? Esc + "O" : Esc + "[") + c : $"{Esc}[1;{m}{c}";
    static string Ss3(char c, int m) => m == 1 ? Esc + "O" + c : $"{Esc}[1;{m}{c}";
    static string Tilde(int n, int m) => m == 1 ? $"{Esc}[{n}~" : $"{Esc}[{n};{m}~";

    // Pasted text: line ends become CR, other control characters go (so a paste can't end bracketed mode or inject
    // escapes), tabs stay; wrapped in ESC[200~ ... ESC[201~ when the app asked for bracketed paste.
    internal static string PrepareText(string text, bool bracketed)
    {
        var sb = new StringBuilder(text.Length + 12);
        if (bracketed) sb.Append(Esc).Append("[200~");
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                sb.Append('\r');
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (c == '\n') sb.Append('\r');
            else if (c == '\t') sb.Append('\t');
            else if (c < 0x20 || c == 0x7F || (c >= 0x80 && c < 0xA0)) continue;
            else sb.Append(c);
        }
        if (bracketed) sb.Append(Esc).Append("[201~");
        return sb.ToString();
    }

    // A mouse report: button 0-2 (left, middle, right), 3 for motion with no button, 64/65 for the wheel; 0-based cell.
    // SGR is ESC[<b;x;yM (m on release); legacy is ESC[M plus three bytes offset by 32, so cells past 223 can't be sent.
    internal static string EncodeMouse(int button, bool release, bool motion, ModifierKeys mods, int col, int row, bool sgr)
    {
        int cb = button;
        if ((mods & ModifierKeys.Shift) != 0) cb |= 4;
        if ((mods & ModifierKeys.Alt) != 0) cb |= 8;
        if ((mods & ModifierKeys.Control) != 0) cb |= 16;
        if (motion) cb |= 32;
        if (sgr) return $"{Esc}[<{cb};{col + 1};{row + 1}{(release ? 'm' : 'M')}";
        if (release) cb |= 3;
        int x = col + 1 + 32, y = row + 1 + 32;
        // the report goes out as UTF-8, so a coordinate byte above 127 would arrive as two bytes: report nothing there
        if (x > 127 || y > 127 || col < 0 || row < 0) return null;
        return Esc + "[M" + (char)(32 + cb) + (char)x + (char)y;
    }

    // Letters, digits and the characters of paths and URLs count as word characters for double-click selection.
    internal static bool IsWordChar(int rune)
    {
        if (rune is '_' or '-' or '.' or '/' or '\\' or ':' or '~') return true;
        return Rune.IsValid(rune) && Rune.IsLetterOrDigit(new Rune(rune));
    }

    // The inclusive cell range of the word (or run of blanks, or single symbol) under a column.
    internal static (int Start, int End) WordBounds(Cell[] cells, int col)
    {
        int n = cells.Length;
        if (n == 0) return (col, col);
        col = Math.Clamp(col, 0, n - 1);
        if ((cells[col].Attr & CellAttr.WideTail) != 0 && col > 0) col--;
        int kind = Kind(cells, col);
        if (kind == 2)
        {
            int end = col + 1 < n && (cells[col + 1].Attr & CellAttr.WideTail) != 0 ? col + 1 : col;
            return (col, end);
        }
        int s = col, e = col;
        while (s > 0 && Kind(cells, s - 1) == kind) s--;
        while (e < n - 1 && Kind(cells, e + 1) == kind) e++;
        return (s, e);
    }

    // 0 blank, 1 word character, 2 other; the tail of a wide character takes its head's kind.
    static int Kind(Cell[] cells, int i)
    {
        while (i > 0 && (cells[i].Attr & CellAttr.WideTail) != 0) i--;
        int r = cells[i].Rune;
        return r <= ' ' ? 0 : IsWordChar(r) ? 1 : 2;
    }
}
