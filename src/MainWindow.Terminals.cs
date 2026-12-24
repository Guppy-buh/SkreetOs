using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // The terminal drawer under the chat panes: real shells (PowerShell, cmd) in tabs, from Terminal/. Ctrl+` shows,
    // focuses or hides it, Ctrl+Shift+` opens another terminal. The palette, the task cards and the Review page open
    // terminals in a pane's folder or a task's worktree. Open terminals and the drawer's height come back next launch.
    public partial class MainWindow
    {
        readonly List<TerminalSession> terminals = new();
        TerminalSession activeTerm;
        TerminalSettings TermCfg => App.Config.Terminal ??= new TerminalSettings();

        void InitTerminals()
        {
            UpdateShellButton();
            if (App.Snapshot) return;
            var cfg = TermCfg;
            if (!cfg.Open) return;
            var folders = cfg.Folders?.Where(f => !string.IsNullOrEmpty(f)).Take(8).ToList() ?? new();
            if (folders.Count == 0) folders.Add(DefaultTerminalFolder());
            loadingTerminals = true;   // no saves of a half-restored state
            try { foreach (var f in folders) AddTerminal(f, select: terminals.Count == 0); }
            finally { loadingTerminals = false; }
            ShowTerminalDrawer(true, focus: false);
        }

        // The folder a new terminal starts in: the focused pane's project, else your home folder.
        string DefaultTerminalFolder()
        {
            var folder = ScaleTarget()?.CurrentFolder;
            return Directory.Exists(folder ?? "") ? folder : Platform.StartFolder;
        }

        bool TerminalShown => TermDrawer.Visibility == Visibility.Visible;
        bool TerminalFocused => TerminalShown && terminals.Any(t => t.View.IsKeyboardFocusWithin);   // a terminal itself, not a header button

        // Ctrl+`: open the drawer (with a terminal), focus it if it's open elsewhere, hide it if you're typing in it.
        void ToggleTerminal()
        {
            if (TerminalFocused) { ShowTerminalDrawer(false); return; }
            CloseDrawer();
            Tabs.SelectedItem = ChatTab;
            if (terminals.Count == 0) AddTerminal(DefaultTerminalFolder(), select: true);
            ShowTerminalDrawer(true, focus: true);
        }

        // A new terminal tab in folder (null = the focused pane's), with the drawer open and focused.
        void OpenTerminal(string folder = null)
        {
            CloseDrawer();
            Tabs.SelectedItem = ChatTab;
            AddTerminal(Directory.Exists(folder ?? "") ? folder : DefaultTerminalFolder(), select: true);
            ShowTerminalDrawer(true, focus: true);
        }

        void ShowTerminalDrawer(bool show, bool focus = false)
        {
            if (show)
            {
                var h = Math.Max(120, TermCfg.Height);
                TermRow.MinHeight = 90;
                TermRow.Height = new GridLength(h);
                TermDrawer.Visibility = TermSplitter.Visibility = Visibility.Visible;
                if (focus) FocusActiveTerminal();
            }
            else
            {
                bool hadFocus = TerminalFocused;
                TermRow.MinHeight = 0;
                TermRow.Height = new GridLength(0);
                TermDrawer.Visibility = TermSplitter.Visibility = Visibility.Collapsed;
                if (hadFocus) ScaleTarget()?.Focus();
            }
            SaveTerminals();
        }

        void FocusActiveTerminal()
        {
            var view = activeTerm?.View;
            if (view == null) return;
            // after layout, so the freshly shown view can take focus
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { view.Focus(); Keyboard.Focus(view); });
        }

        TerminalSession AddTerminal(string folder, bool select, TerminalSession session = null)
        {
            session ??= new TerminalSession(folder, TermCfg.Shell, TermCfg.FontSize);
            session.View.Visibility = Visibility.Collapsed;
            SetLook(session.View);
            session.View.FontSizeChanged += size => SetTerminalFontSize(size, session);
            session.Changed += RenderTerminalTabs;
            terminals.Add(session);
            TermHost.Children.Add(session.View);
            if (select || activeTerm == null) SelectTerminal(session);
            session.Start();
            RenderTerminalTabs();
            SaveTerminals();
            return session;
        }

        void SelectTerminal(TerminalSession session)
        {
            activeTerm = session;
            foreach (var t in terminals) t.View.Visibility = t == session ? Visibility.Visible : Visibility.Collapsed;
            RenderTerminalTabs();
        }

        void CloseTerminal(TerminalSession session)
        {
            int i = terminals.IndexOf(session);
            if (i < 0) return;
            terminals.RemoveAt(i);
            TermHost.Children.Remove(session.View);
            session.Dispose();
            if (activeTerm == session)
            {
                activeTerm = null;
                if (terminals.Count > 0) SelectTerminal(terminals[Math.Min(i, terminals.Count - 1)]);
            }
            if (terminals.Count == 0) ShowTerminalDrawer(false);
            else if (TerminalShown) FocusActiveTerminal();
            RenderTerminalTabs();
            SaveTerminals();
        }

        // One font size for every terminal (Ctrl+wheel or Ctrl+plus/minus/0 in any of them).
        bool syncingTermFont;
        void SetTerminalFontSize(double size, TerminalSession from)
        {
            if (syncingTermFont) return;
            syncingTermFont = true;
            try { foreach (var t in terminals) if (t != from) t.View.FontSize = size; }
            finally { syncingTermFont = false; }
            TermCfg.FontSize = size;
            SaveTerminals();
        }

        // ---------------- font, line height and cursor (Settings → Appearance → Terminal) ----------------
        static readonly double[] LineHeights = { 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.75, 2.0 };
        List<string> termFontNames;   // the installed fixed-width fonts, once found
        bool termFontsLoading;

        void SetLook(TerminalView view) => view.SetLook(TermCfg.FontFamily, TermCfg.LineHeightValue, TermCfg.CursorValue, TermCfg.CursorBlink);

        // Open terminals change at once; new ones start with the same look (AddTerminal).
        void ApplyTerminalLook()
        {
            foreach (var t in terminals) SetLook(t.View);
            SaveTerminals();
        }

        void ChangeTerminalLook(Action<TerminalSettings> change)
        {
            if (appearanceSyncing || !appearanceHooked) return;
            change(TermCfg);
            ApplyTerminalLook();
        }

        void ApTermFont_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ApTermFont.SelectedItem is ComboBoxItem { Tag: string font }) ChangeTerminalLook(c => c.FontFamily = font == "" ? null : font);
        }

        void ApTermLine_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ApTermLine.SelectedItem is ComboBoxItem { Tag: double height }) ChangeTerminalLook(c => c.LineHeight = height);
        }

        void ApTermCursor_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string shape }) ChangeTerminalLook(c => c.Cursor = shape);
        }

        void ApTermBlink_Click(object sender, RoutedEventArgs e) => ChangeTerminalLook(c => c.CursorBlink = ApTermBlink.IsChecked == true);

        // Puts the saved choices in the controls. Called by RefreshAppearance, which holds appearanceSyncing.
        void SyncTerminalLook()
        {
            var cfg = TermCfg;
            ApTermLine.Items.Clear();
            foreach (var h in LineHeights.Append(cfg.LineHeightValue).Distinct().OrderBy(h => h))
                ApTermLine.Items.Add(new ComboBoxItem { Content = h == 1 ? "Normal" : h.ToString("0.##") + "×", Tag = h, IsSelected = h == cfg.LineHeightValue });
            (cfg.CursorValue switch { CursorShape.Underline => ApTermUnderline, CursorShape.Bar => ApTermBar, _ => ApTermBlock }).IsChecked = true;
            ApTermBlink.IsChecked = cfg.CursorBlink;
            FillTerminalFonts();
            if (termFontNames == null) LoadTerminalFonts();
        }

        void FillTerminalFonts()
        {
            var saved = string.IsNullOrWhiteSpace(TermCfg.FontFamily) ? "" : TermCfg.FontFamily.Trim();
            ApTermFont.Items.Clear();
            void Add(string label, string font) =>
                ApTermFont.Items.Add(new ComboBoxItem { Content = label, Tag = font, IsSelected = string.Equals(font, saved, StringComparison.OrdinalIgnoreCase) });
            Add($"Default ({TermFonts.Default.Family.Source})", "");
            foreach (var name in termFontNames ?? new()) Add(name, name);
            if (ApTermFont.SelectedItem == null) Add(termFontNames == null ? saved : saved + " (not available)", saved);
        }

        // Finding the fixed-width fonts opens every font file, so it runs in the background, once.
        async void LoadTerminalFonts()
        {
            if (termFontsLoading) return;
            termFontsLoading = true;
            try { termFontNames = await Task.Run(TermFonts.FixedWidthNames); }
            catch { termFontNames = new(); }
            bool was = appearanceSyncing;
            appearanceSyncing = true;
            try { FillTerminalFonts(); }
            finally { appearanceSyncing = was; }
        }

        void RenderTerminalTabs()
        {
            TermTabs.Children.Clear();
            var style = (Style)TermDrawer.FindResource("PaneTab");   // defined on the Chat tab's grid, above the drawer
            var faint = (Brush)FindResource("Faint");
            var seen = new Dictionary<string, int>();
            for (int i = 0; i < terminals.Count; i++)
            {
                var t = terminals[i];
                bool active = t == activeTerm;
                // two tabs with the same label become "pwsh · app" and "pwsh · app (2)"
                var text = TermLabel(t);
                seen[text] = seen.TryGetValue(text, out var n) ? n + 1 : 1;
                if (seen[text] > 1) text += $" ({seen[text]})";
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                if (t.Exited)
                    row.Children.Add(new TextBlock
                    {
                        Text = "",   // warning: the shell has exited
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 10,
                        Foreground = faint,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 1, 5, 0)
                    });
                var label = new TextBlock
                {
                    Text = text,
                    MaxWidth = 220,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (t.Exited) label.Foreground = faint;
                // like VS Code: the close button shows on the active tab and on the one under the pointer
                var close = new Button
                {
                    Style = (Style)FindResource("Quiet"),
                    Content = "",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 10,
                    Padding = new Thickness(3),
                    Margin = new Thickness(6, 0, -2, 0),
                    Foreground = faint,
                    ToolTip = "Close terminal",
                    Focusable = false,
                    Opacity = active ? 1 : 0
                };
                close.Click += (s, e) => { e.Handled = true; CloseTerminal(t); };
                row.Children.Add(label);
                row.Children.Add(close);
                // the active tab also gets a slim accent underline (VS Code, Windows Terminal)
                var underline = new Border
                {
                    Height = 2,
                    CornerRadius = new CornerRadius(1),
                    Background = active ? (Brush)FindResource("Accent") : Brushes.Transparent,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(2, 0, 2, -3),
                    IsHitTestVisible = false
                };
                var content = new Grid();
                content.Children.Add(row);
                content.Children.Add(underline);
                var tab = new RadioButton
                {
                    Style = style,
                    Content = content,
                    GroupName = "TermTabs",
                    IsChecked = active,
                    Padding = new Thickness(8, 2, 6, 2),
                    ToolTip = t.Folder + "\n" + t.ShellName + (t.Exited ? " · exited" : "")
                };
                tab.MouseEnter += (s, e) => close.Opacity = 1;
                tab.MouseLeave += (s, e) => close.Opacity = t == activeTerm ? 1 : 0;
                tab.Checked += (s, e) => { if (activeTerm != t) { SelectTerminal(t); FocusActiveTerminal(); } };
                tab.PreviewMouseUp += (s, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; CloseTerminal(t); } };
                tab.ContextMenu = TerminalMenu(t);
                TermTabs.Children.Add(tab);
            }
        }

        // "pwsh · agent-dashboard", or the title the shell set when it's more than its own path.
        static string TermLabel(TerminalSession t)
        {
            var leaf = Path.GetFileName(t.Folder.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(leaf)) leaf = t.Folder;
            var title = t.Buffer.Title?.Trim();
            bool titleIsPath = string.IsNullOrEmpty(title) || title.Contains(":\\") || title.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            return titleIsPath ? $"{ShortShell(t.ShellName)} · {leaf}" : title;
        }

        static string ShortShell(string name) => name switch
        {
            "PowerShell 7" => "pwsh",
            "Windows PowerShell" => "powershell",
            "Command Prompt" => "cmd",
            _ => name ?? "shell"
        };

        ContextMenu TerminalMenu(TerminalSession t)
        {
            var menu = new ContextMenu();
            MenuItem Item(string header, Action run, bool enabled = true)
            {
                var m = new MenuItem { Header = header, IsEnabled = enabled };
                m.Click += (s, e) => run();
                return m;
            }
            menu.Items.Add(Item("Restart", () => { t.Restart(); RenderTerminalTabs(); }));
            menu.Items.Add(Item("New terminal here", () => OpenTerminal(t.Folder)));
            menu.Items.Add(Item("Open folder", () => { try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { t.Folder } }); } catch { } }));
            menu.Items.Add(Item("Copy folder path", () => { try { Clipboard.SetText(t.Folder); } catch { } }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Close", () => CloseTerminal(t)));
            menu.Items.Add(Item("Close others", () => { foreach (var o in terminals.Where(o => o != t).ToList()) CloseTerminal(o); }, terminals.Count > 1));
            return menu;
        }

        void UpdateShellButton()
        {
            var shells = Shells.Available();
            var current = shells.FirstOrDefault(s => string.Equals(s.CommandLine, TermCfg.Shell, StringComparison.OrdinalIgnoreCase));
            if (current.CommandLine == null) current = Shells.Default();
            // name, then a small faint chevron like the composer's folder and model pickers
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = ShortShell(current.Name), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 8,
                Foreground = (Brush)FindResource("Faint"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 1, 0, 0)
            });
            TermShellBtn.Content = row;
        }

        void TermShell_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = TermShellBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var chosen = TermCfg.Shell ?? Shells.Default().CommandLine;
            foreach (var s in Shells.Available())
            {
                var shell = s;
                var item = new MenuItem
                {
                    Header = s.Name,
                    IsCheckable = true,
                    IsChecked = string.Equals(s.CommandLine, chosen, StringComparison.OrdinalIgnoreCase),
                    ToolTip = s.CommandLine
                };
                item.Click += (o, a) =>
                {
                    TermCfg.Shell = shell.CommandLine;
                    UpdateShellButton();
                    OpenTerminal(activeTerm?.Folder);
                };
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var note = new MenuItem { Header = "New terminals use the checked shell", IsEnabled = false };
            menu.Items.Add(note);
            menu.IsOpen = true;
        }

        void TermNew_Click(object sender, RoutedEventArgs e) => OpenTerminal(activeTerm?.Folder);
        void TermHide_Click(object sender, RoutedEventArgs e) => ShowTerminalDrawer(false);

        void TermSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            if (TermRow.ActualHeight > 0) TermCfg.Height = Math.Round(TermRow.ActualHeight);
            SaveTerminals();
        }

        void ReviewOpenTerminal_Click(object sender, RoutedEventArgs e)
        {
            var folder = ReviewTask?.WorkFolder;
            if (Directory.Exists(folder ?? "")) OpenTerminal(folder);
        }

        // Keys the window handles for the terminal before anything else: Ctrl+` and Ctrl+Shift+`.
        bool HandleTerminalKey(KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key != Key.Oem3) return false;
            var mods = Keyboard.Modifiers;
            if (mods == ModifierKeys.Control) { if (!e.IsRepeat) ToggleTerminal(); return true; }
            if (mods == (ModifierKeys.Control | ModifierKeys.Shift)) { if (!e.IsRepeat) OpenTerminal(activeTerm?.Folder); return true; }
            return false;
        }

        // The settings change at once; the file is written half a second after the last change (Ctrl+wheel font
        // steps, several tabs reopening), and on quit by SavePanes(force).
        DispatcherTimer termSaveTimer;
        bool loadingTerminals;
        void SaveTerminals()
        {
            if (App.Snapshot || loadingTerminals) return;
            var cfg = TermCfg;
            cfg.Open = TerminalShown && terminals.Count > 0;
            cfg.Folders = terminals.Select(t => t.Folder).ToList();
            if (termSaveTimer == null)
            {
                termSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                termSaveTimer.Tick += (s, e) => { termSaveTimer.Stop(); try { App.Config.Save(); } catch { } };
            }
            termSaveTimer.Stop();
            termSaveTimer.Start();
        }

        // What a restart or quit would end, one line per program: "node.exe · pwsh in my-app". Every tab, also with the drawer hidden.
        internal List<string> RunningInTerminals() => terminals.SelectMany(t => t.Running().Select(program =>
        {
            var leaf = Path.GetFileName(t.Folder.TrimEnd('\\', '/'));
            return $"{program} · {ShortShell(t.ShellName)} in {(string.IsNullOrEmpty(leaf) ? t.Folder : leaf)}";
        })).ToList();

        void DisposeTerminals()
        {
            foreach (var t in terminals) t.Dispose();
        }

        // Snapshot mode: a drawer with one terminal showing fixed coloured output (no shell runs).
        void ShowSnapshotTerminal()
        {
            const string esc = "\x1b";
            var text =
                $"{esc}[38;2;120;200;140mPS{esc}[0m {esc}[38;2;130;170;255mC:\\src\\demo-app{esc}[0m {esc}[2m(main){esc}[0m> git status --short\r\n" +
                $" {esc}[31mM{esc}[0m README.md\r\n {esc}[32mA{esc}[0m src/terminal.cs\r\n {esc}[33m??{esc}[0m notes.txt\r\n" +
                $"{esc}[38;2;120;200;140mPS{esc}[0m {esc}[38;2;130;170;255mC:\\src\\demo-app{esc}[0m {esc}[2m(main){esc}[0m> dotnet test\r\n" +
                $"  Determining projects to restore...\r\n  {esc}[1;32mPassed!{esc}[0m  - Failed: {esc}[1m0{esc}[0m, Passed: {esc}[1m128{esc}[0m, Skipped: 0 {esc}[2m(1.4 s){esc}[0m\r\n" +
                string.Concat(Enumerable.Range(0, 16).Select(i => $"{esc}[48;5;{i}m   ")) + $"{esc}[0m  " +
                string.Concat(Enumerable.Range(0, 24).Select(i => $"{esc}[48;5;{232 + i}m ")) + $"{esc}[0m\r\n" +
                $"{esc}[38;2;120;200;140mPS{esc}[0m {esc}[38;2;130;170;255mC:\\src\\demo-app{esc}[0m {esc}[2m(main){esc}[0m> ";
            var folder = Path.Combine(Path.GetTempPath(), "SkreetOs");
            Directory.CreateDirectory(folder);
            var demo = TerminalSession.Demo(folder, text);
            AddTerminal(folder, select: true, session: demo);
            AddTerminal(folder, select: false, session: TerminalSession.Demo(folder, "Microsoft Windows\r\nC:\\>"));
            ShowTerminalDrawer(true, focus: true);
        }
    }
}
