using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // Using SkreetOs from a phone (Remote\RemoteServer.cs): what the web app can see and do (IRemoteHost, the same moves
    // you can make here), and Settings → Connections → iPhone access, which turns it on and pairs phones.
    public partial class MainWindow : IRemoteHost
    {
        const int RemoteMessages = 60, RemoteClosedTasks = 30;
        // Pane numbers start over with each launch. This prefix keeps a phone's old link from reaching another agent.
        readonly string remoteRun = Guid.NewGuid().ToString("N").Substring(0, 8);
        readonly SemaphoreSlim remoteApplying = new(1, 1);
        readonly DispatcherTimer remoteTimer = new() { Interval = TimeSpan.FromSeconds(15) };
        readonly DispatcherTimer remotePairClock = new() { Interval = TimeSpan.FromSeconds(1) };
        RemoteAuth remoteAuth;
        RemoteServer remote;
        TailscaleInfo tailscale = TailscaleInfo.None;
        string remoteBound, remoteProblem;   // what the server listens on now, and why it couldn't start
        bool fillingRemote;
        RemoteOptions remoteOptions;
        DateTime remoteOptionsAt;

        // ---------------- on and off ----------------
        void InitRemoteSettings()
        {
            var cfg = App.Config.Remote;
            remoteAuth = new RemoteAuth(App.Snapshot ? null : cfg.Devices);
            remote = new RemoteServer(this, remoteAuth);
            remoteAuth.Changed += list => Dispatcher.BeginInvoke(new Action(() => SaveRemoteDevices(list)));
            remoteAuth.Paired += d => Dispatcher.BeginInvoke(new Action(() =>
            {
                EndPairing();
                AddAlert(null, "info", $"{d.Name} can now use SkreetOs. Not you? Remove it under Settings → Connections.", who: "iPhone access");
            }));
            remoteTimer.Tick += async (s, e) => await CheckRemote();
            remotePairClock.Tick += (s, e) => TickPairing();

            fillingRemote = true;
            RemoteCheck.IsChecked = cfg.Enabled;
            RemotePortBox.Text = cfg.Port.ToString(CultureInfo.InvariantCulture);
            RemoteListenBox.SelectedItem = RemoteListenBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == cfg.Listen);
            fillingRemote = false;
            RenderRemote();
        }

        // Called once SkreetOs is up (App.OnStartup), never in --snapshot mode.
        internal async void StartRemote()
        {
            remoteTimer.Start();
            await ApplyRemote();
        }

        internal void StopRemote()
        {
            remoteTimer.Stop();
            _ = Task.Run(remote.StopAsync);
        }

        // Starts, moves or stops the server to match the settings and the PC's tailnet addresses.
        async Task ApplyRemote()
        {
            await remoteApplying.WaitAsync();
            try
            {
                var (on, mode, port) = (App.Config.Remote.Enabled, App.Config.Remote.Listen, App.Config.Remote.Port);
                if (!on)
                {
                    EndPairing();
                    await Task.Run(remote.StopAsync);
                    remoteBound = remoteProblem = null;
                    return;
                }
                tailscale = await RemoteNetwork.Find(port);
                remote.Tailscale = tailscale;
                var bind = $"{mode}|{port}|{string.Join(",", tailscale.Addresses)}";
                if (remote.Running && bind == remoteBound) return;
                try
                {
                    var listen = RemoteNetwork.ListenOn(mode, tailscale.Addresses);
                    await Task.Run(() => remote.StartAsync(listen, port, mode));
                    remoteBound = bind;
                    remoteProblem = null;
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                {
                    remoteBound = null;
                    remoteProblem = $"Couldn't listen on port {port}: {ex.Message.TrimEnd('.')}. Try another port.";
                }
            }
            finally
            {
                remoteApplying.Release();
                RenderRemote();
            }
        }

        // Tailscale came up, went away or got another address, or the port was taken last time.
        async Task CheckRemote()
        {
            if (!App.Config.Remote.Enabled || remoteApplying.CurrentCount == 0) return;
            var now = await Task.Run(RemoteNetwork.TailscaleAddresses);
            if (!remote.Running || !now.SequenceEqual(tailscale.Addresses)) await ApplyRemote();
        }

        void SaveRemoteDevices(List<RemoteDevice> list)
        {
            if (!App.Snapshot)
            {
                App.Config.Remote.Devices = list;
                try { App.Config.Save(); } catch { }
            }
            RenderRemote();
        }

        // ---------------- Settings → Connections → iPhone access ----------------
        // The address to open on the phone, or null while there is none.
        string RemoteAddress()
        {
            if (tailscale.ServeUrl != null) return tailscale.ServeUrl;
            var mode = App.Config.Remote.Listen;
            if (mode == "local") return null;
            var name = tailscale.DnsName ?? tailscale.Addresses.FirstOrDefault()?.ToString() ?? (mode == "all" ? RemoteNetwork.LanAddress() : null);
            return name == null ? null : $"http://{name}:{App.Config.Remote.Port}";
        }

        void RenderRemote()
        {
            bool on = App.Config.Remote.Enabled;
            var address = on && remote.Running ? RemoteAddress() : null;
            RemoteOn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            RemoteUrl.Text = address ?? "";
            RemoteUrlRow.Visibility = RemotePairBtn.Visibility = address != null ? Visibility.Visible : Visibility.Collapsed;
            RemoteServeBox.Text = $"tailscale serve --bg {App.Config.Remote.Port}";
            RemoteServeHelp.Visibility = tailscale.ServeUrl == null ? Visibility.Visible : Visibility.Collapsed;
            bool warn = remoteProblem != null || tailscale.Funnel;
            RemoteStatus.Text = remoteProblem
                ?? (!remote.Running ? "Starting…"
                : tailscale.Funnel ? "Tailscale Funnel is publishing this port to the internet. SkreetOs refuses those visitors, but turn it off: tailscale funnel reset"
                : tailscale.Addresses.Count == 0 && App.Config.Remote.Listen != "all"
                    ? (RemoteNetwork.Installed ? "Tailscale isn't connected on this PC. Sign in to it and the address appears here."
                                               : "Tailscale isn't installed on this PC. Get it from tailscale.com/download, sign in, and the address appears here.")
                : address == null ? "Only this PC can connect. Run the command below to give your tailnet an HTTPS address."
                : "On. Open this address on the phone:");
            RemoteStatus.Foreground = Res(warn ? "Danger" : "Muted");

            RemoteDevices.Children.Clear();
            foreach (var d in remoteAuth.Devices.OrderByDescending(d => d.LastSeenUtc))
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4), MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
                var remove = new Button { Content = "Remove", FontSize = 12, Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(12, 0, 0, 0) };
                AutomationProperties.SetName(remove, "Remove " + d.Name);
                var id = d.Id;
                remove.Click += (s, e) => remoteAuth.Remove(id);
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                row.Children.Add(new TextBlock
                {
                    Text = $"{d.Name} · paired {d.PairedUtc.ToLocalTime():d MMM yyyy} · last used {d.LastSeenUtc.ToLocalTime():d MMM, HH:mm}",
                    Foreground = Res("Muted"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
                });
                RemoteDevices.Children.Add(row);
            }
        }

        async void Remote_Click(object sender, RoutedEventArgs e)
        {
            App.Config.Remote.Enabled = RemoteCheck.IsChecked == true;
            App.Config.Save();
            RenderRemote();
            await ApplyRemote();
        }

        async void RemoteListen_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (fillingRemote || RemoteListenBox.SelectedItem is not ComboBoxItem { Tag: string mode } || mode == App.Config.Remote.Listen) return;
            App.Config.Remote.Listen = mode;
            App.Config.Save();
            EndPairing();   // its QR code holds the old address
            await ApplyRemote();
        }

        async void RemotePort_LostFocus(object sender, RoutedEventArgs e)
        {
            int port = int.TryParse(RemotePortBox.Text.Trim(), out var p) && RemoteNetwork.Port(p) == p ? p : App.Config.Remote.Port;
            RemotePortBox.Text = port.ToString(CultureInfo.InvariantCulture);
            if (port == App.Config.Remote.Port) return;
            App.Config.Remote.Port = port;
            App.Config.Save();
            EndPairing();
            await ApplyRemote();
        }

        async void RemoteRefresh_Click(object sender, RoutedEventArgs e) => await ApplyRemote();
        void RemoteCopyUrl_Click(object sender, RoutedEventArgs e) { try { Clipboard.SetText(RemoteUrl.Text); } catch { } }
        void RemoteCopyServe_Click(object sender, RoutedEventArgs e) { try { Clipboard.SetText(RemoteServeBox.Text); } catch { } }

        void RemotePair_Click(object sender, RoutedEventArgs e)
        {
            if (RemoteAddress() is not string address) return;
            var code = remoteAuth.NewCode();
            RemoteCode.Text = code;
            // After the #, which browsers never send: the code can't end up in anyone's log on the way.
            RemoteQr.Child = QrImage(address + "/#pair=" + code);
            RemotePairPanel.Visibility = Visibility.Visible;
            remotePairClock.Start();
            TickPairing();
        }

        void RemotePairCancel_Click(object sender, RoutedEventArgs e) => EndPairing();

        void TickPairing()
        {
            if (remoteAuth.CodeExpiresUtc is not DateTime until) { EndPairing(); return; }
            var left = until - DateTime.UtcNow;
            RemoteExpiry.Text = $"Works once, for {Math.Max(0, (int)left.TotalMinutes)}:{Math.Max(0, left.Seconds):00} more.";
        }

        void EndPairing()
        {
            remoteAuth.CancelCode();
            remotePairClock.Stop();
            RemotePairPanel.Visibility = Visibility.Collapsed;
            RemoteQr.Child = null;
            RemoteCode.Text = "";
        }

        // Always black on white, whatever the theme: cameras need the contrast.
        static FrameworkElement QrImage(string text)
        {
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
            var squares = new GeometryGroup();
            for (int y = 0; y < data.ModuleMatrix.Count; y++)
                for (int x = 0; x < data.ModuleMatrix.Count; x++)
                    if (data.ModuleMatrix[y][x]) squares.Children.Add(new RectangleGeometry(new Rect(x, y, 1.02, 1.02)));
            squares.Freeze();
            var qr = new System.Windows.Shapes.Path { Data = squares, Fill = Brushes.Black, Stretch = Stretch.Uniform, Width = 168, Height = 168 };
            AutomationProperties.SetName(qr, "Pairing QR code");
            return qr;
        }

        // ---------------- IRemoteHost ----------------
        Task<T> OnUi<T>(Func<Task<T>> run) => Dispatcher.InvokeAsync(run).Task.Unwrap();
        Task<T> OnUi<T>(Func<T> run) => Dispatcher.InvokeAsync(run).Task;

        string RemoteId(ChatPane p) => remoteRun + "-" + p.Number;
        ChatPane RemotePane(string id) => panes.FirstOrDefault(p => RemoteId(p) == id);
        TaskItem RemoteTaskItem(long id) => openTasks.Concat(closedTasks).FirstOrDefault(t => t.Id == id);

        static RemoteResult Did(string message) => new(true, message);
        static RemoteResult Couldnt(string why) => new(false, why);
        static readonly RemoteResult NoTask = Couldnt("That task isn't in SkreetOs any more."), NoAgent = Couldnt("That agent isn't open in SkreetOs any more.");

        Task<RemoteState> IRemoteHost.State() => OnUi(() =>
        {
            var keys = openTasks.Concat(closedTasks).ToDictionary(t => t.Id, t => t.Key);
            var tasks = openTasks.Concat(closedTasks.Take(RemoteClosedTasks)).Select(t => new RemoteTask(
                t.Id, t.Key, t.Title, t.Status.ToString(), t.Priority, t.Pinned, t.ProjectName, t.Branch,
                t.NextSchedule is ScheduleItem next ? ScheduleText(next) : null,
                Enum.GetValues<TaskState>().Where(to => Domain.CanMove(t.Status, to, byUser: true)).Select(to => to.ToString()).ToList(),
                t.Agents.Select(a =>
                {
                    var (text, tone) = AgentLine(a);
                    return new RemoteTaskAgent(text, tone?.ToString(), LivePane(a) is ChatPane p ? RemoteId(p) : null);
                }).ToList())).ToList();

            var agents = panes.Select(p => new RemoteAgent(
                RemoteId(p), p.PaneName, p.ToolName, p.LastPrompt, p.Tone.ToString(), Tones.Label(p.Tone),
                p.Busy ? p.RunDetail ?? p.StatusPhrase ?? p.Chat.Activity ?? "Working" : p.StatusPhrase, p.CurrentFolder,
                p.TaskId, p.TaskId is long id && keys.TryGetValue(id, out var key) ? key : null, p.QueuedCount,
                $"{p.Chat.Messages.Count}.{p.Chat.Messages.LastOrDefault()?.Text?.Length}.{p.Chat.Messages.LastOrDefault()?.Tools.Count}")).ToList();

            // Claude in Auto mode answers its own requests (ChatPane.DecidesPermissionsItself), so those aren't yours to answer.
            var approvals = (from r in Approvals.Pending
                             let p = panes.FirstOrDefault(p => p.HookToken == r.Token)
                             where p != null && !p.DecidesPermissionsItself
                             select new RemoteApproval(r.Id, RemoteId(p), p.PaneName, r.Tool, r.Summary, r.Detail, r.Folder, r.Risk.ToString(),
                                                       r.RiskReason, p.Tool == "claude", r.ExpiresUtc)).ToList();

            return new RemoteState(tasks, agents,
                needsYou.Select(n => new RemoteNeed(n.Id, n.TaskId, n.TaskKey, n.Agent, n.Reason, n.Text, n.CreatedUtc)).ToList(), approvals,
                new RemoteOrchestrator(orch.Busy, orch.Watching,
                    orch.History.TakeLast(RemoteMessages).Select(m => new RemoteMessage(m.Role, null, m.Text, null, m.AtUtc)).ToList()),
                RemoteChoices());
        });

        // Looks on disk for folders and CLIs, so at most twice a minute.
        RemoteOptions RemoteChoices()
        {
            if (remoteOptions != null && DateTime.UtcNow - remoteOptionsAt < TimeSpan.FromSeconds(30)) return remoteOptions;
            remoteOptionsAt = DateTime.UtcNow;
            var folders = new[] { App.Config.Tasks.Folder, App.Config.ChatFolder }.Concat(App.Config.Tasks.Projects)
                .Concat(openTasks.Select(t => t.ProjectFolder)).Concat(panes.Select(p => p.CurrentFolder))
                .Select(KnownFolder).Where(f => f != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var providers = SkreetOs.Providers.All.Where(p => ChatRunner.Availability(p.Id) == null).Select(p => new RemoteProvider(p.Id, p.Name)).ToList();
            return remoteOptions = new RemoteOptions(folders, folders.FirstOrDefault(), providers, ProviderOrDefault(null));
        }

        Task<RemoteTaskDetail> IRemoteHost.TaskDetail(long taskId) => OnUi(() =>
            RemoteTaskItem(taskId) is TaskItem t ? new RemoteTaskDetail(t.Id, t.Prompt, t.Summary, t.WorkFolder) : null);

        async Task<RemoteChanges> IRemoteHost.TaskChanges(long taskId)
        {
            var task = await OnUi(() => RemoteTaskItem(taskId));
            return await Task.Run(() => RemoteDiffs.List(task));
        }

        async Task<RemoteDiff> IRemoteHost.TaskDiff(long taskId, string fileId)
        {
            var task = await OnUi(() => RemoteTaskItem(taskId));
            return await Task.Run(() => RemoteDiffs.Diff(task, fileId));
        }

        // What the last scan found; asking doesn't start one.
        async Task<RemoteUsage> IRemoteHost.Usage()
        {
            var scan = await OnUi(() => last);
            return await Task.Run(() => new UsageReport(scan, DateTime.Now).ForPhone());
        }

        Task<IReadOnlyList<RemoteMessage>> IRemoteHost.AgentMessages(string agentId) => OnUi(() =>
            (IReadOnlyList<RemoteMessage>)RemotePane(agentId)?.Chat.Messages.TakeLast(RemoteMessages).Select(m => new RemoteMessage(
                m.IsUser ? "user" : "agent", m.IsUser ? null : string.IsNullOrEmpty(m.Model) ? m.Speaker : m.Model, Util.Clip(m.Text, RemoteServer.MaxText),
                m.Tools.Select(t => Util.OneLine(t.Name + (string.IsNullOrEmpty(t.Input) ? "" : ": " + t.Input), 300)).ToList(), m.Ts?.ToUniversalTime())).ToList());

        Task<RemoteResult> IRemoteHost.CreateTask(RemoteNewTask r) => OnUi(async () =>
        {
            // Only folders SkreetOs already works in, like the orchestrator.
            if (KnownFolder(r.Folder) is not string folder) return Couldnt("Pick a project folder SkreetOs already knows.");
            return await LaunchFromPhone(r.Launch, r.Provider, (provider, prefs) => new NewTaskRequest
            {
                Prompt = r.Prompt, Folder = folder, Title = string.IsNullOrWhiteSpace(r.Title) ? null : Util.OneLine(r.Title, 160), Priority = NormalPriority(r.Priority),
                Launch = r.Launch, Worktree = r.Launch && r.Worktree, Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission, Files = r.Files, PhoneUtc = DateTime.UtcNow
            });
        });

        Task<RemoteResult> IRemoteHost.CreateProject(string name) => OnUi(() =>
        {
            var (folder, problem) = ProjectFolders.Create(App.Config.Tasks, name);
            if (folder == null) return Couldnt(problem);
            if (!App.Snapshot) App.Config.Save();
            remoteOptions = null;
            return new(true, "Made " + folder, Folder: folder);
        });

        Task<RemoteResult> IRemoteHost.LaunchTask(long taskId, string provider, string prompt) => OnUi(async () =>
        {
            if (RemoteTaskItem(taskId) is not TaskItem t) return NoTask;
            if (panes.Any(p => p.TaskId == t.Id && p.Busy)) return Couldnt($"{t.Key}'s agent is still working.");
            return await LaunchFromPhone(true, provider, (id, prefs) => new NewTaskRequest
            {
                TaskId = t.Id, Prompt = string.IsNullOrWhiteSpace(prompt) ? t.Prompt ?? t.Title : prompt, Folder = t.WorkFolder,
                Launch = true, Provider = id, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission, PhoneUtc = DateTime.UtcNow
            });
        });

        // Files or launches through the same queue as New task, with that framework's saved model and permission mode.
        // A worktree of a big repository takes a while: after 20 s the phone is told it's still going.
        async Task<RemoteResult> LaunchFromPhone(bool launch, string provider, Func<string, LaunchPrefs, NewTaskRequest> request)
        {
            if (SkreetStore.Shared == null) return Couldnt("SkreetOs's history database couldn't be opened, so tasks can't be saved.");
            if (string.IsNullOrWhiteSpace(provider)) provider = ProviderOrDefault(null);
            if (!SkreetOs.Providers.IsChat(provider)) return Couldnt("SkreetOs doesn't know that agent.");
            if (launch && ChatRunner.Availability(provider) is string problem) return Couldnt(problem);
            var job = launches.Enqueue(request(provider, App.Config.Tasks.For(provider)));
            if (await Task.WhenAny(job.Completion, Task.Delay(TimeSpan.FromSeconds(20))) != job.Completion) return Did("Still starting. It shows up here when it's ready.");
            if (!await job.Completion) return Couldnt((job.Error ?? "It couldn't be started").TrimEnd('.') + ". You can retry it from the task queue in SkreetOs.");
            return launch ? new(true, $"Started an agent on {job.TaskKey}", panes.LastOrDefault(p => p.TaskId == job.TaskId) is ChatPane p ? RemoteId(p) : null) : Did($"Created {job.TaskKey}");
        }

        Task<RemoteResult> IRemoteHost.MoveTask(long taskId, string to) => OnUi(() =>
        {
            if (RemoteTaskItem(taskId) is not TaskItem t) return NoTask;
            if (ParseState(to) is not TaskState state) return Couldnt("Unknown column.");
            bool moved = MoveTaskWithCare(taskId, state, byUser: true);
            RefreshTasks();
            return moved ? Did($"Moved {t.Key} to {StatusName(state)}") : Couldnt($"{t.Key} can't move to {StatusName(state)} from where it is.");
        });

        Task<RemoteResult> IRemoteHost.SendToAgent(string agentId, string text, IReadOnlyList<string> files) => OnUi(() =>
        {
            if (RemotePane(agentId) is not ChatPane p) return NoAgent;
            bool queued = p.Busy;
            return p.SendRemote(text, files, DateTime.UtcNow) is string problem ? Couldnt(problem) : Did(queued ? "Queued: it goes out after this turn" : "Sent");
        });

        Task<RemoteResult> IRemoteHost.StopAgent(string agentId) => OnUi(() =>
        {
            if (RemotePane(agentId) is not ChatPane p) return NoAgent;
            if (!p.Busy) return Couldnt($"{p.PaneName} isn't working.");
            p.Stop();
            return Did("Stopping " + p.PaneName);
        });

        Task<RemoteResult> IRemoteHost.SendToOrchestrator(string text) => OnUi(() =>
        {
            if (orch.Busy) return Couldnt("The orchestrator is still thinking. Try again in a moment.");
            AskOrchestrator(text);
            return Did("Sent");
        });

        Task<RemoteResult> IRemoteHost.ResolveNeed(long id) => OnUi(() =>
        {
            bool done = false;
            SkreetStore.Try(s => done = s.ResolveNeedsYou(id));
            RefreshNeedsYou(force: true);
            return done ? Did("Done") : Couldnt("That was already dealt with.");
        });

        Task<RemoteResult> IRemoteHost.AnswerApproval(string id, ApprovalChoice choice) => OnUi(() =>
            panes.Any(p => !p.DecidesPermissionsItself && p.AnswerApproval(id, choice))
                ? Did(choice == ApprovalChoice.AllowOnce ? "Allowed once" : "Denied") : Couldnt("That request has already ended."));

        // Test helper (--snapshot dir --web port): serves the web app to this PC only, over the throwaway demo data, until a
        // file named "stop" appears in dir. pair.txt holds the current pairing code, draft.txt what was left in the pane's box.
        public async Task SnapshotWeb(string dir, int port)
        {
            Directory.CreateDirectory(dir);
            SeedSnapshotTasks();
            SeedSnapshotContext();
            RefreshNow();
            await Task.Delay(3000);
            SeedSnapshotOrchestrator();
            panes[0].ApplyState(new PaneState { Tool = "claude", Permission = "manual", Model = "haiku", Folder = dir, Name = "Demo agent" });
            panes[0].Input.Text = "An unsent draft";
            panes[0].Chat.Messages.Add(new ChatMessage { Role = "user", Text = "Fix the tab order on the settings page", Ts = DateTime.UtcNow.AddMinutes(-3) });
            panes[0].Chat.Messages.Add(new ChatMessage
            {
                Role = "assistant", Model = "claude-haiku-4-5", Ts = DateTime.UtcNow.AddMinutes(-2), Tools = { new ToolCall { Name = "Read", Input = "Settings.cs" } },
                Text = "## Found it\n\nThe **tab index** skips `email`:\n\n```cs\nint tab = 0;\nvoid Next() => tab = (tab + 1) % order.Length;\n```\n\n1. Reorder the fields\n2. Add a test\n\nSee [the docs](https://example.com/a) or <script>alert(1)</script>."
            });
            var token = StatusPipe.NewToken(_ => { });
            panes[0].SnapshotHook(token);
            _ = Approvals.Ask(SnapshotApproval() with { Token = token });
            await remote.StartAsync(RemoteNetwork.ListenOn("local", tailscale.Addresses), port, "local");
            while (!File.Exists(Path.Combine(dir, "stop")))
            {
                if (remoteAuth.CodeExpiresUtc == null) File.WriteAllText(Path.Combine(dir, "pair.txt"), remoteAuth.NewCode());
                await Task.Delay(300);
            }
            await remote.StopAsync();
            StatusPipe.Release(token);
            File.WriteAllText(Path.Combine(dir, "draft.txt"), panes[0].Input.Text);   // a message from the phone must leave it alone

            // The settings card as it looks with Tailscale running and a phone being paired.
            App.Config.Remote.Enabled = true;
            tailscale = new TailscaleInfo(new[] { System.Net.IPAddress.Parse("100.101.102.103") }, "my-pc.tail1234.ts.net", null, false);
            await remote.StartAsync(RemoteNetwork.ListenOn("local", tailscale.Addresses), port, "local");
            Tabs.SelectedItem = ConnectionsTab;
            RemoteCheck.IsChecked = true;
            RenderRemote();
            RemotePair_Click(null, null);
            await Task.Delay(500);
            ConnectionsScroll.ScrollToEnd();
            await Task.Delay(700);
            Render(Path.Combine(dir, "remote-settings.png"));
            await remote.StopAsync();
        }
    }
}
