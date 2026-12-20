using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // The bottom status bar, after Kairos IDE. Left: what calls for you (chat panes and chats in other windows), click
    // for the list and, below it, the recent alerts. Right: plan limits per provider, click one for its windows and reset times.
    // UpdateBottomBar runs on the 1-second status clock (and when the alerts change); visuals are rebuilt only when their
    // signature changes. The Chat tab's header counts the same things that call for you: "Chat (2)".
    public partial class MainWindow
    {
        // ---------------- attention summary ----------------
        sealed record AttentionEntry(AgentTone Tone, string Title, string Tool, string Project, DateTime? Since, ChatPane Pane, SessionInfo Session)
        {
            public string Sub => string.Join(" · ", new[] { Tool, Project, Since == null ? "" : Tones.Age(Since) + " ago" }
                                                    .Where(x => !string.IsNullOrEmpty(x)));
        }

        const int RecentAlertsShown = 20;   // the popup lists this many of the newest alerts (up to 100 are kept)

        string attentionSig;
        int alertsVersion;                  // bumped whenever the alert history changes (AlertsChanged)
        List<AttentionEntry> attentionShown = new List<AttentionEntry>();
        readonly List<TextBlock> attentionSubs = new List<TextBlock>();   // the popup rows' subtitles, so their ages can tick
        DateTime attentionClosed, planClosed;
        IInputElement popupReturnFocus;

        void UpdateBottomBar()
        {
            if (PruneEndedApprovals()) return;   // the removal already refreshed the bar (AlertsChanged)
            var entries = AttentionEntries();
            var sig = "alerts " + alertsVersion + "|" + string.Join("|", entries.Select(e =>
                $"{e.Tone}/{e.Title}/{e.Tool}/{e.Project}/{e.Since?.Ticks}/{e.Pane?.Number}/{e.Session?.ViewKey}"));
            attentionShown = entries;
            if (sig != attentionSig)
            {
                attentionSig = sig;
                BuildAttentionSummary(entries);
                ChatTab.Header = entries.Count == 0 ? "Chat" : $"Chat ({entries.Count})";
                if (AttentionPopup.IsOpen) BuildAttentionPanel();
            }
            else if (AttentionPopup.IsOpen)
                for (int i = 0; i < attentionSubs.Count && i < entries.Count; i++) attentionSubs[i].Text = entries[i].Sub;

            UpdatePlanMeters();
            if (PlanPopup.IsOpen)
            {
                if (PlanCardSig() != planCardSig) BuildPlanCard();
                else foreach (var tick in planCardTickers) tick();
            }
        }

        // Panes whose tone calls for you, then chats in other windows that do (a chat open in a pane counts once, as its pane).
        List<AttentionEntry> AttentionEntries()
        {
            var list = new List<AttentionEntry>();
            foreach (var p in panes)
            {
                var tone = p.Tone;
                if (!Tones.CallsForYou(tone)) continue;
                var folder = p.CurrentFolder.TrimEnd('\\', '/');
                var project = System.IO.Path.GetFileName(folder) is var name && name != "" ? name : folder;
                list.Add(new AttentionEntry(tone, p.ChatTitle, p.ToolName, project, p.ToneSinceUtc, p, null));
            }
            var inPanes = new HashSet<string>(panes.Where(p => p.Chat.SessionId != null).Select(p => p.Chat.SessionId));
            foreach (var s in last.Sessions)
            {
                if (s.Kind != "chat" || s.Tone is not AgentTone tone || !Tones.CallsForYou(tone)) continue;
                if (s.Id != null && inPanes.Contains(s.Id)) continue;
                var title = Util.OneLine(s.Title, 60);
                list.Add(new AttentionEntry(tone, title == "" ? "Untitled chat" : title, s.SourceName, s.ProjectShort, s.ToneSinceUtc, null, s));
            }
            return list.OrderBy(e => Tones.Rank(e.Tone)).ThenBy(e => e.Pane == null).ThenByDescending(e => e.Since ?? DateTime.MinValue).ToList();
        }

        // ---------------- next agent that needs you (Ctrl+Shift+J, Ctrl+K) ----------------
        readonly AgentJump agentJump = new();

        // The chat panes calling for you, most urgent first. Chats in other windows aren't included: going to one opens a copy.
        List<AttentionEntry> PanesNeedingYou() => AttentionEntries().Where(e => e.Pane != null).ToList();

        // Goes to the next of them. With none, opens the status bar's list, which says so and shows chats elsewhere and alerts.
        void JumpToNextAgent()
        {
            static string Id(AttentionEntry e) => $"{e.Pane.Number}|{e.Tone}|{e.Since?.Ticks}";
            var entries = PanesNeedingYou();
            var current = entries.FirstOrDefault(e => e.Pane.IsKeyboardFocusWithin);
            var next = agentJump.Next(entries.Select(Id).ToList(), current == null ? null : Id(current));
            if (next == null) { if (!AttentionPopup.IsOpen) AttentionSeg_Click(null, null); return; }
            AttentionPopup.IsOpen = false;
            CloseDrawer();
            ShowPane(entries.First(e => Id(e) == next).Pane);
        }

        static string CountText(AgentTone t, int n) => t switch
        {
            AgentTone.Error => n == 1 ? "1 error" : $"{n} errors",
            AgentTone.NeedsYou => n == 1 ? "1 needs you" : $"{n} need you",
            _ => $"{n} ready for review"
        };

        // "1 needs you · 2 ready for review", most urgent first, each part in its tone's colour; "All quiet" otherwise,
        // with "· 3 alerts" after it while there's alert history to look at.
        void BuildAttentionSummary(List<AttentionEntry> entries)
        {
            AttentionSummary.Children.Clear();
            var groups = entries.GroupBy(e => e.Tone).OrderBy(g => Tones.Rank(g.Key)).ToList();
            var faint = Res("Faint");
            if (groups.Count == 0)
            {
                var alertsText = alerts.Count == 0 ? "" : alerts.Count == 1 ? "1 alert" : $"{alerts.Count} alerts";
                AttentionSummary.Children.Add(BarText(alertsText == "" ? "All quiet" : "All quiet · " + alertsText, faint));
                AttentionSeg.ToolTip = alertsText == "" ? "Nothing needs you right now. Click to check."
                                                        : "Nothing needs you right now. Click to see the recent alerts.";
                AutomationProperties.SetName(AttentionSeg, alertsText == "" ? "All quiet" : "All quiet, " + alertsText);
                return;
            }
            var parts = new List<string>();
            for (int i = 0; i < groups.Count; i++)
            {
                if (i > 0) AttentionSummary.Children.Add(BarText(" · ", faint));
                var text = CountText(groups[i].Key, groups[i].Count());
                parts.Add(text);
                AttentionSummary.Children.Add(BarText(text, Tones.Brush(groups[i].Key)));
            }
            AttentionSeg.ToolTip = "Chats that need you, here and in other windows, and the recent alerts. Click to see them. Ctrl+Shift+J goes to the next pane that needs you.";
            AutomationProperties.SetName(AttentionSeg, string.Join(", ", parts));
        }

        TextBlock BarText(string text, Brush color, double size = 11) => new TextBlock
        {
            Text = text, Foreground = color, FontSize = size, FontFamily = FontFamily, VerticalAlignment = VerticalAlignment.Center
        };

        void AttentionSeg_Click(object sender, RoutedEventArgs e)
        {
            // Clicking the trigger while the popup is open closes it on mouse-down; don't reopen it on the click.
            if (AttentionPopup.IsOpen || DateTime.UtcNow - attentionClosed < TimeSpan.FromMilliseconds(250)) { AttentionPopup.IsOpen = false; return; }
            BuildAttentionPanel();
            AttentionPopup.IsOpen = true;
        }

        // One row per thing calling for you: title, "tool · project · age", and its tone pill. Click to go there.
        // Below them, the newest alerts: what happened, when and where, and the message. Click one to go there.
        void BuildAttentionPanel()
        {
            var offset = AttentionScroll.VerticalOffset;
            AttentionPanel.Children.Clear();
            attentionSubs.Clear();
            var muted = Res("Muted");
            var hover = Res("Hover");
            var radiusPill = (CornerRadius)FindResource("RadiusPill");
            if (attentionShown.Count == 0)
                AttentionPanel.Children.Add(new TextBlock { Text = "Nothing needs you right now.", Foreground = muted, FontSize = 12, Margin = new Thickness(6, 4, 6, 4) });
            else
                AttentionPanel.Children.Add(new TextBlock { Text = "Needs your attention", Foreground = muted, FontSize = 11, Margin = new Thickness(6, 2, 6, 4) });
            foreach (var entry in attentionShown)
            {
                var row = new Border
                {
                    Padding = new Thickness(6, 5, 6, 5), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                    ToolTip = entry.Pane != null ? "Go to this chat"
                            : "Open in a new pane. Messages you send there continue a copy, so the original isn't disturbed."
                };
                row.SetResourceReference(Border.CornerRadiusProperty, "RadiusSm");   // follows Appearance → Corner roundness
                row.MouseEnter += (_, _) => row.Background = hover;
                row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
                var target = entry;
                row.MouseLeftButtonUp += (_, _) => OpenFromAttention(target.Pane, target.Session);

                var dock = new DockPanel();
                var pill = new Border
                {
                    CornerRadius = radiusPill, Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(8, 1, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top, Background = Tones.Brush(entry.Tone, soft: true),
                    Child = new TextBlock { Text = Tones.Label(entry.Tone), FontSize = 11, Foreground = Tones.Brush(entry.Tone) }
                };
                DockPanel.SetDock(pill, Dock.Right);
                dock.Children.Add(pill);
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = entry.Title, FontSize = 13, Foreground = Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis });
                var sub = new TextBlock { Text = entry.Sub, FontSize = 11, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
                attentionSubs.Add(sub);
                text.Children.Add(sub);
                dock.Children.Add(text);
                row.Child = dock;
                AutomationProperties.SetName(row, $"{Tones.Label(entry.Tone)}: {entry.Title}");
                AttentionPanel.Children.Add(row);
            }
            if (alerts.Count > 0) AddRecentAlerts(muted, hover);
            AttentionScroll.ScrollToVerticalOffset(offset);
        }

        // "Recent alerts" with a Clear button, then up to RecentAlertsShown rows, newest first, each with its own ✕.
        void AddRecentAlerts(Brush muted, Brush hover)
        {
            AttentionPanel.Children.Add(new Border { Height = 1, Background = Res("Line"), Margin = new Thickness(6, 6, 6, 4) });
            var head = new DockPanel { Margin = new Thickness(6, 0, 0, 2) };
            var clear = new Button
            {
                Style = (Style)FindResource("Quiet"), Content = "Clear", FontSize = 11, Padding = new Thickness(8, 1, 8, 2),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = "Dismiss every alert"
            };
            AutomationProperties.SetName(clear, "Clear alerts");
            clear.Click += (_, _) => { ClearAlerts(); AttentionCard.Focus(); };   // keep the keyboard in the card so Esc still closes it
            DockPanel.SetDock(clear, Dock.Right);
            head.Children.Add(clear);
            var title = alerts.Count > RecentAlertsShown ? $"Recent alerts · newest {RecentAlertsShown} of {alerts.Count}" : "Recent alerts";
            head.Children.Add(new TextBlock { Text = title, Foreground = muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            AttentionPanel.Children.Add(head);

            var faint = Res("Faint");
            var pillTemplate = (DataTemplate)FindResource("TonePill");
            var quiet = (Style)FindResource("Quiet");
            // Permission requests first: they stay until you answer them.
            foreach (var alert in alerts.Where(a => a.Pending).Concat(alerts.Where(a => !a.Pending).Take(RecentAlertsShown)))
            {
                var a = alert;
                var row = new Border
                {
                    Padding = new Thickness(6, 5, 2, 5), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                    ToolTip = a.Pane != null || a.Session != null ? "Go to what this alert is about" : null
                };
                row.SetResourceReference(Border.CornerRadiusProperty, "RadiusSm");
                row.MouseEnter += (_, _) => row.Background = hover;
                row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
                row.MouseLeftButtonUp += (_, _) => OpenFromAttention(a.Pane, a.Session);

                var dock = new DockPanel();
                // A button marks the mouse-up handled, so dismissing doesn't also open the alert.
                var dismiss = new Button
                {
                    Style = quiet, Content = "✕", FontSize = 10, Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top, ToolTip = "Dismiss"
                };
                AutomationProperties.SetName(dismiss, "Dismiss alert");
                dismiss.Click += (_, _) => { alerts.Remove(a); AttentionCard.Focus(); };
                if (a.Pending)
                {
                    // Deny just drops the request (Claude already stopped short of it). Allow runs it from the pane.
                    dismiss.Content = "Deny"; dismiss.FontSize = 11; dismiss.ToolTip = "Don't allow it. Removes this request.";
                    AutomationProperties.SetName(dismiss, "Deny permission request");
                    if (a.Kind == "waiting") { dismiss.Content = "Dismiss"; dismiss.ToolTip = "Answer it in that chat's own window. This only removes the alert."; }
                }
                if (a.ApprovalId != null)
                {
                    // a live request: Claude is waiting on it now (MainWindow.Orchestrator.cs)
                    dismiss.Content = "Decline";
                    dismiss.ToolTip = "Reject this request";
                    dismiss.Click += (_, _) => Approvals.Resolve(a.ApprovalId, ApprovalChoice.Deny);
                    var allowNow = new Button
                    {
                        Content = "Approve", FontSize = 11, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(4, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Top, Foreground = Res("AccentText"), Style = quiet,
                        ToolTip = "Approve this request"
                    };
                    AutomationProperties.SetName(allowNow, "Allow permission request");
                    allowNow.Click += (_, _) => { Approvals.Resolve(a.ApprovalId, ApprovalChoice.AllowOnce); alerts.Remove(a); AttentionCard.Focus(); };
                    DockPanel.SetDock(allowNow, Dock.Right);
                    dock.Children.Add(allowNow);
                }
                DockPanel.SetDock(dismiss, Dock.Right);
                dock.Children.Add(dismiss);

                var text = new StackPanel();
                var line = new DockPanel();
                var pill = new ContentControl { Content = a, ContentTemplate = pillTemplate, Focusable = false, Margin = new Thickness(0, 0, 6, 0) };
                DockPanel.SetDock(pill, Dock.Left);
                line.Children.Add(pill);
                line.Children.Add(new TextBlock { Text = a.Head, FontSize = 11, Foreground = faint, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                text.Children.Add(line);
                text.Children.Add(new TextBlock
                {
                    Text = a.Text, FontSize = 12, Foreground = Res("Text"), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = 52, Margin = new Thickness(0, 3, 0, 0)
                });
                dock.Children.Add(text);
                row.Child = dock;
                AutomationProperties.SetName(row, $"{a.PillText}, {a.Head}: {a.Text}");
                AttentionPanel.Children.Add(row);
            }
        }

        // What clicking a row does. A pane: the Chat tab and its input. A chat elsewhere: open it in a pane (marked as
        // viewed), via OpenAlert. The tab switches first so the pane's input can take focus once it's laid out.
        void OpenFromAttention(ChatPane pane, SessionInfo session)
        {
            AttentionPopup.IsOpen = false;
            Tabs.SelectedItem = ChatTab;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                OpenAlert(pane, session);
                UpdateBottomBar();
            }));
        }

        // ---------------- bar popups: focus and Esc ----------------
        // Each card takes keyboard focus while open so Esc reaches it; focus goes back where it was when it closes.
        void BarPopup_Opened(object sender, EventArgs e)
        {
            popupReturnFocus = Keyboard.FocusedElement;
            (((Popup)sender).Child as UIElement)?.Focus();
        }

        void BarPopup_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || (sender as FrameworkElement)?.Parent is not Popup popup) return;
            popup.IsOpen = false;
            e.Handled = true;
        }

        void AttentionPopup_Closed(object sender, EventArgs e)
        {
            attentionClosed = DateTime.UtcNow;
            RestoreFocus(AttentionCard);
        }

        void PlanPopup_Closed(object sender, EventArgs e)
        {
            planClosed = DateTime.UtcNow;
            planCardTickers.Clear();
            RestoreFocus(PlanCard);
        }

        void RestoreFocus(UIElement card)
        {
            var back = popupReturnFocus as UIElement;
            popupReturnFocus = null;
            if (!card.IsKeyboardFocusWithin && Keyboard.FocusedElement != null) return;
            if (back != null && back.IsVisible) back.Focus();
        }

        // ---------------- plan usage meters ----------------
        static readonly (string Tool, string Name)[] Providers = { ("claude", "Claude"), ("codex", "Codex") };
        string meterSig;
        double meterWidth = -1;
        string planCardTool;
        string planCardSig;
        readonly List<Action> planCardTickers = new List<Action>();   // update the open card's "Resets in" and "Updated" texts

        static bool Stale(PlanUsage.Window w) => DateTime.UtcNow - w.Seen > TimeSpan.FromMinutes(15);
        static string Pct(double f) => $"{Math.Round(Math.Clamp(f, 0, 1) * 100):0}%";

        // Same thresholds as the context ring: warning from 70%, danger from 90%.
        Brush LevelBrush(double f, string normal) => Res(f >= 0.9 ? "Danger" : f >= 0.7 ? "Warning" : normal);

        // "5 hours" -> "5h", "Weekly" -> "Wk", "Weekly Opus" -> "Wk Opus", "30 minutes" -> "30m".
        static string ShortLabel(string label) =>
            label == "Weekly" ? "Wk"
            : label.StartsWith("Weekly ") ? "Wk " + label.Substring(7)
            : label.EndsWith(" hours") ? label.Substring(0, label.Length - 6) + "h"
            : label.EndsWith(" minutes") ? label.Substring(0, label.Length - 8) + "m"
            : label;

        // The bar shows the short window (5 hours) and the weekly one; other windows only when nearly used up (90%+),
        // or the busiest one when neither is reported. Everything is in the details card.
        static PlanUsage.Window[] BarWindows(PlanUsage.Window[] all)
        {
            if (all.Length == 0) return all;
            var pick = new List<PlanUsage.Window>();
            var shortWindow = all.Where(w => !w.Label.StartsWith("Weekly")).OrderBy(w => w.Label == "5 hours" ? 0 : 1).FirstOrDefault();
            if (shortWindow != null) pick.Add(shortWindow);
            var weekly = all.FirstOrDefault(w => w.Label == "Weekly");
            if (weekly != null) pick.Add(weekly);
            if (pick.Count == 0) pick.Add(all[0]);   // Current() is ordered by fraction, busiest first
            foreach (var w in all)
                if (w.Fraction >= 0.9 && !pick.Contains(w)) pick.Add(w);
            return pick.ToArray();
        }

        // Short window first, then weekly, then the rest by name.
        static PlanUsage.Window[] CardWindows(PlanUsage.Window[] all) =>
            all.OrderBy(w => w.Label.StartsWith("Weekly") ? (w.Label == "Weekly" ? 1 : 2) : 0).ThenBy(w => w.Label).ToArray();

        void MeterHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged) UpdatePlanMeters();
        }

        // Fit stepping: full bars, then shorter bars, then percents only, then the provider's initial and percents.
        // The meters never change MeterHost's width (a star column), so rebuilding here can't loop.
        void UpdatePlanMeters()
        {
            var data = Providers.Select(p => (p.Tool, p.Name, Windows: BarWindows(PlanUsage.Current(p.Tool))))
                                .Where(p => p.Windows.Length > 0).ToList();
            var sig = string.Join("|", data.Select(d => d.Tool + ":" + string.Join(",", d.Windows.Select(w => $"{w.Label}={Pct(w.Fraction)}/{Stale(w)}"))));
            var width = Math.Floor(MeterHost.ActualWidth);
            if (sig == meterSig && width == meterWidth) return;
            meterSig = sig;
            meterWidth = width;

            StackPanel chosen = null;
            if (data.Count > 0)
                for (int mode = 0; mode <= 3; mode++)
                {
                    chosen = BuildMeters(data, mode);
                    chosen.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    if (chosen.DesiredSize.Width <= width - 2) break;   // 2px slack for layout rounding once attached
                }
            MeterHost.Child = chosen;

            if (!PlanPopup.IsOpen) return;
            // Keep the open card anchored to its provider's new button, or close it if that provider is gone.
            var anchor = chosen?.Children.OfType<Button>().FirstOrDefault(b => (string)b.Tag == planCardTool);
            if (anchor == null) PlanPopup.IsOpen = false;
            else PlanPopup.PlacementTarget = anchor;
        }

        StackPanel BuildMeters(List<(string Tool, string Name, PlanUsage.Window[] Windows)> data, int mode)
        {
            var muted = Res("Muted");
            var faint = Res("Faint");
            var text = Res("Text");
            var quiet = (Style)FindResource("Quiet");
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            foreach (var (tool, name, windows) in data)
            {
                bool allStale = windows.All(Stale);
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                var nameText = BarText(mode == 3 ? name.Substring(0, 1) : name, allStale ? faint : muted);
                nameText.FontWeight = FontWeights.SemiBold;
                content.Children.Add(nameText);
                foreach (var w in windows)
                {
                    bool stale = Stale(w);
                    if (mode < 3)
                    {
                        var label = BarText(ShortLabel(w.Label), stale ? faint : muted);
                        label.Margin = new Thickness(8, 0, 0, 0);
                        content.Children.Add(label);
                    }
                    if (mode < 2)
                    {
                        var bar = MeterBar(w.Fraction, mode == 0 ? 40 : 20, 4, stale ? faint : LevelBrush(w.Fraction, "Good"));
                        bar.Margin = new Thickness(5, 0, 0, 0);
                        content.Children.Add(bar);
                    }
                    var pct = BarText(Pct(w.Fraction), stale ? faint : w.Fraction >= 0.7 ? LevelBrush(w.Fraction, "Text") : text);
                    pct.Margin = new Thickness(mode == 3 ? 6 : 5, 0, 0, 0);
                    content.Children.Add(pct);
                }
                var button = new Button
                {
                    Style = quiet, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                    Content = content, Tag = tool, ToolTip = $"{name} plan limits" + (allStale ? " (may be out of date)" : "") + ". Click for details."
                };
                AutomationProperties.SetName(button, $"{name} plan usage: " + string.Join(", ", windows.Select(w => $"{w.Label} {Pct(w.Fraction)}")));
                button.Click += PlanProvider_Click;
                row.Children.Add(button);
            }
            return row;
        }

        // A small horizontal meter: Line track, coloured fill.
        FrameworkElement MeterBar(double fraction, double width, double height, Brush fill)
        {
            var g = new Grid { Width = width, Height = height, VerticalAlignment = VerticalAlignment.Center };
            var radius = new CornerRadius(height / 2);
            g.Children.Add(new Border { Background = Res("Line"), CornerRadius = radius });
            var f = Math.Clamp(fraction, 0, 1);
            if (f > 0)
                g.Children.Add(new Border { Background = fill, CornerRadius = radius, HorizontalAlignment = HorizontalAlignment.Left, Width = Math.Max(2, width * f) });
            return g;
        }

        void PlanProvider_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string tool) return;
            // A click on the open provider closes its card (the popup already closed on mouse-down); another provider opens its own.
            bool justClosed = DateTime.UtcNow - planClosed < TimeSpan.FromMilliseconds(250);
            if (tool == planCardTool && (PlanPopup.IsOpen || justClosed)) { PlanPopup.IsOpen = false; return; }
            PlanPopup.IsOpen = false;
            planCardTool = tool;
            PlanPopup.PlacementTarget = button;
            BuildPlanCard();
            PlanPopup.IsOpen = true;
        }

        // What the open card shows; it's rebuilt when this changes (the times tick in place).
        string PlanCardSig() => planCardTool + ":" + string.Join(",", PlanUsage.Current(planCardTool)
            .Select(w => $"{w.Label}={Pct(w.Fraction)}/{w.Reset.Ticks}/{w.Seen.Ticks}/{Stale(w)}"));

        // Every window of one provider: label, bar, percent, when it resets, and how fresh the reading is.
        void BuildPlanCard()
        {
            PlanPanel.Children.Clear();
            planCardTickers.Clear();
            var name = Providers.FirstOrDefault(p => p.Tool == planCardTool).Name ?? planCardTool;
            var windows = CardWindows(PlanUsage.Current(planCardTool));
            planCardSig = PlanCardSig();
            var fg = Res("Text");
            var muted = Res("Muted");
            var faint = Res("Faint");
            PlanPanel.Children.Add(new TextBlock { Text = name + " plan limits", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = fg, Margin = new Thickness(0, 0, 0, 6) });
            if (windows.Length == 0)
                PlanPanel.Children.Add(new TextBlock { Text = "No usage reported yet.", Foreground = muted, FontSize = 12 });
            foreach (var w in windows)
            {
                bool stale = Stale(w);
                var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
                g.Children.Add(new TextBlock { Text = w.Label, FontSize = 12, Foreground = stale ? faint : fg, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                var bar = MeterBar(w.Fraction, 110, 4, stale ? faint : LevelBrush(w.Fraction, "Good"));
                bar.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(bar, 1);
                g.Children.Add(bar);
                var pct = new TextBlock
                {
                    Text = Pct(w.Fraction), FontSize = 12, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = stale ? faint : w.Fraction >= 0.7 ? LevelBrush(w.Fraction, "Text") : fg
                };
                Grid.SetColumn(pct, 2);
                g.Children.Add(pct);
                PlanPanel.Children.Add(g);

                var reset = new TextBlock
                {
                    FontSize = 11, Foreground = stale ? faint : muted, Margin = new Thickness(0, 1, 0, 2),
                    ToolTip = "Resets " + w.Reset.ToLocalTime().ToString("ddd MMM d, h:mm tt")
                };
                var window = w;
                Action tick = () => reset.Text = "Resets in " + Until(window.Reset);
                tick();
                planCardTickers.Add(tick);
                PlanPanel.Children.Add(reset);
            }
            if (windows.Length > 0)
            {
                var seen = windows.Max(w => w.Seen);
                bool stale = windows.All(Stale);
                var updated = new TextBlock { FontSize = 11, Foreground = faint, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
                Action tick = () => updated.Text = "Updated " + Tones.Age(seen) + " ago" + (stale ? " · may be out of date" : "");
                tick();
                planCardTickers.Add(tick);
                PlanPanel.Children.Add(updated);
            }
            var more = new Button { Style = (Style)FindResource("Quiet"), Content = "All usage", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-8, 6, 0, 0), ToolTip = "Open the Usage page" };
            more.Click += (s, e) => { PlanPopup.IsOpen = false; UsageSettings_Click(s, e); };
            PlanPanel.Children.Add(more);
        }
    }
}
