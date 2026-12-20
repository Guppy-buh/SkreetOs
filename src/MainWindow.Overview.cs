using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SkreetOs
{
    // The Overview tab, after Kairos IDE: what needs you first ("Live now", in Kairos's queue order), a 14-day activity
    // chart (Kairos's daily usage chart, drawn with plain WPF shapes), then every session with search, model filter and
    // status chips; token shares and tool cards below. ApplyOverview runs on every 5-second refresh; each part is only
    // rebuilt when its signature changes, so scroll positions, selections, sorting, search text and filters survive.
    public partial class MainWindow
    {
        const int RecentCount = 10, SearchCap = 500, ActivityDays = 14;
        bool overviewInit;
        string statusFilter = "all";        // the session table's status chip: all, working, needs, review, idle
        string chartMetric = "sessions";    // the activity chart's metric: sessions, messages, tokens
        string projectFilter;               // exact ProjectShort from a Top projects click; null = all projects

        void ApplyOverview(List<SourceStatus> connected, string statusSig)
        {
            if (!overviewInit) InitOverview();

            // Overview shows connected tools only; connecting and disconnecting live on the Connections tab.
            OverviewEmpty.Visibility = connected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            OverviewBody.Visibility = connected.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (connected.Count == 0)
            {
                var found = last.Statuses.Where(s => s.Detected).Select(s => s.Name).ToList();
                OverviewEmptyText.Text = "Connect a tool on the Connections tab to see its sessions here." +
                    (found.Count > 0 ? " Found on this PC: " + string.Join(", ", found) + "." : "");
            }
            if (Changed("overview", statusSig + SessionsSig(last.Sessions)))
            {
                TilesList.ItemsSource = OverviewBuilder.Tiles(last);
                ToolCards.ItemsSource = OverviewBuilder.Tools(last);
                ProjectsGrid.ItemsSource = OverviewBuilder.Projects(last);
                ModelsGrid.ItemsSource = OverviewBuilder.Models(last);
                var models = last.Sessions.Select(s => s.Model).Where(m => !string.IsNullOrWhiteSpace(m))
                    .Distinct().OrderBy(m => m).Prepend("All models").ToList();
                if (ModelFilter.ItemsSource is not List<string> current || !current.SequenceEqual(models))
                {
                    var selected = ModelFilter.SelectedItem as string;
                    ModelFilter.ItemsSource = models;
                    ModelFilter.SelectedIndex = Math.Max(0, models.IndexOf(selected));
                }
            }

            var live = OverviewBuilder.Live(last.Sessions);
            if (Changed("active", SessionsSig(live))) ReplaceRows(ActiveGrid, live);
            ActiveGrid.Visibility = live.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            NoActive.Visibility = live.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

            BuildActivity();
            ApplyRecentFilter();
        }

        // The chips' starting state. Their Checked handlers ignore these first checks (overviewInit is still false).
        void InitOverview()
        {
            chartMetric = App.Config.OverviewChartMetric is "messages" or "tokens" ? App.Config.OverviewChartMetric : "sessions";
            (chartMetric == "messages" ? OverviewMetricMessages : chartMetric == "tokens" ? OverviewMetricTokens : OverviewMetricSessions).IsChecked = true;
            StatusChipAll.IsChecked = true;
            overviewInit = true;
        }

        // New rows for a session table, keeping its sort, selected row and scroll position.
        void ReplaceRows(DataGrid grid, List<SessionInfo> rows)
        {
            var sorts = grid.Items.SortDescriptions.ToList();
            var directions = grid.Columns.Select(c => c.SortDirection).ToList();
            var selected = grid.SelectedItem as SessionInfo;
            var sv = FindScroll(grid);
            double offset = sv?.VerticalOffset ?? 0;
            grid.ItemsSource = rows;
            foreach (var sd in sorts) grid.Items.SortDescriptions.Add(sd);
            for (int i = 0; i < directions.Count && i < grid.Columns.Count; i++) grid.Columns[i].SortDirection = directions[i];
            if (selected != null)
                grid.SelectedItem = rows.FirstOrDefault(s => s.Source == selected.Source && s.FilePath == selected.FilePath && s.Id == selected.Id);
            // The rows panel re-measures after this call returns; restoring the offset now would be clamped to the old extent.
            if (sv != null && offset > 0)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (grid.ItemsSource == rows) sv.ScrollToVerticalOffset(offset);   // skip if a newer refresh replaced the rows
                }));
        }

        // ---------------- sessions: recent list, search, model filter and status chips ----------------
        void ApplyRecentFilter()
        {
            var term = RecentSearch.Text?.Trim() ?? "";
            RecentSearchHint.Visibility = RecentSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var model = ModelFilter.SelectedIndex > 0 ? ModelFilter.SelectedItem as string : null;
            var project = projectFilter;
            ProjectFilterChip.Visibility = project == null ? Visibility.Collapsed : Visibility.Visible;
            ProjectFilterText.Text = project ?? "";
            AutomationProperties.SetName(ProjectFilterChip, project == null ? "" : "Remove project filter: " + project);
            bool filtered = term != "" || model != null || project != null;
            var pool = !filtered ? last.Sessions : last.Sessions.Where(s => (model == null || s.Model == model) &&
                (project == null || string.Equals(s.ProjectShort, project, StringComparison.Ordinal)) &&
                (term == "" || (s.Title + " " + s.Project + " " + s.Model + " " + s.Id + " " + s.AgentType + " " + s.SourceName + " " + s.KindText)
                .IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();

            // Chip counts: among the sessions the search, model and project filters leave.
            int working = 0, needs = 0, review = 0, idle = 0;
            foreach (var s in pool)
                switch (OverviewBuilder.StatusBucket(s))
                {
                    case "working": working++; break;
                    case "needs": needs++; break;
                    case "review": review++; break;
                    default: idle++; break;
                }
            StatusCountAll.Text = pool.Count.ToString("N0");
            StatusCountWorking.Text = working.ToString("N0");
            StatusCountNeeds.Text = needs.ToString("N0");
            StatusCountReview.Text = review.ToString("N0");
            StatusCountIdle.Text = idle.ToString("N0");

            List<SessionInfo> list;
            if (!filtered && statusFilter == "all")
            {
                list = last.Sessions.Take(RecentCount).ToList();
                RecentTitle.Text = "Recent sessions";
                RecentSub.Text = last.Sessions.Count > RecentCount ? $"{RecentCount} of {last.Sessions.Count:N0} · double-click to read" : "double-click to read";
                RecentEmpty.Text = "No sessions yet.";
            }
            else
            {
                var all = statusFilter == "all" ? pool : pool.Where(s => OverviewBuilder.StatusBucket(s) == statusFilter).ToList();
                list = all.Take(SearchCap).ToList();
                bool search = term != "";
                string noun = search ? (all.Count == 1 ? "match" : "matches") : (all.Count == 1 ? "session" : "sessions");
                RecentTitle.Text = search ? "Search" : "Sessions";
                RecentSub.Text = all.Count == 0 ? (search ? "no matches" : "none")
                    : (all.Count > SearchCap ? $"first {SearchCap} of {all.Count:N0} {noun}" : $"{all.Count:N0} {noun}") + " · double-click to read";
                RecentEmpty.Text = !filtered ? "No sessions with this status right now."
                                             : "No sessions match. Clear the search or pick another filter.";
            }
            RecentGrid.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RecentEmpty.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (Changed("recent", model + "|" + project + "|" + term + "|" + statusFilter + "|" + SessionsSig(list))) ReplaceRows(RecentGrid, list);
        }

        // The project chip: removes the project filter.
        void ProjectFilterChip_Click(object sender, RoutedEventArgs e)
        {
            projectFilter = null;
            ApplyRecentFilter();
            if (RecentSearch.IsVisible) RecentSearch.Focus();   // the chip collapses; keep keyboard focus in the panel
        }

        void RecentSearch_Changed(object sender, TextChangedEventArgs e) => ApplyRecentFilter();

        void ModelFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ModelFilter.SelectedIndex >= 0) ApplyRecentFilter();
        }

        void StatusChip_Checked(object sender, RoutedEventArgs e)
        {
            if (!overviewInit || sender is not RadioButton { Tag: string filter }) return;
            statusFilter = filter;
            ApplyRecentFilter();
        }

        void OverviewSessions_Wheel(object sender, MouseWheelEventArgs e)
        {
            // Scroll long lists internally until the first or last row.
            var grid = sender == ActiveSessionsPanel ? ActiveGrid : RecentGrid;
            if (e.OriginalSource is DependencyObject target && (target == grid || grid.IsAncestorOf(target)) &&
                FindScroll(grid) is ScrollViewer rows &&
                (e.Delta > 0 ? rows.VerticalOffset > 0 : rows.VerticalOffset < rows.ScrollableHeight))
                return;

            e.Handled = true;
            OverviewScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = Mouse.MouseWheelEvent
            });
        }

        // A click on a Top models row filters the session table to that model; a Top projects row shows exactly that
        // project's sessions (a removable "Project:" chip). Each replaces the other filter, and a project click also
        // clears the search, so the table never comes up empty from a stale filter.
        void ShareRow_Click(object sender, MouseButtonEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            var row = (source as FrameworkElement)?.DataContext as GroupRow ?? (source as FrameworkContentElement)?.DataContext as GroupRow;
            if (row == null) return;
            if (sender == ModelsGrid)
            {
                if (ModelFilter.ItemsSource is not List<string> models) return;
                var i = models.IndexOf(row.Name);
                if (i <= 0) return;
                projectFilter = null;
                ModelFilter.SelectedIndex = i;
            }
            else
            {
                projectFilter = row.Name;
                ModelFilter.SelectedIndex = 0;
                RecentSearch.Text = "";
            }
            ApplyRecentFilter();   // the setters above only refresh the table when their value actually changed
            SessionsPanel.BringIntoView();
            e.Handled = true;
        }

        // ---------------- activity chart ----------------
        void OverviewMetric_Checked(object sender, RoutedEventArgs e)
        {
            if (!overviewInit || sender is not RadioButton { Tag: string metric } || metric == chartMetric) return;
            chartMetric = metric;
            if (App.Config.OverviewChartMetric != metric)
            {
                App.Config.OverviewChartMetric = metric;
                try { App.Config.Save(); } catch { }
            }
            BuildActivity();
        }

        string MetricText(double v) => chartMetric == "tokens" ? Util.Tokens((long)Math.Round(v)) : ((long)Math.Round(v)).ToString("N0");

        string MetricUnit(double v) => chartMetric switch
        {
            "messages" => v == 1 ? "message" : "messages",
            "tokens" => "tokens",
            _ => v == 1 ? "session" : "sessions"
        };

        // A round axis step, so about `target` gridlines cover `max` (steps of 1, 2 or 5 × 10ⁿ, never below 1).
        static double NiceStep(double max, int target)
        {
            var raw = max / target;
            var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            foreach (var m in new[] { 1.0, 2.0, 5.0, 10.0 })
                if (m * magnitude >= raw) return Math.Max(1, m * magnitude);
            return Math.Max(1, 10 * magnitude);
        }

        // One bar per day, in Accent, on faint gridlines; each day's tooltip has its exact numbers and tools.
        void BuildActivity()
        {
            var days = OverviewBuilder.Activity(last.Sessions, ActivityDays);
            var sig = chartMetric + "|" + string.Join(";", days.Select(d =>
                $"{d.Date:yyyyMMdd}:{d.Sessions}:{d.Messages}:{d.Tokens}:{string.Join(",", d.ByTool.Select(t => t.Tool + "=" + t.Sessions))}"));
            if (!Changed("activity", sig)) return;

            var values = days.Select(d => d.Value(chartMetric)).ToList();
            double total = values.Sum(), max = values.Max();
            var faint = Res("Faint");
            if (max <= 0)
            {
                OverviewActivitySummary.Text = $"No sessions in the last {ActivityDays} days.";
                OverviewActivityChart.Child = new TextBlock
                {
                    Text = "Nothing to chart yet", Foreground = faint, FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                return;
            }
            int busiest = 0;
            for (int i = 1; i < values.Count; i++) if (values[i] >= values[busiest]) busiest = i;   // ties: the latest day
            OverviewActivitySummary.Text = $"{MetricText(total)} {MetricUnit(total)} · " +
                $"{(chartMetric != "tokens" && total / ActivityDays < 10 ? (total / ActivityDays).ToString("0.#") : MetricText(total / ActivityDays))} a day on average · " +
                $"busiest {days[busiest].Date:ddd d MMM} ({MetricText(values[busiest])})";

            var step = NiceStep(max, 3);
            var top = Math.Ceiling(max / step) * step;
            int intervals = Math.Max(1, (int)Math.Round(top / step));
            var accent = Res("Accent");
            var accentHover = Res("AccentText");
            var line = Res("Line");
            var today = DateTime.Now.Date;

            var chart = new Grid();
            chart.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            chart.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            chart.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            chart.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Y axis: a label on each gridline (top, middle ones, and 0 at the baseline).
            var axis = new Grid { MinWidth = 24, Margin = new Thickness(0, 0, 8, 0) };
            var grid = new Grid();
            Grid.SetColumn(grid, 1);
            for (int k = 0; k < intervals; k++)
            {
                axis.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                var rule = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 1, 0, 0) };
                Grid.SetRow(rule, k);
                grid.Children.Add(rule);
            }
            for (int k = 0; k <= intervals; k++)
            {
                var label = new TextBlock
                {
                    Text = MetricText(top - k * step), FontSize = 10.5, Foreground = faint, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = k < intervals ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                    Margin = k < intervals ? new Thickness(0, -7, 0, 0) : new Thickness(0, 0, 0, -7)
                };
                Grid.SetRow(label, Math.Min(k, intervals - 1));
                axis.Children.Add(label);
            }
            var baseline = new Border { Height = 1, Background = Res("LineStrong"), VerticalAlignment = VerticalAlignment.Bottom };
            grid.Children.Add(baseline);
            chart.Children.Add(axis);
            chart.Children.Add(grid);

            // Bars, and the day labels under them (every other day, ending with today).
            var bars = new Grid();
            var dayLabels = new Grid();
            Grid.SetColumn(bars, 1);
            Grid.SetColumn(dayLabels, 1);
            Grid.SetRow(dayLabels, 1);
            for (int i = 0; i < days.Count; i++)
            {
                var d = days[i];
                var v = values[i];
                bars.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                dayLabels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var tip = d.Date.ToString("dddd d MMMM") + (d.Date == today ? " (today)" : "") + "\n" +
                    (d.Sessions == 0 ? "No sessions"
                        : $"{d.Sessions:N0} session{(d.Sessions == 1 ? "" : "s")} · {d.Messages:N0} message{(d.Messages == 1 ? "" : "s")} · {Util.Tokens(d.Tokens)} tokens" +
                          (d.ByTool.Count > 0 ? "\n" + string.Join(" · ", d.ByTool.Select(t => $"{t.Tool} {t.Sessions:N0}")) : ""));
                var slot = new Grid { Background = Brushes.Transparent, ToolTip = tip };   // the whole column answers the pointer
                ToolTipService.SetInitialShowDelay(slot, 150);
                AutomationProperties.SetName(slot, $"{d.Date:d MMMM}: {MetricText(v)} {MetricUnit(v)}");
                Grid.SetColumn(slot, i);
                if (v > 0)
                {
                    var shown = Math.Min(top, Math.Max(v, top * 0.02));   // a small day still shows a sliver
                    if (top - shown > 0) slot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(top - shown, GridUnitType.Star) });
                    slot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(shown, GridUnitType.Star) });
                    var bar = new Border { Background = accent, CornerRadius = new CornerRadius(3, 3, 0, 0), MaxWidth = 26, Margin = new Thickness(3, 0, 3, 0) };
                    Grid.SetRow(bar, slot.RowDefinitions.Count - 1);
                    CatSpots.SetKind(bar, CatSpotKind.Chart);   // the cat may sit on it (Cat\CatLayer.cs)
                    slot.Children.Add(bar);
                    slot.MouseEnter += (_, _) => bar.Background = accentHover;
                    slot.MouseLeave += (_, _) => bar.Background = accent;
                }
                bars.Children.Add(slot);

                if ((days.Count - 1 - i) % 2 == 0)
                {
                    var label = new TextBlock
                    {
                        Text = d.Date == today ? "Today" : d.Date.ToString("d MMM"), FontSize = 10.5, Foreground = faint,
                        HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(label, i);
                    dayLabels.Children.Add(label);
                }
            }
            chart.Children.Add(bars);
            chart.Children.Add(dayLabels);
            OverviewActivityChart.Child = chart;
        }
    }
}
