using System;
using System.Globalization;
using System.Text;

// The terminal emulator core: a screen of cells (main and alternate), the scrollback, the cursor and the modes,
// driven by VtParser. Behaves like xterm closely enough for shells under ConPTY and full-screen TUIs. Pure logic, no WPF.
namespace SkreetOs
{
    public sealed class TerminalBuffer : ITerminalScreen, IVtHandler
    {
        sealed class Screen
        {
            public Cell[][] Lines;
            public bool[] Wrapped;
            public SavedCursor Saved;   // DECSC / CSI s / 1049 save slot; xterm keeps one per screen
        }

        struct SavedCursor
        {
            public bool Set;
            public int X, Y;
            public bool PendingWrap;
            public int Fg, Bg;
            public CellAttr Attr;
            public bool Origin, DecGraphics;
        }

        // DEC Special Graphics for 0x60..0x7E (ESC ( 0): the line-drawing set TUIs use for boxes.
        static readonly int[] DecGraphicsMap =
        {
            0x25C6, 0x2592, 0x2409, 0x240C, 0x240D, 0x240A, 0x00B0, 0x00B1, 0x2424, 0x240B, 0x2518, 0x2510, 0x250C,
            0x2514, 0x253C, 0x23BA, 0x23BB, 0x2500, 0x23BC, 0x23BD, 0x251C, 0x2524, 0x2534, 0x252C, 0x2502, 0x2264,
            0x2265, 0x03C0, 0x2260, 0x00A3, 0x00B7,
        };

        const int MaxTitleLength = 1024;

        readonly VtParser parser;
        readonly int scrollbackCap;

        // Scrollback ring: grows up to scrollbackCap, then the oldest line's array is recycled for the new bottom line.
        Cell[][] sb = Array.Empty<Cell[]>();
        bool[] sbWrapped = Array.Empty<bool>();
        int sbStart, sbCount;

        Screen main, alt, scr;
        Cell[][] scratch = Array.Empty<Cell[]>();   // reused by scrolling to rotate line arrays
        int cols, rows;
        int x, y;
        bool pendingWrap;            // xterm's "last column" flag: the next printable wraps first
        int fg = TermColor.Default, bg = TermColor.Default;
        CellAttr attr;
        int top, bottom;             // scroll region, inclusive
        bool origin, autoWrap = true, insertMode, newLineMode, decGraphics;
        bool[] tabs;
        int lastPrinted;             // for REP
        long version;

        public TerminalBuffer(int cols, int rows, int scrollbackLines = 5000)
        {
            this.cols = Math.Max(1, cols);
            this.rows = Math.Max(1, rows);
            scrollbackCap = Math.Max(0, scrollbackLines);
            parser = new VtParser(this);
            main = NewScreen(this.cols, this.rows);
            alt = NewScreen(this.cols, this.rows);
            scr = main;
            bottom = this.rows - 1;
            tabs = new bool[this.cols];
            ResetTabs(0);
        }

        // ---------------- ITerminalScreen ----------------

        public int Cols => cols;
        public int Rows => rows;
        public int ScrollbackCount => scr == alt ? 0 : sbCount;
        public long LinesDropped { get; private set; }
        public int CursorX => x;
        public int CursorY => y;
        public bool CursorVisible { get; private set; } = true;
        public CursorShape CursorShape { get; private set; }
        public bool CursorBlink { get; private set; } = true;
        public bool CursorStyleSet { get; private set; }
        public bool AltScreen => scr == alt;
        public bool AppCursorKeys { get; private set; }
        public bool AppKeypad { get; private set; }
        public bool BracketedPaste { get; private set; }
        public MouseTracking Mouse { get; private set; }
        public bool SgrMouse { get; private set; }
        public bool FocusEvents { get; private set; }
        public bool ReverseVideo { get; private set; }
        public string Title { get; private set; } = "";
        public long Version => version;

        public event Action<string> Reply;
        public event Action Bell;
        public event Action<string> TitleChanged;

        public Cell[] GetLine(int line)
        {
            int sbc = ScrollbackCount;
            if (line < 0 || line >= sbc + rows) return Array.Empty<Cell>();
            return line < sbc ? sb[(sbStart + line) % sb.Length] : scr.Lines[line - sbc];
        }

        public bool IsWrapped(int line)
        {
            int sbc = ScrollbackCount;
            if (line < 0 || line >= sbc + rows) return false;
            return line < sbc ? sbWrapped[(sbStart + line) % sb.Length] : scr.Wrapped[line - sbc];
        }

        public void Feed(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty) return;
            parser.Feed(utf8);
            version++;
        }

