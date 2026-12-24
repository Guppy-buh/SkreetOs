using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SkreetOs
{
    // The status label in the header is a button: click, right-click, Enter, Space or the menu key open what you can do with
    // this pane right now (StatusMenu.cs). The pane stops its own turn; MainWindow.StatusMenu.cs does the rest.
    public partial class ChatPane
    {
        public event Action<ChatPane, StatusAction, TaskItem> StatusActionRequested;   // the task is null when the pane has none
        public Func<long, bool> TaskBusy { get; set; }   // is any pane working on this task? Set by MainWindow (WirePane)

        void Pill_Click(object sender, RoutedEventArgs e) => OpenStatusMenu();

        // Right-click, the menu key and Shift+F10. Handled, so the header's Rename menu doesn't open as well.
        void Pill_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            e.Handled = true;
            OpenStatusMenu();
        }

        void OpenStatusMenu() => Show(Pill, BuildStatusMenu(), PlacementMode.Bottom);

        List<StatusAction> StatusActions(out TaskItem task)
        {
            TaskItem found = null;
            if (TaskId is long id) SkreetStore.Try(s => found = s.GetTask(id));
            task = found;
            return StatusMenu.For(Busy, stopping, found?.Status, found?.Worktree != null, Directory.Exists(CurrentFolder ?? ""),
                found != null && TaskBusy?.Invoke(found.Id) == true);
        }

        internal ContextMenu BuildStatusMenu()
        {
            var menu = new ContextMenu { MinWidth = 180 };
            System.Windows.Automation.AutomationProperties.SetName(menu, "Status actions");
            foreach (var action in StatusActions(out var task))
                menu.Items.Add(Item(StatusMenu.Label(action), () => RunStatusAction(action, task?.Id),
                    gesture: action == StatusAction.GoToTask ? task.Key : null,
                    tip: action switch
                    {
                        StatusAction.Stop => "Stop this turn and return unsent prompts to the editor",
                        StatusAction.OpenTerminal => "In " + CurrentFolder,
                        StatusAction.GoToTask => task.Title,
                        _ => null
                    }));
            if (menu.Items.Count == 0) menu.Items.Add(Item("Nothing to do here right now", enabled: false));
            return menu;
        }

        // Checked again: a menu can stay open while the turn ends, or while the task is moved or cleaned up elsewhere.
        void RunStatusAction(StatusAction action, long? taskId)
        {
            if (!StatusActions(out var task).Contains(action) || (action is not (StatusAction.Stop or StatusAction.OpenTerminal) && task?.Id != taskId))
            {
                StatusText.Text = $"\"{StatusMenu.Label(action)}\" doesn't apply any more: this chat or its task has changed.";
                return;
            }
            if (action == StatusAction.Stop) Stop();
            else StatusActionRequested?.Invoke(this, action, task);
        }
    }
}
