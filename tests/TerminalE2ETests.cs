using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SkreetOs;

// End-to-end conformance: real shells in real pseudo consoles, their VT output fed through TerminalBuffer, assertions on
// what ends up on the screen. Every wait is bounded; a failing check disposes the session (killing the shell).
static class TerminalE2ETests
{
    const int Timeout = 15000;

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // One shell plus one emulator. Output is queued by the pty's reader thread and fed on the test thread; the
    // emulator's replies go back into the pty, as in TerminalSession (ConPTY only asks for the cursor position at
    // startup when created with PSEUDOCONSOLE_INHERIT_CURSOR, which PtySession doesn't use, but apps may query too).
    sealed class Term : IDisposable
    {
        public readonly PtySession Pty;
        public readonly TerminalBuffer Buffer;
        readonly ConcurrentQueue<byte[]> queue = new ConcurrentQueue<byte[]>();
        readonly MemoryStream raw = new MemoryStream();
        public readonly string Name;

        public Term(string name, string commandLine, string dir, int cols = 80, int rows = 24)
        {
            Name = name;
            Buffer = new TerminalBuffer(cols, rows);
            Buffer.Reply += s => Pty?.Write(s);
            Pty = PtySession.Start(commandLine, dir, cols, rows);
            Pty.Output += (buf, n) =>
            {
                var copy = new byte[n];
                Array.Copy(buf, copy, n);
                queue.Enqueue(copy);
            };
        }

        // The first bytes the console sent, ESC shown as \e (for the startup-sequence summary).
        public string RawStart(int max = 1500) => Escape(raw.ToArray(), 0, max);

        public string RawTail(int max = 600)
        {
            var bytes = raw.ToArray();
            return Escape(bytes, Math.Max(0, bytes.Length - max), max);
        }

        static string Escape(byte[] bytes, int from, int max)
        {
            var s = Encoding.UTF8.GetString(bytes, from, Math.Min(max, bytes.Length - from));
            return s.Replace("\x1b", "\\e").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\a", "\\a");
        }

        public void Pump()
        {
            while (queue.TryDequeue(out var chunk))
            {
                if (raw.Length < (2 << 20)) raw.Write(chunk, 0, chunk.Length);
                lock (Buffer) Buffer.Feed(chunk);
            }
        }

        public void Send(string text) => Pty.Write(text);

        public int Total => Buffer.ScrollbackCount + Buffer.Rows;

        public string AllText() => Buffer.GetText(0, 0, Total - 1, int.MaxValue);

        public string RowText(int row)
        {
            int line = Buffer.ScrollbackCount + row;
            return Buffer.GetText(line, 0, line, int.MaxValue);
        }

        public List<string> ScreenRows()
        {
            var list = new List<string>();
            for (int r = 0; r < Buffer.Rows; r++) list.Add(RowText(r));
            return list;
        }

        public string Screen() => string.Join("\n", ScreenRows());