        public void Resize(int newCols, int newRows)
        {
            newCols = Math.Max(1, newCols);
            newRows = Math.Max(1, newRows);
            if (newCols == cols && newRows == rows) return;

            bool onAlt = scr == alt;
            // The main screen keeps its cursor line visible; while the alt screen is up, that's the cursor 1049 saved.
            int mainY = onAlt ? (main.Saved.Set ? main.Saved.Y : y) : y;
            int newMainY = ResizeScreen(main, mainY, true, newCols, newRows);
            int newAltY = ResizeScreen(alt, onAlt ? y : 0, false, newCols, newRows);
            if (onAlt) { y = newAltY; if (main.Saved.Set) main.Saved.Y = newMainY; }
            else
            {
                y = newMainY;
                alt.Saved.Y = Math.Min(alt.Saved.Y, newRows - 1);
            }
            main.Saved.X = Math.Min(main.Saved.X, newCols - 1);
            alt.Saved.X = Math.Min(alt.Saved.X, newCols - 1);
            if (!onAlt && main.Saved.Set) main.Saved.Y = Math.Min(main.Saved.Y, newRows - 1);

            var newTabs = new bool[newCols];
            Array.Copy(tabs, newTabs, Math.Min(tabs.Length, newCols));
            int oldCols = cols;
            cols = newCols;
            rows = newRows;
            tabs = newTabs;
            if (newCols > oldCols) ResetTabs(oldCols);
            x = Math.Min(x, cols - 1);
            y = Math.Clamp(y, 0, rows - 1);
            pendingWrap = false;
            top = 0;
            bottom = rows - 1;
            if (scratch.Length < rows) scratch = new Cell[rows][];
            version++;
        }

        public string GetText(int startLine, int startCol, int endLine, int endCol)
        {
            int total = ScrollbackCount + rows;
            if (total == 0) return "";
            if (startLine > endLine || (startLine == endLine && startCol > endCol))
            {
                (startLine, endLine) = (endLine, startLine);
                (startCol, endCol) = (endCol, startCol);
            }
            if (endLine < 0 || startLine >= total) return "";
            if (startLine < 0) { startLine = 0; startCol = 0; }
            if (endLine >= total) { endLine = total - 1; endCol = int.MaxValue; }

            var sbText = new StringBuilder();
            for (int line = startLine; line <= endLine; line++)
            {
                var cells = GetLine(line);
                int from = line == startLine ? Math.Clamp(startCol, 0, cells.Length) : 0;
                int to = line == endLine ? Math.Clamp(endCol, 0, cells.Length) : cells.Length;
                bool wrapped = line < endLine && IsWrapped(line);
                int lineStart = sbText.Length;
                for (int i = from; i < to; i++)
                {
                    var cell = cells[i];
                    if ((cell.Attr & CellAttr.WideTail) != 0) continue;
                    AppendRune(sbText, cell.Rune);
                }
                // Trailing blanks are padding unless the line runs on into the next.
                if (!wrapped)
                {
                    int end = sbText.Length;
                    while (end > lineStart && sbText[end - 1] == ' ') end--;
                    sbText.Length = end;
                }
                if (line < endLine && !wrapped) sbText.Append("\r\n");
            }
            return sbText.ToString();
        }

        static void AppendRune(StringBuilder sbText, int rune)
        {
            if (rune <= 0) sbText.Append(' ');
            else if (rune < 0x10000) sbText.Append((char)rune);
            else if (rune <= 0x10FFFF)
            {
                rune -= 0x10000;
                sbText.Append((char)(0xD800 + (rune >> 10)));
                sbText.Append((char)(0xDC00 + (rune & 0x3FF)));
            }
            else sbText.Append('�');
        }

        // ---------------- Printing and C0 controls ----------------

        void IVtHandler.Print(int c) => Print(c);

        void Print(int c)
        {
            if (decGraphics && c >= 0x60 && c <= 0x7E) c = DecGraphicsMap[c - 0x60];
            int w = c < 0x300 ? 1 : CharWidth(c);
            if (w == 0) return;
            if (w == 2 && cols < 2) { c = '?'; w = 1; }

            if (pendingWrap)
            {
                if (autoWrap) { scr.Wrapped[y] = true; x = 0; Index(); }
                pendingWrap = false;
            }
            if (w == 2 && x == cols - 1)
            {
                // A wide character never splits: blank the last column and wrap first.
                if (autoWrap)
                {
                    PutBlank(scr.Lines[y], x);
                    scr.Wrapped[y] = true;
                    x = 0;
                    Index();
                }
                else x = cols - 2;
            }

            var line = scr.Lines[y];
            if (insertMode) InsertCells(line, x, w);
            // Overwriting half of a wide character blanks the other half.
            if ((line[x].Attr & CellAttr.WideTail) != 0 && x > 0) PutBlank(line, x - 1);
            int last = x + w - 1;
            if ((line[last].Attr & CellAttr.Wide) != 0 && last + 1 < cols) PutBlank(line, last + 1);

            line[x].Rune = c;
            line[x].Fg = fg;
            line[x].Bg = bg;
            line[x].Attr = w == 2 ? attr | CellAttr.Wide : attr;
            if (w == 2)
            {
                line[x + 1].Rune = ' ';
                line[x + 1].Fg = fg;
                line[x + 1].Bg = bg;
                line[x + 1].Attr = attr | CellAttr.WideTail;
            }
            lastPrinted = c;
            x += w;
            if (x >= cols)
            {
                x = cols - 1;
                pendingWrap = autoWrap;
            }
        }

