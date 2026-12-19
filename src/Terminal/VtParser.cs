using System;
using System.Text;

// The VT parser: turns pty output bytes into print / control / ESC / CSI / OSC calls, following Paul Williams'
// DEC ANSI parser state machine (vt100.net/emu/dec_ansi_parser). UTF-8 is decoded incrementally first, so a
// character or a sequence split across Feed calls comes out whole. DCS, SOS, PM and APC strings are consumed and dropped.
namespace SkreetOs
{
    // What the parser reports. TerminalBuffer implements it.
    internal interface IVtHandler
    {
        void Print(int rune);
        void Execute(int control);
        // intermediates: up to two 0x20-0x2F characters packed low byte first (0 = none).
        void EscDispatch(int intermediates, char final);
        // prefix: the private marker ('?', '>', '=', '<') or '\0'.
        void CsiDispatch(VtParams p, char prefix, int intermediates, char final);
        void OscDispatch(string data);
    }

    // CSI parameters: values (-1 = left empty) and whether each one followed a ':' (a subparameter, as in 38:2::r:g:b).
    internal sealed class VtParams
    {
        public const int Max = 32;
        public readonly int[] Values = new int[Max];
        public readonly bool[] IsSub = new bool[Max];
        public int Count;

        // The value, or def when it's missing, empty or 0 (how most CSI commands treat 0).
        public int Get(int i, int def) => i < Count && Values[i] > 0 ? Values[i] : def;

        // The value with empty and missing as 0.
        public int Raw(int i) => i < Count && Values[i] > 0 ? Values[i] : 0;
    }

    internal sealed class VtParser
    {
        enum State : byte
        {
            Ground, Escape, EscapeIntermediate, CsiEntry, CsiParam, CsiIntermediate, CsiIgnore,
            OscString, DcsEntry, DcsParam, DcsIntermediate, DcsPassthrough, DcsIgnore, SosPmApcString,
        }

        const int MaxParamValue = 65535;   // bigger numbers are clamped, so "CSI 99999999999A" can't overflow
        const int MaxOscLength = 8192;     // longer OSC strings (huge hyperlinks, junk) are truncated

        readonly IVtHandler handler;
        readonly VtParams prm = new VtParams();
        readonly StringBuilder osc = new StringBuilder();
        State state;
        int current = -1;          // the parameter being read; -1 = empty so far
        bool currentIsSub;
        int intermediates, intermediateCount;
        char prefix;

        // UTF-8 decoder state, kept across Feed calls.
        int utfNeed, utfCode, utfMin;

        public VtParser(IVtHandler handler) { this.handler = handler; }

        public void Reset()
        {
            state = State.Ground;
            utfNeed = 0;
            Clear();
        }

        public void Feed(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                byte b = data[i];
                if (utfNeed == 0)
                {
                    if (b < 0x80)
                    {
                        // Fast path: plain printable ASCII on the ground state.
                        if (state == State.Ground && b >= 0x20 && b < 0x7F) handler.Print(b);
                        else Advance(b);
                    }
                    else if ((b & 0xE0) == 0xC0) { utfCode = b & 0x1F; utfNeed = 1; utfMin = 0x80; }
                    else if ((b & 0xF0) == 0xE0) { utfCode = b & 0x0F; utfNeed = 2; utfMin = 0x800; }
                    else if ((b & 0xF8) == 0xF0 && b <= 0xF4) { utfCode = b & 0x07; utfNeed = 3; utfMin = 0x10000; }
                    else Advance(0xFFFD);
                }
                else if ((b & 0xC0) == 0x80)
                {
                    utfCode = (utfCode << 6) | (b & 0x3F);
                    if (--utfNeed == 0)
                    {
                        bool bad = utfCode < utfMin || utfCode > 0x10FFFF || (utfCode >= 0xD800 && utfCode <= 0xDFFF);
                        Advance(bad ? 0xFFFD : utfCode);
                    }
                }
                else
                {
                    // A sequence cut short: replace it, then read this byte afresh.
                    utfNeed = 0;
                    Advance(0xFFFD);
                    i--;
                }
            }
        }

        void Clear()
        {
            prm.Count = 0;
            current = -1;
            currentIsSub = false;
            intermediates = 0;
            intermediateCount = 0;
            prefix = '\0';
        }

        void Collect(int c)
        {
            if (intermediateCount < 2) intermediates |= c << (8 * intermediateCount);
            intermediateCount++;
        }

        void Param(int c)
        {
            if (c >= '0' && c <= '9')
            {
                int d = c - '0';
                current = current < 0 ? d : Math.Min(MaxParamValue, current * 10 + d);
                return;
            }
            PushParam();
            currentIsSub = c == ':';
        }

        void PushParam()
        {
            if (prm.Count < VtParams.Max)
            {
                prm.Values[prm.Count] = current;
                prm.IsSub[prm.Count] = currentIsSub;
                prm.Count++;
            }
            current = -1;
        }

