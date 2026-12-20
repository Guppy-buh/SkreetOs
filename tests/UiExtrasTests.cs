// Checks for the interface extras: the custom highlight colour, the terminal's font, line height and cursor, finding a
// project's plan file, and the order "Next agent that needs you" goes in. Files go in the test run's own temp folder.
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkreetOs;

static class UiExtrasTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Interface extras: " + message);
    }

    public static void Run(string temp)
    {
        Highlight();
        TerminalConfig();
        CursorStyle();
        Plans(Path.Combine(temp, "plans-test"));
        Jump();
        Exception error = null;
        var thread = new Thread(() => { try { TerminalLook(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.Message, error);
    }

    static void Highlight()
    {
        Check(MainWindow.ParseHex(" ff8800 ") == "#FF8800" && MainWindow.ParseHex("#a1b2c3") == "#A1B2C3", "hex colours with or without #");
        foreach (var bad in new[] { null, "", "#", "#FFF", "#GG0000", "#12345", "#1234567", "#80FF8800", "##FF8800", "red" })
            Check(MainWindow.ParseHex(bad) == null, "not a colour: " + bad);

        Check(new AppearanceSettings { Highlight = "Custom", CustomHighlight = "ff8800" }.Normalized() is { Highlight: "custom", CustomHighlight: "#FF8800" }, "custom is kept");
        Check(new AppearanceSettings { Highlight = "custom", CustomHighlight = "nope" }.Normalized().CustomHighlight == AppearanceSettings.DefaultCustomHighlight, "a bad saved colour falls back");
        Check(JsonSerializer.Deserialize<AppearanceSettings>("{\"Highlight\":\"cyan\"}").Normalized() is { Highlight: "cyan", CustomHighlight: AppearanceSettings.DefaultCustomHighlight }, "older settings load");

        var t = Themes.Current;
        try
        {
            foreach (var hex in new[] { "#FF8800", "#00AA88", "#000000", "#FFFFFF", "#18181B", "#777777", "#FFFF00", "#0000FF" })
            {
                t.Apply(new AppearanceSettings { Highlight = "custom", CustomHighlight = hex }, save: false);
                foreach (var b in t.Backgrounds)
                    foreach (var dark in new[] { true, false })
                    {
                        var p = t.Preview(b.Id, dark);
                        var where = $"{hex} on {b.Id} {(dark ? "dark" : "light")}: ";
                        Check(Themes.ContrastOnCard(p, p.Accent) >= 1.4, where + "highlight is visible");
                        Check(Themes.ContrastOnCard(p, p.AccentText) >= 4.5, where + "highlight text is readable");
                        Check(Themes.Contrast(p.OnAccent, p.Accent) >= 3, where + "text on the highlight is readable");
                        Check(new[] { p.Working, p.NeedsYou, p.Review, p.Error }.Distinct().Count() == 4, where + "status tones are distinct");
                    }
            }
            t.Apply(new AppearanceSettings { Highlight = "custom", CustomHighlight = "#00AA88" }, save: false);
            Check(t.Palette.Accent == "#00AA88" && t.Preview("neutral", false).Accent == "#00AA88", "the exact colour is used");
            Check(t.Preview("neutral", true, "blue").Accent == "#0A84FF", "the other highlights are unchanged");
        }
        finally { t.Apply(new AppearanceSettings(), save: false); }
    }

    static void TerminalConfig()
    {
        var old = JsonSerializer.Deserialize<TerminalSettings>("{\"FontSize\":15}");
        Check(old.FontFamily == null && old.LineHeightValue == 1 && old.CursorValue == CursorShape.Block && old.CursorBlink, "older settings keep today's look");
        var bad = new TerminalSettings { LineHeight = 40, Cursor = "7" };
        Check(bad.LineHeightValue == 2 && bad.CursorValue == CursorShape.Block, "bad values are fixed");
        Check(new TerminalSettings { LineHeight = double.NaN }.LineHeightValue == 1 && new TerminalSettings { Cursor = null }.CursorValue == CursorShape.Block, "missing values are fixed");
        var json = JsonSerializer.Serialize(new TerminalSettings { FontFamily = "Consolas", LineHeight = 1.3, Cursor = "Bar", CursorBlink = false, FontSize = 16 });
        var back = JsonSerializer.Deserialize<TerminalSettings>(json);
        Check(back is { FontFamily: "Consolas", LineHeight: 1.3, CursorValue: CursorShape.Bar, CursorBlink: false } && !json.Contains("Value"), "settings round-trip");
        back.ResetLook();
        Check(back is { FontFamily: null, LineHeight: 1, Cursor: "Block", CursorBlink: true, FontSize: 16 }, "reset keeps the font size");
    }

    static void CursorStyle()
    {
        var b = new TerminalBuffer(20, 5);
        void Feed(string s) => b.Feed(Encoding.UTF8.GetBytes(s));
        Check(!b.CursorStyleSet, "your cursor until a program asks");
        Feed("\u001b[2 q");
        Check(b.CursorStyleSet && b.CursorShape == CursorShape.Block, "a program's block is its own choice");
        Feed("\u001b[0 q");
        Check(!b.CursorStyleSet, "style 0 gives yours back");
        Feed("\u001b[6 q\u001bc");
        Check(!b.CursorStyleSet, "a full reset gives yours back");
    }

    static void TerminalLook()
    {
        var names = TermFonts.FixedWidthNames();
        Check(names.Contains("Consolas") && !names.Contains("Segoe UI") && !names.Contains("Arial"), "only fixed-width fonts are offered");
        Check(TermFonts.For("No Such Font 123") == TermFonts.Default && TermFonts.For("Arial") == TermFonts.Default && TermFonts.For(" ") == TermFonts.Default, "unusable fonts give the default");
        Check(TermFonts.For("consolas") == TermFonts.For("Consolas") && TermFonts.For("Consolas").Family.Source == "Consolas", "a font is loaded once");

        var buffer = new TerminalBuffer(80, 24);
        var view = new TerminalView { Screen = buffer };
        var area = new Rect(0, 0, 800, 400);
        view.Measure(area.Size);
        view.Arrange(area);
        int rows = buffer.Rows, cols = buffer.Cols, resizes = 0;
        view.TerminalResized += (_, _) => resizes++;
        view.SetLook(null, 1, CursorShape.Block, true);
        Check(resizes == 0, "the same look changes nothing");
        view.SetLook(null, 2, CursorShape.Block, true);
        Check(resizes == 1 && buffer.Cols == cols && Math.Abs(buffer.Rows - rows / 2) <= 1, $"double line height halves the rows ({rows} to {buffer.Rows})");
        view.SetLook("Consolas", 1, CursorShape.Block, true);
        Check(view.FontName == "Consolas", "the font changes");

        // The cursor is all that's drawn on an empty screen: its painted size tells the shape.
        var bar = Cursor(CursorShape.Bar);
        Check(bar.W is > 0 and <= 3 && bar.H > 8, $"bar ({bar})");
        var line = Cursor(CursorShape.Underline);
        Check(line.H is > 0 and <= 3 && line.W > 4, $"underline ({line})");
        var block = Cursor(CursorShape.Block);
        Check(block.W == line.W && block.H == bar.H, $"block ({block})");
        buffer.Feed(Encoding.UTF8.GetBytes("\u001b[4 q"));
        Check(Cursor(CursorShape.Bar) == line, "a program's own shape wins");

        (int W, int H) Cursor(CursorShape shape)
        {
            view.SetLook(null, 1, shape, false);
            view.InvalidateVisual();
            view.Arrange(area);
            var image = new RenderTargetBitmap(800, 400, 96, 96, PixelFormats.Pbgra32);
            image.Render(view);
            var px = new uint[800 * 400];
            image.CopyPixels(px, 800 * 4, 0);
            var on = Enumerable.Range(0, px.Length).Where(i => px[i] != px[0]).ToList();
            return on.Count == 0 ? (0, 0) : (on.Max(i => i % 800) - on.Min(i => i % 800) + 1, on.Max(i => i / 800) - on.Min(i => i / 800) + 1);
        }
    }

    static void Plans(string root)
    {
        string Put(string rel, int ageMinutes = 0)
        {
            var path = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "# plan");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-ageMinutes));
            return path;
        }
        string a = Path.Combine(root, "a"), b = Path.Combine(root, "b");
        Directory.CreateDirectory(Path.Combine(a, "PLAN.md"));   // a folder with that name isn't a plan
        Check(PlanFile.Find(new[] { null, "", a, Path.Combine(root, "missing") }) == null, "no plan");
        Put(@"a\docs\plans\old.md", 60);
        var recent = Put(@"a\.claude\plans\new.md", 5);
        Put(@"a\docs\plans\notes.txt");
        Check(PlanFile.Find(new[] { a }) == recent, "the newest file in the plans folders");
        var docs = Put(@"a\docs\plan.md", 600);
        Check(PlanFile.Find(new[] { a }) == docs, "a named plan beats the plans folders, in any case");
        var top = Put(@"b\PLAN.md");
        Check(PlanFile.Find(new[] { b, a }) == top && PlanFile.Find(new[] { a, b }) == docs, "the first folder with a plan wins");
        using (new FileStream(top, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Check(PlanFile.Read(top) == "# plan", "reads a plan an agent has open");
        File.WriteAllText(top, new string('x', 600 * 1024));
        Check(PlanFile.Read(top).Contains("too large"), "huge files aren't loaded");
    }

    static void Jump()
    {
        var j = new AgentJump();
        Check(j.Next(Array.Empty<string>(), null) == null, "nothing needs you");
        Check(j.Next(new[] { "error", "ask", "r1", "r2" }, null) == "error", "most urgent first");
        Check(j.Next(new[] { "error", "ask", "r1", "r2" }, "error") == "ask", "then the next");
        Check(j.Next(new[] { "error", "ask", "r1", "r2" }, "ask") == "r1", "and the next");
        Check(j.Next(new[] { "error", "ask", "r2" }, null) == "r2", "a reply you've read leaves the list without starting over");
        Check(j.Next(new[] { "error", "ask" }, null) == "error", "then it starts over");
        Check(j.Next(new[] { "error2", "ask" }, null) == "error2", "a new reason counts again");
        Check(j.Next(new[] { "ask" }, "ask") == "ask", "the only one is the one you're on");
        Check(new AgentJump().Next(new[] { "a", "b" }, "a") == "b", "never the one you're on while another waits");
    }
}