        static void PutBlank(Cell[] line, int i)
        {
            line[i].Rune = ' ';
            line[i].Attr &= ~(CellAttr.Wide | CellAttr.WideTail);
        }

        void IVtHandler.Execute(int c)
        {
            switch (c)
            {
                case 0x07: Bell?.Invoke(); break;
                case 0x08:
                    // xterm: with the wrap pending, BS lands one left of the last column.
                    pendingWrap = false;
                    if (x > 0) x--;
                    break;
                case 0x09: pendingWrap = false; x = NextTab(x); break;
                case 0x0A:
                case 0x0B:
                case 0x0C:
                    pendingWrap = false;
                    Index();
                    if (newLineMode) x = 0;
                    break;
                case 0x0D: pendingWrap = false; x = 0; break;
            }
        }

        // ---------------- ESC ----------------

        void IVtHandler.EscDispatch(int inter, char final)
        {
            if (inter == 0)
            {
                switch (final)
                {
                    case '7': SaveCursor(); break;
                    case '8': RestoreCursor(); break;
                    case 'D': pendingWrap = false; Index(); break;
                    case 'E': pendingWrap = false; x = 0; Index(); break;
                    case 'M': pendingWrap = false; ReverseIndex(); break;
                    case 'H': tabs[x] = true; break;
                    case 'c': FullReset(); break;
                    case '=': AppKeypad = true; break;
                    case '>': AppKeypad = false; break;
                }
            }
            else if (inter == '(') decGraphics = final == '0';
            else if (inter == '#' && final == '8') AlignmentTest();
        }

        // ---------------- CSI ----------------

        void IVtHandler.CsiDispatch(VtParams p, char prefix, int inter, char final)
        {
            if (prefix == '?') { PrivateCsi(p, inter, final); return; }
            if (prefix == '>')
            {
                if (final == 'c' && inter == 0 && p.Raw(0) == 0) Reply?.Invoke("\x1b[>0;10;1c");
                return;
            }
            if (prefix != '\0') return;
            if (inter != 0)
            {
                if (inter == ' ' && final == 'q') SetCursorStyle(p.Raw(0));
                else if (inter == '!' && final == 'p') SoftReset();
                else if (inter == '$' && final == 'p') ReportMode(p.Raw(0), false);
                return;
            }

            int n = p.Get(0, 1);
            switch (final)
            {
                case 'A': CursorUp(n); break;
                case 'B':
                case 'e': CursorDown(n); break;
                case 'C':
                case 'a': pendingWrap = false; x = Math.Min(cols - 1, x + n); break;
                case 'D': pendingWrap = false; x = Math.Max(0, x - n); break;
                case 'E': CursorDown(n); x = 0; break;
                case 'F': CursorUp(n); x = 0; break;
                case 'G':
                case '`': pendingWrap = false; x = Math.Clamp(n - 1, 0, cols - 1); break;
                case 'H':
                case 'f': MoveTo(p.Get(1, 1) - 1, p.Get(0, 1) - 1); break;
                case 'd': MoveTo(x, n - 1); break;
                case 'I': pendingWrap = false; for (int i = 0; i < n && x < cols - 1; i++) x = NextTab(x); break;
                case 'Z': pendingWrap = false; for (int i = 0; i < n && x > 0; i++) x = PrevTab(x); break;
                case 'J': EraseDisplay(p.Raw(0)); break;
                case 'K': EraseLine(p.Raw(0)); break;
                case 'X': EraseChars(n); break;
                case '@': pendingWrap = false; InsertCells(scr.Lines[y], x, n); break;
                case 'P': DeleteChars(n); break;
                case 'L': InsertLines(n); break;
                case 'M': DeleteLines(n); break;
                case 'S': ScrollUp(top, bottom, n, false); break;
                case 'T': if (p.Count <= 1) ScrollDown(top, bottom, n); break;
                case 'r': SetScrollRegion(p.Get(0, 1), p.Get(1, rows)); break;
                case 'm': Sgr(p); break;
                case 'b':
                    if (lastPrinted != 0)
                    {
                        int count = Math.Min(n, cols * rows);
                        int rune = lastPrinted;
                        bool g = decGraphics;
                        decGraphics = false;   // the stored rune is already mapped
                        for (int i = 0; i < count; i++) Print(rune);
                        decGraphics = g;
                    }
                    break;
                case 'n':
                    if (p.Raw(0) == 5) Reply?.Invoke("\x1b[0n");
                    else if (p.Raw(0) == 6) Reply?.Invoke($"\x1b[{ReportRow()};{x + 1}R");
                    break;
                case 'c': if (p.Raw(0) == 0) Reply?.Invoke("\x1b[?62;22c"); break;
                case 'h':
                case 'l':
                    for (int i = 0; i < p.Count; i++)
                    {
                        int mode = p.Values[i];
                        if (mode == 4) insertMode = final == 'h';
                        else if (mode == 20) newLineMode = final == 'h';
                    }
                    break;
                case 's': if (p.Count == 0) SaveCursor(); break;
                case 'u': if (p.Count == 0) RestoreCursor(); break;
                case 'g':
                    if (p.Raw(0) == 0) tabs[x] = false;
                    else if (p.Raw(0) == 3) Array.Clear(tabs);
                    break;
            }
        }

