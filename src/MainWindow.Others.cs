using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // The hub and the profile's other PCs (docs/SYNC.md 11 and 19): a group for each under the task rail, and the page (OthersPage.xaml). Only to look at,
    // except for the hub's own once it allows this PC. None of it is this PC's: it never gets into openTasks, panes, alerts, the counts or the orchestrator.
    // Without a pairing nothing of this shows and nothing runs.
    public partial class MainWindow
    {
        IOtherComputers others;
        OthersFeed othersFeed;
        DispatcherTimer othersTimer;
        int othersTicks;
        const int RailTasks = 5;    // per computer; the page has them all

        void InitOthers(IOtherComputers from)
        {
            others = from;
            othersFeed = new OthersFeed(from, Dispatcher, () => OthersShow || OthersView.Waits || TaskSheet.Waits);
            TaskSheet.Others = othersFeed;   // before the page, which asks it what can be sent again
            TaskSheet.Known = () => OthersView.Redraw();
            OthersView.Attach(othersFeed);
            OthersView.Again = id => TaskSheet.Again(id) is Action again ? () => { ReadyForSheet(); again(); } : null;
            OthersView.Asks += () => { if (RailShows) RenderRailOthers(); };
            OthersView.ToSettings += () => { CloseDrawer(); GoConnections_Click(null, null); };
            TaskSheet.NotTaken = (hub, problem, task) => OthersView.NotTaken(hub, problem, task.Prompt, () => { ReadyForSheet(); TaskSheet.OpenFor(task); });
            othersFeed.Updated += OthersChanged;
            TaskRail.SizeChanged += (_, e) => { if (e.PreviousSize.Width <= RailShut && e.NewSize.Width > RailShut) { othersFeed.Look(); RenderRailOthers(); } };          // it slides out
            TaskSheet.IsVisibleChanged += (_, _) => { if (TaskSheet.IsVisible) othersFeed.Look(); };
            Themes.Current.Changed += (_, _) => { foreach (var p in RailOthers.Children.OfType<Panel>()) p.Tag = null; if (RailShows) RenderRailOthers(); };
            // Ages, countdowns and an open chat's new messages. It does nothing while nobody looks.
            othersTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            othersTimer.Tick += (_, _) => OthersTick();
            othersFeed.Look();
        }

        const double RailShut = 2;   // its edge is there even when it's shut
        bool RailShows => railShown || TaskRail.ActualWidth > RailShut;
        bool OthersShow => WindowState != WindowState.Minimized && (OthersView.IsVisible || RailShows || TaskSheet.IsOpen);

        void ReadyForSheet() { if (Palette.IsOpen) Palette.Close(); CloseDrawer(); }

        void OthersChanged()
        {
            bool on = othersFeed.Paired;
            NavOthers.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on != othersTimer.IsEnabled) { if (on) othersTimer.Start(); else othersTimer.Stop(); }
            if (!on && Tabs.SelectedItem == OthersTab) Tabs.SelectedItem = ChatTab;
            if (!on || RailShows) RenderRailOthers();
        }

        void OthersTick()
        {
            if (!OthersShow) return;
            if (++othersTicks % 5 == 0) othersFeed.Check(); else othersFeed.Look();
            if (OthersView.IsVisible) OthersView.Tick();
            if (RailShows) RenderRailOthers();   // the same unless a minute went by
        }

        void NavOthers_Click(object sender, RoutedEventArgs e) => OpenOthers(null);

        void OpenOthers(string computer, string item = null)
        {
            CloseDrawer();
            Tabs.SelectedItem = OthersTab;
            if (computer != null) OthersView.Go(computer, item);
        }

        // ---------------- the task rail ----------------
        // A group per computer, each drawn again only when something in it changed, so the keyboard and the scroll place stay.
        void RenderRailOthers()
        {
            var sides = othersFeed is { Paired: true } ? othersFeed.Now?.Sides ?? Array.Empty<OtherSide>() : Array.Empty<OtherSide>();
            RailOthers.Visibility = sides.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (sides.Count == 0) { RailOthers.Children.Clear(); return; }
            if (RailOthers.Children.Count == 0)
                RailOthers.Children.Add(new TextBlock { Text = "OTHER COMPUTERS", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Res("Faint"), Margin = new Thickness(6, 8, 0, 2) });
            for (int i = 0; i < sides.Count; i++)
            {
                var s = sides[i];
                var group = RailOthers.Children.OfType<StackPanel>().FirstOrDefault(p => p.Uid == s.Uid) ?? new StackPanel { Uid = s.Uid };
                int at = RailOthers.Children.IndexOf(group);
                if (at != i + 1)
                {
                    if (at >= 0) RailOthers.Children.RemoveAt(at);
                    RailOthers.Children.Insert(i + 1, group);
                }
                var asked = OthersView.Asked(s);
                OthersPage.Refill(group, GroupSig(s, asked), () => GroupRows(s, asked));
            }
            while (RailOthers.Children.Count > sides.Count + 1) RailOthers.Children.RemoveAt(RailOthers.Children.Count - 1);
        }

        static bool OthersFolded(string uid) => App.Config.OthersFolded?.Contains(uid) == true;

        static string GroupSig(OtherSide s, (int Going, int Failed, int Lost) asked)
        {
            var now = DateTime.UtcNow;
            bool folded = OthersFolded(s.Uid);
            var tasks = folded ? "" : string.Join("|", s.Open.Take(RailTasks).Select(t => $"{t.Uid}/{t.Key}/{t.Title}/{t.Project}/{t.Status}/{t.Priority}/{t.Pinned}/{t.Branch}/{t.Schedule}/{string.Join(",", (t.Agents ?? Array.Empty<RemoteOtherAgent>()).Select(a => a.Text + a.Tone))}"));
            return $"{s.Computer.Name}/{s.Computer.Hub}/{s.Computer.Online}/{OthersText.Presence(s.Computer, now)}/{OthersText.Copied(s.Computer, now)}/{RailNote(s.Computer)}/{folded}/{s.Working}/{s.Waiting}/{s.Open.Count}/{s.Chats.Count > 0}/{s.Closed.Count > 0}/{asked}/{tasks}";
        }

        // What's worth a line in the rail: the computer's own notice, and for the hub why nothing can be sent. "Only to look at" is on the page.
        static string RailNote(RemoteComputer c) => !c.Hub ? OthersText.Notice(c) : c.Online ? OthersText.Note(c) : "The hub can't be reached, so nothing can be sent to it.";

        IEnumerable<UIElement> GroupRows(OtherSide s, (int Going, int Failed, int Lost) asked)
        {
            var c = s.Computer;
            var now = DateTime.UtcNow;
            bool folded = OthersFolded(s.Uid);

            // name, whether it's there, and how old the copy is; a click folds the group
            var line = new DockPanel();
            var presence = new TextBlock { Text = OthersText.Presence(c, now), FontSize = 11, Foreground = Res("Muted"), VerticalAlignment = VerticalAlignment.Center };
            var dot = new TextBlock { Text = "●", FontSize = 8, Foreground = c.Online ? Res("Good") : Res("Faint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 5, 0) };
            DockPanel.SetDock(presence, Dock.Right);
            DockPanel.SetDock(dot, Dock.Right);
            line.Children.Add(presence);
            line.Children.Add(dot);
            line.Children.Add(new TextBlock { Text = folded ? "\uE76C" : "\uE70D", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 8, Foreground = Res("Faint"), Width = 14, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = c.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var head = new StackPanel();
            head.Children.Add(line);
            head.Children.Add(new TextBlock { Text = OthersText.Kind(c) + " · " + OthersText.Copied(c, now), FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(14, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
            var fold = new ToggleButton { Content = head, IsChecked = !folded, Style = (Style)OthersView.FindResource("GroupHead"), Uid = "head " + s.Uid, ToolTip = $"{c.Name}\nClick to {(folded ? "show" : "fold")} its tasks" };
            AutomationProperties.SetName(fold, $"{c.Name}, {OthersText.Kind(c)}, {OthersText.Presence(c, now)}, {OthersText.Copied(c, now)}, {(folded ? "folded" : "unfolded")}");
            fold.Click += (_, _) => FoldOthers(s.Uid);
            yield return fold;

            if (RailNote(c) is string note)
                yield return new TextBlock { Text = note, FontSize = 11, Foreground = Res("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 0, 6, 4), Uid = "note " + s.Uid };

            // what goes on there, also when it's folded
            if (OthersText.Doing(s.Working, s.Waiting) is string doing)
                yield return RailLink(doing, s.Waiting > 0 ? "ToneNeedsYou" : "Muted", "doing " + s.Uid, $"{c.Name}: {doing}", () => { OpenOthers(s.Uid); OthersView.Section(s.Waiting > 0); });
            if (asked.Failed > 0) yield return RailLink(asked.Failed == 1 ? "1 thing you asked for wasn't done" : asked.Failed + " things you asked for weren't done", "Danger", "failed " + s.Uid, null, () => OpenOthers(s.Uid));
            // Beside a no: one doesn't hide the other.
            if (asked.Lost > 0) yield return RailLink(asked.Lost == 1 ? "1 thing you asked for has no answer yet" : asked.Lost + " things you asked for have no answer yet", "Muted", "lost " + s.Uid, null, () => OpenOthers(s.Uid));
            if (asked.Going > 0 && asked.Failed == 0 && asked.Lost == 0) yield return RailLink(asked.Going == 1 ? "1 thing you asked for is on its way" : asked.Going + " things you asked for are on their way", "Muted", "going " + s.Uid, null, () => OpenOthers(s.Uid));
            if (folded) yield break;

            foreach (var t in s.Open.Take(RailTasks))
            {
                var row = new OthersTask { Uid = t.Uid };
                row.Take(t);
                var card = new Button { Content = row, ContentTemplate = (DataTemplate)OthersView.FindResource(new DataTemplateKey(typeof(OthersTask))), Style = (Style)OthersView.FindResource("CardButton"), Uid = t.Uid, ToolTip = t.Title + (t.Project == null ? "" : "\n" + t.Project) + "\nOn " + c.Name };
                ToolTipService.SetInitialShowDelay(card, 600);
                AutomationProperties.SetName(card, $"{row.Spoken}, on {c.Name}");
                card.Click += (_, _) => OpenOthers(s.Uid, t.Uid);
                yield return card;
            }
            if (s.Open.Count == 0) yield return new TextBlock { Text = c.CopiedUtc == null ? "Nothing copied yet." : "No open tasks.", FontSize = 12, Foreground = Res("Muted"), Margin = new Thickness(20, 2, 0, 4) };
            if (s.Open.Count > 0 || s.Chats.Count > 0 || s.Closed.Count > 0)
                yield return RailLink(s.Open.Count > RailTasks ? $"Show all {s.Open.Count:N0} on the page" : "Show all on the page", "Muted", "all " + s.Uid, "Show everything of " + c.Name, () => OpenOthers(s.Uid));
        }

        Button RailLink(string text, string ink, string uid, string say, Action run)
        {
            var b = new Button { Content = new TextBlock { Text = text, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis }, Style = (Style)FindResource("Quiet"), Foreground = Res(ink), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 2, 6, 3), Margin = new Thickness(14, 0, 0, 4), Uid = uid };
            AutomationProperties.SetName(b, say ?? text);
            b.Click += (_, _) => run();
            return b;
        }

        void FoldOthers(string uid)
        {
            var folded = App.Config.OthersFolded ??= new List<string>();
            if (!folded.Remove(uid)) folded.Add(uid);
            try { App.Config.Save(); } catch { }   // it's folded all the same, until the app closes
            RenderRailOthers();
        }
    }
}
