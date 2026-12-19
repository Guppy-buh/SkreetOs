using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SkreetOs
{
    // The context engine in a pane (ContextStore.cs, ContextCapture.cs): your saved facts go into each turn, and
    // lasting statements in what you type are offered as facts in a slim bar above the input. The bar never takes
    // the keyboard, and nothing is saved until you click Save.
    public partial class ChatPane
    {
        const int MaxQueuedFacts = 6;
        readonly List<FactSuggestion> factQueue = new();
        bool factEditing;
        static readonly HashSet<string> heldLogged = new();   // held-back lines already in the decision log
        string factProblem;   // why the shown suggestion couldn't be saved (cleared when it changes)

        // What this pane's facts are for: the folder whose project facts apply and the task it works on. A task agent
        // works in its own worktree, which is the task's project, not a new one. A pane opened in a task's worktree by
        // hand counts as working on that task too.
        public (string Folder, string Task) ContextScope()
        {
            string folder = Folder, task = null;
            try
            {
                var store = SkreetStore.Shared;
                if (store == null) return (folder, null);
                var norm = ContextStore.NormalizeFolder(Folder);
                bool Inside(string root) =>
                    norm != null && ContextStore.NormalizeFolder(root) is string r &&
                    (string.Equals(norm, r, StringComparison.OrdinalIgnoreCase) || norm.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
                var t = TaskId is long id ? store.GetTask(id) : null;
                t ??= store.TasksWithWorktrees().FirstOrDefault(x => x.Worktree != null && Inside(x.Worktree));
                if (t == null) return (folder, null);
                task = t.Key;
                if (t.Worktree != null && Inside(t.Worktree) && t.ProjectFolder != null) folder = t.ProjectFolder;
            }
            catch { }
            return (folder, task);
        }

        // The facts block for this turn, or null when the setting is off or there are no facts. Never holds up a launch.
        string ContextForTurn()
        {
            if (App.Config?.ContextInject != true) return null;
            try
            {
                var (folder, task) = ContextScope();
                var block = ContextStore.ForTarget(new ContextTarget(folder, task, Tool));
                foreach (var h in block.Held.Where(h => h.Unsafe))
                    lock (heldLogged)
                        if (heldLogged.Add(h.Scope + "\n" + h.Text))   // once per line per session, not on every turn
                            ContextStore.Log("held back", h.Scope, h.Reason.Replace("Held back: ", "Not sent: "));
                return block.Text == "" ? null : block.Text;
            }
            catch { return null; }
        }

        // Runs on the prompt you typed (never on replies, tool output or files). Reading it happens on the capture
        // queue's thread (ContextCapture.cs), so Send never waits; suggestions arrive in the bar when they're ready.
        void CaptureFacts(string typed)
        {
            if (App.Snapshot || App.Config?.ContextSuggest != true) return;
            var (folder, task) = ContextScope();
            ContextCapture.Warm(folder);   // background look at the folder's tools, for this and later suggestions
            CaptureQueue.Enqueue(typed, folder, task, found =>
            {
                if (paneClosed) return;   // the pane closed while its prompt waited in the queue
                Dispatcher.BeginInvoke(new Action(() => TakeSuggestions(found)));
            });
        }

        // Set when the pane is closed: suggestions still on their way are dropped, not shown or logged.
        volatile bool paneClosed;

        void TakeSuggestions(List<FactSuggestion> found)
        {
            if (paneClosed) return;
            foreach (var s in found)
            {
                var key = ContextStore.Normalize(s.Text);
                if (factQueue.Any(q => ContextStore.Normalize(q.Original) == key)) continue;
                // The bar holds a few at most: the oldest one waiting behind the shown one makes room, and the log says so.
                if (factQueue.Count >= MaxQueuedFacts)
                {
                    var old = factQueue[1];
                    factQueue.RemoveAt(1);
                    ContextStore.Log("dropped", old.Scope, "Too many suggestions were waiting, so the oldest one was skipped", old.Text);
                }
                factQueue.Add(s);
                ContextStore.Log("suggested", s.Scope, "Your prompt said “" + s.Trigger + "”", s.Text);
            }
            ShowFact();
        }

        // Shows the first queued suggestion, or hides the bar when there is none. Never moves focus.
        void ShowFact()
        {
            if (factQueue.Count == 0)
            {
                CloseFactEdit();
                FactBar.Visibility = Visibility.Collapsed;
                return;
            }
            var s = factQueue[0];
            if (!factEditing) FactText.Text = s.Text;
            FactText.ToolTip = s.Text + "\n\nClick to edit before saving";
            // A refusal (e.g. it looks like a secret) shows here until you edit, switch or move on, so a turn's status can't hide it.
            FactCount.Text = factProblem != null ? "Not saved" : factQueue.Count > 1 ? $"1 of {factQueue.Count}" : "";
            FactCount.Foreground = (Brush)FindResource(factProblem != null ? "Warning" : "Faint");
            FactCount.ToolTip = factProblem;
            FactCount.Visibility = FactCount.Text != "" ? Visibility.Visible : Visibility.Collapsed;
            bool hasProject = ContextStore.ProjectPath(s.Folder) != null;
            bool hasTask = s.Task != null;
            if (!hasProject && s.Scope == FactScope.Project) s.Scope = FactScope.User;
            if (!hasTask && s.Scope == FactScope.Task) s.Scope = FactScope.User;
            FactProjectBtn.IsEnabled = hasProject;
            FactProjectBtn.ToolTip = hasProject ? "Save it for chats in " + s.Folder : null;
            FactTaskBtn.Visibility = hasTask ? Visibility.Visible : Visibility.Collapsed;
            FactTaskBtn.ToolTip = hasTask ? "Save it for chats working on " + s.Task : null;
            MarkScope(FactUserBtn, s.Scope == FactScope.User);
            MarkScope(FactProjectBtn, s.Scope == FactScope.Project);
            MarkScope(FactTaskBtn, s.Scope == FactScope.Task);
            FactBar.Visibility = Visibility.Visible;
        }

        void MarkScope(Button b, bool on)
        {
            b.Foreground = (Brush)FindResource(on ? "Text" : "Faint");
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        void FactScope_Click(object sender, RoutedEventArgs e)
        {
            if (factQueue.Count == 0) return;
            factQueue[0].Scope = ((sender as FrameworkElement)?.Tag as string) switch
            {
                "project" => FactScope.Project,
                "task" => FactScope.Task,
                _ => FactScope.User
            };
            factProblem = null;
            ShowFact();
        }

        void FactSave_Click(object sender, RoutedEventArgs e)
        {
            if (factQueue.Count == 0) return;
            bool hadFocus = FactBar.IsKeyboardFocusWithin;
            var s = factQueue[0];
            if (factEditing) KeepFactEdit();
            var why = ContextStore.Append(s.Scope, s.Scope == FactScope.Task ? s.Task : s.Folder, s.Text, "You clicked Save in a chat pane",
                                          s.Folder, s.Task);
            factProblem = null;
            if (why == null || ContextStore.IsAlreadySaved(why))
            {
                factQueue.RemoveAt(0);
                StatusText.Text = why ?? "Saved as a fact (" + (s.Scope == FactScope.User ? "About me" : s.Scope == FactScope.Task ? s.Task : "this project") + "). New chats will get it.";
            }
            else { factProblem = why; StatusText.Text = why; }   // e.g. it looks like a secret: it stays so you can edit or dismiss it
            ShowFact();
            if (hadFocus) Input.Focus();
        }

        void FactDismiss_Click(object sender, RoutedEventArgs e)
        {
            if (factQueue.Count == 0) return;
            bool hadFocus = FactBar.IsKeyboardFocusWithin;
            var s = factQueue[0];
            CloseFactEdit();
            factQueue.RemoveAt(0);
            factProblem = null;
            ContextStore.Dismiss(s.Scope, s.Original);
            ShowFact();
            if (hadFocus) Input.Focus();
        }

        // ---------------- editing the suggestion ----------------
        void FactText_Click(object sender, MouseButtonEventArgs e)
        {
            if (factQueue.Count == 0 || factEditing) return;
            factEditing = true;
            FactEdit.Text = factQueue[0].Text;
            FactText.Visibility = Visibility.Collapsed;
            FactEdit.Visibility = Visibility.Visible;
            // You clicked to edit, so the box takes the keyboard (once it's laid out).
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (factEditing && FactEdit.Focus()) FactEdit.CaretIndex = FactEdit.Text.Length;
            }));
            e.Handled = true;
        }

        void FactEdit_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { KeepFactEdit(); e.Handled = true; Input.Focus(); }
            else if (e.Key == Key.Escape) { CloseFactEdit(); e.Handled = true; Input.Focus(); }
        }

        void FactEdit_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (e.NewFocus is MenuItem || e.NewFocus is ContextMenu) return;
            if (factEditing) KeepFactEdit();
        }

        // Keeps the edited text (an empty box keeps the old text) and shows it.
        void KeepFactEdit()
        {
            if (!factEditing) return;
            var text = ContextStore.CleanFact(FactEdit.Text);
            if (factQueue.Count > 0 && text != "" && text != factQueue[0].Text) { factQueue[0].Text = text; factProblem = null; }
            CloseFactEdit();
            ShowFact();
        }

        void CloseFactEdit()
        {
            if (!factEditing) return;
            factEditing = false;   // first, so hiding the box (which moves focus) doesn't keep it again
            FactEdit.Visibility = Visibility.Collapsed;
            FactText.Visibility = Visibility.Visible;
            if (factQueue.Count > 0) { FactText.Text = factQueue[0].Text; FactText.ToolTip = factQueue[0].Text + "\n\nClick to edit before saving"; }
        }
    }
}
