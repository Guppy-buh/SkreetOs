using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SkreetOs
{
    // A task of another computer: what it is, and for the hub's own what you can do with it. The same commands as on the phone, and each says what you
    // saw (`expect`), so the hub refuses when it was changed meanwhile.
    public partial class OthersPage
    {
        RemoteOtherTaskDetail detail;     // the open task's prompt and summary
        bool detailLoading, detailStale;
        RemoteOthers detailOf;            // what was known when it was read
        string renaming;                  // the task whose title is being changed
        string renamingFrom;              // the title you saw when you began

        void ForgetTask() { detail = null; detailOf = null; StopRenaming(); CloseChanges(render: false); }

        // From memory, but not on the window's thread: the copies may be read again first.
        async void LoadTask()
        {
            detailStale = true;
            if (detailLoading) return;
            detailLoading = true;
            try
            {
                while (detailStale && open.Kind == Kind.Task && feed != null)
                {
                    detailStale = false;
                    var uid = open.Uid;
                    detailOf = Now?.State;
                    RemoteOtherTaskDetail d = null;
                    try { d = await Task.Run(() => feed.From.Task(uid)); }
                    catch (Exception) { }   // busy: the next change asks again
                    if (open != (Kind.Task, uid)) { detailStale = true; continue; }
                    if (d == null || d == detail) continue;
                    detail = d;
                    if (IsVisible) RenderDetail();
                }
            }
            finally { detailLoading = false; }
        }

        static bool Working(RemoteOtherTask t) => (t.Agents ?? Array.Empty<RemoteOtherAgent>()).Any(a => OthersText.Running(a.Tone));

        void RenderTask(RemoteOtherTask t)
        {
            if (!ReferenceEquals(detailOf, Now.State)) LoadTask();
            var c = Computer(t.Owner);
            bool on = OthersText.Usable(c);
            TaskStatus.Text = OthersText.Status(t.Status);
            TaskStatus.Foreground = OthersLook.Status(t.Status);
            Refill(TaskMeta, $"{t.Key}/{t.Pinned}/{t.Priority}", () => Meta(t));
            SetText(TaskTitle, t.Title);
            ShowText(TaskWhere, string.Join(" · ", new[] { "On " + c?.Name, t.Project, t.Waits?.Text, t.Schedule }.Where(x => !string.IsNullOrWhiteSpace(x))));

            // Nothing to click on another PC's task, nor on the hub's while it can't be asked.
            Show(TaskActions, on);
            if (!on && renaming != null) StopRenaming();
            bool Free(string command) => this.Free(command, t.Uid);
            if (Working(t)) launched.Remove(t.Uid);
            Show(StartBtn, !Working(t));
            StartBtn.Content = OthersText.Closed(t.Status) ? "Reopen with an agent…" : "Start an agent…";
            StartBtn.IsEnabled = Free("task.launch") && !JustLaunched(t.Uid);
            MoveBtn.IsEnabled = Free("task.move") && t.Moves?.Count > 0;
            PriorityBtn.Content = "Priority: " + OthersText.Title(t.Priority ?? "medium") + "…";
            PriorityBtn.IsEnabled = Free("task.priority");
            PinBtn.Content = t.Pinned ? "Unpin" : "Pin";
            PinBtn.IsEnabled = Free("task.pin");
            RenameBtn.IsEnabled = renaming == null && Free("task.rename");
            RenameSave.IsEnabled = Free("task.rename");
            RenameBox.IsReadOnly = asking.Contains("task.rename|" + t.Uid);   // what you type isn't lost when the answer comes
            Show(ChangesBtn, t.Worktree);
            Show(RenameRow, renaming == t.Uid);
            Show(TaskTitle, renaming != t.Uid);
            ShowSaid(TaskSaid, t.Uid);

            var d = detail?.Uid == t.Uid ? detail : null;
            SetText(TaskSummary, d?.Summary);
            SetText(TaskPrompt, d?.Prompt);
            foreach (var (head, box) in new[] { (TaskSummaryHead, TaskSummary), (TaskPromptHead, TaskPrompt) }) { Show(box, box.Text != ""); Show(head, box.Text != ""); }
            SetText(TaskMore, string.Join("\n", new[] { t.Branch == null ? null : "⎇ " + t.Branch, d?.Folder }.Where(x => !string.IsNullOrWhiteSpace(x))));
            Show(TaskMore, TaskMore.Text != "");
            Show(TaskMoreHead, TaskMore.Text != "");
            var agents = t.Agents ?? Array.Empty<RemoteOtherAgent>();
            Show(TaskAgentsHead, agents.Count > 0);
            Refill(TaskAgents, string.Join("|", agents.Select(a => $"{a.Text}/{a.Tone}/{a.ChatUid}")), () => agents.Select((a, i) => AgentRow(a, i)));
        }

        // Only when it's another text: what you selected in it stays.
        static void SetText(TextBox box, string text) { if (box.Text != (text ?? "")) box.Text = text ?? ""; }

        IEnumerable<UIElement> Meta(RemoteOtherTask t)
        {
            yield return new TextBlock { Text = t.Key, Style = (Style)FindResource("Mono"), FontSize = 12 };
            if (t.Pinned) yield return new TextBlock { Text = "\uE718", FontFamily = Glyphs, FontSize = 11, Foreground = Res("Accent"), Margin = new Thickness(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Pinned" };
            var (ink, fill) = OthersLook.Priority(t.Priority);
            yield return new Border
            {
                Background = fill, CornerRadius = (CornerRadius)FindResource("RadiusPill"), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = OthersText.Title(t.Priority ?? "medium"), FontSize = 10, Foreground = ink }
            };
        }

        static readonly System.Windows.Media.FontFamily Glyphs = new("Segoe Fluent Icons, Segoe MDL2 Assets");

        // One of the task's agents; a button when its chat is here to look at.
        UIElement AgentRow(RemoteOtherAgent a, int i)
        {
            var line = new DockPanel();
            line.Children.Add(new TextBlock { Text = "●", FontSize = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = OthersLook.Tone(a.Tone) });
            line.Children.Add(new TextBlock { Text = a.Text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = a.Text });
            if (a.ChatUid == null || Now?.Chat(a.ChatUid) == null) { line.Margin = new Thickness(8, 3, 8, 4); return line; }
            var b = new Button { Style = (Style)FindResource("Quiet"), Content = line, HorizontalAlignment = HorizontalAlignment.Left, Uid = "agent " + i, Foreground = Res("Text"), ToolTip = "Open its chat" };
            AutomationProperties.SetName(b, "Open the chat of " + a.Text);
            b.Click += (_, _) => Go(computer, a.ChatUid);
            return b;
        }

        // ---------------- what you can do ----------------
        RemoteOtherTask OpenTask => open.Kind == Kind.Task ? Now?.Task(open.Uid) : null;

        void Menu_Click(object sender, RoutedEventArgs e)
        {
            var b = (Button)sender;
            if (MenuFor(b) is not ContextMenu menu) return;
            menu.PlacementTarget = b;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        // The choices of one of the three buttons with a list. They hold what you saw when it opened.
        internal ContextMenu MenuFor(Button b)
        {
            if (OpenTask is not RemoteOtherTask t || !OthersText.Usable(Computer(t.Owner))) return null;
            var menu = new ContextMenu();
            void Item(string text, bool on, Action run)
            {
                var i = new MenuItem { Header = text, IsChecked = on };
                i.Click += (_, _) => run();
                menu.Items.Add(i);
            }
            if (b == MoveBtn) foreach (var to in t.Moves ?? Array.Empty<string>()) Item(OthersText.Status(to), false, () => Change(b, t, "task.move", new() { ["to"] = to }, t.Status));
            if (b == PriorityBtn) foreach (var p in Domain.Priorities) Item(OthersText.Title(p), p == t.Priority, () => { if (p != t.Priority) Change(b, t, "task.priority", new() { ["priority"] = p }, t.Priority ?? ""); });
            if (b == StartBtn)
            {
                Item("As set on the hub", false, () => Launch(b, t, new()));
                foreach (var p in Computer(t.Owner).Providers ?? Array.Empty<RemoteProvider>()) Item(p.Name, false, () => Launch(b, t, new() { ["provider"] = p.Id }));
            }
            return menu;
        }

        // startWaiting only for a task that its computer said waits on others: an older version there doesn't know the word.
        void Launch(Button from, RemoteOtherTask t, Dictionary<string, object> args)
        {
            if ((t.Waits ?? t.WaitsIfReopened) is RemoteWaits waits)
            {
                if (!WaitingWarning.Ask(Window.GetWindow(this), $"{t.Key} still w{waits.Text[1..]}.")) return;
                args["startWaiting"] = true;
            }
            Change(from, t, "task.launch", args, null);
        }

        void Change(Button from, RemoteOtherTask t, string command, Dictionary<string, object> args, string expect)
        {
            args["task"] = t.Uid;
            _ = Ask(command + "|" + t.Uid, t.Uid, new OtherOrder(t.Owner, command, args, expect), from,
                took: command == "task.launch" ? _ => launched[t.Uid] = DateTime.UtcNow + Starting : null);
        }

        // An agent that was just started doesn't show as working yet. Another click then would start a second one.
        static readonly TimeSpan Starting = TimeSpan.FromSeconds(10);
        readonly Dictionary<string, DateTime> launched = new();
        bool JustLaunched(string task) => launched.TryGetValue(task, out var until) && DateTime.UtcNow < until;
        void TickLaunched()
        {
            var over = launched.Where(l => l.Value <= DateTime.UtcNow).Select(l => l.Key).ToList();
            foreach (var k in over) launched.Remove(k);
            if (over.Count > 0) RenderDetail();
        }

        void Pin_Click(object sender, RoutedEventArgs e)
        {
            if (OpenTask is RemoteOtherTask t) Change(PinBtn, t, "task.pin", new() { ["pinned"] = !t.Pinned }, t.Pinned ? "true" : "false");
        }

        void Rename_Click(object sender, RoutedEventArgs e)
        {
            if (OpenTask is not RemoteOtherTask t) return;
            (renaming, renamingFrom) = (t.Uid, t.Title);
            RenameBox.Text = t.Title;
            RenderDetail();
            RenameBox.UpdateLayout();
            RenameBox.Focus();
            RenameBox.SelectAll();
        }

        void StopRenaming()
        {
            if (renaming == null) return;
            bool back = RenameRow.IsKeyboardFocusWithin;
            renaming = renamingFrom = null;
            Show(RenameRow, false);
            Show(TaskTitle, true);
            RenameBtn.IsEnabled = open.Uid == null || Free("task.rename", open.Uid);
            if (back) RenameBtn.Focus();
        }

        void RenameCancel_Click(object sender, RoutedEventArgs e) => StopRenaming();
        void RenameSave_Click(object sender, RoutedEventArgs e) => SaveName();

        void RenameBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { e.Handled = true; SaveName(); }
            else if (e.Key == Key.Escape) { e.Handled = true; StopRenaming(); }
        }

        async void SaveName()
        {
            if (OpenTask is not RemoteOtherTask t || renaming != t.Uid) return;
            var title = Util.OneLine(RenameBox.Text ?? "", int.MaxValue);   // never cut: what's cut off could be what shows that it holds a key
            if (title == renamingFrom) { StopRenaming(); return; }
            if (title.Length > NewTaskSheet.MostTitle) { Say(t.Uid, OthersText.LongTitle(title), true); RenderDetail(); return; }
            if (title == "") { Say(t.Uid, "Write a title first.", true); RenderDetail(); return; }
            var done = await Ask("task.rename|" + t.Uid, t.Uid, new OtherOrder(t.Owner, "task.rename", new Dictionary<string, object> { ["task"] = t.Uid, ["title"] = title }, renamingFrom), RenameSave, RenameBox);
            if (done && renaming == t.Uid) StopRenaming();   // else what you typed stays in the box
        }
    }
}