        void PrivateCsi(VtParams p, int inter, char final)
        {
            if (inter == '$' && final == 'p') { ReportMode(p.Raw(0), true); return; }
            if (inter != 0) return;
            switch (final)
            {
                case 'h':
                case 'l':
                    for (int i = 0; i < p.Count; i++) SetPrivateMode(p.Values[i], final == 'h');
                    break;
                case 'n':
                    if (p.Raw(0) == 6) Reply?.Invoke($"\x1b[?{ReportRow()};{x + 1}R");
                    break;
            }
        }

        int ReportRow() => origin ? y - top + 1 : y + 1;

        void SetPrivateMode(int mode, bool on)
        {
            switch (mode)
            {
                case 1: AppCursorKeys = on; break;
                case 5: ReverseVideo = on; break;
                case 6: origin = on; MoveTo(0, 0); break;
                case 7: autoWrap = on; if (!on) pendingWrap = false; break;
                case 12: CursorBlink = on; break;
                case 25: CursorVisible = on; break;
                case 9: Mouse = on ? MouseTracking.X10 : MouseTracking.Off; break;
                case 1000: Mouse = on ? MouseTracking.Normal : MouseTracking.Off; break;
                case 1002: Mouse = on ? MouseTracking.ButtonEvent : MouseTracking.Off; break;
                case 1003: Mouse = on ? MouseTracking.AnyEvent : MouseTracking.Off; break;
                case 1004: FocusEvents = on; break;
                case 1006: SgrMouse = on; break;
                case 2004: BracketedPaste = on; break;
                case 1048: if (on) SaveCursor(); else RestoreCursor(); break;
                case 47:
                    SwitchScreen(on);
                    break;
                case 1047:
                    if (on) SwitchScreen(true);
                    else if (scr == alt) { ClearScreen(alt); SwitchScreen(false); }
                    break;
                case 1049:
                    if (on && scr != alt)
                    {
                        SaveCursor();
                        SwitchScreen(true);
                        ClearScreen(alt);
                    }
                    else if (!on && scr == alt)
                    {
                        SwitchScreen(false);
                        RestoreCursor();
                    }
                    break;
                // 2026 synchronized output and anything else: accepted, ignored.
            }
        }

        // DECRQM: 1 = set, 2 = reset, 0 = not recognised.
        void ReportMode(int mode, bool priv)
        {
            int state;
            if (priv)
            {
                bool? on = mode switch
                {
                    1 => AppCursorKeys, 5 => ReverseVideo, 6 => origin, 7 => autoWrap, 12 => CursorBlink,
                    25 => CursorVisible, 47 or 1047 or 1049 => scr == alt,
                    9 => Mouse == MouseTracking.X10, 1000 => Mouse == MouseTracking.Normal,
                    1002 => Mouse == MouseTracking.ButtonEvent, 1003 => Mouse == MouseTracking.AnyEvent,
                    1004 => FocusEvents, 1006 => SgrMouse, 2004 => BracketedPaste, 2026 => false,
                    _ => null,
                };
                state = on == null ? 0 : on.Value ? 1 : 2;
                Reply?.Invoke($"\x1b[?{mode};{state}$y");
            }
            else
            {
                state = mode == 4 ? (insertMode ? 1 : 2) : mode == 20 ? (newLineMode ? 1 : 2) : 0;
                Reply?.Invoke($"\x1b[{mode};{state}$y");
            }
        }

        void SetCursorStyle(int style)
        {
            CursorShape = style switch { 3 or 4 => CursorShape.Underline, 5 or 6 => CursorShape.Bar, _ => CursorShape.Block };
            CursorBlink = style == 0 || style % 2 == 1;
            CursorStyleSet = style is >= 1 and <= 6;   // 0 goes back to the terminal's own cursor
        }

        // ---------------- OSC ----------------

        void IVtHandler.OscDispatch(string data)
        {
            int semi = data.IndexOf(';');
            string code = semi < 0 ? data : data.Substring(0, semi);
            if (code != "0" && code != "2") return;   // 1, 4, 8, 9, 10-12, 104, 110-112, 133, 777, ...: ignored
            string title = semi < 0 ? "" : data.Substring(semi + 1);
            if (title.Length > MaxTitleLength) title = title.Substring(0, MaxTitleLength);
            Title = title;
            TitleChanged?.Invoke(title);
        }

        // ---------------- SGR ----------------

