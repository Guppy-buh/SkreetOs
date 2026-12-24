using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SkreetOs
{
    // Looking after finished tasks: Undo after completing one, the offer to restore a reopened task's archived worktree
    // (WorktreeRestore.cs), and the task cleaner on the Tasks page (TaskCleaner.cs). Undo and restore offers are rows in
    // a strip above the status bar (TaskNotices), so they show on every page.
    public partial class MainWindow
    {
        sealed class TaskNotice
        {
            public TaskUndo Undo;                    // an undo row, or
            public long TaskId;                      // a restore offer for this task
            public WorktreeArchive.Summary Archive;
            public string Text;
            public string Problem;
            public bool Working;
            public DateTime? ExpiresUtc;
        }

        readonly List<TaskNotice> notices = new();
        string noticesSig = "";
        static readonly TimeSpan UndoFor = TimeSpan.FromMinutes(10);   // well inside auto-clean's hour, so the worktree is still there

        // ---------------- moving a task ----------------
        // Every move you (or the orchestrator) make goes through here: closing one offers Undo, reopening one offers its
        // archived worktree back.
        bool MoveTaskWithCare(long id, TaskState to, bool byUser)
        {
            TaskItem before = null;
            SkreetStore.Try(s => before = s.GetTask(id));
            if (before == null) return false;
            if (!before.IsClosed && Domain.IsClosed(to))
            {
                TaskUndo undo = null;
                SkreetStore.Try(s => undo = s.CloseTask(id, to, byUser));
                OfferUndo(undo);
                return undo != null;
            }
            bool moved = false;
            SkreetStore.Try(s => moved = s.MoveTask(id, to, byUser));
            if (moved && before.IsClosed) OfferRestore(id);
            return moved;
        }

        void OfferUndo(TaskUndo undo, string note = null)
        {
            if (undo == null) return;
            notices.RemoveAll(n => n.Undo?.TaskId == undo.TaskId);
            notices.Add(new TaskNotice
            {
                Undo = undo, ExpiresUtc = DateTime.UtcNow + UndoFor,
                Text = $"{undo.Key} {(undo.To == TaskState.Resolved ? "completed" : "cancelled")} · {undo.Title}" + (note != null ? " · " + note : "")
            });
            while (notices.Count(n => n.Undo != null) > 3) notices.Remove(notices.First(n => n.Undo != null));
            RenderNotices();
        }

        void UndoClose(TaskNotice n)
        {
            bool undone = false;
            SkreetStore.Try(s => undone = s.UndoClose(n.Undo));
            notices.Remove(n);
            if (!undone) AddAlert(null, "info", $"{n.Undo.Key} has been moved since, so there was nothing to undo.");
            else OfferRestore(n.Undo.TaskId);   // in case its worktree was archived meanwhile
            RefreshTasks();
        }

        // ---------------- restoring an archived worktree ----------------
        // Looks for the task's archive off the UI thread, and offers it if there's work in it.
        async void OfferRestore(long id)
        {
            try
            {
                TaskItem t = null;
                SkreetStore.Try(s => t = s.GetTask(id));
                if (t == null || t.IsClosed || t.Worktree != null && !TaskWorktrees.IsMissing(t) || !Git.Available) return;
                var found = await Task.Run(() => WorktreeArchive.Find(t.Key, t.ProjectFolder));
                if (found != null) ShowRestoreOffer(t, found);
            }
            catch { }   // the task's menu still has it
        }

        TaskNotice ShowRestoreOffer(TaskItem t, WorktreeArchive.Summary archive)
        {
            var old = notices.FirstOrDefault(n => n.Archive != null && n.TaskId == t.Id);
            if (old != null && (old.Working || old.Archive.Path == archive.Path)) return old;
            if (old != null) notices.Remove(old);
            var notice = new TaskNotice { TaskId = t.Id, Archive = archive, Text = $"{t.Key}{(t.Worktree != null ? "'s worktree folder is missing" : " is open again")}. Its archived worktree has {archive.Contents}." };
            notices.Add(notice);
            RenderNotices();
            return notice;
        }

        async void RestoreFromNotice(TaskNotice n)
        {
            if (n.Working) return;
            TaskItem t = null;
            SkreetStore.Try(s => t = s.GetTask(n.TaskId));
            if (t == null) { notices.Remove(n); RenderNotices(); return; }
            if (Launching(t)) { n.Problem = "An agent is being started on this task. Try again when that's done."; RenderNotices(); return; }
            n.Working = true; n.Problem = null;
            RenderNotices();
            WorktreeArchive.RestoreResult r;
            try { var store = LaunchStore(); r = await Task.Run(() => WorktreeArchive.RestoreTask(store, t, n.Archive.Path)); }
            catch (Exception ex) { r = new(null, null, null, null, ex.Message); }
            n.Working = false;
            if (r.Ok)
            {
                notices.Remove(n);
                AddAlert(null, "info", $"{t.Key}: worktree restored on {r.Branch}, with {n.Archive.Contents}.");
            }
            else n.Problem = r.Problem;
            reviewTasksSig = "";
            RenderNotices();
            RefreshTasks();
            RefreshReview();
        }

        // For New task's "Restore its archived worktree" (MakeLaunchWorktree). Throws, so a failure fails the launch.
        async Task RestoreForLaunch(SkreetStore store, TaskItem t, string archive)
        {
            var r = await Task.Run(() => WorktreeArchive.RestoreTask(store, t, archive));
            if (!r.Ok) throw new InvalidOperationException(r.Problem);
            RefreshTasks();   // the offer, if one is showing, goes with it
        }

        // Why no agent can start on a task right now (FileLaunch), or null: its worktree is being removed or put back, so the
        // agent would lose its work or start in your own checkout.
        long? cleaningTask;
        string WorktreeBusy(long id) =>
            cleaningTask == id ? "Its worktree is being archived. Try again when that's done."
            : notices.Any(n => n.Working && n.TaskId == id) ? "Its archived worktree is being restored. Try again when that's done." : null;

        // From the task's menu: its worktree folder is gone, and you want its agents in the project folder from now on.
        void ChooseProjectFolder(TaskItem t)
        {
            if ((WorktreeBusy(t.Id) ?? (Launching(t) ? "An agent is being started on this task. Try again when that's done." : null)) is string wait) { AddAlert(null, "info", $"{t.Key}: {wait}"); return; }
            bool done = false;
            SkreetStore.Try(s => done = TaskWorktrees.UseProjectFolder(s, t.Id));
            AddAlert(null, "info", done ? $"{t.Key} works in its project folder now. Its branch {t.Branch} is kept." : $"{t.Key}: nothing was changed. Its worktree may be back.");
            reviewTasksSig = "";
            RefreshTasks();
            RefreshReview();
        }

        bool Launching(TaskItem t) => Launching(t.Id);
        bool Launching(long id) =>
            launches?.Jobs.Any(j => (j.TaskId ?? j.Request.TaskId) == id && j.State is LaunchState.Queued or LaunchState.MakingWorktree or LaunchState.Launching) == true;

        // ---------------- the strip ----------------
        // Every second (TickTasks) and after each change.
        void RenderNotices()
        {
            var now = DateTime.UtcNow;
            // An offer ends once its task has a worktree again, or is closed again.
            notices.RemoveAll(n => n.ExpiresUtc < now
                || (n.Archive != null && !n.Working && openTasks.Concat(closedTasks).FirstOrDefault(t => t.Id == n.TaskId) is TaskItem t && (t.Worktree != null && !TaskWorktrees.IsMissing(t) || t.IsClosed)));
            var sig = string.Join("|", notices.Select(n => $"{n.Undo?.ClosedAt}/{n.TaskId}/{n.Text}/{n.Problem}/{n.Working}"));
            if (sig == noticesSig) return;
            noticesSig = sig;
            TaskNotices.Children.Clear();
            foreach (var n in notices) TaskNotices.Children.Add(NoticeRow(n));
            TaskNotices.Visibility = notices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        Border NoticeRow(TaskNotice n)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            void Dismiss() { notices.Remove(n); RenderNotices(); }
            if (n.Undo != null)
            {
                buttons.Children.Add(CareButton("Undo", $"Put {n.Undo.Key} back in {StatusName(n.Undo.From)}", () => UndoClose(n)));
                buttons.Children.Add(CareButton("Dismiss", null, Dismiss, quiet: true));
            }
            else
            {
                buttons.Children.Add(CareButton(n.Working ? "Restoring…" : n.Problem != null ? "Try again" : "Restore worktree",
                    "Makes a new folder and puts the saved work in it. Nothing you have now is changed, and the archive is kept.", () => RestoreFromNotice(n), enabled: !n.Working));
                buttons.Children.Add(CareButton("Not now", "You can still do this from the task's right-click menu", Dismiss, quiet: true, enabled: !n.Working));
            }
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = n.Text, FontSize = 12, Foreground = Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = n.Text });
            if (n.Problem != null) text.Children.Add(new TextBlock { Text = n.Problem, FontSize = 12, Foreground = Res("Danger"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            return CareRow(text, buttons, n.Text);
        }

        Button CareButton(string label, string tip, Action click, bool quiet = false, bool enabled = true)
        {
            var b = new Button { Content = label, Padding = new Thickness(10, 2, 10, 3), Margin = new Thickness(6, 0, 0, 0), FontSize = 12, ToolTip = tip, IsEnabled = enabled };
            if (quiet) b.Style = (Style)FindResource("Quiet");
            b.Click += (s, e) => { e.Handled = true; click(); };
            return b;
        }

        Border CareRow(UIElement text, UIElement buttons, string name)
        {
            var line = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            line.Children.Add(buttons);
            line.Children.Add(text);
            var row = new Border
            {
                Background = Res("Card"), BorderBrush = Res("SurfaceLine"), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 6, 8, 6), Margin = new Thickness(0, 0, 0, 4), Child = line
            };
            row.SetResourceReference(Border.CornerRadiusProperty, "Radius");
            AutomationProperties.SetName(row, name);
            return row;
        }

        // ---------------- task cleaner ----------------
        List<CleanSuggestion> cleanups = new();
        DateTime cleanerLookedUtc;
        bool cleanerBusy, cleanerOpen, cleaning;
        string cleanerMessage;

        CleanSuggestion SuggestFor(TaskItem t, WorktreeWork work) =>
            TaskCleaner.Suggest(t, work, busy: Launching(t) || panes.Any(p => p.Busy && p.TaskId == t.Id), inUse: WorktreeUser(t) != null,
                needsYou: needsYou.Any(n => n.TaskId == t.Id), autoClean: (App.Config.Worktrees ??= new WorktreeSettings()).AutoClean, DateTime.UtcNow);

        static string SkipStamp(TaskItem t) => $"{t.Status}/{SqliteDb.Iso(t.UpdatedUtc)}";

        // Looks again every minute while the Tasks page is open, and right after anything changes (force).
        async void RefreshCleaner(bool force = false)
        {
            if (cleanerBusy || !TasksTab.IsSelected || (!force && DateTime.UtcNow - cleanerLookedUtc < TimeSpan.FromMinutes(1))) return;
            cleanerBusy = true;
            try
            {
                List<TaskItem> finished = new();
                SkreetStore.Try(s => finished = s.ListTasks(false).Where(t => t.Status == TaskState.Qa).Concat(s.TasksWithWorktrees().Where(t => t.IsClosed)).ToList());
                var work = await Task.Run(() => finished.ToDictionary(t => t.Id, TaskCleaner.Look));
                var skipped = App.Config.Tasks.CleanerSkipped ??= new();
                cleanups = finished.Where(t => !(skipped.TryGetValue(t.Key, out var stamp) && stamp == SkipStamp(t)))
                                   .Select(t => SuggestFor(t, work[t.Id])).Where(c => c != null).ToList();
                cleanerLookedUtc = DateTime.UtcNow;
            }
            catch (Exception ex) { cleanerMessage = "Couldn't look for finished tasks: " + ex.Message; }
            finally { cleanerBusy = false; }
            RenderCleaner();
        }

        void CleanerToggle_Click(object sender, RoutedEventArgs e)
        {
            cleanerOpen = !cleanerOpen;
            cleanerMessage = null;
            RenderCleaner();
            if (cleanerOpen) RefreshCleaner(force: true);
        }

        void OpenCleaner()
        {
            NavTasks_Click(null, null);
            cleanerOpen = true;
            RenderCleaner();
            RefreshCleaner(force: true);
        }

        void RenderCleaner()
        {
            CleanerBtn.Content = cleanups.Count > 0 ? $"Clean up  {cleanups.Count}" : "Clean up";
            CleanerPanel.Visibility = cleanerOpen ? Visibility.Visible : Visibility.Collapsed;
            if (!cleanerOpen) return;
            CleanerRows.Children.Clear();
            CleanerNote.Text = cleanerMessage ?? (cleanups.Count == 0 ? "Nothing to clean up. Tasks that look finished are suggested here."
                : "These look finished. Nothing happens until you click.");
            foreach (var c in cleanups)
            {
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = $"{c.Task.Key} · {c.Task.Title}", FontSize = 13, Foreground = Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = TaskTip(c.Task) });
                text.Children.Add(new TextBlock { Text = c.Reason, FontSize = 12, Foreground = Res("Muted"), TextWrapping = TextWrapping.Wrap });
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                buttons.Children.Add(c.Action == CleanAction.Complete
                    ? CareButton("Complete", "Moves it to Resolved. You can undo this.", () => DoCleanup(c), enabled: !cleaning)
                    : CareButton("Archive", "Saves the worktree's commits, edits and new files in an archive, then removes its folder. Files git ignores (like .env or build output) aren't kept. It" + (c.Task.IsClosed ? " stays closed." : " then resolves the task.") + " Reopening the task offers to restore it.",
                        () => DoCleanup(c), enabled: !cleaning));
                buttons.Children.Add(CareButton("Keep", "Leave it as it is. It's only suggested again if the task changes.", () => KeepTask(c), quiet: true, enabled: !cleaning));
                CleanerRows.Children.Add(CareRow(text, buttons, $"{c.Task.Key}: {c.Reason}"));
            }
        }

        void KeepTask(CleanSuggestion c)
        {
            var skipped = App.Config.Tasks.CleanerSkipped ??= new();
            skipped[c.Task.Key] = SkipStamp(c.Task);
            // Forget tasks that are neither open nor holding a worktree any more.
            var known = openTasks.Concat(closedTasks.Where(t => t.Worktree != null)).Select(t => t.Key).Append(c.Task.Key).ToHashSet();
            foreach (var gone in skipped.Keys.Where(k => !known.Contains(k)).ToList()) skipped.Remove(gone);
            try { App.Config.Save(); } catch { }
            cleanups.Remove(c);
            RenderCleaner();
        }

        // You clicked a suggestion. It's checked again first: the task may have changed since it was suggested.
        async void DoCleanup(CleanSuggestion c)
        {
            if (cleaning) return;
            if (autoCleaning || reviewActing) { cleanerMessage = "Another worktree is being cleaned up. Try again in a moment."; RenderCleaner(); return; }
            cleaning = autoCleaning = true;   // auto-clean waits meanwhile
            cleanerMessage = null;
            RenderCleaner();
            try
            {
                TaskItem t = null;
                SkreetStore.Try(s => t = s.GetTask(c.Task.Id));
                var work = t == null ? WorktreeWork.Unknown : await Task.Run(() => TaskCleaner.Look(t));
                if (t == null || SuggestFor(t, work)?.Action != c.Action) { cleanerMessage = $"{c.Task.Key} has changed since it was suggested, so it was left alone."; return; }
                if (c.Action == CleanAction.Archive)
                {
                    cleaningTask = t.Id;   // no agent starts on it until this is done
                    var r = (await Task.Run(() => janitor.Clean(t, DateTime.UtcNow))).Result;
                    if (!r.Removed) { cleanerMessage = $"{t.Key}: couldn't archive its worktree. {r.Problem}"; return; }
                    bool cleared = false;
                    SkreetStore.Try(s => cleared = s.ClearWorktree(t.Id, t.Worktree));
                    if (!cleared) { cleanerMessage = $"{t.Key}'s worktree is archived in {r.Archive}, but the task couldn't be updated, so it was left open."; return; }
                    cleanerMessage = $"{t.Key}'s worktree is archived." + (r.Problem != null ? " " + r.Problem : "");
                }
                if (!t.IsClosed && !MoveTaskWithCare(t.Id, TaskState.Resolved, byUser: true)) cleanerMessage = $"{t.Key} couldn't be completed.";
            }
            catch (Exception ex) { cleanerMessage = $"{c.Task.Key}: {ex.Message}"; }
            finally
            {
                cleaning = autoCleaning = false;
                cleaningTask = null;
                cleanups.Remove(c);
                reviewTasksSig = "";
                RefreshTasks();
                RenderCleaner();
                RefreshCleaner(force: true);
            }
        }
    }
}
