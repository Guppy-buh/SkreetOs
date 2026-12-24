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

namespace SkreetOs
{
    // Review (after Kairos IDE): tasks that work in their own git worktree are listed with what their agents changed.
    // Pick a file to see its diff. "Commit and merge" commits everything in the worktree and merges its branch into the
    // branch it came from (in your checkout), then removes the worktree and resolves the task. "Discard" throws the
    // worktree and its branch away. Both ask for a second click. The page refreshes itself while it's open.
    public partial class MainWindow
    {
        List<TaskItem> reviewTasks = new();
        long? reviewTaskId;
        string reviewFile;                  // the selected file's path in the worktree
        List<ChangedFile> reviewChanges = new();
        string reviewTasksSig = "", reviewFilesSig = "", reviewDiffSig = "";
        bool reviewBusy;                    // a git call for the page is running
        bool reviewActing;                  // a merge or discard is running
        bool reviewAgain;                   // a file was picked from a chat while a refresh ran
        int reviewLine;                     // the line to show of it, once
        readonly Dictionary<long, (int Files, int Added, int Removed)> reviewTotals = new();
        DateTime mergeArmed, discardArmed;  // the first click of a two-click action

        void NavReview_Click(object sender, RoutedEventArgs e) => OpenReview(null);

        // Opens the Review page, on a task if given, and on one of its changed files (a chat's link: MainWindow.FileLinks.cs).
        void OpenReview(TaskItem task, string file = null, int line = 0)
        {
            CloseDrawer();
            if (task != null) CloseReviewPlan();
            reviewLine = 0;
            if (task != null && reviewTaskId != task.Id) { reviewTaskId = task.Id; reviewFile = null; ShowDiff(null, null); reviewFilesSig = reviewDiffSig = ""; mergeArmed = discardArmed = default; }   // a first click on another task doesn't count
            if (file != null) { reviewFile = file; reviewLine = line; reviewFilesSig = reviewDiffSig = ""; reviewAgain = reviewBusy; }
            Tabs.SelectedItem = ReviewTab;
            reviewTasksSig = "";
            RefreshReview();
        }

        TaskItem ReviewTask => reviewTasks.FirstOrDefault(t => t.Id == reviewTaskId);

        // The refresh tick (and every action): reloads the list, then the selected task's files and diff, off the UI thread.
        async void RefreshReview()
        {
            if (!ReviewTab.IsSelected || reviewBusy || reviewActing) return;
            RefreshReviewPlan();   // MainWindow.ReviewPlan.cs: only while a plan is open
            reviewBusy = true;
            try
            {
                List<TaskItem> tasks = new();
                SkreetStore.Try(s => tasks = s.TasksWithWorktrees());
                reviewTasks = tasks;
                if (reviewTaskId == null || ReviewTask == null)
                {
                    reviewTaskId = tasks.FirstOrDefault()?.Id;
                    reviewFile = null; reviewFilesSig = reviewDiffSig = ""; reviewLine = 0; mergeArmed = discardArmed = default;
                }
                var task = ReviewTask;
                if (task != null && Directory.Exists(task.Worktree ?? "") && task.BaseCommit != null)
                {
                    var changes = await Task.Run(() => Git.Changes(task.Worktree, task.BaseCommit));
                    if (task.Id != reviewTaskId || reviewAgain) return;   // you picked another task or file meanwhile
                    reviewChanges = changes;
                    reviewTotals[task.Id] = (changes.Count, changes.Sum(c => c.Added), changes.Sum(c => c.Removed));
                    if (reviewFile == null || !changes.Any(c => c.Path == reviewFile)) { reviewFile = changes.FirstOrDefault()?.Path; reviewDiffSig = ""; reviewLine = 0; }
                    var file = changes.FirstOrDefault(c => c.Path == reviewFile);
                    if (file != null)
                    {
                        var diff = await Task.Run(() => Git.Diff(task.Worktree, task.BaseCommit, file));
                        if (task.Id == reviewTaskId && file.Path == reviewFile && diff != reviewDiffSig) ShowDiff(file, diff);
                    }
                    else ShowDiff(null, null);
                }
                else { reviewChanges = new(); ShowDiff(null, null); }
                RenderReview();
            }
            catch (Exception ex) { ShowReviewMessage("Couldn't read the changes: " + ex.Message, error: true); }
            finally
            {
                reviewBusy = false;
                if (reviewAgain) { reviewAgain = false; RefreshReview(); }
            }
        }

