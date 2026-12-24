using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace SkreetOs
{
    // "Waits on" in the New task sheet: the tasks of the same project that a new task waits for. For a task that's there already it's in the
    // task's own menu, and a task for the hub gets none: this PC can't choose among the hub's.
    public partial class NewTaskSheet
    {
        List<long> waitsOn = new();   // what you ticked. Of another project once the folder changes: then it doesn't count, but comes back with the folder
        Popup waitsPopup;

        string waitsShown;            // what the row was last worked out for: this is asked at every key you press

        void OpenWaits() => (waitsOn, waitsShown) = (new(), null);

        void UpdateWaits()
        {
            var now = $"{forTask?.Id}|{OnHub}|{SkreetStore.Shared != null}|{FolderBox.Text}|{string.Join(",", waitsOn)}";
            if (now == waitsShown) return;
            waitsShown = now;
            WaitsRow.Visibility = forTask == null && !OnHub && SkreetStore.Shared != null ? Visibility.Visible : Visibility.Collapsed;
            var here = WaitingTasks(WaitsHere());
            WaitsText.Text = here.Count == 0 ? "Nothing" : string.Join(", ", here.Select(t => t.Key));
        }

        // The ticked tasks in the project of the folder, or null.
        List<long> WaitsHere(bool orThrow = false)
        {
            if (waitsOn.Count == 0) return null;
            string folder;
            try { folder = Platform.TrimEnd(Path.GetFullPath((FolderBox.Text ?? "").Trim().Trim('"'))); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }   // half typed
            var here = WaitingTasks(waitsOn, orThrow).Where(t => string.Equals(t.ProjectFolder, folder, StringComparison.OrdinalIgnoreCase)).Select(t => t.Id).ToList();
            return here.Count == 0 ? null : here;
        }

        // orThrow: before a task is made with them. Else a read that fails shows fewer, until the next look.
        static List<TaskItem> WaitingTasks(IReadOnlyList<long> ids, bool orThrow = false)
        {
            var tasks = new List<TaskItem>();
            if (orThrow && ids?.Count > 0)
                return ids.Select((SkreetStore.Shared ?? throw new InvalidOperationException("The task database is unavailable.")).GetTask).Where(t => t != null).ToList();
            if (ids != null) SkreetStore.Try(s => tasks.AddRange(ids.Select(s.GetTask).Where(t => t != null)));
            return tasks;
        }

        // Why an agent shouldn't start on it now, or null. target: a task that's there already; else a new one that waits on `on`.
        static string WaitingProblem(TaskItem target, IReadOnlyList<long> on)
        {
            if (target == null) return TaskDependencies.Problem(null, WaitingTasks(on).Where(t => t.Status != TaskState.Resolved).Select(TaskLink.Of).ToList());
            string why = null;
            SkreetStore.Try(s => why = TaskDependencies.Problem(s.GetTask(target.Id)));
            return why;
        }

        void Waits_Click(object sender, RoutedEventArgs e)
        {
            if (waitsPopup != null || SkreetStore.Shared is not SkreetStore store) return;
            List<WaitsOnPicker.Choice> choices;
            try { choices = WaitsOnPicker.Choices(store, (FolderBox.Text ?? "").Trim().Trim('"'), null, WaitsHere() ?? new()); }
            catch (InvalidOperationException ex) { ShowProblem("SkreetOs couldn't read its tasks: " + ex.Message); return; }
            waitsPopup = WaitsOnPicker.Open(WaitsBtn, choices,
                (id, on) => { waitsOn = on ? waitsOn.Append(id).Distinct().ToList() : waitsOn.Where(x => x != id).ToList(); UpdateWaits(); return null; },
                () => { waitsPopup = null; if (IsOpen) WaitsBtn.Focus(); });
        }
    }
}
