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
              --no-browser          don't open a browser; the address and code are printed
              --data DIR            keep settings and data in DIR instead of ~/.config/skreetos and ~/.local/share/skreetos
              --update-main       supervise this user's hub with --no-browser and update when idle
              --check               show which agent CLIs SkreetOs finds, and exit
              --help
            """;

        sealed class Arguments
        {
            public string Folder, Listen, Data, Problem, Hub;
            public int? Port;
            public Profile? Profile;
            public bool Update, Worker, Pair, NoBrowser, Check, Help;
        }

        static Arguments Parse(string[] args)
        {
            var a = new Arguments();
            for (int i = 0; i < args.Length && a.Problem == null; i++)
            {
                string Value() { if (++i < args.Length) return args[i]; a.Problem = args[i - 1] + " needs a value."; return null; }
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
                    case "--port":
                        if (Value() is string text) { if (int.TryParse(text, out var n) && RemoteNetwork.Port(n) == n) a.Port = n; else a.Problem = "--port takes a number from 1024 to 65535."; }
                        break;
                    case "--pair": a.Pair = true; break;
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
                if (hubPort == 0 || args.Length != (a.Pair || a.Update || a.Worker ? 3 : 2) ||
                    Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") != runtime || !Directory.Exists(runtime))
                {
                    Console.Error.WriteLine("Use --hub personal or work with its matching service account, home and runtime directory, optionally --pair or --update-main.");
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
            if (a.Hub != null && a.Pair)
            {
                var reply = RunningCopy.Ask("pair");
                if (reply == null) { Console.Error.WriteLine("Cannot reach the " + a.Hub + " hub."); return 1; }
                Console.WriteLine(a.Hub + ": " + reply);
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
                    session = new Session(loop, config, a.Hub);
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

            string Mode => config.Remote.Enabled ? config.Remote.Listen : "local";
            string Local => $"http://127.0.0.1:{config.Remote.Port}";

            readonly string profile;

            public Session(MainLoop loop, AppConfig config, string profile)
            {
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
                await Listen();
                if (swap != null)
                {
                    if (!HubUpdates.Accept(Local)) { quit(); return; }
                    _ = Task.Run(() => HubUpdates.Commands(loop, host, swap, quit));
                }
                timers.Add(new Timer(_ => loop.Post(host.Tick), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)));
                if (Mode != "local") timers.Add(new Timer(_ => loop.Post(() => _ = CheckTailscale()), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15)));
                _ = RunningCopy.Listen(command => loop.Do(() => command switch { "pair" => Pair(), "address" => Address(), _ => Open() }), stop);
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
                    return $"Open http://{hubHost}:{config.Remote.Port} and enter {auth.NewCode()} once within 10 minutes.";
                }
                var name = tailscale.DnsName ?? tailscale.Addresses.FirstOrDefault()?.ToString() ?? (Mode == "all" ? RemoteNetwork.LanAddress() : null);
                if (name == null) return "This computer has no address for other devices yet. Is Tailscale installed and signed in?";
                return $"On the other device open {tailscale.ServeUrl ?? $"http://{name}:{config.Remote.Port}"} and type the code {auth.NewCode()} (it works once, for 10 minutes).";
            }

            async Task Listen()
            {
                tailscale = Mode == "local" ? TailscaleInfo.None : await RemoteNetwork.Find(config.Remote.Port);
                server.Tailscale = tailscale;
                var (on, port, mode) = (RemoteNetwork.ListenOn(Mode, tailscale.Addresses), config.Remote.Port, Mode);
                await Task.Run(() => server.StartAsync(on, port, mode));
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
                    if (!server.Running || !now.SequenceEqual(tailscale.Addresses)) await Listen();
                    else server.Tailscale = tailscale = await RemoteNetwork.WithName(tailscale, () => RemoteNetwork.Find(config.Remote.Port));
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException) { Console.Error.WriteLine("SkreetOs couldn't listen on its new address: " + ex.Message); }
                finally { checking = false; }
            }

            // After the main loop has ended, on its thread.
            public void Stop()
            {
                foreach (var t in timers) t.Dispose();
                host.StopAll();
                Task.Run(server.StopAsync).Wait(TimeSpan.FromSeconds(5));
            }
        }
    }
}
