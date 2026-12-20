using System;

namespace SkreetOs
{
    // The shared contract of SkreetOs's built-in terminal (Phase 4, after Kairos IDE's terminals):
    //   PtySession (ConPty.cs)          runs a shell in a Windows pseudo console and moves bytes in and out.
    //   TerminalBuffer (TerminalBuffer.cs) parses the VT output into a screen of cells: ITerminalScreen.
    //   TerminalView (TerminalView.cs)  draws an ITerminalScreen in WPF and turns keys, mouse and paste into input.
    //   TerminalSession (TerminalSession.cs) wires one of each together; MainWindow.Terminals.cs hosts them.

    [Flags]
    public enum CellAttr : ushort
    {
        None = 0,
        Bold = 1,
        Faint = 2,
        Italic = 4,
        Underline = 8,
        Blink = 16,
        Inverse = 32,
        Hidden = 64,
        Strike = 128,
        Wide = 256,       // the first cell of a double-width character (CJK, most emoji)
        WideTail = 512,   // the second cell of it: draw nothing here
        DoubleUnderline = 1024,
    }

    // Cell colours as one int: Default (-1) = the theme's foreground or background; 0..255 = the xterm palette
    // (0-15 the theme's ANSI colours, 16-231 the 6x6x6 cube, 232-255 greys); Rgb(...) = 24-bit colour.
    public static class TermColor
    {
        public const int Default = -1;
        const int RgbFlag = 0x1000000;
        public static int Rgb(byte r, byte g, byte b) => RgbFlag | (r << 16) | (g << 8) | b;
        public static bool IsRgb(int c) => c >= RgbFlag;
        public static (byte R, byte G, byte B) ToRgb(int c) => ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
    }

    public struct Cell
    {
        public int Rune;        // Unicode scalar value; ' ' when empty. 0 is never stored.
        public int Fg;          // TermColor
        public int Bg;          // TermColor
        public CellAttr Attr;

        public static readonly Cell Blank = new Cell { Rune = ' ', Fg = TermColor.Default, Bg = TermColor.Default };
    }

    public enum MouseTracking { Off, X10, Normal, ButtonEvent, AnyEvent }   // DECSET 9 / 1000 / 1002 / 1003

    public enum CursorShape { Block, Underline, Bar }                       // DECSCUSR

    // What a terminal view needs from a terminal: the screen, the scrollback, the cursor and the modes that change how
    // input is encoded. Not thread-safe: call everything on the UI thread (TerminalView queues pty output for that).
    public interface ITerminalScreen
    {
        int Cols { get; }
        int Rows { get; }

        // Lines above the screen; 0 while the alternate screen is shown. Line numbers run 0 .. ScrollbackCount + Rows - 1:
        // the scrollback (oldest first), then the screen.
        int ScrollbackCount { get; }

        // Running count of the oldest scrollback lines dropped because the scrollback was full (or cleared). When it
        // goes up by n, every line number has gone down by n: the view uses it to keep its viewport and selection still.
        long LinesDropped { get; }

        // One line's cells. Screen lines are exactly Cols long; scrollback lines keep the width they had and may be
        // shorter or longer (the view pads or clips). Treat the array as read-only.
        Cell[] GetLine(int line);

        // The line runs on into the next one (it was wrapped automatically, not ended by a newline).
        bool IsWrapped(int line);

        int CursorX { get; }            // 0-based column on the screen
        int CursorY { get; }            // 0-based row on the screen (not counting scrollback)
        bool CursorVisible { get; }     // DECTCEM
        CursorShape CursorShape { get; }
        bool CursorBlink { get; }
        bool CursorStyleSet => false;   // a program picked CursorShape (DECSCUSR); otherwise the view draws your own choice

        bool AltScreen { get; }         // DECSET 47 / 1047 / 1049
        bool AppCursorKeys { get; }     // DECCKM: arrows send ESC O A instead of ESC [ A
        bool AppKeypad { get; }         // DECKPAM / DECKPNM
        bool BracketedPaste { get; }    // DECSET 2004
        MouseTracking Mouse { get; }
        bool SgrMouse { get; }          // DECSET 1006
        bool FocusEvents { get; }       // DECSET 1004
        bool ReverseVideo { get; }      // DECSCNM

        string Title { get; }           // OSC 0 / 2
        long Version { get; }           // goes up on every change, so a view knows when to redraw

        // Pty output. UTF-8 sequences split across calls are handled.
        void Feed(ReadOnlySpan<byte> utf8);

        // New size in cells (at least 1x1). Keeps the text and the cursor sensible; no reflow is required.
        void Resize(int cols, int rows);

        // The text between two positions (inclusive start, exclusive end column on the end line), with trailing blanks
        // trimmed per line, soft-wrapped lines joined and hard line ends as "\r\n". Line numbers as for GetLine.
        string GetText(int startLine, int startCol, int endLine, int endCol);

        event Action<string> Reply;            // answers for the pty (DSR cursor reports, DA, ...)
        event Action Bell;
        event Action<string> TitleChanged;
    }
}
