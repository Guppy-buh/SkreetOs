using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SkreetOs
{
    public partial class MainWindow : Window
    {
        readonly DispatcherTimer timer = new DispatcherTimer();
        ScanResult last = new ScanResult();
        SessionInfo shown;          // session whose transcript is on screen
        DateTime shownUpdated;
        bool scanning;
        List<AgentDefinition> agentDefs = new List<AgentDefinition>();
        int agentRevision;
        List<AgentDefinition> skillDefs = new List<AgentDefinition>();

        public MainWindow()
        {
            InitializeComponent();
            try
            {
                Icon = Imaging.CreateBitmapSourceFromHIcon(App.AppIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            catch { }
            InitTitleBar();   // MainWindow.TitleBar.cs

            StartupCheck.IsChecked = App.Config.StartWithWindows;
            InitAlertSettings();
            InitProviders();   // MainWindow.Providers.cs: sign-in status
            InitVoiceSettings();   // MainWindow.Voice.cs
            InitSync();   // MainWindow.Sync.cs: pairing with the hub
            InitBackupSettings();   // MainWindow.Backup.cs
            ConnectionsScroll.IsVisibleChanged += (s, e) => ShowUpdateStatus();   // MainWindow.Updates.cs
            AgentSearch.TextChanged += (s, e) => AgentSearchHint.Visibility = AgentSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            BuildEccButtons();
            InitChat();
            InitStatusBar();
            InitAgentLimit();   // MainWindow.AgentLimit.cs
            InitTasks();   // MainWindow.Tasks.cs
            InitTerminals();   // MainWindow.Terminals.cs
            InitOrchestrator();   // MainWindow.Orchestrator.cs: approvals, the orchestrator, NEEDS YOU
            InitPalette();
            InitAutomations();
            InitCat();   // MainWindow.Cat.cs
            RenderAutomations();
            // The tab shown when SkreetOs opens. To start on Overview instead, use OverviewTab here
            // (and move its block above the Chat block in MainWindow.xaml to put it first in the tab row).
            Tabs.SelectedItem = ChatTab;
            timer.Interval = TimeSpan.FromSeconds(RefreshSeconds);
            // Each tick also saves pane changes, so the panes survive even if the app is killed.
            // While hidden in the tray it still checks every 10 seconds, so alerts keep coming.
            timer.Tick += (s, e) =>
            {
                if (IsVisible || ++hiddenTicks % 2 == 0) RefreshNow();
                CheckAutomations();
                MaybeAutoCleanWorktrees();   // every 15 minutes (MainWindow.Review.cs)
                MaybeBackUpDatabase();   // once a day, if turned on (MainWindow.Backup.cs)
                SavePanes();
                if (IsVisible) RestartUpdate.Visibility = App.UpdateAvailable() ? Visibility.Visible : Visibility.Collapsed;
                ShowUpdateStatus();
            };
            timer.Start();
        }

        // Title bar in the page colour, so the window reads as one seamless surface (Windows 11).
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyWindowColors();
        }

        // Light/dark title bar, caption colours, rounded corners and the Liquid Glass backdrop (Themes.cs).
        internal void ApplyWindowColors() => Themes.Current.ApplyWindowEffects(this);

        const int RefreshSeconds = 5;
        int hiddenTicks;
        const int DefinitionsEverySeconds = 60; // agent/skill files change rarely; rescan them less often
        DateTime defsScannedAt = DateTime.MinValue;

        // Each list is only redrawn when its contents change, so a 5-second refresh
        // doesn't reset scroll positions, selections or open sections.
        readonly Dictionary<string, string> signatures = new Dictionary<string, string>();
        bool Changed(string what, string signature)
        {
            if (signatures.TryGetValue(what, out var old) && old == signature) return false;
            signatures[what] = signature;
            return true;
        }
        void ForgetSignatures() => signatures.Clear();
        static string MinuteBucket => DateTime.UtcNow.ToString("yyyyMMddHHmm"); // lets "3 min ago" labels tick over
        static string SessionsSig(IEnumerable<SessionInfo> list) =>
            MinuteBucket + "|" + string.Join(";", list.Select(s => s.FilePath + "#" + s.Id + "#" + s.Updated.Ticks + "#" + s.Messages + "#" + s.Model + "#" + s.Tokens + "#" + s.Title + "#" + s.Tone));

        protected override void OnClosing(CancelEventArgs e)
        {
            // Closing the window keeps the app in the tray, unless the user chose Quit.
            SavePanes(force: true);
            if (!((App)Application.Current).Exiting) { e.Cancel = true; Hide(); }
            else DisposeTerminals();   // their shells end with the app (MainWindow.Terminals.cs)
            base.OnClosing(e);
        }

        // ---------------- refresh ----------------
        public async void RefreshNow()
        {
            if (scanning) return;
            scanning = true;
            try
            {
                var cfg = App.Config;
                var result = await Task.Run(() => Scanner.Scan(cfg));
                if (cfg.For("claude").Enabled) await PlanUsage.RefreshClaude(); // throttled to every 5 minutes
                if ((DateTime.UtcNow - defsScannedAt).TotalSeconds >= DefinitionsEverySeconds)
                {
                    var revision = agentRevision;
                    var currentAgents = await Task.Run(() => Scanner.AgentDefinitions(cfg));
                    if (revision == agentRevision)
                    {
                        agentDefs = currentAgents;
                        automationReady = true;
                        if (DirectoryTab.IsSelected) RenderDirectory();
                    }
                    skillDefs = await Task.Run(() => Scanner.SkillDefinitions(cfg));
                    defsScannedAt = DateTime.UtcNow;
                }
                last = result;
                // The watcher runs first: it also sets each session's status tone, which the lists below show.
                try { WatchForEvents(); } catch { }
                ApplyResult();
                ShareUsage();   // MainWindow.Sync.cs: the hub's Usage tab
            }
            catch (Exception ex)
            {
                StatusText.Text = "Refresh failed: " + ex.Message;
                StatusText.ToolTip = StatusText.Text;
                StatusText.Visibility = Visibility.Visible;
            }
            finally { scanning = false; }
        }

        void ApplyResult()
        {
            var connected = last.Statuses.Where(s => s.Enabled).ToList();
            StatusText.Text = "";
            StatusText.Visibility = Visibility.Collapsed;
            if (Tabs.SelectedItem == UsageTab) BuildUsage();

            var statusSig = MinuteBucket + string.Join(";", last.Statuses.Select(s => $"{s.Id}{s.Enabled}{s.Detected}{s.Path}{s.Chats}{s.Subagents}{s.ActiveCount}{s.Tokens}{s.LastActivity?.Ticks}"));
            bool statusChanged = Changed("status", statusSig);
            ApplyOverview(connected, statusSig);   // MainWindow.Overview.cs
            ApplyAgentFilter();
            if (!ConnRows.IsKeyboardFocusWithin && (statusChanged || ConnRows.ItemsSource == null)) ConnRows.ItemsSource = last.Statuses;
            UpdateEccStatus();
            UpdatePanesFromScan();
            RunDueSchedules();   // MainWindow.Tasks.cs: scheduled agents
            RefreshTasks();
            RefreshReview();     // MainWindow.Review.cs: only while the Review page is open
            RefreshNeedsYou();   // MainWindow.Orchestrator.cs

            // Live-update the open transcript if that session changed.
            if (shown != null)
            {
                var now = last.Sessions.FirstOrDefault(s => s.FilePath == shown.FilePath && s.Id == shown.Id);
                if (now != null && now.Updated != shownUpdated) ShowSession(now, keepScroll: true);
            }
        }

        // ---------------- transcript drawer ----------------
        bool DrawerOpen => Drawer.Visibility == Visibility.Visible;

        void SelectSession(SessionInfo s)
        {
            ShowSession(s, keepScroll: false);
            OpenDrawer();
        }

        void OpenDrawer()
        {
            DrawerPanel.Width = Math.Max(520, Math.Min(900, ActualWidth * 0.58));
            if (DrawerOpen) return;
            Drawer.Visibility = Visibility.Visible;
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(240);
            DrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
                new System.Windows.Media.Animation.DoubleAnimation(DrawerPanel.Width, 0, dur) { EasingFunction = ease });
            DrawerScrim.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 0.45, dur));
        }

        void CloseDrawer()
        {
            if (!DrawerOpen) return;
            var dur = TimeSpan.FromMilliseconds(180);
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn };
            var slide = new System.Windows.Media.Animation.DoubleAnimation(0, DrawerPanel.ActualWidth, dur) { EasingFunction = ease };
            slide.Completed += (s, e) => { Drawer.Visibility = Visibility.Collapsed; shown = null; MessagesList.ItemsSource = null; };
            DrawerShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, slide);
            DrawerScrim.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, dur));
        }

        void DrawerScrim_Click(object sender, MouseButtonEventArgs e) => CloseDrawer();
        void DrawerClose_Click(object sender, RoutedEventArgs e) => CloseDrawer();

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            // Ctrl+K opens or closes the command palette from anywhere, chat inputs included
            // (the window sees keys before the focused control does).
            // Ctrl+0 / Ctrl+plus / Ctrl+minus size a chat pane, with Shift every pane (MainWindow.Panes.cs).
            // Ctrl+` and Ctrl+Shift+` show/hide the terminal or open another (MainWindow.Terminals.cs). A focused
            // terminal keeps Ctrl+0/plus/minus (its font size) and Esc for itself.
            if (!TaskSheet.IsOpen && !Palette.IsOpen && HandleTerminalKey(e)) e.Handled = true;
            else if (!TaskSheet.IsOpen && !Palette.IsOpen && !TerminalFocused && HandleScaleKey(e)) e.Handled = true;
            else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (!e.IsRepeat && !TaskSheet.IsOpen) TogglePalette();
            }
            // Ctrl+Shift+J: the next agent that needs you (MainWindow.StatusBar.cs), also from a terminal.
            else if (e.Key == Key.J && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                e.Handled = true;
                if (!e.IsRepeat && !TaskSheet.IsOpen && !Palette.IsOpen) JumpToNextAgent();
            }
            else if (e.Key == Key.N && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                e.Handled = true;
                if (!e.IsRepeat && !TaskSheet.IsOpen) OpenNewTask();
            }
            else if (e.Key == Key.Escape)
            {
                if (TaskSheet.IsOpen) { }   // the sheet closes itself (it may have a drop-down open first)
                else if (Palette.IsOpen) { Palette.Close(); e.Handled = true; }
                else if (TerminalFocused) { }   // Esc goes to the shell (vim, less, TUIs)
                else if (DrawerOpen) { CloseDrawer(); e.Handled = true; }
                else if (RecentSearch.IsKeyboardFocusWithin && RecentSearch.Text != "") { RecentSearch.Text = ""; e.Handled = true; }
            }
            // Alt+F4 closes the window explicitly: under Liquid Glass the window has no system menu (Themes.cs), which
            // Windows' own Alt+F4 handling goes through.
            if (!e.Handled && e.Key == Key.System && e.SystemKey == Key.F4 && Keyboard.Modifiers == ModifierKeys.Alt)
            { e.Handled = true; Close(); }
            base.OnPreviewKeyDown(e);
        }

        async void ShowSession(SessionInfo s, bool keepScroll)
        {
            shown = s; shownUpdated = s.Updated;
            MarkViewed(s);
            TranscriptTitle.Text = s.Title;
            TranscriptMeta.Text = s.MetaText;
            OpenFolderBtn.IsEnabled = Directory.Exists(s.Project ?? "");
            OpenFileBtn.IsEnabled = File.Exists(s.FilePath ?? "");
            ParentBtn.Visibility = s.Kind == "subagent" && s.ParentId != null && last.Sessions.Any(x => x.Source == s.Source && x.Id == s.ParentId) ? Visibility.Visible : Visibility.Collapsed;
            ContinueBtn.Visibility = s.Kind == "chat" && (s.Source == "claude" || s.Source == "codex") ? Visibility.Visible : Visibility.Collapsed;

            var sv = FindScroll(MessagesList);
            bool atBottom = sv == null || sv.VerticalOffset >= sv.ScrollableHeight - 4;
            var src = Scanner.ById(s.Source);
            List<ChatMessage> msgs;
            try
            {
                var root = Scanner.RootOf(App.Config, src);
                msgs = await Task.Run(() => src.Get(root, s));
            }
            catch (Exception ex) { msgs = new List<ChatMessage> { new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Could not read this session: " + ex.Message } }; }
            if (shown != s) return; // the user clicked something else meanwhile
            if (msgs.Count == 0) msgs.Add(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "No messages in this session yet." });
            foreach (var message in msgs) message.ProjectFolder = s.Project;
            MessagesList.ItemsSource = msgs;
            if (!keepScroll || atBottom) MessagesList.ScrollIntoView(msgs[msgs.Count - 1]);
        }

        internal static ScrollViewer FindScroll(DependencyObject d)
        {
            if (d is ScrollViewer sv) return sv;
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
            {
                var r = FindScroll(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
                if (r != null) return r;
            }
            return null;
        }

        void OpenFromGrid(object sender, MouseButtonEventArgs e)
        {
            if (sender is DataGrid g && g.SelectedItem is SessionInfo s) SelectSession(s);
        }

        void Parent_Click(object sender, RoutedEventArgs e)
        {
            if (shown?.ParentId == null) return;
            var parent = last.Sessions.FirstOrDefault(s => s.Source == shown.Source && s.Id == shown.ParentId);
            if (parent != null) ShowSession(parent, keepScroll: false);
        }

        void ContinueInChat_Click(object sender, RoutedEventArgs e)
        {
            var s = shown;
            if (s == null) return;
            CloseDrawer();
            Tabs.SelectedItem = ChatTab;
            AddPane(s);
        }

        void OpenProject_Click(object sender, RoutedEventArgs e) { if (shown != null && Directory.Exists(shown.Project)) Explorer(shown.Project, select: false); }
        void OpenFile_Click(object sender, RoutedEventArgs e) { if (shown != null && File.Exists(shown.FilePath)) Explorer(shown.FilePath, select: true); }

        static void Explorer(string path, bool select)
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (select) psi.ArgumentList.Add("/select," + path); else psi.ArgumentList.Add(path);
            Process.Start(psi);
        }

        // ---------------- agents & skills ----------------
        void ApplyAgentFilter()
        {
            var term = AgentSearch.Text.Trim();
            bool Match(string s) => term == "" || (s ?? "").IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
            var runs = last.Sessions.Where(s => s.Kind == "subagent" &&
                (!RunsTab.IsSelected || Match($"{s.AgentLabel} {s.Title} {s.Model} {s.Project} {s.SourceName} {s.Id} {s.ParentId}"))).ToList();
            var skills = skillDefs.Where(d => !SkillsTab.IsSelected || Match(d.Name + " " + d.Description + " " + d.Where)).ToList();
            if (Changed("runs", term + "|" + SessionsSig(runs))) RunsGrid.ItemsSource = runs;
            if (Changed("skills", term + "|" + string.Join(";", skills.Select(d => d.FilePath + d.Name)))) SkillsGrid.ItemsSource = skills;
            RunsTab.Header = $"Subagent runs ({runs.Count})";
            SkillsTab.Header = $"Skills ({skills.Count})";
        }

        void AgentSectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.OriginalSource != AgentSections || SkillsTab == null) return;
            AgentSearchHint.Text = DirectoryTab.IsSelected ? "Search agents" :
                AutomationsTab.IsSelected ? "Search automations" :
                RunsTab.IsSelected ? "Search subagent runs" : "Search skills";
            AgentSearch.Clear();
        }

        void AgentSearch_Changed(object sender, TextChangedEventArgs e)
        {
            if (SkillsGrid == null) return;
            if (DirectoryTab.IsSelected) RenderDirectory();
            ApplyAgentFilter();
            RenderAutomations();
        }

        void OpenDefinition(object sender, MouseButtonEventArgs e)
        {
            if (sender is DataGrid g && g.SelectedItem is AgentDefinition d && File.Exists(d.FilePath))
                OpenAgentDefinition(d);
        }

        // ---------------- ECC ----------------
        readonly List<Button> eccButtons = new List<Button>();   // every button that needs the CLI
        Button eccActiveButton;                                  // the check whose output is showing
        string[] eccLastArgs; string eccLastLabel;
        System.Threading.CancellationTokenSource eccCancel;
        readonly DispatcherTimer eccClock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        DateTime eccStarted;
        bool eccBusy, eccHasCli;

        System.Windows.Media.Brush Res(string key) => (System.Windows.Media.Brush)FindResource(key);

        void BuildEccButtons()
        {
            foreach (var c in EccTools.Checks)
            {
                var b = new Button { Content = c.Label, ToolTip = c.Help, Margin = new Thickness(0, 0, 8, 8), Tag = c };
                b.Click += async (s, e) => { MarkActive(b); await RunEcc(c.Label, c.Args); };
                EccChecksPanel.Children.Add(b);
                eccButtons.Add(b);
            }
            foreach (var c in EccTools.Interactive)
            {
                bool danger = c.Args[0] == "uninstall";
                var b = new Button { Content = c.Label, ToolTip = c.Help, Margin = new Thickness(0, 0, 8, 8), Tag = c };
                if (danger) { b.Style = (Style)FindResource("Quiet"); b.Foreground = Res("Danger"); b.Padding = new Thickness(10, 5, 10, 5); }
                b.Click += (s, e) =>
                {
                    if (danger && MessageBox.Show(this, "Open ECC's uninstaller? It removes the files ECC installed. You confirm in the terminal window.", "ECC", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                    try
                    {
                        EccTools.OpenInTerminal(c);
                        MarkActive(null);
                        SetEccOutput(c.Label, $"Opened \"{c.Label}\" in a terminal window. Answer its questions there, then click Check again.", "terminal");
                    }
                    catch (Exception ex) { SetEccOutput(c.Label, ex.Message, "failed"); }
                };
                EccInteractivePanel.Children.Add(b);
                eccButtons.Add(b);
            }
            eccButtons.Add(EccAskBtn);
            eccClock.Tick += (s, e) => EccOutputMeta.Text = $"running · {(DateTime.Now - eccStarted).TotalSeconds:0.0}s";
        }

        void MarkActive(Button b)
        {
            if (eccActiveButton != null) eccActiveButton.ClearValue(BorderBrushProperty);
            eccActiveButton = b;
            if (b != null) b.BorderBrush = Res("Accent");
        }

        void SetEccOutput(string title, string text, string meta)
        {
            EccOutputTitle.Text = title;
            EccOutput.Text = text;
            EccOutputMeta.Text = meta ?? "";
            EccOutputMeta.Foreground = Res("Muted");
            EccOutput.ScrollToHome();
        }

        void SetEccBusy(bool busy)
        {
            eccBusy = busy;
            EccProgress.Visibility = busy ? Visibility.Visible : Visibility.Hidden;
            EccStopBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            EccRerunBtn.IsEnabled = !busy && eccLastArgs != null && eccHasCli;
            UpdateEccButtons();
            if (busy) { eccStarted = DateTime.Now; eccClock.Start(); } else eccClock.Stop();
        }

        void UpdateEccButtons()
        {
            foreach (var b in eccButtons) b.IsEnabled = eccHasCli && !eccBusy;
        }

        async Task RunEcc(string label, string[] args)
        {
            if (eccBusy) return;
            eccLastArgs = args; eccLastLabel = label;
            eccCancel = new System.Threading.CancellationTokenSource();
            SetEccOutput(label, "", "running");
            SetEccBusy(true);
            try
            {
                var r = await EccTools.Run(args, eccCancel.Token);
                var secs = (DateTime.Now - eccStarted).TotalSeconds;
                EccOutput.Text = r.Text;
                EccOutput.ScrollToHome();
                EccOutputMeta.Text = r.Cancelled ? $"stopped · {secs:0.0}s"
                                   : r.ExitCode == null ? $"timed out · {secs:0.0}s"
                                   : $"{secs:0.0}s · exit {r.ExitCode}";
                EccOutputMeta.Foreground = r.Cancelled ? Res("Muted") : r.ExitCode == 0 ? Res("Good") : Res("Danger");
                if (!r.Cancelled)
                    AddAlert(null, r.ExitCode == 0 ? "info" : "error",
                             label + (r.ExitCode == 0 ? $" finished in {secs:0.0}s" : r.ExitCode == null ? " timed out" : $" failed (exit {r.ExitCode})"), who: "ECC");
            }
            catch (Exception ex) { EccOutput.Text = "Failed: " + ex.Message; EccOutputMeta.Text = "failed"; }
            finally { eccCancel.Dispose(); eccCancel = null; SetEccBusy(false); }
        }

        void EccStop_Click(object sender, RoutedEventArgs e) => eccCancel?.Cancel();

        async void EccRerun_Click(object sender, RoutedEventArgs e)
        {
            if (eccLastArgs != null) await RunEcc(eccLastLabel, eccLastArgs);
        }

        void EccCopy_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(EccOutput.Text)) return;
            try { Clipboard.SetText(EccOutput.Text); EccOutputMeta.Text = "copied"; EccOutputMeta.Foreground = Res("Muted"); } catch { }
        }

        void EccClear_Click(object sender, RoutedEventArgs e)
        {
            if (eccBusy) return;
            MarkActive(null);
            SetEccOutput("Output", "", "");
        }

        async void EccConsult_Click(object sender, RoutedEventArgs e)
        {
            var q = EccConsultBox.Text?.Trim();
            if (string.IsNullOrEmpty(q)) { SetEccOutput("Ask ECC", "Type what you work on first.", ""); EccConsultBox.Focus(); return; }
            MarkActive(null);
            await RunEcc("Ask ECC: " + q, new[] { "consult", q });
        }

        void EccConsultBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && EccAskBtn.IsEnabled) { e.Handled = true; EccConsult_Click(sender, e); }
        }

        void EccConsultBox_TextChanged(object sender, TextChangedEventArgs e) =>
            EccConsultHint.Visibility = EccConsultBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        void EccInstall_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                EccTools.InstallCli();
                SetEccOutput("Install ECC CLI", $"Installing {EccTools.PackageSpec} from npm in a terminal window.\nWhen it finishes, click Check again.", "terminal");
            }
            catch (Exception ex) { SetEccOutput("Install ECC CLI", ex.Message, "failed"); }
        }

        void EccCheck_Click(object sender, RoutedEventArgs e) => ForceFullRefresh();

        void SetDot(System.Windows.Shapes.Ellipse dot, bool ok) => dot.Fill = ok ? Res("Good") : Res("Line");

        void UpdateEccStatus()
        {
            var version = EccTools.InstalledVersion();
            eccHasCli = version != null;
            SetDot(EccCliDot, eccHasCli);
            EccCliStatus.Text = eccHasCli ? "CLI " + version : "CLI not installed";
            EccCliStatus.Foreground = eccHasCli ? Res("Text") : Res("Muted");
            EccInstallBtn.Content = eccHasCli ? "Reinstall ECC CLI" : "Install ECC CLI";
            bool plugin = EccTools.ClaudePluginInstalled();
            SetDot(EccPluginDot, plugin);
            EccPluginStatus.Text = plugin ? "Plugin on in Claude Code" : "Plugin not installed in Claude Code";
            EccPluginStatus.Foreground = plugin ? Res("Text") : Res("Muted");
            var root = Scanner.RootOf(App.Config, Scanner.ById("ecc"));
            var dbs = EccSource.Dbs(root).Count(d => File.Exists(d.path));
            var eccOn = App.Config.For("ecc").Enabled;
            SetDot(EccDataDot, dbs > 0);
            EccDataStatus.Text = $"{dbs} of 2 databases found" + (dbs > 0 && !eccOn ? " · connect ECC on the Connections tab to show them" : "");
            EccDataStatus.Foreground = dbs > 0 ? Res("Text") : Res("Muted");
            EccNeedsCli.Visibility = eccHasCli ? Visibility.Collapsed : Visibility.Visible;
            UpdateEccButtons();
            EccRerunBtn.IsEnabled = !eccBusy && eccLastArgs != null && eccHasCli;

            var overview = eccOn && Scanner.ById("ecc") is EccSource es ? es.Overview(root) : new List<EccDatabase>();
            var dbSig = eccOn + "|" + string.Join(";", overview.Select(d => d.Path + d.Exists + d.Error + string.Join(",", d.Tables.Select(t => t.Name + ":" + t.Count))));
            if (!Changed("eccdb", dbSig)) return; // keep open sections open between refreshes

            var tables = overview.Sum(d => d.Tables.Count);
            var rows = overview.Sum(d => d.Tables.Sum(t => (long)t.Count));
            EccDbSummary.Text = eccOn && overview.Count > 0 ? $"{tables} table{(tables == 1 ? "" : "s")} · {rows:N0} rows" : "";
            EccDbPanel.Children.Clear();
            if (!eccOn) { EccDbPanel.Children.Add(Muted("Connect ECC on the Connections tab to show its databases here.")); return; }
            foreach (var db in overview)
            {
                EccDbPanel.Children.Add(new TextBlock { Text = db.Name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
                if (!db.Exists) { EccDbPanel.Children.Add(Muted("Not created yet: " + db.Path)); continue; }
                if (db.Error != null) { EccDbPanel.Children.Add(Muted("Could not read: " + db.Error)); continue; }
                foreach (var t in db.Tables)
                {
                    var grid = new DataGrid { AutoGenerateColumns = true, MaxHeight = 260, Margin = new Thickness(0, 4, 0, 8) };
                    // TextBlock headers keep underscores (a plain string header treats "_" as a shortcut-key marker).
                    grid.AutoGeneratingColumn += (s, ev) => ev.Column.Header = new TextBlock { Text = ev.PropertyName };
                    grid.ItemsSource = t.Rows.DefaultView;
                    var header = new TextBlock();
                    header.Inlines.Add(new System.Windows.Documents.Run(t.Name));
                    header.Inlines.Add(new System.Windows.Documents.Run($"   {t.Count:N0}") { Foreground = Res("Muted") });
                    EccDbPanel.Children.Add(new Expander { Header = header, Content = grid, Margin = new Thickness(0, 0, 0, 2) });
                }
            }
        }

        TextBlock Muted(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource("Muted") };

        // ---------------- connections & settings ----------------
        void Toggle_Click(object sender, RoutedEventArgs e)
        {
            var id = (string)((FrameworkElement)sender).Tag;
            var sc = App.Config.For(id);
            sc.Enabled = !sc.Enabled;
            App.Config.Save();
            ConnRows.ItemsSource = null;
            ForceFullRefresh();
        }

        void SetPath(string id, string path)
        {
            var src = Scanner.ById(id);
            var sc = App.Config.For(id);
            var p = (path ?? "").Trim();
            if (Profiles.Refusal(Environment.ExpandEnvironmentVariables(p), orAbove: true) is string why)
            {
                MessageBox.Show(this, why + " The folder wasn't changed.", "SkreetOs");
                ConnRows.ItemsSource = null;
                ForceFullRefresh();
                return;
            }
            sc.Path = string.Equals(p, src.DefaultPath, StringComparison.OrdinalIgnoreCase) ? "" : p;
            App.Config.Save();
            ConnRows.ItemsSource = null;
            ForceFullRefresh();
        }

        void Path_LostFocus(object sender, RoutedEventArgs e)
        {
            var tb = (TextBox)sender;
            var id = (string)tb.Tag;
            if (!string.Equals(tb.Text.Trim(), Scanner.RootOf(App.Config, Scanner.ById(id)), StringComparison.OrdinalIgnoreCase)) SetPath(id, tb.Text);
        }

        void PathBrowse_Click(object sender, RoutedEventArgs e)
        {
            var id = (string)((FrameworkElement)sender).Tag;
            using var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Scanner.RootOf(App.Config, Scanner.ById(id)), Description = "Pick the folder where this tool saves its history" };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) SetPath(id, dlg.SelectedPath);
        }

        void PathDefault_Click(object sender, RoutedEventArgs e) => SetPath((string)((FrameworkElement)sender).Tag, "");

        void InitAlertSettings()
        {
            var a = App.Config.Alerts ??= new AlertSettings();
            void Bind(CheckBox box, Func<bool> get, Action<bool> set)
            {
                box.IsChecked = get();
                box.Click += (s, e) => { set(box.IsChecked == true); App.Config.Save(); };
            }
            Bind(AlertDesktopCheck, () => a.Desktop, v => a.Desktop = v);
            Bind(AlertSoundCheck, () => a.Sound, v => a.Sound = v);
            Bind(AlertElsewhereCheck, () => a.ChatsElsewhere, v => a.ChatsElsewhere = v);
            Bind(AlertWaitingCheck, () => a.Waiting, v => a.Waiting = v);
            Bind(AlertNewChatsCheck, () => a.NewChats, v => a.NewChats = v);
            Bind(AlertSubagentsCheck, () => a.Subagents, v => a.Subagents = v);
        }

        void TestAlert_Click(object sender, RoutedEventArgs e)
        {
            Tabs.SelectedItem = ConnectionsTab; // not the Chat tab, so the notification shows
            AddAlert(null, "info", "This is how alerts look. Clicking a notification takes you to what it's about.", who: "Test");
        }

        void Startup_Click(object sender, RoutedEventArgs e)
        {
            App.Config.StartWithWindows = StartupCheck.IsChecked == true;
            App.Config.Save();
            try { Autostart.Apply(App.Config.StartWithWindows); }
            catch (Exception ex) { MessageBox.Show(this, "Could not change the startup setting: " + ex.Message); }
        }

        void OpenConfig_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(AppConfig.Dir);
            Explorer(AppConfig.Dir, select: false);
        }

        // After a setting changes: rescan everything, including agent and skill files, and redraw every list.
        void ForceFullRefresh()
        {
            ForgetSignatures();
            defsScannedAt = DateTime.MinValue;
            RefreshNow();
        }


        void NavChat_Click(object sender, RoutedEventArgs e) { CloseDrawer(); Tabs.SelectedItem = ChatTab; }
        void NavOverview_Click(object sender, RoutedEventArgs e) { CloseDrawer(); Tabs.SelectedItem = OverviewTab; }
        void NavPalette_Click(object sender, RoutedEventArgs e) => TogglePalette();

        void AgentsSettings_Click(object sender, RoutedEventArgs e)
        {
            CloseDrawer();
            Tabs.SelectedItem = AgentsTab;
            DirectoryTab.IsSelected = true;
        }
        void EccSettings_Click(object sender, RoutedEventArgs e) => Tabs.SelectedItem = EccTab;
        void GoConnections_Click(object sender, RoutedEventArgs e) => Tabs.SelectedItem = ConnectionsTab;

        // ---------------- status bar ----------------
        readonly DispatcherTimer statusClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool spinning;

        void InitStatusBar()
        {
            // Hidden in the tray, only the tray tooltip is kept current.
            statusClock.Tick += (s, e) => { if (IsVisible) UpdateStatusBar(); else UpdateTrayStatus(); };
            ActivityPopup.Closed += (s, e) => activityClosed = DateTime.UtcNow;
            statusClock.Start();
            UpdateStatusBar();
        }

        static string Elapsed(DateTime? since)
        {
            if (since == null) return "";
            var t = DateTime.UtcNow - since.Value;
            return t.TotalSeconds < 60 ? $"{(int)t.TotalSeconds}s"
                 : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s"
                 : $"{(int)t.TotalHours}h {t.Minutes:00}m";
        }

        // What calls for you, most urgent first: "1 error · 1 needs you · 2 ready for review". Counts the same items as the
        // bottom bar (panes, plus chats in other windows), so the activity text, tray and bottom bar always agree.
        List<string> AttentionParts(bool shortReview = false)
        {
            var entries = AttentionEntries();
            int errors = entries.Count(e => e.Tone == AgentTone.Error);
            int needs = entries.Count(e => e.Tone == AgentTone.NeedsYou);
            int review = entries.Count(e => e.Tone == AgentTone.Review);
            var parts = new List<string>();
            if (errors > 0) parts.Add(errors == 1 ? "1 error" : $"{errors} errors");
            if (needs > 0) parts.Add(needs == 1 ? "1 needs you" : $"{needs} need you");
            if (review > 0) parts.Add($"{review} ready" + (shortReview ? "" : " for review"));
            return parts;
        }

        internal static string RunningModels(IEnumerable<string> models) =>
            string.Join(" · ", models.GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} ×{group.Count()}"));

        void UpdateStatusBar()
        {
            var busy = panes.Where(p => p.Busy).ToList();
            var attention = AttentionParts();
            var text = (System.Windows.Media.Brush)FindResource("Text");
            var muted = (System.Windows.Media.Brush)FindResource("Muted");
            if (busy.Count > 0)
            {
                ActivityText.Text = RunningModels(busy.Select(p => p.ModelName));
                ActivitySeg.ToolTip = ActivityText.Text + "\nClick to see each chat's plan.";
                ActivityText.Foreground = text;
                ActivityGlyph.Text = ""; // sync arrows, spinning
                ActivityGlyph.Foreground = Tones.Brush(AgentTone.Working);
                Spin(true);
            }
            else
            {
                Spin(false);
                ActivitySeg.ToolTip = "What your chats are doing. Click to see each chat's plan.";
                ActivityText.Foreground = muted;
                var top = AttentionEntries().Select(x => x.Tone).OrderBy(Tones.Rank).Cast<AgentTone?>().FirstOrDefault();
                if (top != null)
                {
                    ActivityGlyph.Text = top == AgentTone.Error ? "" : top == AgentTone.NeedsYou ? "" : ""; // error badge, warning, check
                    ActivityGlyph.Foreground = Tones.Brush(top.Value);
                    ActivityText.Text = string.Join(" · ", attention);
                    ActivityText.Foreground = text;
                }
                else { ActivityGlyph.Text = ""; ActivityGlyph.Foreground = muted; ActivityText.Text = panes.Count == 1 ? "Chat idle" : $"{panes.Count} chats idle"; }
            }
            if (ActivityPopup.IsOpen) BuildActivityPanel();

            // Keep the pill ages ticking (pane headers).
            foreach (var p in panes) p.RefreshPill();
            UpdateAgentsSeg();
            UpdateAgentLimitSeg();   // the running count changes as turns start and end, not only when panes open or close
            TickTasks();
            UpdateBottomBar();
            UpdateTrayStatus();
        }

        // The tray icon's tooltip: "SkreetOs · 1 working · 1 needs you · 2 ready".
        void UpdateTrayStatus()
        {
            var parts = new List<string>();
            int working = panes.Count(p => p.Tone == AgentTone.Working);
            if (working > 0) parts.Add($"{working} working");
            parts.AddRange(AttentionParts(shortReview: true));
            (Application.Current as App)?.SetTrayStatus(string.Join(" · ", parts.Prepend(App.TitleText)));
        }

        void Spin(bool on)
        {
            if (on == spinning) return;
            spinning = on;
            if (on)
                ActivitySpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
            else
            {
                ActivitySpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
                ActivitySpin.Angle = 0;
            }
        }

        DateTime activityClosed;

        void ActivitySeg_Click(object sender, RoutedEventArgs e)
        {
            // Clicking the button while the popup is open closes it on mouse-down; don't reopen it on the click.
            if (ActivityPopup.IsOpen || DateTime.UtcNow - activityClosed < TimeSpan.FromMilliseconds(250)) { ActivityPopup.IsOpen = false; return; }
            BuildActivityPanel();
            ActivityPopup.IsOpen = true;
        }

        // One block per chat pane, working ones first: what it's doing, for how long, and its plan.
        void BuildActivityPanel()
        {
            var fg = (System.Windows.Media.Brush)FindResource("Text");
            var muted = (System.Windows.Media.Brush)FindResource("Muted");
            var accent = Tones.Brush(AgentTone.Working);   // in progress
            var good = Tones.Brush(AgentTone.Review);      // done
            var line = (System.Windows.Media.Brush)FindResource("Line");
            var icons = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            ActivityPanel.Children.Clear();
            var ordered = panes.OrderByDescending(p => p.Busy).ThenByDescending(p => p.Unread).ToList();
            for (int n = 0; n < ordered.Count; n++)
            {
                var p = ordered[n];
                var block = new StackPanel { Margin = new Thickness(0, n == 0 ? 0 : 8, 0, 0) };
                if (n > 0) block.Children.Add(new Border { Height = 1, Background = line, Margin = new Thickness(0, 0, 0, 8) });

                // Header: state dot, pane name and last prompt; elapsed time on the right. Click to jump to the pane.
                var head = new DockPanel { Background = System.Windows.Media.Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "Go to this chat" };
                var time = new TextBlock { Text = p.Busy ? Elapsed(p.Chat.TurnStarted) : p.State, Foreground = muted, FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
                DockPanel.SetDock(time, Dock.Right);
                head.Children.Add(time);
                head.Children.Add(new TextBlock
                {
                    Text = "● ", FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Tones.Brush(p.Tone), ToolTip = Tones.Label(p.Tone)
                });
                head.Children.Add(new TextBlock
                {
                    Text = p.PaneName + (p.Chat.Messages.Any(m => m.IsUser) ? " — " + p.LastPrompt : ""),
                    FontWeight = FontWeights.SemiBold, Foreground = fg, TextTrimming = TextTrimming.CharacterEllipsis
                });
                var target = p;
                head.MouseLeftButtonUp += (_, _) => { ActivityPopup.IsOpen = false; ShowPane(target); };
                block.Children.Add(head);

                if (p.Busy)
                    block.Children.Add(new TextBlock { Text = p.Chat.Activity ?? "Working", Foreground = accent, FontSize = 12, Margin = new Thickness(14, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });

                var plan = p.Chat.Plan;
                if (plan.Count > 0)
                {
                    var done = plan.Count(s => s.Status == "completed");
                    block.Children.Add(new TextBlock { Text = $"Plan · {done} of {plan.Count} done", Foreground = muted, FontSize = 11, Margin = new Thickness(14, 6, 0, 2) });
                    foreach (var s in plan)
                    {
                        var row = new DockPanel { Margin = new Thickness(14, 2, 0, 0) };
                        var (glyph, color) = s.Status switch
                        {
                            "completed" => ("", good),
                            "in_progress" => ("", accent),
                            _ => ("", muted)
                        };
                        var mark = new TextBlock { Text = glyph, FontFamily = icons, FontSize = 11, Foreground = color, Width = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0) };
                        DockPanel.SetDock(mark, Dock.Left);
                        row.Children.Add(mark);
                        row.Children.Add(new TextBlock
                        {
                            Text = s.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                            Foreground = s.Status == "in_progress" ? fg : muted,
                            TextDecorations = s.Status == "completed" ? TextDecorations.Strikethrough : null
                        });
                        block.Children.Add(row);
                    }
                }
                else if (p.Busy)
                    block.Children.Add(new TextBlock { Text = "No plan for this turn yet.", Foreground = muted, FontSize = 11, Margin = new Thickness(14, 4, 0, 0) });
                ActivityPanel.Children.Add(block);
            }
            if (ordered.Count == 0)
                ActivityPanel.Children.Add(new TextBlock { Text = "No chat panes open.", Foreground = muted });
        }
        // ---------------- chat workspace ----------------
        // Panes of chats. It starts with one pane in the middle; each added chat adds a pane.
        // Up to 6 are on screen at once (a page); layouts, zoom, drag to swap and pages live in MainWindow.Panes.cs.
        // Settings → Maximum agents (AgentLimit.cs); read live so a change applies to the next launch.
        static int MaxPanes => AgentLimit.Resolve(App.Config.MaxAgents);
        readonly List<ChatPane> panes = new List<ChatPane>();
        readonly System.Collections.ObjectModel.ObservableCollection<AlertItem> alerts = new System.Collections.ObjectModel.ObservableCollection<AlertItem>();
        int paneCounter;

        // An alert's history entry, newest first in `alerts`; shown under "Recent alerts" in the status bar's attention popup.
        public class AlertItem
        {
            public ChatPane Pane { get; set; }
            public SessionInfo Session { get; set; }
            public string Head { get; set; }                        // "14:05 · Pane 2"
            public string Text { get; set; }
            public AgentTone Tone { get; set; }
            public string PillText { get; set; }                    // what happened: "Reply ready", "Needs permission"…
            public string Kind { get; set; }
            // A permission request (or a chat elsewhere waiting on one): pinned at the top until you answer or dismiss it.
            // Clear and the 100-alert limit leave it alone; a chat elsewhere that moves on resolves it by itself.
            public bool Pending { get; set; }
            public string ApprovalId { get; set; }   // a live request still waiting mid-turn (Approvals.cs): Allow/Deny answer it
        }

        void InitChat()
        {
            alerts.CollectionChanged += (s, e) => AlertsChanged();
            InitPanes();
            // Where the keyboard goes when an overlay closes and what had it is no longer on screen (FocusRestore.cs):
            // the active pane's input, if the Chat tab is showing one.
            FocusRestore.Fallback = () =>
            {
                if (Tabs.SelectedItem != ChatTab) return false;
                var p = panes.Contains(lastFocusedPane) && FocusRestore.IsReallyFocusable(lastFocusedPane, needFocusable: false)
                    ? lastFocusedPane : panes.FirstOrDefault(x => FocusRestore.IsReallyFocusable(x, needFocusable: false));
                // Input.Focus, not FocusInput: handing the keyboard back isn't you reading the pane, so don't mark it read.
                return p != null && p.Input.Focus();
            };
            // Reopen the panes that were open when the app last closed (on the first page).
            var saved = App.Snapshot ? null : App.Config.Panes;
            if (saved != null && saved.Count > 0)
            {
                restoringPanes = true;
                try { foreach (var st in PaneState.Startup(saved, Profiles.Current, MaxPanes)) AddPane()?.ApplyState(st); }
                finally { restoringPanes = false; }
            }
            else AddPane();
            if (App.Snapshot) return;
            SkreetStore.Try(s => s.CloseChatsExcept(panes.Select(p => p.ChatUid)));
            if (SkreetStore.Shared?.HeldBack is string why)
                Dispatcher.BeginInvoke(new Action(() => AddAlert(null, "error", why, who: "History database")), DispatcherPriority.Background);   // once the window is up
        }

        internal string RestartBlocker => eccBusy || automationCancellation != null || panes.Any(p => p.Busy)
            ? "Wait for running chats, automations and ECC tasks to finish before restarting."
            : panes.Any(p => p.HasDraft) ? "Send or clear unsent chat drafts before restarting." : null;

        void RestartUpdate_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).Restart();

        string savedPanesSig = "";
        bool viewedDirty;   // chats marked as opened since the last save (see MarkViewed)
        string PanesSig() => System.Text.Json.JsonSerializer.Serialize(panes.Select(p => p.GetState()).ToList());

        // Remembers the open panes (framework, chat, folder, permissions, model) so they come back next launch.
        // Also writes the chats you've opened (AppConfig.Viewed) when those changed.
        public void SavePanes(bool force = false)
        {
            if (App.Snapshot || panes.Count == 0) return;
            var sig = PanesSig();
            if (!force && sig == savedPanesSig && !viewedDirty) return;
            savedPanesSig = sig;
            viewedDirty = false;
            App.Config.Panes = panes.Select(p => p.GetState()).ToList();
            try { App.Config.Save(); } catch { }
            foreach (var p in panes) p.SaveChat();
        }

        // quiet: opened by something other than you (a scheduled agent). It joins the pane list without switching page,
        // un-zooming or taking the keyboard; the caller raises an alert instead.
        ChatPane AddPane(SessionInfo open = null, bool quiet = false)
        {
            if (panes.Count >= MaxPanes)
            {
                AddAlert(null, "error", AgentLimit.BlockedMessage(panes.Count, MaxPanes), who: "Agent limit");
                FlashAgentLimit();
                return null;
            }
            var folder = panes.LastOrDefault()?.CurrentFolder ?? App.Config.ChatFolder;
            var pane = new ChatPane(++paneCounter, folder);
            pane.Alert += (p, kind, text) => AddAlert(p, kind, text);
            pane.CloseRequested += RemovePane;
            pane.AddPaneRequested += p => AddPane();
            pane.Changed += p => UpdatePaneBar();
            pane.TurnFinished += p =>
            {
                if (!p.Failed) RecordAgentUse(p.Tool, p.Chat.AgentName);
                TaskTurnFinished(p);
                SavePanes(force: true);
                ForceFullRefresh();
            };
            WirePane(pane);
            pane.UpdateChoices(last.Sessions);
            pane.UpdateAgents(agentDefs);
            pane.UpdateSkills(skillDefs);
            panes.Add(pane);
            if (!restoringPanes && !quiet) RevealPane(pane);   // a new pane is shown: its page, or itself in Single; un-zooms
            LayoutPanes();
            if (open != null) { MarkViewed(open); pane.OpenSession(open); }
            if (quiet) return pane;
            // Restored panes on a later page stay collapsed and unread until you go there.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (panes.Contains(pane) && pane.Visibility == Visibility.Visible) pane.FocusInput();
            }), DispatcherPriority.Input);
            return pane;
        }

        void RemovePane(ChatPane pane)
        {
            VoiceReader.Stop(pane);
            ForgetPane(pane);   // while it's still in the list, so Single can move to its neighbour
            panes.Remove(pane);
            pane.CloseChat();
            foreach (var a in alerts.Where(a => a.Pane == pane).ToList()) alerts.Remove(a);
            if (panes.Count == 0) AddPane(); // always keep one pane
            LayoutPanes();
            SavePanes();
        }

        // kind: done (pane replied) · finished (chat elsewhere) · subagent · started · early (a schedule started a task that waits on others) · waiting · permission · error · info
        void AddAlert(ChatPane pane, string kind, string text, SessionInfo session = null, string who = null, string approvalId = null)
        {
            // Permission alerts are live requests only (Approvals.cs, approvalId), and only while they still wait
            // (PruneEndedApprovals). A refusal from a finished turn is already decided, so it gets no alert; nor does a
            // Claude pane in Auto mode, which settles its own requests.
            if (kind == "permission" && (approvalId == null || pane?.DecidesPermissionsItself == true)) return;
            // Finished things are green (ready for review), news is informational, errors are red, and only a live
            // permission question is orange (Needs you). A chat elsewhere quiet on a tool call is only a guess at a
            // permission prompt, and orchestrator notes aren't permission questions, so neither is orange.
            var (tone, label) = kind switch
            {
                "done" => (AgentTone.Review, "Reply ready"),
                "finished" => (AgentTone.Review, "Chat finished"),
                "subagent" => (AgentTone.Review, "Subagent finished"),
                "started" => (AgentTone.Working, "New chat"),
                "early" => (AgentTone.Working, "Started early"),
                "info" => (AgentTone.Working, "Done"),
                "waiting" => (AgentTone.Working, "Still running"),
                "permission" => (AgentTone.NeedsYou, "Needs you"),
                "needs" => (AgentTone.Working, "Orchestrator"),
                _ => (AgentTone.Error, "Problem")
            };
            var source = pane != null ? pane.PaneName : who;
            bool pending = kind == "permission";
            // A newer request from the same pane or chat replaces the one still waiting.
            if (pending)
                foreach (var old in alerts.Where(a => a.Pending && a.Kind == kind && a.ApprovalId == null &&
                             (pane != null ? a.Pane == pane : session != null && a.Session?.ViewKey == session.ViewKey)).ToList())
                    alerts.Remove(old);
            alerts.Insert(0, new AlertItem
            {
                Pane = pane, Session = session, Tone = tone, PillText = label, Text = text, Kind = kind, Pending = pending,
                ApprovalId = approvalId,
                Head = DateTime.Now.ToString("HH:mm") + (string.IsNullOrEmpty(source) ? "" : " · " + source)
            });
            while (alerts.Count > 100 && alerts.LastOrDefault(a => !a.Pending) is AlertItem oldest) alerts.Remove(oldest);

            // Every alert has a sound: finished things chime up, things that need you chime down, news gets a soft tick.
            var cfg = App.Config.Alerts;
            if (cfg.Sound)
            {
                if (kind is "error" or "permission" or "early") Chime.Attention();
                else if (kind == "started" || kind == "info" || kind == "waiting" || kind == "needs") Chime.Soft();
                else Chime.Done();
            }

            // You're looking at the pane this alert is about: no pop-up or taskbar flash. Alerts about chats elsewhere
            // (or panes on another page / hidden by zoom) still notify, since the Chat tab no longer lists alerts.
            bool seeing = IsVisible && IsActive && WindowState != WindowState.Minimized && Tabs.SelectedItem == ChatTab
                          && pane != null && pane.IsVisible;
            if (seeing) return;
            if (IsVisible && !IsActive) FlashTaskbar();
            if (cfg.Desktop && Application.Current is App app)
            {
                var title = label + (string.IsNullOrEmpty(source) ? "" : " · " + source);
                app.Notify(title, text, kind == "error" || kind == "permission", () => { if (kind == "needs") OpenOrchestrator(); else OpenAlert(pane, session); });
            }
        }

        // Takes you to whatever an alert is about: its pane, or the chat (opened in a pane).
        void OpenAlert(ChatPane pane, SessionInfo session)
        {
            Tabs.SelectedItem = ChatTab;
            if (pane != null && panes.Contains(pane)) { ShowPane(pane); return; }
            if (session == null) return;
            MarkViewed(session);
            if (session.Kind == "subagent") { SelectSession(session); return; }
            // A session without an id must not match a fresh pane (whose SessionId is also null).
            var open = session.Id == null ? null : panes.FirstOrDefault(p => p.Chat.SessionId == session.Id);
            if (open != null) ShowPane(open);
            else if (session.Kind == "chat") AddPane(session);
        }

        // ---------------- watching everything ----------------
        readonly SessionWatcher watcher = new SessionWatcher();
        readonly Dictionary<string, string> toolErrors = new Dictionary<string, string>();

        void WatchForEvents()
        {
            var cfg = App.Config.Alerts;
            var owned = new HashSet<string>(panes.Where(p => p.Chat.SessionId != null).Select(p => p.Chat.SessionId));
            var events = watcher.Update(last.Sessions, owned, App.Config.Viewed);
            // A chat open in a pane shows the pane's own status everywhere.
            foreach (var p in panes.Where(p => p.Chat.SessionId != null))
                foreach (var s in last.Sessions.Where(s => s.Id == p.Chat.SessionId && s.Source == p.Chat.Tool))
                {
                    s.Tone = p.Tone; s.ToneSinceUtc = p.ToneSinceUtc;
                }
            foreach (var ev in events)
            {
                if (ev.Kind == "started" && !cfg.NewChats) continue;
                if (ev.Kind == "finished" && !cfg.ChatsElsewhere) continue;
                if (ev.Kind == "subagent" && !cfg.Subagents) continue;
                if (ev.Kind == "waiting" && !cfg.Waiting) continue;
                var s = ev.Session;
                AddAlert(null, ev.Kind, ev.Text, s, s.SourceName + (s.ProjectShort == "" ? "" : " · " + s.ProjectShort));
            }
            // A chat elsewhere that was waiting has moved on (you answered it in its own window): its alert is done.
            foreach (var a in alerts.Where(a => a.Pending && a.Kind == "waiting" && a.Session != null).ToList())
            {
                var now = last.Sessions.FirstOrDefault(x => x.ViewKey == a.Session.ViewKey);
                // Only real progress counts, not SkreetOs giving up on watching it (it keeps waiting for you).
                if (now == null || now.Updated != a.Session.Updated || now.Messages != a.Session.Messages) alerts.Remove(a);
            }
            // A connected tool that starts failing to read (or recovers).
            foreach (var st in last.Statuses.Where(x => x.Enabled))
            {
                toolErrors.TryGetValue(st.Id, out var before);
                if (st.Error != before)
                {
                    if (!string.IsNullOrEmpty(st.Error)) AddAlert(null, "error", "Couldn't read " + st.Name + ": " + st.Error, who: st.Name);
                    toolErrors[st.Id] = st.Error;
                }
            }
        }

        // The alert history changed: the status bar's attention summary and its "Recent alerts" list show it
        // (MainWindow.StatusBar.cs), and so does the Chat tab's count (see UpdateBottomBar).
        void AlertsChanged()
        {
            alertsVersion++;
            UpdateBottomBar();
        }

        // Clear leaves permission requests: they stay until you Allow or Deny them.
        void ClearAlerts()
        {
            foreach (var a in alerts.Where(a => !a.Pending).ToList()) alerts.Remove(a);
        }

        // A permission alert whose request has ended (answered in its pane, expired, or its turn finished) is gone at
        // once, even if the Ended event never reached it. True when it removed any (the removal refreshes the bar).
        bool PruneEndedApprovals()
        {
            var stale = alerts.Where(a => a.ApprovalId != null).ToList();
            if (stale.Count == 0) return false;
            var live = new HashSet<string>(Approvals.Pending.Select(r => r.Id));
            stale.RemoveAll(a => live.Contains(a.ApprovalId) && panes.Contains(a.Pane));
            foreach (var a in stale) alerts.Remove(a);
            return stale.Count > 0;
        }

        // Remembers that you've opened a chat, so it no longer reads as ready for review (until it changes again).
        void MarkViewed(SessionInfo s)
        {
            if (s?.Id == null || App.Snapshot) return;
            // Alerts can hold an older copy of the session; use the newest scanned one.
            var current = last.Sessions.FirstOrDefault(x => x.Source == s.Source && x.Id == s.Id);
            var ticks = Math.Max(s.Updated.Ticks, current?.Updated.Ticks ?? 0);
            var viewed = App.Config.Viewed ??= new Dictionary<string, long>();
            if (viewed.TryGetValue(s.ViewKey, out var had) && had >= ticks) return;
            viewed[s.ViewKey] = ticks;
            foreach (var x in new[] { s, current })
                if (x?.Tone == AgentTone.Review) x.Tone = AgentTone.Idle;
            viewedDirty = true; // saved with the panes on the next 5-second tick (and on quit)
            UpdateBottomBar();  // it may no longer call for you
        }

        void UpdatePanesFromScan()
        {
            foreach (var p in panes)
            {
                p.UpdateAgents(agentDefs);
                p.UpdateSkills(skillDefs);
                p.UpdateChoices(last.Sessions);
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool FlashWindow(IntPtr hwnd, bool invert);
        void FlashTaskbar()
        {
            try { FlashWindow(new WindowInteropHelper(this).Handle, true); } catch { }
        }

        // Test helper: renders every tab to a PNG file. With a prompt, also runs a two-pane chat test.
        public async Task Snapshot(string dir, string chatPrompt = null)
        {
            Directory.CreateDirectory(dir);
            SeedSnapshotTasks();   // a throwaway task database, so the rail and board have cards (MainWindow.Tasks.cs)
            SeedSnapshotContext();   // a throwaway context folder, so your own facts are never read or written (MainWindow.Context.cs)
            RefreshNow();
            await Task.Delay(4000);
            Tabs.SelectedItem = ChatTab;
            await Task.Delay(800);
            Render(Path.Combine(dir, "chat-1pane.png"));
            if (chatPrompt != null)
            {
                var second = AddPane();
                second.SelectFramework("codex");
                await Task.Delay(500);
                await Task.WhenAll(panes[0].SendAsync(chatPrompt), second.SendAsync(chatPrompt));
                await Task.Delay(1500);
                Render(Path.Combine(dir, "chat-2panes.png"));
                // A follow-up in the same chats checks that continuing works for both CLIs.
                const string followUp = "What word did I ask you to reply with? Answer with that one word.";
                await Task.WhenAll(panes[0].SendAsync(followUp), second.SendAsync(followUp));
                await Task.Delay(1500);
                Render(Path.Combine(dir, "chat-followup.png"));
                AddPane(); AddPane();
                await Task.Delay(1500);
                Render(Path.Combine(dir, "chat-4panes.png"));
            }
            else
            {
                AddPane(); AddPane(); AddPane();
                panes[1].SetScale(1.3, hint: false);   // one pane at 130% (Ctrl+wheel, ChatPane.Scale.cs)
                await Task.Delay(1500);
                Render(Path.Combine(dir, "chat-4panes.png"));
            }
            // The terminal drawer under the panes, with fixed coloured output (MainWindow.Terminals.cs).
            ShowSnapshotTerminal();
            await Task.Delay(1200);
            Render(Path.Combine(dir, "terminal.png"));
            ShowTerminalDrawer(false);
            // A live permission request in a pane, and the Orchestrator page with NEEDS YOU cards (MainWindow.Orchestrator.cs).
            var demo = SnapshotApproval();
            panes[0].ShowApproval(demo);
            await Task.Delay(800);
            Render(Path.Combine(dir, "approval.png"));
            panes[0].EndApproval(demo.Id);
            SeedSnapshotOrchestrator();
            Tabs.SelectedItem = OrchestratorTab;
            await Task.Delay(1500);
            Render(Path.Combine(dir, "orchestrator.png"));
            for (int i = 0; i < Tabs.Items.Count; i++)
            {
                Tabs.SelectedIndex = i;
                // The Plugins tab loads its lists when opened; give the CLIs time to answer.
                if (Tabs.SelectedItem == PluginsTab) { RefreshPlugins(); await Task.Delay(35000); }
                await Task.Delay(2000);
                Render(Path.Combine(dir, $"tab{i}.png"));
                // The Context page is long: its task sections are at the bottom.
                if (Tabs.SelectedItem == ContextTab)
                {
                    ContextScroll.ScrollToEnd();
                    await Task.Delay(500);
                    Render(Path.Combine(dir, "context-end.png"));
                }
                // So is Connections: the alert and voice settings are at the bottom.
                if (Tabs.SelectedItem == ConnectionsTab)
                {
                    ConnectionsScroll.ScrollToEnd();
                    await Task.Delay(500);
                    Render(Path.Combine(dir, "connections-end.png"));
                }
            }
            // The transcript drawer, opened on the newest session.
            if (last.Sessions.Count > 0)
            {
                Tabs.SelectedItem = OverviewTab;
                SelectSession(last.Sessions[0]);
                await Task.Delay(1500);
                Render(Path.Combine(dir, "drawer.png"));
            }
            // The New task sheet over the chat tab.
            CloseDrawer();
            Tabs.SelectedItem = ChatTab;
            OpenNewTask();
            await Task.Delay(800);
            Render(Path.Combine(dir, "new-task.png"));
            TaskSheet.Close();
            // The hover chrome, both shown (normally they appear only at the window's top and right edges).
            Tabs.SelectedItem = ChatTab;
            barTimer.Stop();
            SetTitleBar(true); SetSideBar(true); SetTaskRail(true);
            await Task.Delay(800);
            Render(Path.Combine(dir, "chrome.png"));
        }

        // Test helper (--snapshot dir --quick): only the pages an appearance change touches most, for comparing themes.
        public async Task SnapshotQuick(string dir)
        {
            Directory.CreateDirectory(dir);
            SeedSnapshotTasks();
            SeedSnapshotContext();
            RefreshNow();
            await Task.Delay(4000);
            Tabs.SelectedItem = ChatTab;
            AddPane(); AddPane();
            await Task.Delay(1500);
            Render(Path.Combine(dir, "chat.png"));
            barTimer.Stop();
            SetTitleBar(true); SetSideBar(true); SetTaskRail(true);
            await Task.Delay(800);
            Render(Path.Combine(dir, "chrome.png"));
            foreach (var (tab, name) in new[] { (TasksTab, "tasks"), (OverviewTab, "overview"), (AppearanceTab, "appearance") })
            {
                Tabs.SelectedItem = tab;
                await Task.Delay(1500);
                Render(Path.Combine(dir, name + ".png"));
            }
            await Task.Delay(300);
            AppearanceScroll.ScrollToEnd();
            await Task.Delay(500);
            Render(Path.Combine(dir, "appearance-advanced.png"));
        }

        void Render(string file)
        {
            UpdateLayout();
            var rtb = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            if (Themes.Current.Palette.IsGlass)
            {
                // Glass: stand in for the blurred desktop behind the window (a busy mid-tone scene, the worst case for text).
                var under = new System.Windows.Media.DrawingVisual();
                using (var dc = under.RenderOpen())
                {
                    var r = new Rect(0, 0, ActualWidth, ActualHeight);
                    dc.DrawRectangle(new System.Windows.Media.LinearGradientBrush(
                        System.Windows.Media.Color.FromRgb(0x3A, 0x5F, 0x9E), System.Windows.Media.Color.FromRgb(0xB0, 0x6A, 0x8C), 20), null, r);
                    dc.DrawRectangle(new System.Windows.Media.RadialGradientBrush(
                        System.Windows.Media.Color.FromArgb(0xC0, 0xE8, 0xC0, 0x60), System.Windows.Media.Colors.Transparent)
                    { Center = new Point(0.7, 0.3), GradientOrigin = new Point(0.7, 0.3), RadiusX = 0.4, RadiusY = 0.5 }, null, r);
                }
                rtb.Render(under);
            }
            rtb.Render((System.Windows.Media.Visual)Content);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(file);
            enc.Save(fs);
        }
    }
}