        void DispatchCsi(int final)
        {
            if (prm.Count > 0 || current >= 0) PushParam();
            if (intermediateCount <= 2) handler.CsiDispatch(prm, prefix, intermediates, (char)final);
            state = State.Ground;
        }

        void DispatchOsc()
        {
            handler.OscDispatch(osc.ToString());
            osc.Clear();
        }

        void Advance(int c)
        {
            // Transitions from any state.
            if (c == 0x1B)
            {
                if (state == State.OscString) DispatchOsc();
                state = State.Escape;
                Clear();
                return;
            }
            if (c == 0x18 || c == 0x1A)
            {
                if (state == State.OscString) osc.Clear();
                state = State.Ground;
                return;
            }

            switch (state)
            {
                case State.Ground:
                    if (c < 0x20) handler.Execute(c);
                    else if (c == 0x7F || (c >= 0x80 && c < 0xA0)) { }   // DEL and C1 code points draw nothing
                    else handler.Print(c);
                    break;

                case State.Escape:
                    if (c < 0x20) handler.Execute(c);
                    else if (c < 0x30) { Collect(c); state = State.EscapeIntermediate; }
                    else if (c == '[') state = State.CsiEntry;
                    else if (c == ']') { osc.Clear(); state = State.OscString; }
                    else if (c == 'P') state = State.DcsEntry;
                    else if (c == 'X' || c == '^' || c == '_') state = State.SosPmApcString;
                    else if (c < 0x7F) { handler.EscDispatch(0, (char)c); state = State.Ground; }
                    else if (c >= 0x80) state = State.Ground;
                    break;

                case State.EscapeIntermediate:
                    if (c < 0x20) handler.Execute(c);
                    else if (c < 0x30) Collect(c);
                    else if (c < 0x7F)
                    {
                        if (intermediateCount <= 2) handler.EscDispatch(intermediates, (char)c);
                        state = State.Ground;
                    }
                    else if (c >= 0x80) state = State.Ground;
                    break;

                case State.CsiEntry:
                    if (c < 0x20) handler.Execute(c);
                    else if (c < 0x30) { Collect(c); state = State.CsiIntermediate; }
                    else if (c <= ';' || c == ':') { Param(c); state = State.CsiParam; }
                    else if (c < 0x40) { prefix = (char)c; state = State.CsiParam; }
                    else if (c < 0x7F) DispatchCsi(c);
                    else if (c >= 0x80) state = State.CsiIgnore;
                    break;

                case State.CsiParam:
                    if (c < 0x20) handler.Execute(c);
                    else if (c < 0x30) { Collect(c); state = State.CsiIntermediate; }
                    else if (c < 0x3C) Param(c);
                    else if (c < 0x40) state = State.CsiIgnore;
                    else if (c < 0x7F) DispatchCsi(c);
                    else if (c >= 0x80) state = State.CsiIgnore;
                    break;

                case State.CsiIntermediate:
                    if (c < 0x20) handler.Execute(c);
                    else if (c < 0x30) Collect(c);
                    else if (c < 0x40) state = State.CsiIgnore;
                    else if (c < 0x7F) DispatchCsi(c);
                    else if (c >= 0x80) state = State.CsiIgnore;
                    break;

                case State.CsiIgnore:
                    if (c < 0x20) handler.Execute(c);
                    else if (c >= 0x40 && c < 0x7F) state = State.Ground;
                    break;

                case State.OscString:
                    if (c == 0x07) { DispatchOsc(); state = State.Ground; }
                    else if (c >= 0x20 && osc.Length < MaxOscLength)
                    {
                        if (c > 0xFFFF) osc.Append(char.ConvertFromUtf32(c));
                        else osc.Append((char)c);
                    }
                    break;

                case State.DcsEntry:
                    if (c < 0x20) { }
                    else if (c < 0x30) state = State.DcsIntermediate;
                    else if (c < 0x3C || c == ':') state = State.DcsParam;
                    else if (c < 0x40) state = State.DcsParam;
                    else if (c < 0x7F) state = State.DcsPassthrough;
                    break;

                case State.DcsParam:
                    if (c < 0x20) { }
                    else if (c < 0x30) state = State.DcsIntermediate;
                    else if (c < 0x3C) { }
                    else if (c < 0x40) state = State.DcsIgnore;
                    else if (c < 0x7F) state = State.DcsPassthrough;
                    break;

                case State.DcsIntermediate:
                    if (c < 0x20) { }
                    else if (c < 0x30) { }
                    else if (c < 0x40) state = State.DcsIgnore;
                    else if (c < 0x7F) state = State.DcsPassthrough;
                    break;

                // DCS bodies, SOS, PM and APC run until ST (ESC \), which the ESC transition above handles.
                case State.DcsPassthrough:
                case State.DcsIgnore:
                case State.SosPmApcString:
                    break;
            }
        }
    }
}
