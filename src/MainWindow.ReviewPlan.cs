using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SkreetOs
{
    // "Open plan" on the Review page: the project's plan file (PlanFile.cs), rendered in place of the diff. Picking a task
    // or a file goes back to the diff. While it's open, the page's refresh tick picks up changes to the file.
    public partial class MainWindow
    {
        string reviewPlan;          // the open plan file, or null
        DateTime reviewPlanTime;    // its last write time when it was read
        int reviewPlanRequest;      // goes up with every open and close, so a slow search or read can't show an old plan

        async void ReviewOpenPlan_Click(object sender, RoutedEventArgs e)
        {
            var task = ReviewTask;
            var pane = panes.Contains(lastFocusedPane) ? lastFocusedPane : panes.Count > 0 ? panes[0] : null;
            var folder = task != null ? task.ProjectFolder : pane?.CurrentFolder;
            if (string.IsNullOrWhiteSpace(folder)) { ShowReviewMessage("Pick a task or open a chat pane first, so there's a project to look in.", error: true); return; }
            int request = ++reviewPlanRequest;
            // The task's worktree first (its agent may have changed the plan), then your checkout, each with its repository's root.
            string AgentsFolder() { try { return AgentFolder(task); } catch (WorktreeMissingException) { return null; } }
            var path = await Task.Run(() => PlanFile.Find(task == null ? new[] { folder, Git.RepoRoot(folder) }
                : new[] { AgentsFolder(), task.Worktree, folder, Git.RepoRoot(folder) }));
            if (request != reviewPlanRequest) return;
            if (path == null)
            {
                ShowReviewMessage($"No plan file found in {folder}. SkreetOs looks for PLAN.md there and in docs and .claude, then in their plans folders.", error: true);
                return;
            }
            ShowReviewMessage(null);
            reviewPlan = path;
            LoadReviewPlan(keepScroll: false);
        }

        void ReviewClosePlan_Click(object sender, RoutedEventArgs e) => CloseReviewPlan();

        void CloseReviewPlan()
        {
            reviewPlanRequest++;
            reviewPlan = null;
            ReviewPlanCard.Visibility = Visibility.Collapsed;
            ReviewDiffCard.Visibility = Visibility.Visible;
        }

        void RefreshReviewPlan()
        {
            if (reviewPlan == null) return;
            if (!File.Exists(reviewPlan)) { CloseReviewPlan(); ShowReviewMessage("The plan file is gone.", error: true); }
            else if (File.GetLastWriteTimeUtc(reviewPlan) != reviewPlanTime) LoadReviewPlan(keepScroll: true);
        }

        async void LoadReviewPlan(bool keepScroll)
        {
            var path = reviewPlan;
            int request = ++reviewPlanRequest;
            var time = File.GetLastWriteTimeUtc(path);
            string text;
            try { text = await Task.Run(() => PlanFile.Read(path)); }
            catch (Exception ex) { text = "Couldn't read the plan: " + ex.Message; time = default; }   // tried again on the next refresh
            if (request != reviewPlanRequest) return;
            reviewPlanTime = time;
            var offset = keepScroll ? ReviewPlanText.VerticalOffset : 0;
            ReviewPlanName.Text = path;
            ReviewPlanName.ToolTip = path;
            ReviewPlanText.DataContext = new ChatMessage { Role = "assistant", Speaker = "Plan", Text = text, ProjectFolder = Path.GetDirectoryName(path) };
            ReviewDiffCard.Visibility = Visibility.Collapsed;
            ReviewPlanCard.Visibility = Visibility.Visible;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => ReviewPlanText.ScrollToVerticalOffset(offset)));
        }
    }
}
