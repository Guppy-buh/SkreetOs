using System;
using System.Drawing;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Windows;
using Forms = System.Windows.Forms;

namespace SkreetOs
{
    public partial class App : Application
    {
        readonly System.Threading.CancellationTokenSource dockStop = new();
        // Keep the existing IPC protocol during upgrades so two tray processes can't run together.
        const string MutexName = "AgentDashboard.SingleInstance.v1";
        const string ShowEventName = "AgentDashboard.Show.v1";
        const string RestartEventName = "AgentDashboard.Restart.v1";

        Mutex mutex;
        EventWaitHandle showEvent;
        Forms.NotifyIcon tray;
        MainWindow window;
        public static AppConfig Config;
        public static Icon AppIcon;
        public static bool Snapshot;   // --snapshot mode: don't restore or save chat panes
        public bool Exiting;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            MainUpdates.TakeCredential();
            ThemeMode = ThemeMode.Dark; // until Themes.Current.Load() applies the saved appearance (Themes.cs)

            // --selftest <file>: read every source (without saving settings), write a report, exit.
            int st = Array.IndexOf(e.Args, "--selftest");
            if (st >= 0 && e.Args.Length > st + 1)
            {
                var sb = new System.Text.StringBuilder();
                try
                {
                    BeginReadOnly();
                    var cfg = AppConfig.Load();
                    foreach (var s in Scanner.Sources) cfg.For(s.Id).Enabled = true;
                    var r = Scanner.Scan(cfg);
                    foreach (var s in r.Statuses) sb.AppendLine($"{s.Id}: detected={s.Detected} chats={s.Chats} subagents={s.Subagents} active={s.ActiveCount} tokens={s.Tokens} err={s.Error}");
                    foreach (var g in r.Sessions.GroupBy(x => x.Source))
                    {
                        foreach (var x in g.Take(4))
                        {
                            var msgs = Scanner.ById(x.Source).Get(Scanner.RootOf(cfg, Scanner.ById(x.Source)), x);
                            sb.AppendLine($"  [{x.Source}/{x.Kind}] title='{Util.OneLine(x.Title, 60)}' model={x.Model} msgs={x.Messages}/{msgs.Count} tools={msgs.Sum(m => m.Tools.Count)} project={x.ProjectShort} turn={TurnProbe.Read(x)}");
                        }
                    }
                    sb.AppendLine($"agents={Scanner.AgentDefinitions(cfg).Count} skills={Scanner.SkillDefinitions(cfg).Count}");
                    sb.AppendLine($"ecc cli={EccTools.InstalledVersion() ?? "none"} plugin={EccTools.ClaudePluginInstalled()} node={EccTools.FindNode()}");
                    sb.AppendLine("sqlite=" + WinSqlite.Query(":memory:", "SELECT sqlite_version() AS v")[0]["v"]);
                }
                catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
                System.IO.File.WriteAllText(e.Args[st + 1], sb.ToString());
                Shutdown();
                return;
            }

            // --snapshot <dir>: render each tab to PNG with sources connected in memory only, then exit.
            int sn = Array.IndexOf(e.Args, "--snapshot");
            if (sn >= 0 && e.Args.Length > sn + 1)
            {
                Snapshot = true;
                try { BeginReadOnly(); Config = AppConfig.Load(); }
                catch (ProfileException ex)
                {
                    try { Directory.CreateDirectory(e.Args[sn + 1]); File.WriteAllText(Path.Combine(e.Args[sn + 1], "snapshot-error.txt"), ex.Message); } catch { }
                    Shutdown();
                    return;
                }
                foreach (var id in new[] { "claude", "codex", "ecc" }) Config.For(id).Enabled = true;
                Themes.Current.Load();
                // optional: --appearance <background>:<Light|Dark>[:<highlight>] renders in that appearance (never saved)
                int ap = Array.IndexOf(e.Args, "--appearance");
                if (ap >= 0 && e.Args.Length > ap + 1)
                {
                    var parts = e.Args[ap + 1].Split(':');
                    var look = Config.Appearance.Clone();
                    look.Background = parts[0];
                    if (parts.Length > 1) look.Mode = parts[1];
                    look.Highlight = parts.Length > 2 ? parts[2] : look.Highlight;
                    Themes.Current.Apply(look, save: false);
                }
                AppIcon = MakeIcon();
                var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
                w.Show();
                int cp = Array.IndexOf(e.Args, "--chat");  // optional: also send this prompt to Claude and Codex
                var prompt = cp >= 0 && e.Args.Length > cp + 1 ? e.Args[cp + 1] : null;
                var snapDir = e.Args[sn + 1];
                bool quick = Array.IndexOf(e.Args, "--quick") >= 0;   // optional: only Chat, Tasks, Overview and Appearance
                (quick ? w.SnapshotQuick(snapDir) : w.Snapshot(snapDir, prompt)).ContinueWith(t =>
                {
                    // a failed render would otherwise just stop early with no hint why
                    if (t.Exception != null) try { System.IO.File.WriteAllText(System.IO.Path.Combine(snapDir, "snapshot-error.txt"), t.Exception.ToString()); } catch { }
                    Dispatcher.Invoke(Shutdown);
                });
                return;
            }

