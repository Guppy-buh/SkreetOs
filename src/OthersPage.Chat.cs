using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SkreetOs
{
    // A chat of another computer: its copied messages, asked for about once a second while you look at it, and for the hub's own a box to write in.
    public partial class OthersPage
    {
        // The messages shown. A new one for each chat, so an answer that comes late never lands in another chat.
        sealed class Copy
        {
            public string Uid, Load, Rev, Problem;
            public long First;
            public bool Earlier, Loading, Known;
            public DateTime NotBefore;
            public readonly ObservableCollection<OthersMessage> Shown = new();
        }

        // What you're writing to a chat. In memory only.
        sealed class Draft { public string Text = ""; public readonly List<string> Files = new(); public bool Empty => string.IsNullOrWhiteSpace(Text) && Files.Count == 0; }
        sealed record SentText(string Chat, string Text, IReadOnlyList<string> Files);

        const int MostShown = 1000;
        readonly ChatScroll scroll;
        readonly Dictionary<string, Draft> drafts = new();
        readonly Dictionary<string, SentText> sent = new();      // by order: until it's done, so a refused one gives your text back
        Copy copy;
        bool putting;                                            // the box is being filled by code

        void ForgetChat()
        {
            drafts.Clear();
            sent.Clear();
            copy = null;
            Messages.ItemsSource = null;
            PutText("");
            ClearPanel(FileChips);
        }

        void PutText(string text)
        {
            putting = true;
            Input.Text = text;
            Input.CaretIndex = text.Length;
            putting = false;
            Hint();
        }

        Draft DraftOf(string chat) => drafts.TryGetValue(chat, out var d) ? d : drafts[chat] = new Draft();

        void OpenChat(string uid)
        {
            if (copy?.Uid == uid) return;
            copy = uid == null ? null : new Copy { Uid = uid };
            Messages.ItemsSource = copy?.Shown;
            foreach (var k in drafts.Where(d => d.Value.Empty).Select(d => d.Key).ToList()) drafts.Remove(k);
            PutText(uid == null ? "" : DraftOf(uid).Text);
            Input.IsUndoEnabled = false;   // Ctrl+Z must not bring back what was written to another chat
            Input.IsUndoEnabled = true;
            Poll();
        }

        // Only the chat you look at, one question at a time.
        async void Poll()
        {
            if (copy is not Copy c || c.Loading || !IsVisible || DateTime.UtcNow < c.NotBefore || Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
            c.Loading = true;
            OtherMessages r = null;
            string problem = null;
            try { r = await Task.Run(() => feed.From.Messages(c.Uid, null, c.Rev)); }
            catch (Exception e) { problem = e.Message; }
            c.Loading = false;
            if (copy != c) return;
            problem ??= r?.Problem;
            // Not every second when it doesn't work. No messages and no problem means that nothing is new.
            if (r is { Messages: null }) r = null;
            c.NotBefore = problem == null ? default : DateTime.UtcNow.AddSeconds(5);
            if (r != null && problem == null) Merge(c, r);
            if (problem == null && r == null && c.Problem == null && c.Known) return;
            (c.Problem, c.Known) = (problem, true);
            if (IsVisible && Now?.Chat(c.Uid) is RemoteOtherChat chat) RenderChat(chat);
        }

        // The newest messages. What was read before them stays while the numbers are the same (Load) and nothing is missing in between.
        void Merge(Copy c, OtherMessages r)
        {
            var news = r.Messages.Select(OthersMessage.From).ToList();
            bool goesOn = c.Load == r.Load && r.First >= c.First && r.First <= c.First + c.Shown.Count;
            if (!goesOn) { c.Shown.Clear(); c.First = r.First; }
            int from = (int)(r.First - c.First);
            if (from == 0) c.Earlier = r.Earlier;
            (c.Load, c.Rev) = (r.Load, r.Rev);
            for (int i = 0; i < news.Count; i++)
            {
                if (from + i >= c.Shown.Count) c.Shown.Add(news[i]);
                else if (!news[i].Same(c.Shown[from + i])) c.Shown[from + i] = news[i];
            }
            while (c.Shown.Count > from + news.Count) c.Shown.RemoveAt(c.Shown.Count - 1);
            // A chat that's left open for hours doesn't grow for ever. Not while you read further up; "Show earlier messages" gets them again.
            if (c.Shown.Count <= MostShown || !scroll.Following) return;
            while (c.Shown.Count > MostShown / 2) { c.Shown.RemoveAt(0); c.First++; }
            c.Earlier = true;
        }

        async void Earlier_Click(object sender, RoutedEventArgs e)
        {
            if (copy is not Copy c || !EarlierBtn.IsEnabled) return;
            EarlierBtn.IsEnabled = false;
            var (load, before) = (c.Load, c.First);
            string problem = null;
            try
            {
                var r = await Task.Run(() => feed.From.Messages(c.Uid, before));
                if (copy != c || c.Load != load || c.First != before) return;   // it changed meanwhile
                problem = r?.Problem;
                if (r == null || problem != null || r.Load != load) return;
                if (r.Messages is not { Count: > 0 }) { c.Earlier = false; return; }
                if (r.First + r.Messages.Count != before) return;
                scroll.Hold(() =>
                {
                    for (int i = r.Messages.Count - 1; i >= 0; i--) c.Shown.Insert(0, OthersMessage.From(r.Messages[i]));
                    (c.First, c.Earlier) = (r.First, r.Earlier);
                });
            }
            catch (Exception x) { problem = x.Message; }
            finally
            {
                EarlierBtn.IsEnabled = true;
                if (copy == c && Now?.Chat(c.Uid) is RemoteOtherChat chat)
                {
                    RenderChat(chat);
                    if (problem != null) ShowText(EarlierNote, "The earlier messages couldn't be loaded: " + problem);
                }
            }
        }

        void RenderChat(RemoteOtherChat chat)
        {
            var c = Computer(chat.Owner);
            bool on = OthersText.Usable(c), working = OthersText.Running(chat.Tone), box = on && chat.Open;
            ChatState.Text = chat.State;
            ChatState.Foreground = OthersLook.Tone(chat.Tone);
            ChatPill.Background = OthersLook.Tone(chat.Tone, soft: true);
            ChatName.Text = chat.Name;
            ChatWhere.Text = string.Join(" · ", new[] { "On " + c?.Name, chat.Tool, chat.Title == chat.Name ? null : chat.Title }.Where(x => !string.IsNullOrWhiteSpace(x)));
            ChatWhere.ToolTip = ChatName.ToolTip = string.IsNullOrWhiteSpace(chat.Title) ? null : chat.Title;
            Show(ChatTaskBtn, Now.Task(chat.TaskUid) != null);
            ChatTaskBtn.Content = "Open " + (chat.TaskKey ?? "task");

            // That PC doesn't show its messages here any more: they go at once, and so does an answer that's still on its way.
            if (c is { Hub: false, ChatText: false } && copy?.Shown.Count > 0) { copy = new Copy { Uid = chat.Uid }; Messages.ItemsSource = copy.Shown; }

            var m = copy;
            bool any = m?.Shown.Count > 0;
            Show(Messages, any);
            ShowText(ChatEmpty, any ? null : m?.Problem ?? (m?.Known == true ? "Nothing was said in this chat yet." : "Loading…"));
            Show(EarlierBtn, any && m.Earlier);
            ShowText(EarlierNote, any && !m.Earlier && m.First > 0 ? $"Older messages are only on {c?.Name}." : null);
            Show(EarlierRow, any && (m.Earlier || m.First > 0));

            ShowText(ChatDoing, !working ? null : string.Join(" · ", new[] { chat.Activity, chat.Queued > 0 ? $"{chat.Queued} queued" : null }.Where(x => !string.IsNullOrWhiteSpace(x))));
            RenderApprovals(ChatAsks, Side.Approvals.Where(a => a.ChatUid == chat.Uid).ToList());
            var notes = new[]
            {
                any && m.Problem != null ? "The newest messages couldn't be loaded: " + m.Problem : null,
                !on ? OthersText.Problem(c) : !chat.Open ? $"This chat isn't open on {c.Name}. Open it there to go on with it, or start a new agent." : null
            };
            ShowText(ChatNote, string.Join("\n", notes.Where(x => x != null)));
            ShowSaid(ChatSaid, chat.Uid);

            // The box goes because it can't be used right now: the keyboard goes to the messages, and what you wrote waits here.
            if (!box && Composer.IsKeyboardFocusWithin) { if (any) Messages.Focus(); else FocusRow(chat.Uid); }
            Show(Composer, box);
            if (!box) return;
            bool sending = asking.Contains("chat.send|" + chat.Uid);
            Input.IsReadOnly = sending;
            AutomationProperties.SetName(Input, "Message for " + chat.Name);
            InputHint.Text = working ? "Queue a message for after this turn" : "Message " + chat.Name;
            SendBtn.IsEnabled = MaySend(chat.Uid);
            AttachBtn.IsEnabled = !sending;
            Show(StopBtn, working && chat.TurnId != null);
            StopBtn.IsEnabled = Free("chat.stop", chat.Uid);
            RenderFiles(sending);
            Hint();
        }

        void Hint() => Show(InputHint, Input.Text == "");

        void RenderFiles(bool sending)
        {
            var d = DraftOf(copy.Uid);
            Refill(FileChips, copy.Uid + sending + string.Join("|", d.Files), () => d.Files.ToList().Select(f =>
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                line.Children.Add(new TextBlock { Text = Path.GetFileName(f), MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis });
                line.Children.Add(new TextBlock { Text = "\uE711", FontFamily = Glyphs, FontSize = 9, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                var b = new Button { Content = line, Style = (Style)FindResource("Act"), FontSize = 11, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 4, 4), IsEnabled = !sending, ToolTip = f + "\nClick to remove", Uid = "file " + f };
                b.Click += (_, _) => { d.Files.Remove(f); RenderDetail(); };
                return (UIElement)Named(b, "Remove " + Path.GetFileName(f));
            }));
        }

        // ---------------- writing ----------------
        void Input_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (InputHint == null) return;   // while the XAML loads
            Hint();
            if (putting || copy == null) return;
            DraftOf(copy.Uid).Text = Input.Text;
            SendBtn.IsEnabled = MaySend(copy.Uid);
        }

        // Not the same words again while nobody knows if they got there.
        bool MaySend(string chat) => !asking.Contains("chat.send|" + chat) && DraftOf(chat) is { Empty: false } d && !Unknown(What("chat.send", chat, d.Text, d.Files));

        void Input_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
            e.Handled = true;
            SendMessage();
        }

        void Send_Click(object sender, RoutedEventArgs e) => SendMessage();

        async void SendMessage()
        {
            if (copy is not Copy c || Now?.Chat(c.Uid) is not RemoteOtherChat { Open: true } chat || !OthersText.Usable(Computer(chat.Owner))) return;
            var d = DraftOf(chat.Uid);
            if (d.Empty || asking.Contains("chat.send|" + chat.Uid)) return;
            if (d.Text.Length > RemoteServer.MaxText)
            {
                Say(chat.Uid, $"This message is too long: {d.Text.Length:N0} characters, and the most is {RemoteServer.MaxText:N0}. Put the long part in a file and attach that.", true);
                RenderDetail();
                return;
            }
            var (text, files) = (d.Text, d.Files.ToList());
            var args = new Dictionary<string, object> { ["chat"] = chat.Uid, ["text"] = text };
            await Ask("chat.send|" + chat.Uid, chat.Uid, new OtherOrder(chat.Owner, "chat.send", args, Files: files.Count > 0 ? files : null), SendBtn, Input, done =>
            {
                // Taken: only now it leaves the box, and it's still known here in case the hub says no later.
                if (OthersText.OnItsWay(done)) sent[done.Id] = new SentText(chat.Uid, text, files);
                if (d.Text.Trim() != text.Trim()) return;   // the answer got lost and came later: by now you wrote something else
                d.Text = "";
                d.Files.RemoveAll(files.Contains);
                if (copy?.Uid != chat.Uid) return;
                PutText("");
                copy.NotBefore = default;
            }, id => sent[id] = new SentText(chat.Uid, text, files));   // you may write something else until it's known
        }

        // After every change: what became of the messages that were on their way.
        void Settle()
        {
            // An order whose answer got lost, and now it's known after all.
            foreach (var (id, l) in lostOrders.Where(l => Settled(l.Key)).ToList())
            {
                lostOrders.Remove(id);
                if (Now?.Command(id) is RemoteCommand found && OthersText.Taken(found)) l.Took?.Invoke(found);
            }
            foreach (var (id, s) in sent.ToList())
            {
                if (Now?.Command(id) is not RemoteCommand c || OthersText.OnItsWay(c) || OthersText.Lost(c)) continue;
                if (!OthersText.Bad(c)) { sent.Remove(id); continue; }
                if (c.State != "Unknown" && DraftOf(s.Chat) is var d && d.Text.Trim() == s.Text.Trim() && d.Files.SequenceEqual(s.Files)) { sent.Remove(id); continue; }   // it never left the box
                // It said no after all. An empty box gets your text back; else "Edit and send again" has it. Not when it may have got there.
                if (c.State != "Unknown" && Now.Chat(s.Chat) != null && DraftOf(s.Chat).Empty) Fill(id, s);
            }
        }

        // What's in the box by now isn't thrown away for it.
        void Fill(string id, SentText s)
        {
            sent.Remove(id);
            var d = DraftOf(s.Chat);
            d.Text = string.IsNullOrWhiteSpace(d.Text) || d.Text.Trim() == s.Text.Trim() ? s.Text : string.IsNullOrWhiteSpace(s.Text) ? d.Text : s.Text + "\n\n" + d.Text;
            var over = new List<string>();
            foreach (var f in s.Files.Where(f => !d.Files.Contains(f))) if (d.Files.Count < RemoteUploads.MaxPerMessage) d.Files.Add(f); else over.Add(Path.GetFileName(f));
            var said = Latest(answers.GetValueOrDefault(s.Chat)) is RemoteCommand was && OthersText.Bad(was) ? OthersText.Said(was, NameOf(was.Owner)).TrimEnd('.') + ". " : "";
            if (over.Count > 0) Say(s.Chat, $"{said}At most {RemoteUploads.MaxPerMessage} files go with one message, so these aren't attached: {string.Join(", ", over)}.", true);
            if (copy?.Uid == s.Chat) PutText(d.Text);
        }

        void PutBack(string id, SentText s)
        {
            Fill(id, s);
            hidden.Add(id);
            Go(computer, s.Chat);
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => { if (Input.IsVisible) Input.Focus(); }));
        }

        void Stop_Click(object sender, RoutedEventArgs e)
        {
            if (copy != null && Now?.Chat(copy.Uid) is RemoteOtherChat { TurnId: string turn } chat)
                _ = Ask("chat.stop|" + chat.Uid, chat.Uid, new OtherOrder(chat.Owner, "chat.stop", new Dictionary<string, object> { ["chat"] = chat.Uid, ["turn"] = turn }), StopBtn);
        }

        void ChatTask_Click(object sender, RoutedEventArgs e)
        {
            if (Now?.Chat(open.Uid)?.TaskUid is string t) Go(computer, t);
        }

        // ---------------- files ----------------
        void Files_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        void Files_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            e.Handled = true;
            AddFiles(files);
        }

        void Attach_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Files for the hub's agent", Filter = "All files|*.*|Images|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp" };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true) AddFiles(dlg.FileNames);
            Input.Focus();
        }

        internal void AddFiles(IEnumerable<string> paths)
        {
            if (copy == null || asking.Contains("chat.send|" + copy.Uid)) return;
            var d = DraftOf(copy.Uid);
            int folders = 0, over = 0;
            foreach (var p in paths)
            {
                if (Directory.Exists(p)) folders++;
                else if (d.Files.Contains(p, StringComparer.OrdinalIgnoreCase)) continue;
                else if (d.Files.Count >= RemoteUploads.MaxPerMessage) over++;
                else d.Files.Add(p);
            }
            if (over > 0) Say(copy.Uid, $"A message can have {RemoteUploads.MaxPerMessage} files at most, so {over} {(over == 1 ? "was" : "were")} left out.", true);
            else if (folders > 0) Say(copy.Uid, "A folder can't be sent. Zip it, or pick the files in it.", true);
            RenderDetail();
        }
    }
}
