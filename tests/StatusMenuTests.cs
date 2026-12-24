using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SkreetOs;

// The menu on a chat pane's status label: which actions it offers in each state (StatusMenu.cs), and that a real pane's
// label opens it, reads well to a screen reader and follows every theme (ChatPane.StatusMenu.cs).
static class StatusMenuTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Status menu: " + message);
    }

    const StatusAction Stop = StatusAction.Stop, Qa = StatusAction.MoveToQa, Done = StatusAction.MoveToResolved,
        Review = StatusAction.ReviewChanges, Term = StatusAction.OpenTerminal, Go = StatusAction.GoToTask;

    // Written out by hand, not worked out from the rules.
    public static void Run()
    {
        void Is(string state, List<StatusAction> got, params StatusAction[] want) =>
            Check(got.SequenceEqual(want), $"{state}: expected [{string.Join(", ", want)}] but got [{string.Join(", ", got)}]");

        // No task
        Is("idle chat", StatusMenu.For(false, false, null, false, true), Term);
        Is("working chat", StatusMenu.For(true, false, null, false, true), Stop, Term);
        Is("stopping chat", StatusMenu.For(true, true, null, false, true), Term);
        Is("idle chat, folder gone", StatusMenu.For(false, false, null, false, false));
        Is("a worktree without a task", StatusMenu.For(false, false, null, true, true), Term);

        // A task's agent, not working
        Is("backlog", StatusMenu.For(false, false, TaskState.Backlog, false, true), Done, Term, Go);
        Is("in progress", StatusMenu.For(false, false, TaskState.InProgress, false, true), Qa, Done, Term, Go);
        Is("QA", StatusMenu.For(false, false, TaskState.Qa, false, true), Done, Term, Go);
        Is("resolved", StatusMenu.For(false, false, TaskState.Resolved, false, true), Term, Go);
        Is("cancelled", StatusMenu.For(false, false, TaskState.Cancelled, false, true), Term, Go);
        Is("in progress with a worktree", StatusMenu.For(false, false, TaskState.InProgress, true, true), Qa, Done, Review, Term, Go);
        Is("QA with a worktree", StatusMenu.For(false, false, TaskState.Qa, true, true), Done, Review, Term, Go);
        Is("resolved with a worktree", StatusMenu.For(false, false, TaskState.Resolved, true, true), Review, Term, Go);
        Is("QA, folder gone", StatusMenu.For(false, false, TaskState.Qa, true, false), Done, Review, Go);

        // Working: the task can't be moved, whatever its status
        foreach (var s in Enum.GetValues<TaskState>())
        {
            Is(s + ", working", StatusMenu.For(true, false, s, true, true), Stop, Review, Term, Go);
            Is(s + ", stopping", StatusMenu.For(true, true, s, true, true), Review, Term, Go);
        }

        Is("in progress, another pane working on it", StatusMenu.For(false, false, TaskState.InProgress, true, true, taskBusy: true), Review, Term, Go);

        Check(Enum.GetValues<StatusAction>().Select(StatusMenu.Label).SequenceEqual(
            new[] { "Stop", "Move to QA", "Move to Resolved", "Review changes", "Open terminal", "Go to task" }), "labels");
    }

    // On ChatPaneIdTests' thread, application and scratch database. No window and no CLI.
    public static void RunPane(SkreetStore store, string dir)
    {
        var pane = new ChatPane(9, dir);
        var pill = (Button)pane.FindName("Pill");
        var status = (TextBlock)pane.FindName("StatusText");
        string[] Items() => pane.BuildStatusMenu().Items.Cast<MenuItem>().Select(Text).ToArray();
        static string Text(MenuItem m) => ((TextBlock)m.Header).Text;
        MenuItem Named(ContextMenu m, string text) => m.Items.Cast<MenuItem>().Single(i => Text(i) == text);
        void Click(MenuItem m) => m.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        void SetBusy(bool on) { typeof(ChatPane).GetProperty("Busy")!.SetValue(pane, on); pane.UpdateHeader(); }
        void Shown(string state, params string[] want) => Check(Items().SequenceEqual(want), $"{state} pane shows [{string.Join(", ", Items())}]");

        Shown("a plain", "Open terminal");
        var id = store.CreateTask(store.ProjectFor(dir), "Status menu").Id;
        store.MoveTask(id, TaskState.InProgress, byUser: false);
        pane.TaskId = id;
        Shown("an in progress", "Move to QA", "Move to Resolved", "Open terminal", "Go to task");
        store.SetWorktree(id, dir, "skreetos/X", "main", "abc");
        SetBusy(true);
        Shown("a working", "Stop", "Review changes", "Open terminal", "Go to task");
        Check(AutomationProperties.GetName(pill) == "Status: Working", "the name follows the status: " + AutomationProperties.GetName(pill));
        SetBusy(false);
        Check(AutomationProperties.GetName(pill) == "Status: Idle" && AutomationProperties.GetHelpText(pill) != "", "idle name and help text");

        // Each choice is passed on once, with the task as it is now.
        var asked = new List<(StatusAction Action, long? Task)>();
        pane.StatusActionRequested += (p, a, t) => { Check(p == pane, "the pane that asked"); asked.Add((a, t?.Id)); };
        foreach (var name in Items()) Click(Named(pane.BuildStatusMenu(), name));
        Check(asked.SequenceEqual(new (StatusAction, long?)[] { (Qa, id), (Done, id), (Review, id), (Term, id), (Go, id) }), "choices: " + string.Join(", ", asked));

        // A menu left open while things change does nothing.
        asked.Clear();
        var open = pane.BuildStatusMenu();
        SetBusy(true);
        Click(Named(open, "Move to Resolved"));
        Check(asked.Count == 0 && status.Text.Contains("doesn't apply any more"), "no move under a working agent");
        var working = pane.BuildStatusMenu();
        SetBusy(false);
        Click(Named(working, "Stop"));
        Check(asked.Count == 0 && !pane.Busy, "Stop after the turn ended");
        pane.TaskBusy = t => t == id;
        Shown("another pane is working on it: this", "Review changes", "Open terminal", "Go to task");
        Click(Named(open, "Move to Resolved"));
        Check(asked.Count == 0, "no move under another pane's agent");
        pane.TaskBusy = null;
        store.ClearWorktree(id);
        Click(Named(open, "Review changes"));
        Check(asked.Count == 0, "no review of a worktree that's gone");
        pane.TaskId = store.CreateTask(store.ProjectFor(dir), "Another").Id;
        Click(Named(open, "Move to Resolved"));
        Click(Named(open, "Go to task"));
        Check(asked.Count == 0, "never another task than the one the menu was opened for");
        pane.TaskId = 999999;
        Shown("a deleted task's", "Open terminal");

        // Reached with Tab, and a button to screen readers. Right-click is taken before the header's Rename menu gets it.
        Check(pill.Focusable && pill.IsTabStop, "keyboard focus");
        var peer = UIElementAutomationPeer.CreatePeerForElement(pill);
        Check(peer.GetAutomationControlType() == AutomationControlType.Button && peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider, "a button to screen readers");
        pane.Measure(new Size(600, 400));   // makes the templates, so a press is followed up through the real tree
        pane.Arrange(new Rect(0, 0, 600, 400));
        bool Drags(string name) => (bool)typeof(ChatPane).GetMethod("OnHeaderSurface", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pane, new[] { pane.FindName(name) })!;
        Check(Drags("TitleText") && !Drags("Pill") && !Drags("PillLabel"), "the title drags or zooms the pane, the label doesn't");

        // The focus edge, taken from the real template, in every background, light and dark.
        var edge = pill.Template.Triggers.OfType<Trigger>().Single(t => t.Property == UIElement.IsKeyboardFocusedProperty).Setters.OfType<Setter>().Single();
        Check(edge.Property == Border.BorderBrushProperty && ((Border)pill.Template.FindName("B", pill)).BorderThickness.Left >= 2, "focus shows as an edge");
        try
        {
            foreach (var b in Themes.Current.Backgrounds)
                foreach (var mode in new[] { "Dark", "Light" })
                {
                    Themes.Current.Apply(new AppearanceSettings { Mode = mode, Background = b.Id }, save: false);
                    var p = Themes.Current.Palette;
                    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
                    pane.RefreshPill();
                    var where = $"{b.Id} {mode}: ";
                    Check(((SolidColorBrush)edge.Value).Color == C(p.AccentText) && Themes.ContrastOnCard(p, p.AccentText) >= 3, where + "focus edge");
                    Check(((SolidColorBrush)pill.Background).Color == C(p.IdleSoft), where + "fill");
                    Check(((SolidColorBrush)((TextBlock)pill.Content).Foreground).Color == C(p.Muted), where + "text");
                }
        }
        finally { Themes.Current.Apply(new AppearanceSettings(), save: false); }
    }
}