        void Sgr(VtParams p)
        {
            if (p.Count == 0) { ResetAttributes(); return; }
            var v = p.Values;
            for (int i = 0; i < p.Count; i++)
            {
                int code = Math.Max(0, v[i]);
                int subEnd = i + 1;
                while (subEnd < p.Count && p.IsSub[subEnd]) subEnd++;
                int subs = subEnd - i - 1;
                switch (code)
                {
                    case 0: ResetAttributes(); break;
                    case 1: attr |= CellAttr.Bold; break;
                    case 2: attr |= CellAttr.Faint; break;
                    case 3: attr |= CellAttr.Italic; break;
                    case 4:
                        attr &= ~(CellAttr.Underline | CellAttr.DoubleUnderline);
                        if (subs == 0) attr |= CellAttr.Underline;
                        else if (v[i + 1] == 2) attr |= CellAttr.DoubleUnderline;
                        else if (v[i + 1] != 0) attr |= CellAttr.Underline;   // single, curly, dotted, dashed
                        break;
                    case 5:
                    case 6: attr |= CellAttr.Blink; break;
                    case 7: attr |= CellAttr.Inverse; break;
                    case 8: attr |= CellAttr.Hidden; break;
                    case 9: attr |= CellAttr.Strike; break;
                    case 21: attr = (attr & ~CellAttr.Underline) | CellAttr.DoubleUnderline; break;
                    case 22: attr &= ~(CellAttr.Bold | CellAttr.Faint); break;
                    case 23: attr &= ~CellAttr.Italic; break;
                    case 24: attr &= ~(CellAttr.Underline | CellAttr.DoubleUnderline); break;
                    case 25: attr &= ~CellAttr.Blink; break;
                    case 27: attr &= ~CellAttr.Inverse; break;
                    case 28: attr &= ~CellAttr.Hidden; break;
                    case 29: attr &= ~CellAttr.Strike; break;
                    case 39: fg = TermColor.Default; break;
                    case 49: bg = TermColor.Default; break;
                    case 38:
                    case 48:
                    case 58:
                        {
                            int color = int.MinValue;
                            if (subs > 0)
                            {
                                // Colon forms: 38:5:n, 38:2::r:g:b (with colour space id), 38:2:r:g:b.
                                int kind = v[i + 1];
                                if (kind == 5 && subs >= 2) color = Index256(v[i + 2]);
                                else if (kind == 2 && subs >= 5) color = Rgb(v[i + 3], v[i + 4], v[i + 5]);
                                else if (kind == 2 && subs == 4) color = Rgb(v[i + 2], v[i + 3], v[i + 4]);
                            }
                            else if (i + 1 < p.Count)
                            {
                                int kind = v[i + 1];
                                if (kind == 5 && i + 2 < p.Count) { color = Index256(v[i + 2]); i += 2; }
                                else if (kind == 2 && i + 4 < p.Count) { color = Rgb(v[i + 2], v[i + 3], v[i + 4]); i += 4; }
                                else i = p.Count;   // malformed: stop rather than misread the rest
                            }
                            if (color != int.MinValue)
                            {
                                if (code == 38) fg = color;
                                else if (code == 48) bg = color;
                                // 58 (underline colour) isn't part of a cell.
                            }
                            break;
                        }
                    default:
                        if (code >= 30 && code <= 37) fg = code - 30;
                        else if (code >= 40 && code <= 47) bg = code - 40;
                        else if (code >= 90 && code <= 97) fg = code - 90 + 8;
                        else if (code >= 100 && code <= 107) bg = code - 100 + 8;
                        break;
                }
                if (subs > 0) i = subEnd - 1;
            }
        }

        static int Index256(int n) => Math.Clamp(n, 0, 255);

        static int Rgb(int r, int g, int b) =>
            TermColor.Rgb((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255));

        void ResetAttributes()
        {
            fg = TermColor.Default;
            bg = TermColor.Default;
            attr = CellAttr.None;
        }

        // ---------------- Cursor ----------------

        void CursorUp(int n)
        {
            pendingWrap = false;
            int min = y >= top ? top : 0;
            y = Math.Max(min, y - n);
        }

        void CursorDown(int n)
        {
            pendingWrap = false;
            int max = y <= bottom ? bottom : rows - 1;
            y = Math.Min(max, y + n);
        }

        // Absolute move; with origin mode the row counts from the top margin and stays inside the region.
        void MoveTo(int col, int row)
        {
            pendingWrap = false;
            x = Math.Clamp(col, 0, cols - 1);
            y = origin ? Math.Clamp(top + row, top, bottom) : Math.Clamp(row, 0, rows - 1);
        }

        void SaveCursor()
        {
            scr.Saved = new SavedCursor
            {
                Set = true, X = x, Y = y, PendingWrap = pendingWrap, Fg = fg, Bg = bg, Attr = attr,
                Origin = origin, DecGraphics = decGraphics,
            };
        }

        void RestoreCursor()
        {
            var s = scr.Saved;
            if (!s.Set)
            {
                // Nothing saved: xterm goes home with default attributes.
                x = 0; y = 0; pendingWrap = false; ResetAttributes(); origin = false; decGraphics = false;
                return;
            }
            x = Math.Clamp(s.X, 0, cols - 1);
            y = Math.Clamp(s.Y, 0, rows - 1);
            pendingWrap = s.PendingWrap && x == cols - 1;
            fg = s.Fg; bg = s.Bg; attr = s.Attr;
            origin = s.Origin;
            decGraphics = s.DecGraphics;
        }

        int NextTab(int col)
        {
            for (int i = col + 1; i < cols; i++) if (tabs[i]) return i;
            return cols - 1;
        }

        int PrevTab(int col)
        {
            for (int i = col - 1; i > 0; i--) if (tabs[i]) return i;
            return 0;
        }

