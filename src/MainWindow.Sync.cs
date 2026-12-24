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
                b => Dispatcher.Invoke(() => { App.Config.Sync = b; App.Config.Save(); })) { Version = MainUpdates.InstalledRevision ?? "", Local = new OpenChats(this), Host = new PhoneCommands(this) };
            sync.Changed += () => Dispatcher.BeginInvoke(new Action(RenderSync));
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += SyncNetworkChanged;   // often also when Windows wakes up, but not always
            Microsoft.Win32.SystemEvents.PowerModeChanged += SyncPowerChanged;
            RenderSync();
            InitOthers(sync.Others);
        }

        // What the hub hears of the open chats (Sync\SyncChats.cs), and passes on to the phone.
        sealed class OpenChats(MainWindow w) : ILocalChats
        {
            readonly SyncChats.Transcripts transcripts = new(() => App.Config);
            public Task<T> Look<T>(Func<LocalNow, T> look) => w.Dispatcher.InvokeAsync(() => look(w.ChatsNow()), DispatcherPriority.Background).Task;
            public IReadOnlyList<ChatMessage> Transcript(string provider, string sessionId) => transcripts.Read(provider, sessionId);
        }

        // What the phone may do here through the hub, once you said yes on the card (Sync\SyncCommands.cs, which has checked it): the same moves you
        // can make yourself, on the window's thread.
        sealed class PhoneCommands(MainWindow w) : ICommandHost
        {
            public Task<T> On<T>(Func<T> run) => w.Dispatcher.InvokeAsync(run).Task;

            // The same chat can be open twice: then it's the one that's working.
            ChatPane Pane(string chat) => w.panes.Where(p => p.ChatUid == chat).OrderByDescending(p => p.Busy).FirstOrDefault();
            const string NotOpen = "That chat isn't open in SkreetOs there any more. Open it there, or start a new agent.";

            public string Send(string chat, string text, IReadOnlyList<string> files, PhoneCommand c) => Pane(chat) is ChatPane p ? p.SendRemote(text, files, c.SentUtc, c) : NotOpen;

            public CommandEnd Stop(string chat, Guid turn)
            {
                if (Pane(chat) is not ChatPane p) return CommandEnd.Refused(NotOpen);
                if (p.TurnId != turn) return CommandEnd.Refused("That turn has already ended, so nothing was stopped.");
                p.Stop();
                return CommandEnd.Done("Stopping " + p.PaneName);
            }

            public CommandEnd Answer(string approval, ApprovalChoice choice)
            {
                if (Approvals.Pending.FirstOrDefault(r => r.Id == approval) is not ApprovalRequest r || w.panes.FirstOrDefault(p => p.HookToken == r.Token) is not { DecidesPermissionsItself: false } p) return CommandEnd.Refused("That request has already ended.");
                if (choice == ApprovalChoice.DenyAndStop && p.Tool != "claude") return CommandEnd.Refused("That agent can only be allowed or denied from here.");
                return p.AnswerApproval(approval, choice) ? CommandEnd.Done(choice switch { ApprovalChoice.AllowOnce => "Allowed once", ApprovalChoice.DenyAndStop => "Denied, and stopped", _ => "Denied" }) : CommandEnd.Refused("That request has already ended.");
            }

            public void Read(string chat) => Pane(chat)?.ReadOnPhone();

            public CommandEnd AskOrchestrator(string text)
            {
                if (w.orch.Busy) return CommandEnd.Refused("The orchestrator is still thinking. Try again in a moment.");
                w.AskOrchestrator(text);
                return CommandEnd.Done("Sent");
            }

            public CommandEnd ClearOrchestrator()
            {
                if (w.orch == null || w.orch.Busy) return CommandEnd.Refused("The orchestrator is still thinking. Try again in a moment.");
                w.orch.Clear();
                w.RenderOrchHistory();
                return CommandEnd.Done("Chat cleared");
            }

            public CommandEnd Move(long task, TaskState to)
            {
                var t = SkreetStore.Shared.GetTask(task);
                return w.MoveTaskWithCare(task, to, byUser: true) ? CommandEnd.Done($"Moved {t.Key} to {StatusName(to)}") : CommandEnd.Refused(Domain.CantMove(t.Key, t.Status, to, byUser: true));
            }

            public async Task<CommandEnd> Launch(PhoneLaunch l, PhoneCommand c)
            {
                if (l.Task != null && w.panes.Any(p => p.TaskId == l.Task.Id && p.Busy)) return CommandEnd.Refused($"{l.Task.Key}'s agent is still working.");
                if (l.Task != null && w.launches.Starting(l.Task.Id)) return CommandEnd.Refused($"An agent is already being started on {l.Task.Key}.");
                var provider = l.Provider ?? ProviderOrDefault(null);
                if (!SkreetOs.Providers.IsChat(provider)) return CommandEnd.Refused("SkreetOs there doesn't know that agent.");
                if (ChatRunner.Availability(provider) is string problem) return CommandEnd.Refused(problem);
                if (!c.Begin()) return null;
                var prefs = App.Config.Tasks.For(provider);
                var job = w.launches.Enqueue(new NewTaskRequest
                {
                    TaskId = l.Task?.Id, Prompt = l.Prompt, Folder = l.Folder, Title = l.Title, Priority = l.Priority, Launch = true, Worktree = l.Worktree, OwedWorktree = l.Task != null, Provider = provider,
                    Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission, Files = l.Files, PhoneUtc = c.SentUtc, Halted = c.Halted, StartWaiting = l.StartWaiting
                });
                if (await job.Completion) return CommandEnd.Done("Started an agent on " + job.TaskKey);
                var why = (job.Error ?? "It couldn't be started").TrimEnd('.') + ".";
                // A new task is there by now, so asking for it again would make a second one.
                return l.Task == null && job.TaskKey != null ? CommandEnd.Done($"{job.TaskKey}{SyncCommand.NoAgent}{why} Start it from the task.") : CommandEnd.Refused(why);
            }

            public void Filed(long task, string prompt, bool named, bool ranked)
            {
                if (!named || !ranked) w.NameTaskLater(task, prompt, named ? null : Util.OneLine(prompt, 70), ranked);
            }

            public void Changed()
            {
                w.RefreshTasks();
                w.RefreshNeedsYou(force: true);
            }

            public void DropEnded() { foreach (var p in w.panes) p.DropEnded(); }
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
        void SyncPowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e) { if (e.Mode == Microsoft.Win32.PowerModes.Resume) sync.Hurry(); }

        // What the hub hears of this PC's usage (Sync\SyncPc.cs): the numbers its phone gets from GET /api/usage, from the scan that just ran. Only
        // while it's paired; SyncPc sends it only when something changed.
        void ShareUsage()
        {
            if (sync == null) return;
            var scan = last;
            _ = Task.Run(() =>
            {
                try { if (sync.SharesUsage) sync.ShareUsage(new UsageReport(scan, DateTime.Now).ForPhone()); }
                catch (Exception) { }   // the next scan tries again
            });
        }

        // Called once SkreetOs is up (App.OnStartup), never in --snapshot mode.
        internal void StartSync() => _ = DoSync(() => { sync.Start(); return Task.CompletedTask; });

        internal void StopSync()
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= SyncNetworkChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= SyncPowerChanged;
            sync.Closing();   // before the chats close: what's queued in them from the phone comes again after the next start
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
                    SyncState.Offline => $"{s.Message}{Last(s.Synced)} Your work here goes on, and changes are copied later. {Next(s.Retry)}",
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
                    $"The hub also hears what this PC's open chats are doing and which permission requests are waiting, for as long as this PC is connected. Your phone and your other {Profiles.Name(syncOffer.Kind)} PCs can see all of that; no other PC can control this one. " +
                    "Chat messages aren't copied, and your phone can't control this PC, unless you turn that on here afterwards. Files and sign-ins never are. Once you say yes, this PC only pairs with this hub, unless you replace it.";
            // Also for a PC that isn't paired any more but still belongs to a hub that's gone.
            SyncPairedRow.Visibility = (paired || row is { Bound: true }) && !asking && !syncReplacing ? Visibility.Visible : Visibility.Collapsed;
            SyncUnpairBtn.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
            SyncRetryBtn.Visibility = paired && s.State is SyncState.Stopped or SyncState.Offline ? Visibility.Visible : Visibility.Collapsed;
            SyncRetryBtn.Content = s.State == SyncState.Offline ? "Try now" : "Try again";
            SyncCard.IsEnabled = !syncBusy;
            RenderChatText(paired && !asking && !syncReplacing && SkreetStore.Shared.ChatTextReady, s.State == SyncState.Connected);
            RenderControl(paired && !asking && !syncReplacing && SkreetStore.Shared.ControlReady, s.State == SyncState.Connected);
        }

        // Whether the phone may use this PC through the hub. Another answer than the one about chat messages, and also only for this pairing.
        void RenderControl(bool show, bool connected)
        {
            SyncControlRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            bool on = sync.ControlAllowed;
            const string what = "start, message and stop agents, answer their permission requests (allow once or deny), create and change tasks, and look at the code that tasks changed";
            SyncControlText.Text = on
                ? $"Your phone can control this PC: {what}. Your other PCs can't. Agents it starts use the model and permission mode you saved here." + (connected && !sync.HubTakesCommands ? " That works once the hub is updated: it's too old for it now." : "")
                : $"Your phone and your other PCs can only look at this PC. If you allow control, a phone that's paired with this hub can {what}. Agents it starts use the model and permission mode you saved here; the phone can't change those, or any other setting. " +
                  "What you ask while this PC is off waits on the hub and is done when it's back. You can turn it off again here.";
            SyncControlOnBtn.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            SyncControlOffBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        async void SyncControlOn_Click(object sender, RoutedEventArgs e) => await DoSync(() => Task.Run(() => sync.AllowControl(true)));
        // At once and without a question: turning it off is never the dangerous one.
        async void SyncControlOff_Click(object sender, RoutedEventArgs e) => await DoSync(() => Task.Run(() => sync.AllowControl(false)));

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
                ChatTextAnswer.Deleting => "Chat messages aren't copied any more, and your other PCs can't show them. " + (connected ? "The hub is deleting the ones it has…" : "Both count, and the hub deletes the ones it has, as soon as this PC reaches it.") +
                    $" If you copy them again, the hub gets {what}, and your other {Profiles.Name(Profiles.Current)} PCs can show them too: a chat's messages only when someone opens it there. You can turn that off for them alone.",
                _ => $"Chat messages aren't copied. If you want to read them on your phone and on your other {Profiles.Name(Profiles.Current)} PCs, the hub can keep a copy: {what}. Files and pictures aren't copied. " +
                     "Another PC gets the messages of a chat only when someone opens that chat there. You're only asked once for this hub, and can turn it off again here, for your other PCs alone as well."
            };
            // Whoever said yes when the question only named the hub and the phone is asked again; until then it's no.
            var others = answer == ChatTextAnswer.Yes ? SkreetStore.Shared.ChatTextForOthers() : false;
            string profile = Profiles.Name(Profiles.Current);
            SyncOthersText.Text = others switch
            {
                true => $"Your other {profile} PCs can show them too, a chat's messages only when someone opens it there." + (connected && !sync.HubShowsOthers ? " That works once the hub is updated: it's too old for it now." : ""),
                false => $"Your other {profile} PCs can't show them." + (connected ? "" : " If they could until now, that counts as soon as this PC reaches the hub."),
                null => $"New: your other {profile} PCs can show these messages too, if you say yes. When someone opens a chat of this PC there, the hub passes on its messages: {what}. " +
                        "Nothing is passed on until you say so, and you can turn it off again here."
            };
            SyncOthersText.Visibility = answer == ChatTextAnswer.Yes ? Visibility.Visible : Visibility.Collapsed;
            SyncOthersOnBtn.Visibility = answer == ChatTextAnswer.Yes && others != true ? Visibility.Visible : Visibility.Collapsed;
            SyncOthersOffBtn.Visibility = answer == ChatTextAnswer.Yes && others != false ? Visibility.Visible : Visibility.Collapsed;
            SyncChatOnBtn.Visibility = answer == ChatTextAnswer.Yes ? Visibility.Collapsed : Visibility.Visible;
            SyncChatOffBtn.Visibility = answer == ChatTextAnswer.Yes ? Visibility.Visible : Visibility.Collapsed;
        }

        async void SyncChatOn_Click(object sender, RoutedEventArgs e) => await DoSync(() => Task.Run(() => sync.CopyChatText(true, others: true)));
        async void SyncOthersOn_Click(object sender, RoutedEventArgs e) => await DoSync(() => Task.Run(() => sync.CopyChatText(true, others: true)));
        async void SyncOthersOff_Click(object sender, RoutedEventArgs e) => await DoSync(() => Task.Run(() => sync.CopyChatText(true, others: false)));

        async void SyncChatOff_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "Stop copying chat messages? The hub deletes the ones it has, so you can't read them on your phone or your other PCs any more. Your chats on this PC stay as they are.", "SkreetOs", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await DoSync(() => Task.Run(() => sync.CopyChatText(false)));
        }

        static string Last(DateTime? synced) => synced is not DateTime at ? "" :
            " Last synced " + (at.ToLocalTime().Date == DateTime.Today ? "at " + at.ToLocalTime().ToString("t") : "on " + at.ToLocalTime().ToString("g")) + ".";

        static string Next(DateTime? retry) => retry is DateTime at && at > DateTime.UtcNow
            ? $"SkreetOs tries again by itself at {at.ToLocalTime():T}." : "SkreetOs keeps trying.";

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

        // Offline: the loop is waiting for its next try, so that try comes now. Stopped: the loop ended, so it starts again.
        void SyncRetry_Click(object sender, RoutedEventArgs e)
        {
            if (sync.Status.State == SyncState.Offline) sync.Hurry();
            else StartSync();
        }
    }
}
