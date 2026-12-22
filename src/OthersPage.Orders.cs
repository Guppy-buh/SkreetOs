using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace SkreetOs
{
    // Asking the hub for something, and saying what became of it. One way in (Ask), so each button gets the same: once per click, the answer where you
    // asked, and the question about a key. What you write to the hub stays in memory only: no draft file, no log, no setting.
    public partial class OthersPage
    {
        // What the last order for an item led to. Id: the hub has it, and its list goes on saying what becomes of it.
        sealed class Answer { public string Text, Id, Target; public bool Bad; public RemoteCommand Last; }

        // Orders whose answer got lost, by id, until the hub says what became of them. The same can't be asked again meanwhile, or it might be done
        // twice. Took: what to do once it turns out that it was taken.
        sealed record LostOrder(string What, DateTime AtUtc, Action<RemoteCommand> Took);
        readonly Dictionary<string, LostOrder> lostOrders = new();
        internal static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(2);   // it isn't on the list at all: then nobody will ever say

        // What an order would do. For a message also its words, as the hub reads them: another one may go out.
        static string What(string command, string item, string text = null, IEnumerable<string> files = null) => command + "|" + item + (command == "chat.send" ? "\n" + text?.Trim() + "\n" + string.Join("\n", files ?? Array.Empty<string>()) : "");
        string LostAs(string what) => lostOrders.FirstOrDefault(l => l.Value.What == what && !Settled(l.Key, l.Value.AtUtc)).Key;
        bool Unknown(string what) => LostAs(what) != null;
        bool Settled(string id, DateTime at) => Now?.Command(id) is RemoteCommand c ? !OthersText.Lost(c) : DateTime.UtcNow - at > GiveUp;
        // It isn't known yet what became of something: the hub's list is followed also while nothing of it is on screen.
        internal bool Waits => lostOrders.Count > 0 || sent.Keys.Any(id => Now?.Command(id) is RemoteCommand c && OthersText.OnItsWay(c));
        // Nothing of the kind is on its way, and none got lost.
        bool Free(string command, string item) => !asking.Contains(command + "|" + item) && !Unknown(What(command, item));

        readonly HashSet<string> asking = new();                 // on their way right now: "command|item"
        readonly Dictionary<string, Answer> answers = new();     // by item (a task, chat, question or request)
        readonly HashSet<string> hidden = new();                 // finished orders you put away
        readonly HashSet<string> answered = new();               // permission requests you answered: once is enough
        int life;                                                // goes up when the pairing ends, so a late answer isn't kept

        // The question about a key, and doing a refused new task again (the sheet has its text). Tests put their own in.
        internal Func<SecretHit, bool> AskSecret;
        internal Func<string, Action> Again = _ => null;

        void ForgetOrders()
        {
            life++;
            asking.Clear();
            answers.Clear();
            lostOrders.Clear();
            launched.Clear();
            hidden.Clear();
            never.Clear();
            answered.Clear();
            clocks.Clear();
            armed = null;
        }

        void Say(string item, string text, bool bad = false) => answers[item] = new Answer { Text = text, Bad = bad };

        // True when the hub took it. box: where the text came from, which gets the keyboard back when it looks like a key.
        async Task<bool> Ask(string key, string item, OtherOrder order, Button from, TextBox box = null, Action<RemoteCommand> took = null)
        {
            if (feed == null || asking.Contains(key)) return false;   // a double click asks once
            var what = What(order.Command, item, order.Args.GetValueOrDefault("text") as string, order.Files);
            if (LostAs(what) is string before) { answers[item] = new Answer { Text = OthersText.AskedAlready, Id = before, Target = order.Target }; RenderDetail(); return false; }   // its line goes on saying what becomes of it
            asking.Add(key);
            int mine = life;
            bool had = from?.IsKeyboardFocused == true;
            Say(item, "Sending…");
            if (from != null) from.IsEnabled = false;
            RenderDetail();
            SecretHit edit = null;
            try
            {
                var c = Computer(order.Target);
                if (!OthersText.Usable(c)) { Say(item, OthersText.Problem(c), true); return false; }   // it went away since it was drawn
                var r = await Task.Run(() => feed.From.Order(order));
                if (life != mine) return false;
                if (r?.Secret is SecretHit hit)
                {
                    bool anyway = AskSecret != null ? AskSecret(hit) : SecretWarning.Ask(Window.GetWindow(this), hit);
                    if (life != mine) return false;
                    if (!anyway) { edit = hit; Say(item, "Not sent. Change the text, then send it again."); return false; }
                    r = await Task.Run(() => feed.From.Order(order with { Anyway = true }));
                    if (life != mine) return false;
                }
                if (r is { Command: null, Lost: string lost })
                {
                    // It may have been done, so this isn't a failure, and what you wrote stays where it is until it's known.
                    answers[item] = new Answer { Text = r.Problem, Id = lost, Target = order.Target };
                    lostOrders[lost] = new LostOrder(what, DateTime.UtcNow, took);
                    return false;
                }
                if (r?.Command is not RemoteCommand done) { Say(item, r?.Problem ?? r?.Secret?.Message ?? "That didn't work. Try again.", true); return false; }
                answers[item] = new Answer { Id = done.Id, Target = order.Target, Last = done };
                if (!OthersText.Taken(done)) return false;
                took?.Invoke(done);
                return true;
            }
            catch (Exception e)
            {
                if (life == mine) Say(item, "That didn't work: " + e.Message, true);
                return false;
            }
            finally
            {
                if (life == mine)
                {
                    asking.Remove(key);
                    feed.Check();   // the hub's list has it by now
                    Render();
                    if (had && from.IsVisible && from.IsEnabled && Keyboard.FocusedElement is null or Window) from.Focus();   // disabling it took the keyboard away
                    if (edit != null && box is { IsVisible: true })
                    {
                        box.Focus();
                        if (edit.Index >= 0 && edit.Index + edit.Length <= box.Text.Length) box.Select(edit.Index, edit.Length);
                    }
                }
            }
        }

        // The hub's list says how far each order is by now.
        RemoteCommand Latest(Answer a)
        {
            return a?.Id == null ? null : a.Last = Now?.Command(a.Id) ?? a.Last;
        }

        void ShowSaid(TextBlock t, string item)
        {
            var a = item == null ? null : answers.GetValueOrDefault(item);
            var c = Latest(a);
            // Put away, or done a while ago: then there's nothing left to say about it.
            if (c != null && (hidden.Contains(c.Id) || c.State == "Done" && (c.EndedUtc ?? c.AtUtc) < DateTime.UtcNow.AddMinutes(-2))) a = null;
            t.Foreground = a != null && (c != null ? OthersText.Bad(c) : a.Bad) ? Res("Danger") : Res("Muted");
            ShowText(t, a == null ? null : c != null ? OthersText.Said(c, NameOf(a.Target)) : a.Text);
        }

        // ---------------- what you asked for, per computer ----------------
        // On their way, not done, or done a moment ago. The newest first.
        List<RemoteCommand> Fresh(OtherSide s)
        {
            var now = DateTime.UtcNow;
            var all = s.Commands.Concat(never.Keys.Where(c => c.Owner == s.Uid)).Where(c => !hidden.Contains(c.Id)).OrderByDescending(c => c.AtUtc).ToList();
            // One that wasn't done is settled once you asked for the same again, or after a day. Not while your text can still be had back.
            var newer = new HashSet<(string, string)>();
            return all.Where(c =>
            {
                bool again = c.About != null && !newer.Add((c.Command, c.About));
                var ended = c.EndedUtc ?? c.AtUtc;
                return OthersText.OnItsWay(c) || OthersText.Lost(c) || (OthersText.Bad(c) ? CanAgain(c) || !again && ended > now.AddDays(-1) : ended > now.AddMinutes(-5));
            }).ToList();
        }

        // New tasks that never got to the hub, and the New task sheet was closed by then. Only known here.
        readonly Dictionary<RemoteCommand, Action> never = new();

        internal void NotTaken(string hub, string problem, string text, Action again)
        {
            var now = DateTime.UtcNow;
            never[new RemoteCommand("here " + Guid.NewGuid().ToString("N"), hub, "task.create", null, "NotSent", problem, text, now, now, now)] = again;
            if (IsVisible) Render();
            Asks?.Invoke();
        }

        // The sheet knows more about an order by now (Again).
        internal void Redraw() { if (IsVisible) Render(); Asks?.Invoke(); }

        internal event Action Asks;   // what was asked for changed without the hub saying so

        // For the task rail: how many are on their way, how many weren't done, and how many nobody knows yet.
        internal (int Going, int Failed, int Lost) Asked(OtherSide s) => Fresh(s) is var all ? (all.Count(OthersText.OnItsWay), all.Count(OthersText.Bad), all.Count(OthersText.Lost)) : default;

        void RenderAsked(OtherSide s)
        {
            const int Most = 12;
            var all = Fresh(s);
            var show = all.Take(Most).ToList();
            Show(AskedBox, show.Count > 0);
            Refill(AskedRows, string.Join("|", show.Select(c => $"{c.Id}/{c.State}/{c.Message}/{About(c)}/{CanAgain(c)}")) + "|" + all.Count, () =>
                show.Select(c => AskedRow(c, s.Computer)).Concat(all.Count > Most ? new UIElement[] { new TextBlock { Text = $"and {all.Count - Most} older", FontSize = 11, Foreground = Res("Faint") } } : Array.Empty<UIElement>()));
        }

        // Which task or chat it was for. What you wrote is only shown when there's nothing else to go by.
        string About(RemoteCommand c) =>
            Now.Task(c.About) is RemoteOtherTask t ? t.Key : Now.Chat(c.About) is RemoteOtherChat a ? a.Name : string.IsNullOrWhiteSpace(c.Text) ? null : Util.OneLine(c.Text, 60);

        bool CanAgain(RemoteCommand c) => OthersText.Bad(c) && (sent.ContainsKey(c.Id) || never.ContainsKey(c) || Again(c.Id) != null);

        UIElement AskedRow(RemoteCommand c, RemoteComputer on)
        {
            var row = new StackPanel { Margin = new Thickness(0, 2, 0, 6) };
            var about = About(c);
            var said = OthersText.Said(c, on.Name);
            row.Children.Add(new TextBlock { Text = OthersText.Name(c.Command) + (about == null ? "" : " · " + about), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = "Asked " + OthersText.When(c.AtUtc) });
            row.Children.Add(new TextBlock { Text = said, FontSize = 11, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 46, ToolTip = said, Foreground = OthersText.Bad(c) ? Res("Danger") : Res("Muted") });
            var buttons = new WrapPanel { Margin = new Thickness(-8, 0, 0, 0) };
            void Small(string text, string id, string say, Action run)
            {
                var b = new Button { Content = text, Style = (Style)FindResource("Quiet"), FontSize = 11, Padding = new Thickness(8, 2, 8, 2), Uid = id + c.Id };
                AutomationProperties.SetName(b, say);
                b.Click += (_, _) => run();
                buttons.Children.Add(b);
            }
            if (CanAgain(c)) Small("Edit and send again", "again ", "Edit and send again", () => { if (sent.TryGetValue(c.Id, out var s)) PutBack(c.Id, s); else if (never.Remove(c, out var again)) again(); else Again(c.Id)?.Invoke(); });
            if (c.About != open.Uid && (Now.Task(c.About) != null || Now.Chat(c.About) != null)) Small("Open", "open ", "Open " + about, () => Go(on.Uid, c.About));
            if (!OthersText.OnItsWay(c) && !OthersText.Lost(c)) Small("Hide", "hide ", "Hide: " + OthersText.Name(c.Command), () => { if (!never.Remove(c)) hidden.Add(c.Id); Render(); Asks?.Invoke(); });
            if (buttons.Children.Count > 0) row.Children.Add(buttons);
            return row;
        }

        // ---------------- permission requests and questions ----------------
        string armed;              // a risky one asks for a second click
        DateTime armedAt;
        readonly List<(Panel In, TextBlock Text, DateTime Until)> clocks = new();

        static readonly TimeSpan ArmFor = TimeSpan.FromSeconds(6), TooQuick = TimeSpan.FromMilliseconds(500);

        string CardSig(RemoteOtherApproval a)
        {
            var said = answers.GetValueOrDefault(a.Id);
            var c = Latest(said);
            return $"{a}/{OthersText.Usable(Computer(a.Owner))}/{Closed(a)}/{armed == a.Id}/{said?.Text}/{c?.State}/{c?.Message}";
        }

        // Answered already, or its time is over.
        bool Closed(RemoteOtherApproval a)
        {
            if (!Free("approval.answer", a.Id) || a.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow) return true;
            return answered.Contains(a.Id) && !(Latest(answers.GetValueOrDefault(a.Id)) is RemoteCommand c && OthersText.Bad(c));
        }

        void RenderApprovals(Panel into, IReadOnlyList<RemoteOtherApproval> all) => Refill(into, string.Join("|", all.Select(CardSig)), () =>
        {
            clocks.RemoveAll(c => c.In == into);
            return all.Select(a => ApprovalCard(into, a)).ToList();
        });

        UIElement ApprovalCard(Panel into, RemoteOtherApproval a)
        {
            var (ink, _, risk) = OthersLook.Risk(a);
            var panel = new StackPanel();
            var head = new DockPanel();
            var left = new TextBlock { Text = OthersText.Left(a.ExpiresUtc, DateTime.UtcNow), FontSize = 11, Foreground = Res("Muted"), Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(left, Dock.Right);
            clocks.Add((into, left, a.ExpiresUtc));
            head.Children.Add(left);
            head.Children.Add(new TextBlock { Text = "●", FontSize = 8, Foreground = Res("ToneNeedsYou"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            head.Children.Add(new TextBlock { Text = a.Agent + " asks", FontSize = 11, Foreground = Res("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(head);
            panel.Children.Add(new TextBlock { Text = (a.Summary ?? a.Tool ?? "").Replace("`", ""), FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            panel.Children.Add(new TextBlock { Text = risk + (string.IsNullOrWhiteSpace(a.RiskReason) ? "" : ": " + a.RiskReason), FontSize = 12, Foreground = ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            if (!string.IsNullOrWhiteSpace(a.Detail))
                panel.Children.Add(new Border
                {
                    Background = Res("Sunken"), CornerRadius = (CornerRadius)FindResource("RadiusSm"), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 6, 0, 0),
                    Child = new ScrollViewer
                    {
                        MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false,
                        Content = Named(new TextBox { Text = a.Detail, Style = (Style)FindResource("Read"), FontFamily = new("Cascadia Mono, Consolas"), FontSize = 12 }, "What it asks to do", "detail " + a.Id)
                    }
                });
            if (!string.IsNullOrWhiteSpace(a.Folder)) panel.Children.Add(new TextBlock { Text = a.Folder, FontSize = 11, Foreground = Res("Faint"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = a.Folder, Margin = new Thickness(0, 6, 0, 0) });
            if (OthersText.Usable(Computer(a.Owner)))
            {
                var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                void Choice(string text, string choice, string tip)
                {
                    var b = new Button { Content = text, Style = (Style)FindResource("Act"), IsEnabled = !Closed(a), ToolTip = tip, Uid = choice + " " + a.Id };
                    b.Click += (_, _) => AnswerTo(a, choice, b);
                    row.Children.Add(b);
                }
                Choice(a.Risk == "High" && armed == a.Id ? "Click again to allow" : "Allow once", "allow", "Allow this one time");
                Choice("Deny", "deny", "Say no; the agent goes on without it");
                if (a.CanStop) Choice("Deny and stop", "stop", "Say no and stop the agent");
                panel.Children.Add(row);
                var said = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Polite);
                ShowSaid(said, a.Id);
                panel.Children.Add(said);
            }
            return new Border { Background = Res("Raised"), BorderBrush = a.Risk == "High" ? Res("Danger") : Res("Line"), BorderThickness = new Thickness(1), CornerRadius = (CornerRadius)FindResource("Radius"), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6), Child = panel };
        }

        static T Named<T>(T e, string name, string uid = null) where T : UIElement
        {
            AutomationProperties.SetName(e, name);
            if (uid != null) e.Uid = uid;
            return e;
        }

        async void AnswerTo(RemoteOtherApproval a, string choice, Button b)
        {
            if (Closed(a)) return;
            if (choice == "allow" && a.Risk == "High")
            {
                var now = DateTime.UtcNow;
                if (armed != a.Id || now - armedAt > ArmFor) { (armed, armedAt) = (a.Id, now); RenderDetail(); return; }
                if (now - armedAt < TooQuick) return;   // a double click isn't a second thought
            }
            armed = null;
            answered.Add(a.Id);
            int mine = life;
            bool ok = await Ask("approval.answer|" + a.Id, a.Id, new OtherOrder(a.Owner, "approval.answer", new Dictionary<string, object> { ["approval"] = a.Id, ["choice"] = choice }), b);
            if (ok || life != mine) return;
            answered.Remove(a.Id);
            RenderDetail();
        }

        void TickCards()
        {
            var now = DateTime.UtcNow;
            bool over = false;
            foreach (var (_, text, until) in clocks)
            {
                var left = OthersText.Left(until, now);
                if (text.Text == left) continue;
                text.Text = left;
                over |= left == "ended";
            }
            if (armed != null && now - armedAt > ArmFor) { armed = null; over = true; }
            if (over) RenderDetail();
        }

        void RenderWait(object what)
        {
            var a = what as RemoteOtherApproval;
            var n = what as RemoteOtherNeed;
            var c = Computer(a?.Owner ?? n.Owner);
            WaitWhere.Text = (a != null ? "A permission request on " : "A question on ") + c?.Name;
            if (a != null) RenderApprovals(WaitCard, new[] { a });
            else Refill(WaitCard, n.ToString(), () => NeedCard(n));
            var chat = a != null ? Now.Chat(a.ChatUid) : null;
            var task = n != null ? Now.Task(n.TaskUid) : null;
            Show(WaitDone, n != null && OthersText.Usable(c));
            WaitDone.IsEnabled = n != null && Free("need.resolve", n.Uid) && !(Latest(answers.GetValueOrDefault(n.Uid)) is RemoteCommand done && OthersText.Taken(done));
            Show(WaitOpen, chat != null || task != null);
            WaitOpen.Content = chat != null ? "Open its chat" : task != null ? "Open " + task.Key : null;
            ShowSaid(WaitSaid, n?.Uid);   // a request says it on its card
            ShowText(WaitNote, OthersText.Problem(c));
        }

        IEnumerable<UIElement> NeedCard(RemoteOtherNeed n)
        {
            var head = new DockPanel();
            head.Children.Add(new TextBlock { Text = "●", FontSize = 8, Foreground = Res("ToneNeedsYou"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            var says = new[] { OthersText.Title(string.IsNullOrWhiteSpace(n.Reason) ? "decision" : n.Reason), n.TaskKey, n.Agent, OthersText.When(n.AtUtc) }.Where(x => !string.IsNullOrWhiteSpace(x));
            head.Children.Add(new TextBlock { Text = string.Join(" · ", says), FontSize = 12, Foreground = Res("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
            yield return head;
            yield return Named(new TextBox { Text = n.Text, Style = (Style)FindResource("Read"), FontSize = 14, Margin = new Thickness(0, 8, 0, 0) }, "Question", "need " + n.Uid);
        }

        void WaitDone_Click(object sender, RoutedEventArgs e)
        {
            if (Now?.Need(open.Uid) is RemoteOtherNeed n)
                _ = Ask("need.resolve|" + n.Uid, n.Uid, new OtherOrder(n.Owner, "need.resolve", new Dictionary<string, object> { ["need"] = n.Uid }), WaitDone);
        }

        void WaitOpen_Click(object sender, RoutedEventArgs e)
        {
            var to = Now?.Approval(open.Uid)?.ChatUid ?? Now?.Need(open.Uid)?.TaskUid;
            if (to != null) Go(computer, to);
        }
    }
}