            // Let the previous tray process release its single-instance mutex first.
            int restart = Array.IndexOf(e.Args, "--restart-after");
            if (restart >= 0 && restart + 1 < e.Args.Length && int.TryParse(e.Args[restart + 1], out int pid))
            {
                try
                {
                    using var previous = Process.GetProcessById(pid);
                    previous.WaitForExit(15000);
                }
                catch (ArgumentException) { } // Already exited.
            }
            // Only one copy runs. A second launch just brings the first one's window forward.
            mutex = new Mutex(true, MutexName, out bool first);
            if (!first)
            {
                try
                {
                    using var signal = EventWaitHandle.OpenExisting(e.Args.Contains("--restart") ? RestartEventName : ShowEventName);
                    signal.Set();
                }
                catch (WaitHandleCannotBeOpenedException) { }
                Shutdown();
                return;
            }
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            new Thread(() =>
            {
                using var restartEvent = new EventWaitHandle(false, EventResetMode.AutoReset, RestartEventName);
                WaitHandle[] signals = { showEvent, restartEvent };
                while (!Dispatcher.HasShutdownStarted)
                {
                    int request = WaitHandle.WaitAny(signals);
                    Action action = request == 0 ? ShowWindow : Restart;
                    Dispatcher.BeginInvoke(action);
                }
            }) { IsBackground = true }.Start();

            // Personal or Work, before anything of yours is opened; refuses when that isn't clear (Profiles.cs).
            try
            {
                Profiles.Begin(choose: ProfileWindow.Ask);
                Profiles.Finish();
            }
            catch (ProfileException ex)
            {
                MessageBox.Show(ex.Message, "SkreetOs", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown();
                return;
            }

            try { AppConfig.ImportPreviousSettings(); }
            catch (Exception ex)
            {
                MessageBox.Show("Could not import your settings. " + ex.Message, "SkreetOs");
                Shutdown();
                return;
            }
            try
            {
                Config = AppConfig.Load();
                SkreetStore.Open();     // history database (Store.cs); the app runs without it if it can't open
            }
            catch (ProfileException ex)
            {
                MessageBox.Show(ex.Message, "SkreetOs", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown();
                return;
            }
            if (!Config.FirstRunDone)
            {
                Config.FirstRunDone = true;
                Config.StartWithWindows = true;
                foreach (var s in Scanner.Sources) Config.For(s.Id); // write every source, all disconnected
                Config.Save();
            }
            try { Autostart.Apply(Config.StartWithWindows); } catch { }
            Themes.Current.Load();  // saved appearance (light/dark, background, highlight, glass) before any window shows
            StatusPipe.Start();     // status reports from Claude Code's hooks (StatusPipe.cs)

            AppIcon = MakeIcon();
            tray = new Forms.NotifyIcon { Icon = AppIcon, Text = TitleText, Visible = true };
            var menu = new Forms.ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = DarkMenuColors.Bg,
                ForeColor = DarkMenuColors.Fg,
                ShowImageMargin = false,
                ShowCheckMargin = false
            };
            menu.Items.Add("Open SkreetOs", null, (s, a) => ShowWindow());
            menu.Items.Add("Restart SkreetOs", null, (s, a) => Restart());
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, a) => { if (!Exiting && MayEndTerminals(restart: false) && !Exiting) Quit(); });
            tray.ContextMenuStrip = menu;
            Themes.Current.Changed += (s, a) => { menu.BackColor = DarkMenuColors.Bg; menu.ForeColor = DarkMenuColors.Fg; menu.Invalidate(); };
            tray.MouseClick += (s, a) => { if (a.Button == Forms.MouseButtons.Left) ShowWindow(); };
            tray.BalloonTipClicked += (s, a) => { ShowWindow(); var act = notifyClick; notifyClick = null; act?.Invoke(); };