        void ResetTabs(int from)
        {
            for (int i = from; i < tabs.Length; i++) tabs[i] = i % 8 == 0 && i != 0;
        }

        // ---------------- Scrolling ----------------

        // LF / IND: down a line, scrolling the region at its bottom margin.
        void Index()
        {
            if (y == bottom) ScrollUp(top, bottom, 1, true);
            else if (y < rows - 1) y++;
        }

        void ReverseIndex()
        {
            if (y == top) ScrollDown(top, bottom, 1);
            else if (y > 0) y--;
        }

        // Scroll lines first..last up by n. Lines leaving the top of the whole main screen go to the scrollback.
        void ScrollUp(int first, int last, int n, bool toScrollback)
        {
            int height = last - first + 1;
            n = Math.Min(n, height);
            if (n <= 0) return;
            bool save = toScrollback && scr == main && first == 0 && last == rows - 1;
            var lines = scr.Lines;
            var wrapped = scr.Wrapped;
            if (scratch.Length < n) scratch = new Cell[Math.Max(n, rows)][];
            for (int i = 0; i < n; i++)
            {
                var old = lines[first + i];
                scratch[i] = save ? PushScrollback(old, wrapped[first + i]) : old;
            }
            Array.Copy(lines, first + n, lines, first, height - n);
            Array.Copy(wrapped, first + n, wrapped, first, height - n);
            var blank = EraseCell();
            for (int i = 0; i < n; i++)
            {
                int row = last - n + 1 + i;
                lines[row] = scratch[i];
                scratch[i] = null;
                Array.Fill(lines[row], blank);
                wrapped[row] = false;
            }
        }

        void ScrollDown(int first, int last, int n)
        {
            int height = last - first + 1;
            n = Math.Min(n, height);
            if (n <= 0) return;
            var lines = scr.Lines;
            var wrapped = scr.Wrapped;
            if (scratch.Length < n) scratch = new Cell[Math.Max(n, rows)][];
            for (int i = 0; i < n; i++) scratch[i] = lines[last - n + 1 + i];
            Array.Copy(lines, first, lines, first + n, height - n);
            Array.Copy(wrapped, first, wrapped, first + n, height - n);
            var blank = EraseCell();
            for (int i = 0; i < n; i++)
            {
                lines[first + i] = scratch[i];
                scratch[i] = null;
                Array.Fill(lines[first + i], blank);
                wrapped[first + i] = false;
            }
        }

        // Adds a line to the scrollback and returns an array (recycled when the ring is full) for the new screen line.
        // The returned array's contents are stale; the caller clears it.
        Cell[] PushScrollback(Cell[] line, bool wrapped)
        {
            if (scrollbackCap == 0) return line;
            if (sbCount < scrollbackCap)
            {
                if (sbCount == sb.Length) GrowScrollback();
                int idx = (sbStart + sbCount) % sb.Length;
                sb[idx] = line;
                sbWrapped[idx] = wrapped;
                sbCount++;
                return new Cell[cols];
            }
            var oldest = sb[sbStart];
            LinesDropped++;
            sb[sbStart] = line;
            sbWrapped[sbStart] = wrapped;
            sbStart = (sbStart + 1) % sb.Length;
            return oldest.Length == cols ? oldest : new Cell[cols];
        }

        void GrowScrollback()
        {
            int size = Math.Min(scrollbackCap, Math.Max(256, sb.Length * 2));
            var lines = new Cell[size][];
            var wrapped = new bool[size];
            for (int i = 0; i < sbCount; i++)
            {
                lines[i] = sb[(sbStart + i) % sb.Length];
                wrapped[i] = sbWrapped[(sbStart + i) % sb.Length];
            }
            sb = lines;
            sbWrapped = wrapped;
            sbStart = 0;
        }

        Cell[] PopScrollback(out bool wrapped)
        {
            int idx = (sbStart + sbCount - 1) % sb.Length;
            var line = sb[idx];
            wrapped = sbWrapped[idx];
            sb[idx] = null;
            sbCount--;
            return line;
        }

        void ClearScrollback()
        {
            LinesDropped += sbCount;   // every line number moves up by the cleared count (the view's selection follows)
            Array.Clear(sb);
            sbStart = 0;
            sbCount = 0;
        }

        void SetScrollRegion(int t, int b)
        {
            b = Math.Min(b, rows);
            if (t >= b) return;
            top = t - 1;
            bottom = b - 1;
            MoveTo(0, 0);
        }

        // ---------------- Erasing and editing ----------------

        // Erased cells take the current background (xterm's BCE).
        Cell EraseCell() => new Cell { Rune = ' ', Fg = TermColor.Default, Bg = bg };

        void EraseDisplay(int mode)
        {
            pendingWrap = false;
            var blank = EraseCell();
            switch (mode)
            {
                case 0:
                    EraseLine(0);
                    for (int r = y + 1; r < rows; r++) { Array.Fill(scr.Lines[r], blank); scr.Wrapped[r] = false; }
                    break;
                case 1:
                    for (int r = 0; r < y; r++) { Array.Fill(scr.Lines[r], blank); scr.Wrapped[r] = false; }
                    EraseLine(1);
                    break;
                case 2:
                    for (int r = 0; r < rows; r++) { Array.Fill(scr.Lines[r], blank); scr.Wrapped[r] = false; }
                    break;
                case 3:
                    if (scr == main) ClearScrollback();
                    break;
            }
        }