        void RenderReview()
        {
            InitReviewCleanup();
            var task = ReviewTask;
            ReviewScope.Text = !Git.Available ? "Git isn't installed, so tasks can't use worktrees."
                : reviewTasks.Count == 0 ? "No task has its own worktree yet. In New task, tick \"Work in its own git worktree\" and its agent's changes show up here for you to check and merge."
                : "Tasks that work in their own git worktree. Your checkout isn't touched until you merge.";

            // the task list
            var tasksSig = string.Join(";", reviewTasks.Select(t => $"{t.Id}/{t.Status}/{t.Title}/{t.Branch}/{(reviewTotals.TryGetValue(t.Id, out var x) ? x : default)}")) + "|" + reviewTaskId;
            if (tasksSig != reviewTasksSig)
            {
                reviewTasksSig = tasksSig;
                ReviewTasks.Children.Clear();
                foreach (var t in reviewTasks) ReviewTasks.Children.Add(ReviewTaskRow(t, t.Id == reviewTaskId));
            }

            // the selected task: title, branch, actions and its files
            ReviewTitle.Text = task == null ? "Pick a task" : $"{task.Key} · {task.Title}";
            ReviewBranch.Text = task == null ? "" : $"{task.Branch} → {task.BaseBranch ?? "(detached)"}\n{task.Worktree}";
            ReviewActions.Visibility = task != null ? Visibility.Visible : Visibility.Collapsed;
            if (task != null)
            {
                ReviewMergeBtn.Content = Armed(mergeArmed) ? "Click again to merge" : "Commit and merge into " + (task.BaseBranch ?? "…");
                ReviewDiscardBtn.Content = Armed(discardArmed) ? "Click again to discard" : "Discard";
                ReviewMergeBtn.IsEnabled = ReviewDiscardBtn.IsEnabled = !reviewActing;
            }
            var filesSig = (task?.Id ?? 0) + "|" + reviewFile + "|" + string.Join(";", reviewChanges.Select(c => $"{c.Path}/{c.Kind}/{c.Added}/{c.Removed}"));
            if (filesSig == reviewFilesSig) return;
            reviewFilesSig = filesSig;
            ReviewFiles.Children.Clear();
            if (task != null && !Directory.Exists(task.Worktree ?? ""))
                ReviewFiles.Children.Add(new TextBlock { Text = "The worktree folder is gone. Discard clears it from the task, whose agents then work in the project folder. To restore it, right-click the task.", Foreground = Res("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) });
            else if (task != null && reviewChanges.Count == 0)
                ReviewFiles.Children.Add(new TextBlock { Text = "No changes yet.", Foreground = Res("Muted"), FontSize = 12, Margin = new Thickness(6) });
            foreach (var c in reviewChanges) ReviewFiles.Children.Add(ReviewFileRow(c, c.Path == reviewFile));
        }

        static bool Armed(DateTime at) => DateTime.UtcNow - at < TimeSpan.FromSeconds(5);

        Border ReviewTaskRow(TaskItem t, bool selected)
        {
            var stack = new StackPanel();
            var top = new DockPanel();
            var status = new TextBlock { Text = StatusName(t.Status), FontSize = 11, Foreground = StatusBrush(t.Status) };
            DockPanel.SetDock(status, Dock.Right);
            top.Children.Add(status);
            top.Children.Add(new TextBlock { Text = t.Key, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11, Foreground = Res("Faint") });
            stack.Children.Add(top);
            stack.Children.Add(new TextBlock { Text = t.Title, FontWeight = FontWeights.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Foreground = Res("Text") });
            var totals = reviewTotals.TryGetValue(t.Id, out var x)
                ? $"{x.Files} file{(x.Files == 1 ? "" : "s")} · +{x.Added} −{x.Removed}" : t.Branch;
            stack.Children.Add(new TextBlock { Text = totals, FontSize = 11, Foreground = Res("Muted"), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
            var row = new Border
            {
                Child = stack, Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 4), Cursor = Cursors.Hand,
                Background = selected ? Res("Bubble") : Brushes.Transparent,
                BorderBrush = selected ? Res("LineStrong") : Brushes.Transparent, BorderThickness = new Thickness(1)
            };
            row.SetResourceReference(Border.CornerRadiusProperty, "RadiusSm");
            row.MouseLeftButtonUp += (s, e) =>
            {
                CloseReviewPlan();
                if (reviewTaskId == t.Id) return;
                reviewTaskId = t.Id; reviewFile = null; reviewLine = 0; reviewFilesSig = reviewDiffSig = ""; mergeArmed = discardArmed = default;
                ShowReviewMessage(null);
                ShowDiff(null, null);
                RefreshReview();
            };
            return row;
        }

        Border ReviewFileRow(ChangedFile c, bool selected)
        {
            var (badge, brush) = c.Kind switch
            {
                "A" or "?" => ("A", Res("Good")),
                "D" => ("D", Res("Danger")),
                _ => ("M", Res("Warning"))
            };
            var row = new DockPanel();
            var counts = new TextBlock
            {
                Text = c.Binary ? "binary" : $"+{c.Added} −{c.Removed}", FontSize = 11, Foreground = Res("Muted"),
                Margin = new Thickness(8, 0, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas"), VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(counts, Dock.Right);
            row.Children.Add(counts);
            var mark = new TextBlock { Text = badge, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = brush, Width = 16, VerticalAlignment = VerticalAlignment.Center, ToolTip = c.Kind == "?" ? "New file" : null };
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
            var name = Path.GetFileName(c.Path);
            var dir = c.Path.Length > name.Length ? c.Path.Substring(0, c.Path.Length - name.Length) : "";
            var text = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = c.Path };
            text.Inlines.Add(new System.Windows.Documents.Run(name) { Foreground = Res("Text") });
            if (dir != "") text.Inlines.Add(new System.Windows.Documents.Run("  " + dir.TrimEnd('/')) { Foreground = Res("Faint"), FontSize = 11 });
            row.Children.Add(text);
            var border = new Border
            {
                Child = row, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 0, 2), Cursor = Cursors.Hand,
                Background = selected ? Res("Bubble") : Brushes.Transparent
            };
            border.SetResourceReference(Border.CornerRadiusProperty, "RadiusSm");
            border.MouseLeftButtonUp += (s, e) =>
            {
                CloseReviewPlan();
                if (reviewFile == c.Path) return;
                reviewFile = c.Path; reviewDiffSig = ""; reviewFilesSig = ""; reviewLine = 0;
                RefreshReview();
            };
            return border;
        }

        const int MaxDiffLines = 20000;

        void ShowDiff(ChangedFile file, string diff)
        {
            reviewDiffSig = diff ?? "";
            ReviewFileName.Text = file == null ? "" : file.Path;
            if (diff == null) { ReviewDiff.ItemsSource = null; return; }
            var lines = diff.Replace("\r\n", "\n").Split('\n');
            var items = Git.DiffLines(lines.Take(MaxDiffLines)).ToList();
            if (lines.Length > MaxDiffLines) items.Add(new DiffLine($"… {lines.Length - MaxDiffLines} more lines not shown", "meta"));
            var offset = FindScroll(ReviewDiff)?.VerticalOffset ?? 0;
            ReviewDiff.ItemsSource = items;
            if (reviewLine > 0)
            {
                int row = Git.DiffRow(items, reviewLine);
                reviewLine = 0;
                if (row >= 0) Dispatcher.BeginInvoke(new Action(() =>   // every row is as high as the next
                {
                    if (FindScroll(ReviewDiff) is ScrollViewer sv) sv.ScrollToVerticalOffset(Math.Max(0, sv.ExtentHeight * row / items.Count - sv.ViewportHeight / 3));
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }
            else if (offset > 0) Dispatcher.BeginInvoke(new Action(() => FindScroll(ReviewDiff)?.ScrollToVerticalOffset(offset)), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        void ShowReviewMessage(string text, bool error = false)
        {
            ReviewMessage.Text = text ?? "";
            ReviewMessage.Foreground = error ? Res("Danger") : Res("Good");
            ReviewMessage.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // Something using the task's worktree: its agent still running, or any chat pane or terminal open in the
        // worktree or a folder inside it. Removing the folder now would pull it out from under them, and on Windows
        // their open folder makes the removal fail halfway. Returns a name to show, or null.
        string WorktreeUser(TaskItem t)
        {
            if (panes.FirstOrDefault(p => p.Busy && p.TaskId == t.Id) is ChatPane busy) return busy.PaneName;
            if (string.IsNullOrEmpty(t.Worktree)) return null;
            if (panes.FirstOrDefault(p => Git.IsSameOrUnder(p.CurrentFolder, t.Worktree)) is ChatPane pane) return pane.PaneName;
            if (terminals.FirstOrDefault(s => !s.Exited && Git.IsSameOrUnder(s.Folder, t.Worktree)) is TerminalSession term) return "A terminal (" + term.Title + ")";
            return null;
        }

        string InUseMessage(string user) => $"{user} is open in this worktree. Close it (or stop it and move it elsewhere) first, so the folder can be removed.";

        async void ReviewMerge_Click(object sender, RoutedEventArgs e)
        {
            var task = ReviewTask;
            if (task == null || reviewActing) return;
            if (WorktreeUser(task) is string user) { ShowReviewMessage(InUseMessage(user), error: true); return; }
            if (!Armed(mergeArmed)) { mergeArmed = DateTime.UtcNow; discardArmed = default; RenderReview(); return; }
            mergeArmed = default;
            reviewActing = true;
            ShowReviewMessage("Committing and merging…");
            RenderReview();
            Git.MergeResult result;
            var repo = task.ProjectFolder;
            try
            {
                result = await Task.Run(() => Git.MergeTask(Git.RepoRoot(repo) ?? repo, task.Worktree, task.Branch, task.BaseBranch,
                    $"{task.Key}: {task.Title}", $"Merge {task.Branch}: {task.Title}", label: task.Key));
            }
            catch (Exception ex) { result = new Git.MergeResult(false, false, ex.Message); }
            reviewActing = false;
            if (result.Merged && result.Removed)
            {
                TaskUndo undo = null;
                SkreetStore.Try(s => { s.ClearWorktree(task.Id, task.Worktree); undo = s.CloseTask(task.Id, TaskState.Resolved, byUser: true); });
                OfferUndo(undo, "Undo reopens the task; the merge stays");
                AddAlert(null, "info", $"{task.Key} merged into {task.BaseBranch}.");
                ShowReviewMessage($"Merged into {task.BaseBranch}." + (result.Problem != null ? " " + result.Problem : ""), error: result.Problem != null);
                reviewTaskId = null;
            }
            else if (result.Merged)   // merged, but the worktree couldn't be removed: keep the task here so you can finish cleaning up
                ShowReviewMessage($"Merged into {task.BaseBranch}, but cleaning up didn't finish. {result.Problem} Then click Discard to remove the worktree.", error: true);
            else ShowReviewMessage(result.Problem, error: true);
            reviewTasksSig = reviewFilesSig = reviewDiffSig = "";
            RefreshTasks();
            RefreshReview();
        }

        async void ReviewDiscard_Click(object sender, RoutedEventArgs e)
        {
            var task = ReviewTask;
            if (task == null || reviewActing) return;
            if (WorktreeUser(task) is string user) { ShowReviewMessage(InUseMessage(user), error: true); return; }
            if (!Armed(discardArmed)) { discardArmed = DateTime.UtcNow; mergeArmed = default; RenderReview(); return; }
            discardArmed = default;
            reviewActing = true;
            ShowReviewMessage("Removing the worktree…");
            Git.RemoveResult result;
            try { result = await Task.Run(() => Git.RemoveWorktree(Git.RepoRoot(task.ProjectFolder) ?? task.ProjectFolder, task.Worktree, task.Branch, task.BaseBranch ?? task.BaseCommit, deleteBranch: true, label: task.Key)); }
            catch (Exception ex) { result = new Git.RemoveResult(false, false, ex.Message); }
            reviewActing = false;
            if (result.Removed)
            {
                SkreetStore.Try(s => s.ClearWorktree(task.Id, task.Worktree));
                ShowReviewMessage($"Discarded {task.Branch}." + (result.Archive != null ? $" A copy of its work is saved in {result.Archive}." : "")
                    + (result.Problem != null ? " " + result.Problem : ""), error: result.Problem != null);
                reviewTaskId = null;
            }
            else ShowReviewMessage(result.Problem, error: true);
            reviewTasksSig = reviewFilesSig = reviewDiffSig = "";
            RefreshTasks();
            RefreshReview();
        }

        // ---------------- auto-clean (WorktreeArchive.cs) ----------------
        // Every 15 minutes (first a minute after start): worktrees of tasks resolved or cancelled over an hour ago are
        // archived and removed, unless something has the folder open; then archives past the retention period go.
        readonly WorktreeJanitor janitor = new();
        DateTime nextAutoClean = DateTime.UtcNow.AddMinutes(1);
        bool autoCleaning;
        static readonly TimeSpan AutoCleanEvery = TimeSpan.FromMinutes(15);

        internal bool MayAutoClean(TaskItem due, TaskItem now) =>
            now is { IsClosed: true } && now.Worktree == due.Worktree && !Launching(now.Id) && WorktreeBusy(now.Id) == null && WorktreeUser(now) == null;

        async void MaybeAutoCleanWorktrees()
        {
            if (App.Snapshot || autoCleaning || reviewActing || DateTime.UtcNow < nextAutoClean || !Git.Available) return;
            nextAutoClean = DateTime.UtcNow + AutoCleanEvery;
            var settings = App.Config.Worktrees ??= new WorktreeSettings();
            autoCleaning = true;
            try
            {
                var now = DateTime.UtcNow;
                List<TaskItem> due = new();
                if (settings.AutoClean)
                {
                    SkreetStore.Try(s => due = janitor.Due(s.TasksWithWorktrees(), now));
                    due = due.Where(t => WorktreeUser(t) == null).ToList();
                }
                var retention = settings.ArchiveRetentionDays;
                bool any = false;
                foreach (var t in due)
                {
                    // Looked at again: you may have reopened it, or started an agent on it, while the ones before it were cleaned.
                    TaskItem still = null;
                    SkreetStore.Try(s => still = s.GetTask(t.Id));
                    if (!MayAutoClean(t, still)) continue;
                    WorktreeJanitor.Outcome o;
                    cleaningTask = t.Id;   // no agent starts on it until this is done
                    try { o = await Task.Run(() => janitor.Clean(still, now)); }
                    finally { cleaningTask = null; }
                    any = true;
                    if (o.Result.Removed)
                    {
                        SkreetStore.Try(s => s.ClearWorktree(o.Task.Id, o.Task.Worktree));
                        OfferRestore(o.Task.Id);   // only if you reopened it while this ran
                        if (o.Result.Problem != null) AddAlert(null, "info", $"{o.Task.Key}: worktree cleaned up. {o.Result.Problem}");
                    }
                    else AddAlert(null, "warn", $"{o.Task.Key}: couldn't clean up its worktree. {o.Result.Problem}");
                }
                await Task.Run(() => { try { WorktreeArchive.Prune(retention, now); } catch { } });
                if (any) { reviewTasksSig = reviewFilesSig = reviewDiffSig = ""; RefreshTasks(); RefreshReview(); }
            }
            catch { }
            finally { autoCleaning = false; }
        }

        static readonly (int Days, string Label)[] RetentionChoices = { (7, "1 week"), (14, "2 weeks"), (30, "30 days"), (90, "90 days"), (365, "1 year"), (0, "Forever") };
        bool reviewCleanupReady;

        // The Auto-clean box and the archive retention menu at the top of the Review page.
        void InitReviewCleanup()
        {
            if (reviewCleanupReady) return;
            var settings = App.Config.Worktrees ??= new WorktreeSettings();
            ReviewAutoClean.IsChecked = settings.AutoClean;
            var choices = RetentionChoices.ToList();
            if (!choices.Any(c => c.Days == settings.ArchiveRetentionDays)) choices.Add((settings.ArchiveRetentionDays, settings.ArchiveRetentionDays + " days"));
            foreach (var (days, label) in choices.OrderBy(c => c.Days == 0 ? int.MaxValue : c.Days))
                ReviewRetention.Items.Add(new ComboBoxItem { Content = label, Tag = days, IsSelected = days == settings.ArchiveRetentionDays });
            reviewCleanupReady = true;
        }

        void ReviewAutoClean_Click(object sender, RoutedEventArgs e)
        {
            (App.Config.Worktrees ??= new WorktreeSettings()).AutoClean = ReviewAutoClean.IsChecked == true;
            try { App.Config.Save(); } catch { }
            if (ReviewAutoClean.IsChecked == true) nextAutoClean = DateTime.UtcNow;   // run on the next tick
        }

        void ReviewRetention_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!reviewCleanupReady || ReviewRetention.SelectedItem is not ComboBoxItem { Tag: int days }) return;
            var settings = App.Config.Worktrees ??= new WorktreeSettings();
            if (settings.ArchiveRetentionDays == days) return;
            settings.ArchiveRetentionDays = days;
            try { App.Config.Save(); } catch { }
            nextAutoClean = DateTime.UtcNow;
        }

        void ReviewOpenArchives_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(WorktreeArchive.Root);
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { WorktreeArchive.Root } });
            }
            catch { }
        }

        void ReviewOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            var folder = ReviewTask?.WorkFolder;
            if (!Directory.Exists(folder ?? "")) return;
            try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder } }); } catch { }
        }
    }
}