        public void WaitFor(Func<bool> condition, string what, int timeout = Timeout)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                Pump();
                if (condition()) return;
                if (clock.ElapsedMilliseconds > timeout)
                    throw new InvalidOperationException($"{Name}: timed out waiting for {what}. Screen:\n{Screen()}\nRaw tail: {RawTail()}");
                Thread.Sleep(20);
            }
        }

        // Feed whatever else is coming for a moment (lets a shell finish repainting before the next check).
        public void Settle(int ms = 300)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms) { Pump(); Thread.Sleep(20); }
        }

        public bool HasRow(Func<string, bool> match) => ScreenRows().Any(match);

        public int FindLine(Func<string, bool> match)
        {
            for (int line = Total - 1; line >= 0; line--)
                if (match(Buffer.GetText(line, 0, line, int.MaxValue))) return line;
            return -1;
        }

        public void WaitPrompt(string prompt) =>
            WaitFor(() => ScreenRows().Any(r => r.TrimEnd().EndsWith(prompt)), "prompt '" + prompt + "'");

        public void Dispose()
        {
            Pty.Dispose();
            if (Environment.GetEnvironmentVariable("SKREET_E2E_DUMP") != "1") return;
            // The kinds of sequence the console used: CSI with digits folded to n, OSC by number, other ESCs.
            var text = Encoding.UTF8.GetString(raw.ToArray());
            var kinds = Regex.Matches(text, @"\x1b(\[[?>=]?[\d;:]*[ -/]*[@-~]|\][\d]*|[ -/]*[0-~])")
                .Select(m => m.Value.Replace("\x1b", "\\e")).Select(k => k.StartsWith("\\e[?") || k.EndsWith("m") ? k : Regex.Replace(k, @"\d+", "n"))
                .GroupBy(k => k).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} x{g.Count()}");
            StartupDump += $"{Name} sequences: {string.Join("  ", kinds)}\n";
        }
    }

    public static string StartupDump = "";

    public static void Run(string tempDir)
    {
        var dir = Directory.CreateDirectory(Path.Combine(tempDir, "e2e")).FullName;
        File.WriteAllText(Path.Combine(dir, "known-e2e-file.txt"), "x");

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");

        File.WriteAllText(Path.Combine(dir, "d.ps1"), DumpScript);

        Cmd(dir);
        PowerShell("Windows PowerShell", $"\"{powershell}\" -NoLogo -NoProfile", dir, true);
        var pwsh = Shells.Available().FirstOrDefault(s => s.Name == "PowerShell 7");
        if (pwsh.CommandLine != null) PowerShell("pwsh", pwsh.CommandLine + " -NoProfile", dir, false);
        Resize(powershell, dir);
        AltScreen(powershell, dir);
        Editing(powershell, dir);
        Mirror(powershell, dir);
        Editor(dir);
        Claude(dir);
        Throughput(powershell, dir);

        if (Environment.GetEnvironmentVariable("SKREET_E2E_DUMP") == "1") Console.WriteLine(StartupDump);
    }

    static void Cmd(string dir)
    {
        using var t = new Term("cmd", "cmd.exe", dir);
        t.WaitPrompt(">");
        StartupDump += "cmd startup: " + t.RawStart() + "\n";

        t.Send("echo hello\r");
        t.WaitFor(() => t.HasRow(r => r == "hello"), "echo hello output");

        t.Send("dir\r");
        t.WaitFor(() => t.HasRow(r => r.EndsWith("known-e2e-file.txt")), "dir listing the known file");
        t.WaitFor(() => t.HasRow(r => r.Contains("File(s)")) && t.ScreenRows().Last(r => r.Length > 0).EndsWith(">"), "dir finished");

        t.Send("cls\r");
        t.WaitFor(() => !t.HasRow(r => r == "hello" || r.Contains("known-e2e-file")), "cls clearing the screen");
        // cmd prints its usual blank line before the prompt, so ConPTY puts the prompt on row 2 (CSI 2;1H).
        t.WaitFor(() => t.ScreenRows().Count(r => r.Length > 0) == 1 && t.ScreenRows().Take(2).Any(r => r.EndsWith(">")), "prompt alone at the top after cls");
        Check(t.Buffer.CursorY <= 1, "cmd: cursor at the top after cls, got " + t.Buffer.CursorY);
        Check(t.Buffer.ScrollbackCount == 0, "cmd: cls (CSI 3J) empties the scrollback, got " + t.Buffer.ScrollbackCount);
    }

    static bool IsRed(int c) =>
        c == 9 || c == 1 || (TermColor.IsRgb(c) && TermColor.ToRgb(c) is var (r, g, b) && r > 128 && g < 100 && b < 100);

    static void PowerShell(string name, string commandLine, string dir, bool full)
    {
        using var t = new Term(name, commandLine, dir);
        t.WaitPrompt(">");
        if (full) StartupDump += name + " startup: " + t.RawStart() + "\n";

        // Colour: the output row "red" (not the echoed command) is drawn in a red palette (or RGB) colour.
        t.Send("Write-Host 'red' -ForegroundColor Red\r");
        t.WaitFor(() => t.HasRow(r => r == "red"), "Write-Host red output");
        int line = t.FindLine(r => r == "red");
        var cells = t.Buffer.GetLine(line);
        Check(IsRed(cells[0].Fg) && IsRed(cells[1].Fg) && IsRed(cells[2].Fg), $"{name}: 'red' drawn in red, got fg {cells[0].Fg}");
        Check(!IsRed(cells[3].Fg) || cells[3].Rune == ' ', $"{name}: colour ends after 'red'");

        // A line longer than the screen wraps: the first row is marked wrapped and GetText joins the rows.
        var longText = "Q" + string.Concat(Enumerable.Repeat("ab", 60)) + "Z";
        t.Send("'Q' + ('ab' * 60) + 'Z'\r");
        t.WaitFor(() => t.AllText().Contains(longText), "the 122-character line, joined");
        int first = t.FindLine(r => r.StartsWith("Qabab"));
        Check(first >= 0 && t.Buffer.IsWrapped(first), $"{name}: long line's first row is soft-wrapped");
        Check(!t.Buffer.IsWrapped(first + 1), $"{name}: long line's second row ends it");
        Check(t.Buffer.GetText(first, 0, first + 1, int.MaxValue) == longText, $"{name}: GetText joins the wrapped rows exactly");

        if (!full) return;

        // Scrolling output goes into the scrollback, in order, and the last line stays on screen.
        t.Send("1..200 | % { \"line $_\" }\r");
        t.WaitFor(() => t.HasRow(r => r == "line 200"), "line 200 on screen");
        t.WaitPrompt(">");
        Check(t.Buffer.ScrollbackCount > 0, $"{name}: scrollback filled");
        var all = t.AllText().Replace("\r\n", "\n").Split('\n');
        int at = Array.IndexOf(all, "line 1");
        Check(at >= 0, $"{name}: 'line 1' kept in the scrollback");
        for (int i = 2; i <= 200; i++)
            Check(at + i - 1 < all.Length && all[at + i - 1] == "line " + i, $"{name}: scrollback line {i} in order, got '{(at + i - 1 < all.Length ? all[at + i - 1] : "<end>")}'");
    }

    static void Resize(string powershell, string dir)
    {
        using var t = new Term("resize", $"\"{powershell}\" -NoLogo -NoProfile -ExecutionPolicy Bypass", dir);
        t.WaitPrompt(">");
        t.Send("'before resize'\r");
        t.WaitFor(() => t.HasRow(r => r == "before resize"), "output before the resize");
        lock (t.Buffer) t.Buffer.Resize(100, 30);
        t.Pty.Resize(100, 30);
        t.Settle();
        t.Send("'W=' + $Host.UI.RawUI.WindowSize.Width + ' H=' + $Host.UI.RawUI.WindowSize.Height\r");
        t.WaitFor(() => t.HasRow(r => r == "W=100 H=30"), "the shell seeing 100x30");
        Check(t.AllText().Contains("before resize"), "resize: earlier output kept");

        // A line between 80 and 100 columns long now fits on one row.
        t.Send("'R' * 95\r");
        t.WaitFor(() => t.HasRow(r => r == new string('R', 95)), "a 95-column line on one row");
        t.WaitPrompt(">");
        MatchesConsole(t, dir, "resize to 100x30");

        // Shrinking: conhost reflows its buffer and repaints; our screen must match what it repainted.
        lock (t.Buffer) t.Buffer.Resize(60, 20);
        t.Pty.Resize(60, 20);
        t.Settle();
        t.Send("'W=' + $Host.UI.RawUI.WindowSize.Width + ' H=' + $Host.UI.RawUI.WindowSize.Height\r");
        t.WaitFor(() => t.HasRow(r => r == "W=60 H=20"), "the shell seeing 60x20");
        t.Send("'S' * 70\r");
        t.WaitFor(() => t.HasRow(r => r == new string('S', 60)) && t.HasRow(r => r == new string('S', 10)), "a 70-column line wrapped at 60");
        t.WaitPrompt(">");
        MatchesConsole(t, dir, "resize to 60x20");
    }

    static void AltScreen(string powershell, string dir)
    {
        using var t = new Term("alt", $"\"{powershell}\" -NoLogo -NoProfile", dir);
        t.WaitPrompt(">");
        t.Send("'MAIN' + 'MARK'\r");
        t.WaitFor(() => t.HasRow(r => r == "MAINMARK"), "main screen marker");
        t.WaitPrompt(">");
        t.Settle();

        t.Send("& '" + powershell + "' -NoProfile -c \"[Console]::Write([char]27+'[?1049h'); [Console]::Write('ALT'+'TEXT'); Start-Sleep 2; [Console]::Write([char]27+'[?1049l')\"\r");
        t.WaitFor(() => t.Buffer.AltScreen, "the alternate screen");
        t.WaitFor(() => t.HasRow(r => r.Contains("ALTTEXT")), "text on the alternate screen");
        Check(!t.HasRow(r => r == "MAINMARK"), "alt: main screen text hidden");
        t.WaitFor(() => !t.Buffer.AltScreen, "leaving the alternate screen");
        t.WaitFor(() => t.HasRow(r => r == "MAINMARK"), "main screen restored");
        Check(!t.HasRow(r => r.Contains("ALTTEXT")), "alt: alternate text gone from the main screen");
        t.WaitPrompt(">");
    }

    static string FindOnPath(params string[] names)
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            foreach (var n in names)
            {
                try
                {
                    var p = Path.Combine(d.Trim().Trim('"'), n);
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    static void Claude(string dir)
    {
        if (FindOnPath("claude.exe", "claude.cmd") == null) return;
        using var t = new Term("claude", "cmd.exe /c claude --version", dir);
        var exited = new ManualResetEventSlim();
        t.Pty.Exited += _ => exited.Set();
        t.WaitFor(() => Regex.IsMatch(t.AllText(), @"\d+\.\d+\.\d+"), "claude --version printing a version");
        Check(exited.Wait(Timeout), "claude --version exits");
    }

    // PSReadLine's in-place redraws: cursor keys, insertion mid-line, history, backspace, Ctrl+C; and wide characters.
    static void Editing(string powershell, string dir)
    {
        using var t = new Term("editing", $"\"{powershell}\" -NoLogo -NoProfile", dir);
        t.WaitPrompt(">");

        t.Send("'abc'");
        t.WaitFor(() => t.HasRow(r => r.EndsWith("> 'abc'")), "typed text echoed");
        t.Send("\x1b[D\x1b[D");
        t.Settle(200);
        t.Send("X");
        t.WaitFor(() => t.HasRow(r => r.EndsWith("> 'abXc'")), "insertion in the middle of the line");
        int row = t.ScreenRows().FindIndex(r => r.EndsWith("> 'abXc'"));
        Check(t.Buffer.CursorY == row && t.RowText(row).Length - t.Buffer.CursorX == 2, $"editing: cursor after the X, at {t.Buffer.CursorX},{t.Buffer.CursorY}");
        t.Send("\r");
        t.WaitFor(() => t.HasRow(r => r == "abXc"), "edited command output");
        t.WaitPrompt(">");

        t.Send("\x1b[A");
        t.WaitFor(() => t.ScreenRows().Count(r => r.EndsWith("> 'abXc'")) == 2, "history recall");
        t.Send("\r");
        t.WaitFor(() => t.ScreenRows().Count(r => r == "abXc") == 2, "recalled command output");
        t.WaitPrompt(">");

        t.Send("'zzq");
        t.WaitFor(() => t.HasRow(r => r.EndsWith("> 'zzq")), "typed text before backspace");
        t.Send("\x7f");
        t.WaitFor(() => t.HasRow(r => r.EndsWith("> 'zz")), "backspace erasing a character");
        t.Send("'\r");
        t.WaitFor(() => t.HasRow(r => r == "zz"), "output after backspace");
        t.WaitPrompt(">");

        t.Send("'never'");
        t.WaitFor(() => t.HasRow(r => r.EndsWith("> 'never'")), "typed text before Ctrl+C");
        t.Send("\x03");
        t.WaitFor(() => t.ScreenRows().Last(r => r.Length > 0).EndsWith(">"), "a fresh prompt after Ctrl+C");
        t.Settle(300);
        Check(!t.HasRow(r => r == "never"), "editing: Ctrl+C abandons the line");

        // Wide characters: CJK takes two cells, a combining-free accented letter one.
        t.Send("'日本' + 'é✓'\r");
        t.WaitFor(() => t.HasRow(r => r == "日本é✓"), "CJK output");
        var cells = t.Buffer.GetLine(t.FindLine(r => r == "日本é✓"));
        Check((cells[0].Attr & CellAttr.Wide) != 0 && (cells[1].Attr & CellAttr.WideTail) != 0 && cells[2].Rune == '本', "editing: CJK is double width");
        Check(cells[4].Rune == 'é' && cells[5].Rune == '✓', "editing: é and ✓ single width");
        t.WaitPrompt(">");

        // 50 wide characters (100 cells) wrap after 40 on an 80-column screen and join back up.
        t.Send("'中' * 50\r");
        var wide = new string('中', 50);
        t.WaitFor(() => t.AllText().Contains(wide), "a wrapped line of wide characters");
        int first = t.FindLine(r => r == new string('中', 40));
        Check(first >= 0 && t.Buffer.IsWrapped(first), "editing: wide line soft-wraps");
        Check(t.Buffer.GetText(first, 0, first, int.MaxValue) == new string('中', 40), "editing: 40 wide characters on the first row");
        Check(t.Buffer.GetText(first, 0, first + 1, int.MaxValue) == wide, "editing: wide line joins");
    }

    // The emulator's screen against conhost's own buffer: a script reads the console's viewport (text and colours)
    // with GetBufferContents and writes it to a file, and every row up to that command must match ours.
    const string DumpScript = """
            $r = $Host.UI.RawUI; $p = $r.WindowPosition; $s = $r.WindowSize
            $b = $r.GetBufferContents((New-Object Management.Automation.Host.Rectangle 0, $p.Y, ($s.Width - 1), ($p.Y + $s.Height - 1)))
            $o = foreach ($y in 0..($s.Height - 1)) {
                $t = ''; $c = ''; $tail = $false
                foreach ($x in 0..($s.Width - 1)) {
                    $e = $b[$y, $x]
                    # Windows PowerShell reports both halves of a CJK character as Complete: skip the second.
                    if ($tail -or $e.BufferCellType -eq 'Trailing') { $tail = $false; continue }
                    $t += $e.Character; $c += '{0:x}{1:x}' -f [int]$e.ForegroundColor, [int]$e.BackgroundColor
                    $tail = [int]$e.Character -ge 0x2E80 -and [int]$e.Character -le 0x9FFF
                }
                $t.TrimEnd() + "`t" + $c
            }
            [IO.File]::WriteAllLines((Join-Path (Get-Location) 'dump.txt'), [string[]]$o)
            """;

    static void Mirror(string powershell, string dir)
    {
        using var t = new Term("mirror", $"\"{powershell}\" -NoLogo -NoProfile -ExecutionPolicy Bypass", dir);
        t.WaitPrompt(">");
        t.Send("Write-Host 'warn' -ForegroundColor Yellow -BackgroundColor DarkBlue; Write-Host 'ok' -ForegroundColor Green\r");
        t.WaitFor(() => t.HasRow(r => r == "ok"), "coloured output");
        t.Send("'M' + ('xy' * 50); '日本語'; Get-ChildItem | Select-Object -ExpandProperty Name\r");
        t.WaitFor(() => t.HasRow(r => r == "日本語") && t.HasRow(r => r == "known-e2e-file.txt"), "mixed output");
        t.WaitPrompt(">");
        MatchesConsole(t, dir, "mirror");
    }

    // Runs d.ps1 in a PowerShell session (started with -ExecutionPolicy Bypass) and compares the screens.
    static void MatchesConsole(Term t, string dir, string label)
    {
        var dump = Path.Combine(dir, "dump.txt");
        File.Delete(dump);
        t.Send(".\\d.ps1\r");
        t.WaitFor(() => File.Exists(dump) && t.ScreenRows().Last(r => r.Length > 0).EndsWith(">") && t.ScreenRows().Count(r => r.EndsWith("> .\\d.ps1")) > 0, label + ": the console dump");
        t.Settle();
        string[] theirs = null;
        var until = DateTime.UtcNow.AddSeconds(5);
        while (theirs == null)
        {
            try { theirs = File.ReadAllLines(dump); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(50); }
        }

        var ours = t.ScreenRows();
        int theirsAt = Array.FindLastIndex(theirs, l => l.Split('\t')[0].EndsWith("> .\\d.ps1"));
        int oursAt = ours.FindLastIndex(r => r.EndsWith("> .\\d.ps1"));
        Check(theirs.Length == t.Buffer.Rows, $"{label}: console has {theirs.Length} rows, we have {t.Buffer.Rows}");
        Check(theirsAt >= 0 && oursAt >= 0, label + ": dump command found on both screens");
        int shift = oursAt - theirsAt;   // the next prompt may have scrolled our screen since the dump
        for (int row = 0; row <= theirsAt; row++)
        {
            if (row + shift < 0) continue;
            var parts = theirs[row].Split('\t');
            int line = t.Buffer.ScrollbackCount + row + shift;
            Check(t.Buffer.GetText(line, 0, line, int.MaxValue) == parts[0], $"{label}: row {row} text: conhost '{parts[0]}' vs ours '{t.Buffer.GetText(line, 0, line, int.MaxValue)}'");
            var cells = t.Buffer.GetLine(line);
            int col = 0;
            for (int i = 0; i + 1 < parts[1].Length && col < cells.Length; i += 2, col++)
            {
                if ((cells[col].Attr & CellAttr.WideTail) != 0) col++;
                if (col >= cells.Length || cells[col].Rune == ' ') continue;
                int fg = Convert.ToInt32(parts[1].Substring(i, 1), 16), bg = Convert.ToInt32(parts[1].Substring(i + 1, 1), 16);
                Check(ConsoleIndex(cells[col].Fg, 7) == fg && ConsoleIndex(cells[col].Bg, 0) == bg,
                    $"{label}: row {row} col {col} '{char.ConvertFromUtf32(cells[col].Rune)}' colour: conhost {fg}/{bg} vs ours {cells[col].Fg}/{cells[col].Bg}");
            }
        }
    }

    // Our colour as a ConsoleColor number (ANSI and console orders swap the red and blue bits); RGB maps to -2.
    static int ConsoleIndex(int c, int dflt)
    {
        if (c == TermColor.Default) return dflt;
        if (c < 0 || c > 15) return -2;
        return (c & 8) | ((c & 1) << 2) | (c & 2) | ((c & 4) >> 2);
    }

    // Microsoft Edit (in System32 on recent Windows 11): a real full-screen TUI on the alternate screen.
    static void Editor(string dir)
    {
        var edit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "edit.exe");
        if (!File.Exists(edit)) return;
        File.WriteAllText(Path.Combine(dir, "note.txt"), "first line of the note\r\nsecond line\r\n");
        using var t = new Term("edit", "cmd.exe", dir);
        t.WaitPrompt(">");
        t.Send("echo before-edit\r");
        t.WaitFor(() => t.HasRow(r => r == "before-edit"), "output before edit");
        t.WaitPrompt(">");
        t.Send("edit note.txt\r");
        t.WaitFor(() => t.Buffer.AltScreen && t.HasRow(r => r.Contains("first line of the note")) && t.HasRow(r => r.Contains("second line")), "edit showing the file");
        Check(!t.HasRow(r => r == "before-edit"), "edit: the shell's screen hidden");
        t.Settle(500);
        t.Send("XY");
        t.WaitFor(() => t.HasRow(r => r.Contains("XYfirst line of the note")), "typing into edit");

        // Resizing under a full-screen app: it repaints at the new size, and the shell's screen and cursor survive.
        lock (t.Buffer) t.Buffer.Resize(100, 30);
        t.Pty.Resize(100, 30);
        t.WaitFor(() => t.ScreenRows().Skip(25).Any(r => r.Length > 0) && t.ScreenRows().Any(r => r.Length > 85), "edit repainting at 100x30");
        t.Send("\x11");   // Ctrl+Q: quit; it asks about the unsaved change
        t.Settle(800);
        if (t.Buffer.AltScreen) { t.Send("n"); t.Settle(500); }
        if (t.Buffer.AltScreen) { t.Send("\x1b"); t.Send("\x11"); t.Settle(500); t.Send("n"); }
        t.WaitFor(() => !t.Buffer.AltScreen, "edit quitting the alternate screen");
        t.WaitFor(() => t.HasRow(r => r == "before-edit") && !t.HasRow(r => r.Contains("second line")), "the shell's screen restored");
        t.WaitPrompt(">");
        t.Settle();
        Check(t.RowText(t.Buffer.CursorY).EndsWith(">"), $"edit: cursor back on the prompt row, row {t.Buffer.CursorY} is '{t.RowText(t.Buffer.CursorY)}'");
        t.Send("echo after-edit\r");
        t.WaitFor(() => t.HasRow(r => r == "after-edit"), "the shell working after edit");
        Check(File.ReadAllText(Path.Combine(dir, "note.txt")).StartsWith("first line"), "edit: file left unsaved");
    }

    static void Throughput(string powershell, string dir)
    {
        using var t = new Term("throughput", $"\"{powershell}\" -NoLogo -NoProfile -ExecutionPolicy Bypass", dir);
        t.WaitPrompt(">");
        var clock = Stopwatch.StartNew();
        t.Send("1..20000 | % { \"row $_ \" * 4 }\r");
        var last = string.Concat(Enumerable.Repeat("row 20000 ", 4)).TrimEnd();
        t.WaitFor(() => t.HasRow(r => r == last), "row 20000", 30000);
        t.WaitPrompt(">");
        Check(clock.ElapsedMilliseconds < 30000, "throughput within 30 s");
        Check(t.Buffer.ScrollbackCount > 1000, "throughput: scrollback filled, got " + t.Buffer.ScrollbackCount);
        MatchesConsole(t, dir, "throughput");
    }
}
