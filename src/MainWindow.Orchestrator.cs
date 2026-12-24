using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // Phase 5 in the window (after Kairos IDE's orchestrator, NEEDS-YOU cards and approvals; ideas only):
    //   · Live approvals: a Claude turn's permission request (Approvals.cs) shows as a card in its pane and an alert,
    //     answered mid-turn.
    //   · The Orchestrator page: one chat (Orchestrator.cs) that sees every task and agent and acts through the
    //     actions below (IOrchestratorHost). With "Watch agents" on, it also looks at agents finishing, asking or failing.
    //   · NEEDS YOU cards: things only you can decide, on the Orchestrator page and at the top of the task rail.
    public partial class MainWindow : IOrchestratorHost
    {
        Orchestrator orch;
        readonly HashSet<long> seenNeedsYou = new();
        bool needsYouLoaded;
        string needsYouSig = "";
        List<NeedsYouItem> needsYou = new();

        void InitOrchestrator()
        {
            Approvals.Requested += r => Dispatcher.BeginInvoke(new Action(() => OnApprovalRequested(r)));
            Approvals.Ended += (id, choice) => Dispatcher.BeginInvoke(new Action(() => OnApprovalEnded(id)));

            var cfg = App.Config.Orchestrator ??= new OrchestratorSettings();
            orch = new Orchestrator(this) { Provider = cfg.Provider ?? "auto", Watching = cfg.Watch && !App.Snapshot };
            orch.MessageAdded += m => { AddOrchMessage(m); if (m.Role is "action" or "orchestrator" or "watch") RefreshNeedsYou(force: true); };
            orch.BusyChanged += UpdateOrchStatus;
            OrchWatch.IsChecked = orch.Watching;
            OrchInput.TextChanged += (s, e) => OrchHint.Visibility = OrchInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateOrchProvider();
            RenderOrchHistory();
            RefreshNeedsYou(force: true);
        }

        // ---------------- live approvals ----------------

        void OnApprovalRequested(ApprovalRequest r)
        {
            if (!Approvals.Pending.Any(p => p.Id == r.Id)) return;   // ended before it reached us (the hook quit at once)
            var pane = panes.FirstOrDefault(p => p.HookToken == r.Token);
            if (pane == null) { Approvals.CancelForToken(r.Token); return; }   // no pane to ask in: Claude's own rule applies now, not in 4½ minutes
            pane.ShowApproval(r);
            if (pane.DecidesPermissionsItself) return;   // no alert for it (AddAlert), so none to tag with this request
            var risk = r.Risk == ApprovalRisk.High ? " (high risk: " + r.RiskReason + ")" : r.Risk == ApprovalRisk.Medium && !string.IsNullOrEmpty(r.RiskReason) ? " (" + r.RiskReason + ")" : "";
            AddAlert(pane, "permission", "Wants to " + LowerFirst((r.Summary ?? r.Tool ?? "").Replace("`", "")) + risk, approvalId: r.Id);
            AlertsChanged();
        }

        void OnApprovalEnded(string id)
        {
            foreach (var p in panes) p.EndApproval(id);
            foreach (var a in alerts.Where(a => a.ApprovalId == id).ToList()) alerts.Remove(a);
        }

        static string LowerFirst(string s) => string.IsNullOrEmpty(s) ? s : char.ToLowerInvariant(s[0]) + s.Substring(1);

        // ---------------- the watcher's feed ----------------

        // Called from WirePane: what agents do reaches the orchestrator's watcher (it ignores it unless Watching).
        void WatchPaneForOrchestrator(ChatPane pane)
        {
            pane.TurnFinished += p =>
            {
                var key = TaskKeyOf(p);
                var reply = p.Chat?.Messages.LastOrDefault(m => !m.IsUser && m.HasText)?.Text;
                orch?.Notice(new AttentionEvent(p.Failed ? "error" : "turn_done", p.TaskId, key, p.PaneName,
                    Util.OneLine(reply ?? (p.Failed ? "The turn failed." : "Finished."), 600), DateTime.UtcNow));
            };
            pane.Alert += (p, kind, text) =>
            {
                if (kind is "waiting" or "permission")
                    orch?.Notice(new AttentionEvent(kind == "waiting" ? "question" : "approval", p.TaskId, TaskKeyOf(p), p.PaneName, Util.OneLine(text ?? "", 300), DateTime.UtcNow));
            };
        }

        string TaskKeyOf(ChatPane p) => p.TaskId is long id ? openTasks.FirstOrDefault(t => t.Id == id)?.Key ?? SkreetStore.Shared?.GetTask(id)?.Key : null;

        // ---------------- IOrchestratorHost ----------------

        public string Snapshot()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Now: " + DateTime.Now.ToString("ddd d MMM yyyy HH:mm", CultureInfo.InvariantCulture));
            sb.AppendLine("Default project folder: " + (App.Config.Tasks.Folder ?? App.Config.ChatFolder ?? "(none)"));
            sb.AppendLine("Default framework: " + (App.Config.Tasks.Provider ?? "claude") + " (available: " + string.Join(", ", SkreetOs.Providers.All.Where(p => ChatRunner.Availability(p.Id) == null).Select(p => p.Id)) + ")");
            var folders = openTasks.Select(t => t.ProjectFolder).Concat(panes.Select(p => TaskWorktrees.ProjectOf(p.CurrentFolder, openTasks))).Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
            if (folders.Count > 0) sb.AppendLine("Known folders: " + string.Join(" | ", folders));
            sb.AppendLine();
            sb.AppendLine($"Open tasks ({openTasks.Count}):");
            foreach (var t in openTasks.Take(40))
            {
                var pane = panes.FirstOrDefault(p => p.TaskId == t.Id);
                var agent = pane == null ? "no open agent" : $"agent {pane.PaneName}: {(pane.Busy ? "working" : pane.State)}" + (pane.RunDetail is string d ? " (" + d + ")" : "");
                sb.AppendLine($"- {t.Key} [{StatusName(t.Status)}, {t.Priority}] {t.Title} · {t.ProjectName} · {agent}" + (t.Branch != null ? " · branch " + t.Branch : "") + (TaskWorktrees.IsMissing(t) ? " · worktree folder missing" : "") + TaskDependencies.ForOrchestrator(t));
                if (!string.IsNullOrWhiteSpace(t.Summary)) sb.AppendLine("  " + Util.OneLine(t.Summary, 200));
            }
            var others = panes.Where(p => p.TaskId == null && p.Chat?.SessionId != null).Take(8).ToList();
            if (others.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Chat panes not linked to a task:");
                foreach (var p in others) sb.AppendLine($"- {p.PaneName} ({p.Tool}) in {p.CurrentFolder}: {(p.Busy ? "working" : p.State)}");
            }
            if (needsYou.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Open NEEDS-YOU items (already raised; don't repeat them):");
                foreach (var n in needsYou.Take(15)) sb.AppendLine($"- {(n.TaskKey ?? "-")} | {n.Reason} | {Util.OneLine(n.Text, 160)}");
            }
            return sb.ToString();
        }

        public async Task<string> Execute(OrchestratorAction a)
        {
            try
            {
                switch (a.Type)
                {
                    case OrchestratorActions.CreateTask:
                    {
                        if (string.IsNullOrWhiteSpace(a.Prompt) && string.IsNullOrWhiteSpace(a.Title)) return "✗ A task needs a prompt";
                        var provider = ProviderOrDefault(a.Provider);
                        var prefs = App.Config.Tasks.For(provider);
                        // Only folders SkreetOs already works in: a model's answer must not point an agent at C:\ or ~\.ssh.
                        var fallback = App.Config.Tasks.Folder ?? App.Config.ChatFolder;
                        var known = KnownFolder(a.Folder);
                        var folder = known ?? fallback;
                        if (string.IsNullOrEmpty(folder)) return "✗ No project folder to file it in";
                        var folderNote = known == null && !string.IsNullOrWhiteSpace(a.Folder) ? $" · in {folder} ({a.Folder} isn't a folder SkreetOs knows)" : "";
                        folder = TaskWorktrees.ProjectOf(folder, openTasks);
                        var own = await Task.Run(() => TaskWorktrees.ForOrchestrator(a.Worktree, folder));
                        if (own.Refused != null) return "✗ Not filed: " + own.Refused;
                        bool launch = string.Equals(a.Status, "launch", StringComparison.OrdinalIgnoreCase);
                        // Also when it's for later: a launch or schedule on it then finds the worktree there.
                        var job = await SubmitTask(new NewTaskRequest
                        {
                            Prompt = a.Prompt ?? a.Title, Folder = folder, Title = a.Title, Priority = NormalPriority(a.Priority),
                            Launch = launch, Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission,
                            Worktree = own.Own
                        });
                        if (job.State != LaunchState.Done) return job.TaskKey == null ? "✗ Couldn't file the task: " + job.Error : $"✗ {job.TaskKey} is filed, but no agent was started: {job.Error}";
                        return $"✓ Created {job.TaskKey} · {Util.OneLine(a.Title ?? a.Prompt, 70)}" + (launch ? " · agent started" : "") + own.Note + folderNote;
                    }
                    case OrchestratorActions.LaunchAgent:
                    {
                        if (FindTask(a.TaskKey) is not TaskItem t) return "✗ No task " + a.TaskKey;
                        if (panes.FirstOrDefault(p => p.TaskId == t.Id) is ChatPane open && open.Busy) return $"✗ {t.Key}'s agent is still working";
                        var provider = ProviderOrDefault(a.Provider);
                        var prefs = App.Config.Tasks.For(provider);
                        if (TaskWorktrees.Problem(t) is string gone) return "✗ " + gone;
                        if (a.StartAnyway != true && TaskDependencies.Problem(LaunchStore().GetTask(t.Id)) is string waits) return "✗ Not started: " + waits;
                        var job = await SubmitTask(new NewTaskRequest
                        {
                            TaskId = t.Id, Prompt = string.IsNullOrWhiteSpace(a.Prompt) ? t.Prompt ?? t.Title : a.Prompt, Folder = t.WorkFolder, OwedWorktree = true, StartWaiting = a.StartAnyway == true,
                            Launch = true, Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission
                        });
                        return job.State == LaunchState.Done ? $"✓ Started an agent on {t.Key}" : $"✗ Couldn't start an agent on {t.Key}: {job.Error}";
                    }
                    case OrchestratorActions.MessageAgent:
                    {
                        if (FindTask(a.TaskKey) is not TaskItem t) return "✗ No task " + a.TaskKey;
                        var pane = panes.FirstOrDefault(p => p.TaskId == t.Id);
                        if (pane == null) return $"✗ {t.Key} has no open agent (launch one instead)";
                        if (pane.Busy) return $"✗ {t.Key}'s agent is busy; not sent";
                        if (string.IsNullOrWhiteSpace(a.Text)) return "✗ Nothing to send";
                        if (pane.FolderProblem is string gone) return "✗ Not sent: " + gone;
                        var key = t.Key;
                        // not awaited (the agent's turn can take many minutes); a failure to start shows up in the chat
                        _ = pane.SendAsync(a.Text).ContinueWith(task =>
                        {
                            if (task.IsFaulted) orch?.Note("✗ Couldn't send to " + key + "'s agent: " + task.Exception?.GetBaseException().Message);
                        }, TaskScheduler.FromCurrentSynchronizationContext());
                        return $"✓ Sent to {t.Key}'s agent";
                    }
                    case OrchestratorActions.SetDependencies:
                    {
                        var set = TaskDependencies.Execute(SkreetStore.Shared, a);
                        RefreshTasks();
                        return set;
                    }
                    case OrchestratorActions.MoveTask:
                    {
                        if (FindTask(a.TaskKey) is not TaskItem t) return "✗ No task " + a.TaskKey;
                        if (ParseState(a.Status) is not TaskState to) return "✗ Unknown status " + a.Status;
                        // The orchestrator acts only on the person's messages, so it may reopen a closed task like they can.
                        bool moved = MoveTaskWithCare(t.Id, to, byUser: true);
                        RefreshTasks();
                        return moved ? $"✓ Moved {t.Key} to {StatusName(to)}" : "✗ " + Domain.CantMove(t.Key, t.Status, to, byUser: true);
                    }
                    case OrchestratorActions.Schedule:
                    {
                        if (FindTask(a.TaskKey) is not TaskItem t) return "✗ No task " + a.TaskKey;
                        if (!DateTime.TryParse(a.When, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var when)) return "✗ Unreadable time " + a.When;
                        var utc = when.ToUniversalTime();
                        if (utc < DateTime.UtcNow.AddMinutes(-1)) return "✗ That time has passed";
                        var provider = ProviderOrDefault(a.Provider);
                        var prefs = App.Config.Tasks.For(provider);
                        // Not SkreetStore.Try: that drops a failed write, and the orchestrator would then report ✓ for nothing.
                        if (SkreetStore.Shared is not SkreetStore store) return "✗ The task database is unavailable";
                        if (TaskWorktrees.Problem(t) is string gone) return "✗ Not scheduled: " + gone;
                        if (launches.OwesWorktree(t.Id))
                        {
                            // Its worktree is made first, then the schedule.
                            var job = await SubmitTask(new NewTaskRequest
                            {
                                TaskId = t.Id, Prompt = string.IsNullOrWhiteSpace(a.Prompt) ? t.Prompt ?? t.Title : a.Prompt, Folder = t.WorkFolder, OwedWorktree = true,
                                Launch = true, StartUtc = utc, Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission
                            });
                            return job.State == LaunchState.Done ? $"✓ {t.Key} scheduled for {when:ddd d MMM HH:mm}" : $"✗ Not scheduled: {job.Error}";
                        }
                        if (!string.IsNullOrWhiteSpace(a.Prompt)) store.SetPrompt(t.Id, a.Prompt);
                        store.AddSchedule(t.Id, utc, "none", provider, prefs.Model, prefs.Effort, prefs.Permission);
                        RefreshTasks();
                        return $"✓ {t.Key} scheduled for {when:ddd d MMM HH:mm}";
                    }
                    default:
                        return "✗ Unknown action " + a.Type;
                }
            }
            catch (Exception ex) { return "✗ " + a.Type + " failed: " + ex.Message; }
        }

        TaskItem FindTask(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            key = key.Trim();
            return openTasks.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))
                ?? SkreetStore.Shared?.ListTasks(true).FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
        }

        static string ProviderOrDefault(string p) =>
            !string.IsNullOrWhiteSpace(p) && SkreetOs.Providers.IsChat(p.Trim().ToLowerInvariant()) && ChatRunner.Availability(p.Trim().ToLowerInvariant()) == null
                ? p.Trim().ToLowerInvariant() : App.Config.Tasks.Provider ?? "claude";

        static string NormalPriority(string p) => TaskRules.NormalPriority(p);
        static TaskState? ParseState(string s) => TaskRules.ParseState(s);

        // ---------------- the Orchestrator page ----------------

        void NavOrchestrator_Click(object sender, RoutedEventArgs e) => OpenOrchestrator();

        void OpenOrchestrator(string draft = null)
        {
            CloseDrawer();
            Tabs.SelectedItem = OrchestratorTab;
            RefreshNeedsYou(force: true);
            if (draft != null) { OrchInput.Text = draft; OrchInput.CaretIndex = draft.Length; }
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { OrchInput.Focus(); OrchScroll.ScrollToEnd(); }));
        }

        void OrchInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; SendToOrchestrator(); }
        }

        void OrchSend_Click(object sender, RoutedEventArgs e) => SendToOrchestrator();

        void SendToOrchestrator()
        {
            var text = OrchInput.Text.Trim();
            if (text.Length == 0 || orch == null || orch.Busy || !SecretWarning.MaySend(OrchInput) || orch.Busy) return;
            OrchInput.Text = "";
            AskOrchestrator(text);
        }

        // Also used by the phone through the hub (MainWindow.Sync.cs).
        async void AskOrchestrator(string text)
        {
            try
            {
                await orch.SendAsync(text);
                RefreshTasks();
            }
            catch (Exception ex) { AddAlert(null, "error", "The orchestrator failed: " + ex.Message); }
        }

        // A folder the orchestrator named, if it's one SkreetOs already works in (tasks, panes, settings); else null.
        string KnownFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            string Norm(string f) { try { return System.IO.Path.GetFullPath(f.Trim()).TrimEnd('\\', '/'); } catch { return null; } }
            if (!System.IO.Path.IsPathFullyQualified(folder.Trim())) return null;
            var want = Norm(folder);
            var known = openTasks.SelectMany(t => new[] { t.WorkFolder, t.ProjectFolder })
                .Concat(panes.Select(p => p.CurrentFolder))
                .Concat(new[] { App.Config.Tasks.Folder, App.Config.ChatFolder }).Concat(App.Config.Tasks.Projects)
                .Where(f => !string.IsNullOrWhiteSpace(f)).Select(Norm).Where(f => f != null);
            return known.FirstOrDefault(f => string.Equals(f, want, StringComparison.OrdinalIgnoreCase) && System.IO.Directory.Exists(f));
        }

        void OrchWatch_Click(object sender, RoutedEventArgs e)
        {
            var on = OrchWatch.IsChecked == true;
            orch.Watching = on;
            App.Config.Orchestrator.Watch = on;
            try { App.Config.Save(); } catch { }
            UpdateOrchStatus();
        }

        void OrchClear_Click(object sender, RoutedEventArgs e)
        {
            if (orch == null || orch.Busy) return;
            orch.Clear();
            RenderOrchHistory();
        }

        void OrchProvider_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = OrchProviderBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var c in HelperModels.Choices)
            {
                var choice = c;
                var item = new MenuItem { Header = c == "auto" ? "Auto (first available)" : char.ToUpper(c[0]) + c.Substring(1), IsCheckable = true, IsChecked = orch.Provider == c };
                item.Click += (o, a) =>
                {
                    orch.Provider = choice;
                    App.Config.Orchestrator.Provider = choice;
                    try { App.Config.Save(); } catch { }
                    UpdateOrchProvider();
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        void UpdateOrchProvider()
        {
            var p = orch?.Provider ?? "auto";
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = p == "auto" ? "Auto" : char.ToUpper(p[0]) + p.Substring(1), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock
            {
                Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 8,
                Foreground = (Brush)FindResource("Faint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 1, 0, 0)
            });
            OrchProviderBtn.Content = row;
        }

        void UpdateOrchStatus()
        {
            if (orch == null) return;
            OrchSendBtn.IsEnabled = !orch.Busy;
            OrchStatus.Text = orch.Busy ? "Thinking…" : orch.Watching ? "Watching your agents" : "";
            OrchStatus.Visibility = OrchStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void RenderOrchHistory()
        {
            OrchMessages.Children.Clear();
            if (orch == null || orch.History.Count == 0)
            {
                OrchMessages.Children.Add(new TextBlock
                {
                    Text = "Nothing here yet. Describe what you want done, in as many parts as you like. It files the tasks, writes each agent a full brief and starts them, then keeps track and asks you only for what it can't decide.",
                    TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 13, Margin = new Thickness(4, 12, 40, 0), MaxWidth = 620,
                    HorizontalAlignment = HorizontalAlignment.Left
                });
            }
            else foreach (var m in orch.History) AddOrchMessage(m, scroll: false);
            UpdateOrchStatus();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => OrchScroll.ScrollToEnd()));
        }

        void AddOrchMessage(OrchestratorMessage m) => AddOrchMessage(m, scroll: true);

        void AddOrchMessage(OrchestratorMessage m, bool scroll)
        {
            if (OrchMessages.Children.Count == 1 && OrchMessages.Children[0] is TextBlock) OrchMessages.Children.Clear();   // the empty-state note
            Brush Res(string k) => (Brush)FindResource(k);
            var time = m.AtUtc.ToLocalTime().ToString("HH:mm");
            UIElement element;
            switch (m.Role)
            {
                case "user":
                    element = new Border
                    {
                        Background = Res("UserBubble"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 7, 12, 8),
                        Margin = new Thickness(80, 10, 4, 2), HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 640,
                        Child = new TextBlock { Text = m.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Res("Text") },
                        ToolTip = time
                    };
                    break;
                case "action":
                {
                    bool ok = !m.Text.StartsWith("✗", StringComparison.Ordinal);
                    element = new TextBlock
                    {
                        Text = m.Text, FontSize = 12, Margin = new Thickness(6, 2, 40, 2), TextWrapping = TextWrapping.Wrap,
                        Foreground = ok ? Res("Muted") : Res("Danger"), FontFamily = new FontFamily("Segoe UI"), ToolTip = time
                    };
                    break;
                }
                default:   // orchestrator, watch
                {
                    var panel = new StackPanel { Margin = new Thickness(2, 12, 40, 2), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
                    panel.Children.Add(new TextBlock
                    {
                        Text = (m.Role == "watch" ? "Watching" : "Orchestrator") + "  " + time, FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(4, 0, 0, 3)
                    });
                    panel.Children.Add(new MarkdownView
                    {
                        DataContext = new ChatMessage { Role = "assistant", Text = m.Text, Speaker = "Orchestrator" },
                        IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Res("Text"), FontSize = 13
                    });
                    element = panel;
                    break;
                }
            }
            OrchMessages.Children.Add(element);
            if (scroll) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => OrchScroll.ScrollToEnd()));
        }

        // ---------------- NEEDS YOU ----------------

        // Re-reads the open items (refresh tick and after the orchestrator acts); redraws only when they changed.
        // A new item also raises an alert (sound, notification), except for the ones there at startup.
        void RefreshNeedsYou(bool force = false)
        {
            List<NeedsYouItem> items = null;
            SkreetStore.Try(s => items = s.OpenNeedsYou());
            items ??= new();
            var sig = string.Join(";", items.Select(n => n.Id));
            if (!force && sig == needsYouSig) return;
            needsYouSig = sig;
            needsYou = items;
            foreach (var n in items)
                if (seenNeedsYou.Add(n.Id) && needsYouLoaded)
                    AddAlert(null, "needs", (n.TaskKey != null ? n.TaskKey + ": " : "") + n.Text, who: n.Agent);
            needsYouLoaded = true;

            NeedsYouList.Children.Clear();
            NeedsYouCount.Text = items.Count == 0 ? "" : items.Count.ToString();
            if (items.Count == 0)
                NeedsYouList.Children.Add(new TextBlock
                {
                    Text = "Nothing needs you. When an agent or the orchestrator hits something only you can decide, it shows up here.",
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("Faint"), Margin = new Thickness(4, 2, 4, 0)
                });
            foreach (var n in items) NeedsYouList.Children.Add(NeedsYouCard(n, compact: false));

            RailNeedsYou.Children.Clear();
            RailNeedsYou.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (items.Count > 0)
            {
                RailNeedsYou.Children.Add(new TextBlock { Text = "NEEDS YOU", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("ToneNeedsYou"), Margin = new Thickness(5, 4, 0, 5) });
                foreach (var n in items.Take(3)) RailNeedsYou.Children.Add(NeedsYouCard(n, compact: true));
                if (items.Count > 3)
                {
                    var more = new Button { Style = (Style)FindResource("Quiet"), Content = $"{items.Count - 3} more on the Orchestrator page", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 2, 4, 2) };
                    more.Click += (s, e) => OpenOrchestrator();
                    RailNeedsYou.Children.Add(more);
                }
            }
        }

        // Snapshot mode: a short conversation and two NEEDS YOU items in the throwaway database, and a demo approval card.
        void SeedSnapshotOrchestrator()
        {
            var first = openTasks.FirstOrDefault();
            SkreetStore.Try(s =>
            {
                s.AddOrchestratorMessage("user", "Fix the flaky login test, and add a dark-mode toggle to settings. Do them in parallel.");
                s.AddOrchestratorMessage("orchestrator", "On it. Two independent tasks, each with its own agent:\n\n- **Login test**: find why `LoginTests.SignIn` fails one run in five, fix the cause (not the retry count), run the suite 10×.\n- **Dark-mode toggle**: a switch in Settings → Appearance that persists and applies without a restart.\n\nI'll check back when they finish.");
                s.AddOrchestratorMessage("action", "✓ Created SKR-21 · Fix the flaky login test · agent started");
                s.AddOrchestratorMessage("action", "✓ Created SKR-22 · Dark-mode toggle in settings · agent started");
                s.AddOrchestratorMessage("watch", "SKR-21 finished: the test raced the session cookie; it now waits for the sign-in response. 10/10 runs pass. It's in QA for you.");
                s.AddNeedsYou(first?.Id, first?.Key ?? "SKR-21", "orchestrator", "review", "The login fix is ready in QA. Check the diff and merge it if you're happy.");
                s.AddNeedsYou(null, null, "orchestrator", "decision", "Should the dark-mode toggle follow Windows' own setting by default, or start dark?");
            });
            orch = new Orchestrator(this) { Provider = "auto", Watching = true };
            orch.MessageAdded += AddOrchMessage;
            OrchWatch.IsChecked = true;
            RenderOrchHistory();
            RefreshNeedsYou(force: true);
        }

        static ApprovalRequest SnapshotApproval() => new("snapshot", null, null, "Bash", "Run `git push --force origin main`",
            "git push --force origin main", null, new[] { "Bash(git push:*)" }, ApprovalRisk.High, "rewrites a remote branch",
            DateTime.UtcNow, DateTime.UtcNow.AddMinutes(4).AddSeconds(31));

        Border NeedsYouCard(NeedsYouItem n, bool compact)
        {
            Brush Res(string k) => (Brush)FindResource(k);
            var panel = new StackPanel();
            var head = new DockPanel();
            var time = new TextBlock { Text = n.CreatedUtc.ToLocalTime().ToString("HH:mm"), FontSize = 10.5, Foreground = Res("Faint"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(time, Dock.Right);
            head.Children.Add(time);
            head.Children.Add(new Border
            {
                Background = Res("ToneNeedsYouSoft"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 0, 6, 1), HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock
                {
                    Text = (n.TaskKey != null ? n.TaskKey + " · " : "") + (string.IsNullOrEmpty(n.Reason) ? "decision" : n.Reason),
                    FontSize = 11, Foreground = Res("ToneNeedsYou")
                }
            });
            panel.Children.Add(head);
            panel.Children.Add(new TextBlock
            {
                Text = n.Text, TextWrapping = TextWrapping.Wrap, FontSize = compact ? 12 : 12.5, Foreground = Res("Text"), Margin = new Thickness(0, 5, 0, 0),
                MaxHeight = compact ? 50 : double.PositiveInfinity, TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!compact && !string.IsNullOrEmpty(n.Agent))
                panel.Children.Add(new TextBlock { Text = "from " + n.Agent, FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(0, 3, 0, 0) });

            var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            Button Btn(string text, string tip, Action run)
            {
                var b = new Button { Style = (Style)FindResource("Quiet"), Content = text, FontSize = 11.5, Padding = new Thickness(7, 2, 7, 3), Margin = new Thickness(-4, 0, 6, 0), ToolTip = tip };
                b.Click += (s, e) => { e.Handled = true; run(); };
                return b;
            }
            var task = n.TaskId is long tid ? openTasks.FirstOrDefault(t => t.Id == tid) : n.TaskKey != null ? FindTask(n.TaskKey) : null;
            if (task != null) buttons.Children.Add(Btn("Open " + task.Key, "Go to this task's agent", () => OpenTaskAgent(task)));
            buttons.Children.Add(Btn("Reply", "Answer it through the orchestrator", () => OpenOrchestrator((n.TaskKey != null ? $"About {n.TaskKey}: " : "") )));
            buttons.Children.Add(Btn("Done", "Mark it handled", () => { SkreetStore.Try(s => s.ResolveNeedsYou(n.Id)); RefreshNeedsYou(force: true); }));
            panel.Children.Add(buttons);

            return new Border
            {
                Child = panel,
                Background = compact ? Res("Card") : Res("Sunken"),
                BorderBrush = Res("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 6),
                Margin = new Thickness(0, 0, 0, 6)
            };
        }
    }
}
