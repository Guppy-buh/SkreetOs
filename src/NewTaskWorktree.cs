using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SkreetOs
{
    // The New task sheet's worktree box: on for a git folder, off and disabled (with the reason) for one that can't have a worktree,
    // and looked at again when the folder changes. What you pick yourself wins for as long as the sheet is open, and in its draft.
    // Also the way out for a task whose worktree folder is gone: restore it, or choose the project folder.
    public partial class NewTaskSheet
    {
        const string OwnWorktreeText = "Work in its own git worktree (review and merge it after)";
        bool? ownWorktree;                          // what you picked, or null
        (string Folder, string Problem)? looked;    // the last folder that was looked at, and why it can't have one
        int lookTurn;                               // goes up with each look, so a slow one can't answer for another folder
        string looking;                             // the folder being looked at now
        DispatcherTimer lookSoon;                   // while you type a folder

        TaskItem WorktreeTarget => forTask ?? (Routing ? routed : null);
        string WorktreeFolder => WorktreeTarget?.ProjectFolder ?? (FolderBox.Text ?? "").Trim().Trim('"');

        void OpenWorktree()
        {
            ownWorktree = null;
            looked = null;
            looking = null;
            lookTurn++;
            ProjectCheck.IsChecked = false;
        }

        void Worktree_Click(object sender, RoutedEventArgs e) => ownWorktree = WorktreeCheck.IsChecked == true;

        void Project_Checked(object sender, RoutedEventArgs e) { if (ready) RestoreCheck.IsChecked = false; }

        void Folder_Changed(object sender, TextChangedEventArgs e)
        {
            if (!ready) return;
            lookTurn++;   // an answer still on its way is for the old folder
            looking = null;
            if (lookSoon == null)
            {
                lookSoon = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                lookSoon.Tick += (_, _) => { lookSoon.Stop(); if (IsOpen) { UpdateWorktree(); UpdateWaits(); } };
            }
            lookSoon.Stop();
            lookSoon.Start();
        }

        void UpdateWorktree()
        {
            var target = WorktreeTarget;
            bool gone = TaskWorktrees.IsMissing(target);
            ProjectCheck.Visibility = gone && forTask != null ? Visibility.Visible : Visibility.Collapsed;
            if (target?.Worktree != null)
            {
                WorktreeCheck.IsEnabled = false;
                WorktreeCheck.IsChecked = !gone;
                WorktreeText.Text = gone ? "Its worktree folder is missing" : "Works in its worktree on " + target.Branch;
                return;
            }
            if (archive != null && RestoreCheck.IsChecked == true)
            {
                WorktreeCheck.IsEnabled = false;
                WorktreeCheck.IsChecked = false;
                WorktreeText.Text = OwnWorktreeText;
                return;
            }
            if (looked is not var (folder, problem) || folder != WorktreeFolder) { Look(); return; }
            bool can = problem == null || TaskWorktrees.Unsure(problem);   // not sure: it stays on, and going without is yours to say
            WorktreeCheck.IsEnabled = can;
            // A task whose agents have worked in the project folder goes on there, unless you say otherwise.
            WorktreeCheck.IsChecked = can && (ownWorktree ?? (target == null || target.Agents.Count == 0));
            WorktreeText.Text = problem == null ? OwnWorktreeText : "Work in its own git worktree. " + problem;
        }

        async void Look()
        {
            var folder = WorktreeFolder;
            if (looking == folder) return;   // drawn again meanwhile (you're typing the prompt)
            looking = folder;
            int turn = ++lookTurn;
            WorktreeCheck.IsEnabled = false;
            WorktreeText.Text = "Work in its own git worktree (checking the folder…)";
            string problem;
            try { problem = await Task.Run(() => TaskWorktrees.Look(folder).Problem); }
            catch (Exception ex) { problem = "That folder couldn't be checked: " + ex.Message; }
            if (turn != lookTurn) return;
            looking = null;
            looked = (folder, problem);
            UpdateWorktree();
        }

        // For Submit, right after typing a folder: waits a moment for the answer.
        bool KnowsWorktree()
        {
            var folder = WorktreeFolder;
            if (WorktreeTarget?.Worktree == null && !(archive != null && RestoreCheck.IsChecked == true) && looked?.Folder != folder)
            {
                var look = Task.Run(() => TaskWorktrees.Look(folder).Problem);
                try { if (!look.Wait(TimeSpan.FromSeconds(5))) return false; }
                catch (AggregateException) { return false; }
                lookTurn++;
                looking = null;
                looked = (folder, look.Result);
            }
            UpdateWorktree();
            return true;
        }

        // Why it can't be submitted as it is: the task's worktree is gone and you haven't said what to do instead. Null = go on.
        string MissingWorktree(TaskItem target)
        {
            if (!TaskWorktrees.IsMissing(target)) return null;
            if (forTask == null) return TaskWorktrees.Problem(target);
            if (ProjectCheck.IsChecked == true || archive != null && RestoreCheck.IsChecked == true) return null;
            return $"{target.Key}'s worktree folder is missing. " + (archive != null ? "Restore it, or choose the project folder." : "There's no archive to restore, so choose the project folder if its agent may work there.");
        }
    }
}
