using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SkreetOs
{
    // What a chat pane's status label asks for (ChatPane.StatusMenu.cs), done the same way as from the task's own menu:
    // moves follow the same rules and offer Undo, and merging or discarding still asks on the Review page.
    public partial class MainWindow
    {
        void PaneStatusAction(ChatPane pane, StatusAction action, TaskItem task)
        {
            switch (action)
            {
                case StatusAction.MoveToQa: MoveTaskTo(task.Id, TaskState.Qa); break;
                case StatusAction.MoveToResolved: MoveTaskTo(task.Id, TaskState.Resolved); break;   // offers Undo (MainWindow.TaskCare.cs)
                case StatusAction.ReviewChanges: OpenReview(task); break;
                case StatusAction.OpenTerminal: OpenTerminal(pane.CurrentFolder); break;
                case StatusAction.GoToTask: GoToTask(task); break;
            }
        }

        // Opens the Tasks page with the task's card in view and marked until the board is next redrawn. Cancelled and long
        // resolved tasks aren't on the board, so those open in the task queue's Completed list.
        void GoToTask(TaskItem task)
        {
            RefreshTasks();
            NavTasks_Click(null, null);
            Border OnBoard() => boardScrolls.Select(v => CardIn(v.Content as Panel, task.Id)).FirstOrDefault(c => c != null);
            bool onBoard = OnBoard() != null;
            if (!onBoard)
            {
                if (task.IsClosed) RailDoneTab.IsChecked = true; else RailFocusTab.IsChecked = true;
                railLastHover = DateTime.UtcNow;   // it slides back as if the mouse had just left it
                SetTaskRail(true);
                RenderRail();
            }
            // Once the page is laid out. Looked up again then, as the cards may have been redrawn.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var card = onBoard ? OnBoard() : CardIn(RailList, task.Id);
                if (card == null) { AddAlert(null, "info", $"{task.Key} is too far back to show in the task lists."); return; }
                card.BorderBrush = Res("AccentText");
                card.BringIntoView();
            }), DispatcherPriority.Loaded);
        }

        static Border CardIn(Panel list, long taskId) =>
            list?.Children.OfType<Border>().FirstOrDefault(c => c.Tag is TaskItem t && t.Id == taskId);
    }
}