        void EraseLine(int mode)
        {
            pendingWrap = false;
            var line = scr.Lines[y];
            var blank = EraseCell();
            switch (mode)
            {
                case 0: Array.Fill(line, blank, x, cols - x); scr.Wrapped[y] = false; break;
                case 1: Array.Fill(line, blank, 0, x + 1); break;
                case 2: Array.Fill(line, blank); scr.Wrapped[y] = false; break;
                default: return;
            }
            FixWide(line);
        }

        void EraseChars(int n)
        {
            pendingWrap = false;
            var line = scr.Lines[y];
            Array.Fill(line, EraseCell(), x, Math.Min(n, cols - x));
            FixWide(line);
        }

        void InsertCells(Cell[] line, int at, int n)
        {
            n = Math.Min(n, cols - at);
            if (n <= 0) return;
            Array.Copy(line, at, line, at + n, cols - at - n);
            Array.Fill(line, EraseCell(), at, n);
            FixWide(line);
        }

        void DeleteChars(int n)
        {
            pendingWrap = false;
            var line = scr.Lines[y];
            n = Math.Min(n, cols - x);
            Array.Copy(line, x + n, line, x, cols - x - n);
            Array.Fill(line, EraseCell(), cols - n, n);
            FixWide(line);
        }

        void InsertLines(int n)
        {
            if (y < top || y > bottom) return;
            pendingWrap = false;
            ScrollDown(y, bottom, n);
            x = 0;
        }

        void DeleteLines(int n)
        {
            if (y < top || y > bottom) return;
            pendingWrap = false;
            ScrollUp(y, bottom, n, false);
            x = 0;
        }

