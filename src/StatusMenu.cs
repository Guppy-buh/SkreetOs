using System.Collections.Generic;

namespace SkreetOs
{
    public enum StatusAction { Stop, MoveToQa, MoveToResolved, ReviewChanges, OpenTerminal, GoToTask }

    // Which actions a chat pane's status label offers (ChatPane.StatusMenu.cs). No UI and no files, so tests cover every state.
    public static class StatusMenu
    {
        // task: the status of the task this pane's agent works on, or null when it isn't a task's agent.
        // While a turn runs, here or in another pane on the same task (taskBusy), the task can't be moved from here: it would
        // be marked done under a working agent, and a clean finish moves it to QA anyway.
        public static List<StatusAction> For(bool busy, bool stopping, TaskState? task, bool hasWorktree, bool hasFolder, bool taskBusy = false)
        {
            var list = new List<StatusAction>();
            if (busy && !stopping) list.Add(StatusAction.Stop);
            if (!busy && !taskBusy && task is TaskState from)
            {
                if (Domain.CanMove(from, TaskState.Qa, byUser: true)) list.Add(StatusAction.MoveToQa);
                if (Domain.CanMove(from, TaskState.Resolved, byUser: true)) list.Add(StatusAction.MoveToResolved);
            }
            if (task != null && hasWorktree) list.Add(StatusAction.ReviewChanges);
            if (hasFolder) list.Add(StatusAction.OpenTerminal);
            if (task != null) list.Add(StatusAction.GoToTask);
            return list;
        }

        public static string Label(StatusAction a) => a switch
        {
            StatusAction.Stop => "Stop",
            StatusAction.MoveToQa => "Move to QA",
            StatusAction.MoveToResolved => "Move to Resolved",
            StatusAction.ReviewChanges => "Review changes",
            StatusAction.OpenTerminal => "Open terminal",
            _ => "Go to task"
        };
    }
}
