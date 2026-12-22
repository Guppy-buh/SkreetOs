// Settings → Connections → SkreetOs hub in the real MainWindow, shown off-screen with a made-up database:
//   dotnet run --project tests -- --sync-pairing --live <folder for pictures>
// Never reads or writes your settings, database or Credential Manager, and connects to nothing.
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

static class SyncCardLive
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SkreetOs hub card: " + message);
        Console.WriteLine("  ok  " + message);
    }

    public static void Run(string dir, SkreetStore personal)
    {
        dir = Directory.CreateDirectory(dir).FullName;
        Exception error = null;
        var thread = new Thread(() => { try { Show(dir, personal); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
        Console.WriteLine("SkreetOs hub card checks passed.");
    }

    static void Show(string dir, SkreetStore personal)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var scratch = new ScratchFolder();
        AppConfig.FilePath = Path.Combine(scratch.Path, "config.json");
        App.Snapshot = true;   // no saved panes, schedules, tray or database
        App.Config = AppConfig.Load();
        CatLive.MakeApp();
        Themes.Current.Apply(new AppearanceSettings(), save: false);
        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        void Set(string field, object value) => typeof(MainWindow).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(w, value);
        void Settle()
        {
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.7) };
            t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
            t.Start();
            Dispatcher.PushFrame(frame);
        }
        var card = Named<Border>("SyncCard");
        void Shoot(string name)
        {
            Settle();   // the text above may have changed the layout
            card.BringIntoView();
            Settle();
            var image = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render((Visual)w.Content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(f);
        }

        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ConnectionsTab");
        Shoot("not-paired");
        var text = Named<TextBlock>("SyncText");
        Check(card.IsVisible && text.Text.StartsWith("Not paired.") && Named<StackPanel>("SyncLinkRow").IsVisible, "says it isn't paired and takes a link");

        // A made-up link of a Work hub on a Personal PC. It's refused before anything is sent, so the vault and the address are never used.
        Set("sync", new SyncPc(personal, () => Profile.Personal, () => new string('a', 32), null, () => null, _ => throw new InvalidOperationException("nothing may be saved")));
        var before = personal.Binding();
        Named<TextBox>("SyncLinkBox").Text = $"skreetos-pair://100.64.0.10:8388/#kind=Work&profile={new string('b', 32)}&key={new string('C', 64)}&code=ABCD-EFGH";
        Named<Button>("SyncPairBtn").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Shoot("wrong-profile");
        Check(text.Text.Contains("Work") && text.Text.Contains("Personal") && ((SolidColorBrush)text.Foreground).Color == ((SolidColorBrush)w.FindResource("Danger")).Color, "refuses it: " + text.Text);
        Check(Named<TextBox>("SyncLinkBox").Text == "" && personal.Binding() == before && card.IsEnabled, "keeps neither the link nor a pairing, and can be used again");

        Set("syncProblem", null);
        Set("syncOffer", new SyncOffer(Profile.Personal, "100.64.0.10:8387", 3, 1204, 1));
        typeof(MainWindow).GetMethod("RenderSync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, null);
        Shoot("question");
        Check(Named<StackPanel>("SyncAsk").IsVisible && !Named<StackPanel>("SyncLinkRow").IsVisible && Named<TextBlock>("SyncAskText").Text is var ask && ask.Contains("1,204 tasks") && ask.Contains("titles of 1 chat ") && ask.Contains("Chat messages aren't copied, and your phone can't control this PC, unless you turn that on") && ask.Contains("permission requests") && ask.Contains("your other Personal PCs can see all of that; no other PC can control this one"), "says what is copied, and who sees it, before it pairs");

        // Paired, in every state a pairing can be in. The database is the made-up one; nothing connects.
        Set("syncOffer", null);
        personal.SaveBinding(new SyncBinding(new string('b', 32), "Personal", new string('c', 32), new string('D', 64), "100.64.0.10:8387", true), new SyncKeyBlock(1, 4999));
        var shared = typeof(SkreetStore).GetProperty("Shared");
        shared.SetValue(null, personal);
        App.Snapshot = false;
        try
        {
            var pc = new SyncPc(personal, () => Profile.Personal, () => new string('a', 32), null, () => null, _ => throw new InvalidOperationException("nothing may be saved"));
            Set("sync", pc);
            var badge = Named<TextBlock>("SyncBadge");
            var at = DateTime.UtcNow.Date.AddDays(-2).AddHours(14);
            foreach (var (name, status, says, text2) in new[]
            {
                ("connecting", new SyncStatus(SyncState.Connecting), "Connecting", "Connecting to your Personal hub"),
                ("syncing", new SyncStatus(SyncState.Connected), "Syncing", "Copying to your Personal hub"),
                ("up-to-date", new SyncStatus(SyncState.Connected, UpToDate: true, Synced: at), "Up to date", "should have. Last synced on"),
                ("offline", new SyncStatus(SyncState.Offline, "The hub can't be reached right now.", Synced: at), "Offline", "Last synced on"),
                ("older-hub", new SyncStatus(SyncState.Connected, "The hub has an older version that doesn't take copies yet, so nothing is copied until it's updated."), "Waiting for the hub", "older version"),
                ("stopped", new SyncStatus(SyncState.Stopped, SyncRules.Say(SyncCode.WrongHub), SyncCode.WrongHub, Synced: at), "Stopped", "isn't the hub")
            })
            {
                typeof(SyncPc).GetProperty("Status").SetValue(pc, status);
                typeof(MainWindow).GetMethod("RenderSync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, null);
                Shoot("paired-" + name);
                Check(badge.IsVisible && badge.Text.EndsWith(says) && text.Text.Contains(text2) && Named<Button>("SyncUnpairBtn").IsVisible, $"{name}: {badge.Text}: {text.Text}");
                Check(Named<Button>("SyncRetryBtn").IsVisible == (status.State == SyncState.Stopped), "Try again only when it stopped");
            }
            // Chat messages: asked once, and never copied before the yes.
            void Render() => typeof(MainWindow).GetMethod("RenderSync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, null);
            var chatText = Named<TextBlock>("SyncChatText");
            Button on = Named<Button>("SyncChatOnBtn"), off = Named<Button>("SyncChatOffBtn");
            typeof(SyncPc).GetProperty("Status").SetValue(pc, new SyncStatus(SyncState.Connected, UpToDate: true, Synced: at));
            Render();
            Shoot("chat-messages-no");
            Check(on.IsVisible && !off.IsVisible && chatText.Text.StartsWith("Chat messages aren't copied.") && chatText.Text.Contains("newest 500") && chatText.Text.Contains("30 days") && personal.ChatText() == ChatTextAnswer.No, "says what a yes would copy, and hasn't taken it for given");
            on.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Shoot("chat-messages-yes");
            Check(personal.ChatText() == ChatTextAnswer.Yes && !on.IsVisible && off.IsVisible && chatText.Text.StartsWith("Chat messages are copied too"), "one click is the yes, and there's a way back");
            // The other PCs: part of the question now. Whoever said yes before that is asked again, and it's no until then.
            var othersText = Named<TextBlock>("SyncOthersText");
            Button othersOn = Named<Button>("SyncOthersOnBtn"), othersOff = Named<Button>("SyncOthersOffBtn");
            Check(personal.ChatTextForOthers() == true && othersText.Text.StartsWith("Your other Personal PCs can show them too") && !othersOn.IsVisible && othersOff.IsVisible, "that yes was asked for the other PCs too, and they can be left out");
            personal.Db.Exec("UPDATE sync_binding SET chat_others=NULL");
            Render();
            Shoot("chat-messages-asked-again");
            Check(othersText.Text.StartsWith("New:") && othersText.Text.Contains("Nothing is passed on until you say so") && othersOn.IsVisible && othersOff.IsVisible, "an earlier yes is asked again, and says what it's about");
            othersOff.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Shoot("chat-messages-phone-only");
            Check(personal.ChatTextForOthers() == false && personal.ChatText() == ChatTextAnswer.Yes && othersText.Text.StartsWith("Your other Personal PCs can't show them") && othersOn.IsVisible && !othersOff.IsVisible, "a no to them leaves the phone's copy");
            othersOn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle();
            Check(personal.ChatTextForOthers() == true && !othersOn.IsVisible, "and one click turns it on");
            typeof(SyncPc).GetProperty("HubTakesChats").SetValue(pc, false);
            Render();
            Check(chatText.Text.Contains("as soon as the hub is updated"), "says when the hub is too old");
            typeof(SyncPc).GetProperty("HubTakesChats").SetValue(pc, true);
            pc.CopyChatText(false).GetAwaiter().GetResult();   // the button asks first, in a box a test can't answer
            typeof(SyncPc).GetProperty("Status").SetValue(pc, new SyncStatus(SyncState.Offline, "The hub can't be reached right now.", Synced: at));
            Render();
            Shoot("chat-messages-deleting");
            Check(on.IsVisible && !off.IsVisible && chatText.Text.Contains("as soon as this PC reaches it") && chatText.Text.Contains("your other Personal PCs can show them too"), "says that the hub still has to delete them, and what another yes means");
            // Control from the phone: its own question, no until the click, and says what a yes allows.
            var control = Named<TextBlock>("SyncControlText");
            Button allow = Named<Button>("SyncControlOnBtn"), forbid = Named<Button>("SyncControlOffBtn");
            typeof(SyncPc).GetProperty("Status").SetValue(pc, new SyncStatus(SyncState.Connected, UpToDate: true, Synced: at));
            typeof(SyncPc).GetProperty("HubTakesCommands").SetValue(pc, true);
            Render();
            Shoot("control-no");
            Check(allow.IsVisible && !forbid.IsVisible && !pc.ControlAllowed && control.Text.StartsWith("Your phone and your other PCs can only look at this PC.") &&
                  new[] { "start, message and stop agents", "permission requests", "change tasks", "look at the code", "permission mode you saved here", "turn it off again" }.All(control.Text.Contains), "says plainly what a yes allows");
            allow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Shoot("control-yes");
            Check(pc.ControlAllowed && !allow.IsVisible && forbid.IsVisible && control.Text.StartsWith("Your phone can control this PC") && personal.ChatText() != ChatTextAnswer.Yes, "one click is the yes, and it isn't one for chat messages");
            typeof(SyncPc).GetProperty("HubTakesCommands").SetValue(pc, false);
            Render();
            Check(control.Text.Contains("once the hub is updated"), "says when the hub is too old for it");
            forbid.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle();
            Check(!pc.ControlAllowed && allow.IsVisible && !forbid.IsVisible, "and one click turns it off");
            Named<Button>("SyncReplaceBtn").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Shoot("replace");
            Check(Named<StackPanel>("SyncLinkRow").IsVisible && (string)Named<Button>("SyncPairBtn").Content == "Replace hub" && !Named<StackPanel>("SyncPairedRow").IsVisible && !Named<StackPanel>("SyncChatRow").IsVisible, "Replace hub asks for the new link");
            Check(((SolidColorBrush)text.Foreground).Color == ((SolidColorBrush)w.FindResource("Muted")).Color, "that isn't an error, so it isn't red");
            Named<Button>("SyncKeepBtn").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle();
            Check(!Named<StackPanel>("SyncLinkRow").IsVisible && Named<StackPanel>("SyncPairedRow").IsVisible && personal.Binding().Paired, "Cancel leaves everything as it was");
        }
        finally { App.Snapshot = true; shared.SetValue(null, null); }
        w.Close();
    }
}
