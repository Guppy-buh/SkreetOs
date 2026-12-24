using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;

namespace SkreetOs
{
    // One terminal tab: a shell in a pseudo console (PtySession) whose output goes through the emulator (TerminalBuffer)
    // and onto the screen (TerminalView), with the view's keys going back to the shell. When the shell exits the
    // terminal says so and Enter starts it again in the same folder.
    public sealed class TerminalSession : IDisposable
    {
        public TerminalView View { get; }
        public TerminalBuffer Buffer { get; }
        public string Folder { get; }
        public string ShellName { get; private set; }
        public string CommandLine { get; private set; }
        public bool Exited { get; private set; }
        public string Title => string.IsNullOrWhiteSpace(Buffer.Title) ? ShellName : Buffer.Title;

        public event Action Changed;   // title or running state changed (the tab label)

        PtySession pty;
        bool disposed, demo;   // demo: fixed text only, never starts a shell (snapshot mode)
        readonly Dispatcher ui;

        public TerminalSession(string folder, string commandLine, double fontSize)
        {
            ui = Dispatcher.CurrentDispatcher;
            Folder = Directory.Exists(folder ?? "") ? folder : Platform.StartFolder;
            Buffer = new TerminalBuffer(120, 30);
            View = new TerminalView { FontSize = fontSize };
            View.Screen = Buffer;
            // The emulator's answers (cursor position, device attributes) go back to the shell: ConPTY and TUIs such as
            // Claude Code wait for them before drawing.
            Buffer.Reply += reply => { if (!disposed) pty?.Write(reply); };
            Buffer.TitleChanged += _ => RaiseChanged();
            View.Input += OnInput;
            View.TerminalResized += (cols, rows) => pty?.Resize(cols, rows);
            SetShell(commandLine);
        }

        // A terminal that only shows fixed text (snapshot mode): no shell is started.
        public static TerminalSession Demo(string folder, string vtText, double fontSize = 13)
        {
            var s = new TerminalSession(folder, null, fontSize) { ShellName = "pwsh", demo = true };
            var bytes = Encoding.UTF8.GetBytes(vtText);
            s.Buffer.Feed(bytes);
            return s;
        }

        void SetShell(string commandLine)
        {
            var shell = Shells.Default();
            foreach (var s in Shells.Available())
                if (string.Equals(s.CommandLine, commandLine, StringComparison.OrdinalIgnoreCase)) shell = s;
            ShellName = shell.Name;
            CommandLine = string.IsNullOrWhiteSpace(commandLine) ? shell.CommandLine : commandLine;
        }

        public void Start()
        {
            if (disposed || demo || pty != null) return;
            Exited = false;
            try
            {
                Profiles.CheckTerminal(Folder);
                pty = PtySession.Start(CommandLine, Folder, Math.Max(2, Buffer.Cols), Math.Max(1, Buffer.Rows));
                var mine = pty;
                pty.Output += (data, count) => { if (mine == pty) View.Write(data, count); };
                pty.Exited += code => ui.BeginInvoke(() => OnExited(mine, code));
            }
            catch (Exception ex)
            {
                pty = null;
                Exited = true;
                Say($"\x1b[31mCouldn't start {ShellName}: {ex.Message}\x1b[0m\r\n\x1b[2mPress Enter to try again.\x1b[0m\r\n");
            }
            RaiseChanged();
        }

        // Only when the tab label would change: programs that animate their title would otherwise rebuild the tabs
        // several times a second (and swallow clicks on them).
        string lastTitle;
        bool lastExited;
        void RaiseChanged()
        {
            var title = Title;
            if (title == lastTitle && Exited == lastExited) return;
            lastTitle = title; lastExited = Exited;
            Changed?.Invoke();
        }

        // A shell that exited by itself keeps its job (and so the programs it started and detached) until the tab is
        // closed or restarted, or SkreetOs quits.
        PtySession finished;

        void OnExited(PtySession which, int code)
        {
            if (disposed || which != pty) return;
            finished?.Dispose();
            finished = pty;
            pty = null;
            Exited = true;
            Say($"\r\n\x1b[0m\x1b[2m[{ShellName} exited" + (code != 0 ? $" with code {code}" : "") + " · press Enter to start it again]\x1b[0m\r\n");
            RaiseChanged();
        }

        void OnInput(string text)
        {
            if (disposed) return;
            if (pty != null) { pty.Write(text); return; }
            if (Exited && text.Contains('\r')) { Buffer.Feed(Encoding.UTF8.GetBytes("\x1b[2J\x1b[3J\x1b[H")); Start(); }
        }

        // Writes our own message into the terminal (as if the shell had printed it).
        void Say(string vt)
        {
            var bytes = Encoding.UTF8.GetBytes(vt);
            View.Write(bytes, bytes.Length);
        }

        public void Restart()
        {
            if (disposed) return;
            var old = pty;
            pty = null;
            old?.Dispose();
            finished?.Dispose();
            finished = null;
            View.DiscardPending();   // the old shell's last output must not land on the fresh screen
            Buffer.Feed(Encoding.UTF8.GetBytes("\x1bc"));
            Start();
        }

        // The programs its shell (or one that exited here) started and that still run. Closing this terminal ends them.
        public IReadOnlyList<string> Running() => (pty?.Running() ?? Array.Empty<string>()).Concat(finished?.Running() ?? Array.Empty<string>()).ToList();

        // Types a command into the shell (palette and menu actions), followed by Enter.
        public void Run(string command)
        {
            if (pty != null && !string.IsNullOrEmpty(command)) pty.Write(command + "\r");
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            var old = pty;
            pty = null;
            old?.Dispose();
            finished?.Dispose();
            finished = null;
        }
    }
}
