using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SkreetOs
{
    // Settings → Connections → SkreetOs hub: pairs this PC with the always-on hub of its own profile (Sync\SyncPc.cs, docs/SYNC.md 8).
    // Without a pairing nothing runs. Everything slow happens off the window's thread; the card only shows where it stands.
    public partial class MainWindow
    {
        SyncPc sync;
        SyncOffer syncOffer;     // paired but not confirmed yet: the question that's showing
        string syncProblem;      // why the last thing you clicked didn't work
        bool syncBusy, syncReplacing;   // replacing: the box takes a link of a new hub

        void InitSync()
        {
            sync = new SyncPc(App.Snapshot ? null : SkreetStore.Shared, () => Profiles.Ready ? Profiles.Current : null, () => Profiles.DeviceId,
                CredentialVault.For(Profiles.Current), () => App.Config.Sync,
                b => Dispatcher.Invoke(() => { App.Config.Sync = b; App.Config.Save(); })) { Version = MainUpdates.InstalledRevision ?? "", Local = new OpenChats(this) };
            sync.Changed += () => Dispatcher.BeginInvoke(new Action(RenderSync));
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += SyncNetworkChanged;   // also when Windows wakes up
            RenderSync();
        }

        // What the hub hears of the open chats (Sync\SyncChats.cs): the same as a phone that's paired with this PC sees (MainWindow.Remote.cs).
        sealed class OpenChats(MainWindow w) : ILocalChats
        {
            readonly SyncChats.Transcripts transcripts = new(() => App.Config);
            public Task<T> Look<T>(Func<LocalNow, T> look) => w.Dispatcher.InvokeAsync(() => look(w.ChatsNow()), DispatcherPriority.Background).Task;
            public IReadOnlyList<ChatMessage> Transcript(string provider, string sessionId) => transcripts.Read(provider, sessionId);
        }

        LocalNow ChatsNow()
        {
            var open = panes.Where(p => p.Busy || p.Chat.Messages.Count > 0 || p.Chat.SessionId != null).ToList();   // an empty pane isn't a chat yet
            return new LocalNow(
                open.Select(p => new LocalChat(p.ChatUid, p.Chat, p.Tone.ToString(), p.Busy ? p.RunDetail ?? p.StatusPhrase ?? p.Chat.Activity ?? "Working" : p.StatusPhrase, p.Busy, p.TurnId, p.QueuedCount)).ToList(),
                (from r in Approvals.Pending
                 let p = open.FirstOrDefault(p => p.HookToken == r.Token)
                 where p != null && !p.DecidesPermissionsItself
                 select new LocalApproval(r, p.ChatUid, p.Tool == "claude")).ToList(),
                orch?.Busy == true, orch?.Watching == true);
        }

        void SyncNetworkChanged(object sender, EventArgs e) => sync.Hurry();

        // Called once SkreetOs is up (App.OnStartup), never in --snapshot mode.
        internal void StartSync() => _ = DoSync(() => { sync.Start(); return Task.CompletedTask; });

        internal void StopSync()
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= SyncNetworkChanged;
            _ = sync.Stop();
        }

        void RenderSync()
        {
            var profile = Profiles.Name(Profiles.Current);
            var row = App.Snapshot || SkreetStore.Shared is not { PairingReady: true } store ? null : store.Binding();
            bool asking = syncOffer != null, paired = row is { Paired: true, Binding.Confirmed: true };
            var s = sync.Status;
            SyncText.Text = syncProblem ?? (asking ? "" : !paired
                ? row is { Bound: true } ? $"Not paired. This PC belongs to its {profile} hub and can only be paired with that one again, unless you replace it." : "Not paired. SkreetOs works the same without a hub."
                : s.State switch
                {
                    SyncState.Connected when s.Message != null => s.Message,
                    SyncState.Connected when s.UpToDate => $"Your {profile} hub at {row.Binding.Address} has a copy of everything it should have.{Last(s.Synced)}",
                    SyncState.Connected => $"Copying to your {profile} hub at {row.Binding.Address}…",
                    SyncState.Stopped => s.Message + Last(s.Synced),
                    SyncState.Offline => $"{s.Message}{Last(s.Synced)} Your work here goes on, and changes are copied later. SkreetOs keeps trying.",
                    _ => $"Connecting to your {profile} hub at {row.Binding.Address}…"
                });
            if (syncReplacing && syncProblem == null)
                SyncText.Text = $"Paste a link from your new {profile} hub. This PC then leaves the old one, and its copies are made again on the new one. Your tasks and chats here stay as they are.";
            var (badge, tone) = !paired || asking ? ("", "Muted") : s.State switch
            {
                SyncState.Connected when s.Message != null => ("Waiting for the hub", "Warning"),
                SyncState.Connected when s.UpToDate => ("Up to date", "Good"),
                SyncState.Connected => ("Syncing", "Accent"),
                SyncState.Stopped => ("Stopped", "Danger"),
                SyncState.Offline => ("Offline", "Warning"),
                _ => ("Connecting", "Muted")
            };
            SyncBadge.Text = "● " + badge;
            SyncBadge.Foreground = Res(tone);
            SyncBadge.Visibility = badge == "" ? Visibility.Collapsed : Visibility.Visible;
            SyncText.Foreground = Res(syncProblem != null || paired && !syncReplacing && s.State == SyncState.Stopped ? "Danger" : "Muted");
            SyncText.Visibility = SyncText.Text == "" ? Visibility.Collapsed : Visibility.Visible;
            SyncLinkRow.Visibility = (!paired || syncReplacing) && !asking ? Visibility.Visible : Visibility.Collapsed;
            SyncPairBtn.Content = syncReplacing ? "Replace hub" : "Pair with hub";
            SyncKeepBtn.Visibility = syncReplacing ? Visibility.Visible : Visibility.Collapsed;
            SyncAsk.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
            if (asking)
                SyncAskText.Text = $"Pair this PC with your {Profiles.Name(syncOffer.Kind)} hub at {syncOffer.Address}? This copies {Count(syncOffer.Projects, "project")}, {Count(syncOffer.Tasks, "task")} and the titles of {Count(syncOffer.Chats, "chat")} to it, " +
                    "with their agents, schedules, questions for you and the orchestrator chat, and keeps the copies up to date. Text that looks like a key is hidden first. " +
                    "The hub also hears what this PC's open chats are doing and which permission requests are waiting, for as long as this PC is connected. " +
                    "Chat messages aren't copied unless you turn that on here afterwards. Files and sign-ins never are. Once you say yes, this PC only pairs with this hub, unless you replace it.";
            // Also for a PC that isn't paired any more but still belongs to a hub that's gone.
            SyncPairedRow.Visibility = (paired || row is { Bound: true }) && !asking && !syncReplacing ? Visibility.Visible : Visibility.Collapsed;
            SyncUnpairBtn.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
            SyncRetryBtn.Visibility = paired && s.State == SyncState.Stopped ? Visibility.Visible : Visibility.Collapsed;
            SyncCard.IsEnabled = !syncBusy;
            RenderChatText(paired && !asking && !syncReplacing && SkreetStore.Shared.ChatTextReady, s.State == SyncState.Connected);
        }

        // Whether this PC's chat messages go to the hub too. Asked once: the answer stays with this pairing (SkreetStore.ChatText).
        void RenderChatText(bool show, bool connected)
        {
            SyncChatRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            var answer = SkreetStore.Shared.ChatText();
            const string what = "who wrote each message, its text and its time, and tool calls as one line each without what they returned. That's the newest 500 messages of every chat " +
                                "you keep in SkreetOs and used in the last 30 days. Text that looks like a key is hidden first";
            SyncChatText.Text = answer switch
            {
                ChatTextAnswer.Yes => (connected && !sync.HubTakesChats ? "Chat messages are copied too, as soon as the hub is updated: it's too old for them now."
                    : connected && sync.CopyingChats ? "Copying your chat messages…"
                    : "Chat messages are copied too, so you can read them on your phone.") + " The hub deletes those of a chat you haven't used for 30 days.",
                ChatTextAnswer.Deleting => "Chat messages aren't copied any more. " + (connected ? "The hub is deleting the ones it has…" : "The hub deletes the ones it has as soon as this PC reaches it."),
                _ => $"Chat messages aren't copied. If you want to read them on your phone, the hub can keep a copy: {what}. Files and pictures aren't copied. You're only asked once for this hub, and can turn it off again here."
            };
            SyncChatOnBtn.Visibility = answer == ChatTextAnswer.Yes ? Visibility.Collapsed : Visibility.Visible;
            SyncChatOffBtn.Visibility = answer == ChatTextAnswer.Yes ? Visibility.Visible : Visibility.Collapsed;
        }

        async void SyncChatOn_Click(object sender, RoutedEventArgs e) => await DoSync(() => Task.Run(() => sync.CopyChatText(true)));

        async void SyncChatOff_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "Stop copying chat messages? The hub deletes the ones it has, so you can't read them on your phone any more. Your chats on this PC stay as they are.", "SkreetOs", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await DoSync(() => Task.Run(() => sync.CopyChatText(false)));
        }

        static string Last(DateTime? synced) => synced is not DateTime at ? "" :
            " Last synced " + (at.ToLocalTime().Date == DateTime.Today ? "at " + at.ToLocalTime().ToString("t") : "on " + at.ToLocalTime().ToString("g")) + ".";

        static string Count(long n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";

        // One thing at a time. Whatever goes wrong is shown on the card, never thrown at the window.
        async Task DoSync(Func<Task> what)
        {
            if (syncBusy) return;
            syncBusy = true;
            syncProblem = null;
            RenderSync();
            try { await what(); }
            catch (SyncRefusedException ex) { syncProblem = ex.Message; }
            catch (SyncTroubleException ex) { syncProblem = ex.Message; }
            catch (Exception ex) when (SyncPc.Network(ex)) { syncProblem = "The hub couldn't be reached. Is it on, and is Tailscale connected on both? Nothing was changed."; }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ProfileException or OperationCanceledException)
            { syncProblem = "That didn't work: " + ex.Message; }
            finally { syncBusy = false; RenderSync(); }
        }

        async void SyncPair_Click(object sender, RoutedEventArgs e)
        {
            var link = SyncLinkBox.Text;
            SyncLinkBox.Clear();   // it holds a one-time code
            bool replace = syncReplacing;
            await DoSync(async () =>
            {
                // Off the window's thread: it reads the database and may have to end the old pairing first.
                syncOffer = await Task.Run(() => sync.Pair(link, replace));
                syncReplacing = false;
                if (!syncOffer.OldHubTold) syncProblem = "The hub you're replacing couldn't be told, so it still lists this PC and keeps its copies, with any chat messages. Remove it there too (--remove-pc).";
            });
        }

        void SyncReplace_Click(object sender, RoutedEventArgs e) => ShowReplacing(true);
        void SyncKeep_Click(object sender, RoutedEventArgs e) => ShowReplacing(false);

        void ShowReplacing(bool on)
        {
            syncReplacing = on;
            syncProblem = null;
            SyncLinkBox.Clear();
            RenderSync();
            if (on) SyncLinkBox.Focus();
        }

        async void SyncConfirm_Click(object sender, RoutedEventArgs e) => await DoSync(async () =>
        {
            await Task.Run(() => sync.Confirm());
            syncOffer = null;
        });

        async void SyncCancel_Click(object sender, RoutedEventArgs e) => await DoSync(async () =>
        {
            syncOffer = null;
            await Task.Run(sync.Unpair);
        });

        async void SyncUnpair_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "Unpair this PC from its hub? The hub deletes its copies of this PC's tasks and chats, with any chat messages, and this PC deletes its copies of other computers. Your tasks and chats on this PC stay as they are.", "SkreetOs", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await DoSync(async () =>
            {
                if (!await Task.Run(sync.Unpair)) syncProblem = "This PC is unpaired. The hub couldn't be told, so it still lists this PC and keeps its copies; remove it there too (--remove-pc).";
            });
        }

        void SyncRetry_Click(object sender, RoutedEventArgs e) => StartSync();
    }
}
