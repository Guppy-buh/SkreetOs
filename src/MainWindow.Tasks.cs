using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SkreetOs
{
    // Task queue, after Kairos IDE: tasks live in SkreetOs's database (Store.Tasks.cs). The rail on the left edge
    // shows today's focus; the Tasks page shows the whole board. "New task" (NewTaskSheet.xaml) files a task, and can
    // launch an agent on it now or at a set time. A launched agent is an ordinary chat pane linked to its task: its chat
    // id and live status phrase are kept on the task, and a finished turn moves the task to QA for you to check.
    public partial class MainWindow
    {
        List<TaskItem> openTasks = new(), closedTasks = new();
        DateTime tasksSyncedUtc;
        string railSig = "", boardSig = "";
        bool taskDragging;          // a card is being dragged: no redraws until it drops
        TaskItem renaming;          // a card whose title is being edited in place
        bool taskMenuOpen;          // a card's right-click menu is open: redrawing would close it
        bool pickingWaits;          // the same for its "Waits on" list. Its own flag: the menu it came from may say it closed only after the list opened
        readonly List<ScrollViewer> boardScrolls = new();
        const string TaskFormat = "skreetos-task";

        void InitTasks()
        {
            InitLaunches();
            TaskSheet.Submitted = SubmitFromSheet;
            // Pages that draw on demand: the board, and Review (MainWindow.Review.cs), as soon as you open them.
            Tabs.SelectionChanged += (s, e) =>
            {
                if (e.OriginalSource != Tabs) return;
                if (TasksTab.IsSelected) { boardSig = ""; RenderBoard(); RefreshCleaner(force: true); }
                if (ReviewTab.IsSelected) RefreshReview();
            };
            RefreshTasks();
        }

        // --snapshot only: a fresh database in %TEMP% with a few made-up tasks (never your own ~/.skreetos one).
        void SeedSnapshotTasks()
        {
            if (!App.Snapshot) return;
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SkreetOs", "snapshot-db");
            try
            {
                if (System.IO.Directory.Exists(dir))
                {
                    // git keeps some files read-only; clear that so the old demo can be deleted
                    foreach (var f in System.IO.Directory.EnumerateFiles(dir, "*", System.IO.SearchOption.AllDirectories)) System.IO.File.SetAttributes(f, System.IO.FileAttributes.Normal);
                    System.IO.Directory.Delete(dir, recursive: true);
                }
            }
            catch { }
            Git.WorktreeRoot = System.IO.Path.Combine(dir, "worktrees");
            WorktreeArchive.Root = System.IO.Path.Combine(dir, "archives");
            SkreetStore.Open(System.IO.Path.Combine(dir, "skreetos.db"));
            var folder = System.IO.Directory.Exists(App.Config.ChatFolder ?? "") ? App.Config.ChatFolder : AppContext.BaseDirectory;
            SkreetStore.Try(s =>
            {
                var project = s.ProjectFor(folder);
                var a = s.CreateTask(project, "Fix tab order on the settings page", "high", "Tab moves through settings top to bottom.");
                s.SetPrompt(a.Id, "The tab key jumps around on the settings page. Fix the order and add a test.");
                s.MoveTask(a.Id, TaskState.InProgress, false);
                var ag = s.AddAgent(a.Id, "claude", null, null, "acceptEdits", folder, "Fix tab order");
                s.UpdateAgent(ag, activity: "Reading the settings layout");
                var b = s.CreateTask(project, "Add Gemini model list to the menu", "medium");
                s.SetPinned(b.Id, true);
                var c = s.CreateTask(project, "Write release notes for 1.4", "low");
                s.AddSchedule(c.Id, DateTime.UtcNow.AddHours(3), "weekdays", "codex", null, null, "read-only");
                var d = s.CreateTask(project, "Crash when config.json is empty", "critical");
                s.MoveTask(d.Id, TaskState.InProgress, false);
                s.MoveTask(d.Id, TaskState.Qa, false);
                var e = s.CreateTask(project, "Rename the Overview chart metric", "medium");
                s.MoveTask(e.Id, TaskState.Resolved, false);

                // A throwaway repository with a task worktree, so the Review page has a diff to show.
                if (!Git.Available) return;
                var repo = System.IO.Path.Combine(dir, "demo-repo");
                System.IO.Directory.CreateDirectory(repo);
                Git.Run(repo, "init", "-q", "-b", "main");
                System.IO.File.WriteAllText(System.IO.Path.Combine(repo, "Settings.cs"), "class Settings\n{\n    int tab = 0;\n    void Next() => tab++;\n}\n");
                Git.Run(repo, "add", "-A");
                Git.Run(repo, "-c", "user.name=SkreetOs", "-c", "user.email=snapshot@localhost", "commit", "-q", "-m", "Start");
                var rp = s.ProjectFor(repo);
                var w = s.CreateTask(rp, "Tab order follows the layout", "high");
                s.MoveTask(w.Id, TaskState.InProgress, false);
                s.MoveTask(w.Id, TaskState.Qa, false);
                var wt = Git.CreateWorktree(repo, w.Key);
                s.SetWorktree(w.Id, wt.Path, wt.Branch, wt.BaseBranch, wt.BaseCommit);
                System.IO.File.WriteAllText(System.IO.Path.Combine(wt.Path, "Settings.cs"), "class Settings\n{\n    int tab = 0;\n    readonly string[] order = { \"name\", \"email\", \"save\" };\n    void Next() => tab = (tab + 1) % order.Length;\n}\n");
                System.IO.File.WriteAllText(System.IO.Path.Combine(wt.Path, "SettingsTests.cs"), "class SettingsTests\n{\n    void TabWraps() { }\n}\n");
            });
        }

        // ---------------- loading ----------------
        // Reads the queue from the database: every refresh tick, and right after anything changes it.
        void RefreshTasks()
        {
            if (SkreetStore.Shared == null) { openTasks = new(); closedTasks = new(); }
            else SkreetStore.Try(s => { openTasks = s.ListTasks(false); closedTasks = s.ListTasks(true); });
            tasksSyncedUtc = DateTime.UtcNow;
            TickTasks();
            RefreshCleaner();   // MainWindow.TaskCare.cs
        }

        // Every second (status bar clock): the "synced" age, live agent lines and the status bar count.
        void TickTasks()
        {
            var age = (int)(DateTime.UtcNow - tasksSyncedUtc).TotalSeconds;
            RailSynced.Text = SkreetStore.Shared == null ? "History database unavailable"
                            : age < 2 ? "Live · synced just now" : $"Live · synced {age}s ago";
            int agents = openTasks.Sum(t => t.Agents.Count(a => LivePane(a) is ChatPane p && p.Busy));
            RailScope.Text = $"All projects · {Plural(openTasks.Count, "open task")}" + (agents > 0 ? $" · {agents} working" : "");
            RailFocusTab.Content = $"Focus  {openTasks.Count}";
            RailDoneTab.Content = $"Completed  {closedTasks.Count}";
            TasksSeg.Visibility = openTasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TasksSegText.Text = Plural(openTasks.Count, "open task");
            launches?.Prune(TimeSpan.FromMinutes(3), DateTime.UtcNow);
            RenderNotices();   // Undo and restore offers (MainWindow.TaskCare.cs)
            if (taskDragging || renaming != null || taskMenuOpen || pickingWaits) return;
            RenderRail();   // kept current while hidden, so it is ready when it slides out
            if (TasksTab.IsSelected) RenderBoard();
        }

        static string Plural(int n, string what) => n == 1 ? "1 " + what : $"{n} {what}s";

        // The open pane running one of a task's agents, if any.
        ChatPane LivePane(AgentItem a) => panes.FirstOrDefault(p => p.TaskAgentId == a.Id);

        // What an agent is doing, for its line on a card, and the tone of its dot.
        (string Text, AgentTone? Tone) AgentLine(AgentItem a)
        {
            var name = SkreetOs.Providers.Get(a.Provider)?.Speaker ?? a.Provider;
            var pane = LivePane(a);
            if (pane == null) return ($"{name} · {a.Activity ?? "not open"}", null);
            if (pane.Busy) return ($"{name} · {pane.RunDetail ?? pane.StatusPhrase ?? pane.Chat.Activity ?? "Working"}", pane.Tone);
            return ($"{name} · {pane.State}" + (pane.StatusPhrase != null ? " · " + pane.StatusPhrase : ""), pane.Tone);
        }

        string CardSig(TaskItem t) =>
            $"{t.Id}/{t.Status}/{t.Priority}/{t.Pinned}/{t.OrderKey}/{t.Title}/{t.Branch}/{t.NextSchedule?.FireUtc.Ticks}/{t.NextSchedule?.Repeat}/" +
            string.Join(",", t.WaitsOn.Select(d => d.Key + ":" + d.Status)) + "/" +
            string.Join(",", t.Agents.Select(a => AgentLine(a) is var l ? $"{a.Id}:{l.Text}:{l.Tone}" : ""));

        // ---------------- rail ----------------
        void RailTab_Checked(object sender, RoutedEventArgs e) { railSig = ""; if (RailList != null) RenderRail(); }
        void NewTask_Click(object sender, RoutedEventArgs e) => OpenNewTask();
        void NavTasks_Click(object sender, RoutedEventArgs e) { CloseDrawer(); Tabs.SelectedItem = TasksTab; boardSig = ""; RenderBoard(); }

        void OpenNewTask(TaskItem task = null, string prompt = null)
        {
            if (Palette.IsOpen) Palette.Close();
            CloseDrawer();
            TaskSheet.Open(task, prompt);
        }

        void RenderRail()
        {
            bool done = RailDoneTab.IsChecked == true;
            var list = done ? closedTasks : openTasks;
            var jobs = launches?.Jobs ?? new List<LaunchJob>();
            var sig = (done ? "done|" : "focus|") + MinuteBucket + "|" + string.Join(";", jobs.Select(LaunchSig)) + "|" + string.Join(";", list.Select(CardSig));
            if (sig == railSig) return;
            railSig = sig;
            RailList.Children.Clear();
            foreach (var j in jobs) RailList.Children.Add(LaunchRow(j));
            foreach (var t in list) RailList.Children.Add(TaskCard(t, reorder: !done));
            if (list.Count == 0 && jobs.Count == 0)
                RailList.Children.Add(new TextBlock
                {
                    Text = done ? "Resolved and cancelled tasks show up here." : "No open tasks. Press + to file one, or Ctrl+Shift+N.",
                    Foreground = Res("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 6, 4, 0)
                });
        }

        // ---------------- board ----------------
        static readonly (TaskState State, string Name)[] BoardColumns =
            { (TaskState.Backlog, "Backlog"), (TaskState.InProgress, "In progress"), (TaskState.Qa, "QA"), (TaskState.Resolved, "Resolved") };

        void RenderBoard()
        {
            var resolved = closedTasks.Where(t => t.Status == TaskState.Resolved).Take(50).ToList();
            var sig = MinuteBucket + "|" + string.Join(";", openTasks.Concat(resolved).Select(CardSig));
            if (sig == boardSig) return;
            boardSig = sig;
            int working = openTasks.Sum(t => t.Agents.Count(a => LivePane(a) is ChatPane p && p.Busy));
            BoardScope.Text = $"{Plural(openTasks.Count, "open task")} · {working} agent{(working == 1 ? "" : "s")} working · {resolved.Count} resolved" +
                              " · drag a card to another column to move it";
            // Rebuilt columns keep where you'd scrolled to.
            var offsets = boardScrolls.Select(v => v.VerticalOffset).ToArray();
            boardScrolls.Clear();
            Board.Children.Clear();
            for (int i = 0; i < BoardColumns.Length; i++)
            {
                var (state, name) = BoardColumns[i];
                var cards = state == TaskState.Resolved ? resolved : openTasks.Where(t => t.Status == state).ToList();
                var stack = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
                foreach (var t in cards) stack.Children.Add(TaskCard(t, reorder: state != TaskState.Resolved));
                var head = new DockPanel { Margin = new Thickness(12, 10, 12, 8) };
                var count = new TextBlock { Text = cards.Count.ToString(CultureInfo.InvariantCulture), Foreground = Res("Faint"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(count, Dock.Right);
                head.Children.Add(count);
                head.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = StatusBrush(state) });
                var body = new DockPanel();
                DockPanel.SetDock(head, Dock.Top);
                body.Children.Add(head);
                var scroll = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
                if (i < offsets.Length && offsets[i] > 0) { var keep = offsets[i]; scroll.Loaded += (s, e) => scroll.ScrollToVerticalOffset(keep); }
                boardScrolls.Add(scroll);
                body.Children.Add(scroll);
                var column = new Border
                {
                    Background = Res("Sunken"), BorderBrush = Res("SurfaceLine"), BorderThickness = new Thickness(1),
                    Margin = new Thickness(i == 0 ? 0 : 5, 0, i == BoardColumns.Length - 1 ? 0 : 5, 0),
                    Child = body, AllowDrop = true
                };
                column.SetResourceReference(Border.CornerRadiusProperty, "RadiusCard");   // follows Appearance → Corner roundness
                var target = state;
                column.DragOver += (s, e) => { e.Effects = e.Data.GetDataPresent(TaskFormat) ? DragDropEffects.Move : DragDropEffects.None; e.Handled = true; };
                column.Drop += (s, e) =>
                {
                    if (e.Data.GetData(TaskFormat) is long id) { e.Handled = true; MoveTaskTo(id, target); }
                };
                Grid.SetColumn(column, i);
                Board.Children.Add(column);
            }
        }

        Brush StatusBrush(TaskState s) => s switch
        {
            TaskState.InProgress => Tones.Brush(AgentTone.Working),
            TaskState.Qa => Tones.Brush(AgentTone.Review),
            TaskState.Resolved => Res("Good"),
            TaskState.Cancelled => Res("Faint"),
            _ => Res("Muted")
        };

        static string StatusName(TaskState s) => TaskRules.StatusName(s);

        // ---------------- cards ----------------
        Border TaskCard(TaskItem t, bool reorder)
        {
            var mono = new FontFamily("Cascadia Mono, Consolas");
            var icons = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            var stack = new StackPanel();

            // key · pin · priority, status on the right
            var top = new DockPanel();
            var status = new TextBlock { Text = StatusName(t.Status), FontSize = 11, Foreground = StatusBrush(t.Status), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(status, Dock.Right);
            top.Children.Add(status);
            // clipped, so a narrow board column never draws the priority pill under the status
            var left = new StackPanel { Orientation = Orientation.Horizontal, ClipToBounds = true };
            left.Children.Add(new TextBlock { Text = t.Key, FontFamily = mono, FontSize = 11, Foreground = Res("Faint"), VerticalAlignment = VerticalAlignment.Center });
            if (t.Pinned) left.Children.Add(new TextBlock { Text = "", FontFamily = icons, FontSize = 10, Foreground = Res("Accent"), Margin = new Thickness(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Pinned" });
            left.Children.Add(PriorityPill(t.Priority));
            top.Children.Add(left);
            stack.Children.Add(top);

            var title = new TextBlock
            {
                Text = t.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Res("Text"),
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 38, Margin = new Thickness(0, 4, 0, 0)
            };
            stack.Children.Add(title);

            foreach (var a in t.Agents.OrderByDescending(a => LivePane(a) != null).ThenByDescending(a => a.UpdatedUtc).Take(3))
            {
                var (text, tone) = AgentLine(a);
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                row.Children.Add(new TextBlock
                {
                    Text = "●", FontSize = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                    Foreground = tone is AgentTone at ? Tones.Brush(at) : Res("Faint")
                });
                row.Children.Add(new TextBlock { Text = text, FontSize = 11, Foreground = Res("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
                stack.Children.Add(row);
            }
            if (t.Agents.Count > 3)
                stack.Children.Add(new TextBlock { Text = $"+{t.Agents.Count - 3} more agents", FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(14, 2, 0, 0) });
            if (t.Branch != null)
                stack.Children.Add(new TextBlock
                {
                    Text = "\u2387 " + t.Branch, FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(0, 4, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = "Works in its own git worktree: " + t.Worktree
                });
            if (TaskDependencies.Line(t) is RemoteWaits waits)
                stack.Children.Add(new TextBlock
                {
                    Text = waits.Text, FontSize = 11, Foreground = Res(waits.Attention ? "Warning" : "Muted"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
                    ToolTip = string.Join("\n", TaskDependencies.Open(t).Select(d => $"{d.Key} · {d.Title} ({StatusName(d.Status)})")) +
                              (waits.Attention ? "\nA cancelled task won't be resolved. Take it off the list (right-click, Waits on…) or start this one anyway." : "")
                });
            if (t.NextSchedule is ScheduleItem next)
                stack.Children.Add(new TextBlock
                {
                    Text = "⏱ " + ScheduleText(next), FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(0, 4, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

            var card = new Border
            {
                Background = Res("Card"), BorderBrush = Res("SurfaceLine"), BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 6),
                Child = stack, Cursor = Cursors.Hand, AllowDrop = true, Tag = t,
                ToolTip = TaskTip(t), ContextMenu = new ContextMenu()
            };
            card.SetResourceReference(Border.CornerRadiusProperty, "Radius");
            ToolTipService.SetInitialShowDelay(card, 600);
            card.MouseEnter += (s, e) => card.BorderBrush = Res("LineStrong");
            card.MouseLeave += (s, e) => card.BorderBrush = Res("SurfaceLine");
            card.ContextMenuOpening += (s, e) => { taskMenuOpen = true; FillTaskMenu(card.ContextMenu, t, title, card); };
            card.ContextMenu.Closed += (s, e) => taskMenuOpen = false;

            // click: go to the agent; drag: reorder (or move to another board column)
            Point? down = null;
            card.PreviewMouseLeftButtonDown += (s, e) => { if (renaming == null) down = e.GetPosition(card); };
            card.MouseLeftButtonUp += (s, e) =>
            {
                if (down == null) return;
                down = null;
                OpenTaskAgent(t);
            };
            card.MouseMove += (s, e) =>
            {
                if (down is not Point p0 || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(card) - p0;
                if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                down = null;
                taskDragging = true;
                card.Opacity = 0.5;
                try { DragDrop.DoDragDrop(card, new DataObject(TaskFormat, t.Id), DragDropEffects.Move); }
                finally { taskDragging = false; card.Opacity = 1; railSig = boardSig = ""; RefreshTasks(); }
            };
            card.DragOver += (s, e) =>
            {
                bool ok = e.Data.GetData(TaskFormat) is long id && id != t.Id;
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                card.BorderBrush = ok ? Res("Accent") : Res("SurfaceLine");
                e.Handled = true;
            };
            card.DragLeave += (s, e) => card.BorderBrush = Res("SurfaceLine");
            card.Drop += (s, e) =>
            {
                card.BorderBrush = Res("SurfaceLine");
                if (e.Data.GetData(TaskFormat) is not long id || id == t.Id) return;
                e.Handled = true;
                DropBefore(id, t, reorder);
            };
            return card;
        }

        FrameworkElement PriorityPill(string priority)
        {
            var (fg, bg) = priority switch
            {
                "critical" => (Res("Danger"), Res("DangerSoft")),
                "high" => (Res("Warning"), Res("WarningSoft")),
                "low" => (Res("Faint"), Res("Sunken")),
                _ => (Res("Muted"), Res("Hover"))
            };
            return new Border
            {
                Background = bg, CornerRadius = (CornerRadius)FindResource("RadiusPill"), Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(priority ?? "medium"), FontSize = 10, Foreground = fg }
            };
        }

        static string TaskTip(TaskItem t)
        {
            var lines = new List<string> { $"{t.Key} · {t.Title}", t.ProjectFolder };
            if (!string.IsNullOrWhiteSpace(t.Summary)) lines.Add(t.Summary);
            if (!string.IsNullOrWhiteSpace(t.Prompt)) lines.Add("Prompt: " + Util.Clip(t.Prompt, 300));
            lines.Add("Click to go to its agent · right-click for more");
            return string.Join("\n", lines);
        }

        static string ScheduleText(ScheduleItem s)
        {
            var local = s.FireUtc.ToLocalTime();
            var when = local.Date == DateTime.Today ? local.ToString("t", CultureInfo.CurrentCulture)
                     : local.Date == DateTime.Today.AddDays(1) ? "tomorrow " + local.ToString("t", CultureInfo.CurrentCulture)
                     : local.ToString("ddd d MMM, t", CultureInfo.CurrentCulture);
            var who = SkreetOs.Providers.Get(s.Provider)?.Speaker ?? s.Provider;
            return $"{who} starts {when}" + (s.Repeat != "none" ? " · repeats " + s.Repeat : "");
        }

        // ---------------- card actions ----------------
        // Goes to the task's agent: its open pane, else its last chat in a new pane, else offers to start one.
        void OpenTaskAgent(TaskItem t)
        {
            var live = t.Agents.Select(LivePane).Where(p => p != null).OrderByDescending(p => p.Busy).FirstOrDefault();
            if (live != null) { CloseDrawer(); Tabs.SelectedItem = ChatTab; ShowPane(live); return; }
            var resumable = t.Agents.Where(a => a.SessionId != null).OrderByDescending(a => a.UpdatedUtc).FirstOrDefault();
            if (resumable != null && OpenAgentChat(t, resumable)) return;
            if (!t.IsClosed) OpenNewTask(t);
        }

        // Reopens an agent's chat in a new pane, still linked to its task.
        bool OpenAgentChat(TaskItem t, AgentItem a)
        {
            var session = last?.Sessions?.FirstOrDefault(s => s.Id == a.SessionId && s.Source == a.Provider);
            if (session == null) return false;
            var pane = AddPane(session);
            if (pane == null) return true;   // AddPane said why
            pane.TaskId = t.Id; pane.TaskAgentId = a.Id;
            pane.ApplyState(new PaneState { Tool = a.Provider, Name = t.Key, TaskId = t.Id, AgentId = a.Id, AgentName = pane.Chat.AgentName, Permission = a.Permission, Model = a.Model, Effort = a.Effort, Folder = a.Folder });
            CloseDrawer();
            Tabs.SelectedItem = ChatTab;
            SavePanes(force: true);
            return true;
        }

        void FillTaskMenu(ContextMenu menu, TaskItem t, TextBlock title, Border card)
        {
            menu.Items.Clear();
            MenuItem Item(string header, Action run, bool enabled = true, bool check = false)
            {
                var m = new MenuItem { Header = header, IsEnabled = enabled, IsChecked = check };
                m.Click += (s, e) => run();
                return m;
            }

            foreach (var a in t.Agents)
            {
                var pane = LivePane(a);
                var who = SkreetOs.Providers.Get(a.Provider)?.Speaker ?? a.Provider;
                if (pane != null) menu.Items.Add(Item($"Go to {who} · {pane.PaneName}", () => { Tabs.SelectedItem = ChatTab; ShowPane(pane); }));
                else if (a.SessionId != null) menu.Items.Add(Item($"Open {who} chat" + (a.Activity != null ? " · " + Util.OneLine(a.Activity, 40) : ""),
                    () => { if (!OpenAgentChat(t, a)) AddAlert(null, "error", $"{t.Key}: that chat isn't in your history any more."); }));
            }
            menu.Items.Add(Item(t.IsClosed ? "Reopen and start an agent…" : "Start an agent…", () => OpenNewTask(t)));
            if (menu.Items.Count > 1) menu.Items.Insert(menu.Items.Count - 1, new Separator());
            menu.Items.Add(new Separator());

            var move = new MenuItem { Header = "Move to" };
            foreach (var s in new[] { TaskState.Backlog, TaskState.InProgress, TaskState.Qa, TaskState.Resolved, TaskState.Cancelled })
            {
                var to = s;
                move.Items.Add(Item(StatusName(s), () => MoveTaskTo(t.Id, to), Domain.CanMove(t.Status, s, byUser: true), t.Status == s));
            }
            menu.Items.Add(move);
            if (!t.IsClosed)
            {
                var prio = new MenuItem { Header = "Priority" };
                foreach (var p in Domain.Priorities)
                {
                    var pick = p;
                    prio.Items.Add(Item(CultureInfo.InvariantCulture.TextInfo.ToTitleCase(p), () => TaskAction(s => s.SetPriority(t.Id, pick)), true, t.Priority == p));
                }
                menu.Items.Add(prio);
                menu.Items.Add(Item("Waits on…", () => PickDependencies(t, card)));
                menu.Items.Add(Item(t.Pinned ? "Unpin" : "Pin to the top", () => TaskAction(s => s.SetPinned(t.Id, !t.Pinned))));
            }
            if (t.Worktree != null) menu.Items.Add(Item("Review changes…", () => OpenReview(t)));
            if ((t.Worktree == null || TaskWorktrees.IsMissing(t)) && !t.IsClosed && WorktreeArchive.Find(t.Key, t.ProjectFolder) is WorktreeArchive.Summary archive)
                menu.Items.Add(Item($"Restore archived worktree ({archive.Contents})", () => RestoreFromNotice(ShowRestoreOffer(t, archive))));
            if (TaskWorktrees.IsMissing(t)) menu.Items.Add(Item("Use the project folder instead of its missing worktree", () => ChooseProjectFolder(t)));
            if (Directory.Exists(t.WorkFolder ?? ""))   // a terminal under the chat panes (MainWindow.Terminals.cs)
                menu.Items.Add(Item(t.Worktree != null ? "Open terminal in worktree" : "Open terminal in folder", () => OpenTerminal(t.WorkFolder)));
            menu.Items.Add(Item("Rename…", () => BeginRenameTask(t, title, card)));
            if (t.NextSchedule != null) menu.Items.Add(Item("Cancel scheduled starts", () => TaskAction(s => s.CancelSchedules(t.Id))));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Copy key " + t.Key, () => { try { Clipboard.SetText(t.Key); } catch { } }));
            menu.Items.Add(Item("Copy prompt", () => { try { Clipboard.SetText(t.Prompt ?? t.Title); } catch { } }, !string.IsNullOrEmpty(t.Prompt)));
        }

        // The list of tasks this one waits on, under its card. Each tick is saved at once.
        void PickDependencies(TaskItem t, Border card) => Dispatcher.BeginInvoke(new Action(() =>   // once the menu has closed
        {
            if (SkreetStore.Shared is not SkreetStore store) return;
            List<WaitsOnPicker.Choice> choices;
            try
            {
                if (store.GetTask(t.Id) is not TaskItem now) return;
                choices = WaitsOnPicker.Choices(store, now.ProjectFolder, now.Id, now.WaitsOn.Select(d => d.Id));
            }
            catch (InvalidOperationException ex) { AddAlert(null, "error", "SkreetOs couldn't read its tasks: " + ex.Message); return; }
            pickingWaits = true;   // a redraw would take the card away from under it
            WaitsOnPicker.Open(card, choices,
                (id, on) =>
                {
                    try
                    {
                        // What it is now, not when the list opened: the orchestrator may have changed it meanwhile.
                        var list = store.GetTask(t.Id)?.WaitsOn.Select(d => d.Id).ToHashSet() ?? new();
                        if (on) list.Add(id); else list.Remove(id);
                        return store.SetDependencies(t.Id, list);
                    }
                    catch (Exception ex) { return "Couldn't save that: " + ex.Message; }
                },
                () => { pickingWaits = false; RefreshTasks(); });
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        void TaskAction(Action<SkreetStore> change)
        {
            SkreetStore.Try(change);
            RefreshTasks();
        }

        void MoveTaskTo(long id, TaskState to)
        {
            var before = openTasks.Concat(closedTasks).FirstOrDefault(x => x.Id == id);
            bool moved = MoveTaskWithCare(id, to, byUser: true);   // MainWindow.TaskCare.cs
            if (!moved) AddAlert(null, "info", before != null ? Domain.CantMove(before.Key, before.Status, to, byUser: true) : $"That task can't move to {StatusName(to)}.");
            RefreshTasks();
        }

        // A dropped card takes the target's place: its pin and priority (focus order groups by them), and an order key
        // just before it within that group. On the board it also takes the target's column.
        void DropBefore(long id, TaskItem target, bool reorder)
        {
            var dragged = openTasks.Concat(closedTasks).FirstOrDefault(x => x.Id == id);
            if (dragged == null) return;
            if (dragged.Status != target.Status && TasksTab.IsSelected)
            {
                bool moved = MoveTaskWithCare(id, target.Status, byUser: true);
                if (!moved) { AddAlert(null, "info", Domain.CantMove(dragged.Key, dragged.Status, target.Status, byUser: true)); RefreshTasks(); return; }
            }
            if (reorder && !target.IsClosed)
            {
                var group = openTasks.Where(x => x.Id != id && x.Pinned == target.Pinned && x.Priority == target.Priority)
                                     .OrderBy(x => x.OrderKey, StringComparer.Ordinal).ToList();
                var at = group.FindIndex(x => x.Id == target.Id);
                var before = at > 0 ? group[at - 1].OrderKey : null;
                SkreetStore.Try(s =>
                {
                    if (dragged.Pinned != target.Pinned) s.SetPinned(id, target.Pinned);
                    if (dragged.Priority != target.Priority) s.SetPriority(id, target.Priority);
                    s.Reorder(id, before, target.OrderKey);
                });
            }
            RefreshTasks();
        }

        // Edits a card's title in place: Enter saves, Esc or clicking away cancels.
        void BeginRenameTask(TaskItem t, TextBlock title, Border card)
        {
            if (title.Parent is not StackPanel host) return;
            renaming = t;
            var box = new TextBox { Text = t.Title, FontSize = 13, Margin = new Thickness(0, 4, 0, 0) };
            int at = host.Children.IndexOf(title);
            host.Children.RemoveAt(at);
            host.Children.Insert(at, box);
            bool done = false;
            void Finish(bool save)
            {
                if (done) return;
                done = true;
                renaming = null;
                var text = Util.OneLine(box.Text ?? "", 160).Trim();
                if (save && text.Length > 0 && text != t.Title) TaskAction(s => s.Rename(t.Id, text));
                else { railSig = boardSig = ""; TickTasks(); }
            }
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Finish(true); }
                else if (e.Key == Key.Escape) { e.Handled = true; Finish(false); }
            };
            box.LostKeyboardFocus += (s, e) => Finish(false);
            box.Unloaded += (s, e) => Finish(false);
            // Once the menu has closed and handed focus back; if the box can't take it, the edit is dropped,
            // so the queue never stays frozen waiting for it.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (box.Focus()) box.SelectAll(); else Finish(false);
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        // ---------------- new tasks and agents ----------------
        // The sheet closes as soon as it submits: filing the task, making its worktree and starting its agent happen in
        // the launch queue (TaskLaunchQueue.cs), one submission at a time, with a row in the task rail for each.
        TaskLaunchQueue launches;

        void InitLaunches()
        {
            launches = new TaskLaunchQueue(new LaunchSteps { File = FileLaunch, NeedsWorktree = NeedsWorktree, MakeWorktree = MakeLaunchWorktree, Launch = StartLaunchAgent });
            launches.Changed += () => Dispatcher.BeginInvoke(new Action(TickTasks));
            // The sheet's draft is held until its launch succeeds; a failed one goes back into the sheet.
            launches.Succeeded += j => Dispatcher.BeginInvoke(new Action(() => TaskSheet.Drafts.Succeeded(j.Id)));
            launches.Failed += j => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (j.Draft != null) TaskSheet.Drafts.Failed(j.Id, j.TaskId);
                AddAlert(null, "error", $"{j.Label}: {(j.Error ?? "failed").TrimEnd('.')}. {(j.Waiting ? "Start it anyway" : "Retry it")} from the task rail; what you wrote is kept.");
            }));
        }

        // From the sheet: saves its choices as the next defaults and queues the launch. False keeps the sheet open.
        bool SubmitFromSheet(NewTaskRequest r, NewTaskDraft draft)
        {
            if (SkreetStore.Shared == null) { TaskSheet.ShowProblem("SkreetOs's history database couldn't be opened, so tasks can't be saved."); return false; }
            RememberTaskChoices(r);
            var job = launches.Enqueue(r, draft);
            TaskSheet.Drafts.Submitted(job.Id, draft);
            return true;
        }

        // For the orchestrator: queues the request like the sheet does and waits for it. Done once it has launched, else its Error says why.
        async System.Threading.Tasks.Task<LaunchJob> SubmitTask(NewTaskRequest r)
        {
            LaunchStore();
            RememberTaskChoices(r);
            var job = launches.Enqueue(r);
            await job.Completion;
            return job;
        }

        void RememberTaskChoices(NewTaskRequest r)
        {
            var cfg = App.Config.Tasks;
            if (r.Launch && SkreetOs.Providers.IsChat(r.Provider))
            {
                cfg.Provider = r.Provider;
                var prefs = cfg.For(r.Provider);
                prefs.Model = r.Model; prefs.Effort = r.Effort; prefs.Permission = r.Permission;
            }
            if (r.TaskId == null) cfg.Folder = r.Folder;
            try { App.Config.Save(); } catch { }
        }

        static SkreetStore LaunchStore() =>
            SkreetStore.Shared ?? throw new InvalidOperationException("SkreetOs's history database couldn't be opened, so tasks can't be saved.");

        // Step 1: files the task (or picks up the existing one), and its prompt. On a retry it carries on
        // from the task it already filed, so nothing is filed twice.
        async System.Threading.Tasks.Task FileLaunch(LaunchJob job)
        {
            var r = job.Request;
            var store = LaunchStore();
            if (r.Launch && (job.TaskId ?? r.TaskId) is long target && WorktreeBusy(target) is string wait) throw new InvalidOperationException(wait);   // MainWindow.TaskCare.cs
            // Its worktree is gone: nothing starts, now or later, unless this restores it or you chose the project folder.
            if (r.UseProjectFolder && r.TaskId is long chosen) TaskWorktrees.UseProjectFolder(store, chosen);
            if (r.Launch && r.RestoreArchive == null && (job.TaskId ?? r.TaskId) is long old && TaskWorktrees.Problem(store.GetTask(old)) is string gone) throw new WorktreeMissingException(gone);
            // A worktree needs a git repository with a commit; check before filing anything.
            if (job.MakesWorktree && job.Repo == null)
            {
                var (found, problem) = await System.Threading.Tasks.Task.Run(() => TaskWorktrees.Look(r.Folder));
                job.Repo = found ?? throw new InvalidOperationException(problem + (job.Draft != null ? " Edit it and untick the worktree box." : ""));
            }

            TaskItem task;
            try
            {
                long id;
                if (job.TaskId is long filed) id = filed;
                else if (r.TaskId is long existing) { id = existing; job.TaskId = id; }
                else
                {
                    var project = store.ProjectFor(r.Folder);
                    // Until a helper model names it, the task is titled after its prompt.
                    var placeholder = r.Title ?? Util.OneLine(r.Prompt, 70);
                    // With what to do, or not at all. From here on it's there, whatever goes wrong next.
                    (id, var key) = store.Db.InTransaction(() => { var made = store.CreateTask(project, placeholder, r.Priority ?? "medium"); store.SetPrompt(made.Item1, r.Prompt);
                        if (r.WaitsOn is { Count: > 0 } on && store.SetDependencies(made.Item1, on) is string no) throw new InvalidOperationException(no);
                        return made; });
                    (job.TaskId, job.TaskKey) = (id, key);
                    if (r.Title == null || r.Priority == null) NameTaskLater(id, r.Prompt, r.Title == null ? placeholder : null, keepPriority: r.Priority != null);
                }
                store.SetPrompt(id, r.Prompt);   // the task keeps the latest prompt you gave it
                task = store.GetTask(id);
                if (task != null)
                {
                    job.TaskKey = task.Key;
                    // Starting an agent on a closed task reopens it (only you can); a schedule on a closed task would never fire.
                    if (r.Launch && task.IsClosed)
                    {
                        store.MoveTask(id, r.StartUtc == null ? TaskState.InProgress : TaskState.Backlog, byUser: true);
                        task = store.GetTask(id) ?? task;
                        if (job.Draft == null) OfferRestore(id);   // the New task sheet asks in the sheet itself
                    }
                }
            }
            catch (Exception ex) { throw new InvalidOperationException("Couldn't save the task: " + ex.Message, ex); }
            finally { RefreshTasks(); }
            if (task == null) { job.TaskId = null; throw new InvalidOperationException("That task isn't in the database any more."); }
        }

        bool NeedsWorktree(LaunchJob job) =>
            (job.MakesWorktree || job.Request.RestoreArchive != null) && job.TaskId is long id && SkreetStore.Shared?.GetTask(id) is TaskItem t
            && (t.Worktree == null || job.Request.RestoreArchive != null && TaskWorktrees.IsMissing(t));

        // Step 2: the task's worktree, off the UI thread. A worktree made on an earlier try is reused, so a retry
        // after a database hiccup doesn't leave a second one behind.
        async System.Threading.Tasks.Task MakeLaunchWorktree(LaunchJob job)
        {
            var store = LaunchStore();
            var id = job.TaskId ?? throw new InvalidOperationException("The task wasn't filed.");
            if (job.Request.RestoreArchive is string archive)
            {
                await RestoreForLaunch(store, store.GetTask(id) ?? throw new InvalidOperationException("That task isn't in the database any more."), archive);
                return;
            }
            var folder = job.Request.Folder;
            var repo = job.Repo ??= await System.Threading.Tasks.Task.Run(() => Git.RepoRoot(folder)) ?? throw new InvalidOperationException("That folder isn't in a git repository, so it can't have a worktree.");
            var key = job.TaskKey;
            if (job.Worktree == null || !System.IO.Directory.Exists(job.Worktree.Value.Path))
            {
                try { job.Worktree = await System.Threading.Tasks.Task.Run(() => Git.CreateWorktree(repo, key)); }
                catch (Exception ex) { throw new InvalidOperationException("Couldn't make its worktree: " + ex.Message, ex); }
            }
            var wt = job.Worktree.Value;
            store.SetWorktree(id, wt.Path, wt.Branch, wt.BaseBranch, wt.BaseCommit);
            RefreshTasks();
        }

        // Step 3: opens the agent's pane now, or files its schedule. Not before its worktree is ready: if that failed, the schedule
        // would start the agent in your own checkout.
        System.Threading.Tasks.Task StartLaunchAgent(LaunchJob job)
        {
            var r = job.Request;
            if (!r.Launch) return System.Threading.Tasks.Task.CompletedTask;
            var task = (job.TaskId is long id ? LaunchStore().GetTask(id) : null) ?? throw new InvalidOperationException("That task isn't in the database any more.");
            if (TaskWorktrees.Problem(task) is string gone) throw new WorktreeMissingException(gone);   // also on a retry, which doesn't file again
            if (r.StartUtc is DateTime at)
            {
                if (job.Scheduled) return System.Threading.Tasks.Task.CompletedTask;
                LaunchStore().AddSchedule(task.Id, at, r.Repeat, r.Provider, r.Model, r.Effort, r.Permission);
                job.Scheduled = true;
                AddAlert(null, "info", $"{task.Key} scheduled: " + ScheduleText(new ScheduleItem { FireUtc = at, Repeat = r.Repeat, Provider = r.Provider }));
                RefreshTasks();
                return System.Threading.Tasks.Task.CompletedTask;
            }
            if (!SkreetOs.Providers.IsChat(r.Provider)) throw new InvalidOperationException("That agent framework can't run tasks.");
            // Doesn't pull you away from the sheet if you're already writing the next task.
            if (!LaunchAgent(task, r.Provider, r.Model, r.Effort, r.Permission, r.Prompt, userStarted: true, bringForward: !TaskSheet.IsOpen, files: r.Files, phone: r.PhoneUtc))
                throw new InvalidOperationException("Every pane is in use. Close one to make room, then retry.");
            return System.Threading.Tasks.Task.CompletedTask;
        }

        // ---------------- launch rows in the rail ----------------
        static string LaunchSig(LaunchJob j) => $"{j.Id}:{j.State}:{j.TaskKey}:{j.Error}";

        Border LaunchRow(LaunchJob j)
        {
            var (text, brush) = j.State switch
            {
                LaunchState.Queued => ("Queued", Res("Muted")),
                LaunchState.MakingWorktree => ("Making worktree…", Tones.Brush(AgentTone.Working)),
                LaunchState.Launching => ("Starting agent…", Tones.Brush(AgentTone.Working)),
                LaunchState.Failed => ("Failed", Res("Danger")),
                _ => ("Done", Res("Good"))
            };
            var stack = new StackPanel();
            var top = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(buttons, Dock.Right);
            Button Small(string label, string tip, Action click)
            {
                var b = new Button { Content = label, Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(4, 0, 0, 0), FontSize = 11, ToolTip = tip };
                b.Click += (s, e) => { e.Handled = true; click(); };
                return b;
            }
            if (j.State == LaunchState.Failed)
            {
                if (j.Waiting) buttons.Children.Add(Small("Start anyway", "Start its agent now, although the task still waits on others", () => launches.Retry(j.Id, startWaiting: true)));
                else buttons.Children.Add(Small("Retry", "Try again from the step that failed", () => launches.Retry(j.Id)));
                // Not once its schedule is filed: resubmitting would add a second one (Retry carries on instead).
                if (j.Draft != null && !j.Scheduled) buttons.Children.Add(Small("Edit", "Open what you wrote in New task to change it", () => EditLaunch(j)));
            }
            if (j.State == LaunchState.Done) buttons.Children.Add(Small("Open", "Go to the task's agent", () => OpenLaunch(j)));
            if (j.State is LaunchState.Done or LaunchState.Failed)
            {
                var x = Small("", "Dismiss", () => DismissLaunch(j));
                x.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                x.FontSize = 10;
                x.Style = (Style)FindResource("Quiet");
                buttons.Children.Add(x);
            }
            top.Children.Add(buttons);
            var state = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            state.Children.Add(new TextBlock { Text = "●", FontSize = 8, Foreground = brush, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            state.Children.Add(new TextBlock { Text = text, FontSize = 11, Foreground = brush, VerticalAlignment = VerticalAlignment.Center });
            top.Children.Add(state);
            stack.Children.Add(top);
            stack.Children.Add(new TextBlock
            {
                Text = j.Label, FontSize = 12, Foreground = Res("Text"), Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = j.Request.Prompt
            });
            if (j.State == LaunchState.Failed && j.Error != null)
                stack.Children.Add(new TextBlock { Text = j.Error, FontSize = 11, Foreground = Res("Danger"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            var row = new Border
            {
                Background = Res("Sunken"), BorderBrush = j.State == LaunchState.Failed ? Res("Danger") : Res("SurfaceLine"), BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 8, 7), Margin = new Thickness(0, 0, 0, 6), Child = stack
            };
            row.SetResourceReference(Border.CornerRadiusProperty, "Radius");
            AutomationProperties.SetName(row, $"{j.Label}: {text}");
            return row;
        }

        // Reopens New task with what the failed launch was given; submitting it replaces the failed row. If the task was
        // already filed, the sheet starts an agent on it instead of filing a second one.
        void EditLaunch(LaunchJob j)
        {
            var d = j.Draft.Copy();
            d.JobId = j.Id;
            TaskItem task = null;
            if (j.TaskId is long id)
            {
                SkreetStore.Try(s => task = s.GetTask(id));
                if (task == null) { AddAlert(null, "error", "That task isn't in the database any more."); return; }
                d.ForTaskId = id;
            }
            else d.ForTaskId = null;
            if (Palette.IsOpen) Palette.Close();
            CloseDrawer();
            TaskSheet.Open(task, restore: d);
        }

        void OpenLaunch(LaunchJob j)
        {
            TaskItem t = null;
            if (j.TaskId is long id) SkreetStore.Try(s => t = s.GetTask(id));
            if (t == null) return;
            if (t.Agents.Count > 0) OpenTaskAgent(t);
            else { CloseDrawer(); Tabs.SelectedItem = TasksTab; boardSig = ""; RenderBoard(); }
        }

        void DismissLaunch(LaunchJob j)
        {
            if (j.State == LaunchState.Failed && j.Draft != null) TaskSheet.Drafts.Dismissed(j.Id);
            launches.Dismiss(j.Id);
        }

        // Asks a helper model for a title, priority and summary, and files them once they arrive.
        // placeholder: the title it was filed under, replaced only if it still has it (you may have renamed it meanwhile);
        // null = keep the title you gave.
        async void NameTaskLater(long id, string prompt, string placeholder, bool keepPriority)
        {
            try
            {
                var named = await HelperModels.NameTask(prompt);
                if (named is not var (title, priority, summary)) return;
                SkreetStore.Try(s =>
                {
                    if (s.GetTask(id) is not TaskItem t) return;
                    s.Rename(id, placeholder != null && t.Title == placeholder ? title : t.Title, summary);
                    if (!keepPriority && t.Priority == "medium") s.SetPriority(id, priority);   // unless you changed it meanwhile
                });
                RefreshTasks();
            }
            catch { }   // naming is a nicety: the task keeps its placeholder
        }

        // Opens a pane on the task's project with the chosen framework and sends the prompt. userStarted: you asked for
        // it now (so the Chat tab comes forward, and a closed task is reopened); otherwise a schedule fired.
        // Throws, before anything is opened or written, when the task's worktree or project folder is gone.
        bool LaunchAgent(TaskItem t, string provider, string model, string effort, string permission, string prompt, bool userStarted, bool bringForward = true,
                         IReadOnlyList<string> files = null, DateTime? phone = null)
        {
            if (!SkreetOs.Providers.IsChat(provider)) return false;
            var folder = AgentFolder(t);
            // Else the pane would stay in the folder of the pane before it: another project.
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"{t.Key}'s project folder doesn't exist any more.");
            // A schedule firing opens its pane quietly (no page switch, un-zoom or focus steal); RunDueSchedules alerts.
            var pane = AddPane(quiet: !userStarted);
            if (pane == null) return false;   // AddPane said why (too many panes)
            pane.ApplyState(new PaneState { Tool = provider, Folder = folder, Permission = permission, Model = model, Effort = effort, Name = t.Key });
            long agentId = 0;
            SkreetStore.Try(s =>
            {
                agentId = s.AddAgent(t.Id, provider, model, effort, permission, folder, t.Title);
                if (t.Status != TaskState.InProgress) s.MoveTask(t.Id, TaskState.InProgress, byUser: userStarted);
            });
            pane.TaskId = t.Id;
            pane.TaskAgentId = agentId == 0 ? null : agentId;
            if (userStarted && bringForward) { CloseDrawer(); Tabs.SelectedItem = ChatTab; }
            // With files it goes the way a phone's message does; if that can't be sent, SendAsync shows why in the pane.
            if (files is not { Count: > 0 } && phone == null || pane.SendRemote(TaskPrompt(t, prompt), files ?? Array.Empty<string>(), phone) != null) _ = pane.SendAsync(TaskPrompt(t, prompt));
            SavePanes(force: true);
            RefreshTasks();
            return true;
        }

        static string AgentFolder(TaskItem t) => TaskRules.AgentFolder(t);
        static string TaskPrompt(TaskItem t, string prompt) => TaskRules.TaskPrompt(t, prompt);

        // A pane linked to a task finished a turn: a clean finish puts the task in QA for you to check.
        void TaskTurnFinished(ChatPane p)
        {
            if (p.TaskId is not long id) return;
            if (p.State == "Done") SkreetStore.Try(s => s.MoveTask(id, TaskState.Qa, byUser: false));
            RefreshTasks();
        }

        // Starts every scheduled agent that is due (refresh tick). Each schedule is claimed before anything launches,
        // so a slow launch or a crash can't start it twice.
        void RunDueSchedules()
        {
            if (App.Snapshot || SkreetStore.Shared == null) return;
            List<ScheduleItem> due = null;
            SkreetStore.Try(s => due = s.ClaimDue(DateTime.UtcNow));
            if (due == null || due.Count == 0) return;
            foreach (var d in due)
            {
                TaskItem t = null;
                SkreetStore.Try(s => t = s.GetTask(d.TaskId));
                if (t == null || t.IsClosed) continue;
                if (WorktreeBusy(t.Id) != null)   // being archived or restored: in a few minutes, when that's done
                {
                    SkreetStore.Try(s => s.AddSchedule(t.Id, DateTime.UtcNow.AddMinutes(5), "none", d.Provider, d.Model, d.Effort, d.Permission));
                    continue;
                }
                var problem = ChatRunner.Availability(d.Provider);
                bool started = false;
                try
                {
                    if (launches.OwesWorktree(t.Id)) throw new WorktreeMissingException(TaskWorktrees.NotMade(t));
                    started = problem == null && LaunchAgent(t, d.Provider, d.Model, d.Effort, d.Permission, t.Prompt, userStarted: false);
                }
                catch (Exception ex) when (ex is WorktreeMissingException or DirectoryNotFoundException)
                {
                    // Kept until you settle it: a one-off is tried again, a repeating one has its next time. One card, however often.
                    SkreetStore.Try(s =>
                    {
                        if (d.Repeat == "none") s.AddSchedule(t.Id, DateTime.UtcNow.AddMinutes(5), "none", d.Provider, d.Model, d.Effort, d.Permission);
                        s.AddNeedsYou(t.Id, t.Key, "SkreetOs", "blocked", "Its scheduled agent couldn't start. " + ex.Message);
                    });
                    RefreshNeedsYou(force: true);
                    continue;
                }
                if (started)
                {
                    // The pane opened quietly; the alert (and its desktop notification) takes you there when clicked.
                    var pane = panes.LastOrDefault(p => p.TaskId == t.Id);
                    AddAlert(pane, "started", $"Scheduled agent started on {t.Key} · {t.Title}");
                    if (TaskDependencies.ScheduleNote(t) is string note) AddAlert(pane, "early", note);
                    continue;
                }
                if (problem != null) { AddAlert(null, "error", $"{t.Key}'s scheduled agent couldn't start: {problem}"); continue; }
                // Every pane is in use: try again in 5 minutes instead of losing the run.
                SkreetStore.Try(s => s.AddSchedule(t.Id, DateTime.UtcNow.AddMinutes(5), "none", d.Provider, d.Model, d.Effort, d.Permission));
                AddAlert(null, "error", $"{t.Key}'s scheduled agent couldn't start: close a pane to make room. Trying again in 5 minutes.");
            }
            RefreshTasks();
        }
    }
}
