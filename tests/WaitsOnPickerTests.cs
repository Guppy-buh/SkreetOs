using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SkreetOs;

// The list where you tick what a task waits on, and the question before an agent starts too early (src/WaitsOnPicker.cs). No window is shown.
static class WaitsOnPickerTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Waits on: " + message);
    }

    public static void Run(string temp)
    {
        Exception error = null;
        var thread = new Thread(() => { try { Choices(temp); Picker(); Warning(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.Message, error);
    }

    static void Choices(string temp)
    {
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(temp, "waits on", name)).FullName;
        using var store = new SkreetStore(Path.Combine(Folder("db"), "skreetos.db"));
        long shop = store.ProjectFor(Folder("shop")), other = store.ProjectFor(Folder("other"));
        long me = store.CreateTask(shop, "Me").Id, open = store.CreateTask(shop, "Open").Id, gone = store.CreateTask(shop, "Gone").Id, done = store.CreateTask(shop, "Done").Id;
        store.CreateTask(other, "Elsewhere");
        store.MoveTask(gone, TaskState.Cancelled, byUser: true);
        store.MoveTask(done, TaskState.Resolved, byUser: true);
        var all = WaitsOnPicker.Choices(store, Folder("shop"), me, new[] { gone });
        Check(all.Select(c => (c.Id, c.On)).SequenceEqual(new[] { (gone, true), (open, false) }) && all[0].Note == "Cancelled", "the open ones of the project, and the cancelled one that's picked, to take it off: " + string.Join(", ", all));
        Check(WaitsOnPicker.Choices(store, Folder("shop"), null, Array.Empty<long>()).Select(c => c.Id).Order().SequenceEqual(new[] { me, open }), "for a new task, all open ones");
        Check(WaitsOnPicker.Choices(store, "nowhere at all", null, Array.Empty<long>()).Count == 0, "none for a folder without tasks");
    }

    static IEnumerable<DependencyObject> Inside(DependencyObject d) =>
        LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>().SelectMany(c => Inside(c).Prepend(c));

    static Brush Any(string key) => Brushes.Gray;

    static void Picker()
    {
        var said = new List<(long, bool)>();
        string refuse = null;
        var card = WaitsOnPicker.Build(new WaitsOnPicker.Choice[] { new(1, "SKR-1", "Fix the till", "Backlog", true), new(2, "SKR-2", "Print receipts", "In progress", false) }, (id, on) => { said.Add((id, on)); return refuse; }, Any, () => { });
        var boxes = Inside(card).OfType<CheckBox>().ToList();
        void Click(CheckBox b) { b.IsChecked = b.IsChecked != true; b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
        Check(boxes.Select(b => b.IsChecked == true).SequenceEqual(new[] { true, false }) && AutomationProperties.GetName(boxes[1]) == "SKR-2 Print receipts, In progress", "one row each, with a name for a screen reader");
        Click(boxes[1]);
        Click(boxes[0]);
        Check(said.SequenceEqual(new[] { (2L, true), (1L, false) }), "each tick is passed on");
        refuse = "SKR-1 already waits on SKR-3.";
        Click(boxes[0]);
        Check(boxes[0].IsChecked == false && Inside(card).OfType<TextBlock>().Any(t => t.Text == refuse && t.Visibility == Visibility.Visible), "a refused one goes back, and says why");
        refuse = null;
        Click(boxes[0]);
        Check(boxes[0].IsChecked == true && !Inside(card).OfType<TextBlock>().Any(t => t.Text.Contains("already waits")), "and the reason goes once it works");

        var find = Inside(card).OfType<TextBox>().Single();
        find.Text = "print skr-2";
        Check(boxes[0].Visibility == Visibility.Collapsed && boxes[1].Visibility == Visibility.Visible, "found by key and title");
        find.Text = "zzz";
        Check(boxes.All(b => b.Visibility == Visibility.Collapsed) && Inside(card).OfType<TextBlock>().Any(t => t.Text.StartsWith("No open task has")), "or not at all");
        Check(Inside(WaitsOnPicker.Build(Array.Empty<WaitsOnPicker.Choice>(), (_, _) => null, Any, () => { })).OfType<TextBlock>().Any(t => t.Text.Contains("no other open tasks")), "a project without others says so");
    }

    static void Warning()
    {
        var w = WaitingWarning.Build("SKR-2 still waits on SKR-1 (Backlog).", Any);
        var buttons = Inside(w).OfType<Button>().ToList();
        Check(w.Title == "Start anyway?" && Inside(w).OfType<TextBlock>().Any(t => t.Text == "SKR-2 still waits on SKR-1 (Backlog)."), "it names what the task waits on");
        Check(buttons.Select(b => (string)b.Content).SequenceEqual(new[] { "Start anyway", "Cancel" }) && !buttons[0].IsDefault && buttons[1] is { IsDefault: true, IsCancel: true }, "Enter and Esc start nothing");
        w.Close();
    }
}
