using System.Diagnostics;
using System.Text;
using SkreetOs;

// Checks for the terminal emulator core (VtParser + TerminalBuffer): printing, wrapping, cursor movement, editing,
// scrolling and scrollback, the alternate screen, SGR, UTF-8, wide characters, replies, modes, resize and robustness.
static class TerminalTests
{
    const string E = "\u001b";   // not "\x1b": C# would swallow a following hex digit into the escape

    static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Terminal: " + what);
    }

    static void Feed(TerminalBuffer t, string s) => t.Feed(Encoding.UTF8.GetBytes(s));

    static TerminalBuffer New(int cols, int rows, string s = "", int scrollback = 5000)
    {
        var t = new TerminalBuffer(cols, rows, scrollback);
        Feed(t, s);
        return t;
    }

    // One screen row's text, trailing blanks trimmed.
    static string Row(TerminalBuffer t, int row) => t.GetText(t.ScrollbackCount + row, 0, t.ScrollbackCount + row, t.Cols);

    static Cell At(TerminalBuffer t, int col, int row) => t.GetLine(t.ScrollbackCount + row)[col];

    static void Cursor(TerminalBuffer t, int x, int y, string what) =>
        Check(t.CursorX == x && t.CursorY == y, $"{what}: cursor at {t.CursorX},{t.CursorY}, expected {x},{y}");

    public static void Run()
    {
        Printing();
        Controls();
        Movement();
        Editing();
        Scrolling();
        AltScreen();
        Colours();
        Unicode();
        Strings();
        RepliesAndModes();
        Resizing();
        Text();
        Robustness();
    }

    static void Printing()
    {
        var t = New(10, 3, "hello");
        Check(Row(t, 0) == "hello", "plain text");
        Cursor(t, 5, 0, "after text");
        Check(t.GetLine(0).Length == 10 && t.Rows == 3 && t.Cols == 10, "line length and size");

        // Deferred wrap: the cursor sits on the last column until the next printable.
        t = New(5, 3, "abcde");
        Cursor(t, 4, 0, "pending wrap");
        Check(!t.IsWrapped(0), "not wrapped before the next char");
        Feed(t, "f");
        Check(Row(t, 1) == "f" && t.IsWrapped(0), "wrapped on the next char");
        Cursor(t, 1, 1, "after wrap");

        t = New(5, 3, "abcde\r\nx");
        Check(!t.IsWrapped(0) && Row(t, 1) == "x", "CRLF at the last column doesn't double-wrap");

        t = New(5, 3, "abcde\bX");
        Check(Row(t, 0) == "abcXe", "BS with the wrap pending lands left of the last column");

        t = New(5, 3, E + "[?7labcdefg");
        Check(Row(t, 0) == "abcdg" && t.CursorY == 0, "no autowrap overwrites the last column");

        t = New(10, 2, "a" + E + "[3b");
        Check(Row(t, 0) == "aaaa", "REP");

        t = New(10, 2, "abc\r" + E + "[4hX" + E + "[4lY");
        Check(Row(t, 0) == "XYbc", "insert mode then replace mode");

        t = New(4, 2, E + "#8");
        Check(Row(t, 0) == "EEEE" && Row(t, 1) == "EEEE", "DECALN");
    }

    static void Controls()
    {
        var t = New(20, 3, "a\tb");
        Check(At(t, 8, 0).Rune == 'b', "HT to column 8");
        Feed(t, "\t\t\t");
        Cursor(t, 19, 0, "HT stops at the last column");
        t = New(20, 3, E + "[3g\tx");
        Check(At(t, 19, 0).Rune == 'x', "TBC 3 clears all tab stops");
        t = New(20, 3, "   " + E + "H\r\tx");
        Check(At(t, 3, 0).Rune == 'x', "HTS sets a tab stop");
        t = New(20, 3, E + "[2I");
        Cursor(t, 16, 0, "CHT 2");
        Feed(t, E + "[Z");
        Cursor(t, 8, 0, "CBT");

        t = New(10, 3, "ab\rc");
        Check(Row(t, 0) == "cb", "CR");
        t = New(10, 3, "ab\nc");
        Check(Row(t, 1) == "  c", "LF keeps the column (LNM off)");
        t = New(10, 3, E + "[20hab\nc");
        Check(Row(t, 1) == "c", "LF with LNM on returns too");
        t = New(10, 3, "ab\u000Bc\u000Cd");
        Check(t.CursorY == 2, "VT and FF act as LF");

        int bells = 0;
        t = New(10, 3);
        t.Bell += () => bells++;
        Feed(t, "x\u0007y");
        Check(bells == 1 && Row(t, 0) == "xy", "BEL rings and prints nothing");

        // C0 controls run inside a CSI sequence and the sequence carries on.
        t = New(10, 5, E + "[3\nC");
        Cursor(t, 3, 1, "LF inside CSI");
        t = New(10, 5, "ab" + E + "[\u0018C");
        Cursor(t, 3, 0, "CAN aborts a sequence");
    }

    static void Movement()
    {
        var t = New(10, 5, E + "[3;4H");
        Cursor(t, 3, 2, "CUP");
        Feed(t, E + "[99;99H");
        Cursor(t, 9, 4, "CUP clamps");
        Feed(t, E + "[99A");
        Cursor(t, 9, 0, "CUU clamps");
        Feed(t, E + "[2B" + E + "[3D");
        Cursor(t, 6, 2, "CUD and CUB");
        Feed(t, E + "[C" + E + "[0C");
        Cursor(t, 8, 2, "CUF with default and 0");
        Feed(t, E + "[2G");
        Cursor(t, 1, 2, "CHA");
        Feed(t, E + "[5d");
        Cursor(t, 1, 4, "VPA");
        Feed(t, E + "[2F");
        Cursor(t, 0, 2, "CPL");
        Feed(t, E + "[E");
        Cursor(t, 0, 3, "CNL");
        Feed(t, E + "[4`" + E + "[2a");
        Cursor(t, 5, 3, "HPA and HPR");
        Feed(t, E + "[2;2f" + E + "[e");
        Cursor(t, 1, 2, "HVP and VPR");
        Feed(t, E + "[H");
        Cursor(t, 0, 0, "CUP home");

        // Scroll region and origin mode.
        t = New(10, 10, E + "[5;5H" + E + "[3;6r");
        Cursor(t, 0, 0, "DECSTBM homes the cursor");
        Feed(t, E + "[?6h");
        Cursor(t, 0, 2, "DECOM homes to the region");
        Feed(t, E + "[99;1H");
        Cursor(t, 0, 5, "origin mode keeps CUP in the region");
        var replies = new List<string>();
        t.Reply += replies.Add;
        Feed(t, E + "[2;3H" + E + "[6n");
        Check(replies.LastOrDefault() == E + "[2;3R", "DSR 6n honours origin mode");
        Feed(t, E + "[?6l" + E + "[6n");
        Check(replies.LastOrDefault() == E + "[1;1R", "DSR 6n without origin mode");
        Feed(t, E + "[4;1H" + E + "[99B");
        Cursor(t, 0, 5, "CUD stops at the bottom margin");
        Feed(t, E + "[99A");
        Cursor(t, 0, 2, "CUU stops at the top margin");

        // Save / restore.
        t = New(10, 5, E + "[2;3H" + E + "[31m" + E + "7" + E + "[H" + E + "[0m" + E + "8X");
        Check(At(t, 2, 1).Rune == 'X' && At(t, 2, 1).Fg == 1, "DECSC / DECRC restore position and colour");
        t = New(10, 5, E + "[3;4H" + E + "[s" + E + "[H" + E + "[u");
        Cursor(t, 3, 2, "CSI s / u");
        t = New(10, 5, E + "[3;4H" + E + "[s" + E + "[H" + E + "[>1u" + E + "[?u");
        Cursor(t, 0, 0, "kitty keyboard CSI > u / ? u don't restore the cursor");
    }

    static void Editing()
    {
        var t = New(5, 3, "abcde\r\nfghij\r\nklmno" + E + "[2;3H" + E + "[J");
        Check(Row(t, 0) == "abcde" && Row(t, 1) == "fg" && Row(t, 2) == "", "ED 0");
        t = New(5, 3, "abcde\r\nfghij\r\nklmno" + E + "[2;3H" + E + "[1J");
        Check(Row(t, 0) == "" && Row(t, 1) == "   ij" && Row(t, 2) == "klmno", "ED 1");
        t = New(5, 3, "abcde\r\nfghij\r\nklmno" + E + "[2J");
        Check(Row(t, 0) == "" && Row(t, 2) == "" && t.CursorY == 2, "ED 2 keeps the cursor");

        t = New(5, 1, "abcde" + E + "[3G" + E + "[K");
        Check(Row(t, 0) == "ab", "EL 0");
        t = New(5, 1, "abcde" + E + "[3G" + E + "[1K");
        Check(Row(t, 0) == "   de", "EL 1");
        t = New(5, 1, "abcde" + E + "[2K");
        Check(Row(t, 0) == "", "EL 2");
        t = New(5, 1, "abcde" + E + "[2G" + E + "[2X");
        Check(Row(t, 0) == "a  de", "ECH");
        t = New(5, 1, "abcde" + E + "[2G" + E + "[2@");
        Check(Row(t, 0) == "a  bc", "ICH");
        t = New(5, 1, "abcde" + E + "[2G" + E + "[2P");
        Check(Row(t, 0) == "ade", "DCH");
        t = New(5, 1, "abcde" + E + "[2G" + E + "[99P");
        Check(Row(t, 0) == "a", "DCH clamps");

        t = New(5, 4, "a\r\nb\r\nc\r\nd" + E + "[2;3H" + E + "[L");
        Check(Row(t, 0) == "a" && Row(t, 1) == "" && Row(t, 2) == "b" && Row(t, 3) == "c" && t.CursorX == 0, "IL");
        t = New(5, 4, "a\r\nb\r\nc\r\nd" + E + "[2H" + E + "[2M");
        Check(Row(t, 1) == "d" && Row(t, 2) == "" && Row(t, 3) == "", "DL");
        t = New(5, 4, "a\r\nb\r\nc\r\nd" + E + "[2;3r" + E + "[2H" + E + "[M");
        Check(Row(t, 1) == "c" && Row(t, 2) == "" && Row(t, 3) == "d", "DL inside a scroll region");
        t = New(5, 4, "a\r\nb\r\nc\r\nd" + E + "[S");
        Check(Row(t, 0) == "b" && Row(t, 3) == "" && t.ScrollbackCount == 0, "SU doesn't feed the scrollback");
        t = New(5, 4, "a\r\nb\r\nc\r\nd" + E + "[2T");
        Check(Row(t, 0) == "" && Row(t, 2) == "a" && Row(t, 3) == "b", "SD");
        t = New(5, 4, "a\r\nb" + E + "[H" + E + "M");
        Check(Row(t, 0) == "" && Row(t, 1) == "a", "RI at the top scrolls down");

        // Erase uses the current background (BCE).
        t = New(5, 2, E + "[44m" + E + "[2J");
        Check(At(t, 0, 0).Bg == 4 && At(t, 4, 1).Bg == 4 && At(t, 0, 0).Rune == ' ', "ED with a background colour");
        t = New(5, 2, E + "[42m" + E + "[K" + E + "[0m");
        Check(At(t, 3, 0).Bg == 2 && At(t, 3, 1).Bg == TermColor.Default, "EL with a background colour");
        t = New(5, 3, E + "[45m\n\n\n");
        Check(At(t, 0, 2).Bg == 5, "scrolled-in lines take the background colour");
    }

    static void Scrolling()
    {
        var t = New(10, 3, "1\r\n2\r\n3\r\n4\r\n5");
        Check(t.ScrollbackCount == 2, "lines scrolled off go to the scrollback");
        Check(t.GetText(0, 0, 0, 10) == "1" && t.GetText(1, 0, 1, 10) == "2", "scrollback order oldest first");
        Check(Row(t, 0) == "3" && Row(t, 2) == "5", "screen after scrolling");

        t = New(10, 2, "", 3);
        for (int i = 0; i < 10; i++) Feed(t, i + "\r\n");
        Check(t.ScrollbackCount == 3, "scrollback capped");
        Check(t.GetText(0, 0, 0, 10) == "6" && t.GetText(2, 0, 2, 10) == "8", "oldest lines dropped at the cap");
        Check(Row(t, 0) == "9", "screen after the cap");

        t = New(10, 2, "", 0);
        Feed(t, "a\r\nb\r\nc");
        Check(t.ScrollbackCount == 0 && Row(t, 0) == "b", "no scrollback when its size is 0");

        t = New(10, 4, E + "[1;3r" + E + "[3H" + "x\ny\nz");
        Check(t.ScrollbackCount == 0, "a partial scroll region doesn't feed the scrollback");
        Check(Row(t, 0) == "x" && Row(t, 1) == " y" && Row(t, 2) == "  z" && Row(t, 3) == "", "scrolling inside the region");

        t = New(10, 2, "a\r\nb\r\nc" + E + "[3J");
        Check(t.ScrollbackCount == 0 && Row(t, 1) == "c", "ED 3 clears the scrollback only");

        // A wrapped line keeps its flag in the scrollback.
        t = New(4, 2, "abcdefgh\r\nx\r\n");
        Check(t.IsWrapped(0) && !t.IsWrapped(1), "wrap flag carried into the scrollback");
        Check(t.GetText(0, 0, 1, 4) == "abcdefgh", "wrapped scrollback text joins");
    }

    static void AltScreen()
    {
        var t = New(10, 3, "a\r\nb\r\nc\r\nd\r\nmain" + E + "[1;3H");
        int before = t.ScrollbackCount;
        Feed(t, E + "[?1049h");
        Check(t.AltScreen && t.ScrollbackCount == 0, "1049 shows the alt screen without scrollback");
        Check(Row(t, 0) == "" && Row(t, 2) == "", "alt screen starts clear");
        for (int i = 0; i < 20; i++) Feed(t, "alt" + i + "\r\n");
        Check(t.ScrollbackCount == 0, "alt screen never gains scrollback");
        Feed(t, E + "[?1049l");
        Check(!t.AltScreen && t.ScrollbackCount == before, "back on main, scrollback untouched");
        Check(Row(t, 2) == "main", "main screen content kept");
        Cursor(t, 2, 0, "1049 restores the cursor");

        Feed(t, E + "[?1049hjunk" + E + "[?1049l" + E + "[?1049h");
        Check(Row(t, 0) == "", "1049 clears the alt screen on each entry");
        Feed(t, E + "[?1049l" + E + "[?47h" + E + "[Hkeep" + E + "[?47l" + E + "[?47h");
        Check(Row(t, 0) == "keep", "47 doesn't clear the alt screen");
        Feed(t, E + "[?47l");
    }

    static void Colours()
    {
        var t = New(20, 2, E + "[31mA" + E + "[38;5;200mB" + E + "[38;2;1;2;3mC" + E + "[38:2::4:5:6mD" + E + "[38:2:7:8:9mE" +
                           E + "[38:5:99mF");
        Check(At(t, 0, 0).Fg == 1, "SGR 31");
        Check(At(t, 1, 0).Fg == 200, "SGR 38;5");
        Check(At(t, 2, 0).Fg == TermColor.Rgb(1, 2, 3), "SGR 38;2");
        Check(At(t, 3, 0).Fg == TermColor.Rgb(4, 5, 6), "SGR 38:2::r:g:b");
        Check(At(t, 4, 0).Fg == TermColor.Rgb(7, 8, 9), "SGR 38:2:r:g:b");
        Check(At(t, 5, 0).Fg == 99, "SGR 38:5:n");
        Check(TermColor.IsRgb(At(t, 2, 0).Fg) && !TermColor.IsRgb(At(t, 1, 0).Fg), "IsRgb");

        t = New(20, 2, E + "[48;5;17mA" + E + "[94;103mB" + E + "[39;49mC" + E + "[48;2;255;0;10mD" + E + "[42;1mE" + E + "[mF");
        Check(At(t, 0, 0).Bg == 17, "SGR 48;5");
        Check(At(t, 1, 0).Fg == 12 && At(t, 1, 0).Bg == 11, "bright colours");
        Check(At(t, 2, 0).Fg == TermColor.Default && At(t, 2, 0).Bg == TermColor.Default, "SGR 39 / 49");
        Check(At(t, 3, 0).Bg == TermColor.Rgb(255, 0, 10), "SGR 48;2");
        Check(At(t, 4, 0).Bg == 2 && (At(t, 4, 0).Attr & CellAttr.Bold) != 0, "colour and bold in one SGR");
        Check(At(t, 5, 0).Bg == TermColor.Default && At(t, 5, 0).Attr == CellAttr.None, "SGR with no params resets");

        t = New(20, 2, E + "[1;2;3;4;5;7;8;9mA" + E + "[22;23;24;25;27;28;29mB" + E + "[4:2mC" + E + "[4:0mD" + E + "[21mE" +
                       E + "[4:3mF" + E + "[24mG");
        var all = CellAttr.Bold | CellAttr.Faint | CellAttr.Italic | CellAttr.Underline | CellAttr.Blink | CellAttr.Inverse |
                  CellAttr.Hidden | CellAttr.Strike;
        Check(At(t, 0, 0).Attr == all, "attributes on");
        Check(At(t, 1, 0).Attr == CellAttr.None, "attributes off");
        Check(At(t, 2, 0).Attr == CellAttr.DoubleUnderline, "4:2 double underline");
        Check(At(t, 3, 0).Attr == CellAttr.None, "4:0 no underline");
        Check(At(t, 4, 0).Attr == CellAttr.DoubleUnderline, "21 double underline");
        Check(At(t, 5, 0).Attr == CellAttr.Underline, "4:3 curly shows as single");
        Check(At(t, 6, 0).Attr == CellAttr.None, "24 clears underline");
        t = New(20, 2, E + "[38;5mA" + E + "[1mB");
        Check(At(t, 1, 0).Attr == CellAttr.Bold, "a malformed 38 doesn't break later SGRs");
    }

    static void Unicode()
    {
        var t = New(10, 2);
        foreach (var b in Encoding.UTF8.GetBytes("é")) t.Feed(new[] { b });
        Check(At(t, 0, 0).Rune == 'é' && t.CursorX == 1, "UTF-8 split byte by byte");
        foreach (var b in Encoding.UTF8.GetBytes("😀")) t.Feed(new[] { b });
        Check(At(t, 1, 0).Rune == 0x1F600 && (At(t, 1, 0).Attr & CellAttr.Wide) != 0, "emoji split across Feeds");
        Check((At(t, 2, 0).Attr & CellAttr.WideTail) != 0 && t.CursorX == 3, "emoji takes two cells");
        t.Feed(new byte[] { 0xFF, (byte)'a', 0xE4, 0xB8, (byte)'b' });
        Check(At(t, 3, 0).Rune == 0xFFFD && At(t, 4, 0).Rune == 'a' && At(t, 5, 0).Rune == 0xFFFD && At(t, 6, 0).Rune == 'b',
            "invalid UTF-8 becomes U+FFFD and recovers");

        t = New(10, 2, "中文x");
        Check((At(t, 0, 0).Attr & CellAttr.Wide) != 0 && (At(t, 1, 0).Attr & CellAttr.WideTail) != 0, "CJK is wide");
        Check(At(t, 4, 0).Rune == 'x' && t.CursorX == 5, "after two wide chars");
        Check(Row(t, 0) == "中文x", "GetText skips wide tails");

        t = New(5, 2, "abcd中");
        Check(Row(t, 0) == "abcd" && Row(t, 1) == "中" && t.IsWrapped(0), "a wide char at the last column wraps first");
        t = New(5, 2, "abc中");
        Check(Row(t, 0) == "abc中" && t.CursorX == 4 && t.CursorY == 0, "a wide char that just fits");

        t = New(10, 2, "éx");
        Check(At(t, 1, 0).Rune == 'x' && t.CursorX == 2, "combining marks don't move the cursor");
        t = New(10, 2, "a‍b️c");
        Check(Row(t, 0) == "abc", "ZWJ and variation selectors are dropped");

        t = New(10, 2, "中" + E + "[1GX");
        Check(At(t, 0, 0).Rune == 'X' && (At(t, 1, 0).Attr & CellAttr.WideTail) == 0, "overwriting a wide head clears its tail");

        t = New(10, 3, E + "(0lqqk\r\nx  x\r\nmqqj" + E + "(Bq");
        Check(Row(t, 0) == "┌──┐" && Row(t, 1) == "│  │" && Row(t, 2) == "└──┘q", "DEC line drawing");
        t = New(10, 1, E + "(0ntuvw" + E + "(Bntuvw");
        Check(Row(t, 0) == "┼├┤┴┬ntuvw", "DEC tees and ESC ( B back to ASCII");
    }

    static void Strings()
    {
        var titles = new List<string>();
        var t = New(20, 2);
        t.TitleChanged += titles.Add;
        Feed(t, E + "]0;hello\u0007");
        Check(t.Title == "hello" && titles.Count == 1 && titles[0] == "hello", "OSC 0 with BEL");
        Feed(t, E + "]2;wörld" + E + "\\");
        Check(t.Title == "wörld" && titles.Count == 2, "OSC 2 with ESC \\");
        Feed(t, E + "]1;icon\u0007" + E + "]4;1;rgb:ff/00/00\u0007" + E + "]133;A\u0007" + E + "]9;note\u0007");
        Check(t.Title == "wörld" && titles.Count == 2 && Row(t, 0) == "", "other OSCs are ignored silently");
        Feed(t, E + "]8;;https://example.com" + E + "\\link" + E + "]8;;" + E + "\\!");
        Check(Row(t, 0) == "link!", "OSC 8 hyperlinks keep the text");
        Feed(t, E + "P1$r0m" + E + "\\" + E + "_apc" + E + "\\" + E + "^pm" + E + "\\?");
        Check(Row(t, 0) == "link!?", "DCS, APC and PM are swallowed");
        Feed(t, E + "]0;" + new string('x', 100000) + "\u0007");
        Check(t.Title.Length <= 8192 && t.Title.Length > 0, "huge OSC is capped");
        Feed(t, E + "]0;split");
        Feed(t, " title\u0007");
        Check(t.Title == "split title", "OSC split across Feeds");
    }

    static void RepliesAndModes()
    {
        var replies = new List<string>();
        var t = New(80, 24);
        t.Reply += replies.Add;
        Feed(t, E + "[5;10H" + E + "[6n");
        Check(replies.Last() == E + "[5;10R", "DSR 6n reply");
        Feed(t, E + "[5n");
        Check(replies.Last() == E + "[0n", "DSR 5n reply");
        Feed(t, E + "[c");
        Check(replies.Last().StartsWith(E + "[?") && replies.Last().EndsWith("c"), "DA1 reply");
        Feed(t, E + "[>c");
        Check(replies.Last() == E + "[>0;10;1c", "DA2 reply");
        Feed(t, E + "[?2004h" + E + "[?2004$p");
        Check(replies.Last() == E + "[?2004;1$y", "DECRQM reply");
        Feed(t, E + "[?2004l" + E + "[?2004$p");
        Check(replies.Last() == E + "[?2004;2$y", "DECRQM reply when reset");

        Check(!t.AppCursorKeys && !t.BracketedPaste && t.Mouse == MouseTracking.Off && t.CursorVisible, "default modes");
        Feed(t, E + "[?1h" + E + "[?1000;1006h" + E + "[?25l" + E + "[?1004h" + E + "[?5h" + E + "=" + E + "[?2026;2004h");
        Check(t.AppCursorKeys, "DECCKM");
        Check(t.BracketedPaste, "bracketed paste");
        Check(t.Mouse == MouseTracking.Normal && t.SgrMouse, "mouse 1000 + 1006");
        Check(!t.CursorVisible, "DECTCEM off");
        Check(t.FocusEvents && t.ReverseVideo && t.AppKeypad, "focus events, DECSCNM and keypad");
        Feed(t, E + "[?1003h");
        Check(t.Mouse == MouseTracking.AnyEvent, "mouse 1003");
        Feed(t, E + "[?1002h");
        Check(t.Mouse == MouseTracking.ButtonEvent, "mouse 1002");
        Feed(t, E + "[?1002l" + E + "[?1l" + E + "[?2004l" + E + "[?25h" + E + ">");
        Check(t.Mouse == MouseTracking.Off && !t.AppCursorKeys && !t.BracketedPaste && t.CursorVisible && !t.AppKeypad,
            "modes reset");

        Feed(t, E + "[5 q");
        Check(t.CursorShape == CursorShape.Bar && t.CursorBlink, "DECSCUSR 5");
        Feed(t, E + "[2 q");
        Check(t.CursorShape == CursorShape.Block && !t.CursorBlink, "DECSCUSR 2");
        Feed(t, E + "[4 q");
        Check(t.CursorShape == CursorShape.Underline && !t.CursorBlink, "DECSCUSR 4");
        Feed(t, E + "[0 q");
        Check(t.CursorShape == CursorShape.Block && t.CursorBlink, "DECSCUSR 0");

        // XTWINOPS and unknown sequences are ignored without printing.
        Feed(t, E + "[H" + E + "[2K" + E + "[22;0t" + E + "[?9999h" + E + "[999z" + E + "[=5u");
        Check(Row(t, 0) == "", "unknown sequences are silent");

        long v = t.Version;
        Feed(t, "x");
        Check(t.Version > v, "Version goes up on Feed");

        // RIS
        t = New(10, 3, "a\r\nb\r\nc\r\nd" + E + "[31m" + E + "[?1h" + E + "[?1049h" + E + "[2;3r" + E + "c");
        Check(!t.AltScreen && !t.AppCursorKeys && t.ScrollbackCount == 0 && Row(t, 0) == "", "RIS resets screen and modes");
        Cursor(t, 0, 0, "RIS homes the cursor");
        Feed(t, "x\r\ny\r\nz\r\nw");
        Check(At(t, 0, 2).Fg == TermColor.Default && t.ScrollbackCount == 1, "RIS resets attributes and the region");

        // DECSTR soft reset keeps the screen.
        t = New(10, 3, "keep" + E + "[?25l" + E + "[1m" + E + "[!p" + "x");
        Check(Row(t, 0) == "keepx" && t.CursorVisible && At(t, 4, 0).Attr == CellAttr.None, "DECSTR");
    }

    static void Resizing()
    {
        var t = New(10, 5, "1\r\n2\r\n3\r\n4\r\n5");
        t.Resize(10, 3);
        Check(t.Rows == 3 && t.ScrollbackCount == 2 && Row(t, 0) == "3" && Row(t, 2) == "5", "shrink pushes lines into the scrollback");
        Cursor(t, 1, 2, "shrink keeps the cursor line");
        t.Resize(10, 5);
        Check(t.ScrollbackCount == 0 && Row(t, 0) == "1" && Row(t, 4) == "5", "grow pulls lines back from the scrollback");
        Cursor(t, 1, 4, "grow keeps the cursor on its line");

        t = New(10, 5, "top");
        t.Resize(10, 2);
        Check(t.ScrollbackCount == 0 && Row(t, 0) == "top", "shrink with the cursor at the top drops blank lines");
        t.Resize(10, 6);
        Check(Row(t, 0) == "top" && t.CursorY == 0 && t.Rows == 6, "grow with the cursor at the top adds blank lines");

        t.Resize(4, 6);
        Check(t.Cols == 4 && t.GetLine(t.ScrollbackCount).Length == 4 && Row(t, 0) == "top", "narrower");
        t.Resize(20, 6);
        Check(t.GetLine(t.ScrollbackCount).Length == 20 && Row(t, 0) == "top", "wider");
        Feed(t, E + "[H\t\t");
        Cursor(t, 16, 0, "tab stops extend on widening");

        t = New(10, 4, "abcdefghij" + E + "[99;99H");
        t.Resize(3, 2);
        Cursor(t, 2, 1, "cursor clamped by resize");
        Feed(t, "xyz\r\nmore");
        Check(t.CursorX < 3 && t.CursorY < 2, "printing after a resize stays in range");

        t = New(10, 4, E + "[?1049hALT");
        t.Resize(8, 2);
        Check(t.AltScreen && t.ScrollbackCount == 0 && Row(t, 0) == "ALT", "alt screen resizes without scrollback");
        Feed(t, E + "[?1049l");
        Check(!t.AltScreen && t.Rows == 2 && t.Cols == 8, "main screen resized underneath");

        t = New(5, 2, "中中x");
        t.Resize(3, 2);
        Check((At(t, 2, 0).Attr & CellAttr.Wide) == 0, "a wide char cut by a resize is blanked");
        t.Resize(0, 0);
        Check(t.Cols == 1 && t.Rows == 1, "resize to at least 1x1");
    }

    static void Text()
    {
        var t = New(5, 5, "abcdefg\r\nhi   \r\n\r\nend");
        Check(t.IsWrapped(0) && !t.IsWrapped(1), "wrap flags");
        Check(t.GetText(0, 0, 4, 5) == "abcdefg\r\nhi\r\n\r\nend", "GetText joins wraps and trims trailing blanks");
        Check(t.GetText(0, 2, 1, 1) == "cdef", "GetText partial range");
        Check(t.GetText(2, 0, 2, 5) == "hi", "GetText single line");
        Check(t.GetText(-10, -3, 99, 99) == "abcdefg\r\nhi\r\n\r\nend", "GetText clamps out-of-range positions");
        Check(t.GetText(4, 5, 0, 0) == "abcdefg\r\nhi\r\n\r\nend", "GetText with reversed ends");
        Check(t.GetText(50, 0, 60, 0) == "", "GetText past the end is empty");
        Check(t.GetLine(-1).Length == 0 && t.GetLine(999).Length == 0 && !t.IsWrapped(999), "out-of-range lines are empty");

        t = New(4, 2, "ab  cd");
        Check(t.GetText(0, 0, 1, 4) == "ab  cd", "a blank at the wrap point is kept");
    }

    static void Robustness()
    {
        var rng = new Random(12345);
        var t = new TerminalBuffer(80, 24, 500);
        var replies = 0;
        t.Reply += _ => replies++;
        var bytes = new byte[200 * 1024];
        rng.NextBytes(bytes);
        // Salt the noise with ESC and CSI starts so the parser goes everywhere.
        for (int i = 0; i < bytes.Length; i += 7) bytes[i] = (byte)(rng.Next(4) switch { 0 => 0x1B, 1 => (byte)'[', 2 => (byte)';', _ => (byte)'0' + rng.Next(10) });
        for (int i = 0; i < bytes.Length; i += 4096)
        {
            t.Feed(bytes.AsSpan(i, Math.Min(4096, bytes.Length - i)));
            if (i % 65536 == 0) t.Resize(20 + rng.Next(100), 5 + rng.Next(40));
            Check(t.CursorX >= 0 && t.CursorX < t.Cols && t.CursorY >= 0 && t.CursorY < t.Rows, "fuzz keeps the cursor in range");
        }
        Feed(t, E + "c" + E + "[?1049l" + E + "[r");
        var all = t.GetText(0, 0, t.ScrollbackCount + t.Rows - 1, t.Cols);
        Check(all != null, "GetText after fuzz");
        for (int line = 0; line < t.ScrollbackCount + t.Rows; line++)
            Check(t.GetLine(line) != null, "every line exists after fuzz");
        t.Resize(80, 24);
        var big = string.Concat(Enumerable.Range(0, 3000).Select(i => E + "[" + i + ";" + (i * 7) + "H" + (char)('a' + i % 26)));
        Feed(t, big + E + "[99999999999999999999A" + E + "[" + string.Join(";", Enumerable.Range(0, 500)) + "m");
        Check(t.CursorY == 0 && t.CursorX < t.Cols, "huge parameters and parameter counts are capped");

        // Throughput: 5 MB of printable text with newlines in under 2 s.
        var line80 = Encoding.ASCII.GetBytes(new string('x', 78) + "\r\n");
        var chunk = new byte[64 * 1024];
        for (int i = 0; i < chunk.Length; i++) chunk[i] = line80[i % line80.Length];
        var perf = new TerminalBuffer(120, 40);
        perf.Feed(chunk);   // warm up
        var sw = Stopwatch.StartNew();
        int fed = 0;
        while (fed < 5 * 1024 * 1024) { perf.Feed(chunk); fed += chunk.Length; }
        sw.Stop();
        Check(sw.Elapsed.TotalSeconds < 2, $"5 MB took {sw.Elapsed.TotalMilliseconds:F0} ms");
        Check(perf.ScrollbackCount == 5000, "perf run fills the scrollback to its cap");
        Console.WriteLine($"  terminal: 5 MB fed in {sw.Elapsed.TotalMilliseconds:F0} ms");
    }
}
