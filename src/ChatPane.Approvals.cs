using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // Live permission requests (Approvals.cs): while this pane's Claude turn waits on one, a card above the input says
    // what it wants to do, how risky that looks and how long it will wait, with Allow once / Allow for this chat / Deny.
    // Unanswered requests fall back to Claude's normal rule (denied in this mode) when they expire.
    public partial class ChatPane
    {
        public string HookToken => hookToken;
        public int PendingApprovals => approvalCards.Count;
        public event Action<ChatPane> ApprovalsChanged;

        readonly Dictionary<string, (ApprovalRequest Request, Border Card, TextBlock Countdown)> approvalCards = new();
        DispatcherTimer approvalClock;

        public void ShowApproval(ApprovalRequest r)
        {
            if (approvalCards.ContainsKey(r.Id)) return;
            var card = BuildApprovalCard(r, out var countdown);
            approvalCards[r.Id] = (r, card, countdown);
            ApprovalHost.Children.Add(card);
            if (approvalClock == null)
            {
                approvalClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                approvalClock.Tick += (s, e) => TickApprovals();
            }
            approvalClock.Start();
            TickApprovals();
            ApprovalsChanged?.Invoke(this);
        }

        // The request was answered (here or elsewhere), expired, or its turn ended.
        public void EndApproval(string id)
        {
            if (!approvalCards.Remove(id, out var entry)) return;
            ApprovalHost.Children.Remove(entry.Card);
            if (approvalCards.Count == 0) approvalClock?.Stop();
            ApprovalsChanged?.Invoke(this);
        }

        void ClearApprovals()
        {
            foreach (var id in approvalCards.Keys.ToList()) EndApproval(id);
        }

        // Answers this pane's oldest request (status bar / palette buttons).
        public bool AnswerOldestApproval(ApprovalChoice choice)
        {
            var first = approvalCards.Values.OrderBy(v => v.Request.AtUtc).FirstOrDefault();
            if (first.Request == null) return false;
            Answer(first.Request, choice);
            return true;
        }

        // --snapshot only: a demo request's token, as if a turn were running.
        internal void SnapshotHook(string token) => hookToken = token;

        // Answers one request from the phone (MainWindow.Remote.cs). False when it has already ended.
        internal bool AnswerApproval(string id, ApprovalChoice choice)
        {
            if (!approvalCards.TryGetValue(id, out var entry) || !Approvals.Pending.Any(r => r.Id == id)) return false;
            Answer(entry.Request, choice);
            return true;
        }

        // Tools you allowed live during the current turn (cleared when a turn starts or ends).
        readonly HashSet<string> allowedLive = new(StringComparer.OrdinalIgnoreCase);

        List<(string Rule, string What)> UnansweredDenials(List<(string Rule, string What)> denials) =>
            denials.Where(d => !allowedLive.Contains(d.Rule.Split('(')[0])).ToList();

        void Answer(ApprovalRequest r, ApprovalChoice choice)
        {
            if (choice is ApprovalChoice.AllowOnce or ApprovalChoice.AllowSession && r.Tool != null) allowedLive.Add(r.Tool);
            bool delivered = Approvals.Resolve(r.Id, choice);
            EndApproval(r.Id);
            if (!delivered) ShowStatus("That request has already ended.");
        }

        // Ends this turn's requests and stops listening to its hooks (turn finished, stopped or replaced).
        void ReleaseHook()
        {
            if (hookToken != null) Approvals.CancelForToken(hookToken);
            StatusPipe.Release(hookToken);
            ClearApprovals();
            allowedLive.Clear();
        }

        void TickApprovals()
        {
            var now = DateTime.UtcNow;
            foreach (var (r, card, countdown) in approvalCards.Values.ToList())
            {
                var left = r.ExpiresUtc - now;
                if (left <= TimeSpan.Zero) { EndApproval(r.Id); continue; }
                countdown.Text = left.TotalSeconds >= 60 ? $"{(int)left.TotalMinutes}:{left.Seconds:00} left" : $"{(int)left.TotalSeconds}s left";
            }
        }

        void ShowStatus(string text)
        {
            StatusText.Text = text;
            StatusText.Visibility = Visibility.Visible;
        }

        void ReviewRequest(ApprovalRequest r)
        {
            var dialog = new Window {
                Title = ToolName + " · Review details", Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 740, Height = 530, MinWidth = 360, MinHeight = 280,
                Background = (Brush)FindResource("Card"), Foreground = (Brush)FindResource("Text")
            };
            var panel = new DockPanel { Margin = new Thickness(18) };
            var header = new TextBlock { Text = r.Tool + "\n" + r.Summary, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0,0,0,12), FontWeight = FontWeights.SemiBold };
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            foreach (var (label, choice) in new[] { ("Back", (ApprovalChoice?)null), ("Decline", ApprovalChoice.Deny), ("Approve", ApprovalChoice.AllowOnce) })
            {
                var button = new Button { Content = label, IsCancel = choice == null, Margin = new Thickness(8,12,0,0), Padding = new Thickness(14,6,14,6) };
                button.Click += (_, _) => { if (choice.HasValue) { dialog.Close(); Answer(r, choice.Value); } };
                actions.Children.Add(button);
            }
            panel.Children.Add(new TextBox { IsReadOnly = true, Text = r.Detail ?? r.Summary, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10) });
            dialog.Content = panel;
            void ClosedRequest(string id, ApprovalChoice? choice)
            {
                if (id == r.Id) Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); }));
            }
            Approvals.Ended += ClosedRequest;
            try { if (Approvals.Pending.Any(x => x.Id == r.Id)) dialog.ShowDialog(); }
            finally { Approvals.Ended -= ClosedRequest; }
        }

        Border BuildApprovalCard(ApprovalRequest r, out TextBlock countdown)
        {
            Brush Res(string key) => (Brush)FindResource(key);
            var (tone, soft, label) = r.Risk switch
            {
                ApprovalRisk.High => (Res("Danger"), Res("DangerSoft"), "High risk"),
                ApprovalRisk.Medium => (Res("Warning"), Res("WarningSoft"), "Check"),
                _ => (Res("Good"), Res("AccentSoft"), "Low risk")
            };

            var panel = new StackPanel();

            // header: shield · "Claude wants to …" · risk pill · countdown
            var head = new DockPanel { LastChildFill = true };
            countdown = new TextBlock { FontSize = 11, Foreground = Res("Faint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(countdown, Dock.Right);
            head.Children.Add(countdown);
            var pill = new Border
            {
                Background = soft,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = r.RiskReason,
                Child = new TextBlock { Text = label + (string.IsNullOrEmpty(r.RiskReason) ? "" : " · " + r.RiskReason), FontSize = 11, Foreground = tone }
            };
            DockPanel.SetDock(pill, Dock.Right);
            head.Children.Add(pill);
            var title = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
            title.Inlines.Add(new System.Windows.Documents.Run("  ") { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Foreground = tone });
            title.Inlines.Add(new System.Windows.Documents.Run(ToolName + " wants to ") { Foreground = Res("Muted") });
            // "Run `npm test`" reads "Claude wants to run npm test": lower-case verb, no Markdown backticks
            var what = (r.Summary ?? r.Tool ?? "").Replace("`", "");
            if (what.Length > 1 && char.IsUpper(what[0]) && char.IsLower(what[1])) what = char.ToLowerInvariant(what[0]) + what.Substring(1);
            title.Inlines.Add(new System.Windows.Documents.Run(what) { FontWeight = FontWeights.SemiBold });
            title.ToolTip = r.Summary;
            head.Children.Add(title);
            panel.Children.Add(head);

            // the exact command / path / URL, when it says more than the summary
            if (!string.IsNullOrWhiteSpace(r.Detail) && !(r.Summary ?? "").Contains(r.Detail.Trim()))
                panel.Children.Add(new TextBox
                {
                    Text = r.Detail.Trim(),
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 11.5,
                    MaxHeight = 120,
                    Margin = new Thickness(0, 6, 0, 0),
                    Padding = new Thickness(6, 4, 6, 4),
                    BorderThickness = new Thickness(0),
                    Background = Res("Card"),
                    Foreground = Res("Text"),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                });

            // buttons
            var buttons = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            Button Btn(string text, string tip, ApprovalChoice choice, bool accent = false)
            {
                var b = new Button { Content = text, Padding = new Thickness(10, 3, 10, 4), Margin = new Thickness(0, 0, 6, 0), ToolTip = tip, FontSize = 12 };
                if (accent && TryFindResource("AccentButtonStyle") is Style s) b.Style = s;
                b.Click += (o, e) => Answer(r, choice);
                return b;
            }
            var review = new Button { Content = "Review details", Margin = new Thickness(0,0,6,0), Padding = new Thickness(10,3,10,4) };
            review.Click += (_, _) => ReviewRequest(r);
            buttons.Children.Add(review);
            buttons.Children.Add(Btn("Approve", "Approve this request", ApprovalChoice.AllowOnce, accent: r.Risk != ApprovalRisk.High));
            if (r.Suggestions.Count > 0)
                buttons.Children.Add(Btn("Allow for this chat", "Allow this and the same kind for the rest of this chat:\n" + string.Join("\n", r.Suggestions), ApprovalChoice.AllowSession));
            buttons.Children.Add(Btn("Decline", "Reject this request", ApprovalChoice.Deny));
            var more = new Button
            {
                Style = Res2("Quiet"),
                Content = "Deny and stop",
                FontSize = 12,
                Padding = new Thickness(8, 3, 8, 4),
                Foreground = Res("Muted"),
                ToolTip = "Tell Claude no and stop this turn"
            };
            more.Click += (o, e) => Answer(r, ApprovalChoice.DenyAndStop);
            if (Tool == "claude") buttons.Children.Add(more);
            panel.Children.Add(buttons);

            return new Border
            {
                Child = panel,
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(10, 7, 10, 8),
                CornerRadius = new CornerRadius(8),
                Background = Res("Sunken"),
                BorderBrush = r.Risk == ApprovalRisk.High ? tone : Res("LineStrong"),
                BorderThickness = new Thickness(1),
                ToolTip = null
            };
        }

        Style Res2(string key) => (Style)FindResource(key);
    }
}
