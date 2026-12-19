using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SkreetOs
{
    // The subagents segment in the bottom bar, beside the alerts (Chat tab only): "3 subagents" plus a blue "2 working" pill, shown only
    // while subagents are active. Hovering lists each one; clicking opens the same list, where a row opens that run's
    // transcript.
    public partial class MainWindow
    {
        sealed record AgentEntry(string Name, string Sub, AgentTone Tone, ChatPane Pane, SessionInfo Run);

        const int MaxSubagentsShown = 12;

        string agentsSig;
        List<AgentEntry> agentsShown = new List<AgentEntry>();
        DateTime agentsClosed;

        // Active subagent runs only: working or waiting on you (sources without status tracking: written to in the
        // last 2 minutes). With none, the button is hidden.
        List<AgentEntry> AgentEntries()
        {
            var list = new List<AgentEntry>();
            var runs = last.Sessions
                .Where(s => s.Kind == "subagent" &&
                            (s.Tone is AgentTone.Working or AgentTone.NeedsYou || (s.Tone == null && s.Active)))
                .OrderByDescending(s => s.Updated)
                .Take(MaxSubagentsShown);
            foreach (var run in runs)
            {
                var parent = run.ParentId == null ? null
                           : last.Sessions.FirstOrDefault(s => s.Source == run.Source && s.Id == run.ParentId);
                var context = parent?.Kind == "subagent" ? parent.AgentLabel : parent?.Title;
                if (string.IsNullOrWhiteSpace(context)) context = run.ProjectShort;
                var name = string.IsNullOrWhiteSpace(run.AgentLabel) ? "Subagent" : run.AgentLabel;
                var tone = run.Tone is AgentTone t && t != AgentTone.Stale ? t
                         : run.Active ? AgentTone.Working : AgentTone.Idle;
                var sub = "Subagent · " + run.SourceName + (string.IsNullOrEmpty(context) ? "" : " · " + Util.OneLine(context, 50))
                          + " · " + run.UpdatedText;
                list.Add(new AgentEntry(name, sub, tone, null, run));
            }
            return list;
        }

        // Called every second from UpdateStatusBar; rebuilds only when something shown changes.
        void UpdateAgentsSeg()
        {
            var entries = AgentEntries();
            bool show = Tabs.SelectedItem == ChatTab && entries.Count > 0;
            AgentsSeg.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show && AgentsPopup.IsOpen) AgentsPopup.IsOpen = false;

            var sig = string.Join("|", entries.Select(e => $"{e.Name}/{e.Sub}/{e.Tone}/{e.Pane?.Number}/{e.Run?.ViewKey}"));
            agentsShown = entries;
            if (sig == agentsSig) return;
            agentsSig = sig;

            int subs = entries.Count;
            int working = entries.Count(e => e.Tone == AgentTone.Working);
            int needs = entries.Count(e => e.Tone == AgentTone.NeedsYou);

            AgentsText.Text = subs == 1 ? "1 subagent" : $"{subs} subagents";
            AgentsText.Foreground = Res(working + needs > 0 ? "Text" : "Muted");
            AgentsGlyph.Foreground = needs > 0 ? Tones.Brush(AgentTone.NeedsYou)
                                   : working > 0 ? Tones.Brush(AgentTone.Working) : Res("Muted");

            // The pill shows what's running; "needs you" wins the colour when an agent is waiting.
            if (working + needs > 0)
            {
                var tone = needs > 0 ? AgentTone.NeedsYou : AgentTone.Working;
                AgentsWorkingText.Text = needs > 0 && working > 0 ? $"{working} working · {needs} needs you"
                                       : needs > 0 ? (needs == 1 ? "1 needs you" : $"{needs} need you")
                                       : $"{working} working";
                AgentsWorkingText.Foreground = Tones.Brush(tone);
                AgentsWorking.Background = Tones.Brush(tone, soft: true);
                AgentsWorking.Visibility = Visibility.Visible;
            }
            else AgentsWorking.Visibility = Visibility.Collapsed;

            AgentsSeg.ToolTip = AgentsPopup.IsOpen ? null : BuildAgentsTip(entries);   // the open list replaces the hover list
            if (AgentsPopup.IsOpen) BuildAgentsPanel();
        }

        // The hover list: one line per agent with its status, then a hint to click.
        object BuildAgentsTip(List<AgentEntry> entries)
        {
            var panel = new StackPanel { MaxWidth = 360 };
            foreach (var e in entries)
            {
                var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
                var status = new TextBlock { Text = Tones.Label(e.Tone), Foreground = Tones.Brush(e.Tone), FontSize = 11, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(status, Dock.Right);
                row.Children.Add(status);
                var dot = new TextBlock { Text = "●", FontSize = 9, Foreground = Tones.Brush(e.Tone), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(dot, Dock.Left);
                row.Children.Add(dot);
                row.Children.Add(new TextBlock { Text = e.Name, TextTrimming = TextTrimming.CharacterEllipsis });
                panel.Children.Add(row);
            }
            panel.Children.Add(new TextBlock { Text = "Click to open one", Foreground = Res("Faint"), FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
            return panel;
        }

        void AgentsSeg_Click(object sender, RoutedEventArgs e)
        {
            // Clicking the button while the list is open closes it on mouse-down; don't reopen it on the click.
            if (AgentsPopup.IsOpen || DateTime.UtcNow - agentsClosed < TimeSpan.FromMilliseconds(250)) { AgentsPopup.IsOpen = false; return; }
            if (!agentsPopupClosedHooked)
            {
                // On close: debounce the toggle, and rebuild on the next tick so the hover list comes back.
                AgentsPopup.Closed += (s, a) => { agentsClosed = DateTime.UtcNow; agentsSig = null; };
                agentsPopupClosedHooked = true;
            }
            BuildAgentsPanel();
            AgentsSeg.ToolTip = null;          // the open list replaces the hover list
            AgentsPopup.IsOpen = true;
        }

        void BuildAgentsPanel()
        {
            AgentsPanel.Children.Clear();
            var caption = new TextBlock { Text = "ACTIVE SUBAGENTS", FontSize = 11, Foreground = Res("Faint"), Margin = new Thickness(6, 2, 0, 6) };
            AgentsPanel.Children.Add(caption);
            foreach (var entry in agentsShown) AgentsPanel.Children.Add(AgentRowElement(entry));

            var all = new Button { Content = "All subagent runs", Style = (Style)FindResource("Quiet"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0), FontSize = 12 };
            all.Click += (s, a) =>
            {
                AgentsPopup.IsOpen = false;
                if (DrawerOpen) CloseDrawer();
                Tabs.SelectedItem = AgentsTab;
                RunsTab.IsSelected = true;
            };
            AgentsPanel.Children.Add(all);
        }

        bool agentsPopupClosedHooked;

        FrameworkElement AgentRowElement(AgentEntry entry)
        {
            var border = new Border
            {
                Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 2), Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                ToolTip = entry.Pane != null ? "Go to this pane" : "Open the run's transcript"
            };
            border.SetResourceReference(Border.CornerRadiusProperty, "RadiusSm");   // follows Appearance → Corner roundness
            border.MouseEnter += (s, a) => border.Background = Res("Hover");
            border.MouseLeave += (s, a) => border.Background = Brushes.Transparent;

            var dock = new DockPanel();
            var pill = new Border
            {
                CornerRadius = (CornerRadius)FindResource("RadiusPill"), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top, Background = Tones.Brush(entry.Tone, soft: true),
                Child = new TextBlock { Text = Tones.Label(entry.Tone), FontSize = 11, Foreground = Tones.Brush(entry.Tone) }
            };
            DockPanel.SetDock(pill, Dock.Right);
            dock.Children.Add(pill);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = entry.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = entry.Sub, FontSize = 11, Foreground = Res("Faint"), TextTrimming = TextTrimming.CharacterEllipsis });
            dock.Children.Add(text);
            border.Child = dock;

            border.MouseLeftButtonUp += (s, a) =>
            {
                AgentsPopup.IsOpen = false;
                if (entry.Pane != null) ShowPane(entry.Pane);
                else if (entry.Run != null) SelectSession(entry.Run);
            };
            return border;
        }
    }
}