        // After cells shift or get erased, no Wide may be left without its tail or a tail without its head.
        static void FixWide(Cell[] line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                var a = line[i].Attr;
                if ((a & CellAttr.Wide) != 0 && (i + 1 >= line.Length || (line[i + 1].Attr & CellAttr.WideTail) == 0))
                    PutBlank(line, i);
                else if ((a & CellAttr.WideTail) != 0 && (i == 0 || (line[i - 1].Attr & CellAttr.Wide) == 0))
                    PutBlank(line, i);
            }
        }

        // ---------------- Screens and resets ----------------

        static Screen NewScreen(int cols, int rows)
        {
            var s = new Screen { Lines = new Cell[rows][], Wrapped = new bool[rows] };
            for (int r = 0; r < rows; r++)
            {
                s.Lines[r] = new Cell[cols];
                Array.Fill(s.Lines[r], Cell.Blank);
            }
            return s;
        }

        void ClearScreen(Screen s)
        {
            var blank = EraseCell();
            for (int r = 0; r < s.Lines.Length; r++) Array.Fill(s.Lines[r], blank);
            Array.Clear(s.Wrapped);
        }

        void SwitchScreen(bool toAlt)
        {
            var target = toAlt ? alt : main;
            if (scr == target) return;
            scr = target;
            pendingWrap = false;
        }

        void AlignmentTest()
        {
            var e = new Cell { Rune = 'E', Fg = TermColor.Default, Bg = TermColor.Default };
            for (int r = 0; r < rows; r++) { Array.Fill(scr.Lines[r], e); scr.Wrapped[r] = false; }
            top = 0;
            bottom = rows - 1;
            origin = false;
            MoveTo(0, 0);
        }

        // DECSTR: modes back to defaults, screen untouched.
        void SoftReset()
        {
            CursorVisible = true;
            origin = false;
            autoWrap = true;
            insertMode = false;
            AppCursorKeys = false;
            AppKeypad = false;
            top = 0;
            bottom = rows - 1;
            ResetAttributes();
            decGraphics = false;
            pendingWrap = false;
            scr.Saved = default;
        }

        // RIS: everything back to power-on.
        void FullReset()
        {
            scr = main;
            ResetAttributes();
            ClearScreen(main);
            ClearScreen(alt);
            main.Saved = default;
            alt.Saved = default;
            ClearScrollback();
            x = 0; y = 0;
            pendingWrap = false;
            top = 0;
            bottom = rows - 1;
            origin = false;
            autoWrap = true;
            insertMode = false;
            newLineMode = false;
            decGraphics = false;
            Array.Clear(tabs);
            ResetTabs(0);
            lastPrinted = 0;
            CursorVisible = true;
            CursorShape = CursorShape.Block;
            CursorBlink = true;
            CursorStyleSet = false;
            AppCursorKeys = false;
            AppKeypad = false;
            BracketedPaste = false;
            Mouse = MouseTracking.Off;
            SgrMouse = false;
            FocusEvents = false;
            ReverseVideo = false;
        }

        // Resizes one screen's lines; returns where the cursor row ends up.
        int ResizeScreen(Screen s, int curY, bool withScrollback, int newCols, int newRows)
        {
            curY = Math.Clamp(curY, 0, rows - 1);
            var lines = new Cell[newRows][];
            var wrapped = new bool[newRows];
            int shift;
            if (newRows < rows)
            {
                // Lines above the cursor go to the scrollback so the cursor line stays on screen; blank lines
                // below it are dropped first.
                int drop = Math.Max(0, curY + 1 - newRows);
                for (int i = 0; i < drop; i++)
                    if (withScrollback) PushScrollback(s.Lines[i], s.Wrapped[i]);
                Array.Copy(s.Lines, drop, lines, 0, newRows);
                Array.Copy(s.Wrapped, drop, wrapped, 0, newRows);
                shift = -drop;
            }
            else
            {
                // Growing with the cursor at the bottom pulls lines back from the scrollback (as Windows Terminal does).
                int pull = withScrollback && curY == rows - 1 ? Math.Min(newRows - rows, sbCount) : 0;
                for (int i = pull - 1; i >= 0; i--) lines[i] = PopScrollback(out wrapped[i]);
                Array.Copy(s.Lines, 0, lines, pull, rows);
                Array.Copy(s.Wrapped, 0, wrapped, pull, rows);
                shift = pull;
            }
            for (int r = 0; r < newRows; r++)
            {
                var old = lines[r];
                if (old != null && old.Length == newCols) continue;
                var line = new Cell[newCols];
                int keep = old == null ? 0 : Math.Min(old.Length, newCols);
                if (keep > 0) Array.Copy(old, line, keep);
                if (keep < newCols) Array.Fill(line, Cell.Blank, keep, newCols - keep);
                FixWide(line);
                lines[r] = line;
            }
            s.Lines = lines;
            s.Wrapped = wrapped;
            return Math.Clamp(curY + shift, 0, newRows - 1);
        }

        // ---------------- Character width ----------------

        // Double-width ranges (East Asian Wide / Fullwidth and emoji presentation), sorted, inclusive.
        static readonly int[] WideRanges =
        {
            0x1100, 0x115F, 0x231A, 0x231B, 0x2329, 0x232A, 0x23E9, 0x23EC, 0x23F0, 0x23F0, 0x23F3, 0x23F3,
            0x25FD, 0x25FE, 0x2614, 0x2615, 0x2648, 0x2653, 0x267F, 0x267F, 0x2693, 0x2693, 0x26A1, 0x26A1,
            0x26AA, 0x26AB, 0x26BD, 0x26BE, 0x26C4, 0x26C5, 0x26CE, 0x26CE, 0x26D4, 0x26D4, 0x26EA, 0x26EA,
            0x26F2, 0x26F3, 0x26F5, 0x26F5, 0x26FA, 0x26FA, 0x26FD, 0x26FD, 0x2705, 0x2705, 0x270A, 0x270B,
            0x2728, 0x2728, 0x274C, 0x274C, 0x274E, 0x274E, 0x2753, 0x2755, 0x2757, 0x2757, 0x2795, 0x2797,
            0x27B0, 0x27B0, 0x27BF, 0x27BF, 0x2B1B, 0x2B1C, 0x2B50, 0x2B50, 0x2B55, 0x2B55, 0x2E80, 0x303E,
            0x3041, 0x33FF, 0x3400, 0x4DBF, 0x4E00, 0x9FFF, 0xA000, 0xA4CF, 0xA960, 0xA97F, 0xAC00, 0xD7A3,
            0xF900, 0xFAFF, 0xFE10, 0xFE19, 0xFE30, 0xFE6F, 0xFF00, 0xFF60, 0xFFE0, 0xFFE6,
            0x16FE0, 0x16FE4, 0x17000, 0x18AFF, 0x1B000, 0x1B2FF, 0x1F004, 0x1F004, 0x1F0CF, 0x1F0CF,
            0x1F18E, 0x1F18E, 0x1F191, 0x1F19A, 0x1F200, 0x1F202, 0x1F210, 0x1F23B, 0x1F240, 0x1F248,
            0x1F250, 0x1F251, 0x1F260, 0x1F265, 0x1F300, 0x1F64F, 0x1F680, 0x1F6FF, 0x1F7E0, 0x1F7EB,
            0x1F90C, 0x1F9FF, 0x1FA70, 0x1FAFF, 0x20000, 0x2FFFD, 0x30000, 0x3FFFD,
        };

        // 0 for combining marks and other zero-width characters (dropped), 2 for wide ones, else 1.
        internal static int CharWidth(int c)
        {
            if (c < 0x300) return 1;
            if (c == 0x200B || c == 0x200C || c == 0x200D || c == 0x2060 || c == 0xFEFF || (c >= 0x1160 && c <= 0x11FF))
                return 0;
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.EnclosingMark) return 0;
            if (c < 0x1100) return 1;
            int lo = 0, hi = WideRanges.Length / 2 - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (c < WideRanges[mid * 2]) hi = mid - 1;
                else if (c > WideRanges[mid * 2 + 1]) lo = mid + 1;
                else return 2;
            }
            return 1;
        }
    }
}
