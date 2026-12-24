using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // SkreetOs on Linux: the engine, the web interface on this computer's own address, and a browser window on it.
    internal static class Program
    {
        const string Help = """
            SkreetOs for Linux

              (no options)          start SkreetOs and open it in your browser; if it already runs, open it again
              --profile WHICH       personal or work: what this SkreetOs is. Needed once, the first time; it can't be changed
              --hub PROFILE         dedicated personal or work system service (optionally --pair or --update-main)
              --folder DIR          add a project folder to choose from
              --port N              port to use (default 8377); remembered
              --listen WHO          local: this computer only (default) · tailscale: also your tailnet · all: also your home
                                    network. Remembered
              --pair                print an address and a code for another device (needs --listen tailscale or all)
              --pair-pc             print a link that pairs one Windows PC of the same profile (docs/LINUX.md)
              --list-pcs            the PCs paired with this hub: their ids, last sync and what's copied
              --remove-pc ID        cut a paired PC off and delete its copies here
              --allow-pc ID         let a paired PC control this hub: anyone at that PC can then start, message and stop agents
                                    here, answer their permission requests, change tasks and see changed code
              --forbid-pc ID        take that back
              --sync-port N         also accept PCs, from this computer only: for trying pairing out
              --no-browser          don't open a browser; the address and code are printed
              --data DIR            keep settings and data in DIR instead of ~/.config/skreetos and ~/.local/share/skreetos
              --update-main       supervise this user's hub with --no-browser and update when idle
              --check               show which agent CLIs SkreetOs finds, and exit
              --help
            """;

        sealed class Arguments
        {
            public string Folder, Listen, Data, Problem, Hub;
            public string Ask;   // --pair-pc, --list-pcs, --remove-pc, --allow-pc or --forbid-pc: a question for the running copy
            public int? Port, SyncPort;
            public Profile? Profile;
            public bool Update, Worker, Pair, NoBrowser, Check, Help;
        }

        static Arguments Parse(string[] args)
        {
            var a = new Arguments();
            for (int i = 0; i < args.Length && a.Problem == null; i++)
            {
                string Value() { if (++i < args.Length) return args[i]; a.Problem = args[i - 1] + " needs a value."; return null; }
                int? PortValue()
                {
                    var option = args[i];
                    if (Value() is not string text) return null;
                    if (int.TryParse(text, out var n) && RemoteNetwork.Port(n) == n) return n;
                    a.Problem = option + " takes a number from 1024 to 65535.";
                    return null;
                }
                void Ask(string what) { if (a.Ask == null) a.Ask = what; else a.Problem = "Use one of --pair-pc, --list-pcs, --remove-pc, --allow-pc and --forbid-pc at a time."; }
                switch (args[i])
                {
                    case "--hub":
                        if (a.Hub != null) a.Problem = "Specify just one hub profile.";
                        else a.Hub = Value();
                        break;
                    case "--folder": a.Folder = Value(); break;
                    case "--data": a.Data = Value(); break;
                    case "--profile":
                        if (Value() is string which && (a.Profile = Profiles.Parse(which)) == null) a.Problem = "--profile takes personal or work.";
                        break;
                    case "--listen":
                        a.Listen = Value();
                        if (a.Listen != null && !RemoteNetwork.Modes.Contains(a.Listen)) a.Problem = "--listen takes local, tailscale or all.";
                        break;
                    case "--port": a.Port = PortValue(); break;
                    case "--sync-port": a.SyncPort = PortValue(); break;
                    case "--pair": a.Pair = true; break;
                    case "--pair-pc": Ask("pair-pc"); break;
                    case "--list-pcs": Ask("list-pcs"); break;
                    case "--remove-pc" or "--allow-pc" or "--forbid-pc":
                        var about = args[i];
                        if (Value() is string pc) { if (Profiles.IsDeviceId(pc)) Ask(about.Substring(2) + " " + pc); else a.Problem = about + " takes an id from --list-pcs."; }
                        break;
                    case "--no-browser": a.NoBrowser = true; break;
                    case "--update-main": a.Update = true; break;
                    case "--hub-worker": a.Worker = true; break;
                    case "--check": a.Check = true; break;
                    case "--help" or "-h": a.Help = true; break;
                    default: a.Problem = "Unknown option " + args[i] + "."; break;
                }
            }
            if (a.Problem == null && a.Folder != null && !Directory.Exists(a.Folder)) a.Problem = "There is no folder " + a.Folder + ".";
            return a;
        }

        internal static int HubPort(string profile, string user, string home) =>
            user == "skreetos-" + profile && home == "/home/" + user
                ? profile switch { "personal" => 8377, "work" => 8378, _ => 0 } : 0;

        static int Main(string[] args)
        {
            MainUpdates.TakeCredential();
            var a = Parse(args);
            if (a.Problem != null) { Console.Error.WriteLine(a.Problem + " See --help."); return 2; }
            if (a.Help) { Console.WriteLine(Help); return 0; }
            if (a.Hub != null)
            {
                int hubPort = HubPort(a.Hub, Environment.UserName, Platform.Home);
                string runtime = "/run/skreetos-" + a.Hub;
                if (hubPort == 0 || args.Length != (a.Ask?.Contains(' ') == true ? 4 : a.Pair || a.Update || a.Worker || a.Ask != null ? 3 : 2) ||
                    Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") != runtime || !Directory.Exists(runtime))
                {
                    Console.Error.WriteLine("Use --hub personal or work with its matching service account, home and runtime directory, optionally --pair, --pair-pc, --list-pcs, --remove-pc, --allow-pc, --forbid-pc or --update-main.");
                    return 2;
                }
                Platform.UseFolder(Path.Combine(Platform.Home, ".local/share/skreetos-hub"));
                a.Profile = Profiles.Parse(a.Hub);

                a.Port = hubPort;
                a.Listen = "tailscale";
                a.NoBrowser = true;
                a.Folder = Directory.CreateDirectory(Path.Combine(Platform.Home, "projects")).FullName;
            }
            else if (Environment.UserName is "skreetos-personal" or "skreetos-work" && !a.Check)
            {
                Console.Error.WriteLine("Dedicated account requires an explicit --hub profile.");
                return 2;
            }
            if (a.Data != null) Platform.UseFolder(a.Data);
            if (a.Check && !a.Update && !a.Worker) return Check(a.Profile);
            try { Profiles.Begin(a.Profile, Console.IsInputRedirected ? null : AskProfile); }
            catch (ProfileException ex) { return Refused(ex); }
            if (a.Ask != null)
            {
                var reply = RunningCopy.Ask(a.Ask);
                if (reply == null) { Console.Error.WriteLine("SkreetOs isn't running here, so it can't be asked. Start it first."); return 1; }
                foreach (var line in reply.Split('\t')) Console.WriteLine(line);
                return 0;
            }
            if (a.Hub != null && a.Pair)
            {
                var reply = RunningCopy.Ask("pair");
                if (reply == null) { Console.Error.WriteLine("Cannot reach the " + a.Hub + " hub."); return 1; }
                Console.WriteLine(a.Hub + ": " + reply.Replace("\t", Environment.NewLine));
                return 0;
            }
            if (a.Update || a.Worker)
            {
                if (!OperatingSystem.IsLinux() || Environment.UserName == "root" || !a.NoBrowser ||
                    a.Pair || a.Check || (a.Update && a.Worker))
                {
                    Console.Error.WriteLine("Use --update-main --no-browser under the profile's own Linux user without pairing or diagnostics.");
                    return 2;
                }
                if (a.Update) return HubUpdates.Run(args).GetAwaiter().GetResult();
            }

            if (a.Hub == null && RunningCopy.Ask(a.Pair ? "pair" : a.NoBrowser ? "address" : "open") is string answer)
            {
                Console.WriteLine(a.Pair || a.NoBrowser ? answer : "SkreetOs is already running: opened " + answer);
                if (a.Folder != null || a.Port != null || a.Listen != null) Console.WriteLine("Quit it (Ctrl+C in its terminal) and start it again for the other options to count.");
                return 0;
            }

            AppConfig config;
            try
            {
                Profiles.Finish();
                if (Profiles.BackedUpTo != null) Console.WriteLine("Your data is now Personal. A checked backup is in " + Profiles.BackedUpTo);
                config = App.Config = AppConfig.Load();
            }
            catch (ProfileException ex) { return Refused(ex); }
            Console.WriteLine("Profile: " + Profiles.Name(Profiles.Current));
            if (a.Folder != null) config.Tasks.Folder = Path.GetFullPath(a.Folder);
            if (a.Port is int port) config.Remote.Port = port;
            if (a.Listen != null) { config.Remote.Enabled = a.Listen != "local"; config.Remote.Listen = a.Listen; }
            try { config.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("SkreetOs can't write its settings: " + ex.Message); return 1; }
            try { SkreetStore.Open(); }
            catch (ProfileException ex) { return Refused(ex); }
            if (SkreetStore.Shared == null)
            {
                Console.Error.WriteLine($"SkreetOs couldn't open its database {SkreetStore.DefaultPath}: {WhyNoStore()}");
                return 1;
            }
            if (SkreetStore.Shared.HeldBack is string held) Console.Error.WriteLine(held);
            StatusPipe.Start();

            using var stop = new CancellationTokenSource();
            void Quit(PosixSignalContext c) { c.Cancel = true; stop.Cancel(); }
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Quit);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Quit);
            using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Quit);   // its terminal was closed

            var loop = new MainLoop();
            int code = 0;
            Session session = null;
            loop.Post(async () =>
            {
                try
                {
                    session = new Session(loop, config, a.Hub, a.SyncPort);
                    await session.Start(!a.NoBrowser, a.Pair, stop.Token,
                        a.Worker ? () => { code = HubUpdates.Swap; stop.Cancel(); } : null, stop.Cancel);
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                {
                    Console.Error.WriteLine($"SkreetOs couldn't listen on port {config.Remote.Port}: {ex.Message.TrimEnd('.')}. Try another one: --port 8400");
                    code = 1;
                    stop.Cancel();
                }
            });
            loop.Run(stop.Token);
            session?.Stop();
            SkreetStore.Shared?.Dispose();
            return code;
        }

        static int Refused(ProfileException ex)
        {
            Console.Error.WriteLine(ex.Message);
            if (!File.Exists(Profiles.RecordFile)) Console.Error.WriteLine("Say which it is once: bash run-linux.sh --profile personal (or --profile work).");
            return 3;
        }

        // The first start in a terminal. Anything but a whole answer is no answer, and then SkreetOs doesn't start.
        static Profile? AskProfile(bool personalData)
        {
            if (personalData) Console.WriteLine("SkreetOs found your data from before profiles. It becomes Personal; a checked backup is made first.");
            else Console.WriteLine("Is this SkreetOs Personal or Work? It stays that way, and the two never share accounts, chats, tasks or settings.");
            Console.Write(personalData ? "Type personal to go on: " : "Type personal or work: ");
            var answer = Profiles.Parse(Console.ReadLine());
            return personalData && answer != Profile.Personal ? null : answer;
        }

        static string WhyNoStore()
        {
            try { new SkreetStore(SkreetStore.DefaultPath).Dispose(); return "it was busy. Try again."; }
            catch (Exception ex) { return ex.Message; }
        }

        static int Check(Profile? requested)
        {
            try
            {
                Profiles.Begin(requested);
                Console.WriteLine("Profile:     " + Profiles.Name(Profiles.Current) + (Profiles.Ready ? "" : " (not set up yet)"));
                Console.WriteLine("Settings:    " + AppConfig.FilePath);
                Console.WriteLine("Data:        " + Platform.DataDir);
            }
            catch (ProfileException ex) { Console.WriteLine("Profile:     not set. " + ex.Message); }
            Console.WriteLine("Git:         " + (Git.Exe ?? "not found"));
            Console.WriteLine("Node.js:     " + (CliLauncher.FindNode() ?? "not found"));
            foreach (var p in Providers.All)
                Console.WriteLine($"{p.Name + ":",-13}" + (p.Availability() ?? "found: " + CliLauncher.Find(p.Id)));
            Console.WriteLine("Approvals:   " + (HookGuard.Verified() != null ? "on" : HookGuard.Problem ?? "off: the hook program isn't beside SkreetOs. Build it with: bash run-linux.sh --build"));
            return Providers.All.Any(p => p.Availability() == null) ? 0 : 1;
        }

        // The web server around one WebHost.
        sealed class Session
        {
            readonly MainLoop loop;
            readonly AppConfig config;
            readonly WebHost host;
            readonly RemoteAuth auth;
            readonly RemoteServer server;
            readonly List<Timer> timers = new();
            TailscaleInfo tailscale = TailscaleInfo.None;
            bool checking;
            SyncHub sync;   // where PCs of this profile pair and connect; null = off, and syncProblem says why
            string syncProblem = "This SkreetOs doesn't accept PCs. The hub services do (docs/LINUX.md); to try it on one computer, start it with --sync-port 8397.";

            // The phone's port from systemd. Without it the hub opens the port itself, as it did before there were socket units for it.
            ulong? phoneSocket;
            string PhoneNotice => profile == null || phoneSocket != null ? null
                : $"The phone's port isn't held by systemd yet, so another program on this machine could take it while the hub is down. Install linux/skreetos-phone@{profile}.socket as described in docs/LINUX.md.";

            string Mode => config.Remote.Enabled ? config.Remote.Listen : "local";
            string Local => $"http://127.0.0.1:{config.Remote.Port}";

            readonly string profile;
            readonly int? syncPort;

            public Session(MainLoop loop, AppConfig config, string profile, int? syncPort)
            {
                this.syncPort = syncPort;
                this.loop = loop;
                this.config = config;
                host = new WebHost(new AgentServices { Loop = loop }) { LocalOnly = Mode == "local" };
                auth = new RemoteAuth(config.Remote.Devices);
                auth.Changed += list => loop.Post(() =>
                {
                    config.Remote.Devices = list;
                    try { config.Save(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("SkreetOs couldn't save the paired browser: " + ex.Message); }
                });
                this.profile = profile;
                server = new RemoteServer(host, auth, profile: profile);
            }

            public async Task Start(bool browser, bool pair, CancellationToken stop, Action swap, Action quit)
            {
                var sockets = SystemdSocket.Take("sync", "phone");   // before any agent can start
                phoneSocket = sockets[1];
                await Listen();
                if (swap != null)
                {
                    if (!HubUpdates.Accept(Local)) { quit(); return; }
                    // Written by the updater that started this hub. One from before it reported leaves no file.
                    var status = UpdateStatus.FileIn(Path.Combine(Platform.DataDir, "main-releases"));
                    host.Updates = () => UpdateStatus.Load(status) ?? new(UpdateState.Unknown, null, UpdateProblem.NoReport);
                    _ = Task.Run(() => HubUpdates.Commands(loop, host, swap, quit));
                }
                await ListenForPcs(sockets[0]);
                timers.Add(new Timer(_ => loop.Post(host.Tick), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)));
                if (Mode != "local") timers.Add(new Timer(_ => loop.Post(() => _ = CheckTailscale()), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15)));
                _ = RunningCopy.Listen(command => loop.Do(() => command switch
                {
                    "pair" => Pair(), "pair-pc" => PairPc(), "list-pcs" => ListPcs(), "address" => Address(),
                    _ when command?.StartsWith("remove-pc ") == true => RemovePc(command.Substring(10)),
                    _ when command?.StartsWith("allow-pc ") == true => AllowPc(command.Substring(9), true), _ when command?.StartsWith("forbid-pc ") == true => AllowPc(command.Substring(10), false), _ => Open()
                }), stop);
                if (profile != null) return;   // Only issue a pairing code on explicit request.
                foreach (var p in Providers.All.Where(p => p.Availability() != null)) Console.WriteLine($"{p.Name}: {p.Availability()}");
                if (pair) Console.WriteLine(Pair());
                if (browser) Open(); else if (!pair && swap == null) Console.WriteLine(Address());
                Console.WriteLine($"SkreetOs is running at {Local}. Press Ctrl+C here to quit; agents stop with it.");
            }

            // With a fresh code in the link, so a browser that isn't paired yet can be. It works once, for 10 minutes; after
            // the #, which browsers never send.
            string Address() => Local + "/#pair=" + auth.NewCode();

            string Open()
            {
                var address = Address();
                if (!Browser.Open(address)) Console.WriteLine("No browser could be opened. Open this address yourself: " + address);
                return Local;
            }

            string Pair()
            {
                if (Mode == "local") return "Only this computer can connect. To use another device, start SkreetOs with --listen tailscale (or --listen all for your home network).";
                if (profile != null)
                {
                    var hubHost = server.HubHost;
                    if (string.IsNullOrEmpty(hubHost)) return "Waiting for a separate Tailscale address (Personal IPv4, Work MagicDNS). Try again shortly.";
                    return $"Open http://{hubHost}:{config.Remote.Port} and enter {auth.NewCode()} once within 10 minutes." + (PhoneNotice is string missing ? "\t" + missing : "");
                }
                var name = tailscale.DnsName ?? tailscale.Addresses.FirstOrDefault()?.ToString() ?? (Mode == "all" ? RemoteNetwork.LanAddress() : null);
                if (name == null) return "This computer has no address for other devices yet. Is Tailscale installed and signed in?";
                return $"On the other device open {tailscale.ServeUrl ?? $"http://{name}:{config.Remote.Port}"} and type the code {auth.NewCode()} (it works once, for 10 minutes).";
            }

            // ---------------- PCs (src/Sync/SyncHub.cs) ----------------
            // The hub services only use the port systemd holds for them (docs/SYNC.md 5.2). Trouble here never stops the phone's page.
            async Task ListenForPcs(ulong? socket)
            {
                if (profile != null && socket == null)
                {
                    syncProblem = $"PCs can't connect to this hub yet: its port isn't set up. Install linux/skreetos@{profile}.socket as described in docs/LINUX.md.";
                    return;
                }
                if (profile == null && syncPort == null) return;
                SyncHub hub = null;
                try
                {
                    hub = new SyncHub(SkreetStore.Shared, Profiles.Current, Profiles.DeviceId, Path.Combine(Platform.DataDir, "sync", "hub-key.p12"), MainUpdates.InstalledRevision ?? "") { Tailscale = tailscale };
                    hub.Commands.Paired = auth.IsPaired;
                    hub.Commands.Serve(host);   // the phone names this computer's own things by uid too
                    hub.Peers.Local = host;
                    await Task.Run(() => socket is ulong fd ? hub.StartAsync(fd, config.Remote.Port + 10, "tailscale") : hub.StartAsync(new[] { System.Net.IPAddress.Loopback }, syncPort.Value, "local"));
                    sync = hub;
                    host.ShowUids = true;
                    server.Others = new SyncView(hub, SkreetStore.Shared) { Notice = () => PhoneNotice };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ProfileException or InvalidOperationException or System.Net.Sockets.SocketException or System.Security.Cryptography.CryptographicException)
                {
                    hub?.Dispose();
                    Console.Error.WriteLine(syncProblem = "PCs can't connect: " + ex.Message);
                }
            }

            string PairPc()
            {
                if (sync == null) return syncProblem;
                var name = profile == null ? "127.0.0.1" : tailscale.DnsName ?? tailscale.Addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString();
                if (name == null) return "This hub has no Tailscale address yet. Is Tailscale connected? Try again shortly.";
                return $"This is the {Profiles.Name(Profiles.Current)} hub. On a Windows PC set to {Profiles.Name(Profiles.Current)}, open Settings, Connections, SkreetOs hub and paste this link." +
                    "\tIt works once, for 10 minutes. Don't put it in a chat or a file.\t" + sync.NewLink(name);
            }

            string ListPcs()
            {
                var all = SkreetStore.Shared.Computers();
                return (all.Count == 0 ? "No PCs are paired with this hub." : string.Join('\t', all.Select(c =>
                    $"{c.DeviceId}  {c.Name}  {(!c.Confirmed ? "not confirmed" : sync?.IsConnected(c.DeviceId) == true ? "connected" : c.LastSeenUtc is DateTime seen ? $"last seen {seen:yyyy-MM-dd HH:mm} UTC" : "never connected")}" +
                    (c.Allowed != null ? "  may control this hub" : "") + (c.Confirmed && sync != null ? "\t    " + Copied(c.DeviceId) : "")))) + (PhoneNotice is string missing ? "\t" + missing : "");
            }

            string Copied(string id)
            {
                try
                {
                    var (at, counts) = sync.Summary(id);
                    if (at is not DateTime when) return "nothing copied yet";
                    int texts = sync.Copies.Texts(Guid.ParseExact(id, "N")).Count;
                    return $"last sync {when:yyyy-MM-dd HH:mm} UTC: " + string.Join(", ", new[] { ("project", "projects"), ("task", "tasks"), ("agent", "agents"), ("chat", "chats"), ("schedule", "schedules"),
                        ("need", "needs"), ("orchestratorMessage", "orchestrator messages") }.Select(t => $"{counts.GetValueOrDefault(t.Item1)} {t.Item2}")) +
                        (texts > 0 ? $"; the messages of {texts} chats" : "; no chat messages");
                }
                catch (IOException ex) { return ex.Message; }
            }

            // The same yes as on the phone's page.
            string AllowPc(string id, bool on)
            {
                if (sync == null) return syncProblem;
                try { return sync.Allow(id, on) ?? (on ? "That PC can control this hub now. Take it back with --forbid-pc, or on the hub's page on your phone." : "That PC can't control this hub any more. What it asked for and hasn't started yet is cancelled; an agent that's already working goes on."); }
                catch (InvalidOperationException) { return "The hub's database was busy. Try again."; }
            }

            string RemovePc(string id)
            {
                try { return (sync?.Remove(id) ?? SyncHub.Remove(SkreetStore.Shared, id)) ? "Removed. That PC can't connect any more, and its copies here are deleted." : "No paired PC has that id."; }
                catch (Exception ex) when (ex is IOException or SyncRefusedException or InvalidOperationException) { return "That PC can't connect any more, but its copies here couldn't be deleted yet. " + ex.Message + " Restart the hub to try again."; }
            }

            async Task Listen()
            {
                tailscale = Mode == "local" ? TailscaleInfo.None : await RemoteNetwork.Find(config.Remote.Port);
                server.Tailscale = tailscale;
                if (sync != null) sync.Tailscale = tailscale;
                var (on, port, mode) = (RemoteNetwork.ListenOn(Mode, tailscale.Addresses), config.Remote.Port, Mode);
                await Task.Run(() => phoneSocket is ulong fd ? server.StartAsync(fd, port, mode) : server.StartAsync(on, port, mode));
            }

            // Tailscale came up, went away or got another address, or couldn't say its name yet: the Work hub only answers to
            // that name. Learning it doesn't need a new listener, so connected phones stay connected.
            async Task CheckTailscale()
            {
                if (checking) return;
                checking = true;
                try
                {
                    var now = await Task.Run(RemoteNetwork.TailscaleAddresses);
                    if (phoneSocket != null)   // it's open on every address already, and it can't be opened a second time
                        server.Tailscale = tailscale = now.SequenceEqual(tailscale.Addresses) ? await RemoteNetwork.WithName(tailscale, () => RemoteNetwork.Find(config.Remote.Port)) : await RemoteNetwork.Find(config.Remote.Port);
                    else if (!server.Running || !now.SequenceEqual(tailscale.Addresses)) await Listen();
                    else server.Tailscale = tailscale = await RemoteNetwork.WithName(tailscale, () => RemoteNetwork.Find(config.Remote.Port));
                    if (sync != null) sync.Tailscale = tailscale;
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException) { Console.Error.WriteLine("SkreetOs couldn't listen on its new address: " + ex.Message); }
                finally { checking = false; }
            }

            // After the main loop has ended, on its thread.
            public void Stop()
            {
                foreach (var t in timers) t.Dispose();
                sync?.Commands.Closing();   // before the agents stop: what's queued in them from the phone comes again after the next start
                host.StopAll();
                Task.WhenAll(Task.Run(server.StopAsync), Task.Run(() => sync?.StopAsync() ?? Task.CompletedTask)).Wait(TimeSpan.FromSeconds(5));
            }
        }
    }
}
