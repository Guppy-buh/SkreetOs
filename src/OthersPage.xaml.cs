using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // The hub and the profile's other PCs (docs/SYNC.md 11 and 19). This file: which computer, its list, and which view is on the right.
    // OthersPage.Task.cs, .Chat.cs and .Changes.cs fill the views, and .Orders.cs asks the hub for things. Everything shown comes from OthersFeed,
    // off the window's thread, and only what changed is drawn again, so your place, the keyboard and what you're writing stay.
    public partial class OthersPage : UserControl
    {
        enum Kind { None, Task, Chat, Need, Approval }

        OthersFeed feed;
        readonly OthersList rows = new();
        readonly Dictionary<string, (Kind Kind, string Uid)> lastOpen = new();   // what was open per computer, so looking at another one and back keeps it
        string computer;                  // the one that's picked
        (Kind Kind, string Uid) open;
        bool filling;                     // the list is being filled, so a change of selection isn't yours
        (object, object, object) listed;  // what the list was made of
        int minute = -1;

        public OthersPage()
        {
            InitializeComponent();
            Rows.ItemsSource = rows;
            ChatsAskText.Text = OthersText.AskChats;
            AutomationProperties.SetName(ChatsAskBtn, OthersText.AskChats);
            scroll = new ChatScroll(Messages);
            IsVisibleChanged += (_, _) => { if (IsVisible) { feed?.Look(); Render(); } };
            Themes.Current.Changed += (_, _) => Restyle();
        }

        internal void Attach(OthersFeed from)
        {
            feed = from;
            feed.Updated += () => { if (!feed.Paired) Forget(); else if (IsVisible) Render(); else Settle(); };   // the hub's list forgets after a day: what became of an order isn't left until you look here again
        }

        OthersModel Now => feed?.Now;
        OtherSide Side => Now?.Side(computer);
        RemoteComputer Computer(string uid) => Now?.Side(uid)?.Computer;
        string NameOf(string uid) => Computer(uid)?.Name ?? "that computer";
        static Brush Res(string key) => OthersLook.Res(key);
        static void Show(UIElement e, bool on) => e.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        static void ShowText(TextBlock t, string text) { t.Text = text ?? ""; Show(t, !string.IsNullOrEmpty(text)); }

        // Unpaired: nothing of the other computers stays in memory here, also not what you were writing to them.
        void Forget()
        {
            rows.Show(Array.Empty<(string, Type, object)>());
            listed = default;
            computer = null;
            open = default;
            lastOpen.Clear();
            TasksPick.IsChecked = true;
            ForgetOrders();
            ForgetChat();
            ForgetTask();
            Render();
        }

        // Colours made in code are looked up again. The brushes themselves follow the theme, but not every one stays the same brush.
        void Restyle()
        {
            foreach (var p in new Panel[] { Picker, AskedRows, TaskMeta, TaskAgents, ChatAsks, WaitCard }) ClearPanel(p);
            foreach (var r in rows) r.Refresh();
            if (IsVisible) Render();
        }

        // ---------------- drawing ----------------
        void Render()
        {
            var m = Now;
            Show(ChatsAskBtn, feed is { Paired: true, ChatsUnasked: true });
            if (m == null || m.Sides.Count == 0)
            {
                computer = null;
                foreach (var p in new Panel[] { Picker, AskedRows }) ClearPanel(p);
                Show(AskedBox, false);
                Show(NoteBox, false);
                ComputerName.Text = Presence.Text = "";
                ShowText(CopiedText, null);
                Show(ComputerDot, false);
                rows.Show(Array.Empty<(string, Type, object)>());
                listed = default;
                ShowText(RowsEmpty, feed is not { Paired: true } ? "This PC isn't paired with a hub." : m == null ? "Loading…" : "Nothing is known of the hub or other PCs yet.");
                RenderDetail();
                return;
            }
            if (m.Side(computer) == null) { computer = m.Sides[0].Uid; Open(lastOpen.GetValueOrDefault(computer), focus: false); }   // that one was removed
            Settle();
            RenderPicker(m);
            RenderSide(Side);
            RenderRows(Side);
            RenderAsked(Side);
            RenderDetail();
        }

        internal event Action ToSettings;
        void ChatsAsk_Click(object sender, RoutedEventArgs e) => ToSettings?.Invoke();

        static void ClearPanel(Panel p) { p.Children.Clear(); p.Tag = null; }

        // Fills a panel again only when what's in it changed, and gives the keyboard back to the same button (by its Uid).
        internal static void Refill(Panel panel, string sig, Func<IEnumerable<UIElement>> make)
        {
            if (panel.Tag as string == sig) return;
            panel.Tag = sig;
            var had = panel.IsKeyboardFocusWithin ? (Keyboard.FocusedElement as UIElement)?.Uid : null;
            panel.Children.Clear();
            foreach (var e in make()) panel.Children.Add(e);
            if (string.IsNullOrEmpty(had)) return;
            panel.UpdateLayout();
            Within(panel).FirstOrDefault(e => e.Uid == had)?.Focus();
        }

        static IEnumerable<UIElement> Within(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is UIElement e) yield return e;
                foreach (var inner in Within(child)) yield return inner;
            }
        }

        void RenderPicker(OthersModel m) =>
            Refill(Picker, computer + "|" + string.Join("|", m.Sides.Select(s => $"{s.Uid}/{s.Computer.Name}/{s.Computer.Hub}/{s.Computer.Online}/{s.Waiting}")), () => m.Sides.Select(s =>
            {
                var c = s.Computer;
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new TextBlock { Text = "●", FontSize = 8, Foreground = c.Online ? Res("Good") : Res("Faint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
                row.Children.Add(new TextBlock { Text = c.Name, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(new TextBlock { Text = (c.Hub ? " · hub" : "") + (c.Online ? "" : " · offline") + (s.Waiting > 0 ? $" · {s.Waiting} waiting" : ""), Foreground = Res("Muted") });
                var chip = new RadioButton { Style = (Style)FindResource("FilterChip"), Content = row, IsChecked = s.Uid == computer, Uid = "pick " + s.Uid, Margin = new Thickness(0, 0, 4, 4), ToolTip = c.Name };
                AutomationProperties.SetName(chip, $"{c.Name}, {(c.Hub ? "hub" : "PC")}, {(c.Online ? "online" : "offline")}{(s.Waiting > 0 ? $", {s.Waiting} waiting" : "")}");
                chip.Checked += (_, _) => PickComputer(s.Uid);
                return (UIElement)chip;
            }));

        void PickComputer(string uid)
        {
            if (computer == uid) return;
            computer = uid;
            Open(lastOpen.GetValueOrDefault(uid), focus: false);
            Render();
        }

        void RenderSide(OtherSide s)
        {
            var now = DateTime.UtcNow;
            var c = s.Computer;
            ComputerName.Text = c.Name;
            ComputerName.ToolTip = c.Name;
            Show(ComputerDot, true);
            ComputerDot.Foreground = c.Online ? Res("Good") : Res("Faint");
            Presence.Text = OthersText.Presence(c, now);
            ShowText(CopiedText, $"{(c.Hub ? "The hub" : "PC")} · {OthersText.Copied(c, now)}");
            CopiedText.ToolTip = c.CopiedUtc is DateTime at ? "The copy here is from " + OthersText.When(at) : null;
            var note = OthersText.Note(c);
            Note.Text = note ?? "";
            Show(NoteBox, note != null);
            TasksPick.Content = "Tasks " + s.Open.Count.ToString("N0");
            ChatsPick.Content = "Chats " + s.Chats.Count.ToString("N0");
            WaitsPick.Content = "Needs you " + s.Waiting.ToString("N0");
        }

        string Picked => ChatsPick.IsChecked == true ? "Chats" : WaitsPick.IsChecked == true ? "Needs you" : "Tasks";

        void Section_Checked(object sender, RoutedEventArgs e)
        {
            if (Rows == null || Side == null) return;   // while the XAML loads
            RenderRows(Side);
            MainWindow.FindScroll(Rows)?.ScrollToTop();
        }

        void RenderRows(OtherSide s)
        {
            var section = Picked;
            var of = section == "Tasks" ? (section, (object)s.Open, (object)s.Closed) : section == "Chats" ? (section, s.Chats, null) : (section, s.Needs, (object)s.Approvals);
            if (!of.Equals(listed))
            {
                var want = new List<(string, Type, object)>();
                if (section == "Tasks")
                {
                    want.AddRange(s.Open.Select(t => (t.Uid, typeof(OthersTask), (object)t)));
                    if (s.Closed.Count > 0) want.Add(("closed", typeof(OthersHead), "Closed lately"));
                    want.AddRange(s.Closed.Select(t => (t.Uid, typeof(OthersTask), (object)t)));
                }
                else if (section == "Chats")
                {
                    // What's open there first, the most urgent on top.
                    bool Live(RemoteOtherChat c) => c.Tone != null || c.State == "Was working";
                    want.AddRange(s.Chats.Where(Live).OrderBy(c => Enum.TryParse<AgentTone>(c.Tone, out var t) ? Tones.Rank(t) : 4).Select(c => (c.Uid, typeof(OthersChat), (object)c)));
                    var rest = s.Chats.Where(c => !Live(c)).ToList();
                    if (rest.Count > 0) want.Add(("rest", typeof(OthersHead), rest.Count == 1 ? "1 chat that isn't open" : $"{rest.Count} chats that aren't open"));
                    want.AddRange(rest.Select(c => (c.Uid, typeof(OthersChat), (object)c)));
                }
                else
                {
                    want.AddRange(s.Approvals.Select(a => (a.Id, typeof(OthersWait), (object)a)));
                    want.AddRange(s.Needs.Select(n => (n.Uid, typeof(OthersWait), (object)n)));
                }
                listed = of;
                FillRows(want);
            }
            AutomationProperties.SetName(Rows, $"{section} on {s.Computer.Name}");
            ShowText(RowsEmpty, rows.Count > 0 ? null
                : section == "Needs you" ? "Nothing waits for you there."
                : s.Computer.CopiedUtc == null ? "Nothing copied yet."
                : section == "Chats" ? "No chats in the last 30 days." : "No tasks.");
            SelectOpen();
        }

        void FillRows(List<(string, Type, object)> want)
        {
            var sv = MainWindow.FindScroll(Rows);
            var at = sv?.VerticalOffset ?? 0;
            // The keyboard on a row that's about to go, or whose place in the list changes, stays with that row.
            var had = Rows.IsKeyboardFocusWithin ? ((Keyboard.FocusedElement as FrameworkElement)?.DataContext as OthersRow)?.Uid : null;
            filling = true;
            bool swapped;
            try { swapped = rows.Show(want); }
            finally { filling = false; }
            if (swapped && at > 0) sv?.ScrollToVerticalOffset(at);
            if (had != null && !Rows.IsKeyboardFocusWithin) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FocusRow(had)));
        }

        void SelectOpen()
        {
            filling = true;
            try { Rows.SelectedItem = open.Uid == null ? null : Rows.SelectedItem is OthersRow r && r.Uid == open.Uid ? r : rows.FirstOrDefault(x => x.Uid == open.Uid); }
            finally { filling = false; }
        }

        void FocusRow(string uid = null)
        {
            var row = rows.FirstOrDefault(r => r.Uid == uid) ?? Rows.SelectedItem as OthersRow ?? rows.FirstOrDefault(r => r.CanPick);
            if (row == null) { Rows.Focus(); return; }
            Rows.ScrollIntoView(row);
            Rows.UpdateLayout();
            if (Rows.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item) item.Focus();
        }

        // ---------------- choosing ----------------
        void Rows_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (filling || Rows.SelectedItem is not OthersRow { CanPick: true } r) return;
            Open((r.Data switch { RemoteOtherTask => Kind.Task, RemoteOtherChat => Kind.Chat, RemoteOtherNeed => Kind.Need, _ => Kind.Approval }, r.Uid), focus: false);
        }

        // Enter goes from the list into what it opened.
        void Rows_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || open.Uid == null) return;
            e.Handled = true;
            FocusDetail();
        }

        void FocusDetail()
        {
            var view = open.Kind switch { Kind.Task => changesOf != null ? ChangesView : TaskView, Kind.Chat => (FrameworkElement)ChatView, _ => WaitView };
            if (open.Kind == Kind.Chat && Composer.IsVisible) { Input.Focus(); Input.CaretIndex = Input.Text.Length; return; }
            view.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }

        // Esc goes back to the list. The rename box and the changes use it for themselves first.
        void Detail_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || RenameBox.IsKeyboardFocusWithin) return;
            e.Handled = true;
            if (changesOf != null) { CloseChanges(); return; }
            FocusRow(open.Uid);
        }

        // From the task rail, or a link on the page itself.
        internal void Go(string uid, string item = null)
        {
            if (Now?.Side(uid) is not OtherSide s) return;
            bool other = computer != uid;
            computer = uid;
            if (item == null)
            {
                TasksPick.IsChecked = true;
                if (other) Open(lastOpen.GetValueOrDefault(uid), focus: false);   // never one computer's chat under another's name
                Render();
                return;
            }
            var kind = Now.Task(item) != null ? Kind.Task : Now.Chat(item) != null ? Kind.Chat : Now.Need(item) != null ? Kind.Need : Kind.Approval;
            (kind == Kind.Task ? TasksPick : kind == Kind.Chat ? ChatsPick : WaitsPick).IsChecked = true;
            Open((kind, item), focus: false);
            Render();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (open.Uid == item) FocusRow(item); }));
        }

        // Which of a computer's lists: what waits there, or its chats.
        internal void Section(bool waiting) => (waiting ? WaitsPick : ChatsPick).IsChecked = true;

        void Open((Kind Kind, string Uid) what, bool focus)
        {
            if (open == what) return;
            open = what;
            if (computer != null) lastOpen[computer] = what;
            StopRenaming();
            CloseChanges(render: false);
            detail = null;
            if (what.Kind == Kind.Task) { TaskView.ScrollToTop(); LoadTask(); }
            OpenChat(what.Kind == Kind.Chat ? what.Uid : null);
            RenderDetail();
            SelectOpen();
            if (focus) FocusDetail();
        }

        void RenderDetail()
        {
            var m = Now;
            object there = m == null ? null : open.Kind switch { Kind.Task => m.Task(open.Uid), Kind.Chat => m.Chat(open.Uid), Kind.Need => m.Need(open.Uid), Kind.Approval => m.Approval(open.Uid), _ => null };
            ShowText(Nothing, there != null ? null : m == null ? null : open.Kind switch
            {
                Kind.Task => "There's no copy of that task here any more.",
                Kind.Chat => "There's no copy of that chat here any more.",
                Kind.Need => "That was handled.",
                Kind.Approval => "That request has ended.",
                _ => "Pick a task or a chat to see it here."
            });
            // Gone, or this PC may not control the hub any more. Not when it's only away for a moment.
            if (changesOf != null && (there is not RemoteOtherTask seen || Computer(seen.Owner)?.Control == "off")) CloseChanges(render: false);
            if (there is RemoteOtherTask t) RenderTask(t);
            if (there is RemoteOtherChat c) RenderChat(c);
            if (there is RemoteOtherNeed or RemoteOtherApproval) RenderWait(there);
            Show(TaskView, there is RemoteOtherTask && changesOf == null);
            Show(ChangesView, there is RemoteOtherTask && changesOf != null);
            Show(ChatView, there is RemoteOtherChat);
            Show(WaitView, there is RemoteOtherNeed or RemoteOtherApproval);
        }

        // Once a second while the page shows (MainWindow.Others.cs).
        internal void Tick()
        {
            if (Side is not OtherSide s) return;
            Poll();
            TickCards();
            TickLaunched();
            var now = DateTime.UtcNow;
            if (now.Minute == minute) return;
            minute = now.Minute;   // "3 min ago"
            RenderSide(s);
            RenderAsked(s);
            RenderDetail();
            if (Picked == "Chats") foreach (var r in rows) r.Refresh();
        }
    }
}
