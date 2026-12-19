using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SkreetOs
{
    // Settings → Usage: plan limits (Claude, Codex), tokens by tool and period, tokens per day, top models.
    public partial class MainWindow
    {
        void UsageSettings_Click(object sender, RoutedEventArgs e)
        {
            Tabs.SelectedItem = UsageTab;
            BuildUsage(force: true);
        }

        void BuildUsage(bool force = false)
        {
            var plans = new[] { "claude", "codex" }.SelectMany(t => PlanUsage.Current(t).Select(w => t + w.Label + w.Fraction.ToString("0.000") + w.Reset.Ticks));
            if (!Changed("usage", MinuteBucket + string.Join(";", plans) + SessionsSig(last.Sessions)) && !force) return;

            var fg = (Brush)FindResource("Text");
            var muted = (Brush)FindResource("Muted");
            var accent = (Brush)FindResource("Accent");
            var line = (Brush)FindResource("Line");
            UsagePanel.Children.Clear();

            StackPanel Card(string title, string note)
            {
                var body = new StackPanel();
                body.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 2) });
                if (note != null) body.Children.Add(new TextBlock { Text = note, Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
                UsagePanel.Children.Add(new Border
                {
                    Background = (Brush)FindResource("Card"), BorderBrush = line, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8), Child = body
                });
                return body;
            }

            Brush LevelColor(double f, Brush normal) => f >= 0.9 ? (Brush)FindResource("Danger") : f >= 0.7 ? (Brush)FindResource("Warning") : normal;

            // A labelled horizontal bar: label · bar · value, with an optional detail line under it.
            FrameworkElement Bar(string label, double fraction, string value, string detail, Brush color, string tip = null)
            {
                fraction = Math.Clamp(fraction, 0, 1);
                var g = new Grid { Margin = new Thickness(0, 3, 0, 3), ToolTip = tip };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
                g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) });
                var track = new Grid { Height = 6, VerticalAlignment = VerticalAlignment.Center };
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(fraction, 0.0001), GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1 - fraction, 0.0001), GridUnitType.Star) });
                var bg = new Border { Background = line, CornerRadius = new CornerRadius(3) };
                Grid.SetColumnSpan(bg, 2);
                track.Children.Add(bg);
                track.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(3) });
                Grid.SetColumn(track, 1);
                g.Children.Add(track);
                var v = new TextBlock { Text = value, TextAlignment = TextAlignment.Right, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(v, 2);
                g.Children.Add(v);
                if (detail == null) return g;
                var s = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
                s.Children.Add(g);
                s.Children.Add(new TextBlock { Text = detail, Foreground = muted, FontSize = 11, Margin = new Thickness(150, 0, 0, 0) });
                return s;
            }

            // ---- plan limits ----
            var limits = Card("Plan limits", "Your subscription's usage windows, shared by every chat on every device. Claude is checked every 5 minutes; Codex updates whenever a Codex chat runs.");
            foreach (var (tool, name) in new[] { ("claude", "Claude"), ("codex", "Codex (ChatGPT)") })
            {
                limits.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, Foreground = fg, Margin = new Thickness(0, 6, 0, 2) });
                var windows = PlanUsage.Current(tool).OrderBy(w => w.Label.StartsWith("Weekly") ? 1 : 0).ThenBy(w => w.Label).ToArray();
                if (windows.Length == 0)
                    limits.Children.Add(new TextBlock { Text = "No usage reported yet.", Foreground = muted, FontSize = 12 });
                foreach (var w in windows)
                    limits.Children.Add(Bar(w.Label, w.Fraction, $"{w.Fraction:P0} used",
                        $"Resets {w.Reset.ToLocalTime():ddd MMM d, h:mm tt} (in {Until(w.Reset)}) · reported {Util.Ago(w.Seen)}",
                        LevelColor(w.Fraction, accent)));
            }

            // ---- tokens by tool and period ----
            var now = DateTime.Now;
            var sessions = last.Sessions.Where(s => s.Tokens > 0).ToList();
            DateTime Local(SessionInfo s) => s.Updated.Kind == DateTimeKind.Local ? s.Updated : s.Updated.ToLocalTime();
            var tokens = Card("Tokens", "Tokens of the sessions last active in each period, from the history files each connected tool saves on this PC.");
            var periods = new (string Label, Func<SessionInfo, bool> In)[]
            {
                ("Today", s => Local(s).Date == now.Date),
                ("7 days", s => Local(s) >= now.Date.AddDays(-6)),
                ("30 days", s => Local(s) >= now.Date.AddDays(-29)),
                ("All time", s => true)
            };
            var table = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            foreach (var _ in periods) table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            void Cell(string text, int row, int col, bool head = false, string tip = null)
            {
                while (table.RowDefinitions.Count <= row) table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = new TextBlock
                {
                    Text = text, Margin = new Thickness(0, 3, 0, 3), ToolTip = tip,
                    Foreground = head ? muted : fg, FontSize = head ? 11 : 13,
                    TextAlignment = col == 0 ? TextAlignment.Left : TextAlignment.Right
                };
                Grid.SetRow(t, row); Grid.SetColumn(t, col);
                table.Children.Add(t);
            }
            Cell("TOOL", 0, 0, head: true);
            for (int c = 0; c < periods.Length; c++) Cell(periods[c].Label.ToUpperInvariant(), 0, c + 1, head: true);
            var tools = sessions.GroupBy(s => s.Source).OrderByDescending(g => g.Sum(s => s.Tokens)).ToList();
            int r = 1;
            foreach (var g in tools)
            {
                Cell(g.First().SourceName ?? g.Key, r, 0);
                for (int c = 0; c < periods.Length; c++)
                {
                    var list = g.Where(periods[c].In).ToList();
                    Cell(list.Count == 0 ? "—" : Util.Tokens(list.Sum(s => s.Tokens)), r, c + 1, tip: $"{list.Sum(s => s.Tokens):N0} tokens · {list.Count} sessions");
                }
                r++;
            }
            if (tools.Count > 1)
            {
                Cell("Total", r, 0);
                for (int c = 0; c < periods.Length; c++)
                {
                    var list = sessions.Where(periods[c].In).ToList();
                    Cell(Util.Tokens(list.Sum(s => s.Tokens)), r, c + 1, tip: $"{list.Sum(s => s.Tokens):N0} tokens · {list.Count} sessions");
                }
            }
            if (tools.Count == 0) tokens.Children.Add(new TextBlock { Text = "No token counts recorded yet.", Foreground = muted, FontSize = 12 });
            else tokens.Children.Add(table);
            var spent = panes.Sum(p => p.Chat.CostUsd);
            if (spent > 0)
                tokens.Children.Add(new TextBlock { Text = $"SkreetOs chat panes since launch: ≈ ${spent:0.00} (as reported by Claude Code)", Foreground = muted, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) });

            // ---- tokens per day, last 14 days ----
            var daily = Card("Daily tokens", "Last 14 days. Hover a bar for the exact count.");
            var days = Enumerable.Range(0, 14).Select(i => now.Date.AddDays(i - 13)).ToList();
            var perDay = days.Select(d => sessions.Where(s => Local(s).Date == d).Sum(s => s.Tokens)).ToList();
            var max = Math.Max(1, perDay.Max());
            var chart = new Grid { Height = 140, Margin = new Thickness(0, 4, 0, 0) };
            for (int i = 0; i < days.Count; i++)
            {
                chart.ColumnDefinitions.Add(new ColumnDefinition());
                var col = new DockPanel { Margin = new Thickness(3, 0, 3, 0), Background = Brushes.Transparent,
                                          ToolTip = $"{days[i]:ddd MMM d}: {perDay[i]:N0} tokens" };
                var label = new TextBlock { Text = days[i].ToString("M/d"), FontSize = 10, Foreground = days[i] == now.Date ? fg : muted, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
                DockPanel.SetDock(label, Dock.Bottom);
                col.Children.Add(label);
                // The count sits just above its bar; today's bar is full accent, other days slightly dimmer.
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
                stack.Children.Add(new TextBlock { Text = perDay[i] > 0 ? Util.Tokens(perDay[i]) : "", FontSize = 9, Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center });
                stack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(3, 3, 0, 0),
                    Height = perDay[i] == 0 ? 2 : Math.Max(3, 100.0 * perDay[i] / max),
                    Background = perDay[i] == 0 ? line : accent,
                    Opacity = perDay[i] == 0 || days[i] == now.Date ? 1 : 0.7
                });
                col.Children.Add(stack);
                Grid.SetColumn(col, i);
                chart.Children.Add(col);
            }
            daily.Children.Add(chart);

            // ---- top models, last 30 days ----
            var models = Card("Top models", "Last 30 days, by tokens.");
            var recent = sessions.Where(s => Local(s) >= now.Date.AddDays(-29) && !string.IsNullOrWhiteSpace(s.Model)).ToList();
            var total = Math.Max(1, recent.Sum(s => s.Tokens));
            var top = recent.GroupBy(s => s.Model).Select(g => (Model: g.Key, Tokens: g.Sum(s => s.Tokens), Count: g.Count(), Tool: g.First().SourceName))
                            .OrderByDescending(x => x.Tokens).Take(8).ToList();
            if (top.Count == 0) models.Children.Add(new TextBlock { Text = "No models recorded in the last 30 days.", Foreground = muted, FontSize = 12 });
            foreach (var m in top)
                models.Children.Add(Bar(m.Model, (double)m.Tokens / total, Util.Tokens(m.Tokens), null, accent,
                    $"{m.Model} ({m.Tool})\n{m.Tokens:N0} tokens · {m.Count} sessions · {(double)m.Tokens / total:P0} of the last 30 days"));
        }

        static string Until(DateTime utc)
        {
            var t = utc - DateTime.UtcNow;
            if (t.TotalMinutes < 1) return "under a minute";
            if (t.TotalHours < 1) return $"{(int)t.TotalMinutes}m";
            if (t.TotalDays < 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
            return $"{(int)t.TotalDays}d {t.Hours}h";
        }
    }
}
