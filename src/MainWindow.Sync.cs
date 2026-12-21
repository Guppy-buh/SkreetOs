using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace SkreetOs
{
    // Settings → Connections → SkreetOs hub: pairs this PC with the always-on hub of its own profile (Sync\SyncPc.cs, docs/SYNC.md 8).
    // Without a pairing nothing runs, and pairing copies no tasks or chats yet.
    public partial class MainWindow
    {
        SyncPc sync;
        SyncOffer syncOffer;     // paired but not confirmed yet: the question that's showing
        string syncProblem;      // why the last thing you clicked didn't work
        bool syncBusy;

        void InitSync()
        {
            sync = new SyncPc(App.Snapshot ? null : SkreetStore.Shared, () => Profiles.Ready ? Profiles.Current : null, () => Profiles.DeviceId,
                CredentialVault.For(Profiles.Current), () => App.Config.Sync,
                b => Dispatcher.Invoke(() => { App.Config.Sync = b; App.Config.Save(); })) { Version = MainUpdates.InstalledRevision ?? "" };
            sync.Changed += () => Dispatcher.BeginInvoke(new Action(RenderSync));
            RenderSync();
        }

        // Called once SkreetOs is up (App.OnStartup), never in --snapshot mode.
        internal void StartSync() => _ = DoSync(() => { sync.Start(); return Task.CompletedTask; });

        internal void StopSync() => _ = sync.Stop();

        void RenderSync()
        {
            var profile = Profiles.Name(Profiles.Current);
            var row = App.Snapshot || SkreetStore.Shared is not { PairingReady: true } store ? null : store.Binding();
            bool asking = syncOffer != null, paired = row is { Paired: true, Binding.Confirmed: true };
            var s = sync.Status;
            SyncText.Text = syncProblem ?? (asking ? "" : !paired
                ? row is { Bound: true } ? $"Not paired. This PC belongs to its {profile} hub and can only be paired with that one again." : "Not paired. SkreetOs works the same without a hub."
                : s.State switch
                {
                    SyncState.Connected => $"Connected to your {profile} hub at {row.Binding.Address}. This version doesn't copy tasks or chats yet.",
                    SyncState.Stopped => s.Message,
                    SyncState.Offline => $"Paired with your {profile} hub at {row.Binding.Address}. {s.Message} SkreetOs keeps trying.",
                    _ => $"Connecting to your {profile} hub at {row.Binding.Address}…"
                });
            SyncText.Foreground = Res(syncProblem != null || paired && s.State == SyncState.Stopped ? "Danger" : "Muted");
            SyncText.Visibility = SyncText.Text == "" ? Visibility.Collapsed : Visibility.Visible;
            SyncLinkRow.Visibility = !paired && !asking ? Visibility.Visible : Visibility.Collapsed;
            SyncAsk.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
            if (asking)
                SyncAskText.Text = $"Pair this PC with your {Profiles.Name(syncOffer.Kind)} hub at {syncOffer.Address}? A later version will copy what's here to it: " +
                    $"{Count(syncOffer.Projects, "project")}, {Count(syncOffer.Tasks, "task")} and {Count(syncOffer.Chats, "chat")} now. This version copies nothing. " +
                    $"Once you say yes, this PC can't be paired with any other hub.";
            SyncPairedRow.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
            SyncRetryBtn.Visibility = s.State == SyncState.Stopped ? Visibility.Visible : Visibility.Collapsed;
            SyncCard.IsEnabled = !syncBusy;
        }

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
            catch (Exception ex) when (SyncPc.Network(ex)) { syncProblem = "The hub couldn't be reached. Is it on, and is Tailscale connected on both? Nothing was changed."; }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ProfileException or OperationCanceledException)
            { syncProblem = "That didn't work: " + ex.Message; }
            finally { syncBusy = false; RenderSync(); }
        }

        async void SyncPair_Click(object sender, RoutedEventArgs e)
        {
            var link = SyncLinkBox.Text;
            SyncLinkBox.Clear();   // it holds a one-time code
            await DoSync(async () => syncOffer = await sync.Pair(link));
        }

        async void SyncConfirm_Click(object sender, RoutedEventArgs e) => await DoSync(async () =>
        {
            await sync.Confirm();
            syncOffer = null;
        });

        async void SyncCancel_Click(object sender, RoutedEventArgs e) => await DoSync(async () =>
        {
            syncOffer = null;
            await sync.Unpair();
        });

        async void SyncUnpair_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "Unpair this PC from its hub? Your tasks and chats on this PC stay as they are.", "SkreetOs", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            await DoSync(async () =>
            {
                if (!await sync.Unpair()) syncProblem = "This PC is unpaired. The hub couldn't be told, so it still lists this PC; remove it there too.";
            });
        }

        void SyncRetry_Click(object sender, RoutedEventArgs e) => StartSync();
    }
}
