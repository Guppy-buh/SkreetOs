// Checks for the terminal view (Phase 4): the pure key, paste, mouse and word encoders, then a real render of a fake
// screen on an STA thread (pixels drawn, output queue, viewport anchoring, selection) and the time a 200x60 frame takes.
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

static class TerminalViewTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Terminal view: " + message);
    }

    public static void Run()
    {
        Keys();
        Paste();
        Mouse();
        Words();
        Exception error = null;
        var thread = new Thread(() =>
        {
            try { Render(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is InvalidOperationException) throw error;
        if (error != null) throw new InvalidOperationException("Terminal view render: " + error, error);
    }

    static void Keys()
    {
        string K(Key k, ModifierKeys m = ModifierKeys.None, bool app = false) => TerminalInput.EncodeKey(k, m, app);
        Check(K(Key.Enter) == "\r", "Enter");
        Check(K(Key.Back) == "\u007f" && K(Key.Back, ModifierKeys.Control) == "\b", "Backspace");
        Check(K(Key.Tab) == "\t" && K(Key.Tab, ModifierKeys.Shift) == "\u001b[Z" && K(Key.Tab, ModifierKeys.Control) == null, "Tab");
        Check(K(Key.Escape) == "\u001b", "Escape");
        Check(K(Key.Up) == "\u001b[A" && K(Key.Up, app: true) == "\u001bOA", "Arrows normal and application mode");
        Check(K(Key.Right, ModifierKeys.Control) == "\u001b[1;5C", "Ctrl+Right");
        Check(K(Key.Left, ModifierKeys.Shift | ModifierKeys.Alt) == "\u001b[1;4D", "Shift+Alt+Left");
        Check(K(Key.Home) == "\u001b[H" && K(Key.End, app: true) == "\u001bOF", "Home/End");
        Check(K(Key.Delete) == "\u001b[3~" && K(Key.PageUp, ModifierKeys.Control) == "\u001b[5;5~" && K(Key.Insert) == "\u001b[2~", "Tilde keys");
        Check(K(Key.F1) == "\u001bOP" && K(Key.F4, ModifierKeys.Shift) == "\u001b[1;2S", "F1-F4");
        Check(K(Key.F5) == "\u001b[15~" && K(Key.F12) == "\u001b[24~" && K(Key.F5, ModifierKeys.Control) == "\u001b[15;5~", "F5-F12");
        Check(K(Key.A, ModifierKeys.Control) == "\u0001" && K(Key.C, ModifierKeys.Control) == "\u0003", "Ctrl+letter");
        Check(K(Key.Space, ModifierKeys.Control) == "\0" && K(Key.D2, ModifierKeys.Control | ModifierKeys.Shift) == "\0", "Ctrl+Space / Ctrl+@");
        Check(K(Key.OemOpenBrackets, ModifierKeys.Control) == "\u001b" && K(Key.Oem5, ModifierKeys.Control) == "\u001c"
              && K(Key.OemCloseBrackets, ModifierKeys.Control) == "\u001d" && K(Key.OemMinus, ModifierKeys.Control | ModifierKeys.Shift) == "\u001f", "Ctrl+symbols");
        Check(K(Key.X, ModifierKeys.Alt) == "\u001bx" && K(Key.X, ModifierKeys.Alt | ModifierKeys.Shift) == "\u001bX", "Alt+letter");
        Check(K(Key.Enter, ModifierKeys.Alt) == "\u001b\r", "Alt+Enter");
        Check(K(Key.A) == null && K(Key.D1) == null && K(Key.Space) == null, "Plain text is left to TextInput");
        Check(K(Key.Q, ModifierKeys.Control | ModifierKeys.Alt) == null, "AltGr passes through");
    }

    static void Paste()
    {
        Check(TerminalInput.PrepareText("a\r\nb\nc\rd", false) == "a\rb\rc\rd", "Paste line endings");
        Check(TerminalInput.PrepareText("x\ty\u0007z", false) == "x\tyz", "Paste keeps tabs, drops controls");
        Check(TerminalInput.PrepareText("x\u001b[201~y", true) == "\u001b[200~x[201~y\u001b[201~", "Bracketed paste can't be escaped");
    }

    static void Mouse()
    {
        string M(int b, bool rel, bool mot, ModifierKeys m, int c, int r, bool sgr) => TerminalInput.EncodeMouse(b, rel, mot, m, c, r, sgr);
        Check(M(0, false, false, ModifierKeys.None, 0, 0, true) == "\u001b[<0;1;1M", "SGR press");
        Check(M(0, true, false, ModifierKeys.None, 9, 4, true) == "\u001b[<0;10;5m", "SGR release");
        Check(M(64, false, false, ModifierKeys.None, 2, 3, true) == "\u001b[<64;3;4M", "SGR wheel");
        Check(M(0, false, false, ModifierKeys.Control, 0, 0, true) == "\u001b[<16;1;1M", "SGR ctrl");
        Check(M(3, false, true, ModifierKeys.None, 0, 0, true) == "\u001b[<35;1;1M", "SGR motion without button");
        Check(M(0, false, false, ModifierKeys.None, 0, 0, false) == "\u001b[M" + (char)32 + (char)33 + (char)33, "Legacy press");
        Check(M(2, true, false, ModifierKeys.None, 0, 0, false) == "\u001b[M" + (char)35 + (char)33 + (char)33, "Legacy release is button 3");
        // reports go out as UTF-8, so legacy coordinates stop at byte 127 (cell 95, index 94)
        Check(M(0, false, false, ModifierKeys.None, 94, 0, false) != null && M(0, false, false, ModifierKeys.None, 95, 0, false) == null, "Legacy single-byte limit");
    }

    static Cell[] Line(string text)
    {
        var cells = new Cell[text.Length];
        for (int i = 0; i < text.Length; i++) cells[i] = new Cell { Rune = text[i], Fg = TermColor.Default, Bg = TermColor.Default };
        return cells;
    }

    static void Words()
    {
        var line = Line("cd C:\\src/app-1.cs && echo hi");
        Check(TerminalInput.WordBounds(line, 5) == (3, 17), "Path is one word");
        Check(TerminalInput.WordBounds(line, 0) == (0, 1), "Plain word");
        Check(TerminalInput.WordBounds(line, 19) == (19, 19), "Symbol alone");
        Check(TerminalInput.WordBounds(line, 2) == (2, 2), "Blank run");
        var wide = Line("ab\u4e2d_cd x");
        wide[2].Attr = CellAttr.Wide;
        wide[3] = new Cell { Rune = ' ', Attr = CellAttr.WideTail, Fg = TermColor.Default, Bg = TermColor.Default };
        Check(TerminalInput.WordBounds(wide, 3) == (0, 5), "Wide characters join words");
    }

    // ---------------- Rendering ----------------

    static void Render()
    {
        var fake = new FakeScreen(80, 24, 50);
        fake.Fill();
        var view = new TerminalView { Screen = fake };
        int resizes = 0;
        view.TerminalResized += (c, r) => resizes++;
        view.Measure(new Size(800, 400));
        view.Arrange(new Rect(0, 0, 800, 400));
        view.UpdateLayout();
        Check(resizes == 1 && fake.Cols > 60 && fake.Cols < 130 && fake.Rows > 15 && fake.Rows < 30, $"Fits the view ({fake.Cols}x{fake.Rows}, {resizes} resizes)");

        var pixels = Snapshot(view, 800, 400);
        uint bg = pixels[2 * 800 + 2];
        Check(bg == 0xFF18181B, $"Background is the app's card colour (got {bg:X8})");
        int drawn = pixels.Count(p => p != bg);
        Check(drawn > 2000, $"Text and colours are drawn ({drawn} pixels)");

        // Output queue: bytes written from another thread reach the screen on the UI thread.
        var writer = new Thread(() => { var b = Encoding.UTF8.GetBytes("hello"); view.Write(b, b.Length); view.Write(b, 3); });
        writer.Start();
        writer.Join();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        Check(fake.Fed.ToString() == "hellohel", "Write feeds the screen");

        // Viewport stays on the same content when scrollback grows while scrolled up; input returns to the bottom.
        view.ScrollBy(5);
        Check(view.ScrollOffset == 5, "Wheel-style scrolling");
        fake.GrowOnFeed = 3;
        var more = Encoding.UTF8.GetBytes("x");
        view.Write(more, 1);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        Check(view.ScrollOffset == 8, $"Anchored viewport ({view.ScrollOffset})");
        view.ScrollToBottom();
        Check(view.ScrollOffset == 0, "ScrollToBottom");

        view.SelectAll();
        Check(view.HasSelection && view.SelectedText.StartsWith("line 0 "), "Select all");
        view.ClearSelection();
        Check(!view.HasSelection, "Clear selection");

        double before = view.FontSize;
        view.FontSize = 99;
        Check(view.FontSize == 32 && before == 13, "Font size clamps");
        view.FontSize = 13;

        // Timing: a full 200x60 screen, first worst-case (a colour change every few cells), then typical shell output.
        var rect = new Rect(0, 0, 2000, 1300);
        double worst = TimeFrame(new FakeScreen(200, 60, 0) { LockSize = true }, rect, out var bigView);
        double typical = TimeFrame(new FakeScreen(200, 60, 0) { LockSize = true, Plain = true }, rect, out _);
        Console.WriteLine($"Terminal render 200x60: {worst:F2} ms worst-case colours, {typical:F2} ms typical");
        Check(worst < 16 && typical < 8, $"200x60 renders fast enough ({worst:F2} / {typical:F2} ms)");
        var bigPixels = Snapshot(bigView, 2000, 1300);
        Check(bigPixels.Count(p => p != bigPixels[0]) > 20000, "Big screen draws");
    }

    // Average time to rebuild a frame (OnRender via Arrange after InvalidateVisual), after a warm-up.
    static double TimeFrame(FakeScreen screen, Rect rect, out TerminalView view)
    {
        screen.Fill();
        view = new TerminalView { Screen = screen };
        view.Measure(rect.Size);
        view.Arrange(rect);
        for (int i = 0; i < 5; i++) { view.InvalidateVisual(); view.Arrange(rect); }
        var sw = Stopwatch.StartNew();
        const int frames = 30;
        for (int i = 0; i < frames; i++) { view.InvalidateVisual(); view.Arrange(rect); }
        return sw.Elapsed.TotalMilliseconds / frames;
    }

    static uint[] Snapshot(FrameworkElement view, int w, int h)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(view);
        var pixels = new uint[w * h];
        rtb.CopyPixels(pixels, w * 4, 0);
        return pixels;
    }

    // A minimal screen for the tests: fixed lines of coloured text and a scrollback that can grow on Feed.
    sealed class FakeScreen : ITerminalScreen
    {
        readonly List<Cell[]> lines = new();
        int scrollback;
        public bool LockSize, Plain;
        public int GrowOnFeed;
        public readonly StringBuilder Fed = new();

        public FakeScreen(int cols, int rows, int scrollback)
        {
            Cols = cols;
            Rows = rows;
            this.scrollback = scrollback;
        }

        public void Fill()
        {
            lines.Clear();
            for (int i = 0; i < scrollback + Rows; i++) lines.Add(MakeLine(i));
            Version++;
        }

        Cell[] MakeLine(int i)
        {
            var cells = new Cell[Cols];
            string text = $"line {i} The quick brown fox jumps over the lazy dog 0123456789 {{}}[]() 中文 ✓ ";
            for (int c = 0; c < Cols; c++)
            {
                char ch = text[c % text.Length];
                int word = c / 6;
                cells[c] = new Cell
                {
                    Rune = ch,
                    Fg = Plain ? (c < 8 ? 2 : TermColor.Default) : word % 5 == 0 ? TermColor.Default : word % 5 == 1 ? 1 + i % 6 : word % 5 == 2 ? TermColor.Rgb(200, 120, 40) : 16 + (c * 7 + i) % 216,
                    Bg = !Plain && word % 7 == 3 ? 4 : TermColor.Default,
                    Attr = Plain ? 0 : (word % 4 == 1 ? CellAttr.Bold : 0) | (word % 9 == 2 ? CellAttr.Underline : 0) | (word % 11 == 5 ? CellAttr.Italic : 0),
                };
            }
            return cells;
        }

        public int Cols { get; private set; }
        public int Rows { get; private set; }
        public int ScrollbackCount => scrollback;
        public long LinesDropped => 0;
        public Cell[] GetLine(int line) => line >= 0 && line < lines.Count ? lines[line] : new Cell[Cols];
        public bool IsWrapped(int line) => false;
        public int CursorX => 3;
        public int CursorY => Rows - 1;
        public bool CursorVisible => true;
        public CursorShape CursorShape => CursorShape.Block;
        public bool CursorBlink => true;
        public bool AltScreen => false;
        public bool AppCursorKeys => false;
        public bool AppKeypad => false;
        public bool BracketedPaste => false;
        public MouseTracking Mouse => MouseTracking.Off;
        public bool SgrMouse => false;
        public bool FocusEvents => false;
        public bool ReverseVideo => false;
        public string Title => "";
        public long Version { get; private set; }

        public void Feed(ReadOnlySpan<byte> utf8)
        {
            Fed.Append(Encoding.UTF8.GetString(utf8));
            for (int i = 0; i < GrowOnFeed; i++) { lines.Insert(scrollback, MakeLine(lines.Count)); scrollback++; }
            Version++;
        }

        public void Resize(int cols, int rows)
        {
            if (LockSize) return;
            Cols = cols;
            Rows = rows;
            Fill();
        }

        public string GetText(int startLine, int startCol, int endLine, int endCol)
        {
            var sb = new StringBuilder();
            for (int l = startLine; l <= endLine; l++)
            {
                var cells = GetLine(l);
                int from = l == startLine ? startCol : 0, to = l == endLine ? Math.Min(endCol, cells.Length) : cells.Length;
                var line = new StringBuilder();
                for (int c = from; c < to; c++) line.Append(char.ConvertFromUtf32(cells[c].Rune));
                sb.Append(line.ToString().TrimEnd());
                if (l < endLine) sb.Append("\r\n");
            }
            return sb.ToString();
        }

        public event Action<string> Reply { add { } remove { } }
        public event Action Bell { add { } remove { } }
        public event Action<string> TitleChanged { add { } remove { } }
    }
}