            window = new MainWindow();
            _ = System.Threading.Tasks.Task.Run(() => WindowsUpdates.WatchAsync(dockStop.Token));
            _ = window.ServeDockAsync(dockStop.Token);
            window.StartSync();     // the hub, if this PC is paired with one (MainWindow.Sync.cs)
            if (restart >= 0 && e.Args.Contains("--chat-tab")) window.ChatTab.IsSelected = true;
            SessionEnding += (s, a) => window?.SavePanes(force: true); // Windows sign-out / shutdown
            if (!e.Args.Contains("--minimized")) ShowWindow();
            if (e.Args.Contains("--maximized")) window.WindowState = WindowState.Maximized; // autostart opens full-screen
        }

        // "SkreetOs Personal": the window's title, the tray icon and the notifications always name the profile.
        internal static string TitleText => "SkreetOs " + Profiles.Name(Profiles.Current);

        // --selftest and --snapshot only look: they never set a profile up or migrate anything.
        static void BeginReadOnly()
        {
            Profiles.Begin();
            Profiles.Required();
        }

        public void ShowWindow()
        {
            if (window == null) return;
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            window.Topmost = true; window.Topmost = false;
            window.RefreshNow();
        }

        Action notifyClick;

        // A Windows notification from the tray icon. Clicking it opens the dashboard and runs onClick.
        public void Notify(string title, string text, bool warning, Action onClick)
        {
            if (tray == null) return;
            notifyClick = onClick;
            try
            {
                tray.ShowBalloonTip(6000, Util.OneLine(TitleText + " · " + title, 60), Util.OneLine(text, 240),
                                    warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
            }
            catch { }
        }

        // build.ps1 puts a build made while SkreetOs runs here (the running files are locked) and writes "ready" last.
        static string StagedDir => Path.Combine(AppContext.BaseDirectory, ".update");
        static bool StagedUpdateReady => File.Exists(Path.Combine(StagedDir, "ready"));

        // A newer build is waiting: staged by build.ps1, or SkreetOs.dll replaced in place. The window shows
        // "Restart to apply changes" (bottom left); nothing restarts until you click it.
        internal static bool UpdateAvailable()
        {
            if (Snapshot) return false;
            if (StagedUpdateReady) return true;
            var module = typeof(App).Module;
            try
            {
                using var file = File.Open(module.FullyQualifiedName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var pe = new PEReader(file);
                var metadata = pe.GetMetadataReader();
                return metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != module.ModuleVersionId;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                return false; // A publish may still be in progress.
            }
        }

        internal void Restart()
        {
            if (Exiting || window == null) return;
            // Asked before anything is saved or started; a chat may have started working while the question was open.
            if (Blocked() || !MayEndTerminals(restart: true) || Exiting || Blocked()) return;
            try
            {
                window.SavePanes(force: true);
                Config.Save(); // Confirm the settings actually reached disk before closing.
                if (StagedUpdateReady && !Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    StartUpdater(window.ChatTab.IsSelected);
                    Quit();
                    return;
                }
                var start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false };
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(App).Assembly.Location);
                start.ArgumentList.Add("--restart-after");
                start.ArgumentList.Add(Environment.ProcessId.ToString());
                if (window.ChatTab.IsSelected) start.ArgumentList.Add("--chat-tab");
                MainUpdates.ForRestart(start);
                using var child = Process.Start(start);
                if (child == null) throw new InvalidOperationException("Could not start the replacement process.");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not restart. " + ex.Message, "SkreetOs");
                return;
            }
            Quit();
        }

        bool Blocked()
        {
            if (window.RestartBlocker is not string reason) return false;
            ShowWindow();
            MessageBox.Show(window, reason, "Restart SkreetOs");
            return true;
        }

        // Restarting and quitting end the terminal drawer's shells with everything they run, so ask when a command still is.
        // Not when Windows signs out, which can't wait for an answer, nor for the window's X, which leaves them running.
        bool askingTerminals;
        bool MayEndTerminals(bool restart)
        {
            if (askingTerminals) return false;   // the question is already on screen
            System.Collections.Generic.List<string> running = null;
            try { running = window?.RunningInTerminals(); }
            catch (Exception ex) { Trace.TraceWarning("Could not check the terminals: " + ex.GetType().Name); }   // never a reason to be stuck open
            if (running is not { Count: > 0 }) return true;
            askingTerminals = true;
            try
            {
                ShowWindow();
                return TerminalWarning.Ask(window, running, restart);
            }
            finally { askingTerminals = false; }
        }

        // Applies the staged build once this process has exited, then starts SkreetOs again. A hidden PowerShell does it,
        // since nothing running from this folder can overwrite its own files. If this process hasn't exited within 30 s
        // nothing is copied (so the folder never ends up half old, half new) and the update stays waiting.
        // The copy's log: %TEMP%\skreetos-update.log.
        static void StartUpdater(bool chatTab)
        {
            static string Q(string s) => "'" + s.Replace("'", "''") + "'";
            var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var script = string.Join("\n",
                "$ErrorActionPreference = 'Continue'",
                $"$p = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue",
                "if ($p -and -not $p.WaitForExit(30000)) { exit 1 }",
                $"$src = {Q(StagedDir)}; $dst = {Q(dir)}",
                "$log = Join-Path $env:TEMP 'skreetos-update.log'",
                "robocopy $src $dst /E /XF ready /R:10 /W:1 /NP /NDL /NFL > $log",
                "if ($LASTEXITCODE -lt 8) { Remove-Item -LiteralPath $src -Recurse -Force -ErrorAction SilentlyContinue }",
                "else { Add-Content -LiteralPath $log 'Copy failed; the update is still waiting in App\\.update.' }",
                $"Start-Process -FilePath (Join-Path $dst 'SkreetOs.exe'){(chatTab ? " -ArgumentList '--chat-tab'" : "")}");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-EncodedCommand",
                                      Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) })
                start.ArgumentList.Add(a);
            MainUpdates.ForRestart(start);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the updater.");
        }

        public void Quit()
        {
            Exiting = true;
            VoiceReader.StopAll();
            window?.StopAutomations();
            window?.StopSync();
            window?.SavePanes(force: true);
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            window?.Close();
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            dockStop.Cancel();
            if (tray != null) tray.Visible = false;
            base.OnExit(e);
        }

        // The tray icon's tooltip, e.g. "SkreetOs · 1 needs you · 2 ready" (MainWindow keeps it current).
        public void SetTrayStatus(string text)
        {
            if (tray == null || string.IsNullOrEmpty(text)) return;
            if (text.Length > 127) text = text.Substring(0, 126) + "…"; // NotifyIcon.Text allows 127 characters
            if (tray.Text == text) return;
            try { tray.Text = text; } catch { }
        }

        // Colours for the tray icon's right-click menu, from the current palette (Themes.cs), so they follow
        // Appearance: Card surface, Text, the accent selection for hover, and the Hover grey for edges.
        class DarkMenuColors : Forms.ProfessionalColorTable
        {
            static System.Drawing.Color C(string hex) => System.Drawing.ColorTranslator.FromHtml(hex.Length > 7 ? "#" + hex.Substring(3) : hex);
            static ThemePalette P => Themes.Current.Palette;
            internal static System.Drawing.Color Bg => C(P.CardSolid ?? P.Card);
            internal static System.Drawing.Color Fg => C(P.Text);
            static System.Drawing.Color Hover => C(Themes.Flatten(P.UserBubble, P.CardSolid ?? P.Card));
            static System.Drawing.Color Edge => C(Themes.Flatten(P.Hover, P.CardSolid ?? P.Card));
            public override System.Drawing.Color ToolStripDropDownBackground => Bg;
            public override System.Drawing.Color MenuBorder => Edge;
            public override System.Drawing.Color MenuItemBorder => Hover;
            public override System.Drawing.Color MenuItemSelected => Hover;
            public override System.Drawing.Color MenuItemSelectedGradientBegin => Hover;
            public override System.Drawing.Color MenuItemSelectedGradientEnd => Hover;
            public override System.Drawing.Color SeparatorDark => Edge;
            public override System.Drawing.Color SeparatorLight => Edge;
            public override System.Drawing.Color ImageMarginGradientBegin => Bg;
            public override System.Drawing.Color ImageMarginGradientMiddle => Bg;
            public override System.Drawing.Color ImageMarginGradientEnd => Bg;
        }

        // The dark menu, with check marks drawn in the menu's text colour (the default check is dark on dark).
        class DarkMenuRenderer : Forms.ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer() : base(new DarkMenuColors()) { }

            protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
            {
                using var font = new System.Drawing.Font("Segoe MDL2 Assets", 9f);
                Forms.TextRenderer.DrawText(e.Graphics, "", font, e.ImageRectangle, DarkMenuColors.Fg, // check mark
                    Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.NoPadding);
            }
        }

        static Icon MakeIcon()
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                // green mouse-pointer arrow with a dark outline
                var arrow = new[]
                {
                    new PointF(5, 1.5f), new PointF(5, 30), new PointF(14, 21.5f), new PointF(27, 21.5f)
                };
                using var fill = new SolidBrush(System.Drawing.Color.FromArgb(0x30, 0xD1, 0x58));   // success green (Good)
                using var edge = new Pen(System.Drawing.Color.FromArgb(0x0B, 0x3D, 0x18), 1.6f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                g.FillPolygon(fill, arrow);
                g.DrawPolygon(edge, arrow);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
