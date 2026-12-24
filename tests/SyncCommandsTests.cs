using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkreetOs;
using Hub = SyncPairingTests.Hub;
using Pc = SyncPairingTests.Pc;
using Window = SyncChatsTests.Window;

// Control from the phone through the hub (src/Sync/SyncCommand.cs, SyncCommands.cs, SyncHubCommands.cs; docs/SYNC.md 4.5, 7.6, 7.9 and 12: C1 to
// C7, C9, C10, S7, P1, S2, S3, W4). Real TLS and WebSockets on this computer, with a pretend window that carries the commands out. Made-up data
// only, and no agent ever runs. Also compiled into the Linux checks.
static class SyncCommandsTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync commands: " + message);
    }
    static Task Until(Func<bool> done, string what) => SyncPairingTests.Until(done, what);
    const string Phone = "phone-1";
    static readonly string Key = "sk-ant-api03-" + "Zq8Lw2Vx7Rt5Ny3Kp9Hd4Gb6Mc1Js0Fu" + "Ae5Tz8Qw2Ex";   // made up

    // host: makes a phone web app host, for the page's side (null = skip that part).
    public static async Task Run(string temp, Func<IRemoteHost> host = null)
    {
        SyncPairingTests.UseFolder(Directory.CreateDirectory(Path.Combine(temp, "sync commands")).FullName);
        OnlyWhatsListed();
        await OwnerAlone();
        await LaunchQueue();
        // One after the other: making a database looks at which profile this is, which is one setting for the whole program.
        var all = new List<(string Name, Func<Task> Run)>
        {
            ("no yes", NothingWithoutYes), ("a hub that sends all the same", RawHub), ("one hub", YesBelongsToOneHub), ("paired earlier", PairedEarlier), ("turned off", TurnedOff), ("each command", Everything),
            ("once", OnceOnly), ("crash", Crash), ("order", InOrder), ("behind a turn", Queued), ("lifetimes", Lifetimes), ("cancelled", Cancelled), ("changed meanwhile", ChangedMeanwhile), ("approvals", BothAnswer),
            ("keys", KeysOnlyLive), ("files", Attachments), ("bad files", BadAttachments), ("changes", Changes), ("other versions", OtherVersions), ("both profiles", BothProfiles), ("removed", RemovedPc), ("the hub's own", HubItself)
        };
        if (host != null) all.Add(("the page", () => Page(host)));
        foreach (var (name, run) in all)
            try { await run(); }
            catch (Exception ex) { throw new InvalidOperationException($"Sync commands ({name}): {ex.Message}", ex); }
    }

    // ---------------- the pretend window ----------------
    internal sealed class Desk(SkreetStore store) : ICommandHost
    {
        readonly object gate = new();
        public sealed class Chat { public bool Busy; public Guid Turn; public readonly List<(string Text, PhoneCommand From)> Queue = new(); public readonly List<string> Got = new(); public bool Read; }
        public readonly Dictionary<string, Chat> Chats = new();
        public readonly List<string> Did = new();            // everything that was carried out, in order
        public readonly List<string[]> Files = new();        // what each message came with, as text
        public readonly List<PhoneLaunch> Launched = new();
        public readonly HashSet<string> Waiting = new();     // approvals
        public bool Thinking;
        public Func<PhoneCommand, bool> Hang;                // starts it and never says how it ends
        public Action<PhoneCommand> Launching;
        public Action<string, string> Said;                  // for the page in a browser: a message arrived in a chat

        public Task<T> On<T>(Func<T> run) => Task.Run(() => { lock (gate) return run(); });
        public T Look<T>(Func<T> look) { lock (gate) return look(); }

        public string Send(string chat, string text, IReadOnlyList<string> files, PhoneCommand c)
        {
            if (!Chats.TryGetValue(chat, out var to)) return "That chat isn't open.";
            if (to.Busy) to.Queue.Add((text, c)); else Out(chat, text, files, c);
            return null;
        }
        void Out(string chat, string text, IReadOnlyList<string> files, PhoneCommand c)
        {
            if (!c.Begin()) return;
            Chats[chat].Got.Add(text);
            Files.Add(files.Select(File.ReadAllText).ToArray());
            Did.Add("send " + text);
            Said?.Invoke(chat, text);
            if (Hang?.Invoke(c) != true) c.Sent();
        }
        // The running turn is over: the next messages go out, or none of them any more.
        public void EndTurn(string chat, bool failed = false)
        {
            lock (gate)
            {
                var c = Chats[chat];
                c.Busy = false;
                foreach (var (text, from) in c.Queue.ToList()) if (failed) from.NotSent("The turn stopped."); else Out(chat, text, Array.Empty<string>(), from);
                c.Queue.Clear();
            }
        }
        public CommandEnd Stop(string chat, Guid turn)
        {
            if (!Chats.TryGetValue(chat, out var c) || !c.Busy || c.Turn != turn) return CommandEnd.Refused("That turn has already ended.");
            Did.Add("stop");
            EndTurn(chat, failed: true);
            return CommandEnd.Done("Stopped");
        }
        public CommandEnd Answer(string approval, ApprovalChoice choice)
        {
            if (!Waiting.Remove(approval)) return CommandEnd.Refused("That request has already ended.");
            Did.Add("answer " + choice);
            return CommandEnd.Done(choice.ToString());
        }
        public void Read(string chat) { if (Chats.TryGetValue(chat, out var c)) c.Read = true; Did.Add("read"); }
        public CommandEnd AskOrchestrator(string text)
        {
            if (Thinking) return CommandEnd.Refused("Still thinking.");
            Did.Add("ask " + text);
            return CommandEnd.Done("Sent");
        }
        public CommandEnd ClearOrchestrator()
        {
            if (Thinking) return CommandEnd.Refused("Still thinking.");
            Did.Add("clear");
            return CommandEnd.Done("Chat cleared");
        }
        public CommandEnd Move(long task, TaskState to)
        {
            var key = store.GetTask(task).Key;
            if (!store.MoveTask(task, to, byUser: true)) return CommandEnd.Refused($"{key} can't move there.");
            Did.Add("move " + to);
            return CommandEnd.Done($"Moved {key} to {TaskRules.StatusName(to)}");
        }
        public Task<CommandEnd> Launch(PhoneLaunch what, PhoneCommand c)
        {
            if (!c.Begin()) return Task.FromResult<CommandEnd>(null);
            Launching?.Invoke(c);
            Launched.Add(what);
            Did.Add("launch " + (what.Task?.Key ?? what.Title));
            if (what.Files.Count > 0) Files.Add(what.Files.Select(File.ReadAllText).ToArray());
            return Task.FromResult(CommandEnd.Done("Started an agent"));
        }
        public void Filed(long task, string prompt, bool named, bool ranked) => Did.Add($"filed {named} {ranked}");
        public void Changed() { }
        public void DropEnded() { foreach (var c in Chats.Values) c.Queue.RemoveAll(q => q.From.Over); }
    }

    // A hub with a phone on it, and one paired PC with a task and a chat.
    sealed class Setup : IAsyncDisposable
    {
        public Hub Hub;
        public Pc Pc;
        public Window Window = new();
        public Desk Desk;
        public SyncView View;
        public string Chat, Task, Project;
        public long TaskId;
        public string To => Pc.Device;

        public static async Task<Setup> Start(bool yes = true, Profile kind = Profile.Personal, string title = "Fix the till")
        {
            var s = new Setup { Hub = await Hub.Start(kind) };
            s.Pc = await s.Add(s.Window, title);
            s.Desk = (Desk)s.Pc.Host;
            s.View = new SyncView(s.Hub.Sync, s.Hub.Store);
            if (yes) await s.Allow();
            await Until(() => s.View.State() is var v && v.Tasks.Any(t => t.Title == title) && v.Chats.Any(c => c.Uid == s.Chat), "its copy");
            s.Task = s.View.State().Tasks.Single(t => t.Title == title).Uid;
            s.TaskId = s.Pc.Store.IdOfUid("tasks", s.Task).Value;
            s.Project = s.View.State().Computers.Single(c => c.Uid == s.To).Projects.First(p => p.Name == "shop").Uid;
            return s;
        }

        public async Task<Pc> Add(Window w, string title)
        {
            var pc = new Pc(Hub.Kind) { Local = w };
            var desk = new Desk(pc.Store);
            pc.Host = desk;
            pc.Restart();
            Directory.CreateDirectory(Path.Combine(pc.Folder, "shop"));
            pc.Store.CreateTask(pc.Store.ProjectFor(Path.Combine(pc.Folder, "shop")), title);
            var chat = w.Add(pc.Store, "Chat " + title, "one");
            Chat ??= chat;
            desk.Chats[chat] = new Desk.Chat();
            await pc.Join(Hub);
            return pc;
        }

        public async Task Allow()
        {
            await Pc.Sync.AllowControl(true);
            await Until(() => Hub.Sync.Commands.ControlOf(To) == "on", "the hub knows");
        }

        // As the phone asks for it.
        public Task<RemoteOrdered> Order(string command, object args, string expect = null, bool anyway = false, string id = null, string[] files = null, string target = null) =>
            View.Order(new RemoteOrder(id ?? SkreetStore.NewUid(), target ?? To, command, JsonSerializer.SerializeToElement(args), expect, anyway, files ?? Array.Empty<string>(), null, Phone));

        public CommandRow Row(string id) => Hub.Store.Command(id);
        public async Task<CommandRow> Is(string id, CommandState state, string what)
        {
            await Until(() => Row(id) is { Open: false } || Row(id)?.State == state, what + ": " + Row(id));
            Check(Row(id).State == state, $"{what}: {Row(id)} instead of {state}");
            return Row(id);
        }

        // Asks, and waits until it's that far.
        public async Task<CommandRow> Do(CommandState state, string command, object args, string expect = null, bool anyway = false, string id = null, string[] files = null, string target = null)
        {
            var r = await Order(command, args, expect, anyway, id, files, target);
            Check(r.Command != null, $"{command} wasn't taken: {r.Problem}{r.Secret?.Message}");
            return await Is(r.Command.Id, state, command);
        }

        public async Task Away()
        {
            await Pc.Sync.Stop();
            await Until(() => !Hub.Sync.IsConnected(To) && !View.State().Computers.Single(c => c.Uid == To).Online, "away");
        }
        public async Task Back()
        {
            Pc.Sync.Start();
            await Until(() => Hub.Sync.IsConnected(To) && Pc.Sync.Status is { State: SyncState.Connected, UpToDate: true }, "back");
        }
        // SkreetOs on the PC closes and starts again: only what was saved is left.
        public async Task Reopen()
        {
            Pc.Sync.Closing();
            await Away();
            var desk = new Desk(Pc.Store);
            foreach (var c in Desk.Chats.Keys) desk.Chats[c] = new Desk.Chat();
            Pc.Host = Desk = desk;
            Pc.Restart();
            await Back();
        }
        public void Busy(bool on = true, Guid turn = default) => Desk.Look(() => { (Desk.Chats[Chat].Busy, Desk.Chats[Chat].Turn) = (on, turn); return 0; });

        public async ValueTask DisposeAsync() { Pc.Dispose(); await Hub.DisposeAsync(); }
    }

    static int Count(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length : 0;
    static string Kept(Hub hub) => SyncChatsTests.Bytes(hub.Store);
    static async Task<string> Put(Setup s, string text, string name = "note.txt", string to = null)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return (await s.View.Files.Save(Phone, to ?? s.Chat, name, new MemoryStream(bytes), bytes.Length, TimeSpan.FromSeconds(5), default)).Id;
    }

    // One of each.
    static (string Command, object Args, string Expect)[] All(this Setup s) => new (string, object, string)[]
    {
        ("chat.send", new { chat = s.Chat, text = "hi" }, null), ("chat.stop", new { chat = s.Chat, turn = SkreetStore.NewUid() }, null), ("chat.read", new { chat = s.Chat }, null), ("approval.answer", new { approval = "a", choice = "allow" }, null),
        ("orchestrator.send", new { text = "hi" }, null), ("task.launch", new { task = s.Task }, null), ("task.create", new { project = s.Project, prompt = "New" }, null), ("task.move", new { task = s.Task, to = "InProgress" }, "Backlog"),
        ("task.priority", new { task = s.Task, priority = "high" }, "medium"), ("task.pin", new { task = s.Task, pinned = true }, "false"), ("task.rename", new { task = s.Task, title = "Other" }, "Fix the till"), ("need.resolve", new { need = SkreetStore.NewUid() }, null),
        ("orchestrator.clear", new { }, null)
    };

    // ---------------- C6: what a command may hold ----------------
    static void OnlyWhatsListed()
    {
        string id = SkreetStore.NewUid();
        SyncCommand Read(string name, object args, string expect = null) => SyncCommand.Read(name, JsonSerializer.SerializeToElement(args), expect, false, null, out _);
        Check(Read("chat.send", new { chat = id, text = "hi" }) != null && Read("task.create", new { project = id, prompt = "p", launch = true, worktree = true }) != null &&
              Read("task.move", new { task = id, to = "Qa" }, "Backlog") != null && Read("approval.answer", new { approval = "a", choice = "stop" }) != null, "the right ones");
        foreach (var (name, args, expect) in new (string, object, string)[]
        {
            ("nope", new { }, null), (null, new { }, null), ("chat.send", new { chat = id }, null), ("chat.send", new { chat = "x", text = "hi" }, null), ("chat.send", new { chat = id, text = 5 }, null),
            ("chat.send", new { chat = id, text = "hi", permission = "bypassPermissions" }, null), ("chat.send", new { chat = id, text = "hi", files = new[] { "C:\\x" } }, null), ("chat.send", new { chat = id, text = new string('x', RemoteServer.MaxText + 1) }, null),
            ("chat.send", new { chat = id, text = "hi" }, "x"), ("chat.stop", new { chat = id }, null), ("task.launch", new { task = id, permission = "auto" }, null), ("task.launch", new { task = id, folder = "/home/x" }, null),
            ("task.launch", new { task = id, provider = "claude --dangerous" }, null), ("task.launch", new { task = id, model = "x" }, null), ("task.launch", new { task = id, args = new[] { "-x" } }, null),
            ("task.create", new { project = "C:\\shop", prompt = "p" }, null), ("task.create", new { folder = "C:\\shop", prompt = "p" }, null), ("task.create", new { project = id }, null), ("task.create", new { project = id, prompt = "p", launch = "yes" }, null),
            ("task.move", new { task = id, to = "Qa" }, null), ("task.move", new { task = id, to = "qa" }, "Backlog"), ("task.move", new { task = 12, to = "Qa" }, "Backlog"), ("task.priority", new { task = id, priority = "huge" }, "medium"),
            ("task.rename", new { task = id, title = "two\nlines" }, "x"), ("approval.answer", new { approval = "a", choice = "session" }, null), ("approval.answer", new { approval = "a", choice = "AllowSession" }, null), ("orchestrator.send", new { text = "  " }, null),
            ("need.resolve", new { need = id, also = id }, null), ("orchestrator.clear", new { text = "x" }, null), ("settings.set", new { name = "x" }, null), ("chat.read", new[] { id }, null)
        }) Check(Read(name, args, expect) == null, $"taken: {name} {Util.Clip(JsonSerializer.Serialize(args), 100)}");
    }

    // ---------------- the owner's side by itself: connections that break, and answers that come at a bad moment ----------------
    static async Task OwnerAlone()
    {
        using var store = SyncPairingTests.PersonalStore();
        var folder = Path.Combine(Path.GetDirectoryName(store.FilePath), "phone files");
        string me = SkreetStore.NewUid(), yes = SkreetStore.NewUid(), given = yes, chat = SkreetStore.NewUid();
        store.StartTracking();
        var place = Directory.CreateDirectory(Path.Combine(folder, "..", "shop")).FullName;
        var project = (string)store.Db.Scalar("SELECT uid FROM projects WHERE id=?", store.ProjectFor(place));
        Func<string> control = () => given;
        long clock = 0;
        var desk = new Desk(store) { Chats = { [chat] = new Desk.Chat() } };
        var commands = new SyncCommands(store, desk, me, () => control(), folder) { Again = TimeSpan.FromMilliseconds(5), Ticks = () => clock };
        var ends = new System.Collections.Concurrent.ConcurrentDictionary<string, CommandEnd>();
        commands.Ended += (id, end) => ends[id] = end;
        static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
        void Take(string id, string command, object args, CommandLine line, string file = null)
        {
            var files = file == null ? Array.Empty<SyncFile>() : new[] { new SyncFile(SkreetStore.NewUid(), "a.txt", Bytes(file).Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Bytes(file)))) };
            var row = new CommandRow(0, id, me, command, null, null, false, yes, CommandState.Delivered, null, DateTime.UtcNow, DateTime.UtcNow.AddHours(1), null);
            commands.Take(JsonSerializer.SerializeToElement(SyncCommand.Wire("p", row, JsonSerializer.Serialize(args), null, files, TimeSpan.FromHours(1)), JsonSerializerOptions.Web), line);
        }
        CommandLine Gives(string text) => new((_, _) => Task.FromResult<(Stream, IDisposable)>((new MemoryStream(Bytes(text)), null)), default);
        async Task<CommandEnd> End(string id, CommandState state, string what)
        {
            await Until(() => ends.ContainsKey(id), what);
            Check(ends[id].State == state, $"{what}: {ends[id]}");
            return ends[id];
        }
        object Say(string text) => new { chat, text };

        // The connection breaks while the first one's file is on its way. The second one stays behind it.
        string first = SkreetStore.NewUid(), second = SkreetStore.NewUid();
        using (var broken = new CancellationTokenSource())
        {
            var asked = new TaskCompletionSource();
            Take(first, "chat.send", Say("first"), new CommandLine(async (_, stop) => { asked.TrySetResult(); await Task.Delay(-1, stop); return default; }, broken.Token), "a file");
            Take(second, "chat.send", Say("second"), Gives(""));
            await asked.Task;
            broken.Cancel();
            await Task.Delay(400);
            Check(desk.Look(() => desk.Did.Count) == 0 && ends.IsEmpty, "without a connection nothing overtakes it");
        }
        Take(first, "chat.send", Say("first"), Gives("a file"), "a file");
        await End(first, CommandState.Done, "the first, over the next connection"); await End(second, CommandState.Done, "the second");
        Check(desk.Did.SequenceEqual(new[] { "send first", "send second" }), "in order: " + string.Join(", ", desk.Did));

        // The network is gone for a while, before the connection notices.
        int tries = 0;
        var id = SkreetStore.NewUid();
        Take(id, "chat.send", Say("patient"), new CommandLine((_, _) => ++tries <= 6 ? throw new IOException() : Task.FromResult<(Stream, IDisposable)>((new MemoryStream(Bytes("x")), null)), default), "x");
        await End(id, CommandState.Done, "a short break doesn't refuse it");
        id = SkreetStore.NewUid();
        Take(id, "chat.send", Say("never"), new CommandLine((_, _) => throw new IOException(), default), "x");
        await End(id, CommandState.Refused, "but it doesn't ask for ever");

        // What never got to an agent leaves no file.
        var had = Count(folder);
        CommandLine Late(string text) => new((_, _) => { clock += (long)TimeSpan.FromHours(2).TotalMilliseconds; return Task.FromResult<(Stream, IDisposable)>((new MemoryStream(Bytes(text)), null)); }, default);
        id = SkreetStore.NewUid();
        Take(id, "chat.send", Say("late"), Late("x"), "x");
        await End(id, CommandState.NotSent, "too late");
        id = SkreetStore.NewUid();
        Take(id, "task.create", new { project, prompt = "late", launch = true }, Late("x"), "x");
        await End(id, CommandState.Expired, "too late to start");
        desk.Look(() => desk.Chats[chat].Busy = true);
        id = SkreetStore.NewUid();
        Take(id, "chat.send", Say("queued"), Gives("x"), "x");
        await Until(() => desk.Look(() => desk.Chats[chat].Queue.Count == 1), "behind the turn");
        given = null;
        commands.Withdraw();
        await End(id, CommandState.NotSent, "taken back");
        given = yes;
        Check(Count(folder) == had, "their files are gone");
        desk.EndTurn(chat);

        // The database is busy: when it's asked for the yes, and when a queued one's turn comes.
        id = SkreetStore.NewUid();
        control = () => throw new InvalidOperationException("busy");
        try { Take(id, "chat.send", Say("busy"), Gives("")); Check(false, "the connection hears of it"); } catch (InvalidOperationException) { }
        control = () => given;
        Take(id, "chat.send", Say("busy"), Gives(""));
        await End(id, CommandState.Done, "and it runs when it comes again");
        desk.Look(() => desk.Chats[chat].Busy = true);
        id = SkreetStore.NewUid();
        int before = Count(folder);
        Take(id, "chat.send", Say("its turn"), Gives("x"), "x");
        await Until(() => desk.Look(() => desk.Chats[chat].Queue.Count == 1), "behind the turn");
        control = () => throw new InvalidOperationException("busy");
        desk.EndTurn(chat);
        await End(id, CommandState.NotSent, "it's out of the queue, so it has to end");
        control = () => given;
        Check(!desk.Did.Contains("send its turn"), "and it didn't go out");
        Check(Count(folder) == before, "and its file is gone");

        // Turned off while its changes were being read, and between starting and an agent's turn in the launch queue.
        AddWorktree(store, place);
        var task = (string)store.Db.Scalar("SELECT uid FROM tasks WHERE worktree IS NOT NULL");
        string View() => JsonSerializer.Serialize(commands.View("p", JsonSerializer.SerializeToElement(new { type = "view", profileId = "p", id = "1", view = "changes", task, control = yes })));
        Check(View().Contains("\"changes\""), "its changes: " + View());
        int looks = 0;
        control = () => looks++ == 0 ? given : null;
        Check(View().Contains("Allow it there first"), "not once the answer is no");
        control = () => given;
        PhoneCommand launched = null;
        desk.Launching = c => launched = c;
        id = SkreetStore.NewUid();
        Take(id, "task.create", new { project, prompt = "start", launch = true }, Gives(""));
        await End(id, CommandState.Done, "started");
        Check(launched.Halted() == null, "it may go on");
        given = null;
        Check(launched.Halted().Contains("turned off"), "not once it's turned off");
        given = yes;
        clock += (long)TimeSpan.FromHours(2).TotalMilliseconds;
        Check(launched.Halted().Contains("time ran out"), "nor when it's too late");
    }

    static void AddWorktree(SkreetStore store, string folder)
    {
        void Run(params string[] args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        Run("init", "-q");
        Run("commit", "-qm", "First", "--allow-empty");
        var made = Git.CreateWorktree(folder, "T-1");
        store.SetWorktree(store.CreateTask(store.ProjectFor(folder), "With changes").Id, made.Path, made.Branch, made.BaseBranch, made.BaseCommit);
    }

    // An agent that waits behind another one in the queue doesn't start any more once it may not. A retry is the person's own.
    static async Task LaunchQueue()
    {
        var did = new List<string>();
        string no = null;
        var queue = new TaskLaunchQueue(new LaunchSteps
        {
            File = _ => { did.Add("file"); return Task.CompletedTask; }, NeedsWorktree = _ => true, MakeWorktree = _ => { did.Add("worktree"); no = "Turned off"; return Task.CompletedTask; }, Launch = _ => { did.Add("launch"); return Task.CompletedTask; }
        });
        NewTaskRequest Asked() => new() { Prompt = "x", Halted = () => no };
        var job = queue.Enqueue(Asked());
        Check(!await job.Completion && job.Error == "Turned off." && did.SequenceEqual(new[] { "file", "worktree" }), "turned off while its worktree was made: " + string.Join(", ", did));
        Check(!await queue.Enqueue(Asked()).Completion && did.Count == 2, "turned off before its turn: nothing at all");
        queue.Retry(job.Id);
        Check(await job.Completion && did[^1] == "launch", "Retry there starts it");
    }

    // ---------------- the person's yes ----------------
    static async Task NothingWithoutYes()
    {
        await using var s = await Setup.Start(yes: false);
        Check(!s.Pc.Sync.ControlAllowed && s.View.State().Computers.Single(c => c.Uid == s.To).Control == "off", "no is where it starts");
        foreach (var (command, args, expect) in s.All()) { var r = await s.Order(command, args, expect); Check(r.Command == null && r.Problem.Contains("Allow control from my phone") && r.Status == 409, $"{command} without a yes: {r}"); }
        Check((await s.View.TaskChanges(s.Task)).Problem.Contains("Allow it on that PC"), "nor its changes");
        Check(s.Hub.Store.OpenCommands().Count == 0 && s.Desk.Did.Count == 0, "and nothing waits");
    }

    // A hub that sends commands all the same: the PC refuses by itself.
    static async Task RawHub()
    {
        await using var s = await Setup.Start(yes: false);
        var grant = SkreetStore.NewUid();
        string Force(string command, object args, string expect, string control)
        {
            var id = SkreetStore.NewUid();
            s.Hub.Store.AddCommand(new CommandRow(0, id, s.To, command, null, JsonSerializer.Serialize(new { args, expect }), false, control, CommandState.Delivered, null, s.Hub.Now, s.Hub.Now.AddHours(1), null), Array.Empty<CommandFile>());
            return id;
        }
        var forced = s.All().Select(a => Force(a.Command, a.Args, a.Expect, grant)).ToList();
        await s.Away();
        await s.Back();   // whatever is Delivered goes out again
        foreach (var id in forced) Check((await s.Is(id, CommandState.Refused, "refused by the PC")).Message.Contains("Allow it there first"), "and it says where to allow it");
        Check(s.Desk.Did.Count == 0 && s.Pc.Store.GetTask(s.TaskId) is { Pinned: false, Status: TaskState.Backlog }, "nothing happened there");

        // The same for a look at its changes.
        var commands = new SyncCommands(s.Pc.Store, s.Desk, s.To, s.Pc.Store.Control, s.Pc.Uploads);
        string View(string control) => JsonSerializer.Serialize(commands.View("p", JsonSerializer.SerializeToElement(new { type = "view", profileId = "p", id = "1", view = "changes", task = s.Task, control })));
        Check(View(grant).Contains("Allow it there first") && View(null).Contains("Allow it there first"), "nor its changes");

        // With a yes, but one of before; and with things in it that this version doesn't know.
        await s.Allow();
        var yes = s.Pc.Store.Control();
        Check(View(yes).Contains("no worktree"), "with it they can be asked for");
        var bad = new[]
        {
            Force("orchestrator.send", new { text = "old" }, null, grant), Force("orchestrator.send", new { text = "none" }, null, null), Force("task.create", new { project = s.Project, prompt = "p", folder = "C:\\" }, null, yes),
            Force("task.launch", new { task = s.Task, permission = "bypassPermissions" }, null, yes), Force("approval.answer", new { approval = "a", choice = "session" }, null, yes), Force("nonsense", new { }, null, yes)
        };
        var good = Force("orchestrator.send", new { text = "good" }, null, yes);
        await s.Away();
        await s.Back();
        await s.Is(good, CommandState.Done, "the right one");
        foreach (var id in bad) await s.Is(id, CommandState.Refused, "not this one");
        Check(s.Desk.Did.SequenceEqual(new[] { "ask good" }), "only that one: " + string.Join(", ", s.Desk.Did));
    }

    static async Task YesBelongsToOneHub()
    {
        await using var s = await Setup.Start();
        var first = s.Pc.Store.Control();
        await s.Pc.Sync.AllowControl(true);
        Check(s.Pc.Store.Control() == first && first != null, "saying yes again changes nothing");
        await s.Reopen();
        Check(s.Pc.Sync.ControlAllowed, "remembered");
        // Another hub.
        await using var other = await Hub.Start(Profile.Personal);
        await s.Pc.Sync.Pair(other.Link(), replace: true);
        await s.Pc.Sync.Confirm();
        Check(!s.Pc.Sync.ControlAllowed, "Replace hub forgets it");
        await Until(() => other.Sync.IsConnected(s.To) && other.Sync.Commands.ControlOf(s.To) == "off", "and the new hub hears no");
        await s.Pc.Sync.AllowControl(true);
        await Until(() => other.Sync.Commands.ControlOf(s.To) == "on", "yes to this one");
        await s.Pc.Sync.Unpair();
        Check(!s.Pc.Sync.ControlAllowed, "Unpair forgets it");
        await s.Pc.Join(other);
        Check(!s.Pc.Sync.ControlAllowed && other.Sync.Commands.ControlOf(s.To) == "off", "also when it comes back to the same hub");
    }

    // Paired by the version before: its database gets the new tables, and the answer is no until it's given.
    static async Task PairedEarlier()
    {
        await using var s = await Setup.Start(yes: false);
        await s.Pc.Sync.CopyChatText(true);
        await s.Away();
        var file = s.Pc.Store.FilePath;
        foreach (var sql in new[] { "ALTER TABLE sync_binding DROP COLUMN chat_others", "ALTER TABLE sync_computers DROP COLUMN shares_text", "ALTER TABLE sync_computers DROP COLUMN allowed", "DROP TABLE sync_commands", "DROP TABLE sync_command_files", "DROP TABLE sync_command_results", "ALTER TABLE sync_binding DROP COLUMN control", "ALTER TABLE sync_computers DROP COLUMN control", "DROP TABLE owed_worktrees", "DROP TABLE task_dependencies", "PRAGMA user_version=8" }) s.Pc.Store.Db.Exec(sql);
        s.Pc.Store.Dispose();
        s.Pc.Store = new SkreetStore(file);
        Check(s.Pc.Store.ControlReady && s.Pc.Store.ChatText() == ChatTextAnswer.Yes, "brought up to date, with its other answer");
        s.Pc.Host = s.Desk = new Desk(s.Pc.Store);
        s.Pc.Restart();
        await s.Back();
        Check((await s.Order("orchestrator.send", new { text = "hi" })).Problem.Contains("Allow control"), "still no");
        await s.Allow();
        await s.Do(CommandState.Done, "orchestrator.send", new { text = "hi" });
    }

    static async Task TurnedOff()
    {
        await using var s = await Setup.Start();
        s.Busy();
        var queued = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "queued" });
        await Until(() => s.Desk.Look(() => s.Desk.Chats[s.Chat].Queue.Count == 1), "behind the turn");
        await s.Pc.Sync.AllowControl(false);
        await s.Is(queued.Id, CommandState.NotSent, "what still waited there");
        s.Desk.EndTurn(s.Chat);
        await Until(() => s.Hub.Sync.Commands.ControlOf(s.To) == "off", "the hub hears it");
        Check(s.Desk.Did.Count == 0, "and it never went out");
        // While the PC is away: cancelled when it's back, also with a new yes.
        await s.Allow();
        await s.Away();
        var waits = await s.Do(CommandState.Waiting, "orchestrator.send", new { text = "waits" });
        await s.Pc.Sync.AllowControl(false);
        await s.Pc.Sync.AllowControl(true);
        await s.Back();
        await s.Is(waits.Id, CommandState.Cancelled, "a new yes doesn't count for it");
        Check(s.Desk.Did.Count == 0 && s.Row(waits.Id).Args == null, "nothing ran");
        await s.Do(CommandState.Done, "orchestrator.send", new { text = "new" });
    }

    // ---------------- each command ----------------
    static async Task Everything()
    {
        await using var s = await Setup.Start();
        s.Pc.Store.SetPrompt(s.TaskId, "It rounds wrong");
        await s.Do(CommandState.Done, "chat.send", new { chat = s.Chat, text = "hi" });
        await s.Do(CommandState.Refused, "chat.send", new { chat = SkreetStore.NewUid(), text = "hi" });
        await s.Do(CommandState.Done, "chat.read", new { chat = s.Chat });
        Check(s.Desk.Chats[s.Chat] is { Read: true } c && c.Got.Single() == "hi", "sent and read");
        var turn = Guid.NewGuid();
        s.Busy(turn: turn);
        await s.Do(CommandState.Refused, "chat.stop", new { chat = s.Chat, turn = SkreetStore.NewUid() });
        Check(s.Desk.Chats[s.Chat].Busy, "another turn isn't stopped");
        await s.Do(CommandState.Done, "chat.stop", new { chat = s.Chat, turn = turn.ToString("N") });
        s.Desk.Thinking = true;
        await s.Do(CommandState.Refused, "orchestrator.send", new { text = "busy" });
        s.Desk.Thinking = false;
        await s.Do(CommandState.Done, "orchestrator.send", new { text = "planning" });
        s.Desk.Thinking = true;
        await s.Do(CommandState.Refused, "orchestrator.clear", new { });
        s.Desk.Thinking = false;
        await s.Do(CommandState.Done, "orchestrator.clear", new { });
        Check(s.Desk.Did.Count(d => d == "clear") == 1, "cleared once, and not while it was thinking");

        await s.Do(CommandState.Done, "task.move", new { task = s.Task, to = "InProgress" }, "Backlog");
        await s.Do(CommandState.Done, "task.priority", new { task = s.Task, priority = "high" }, "medium");
        await s.Do(CommandState.Done, "task.pin", new { task = s.Task, pinned = true }, "false");
        await s.Do(CommandState.Done, "task.rename", new { task = s.Task, title = "Fix rounding" }, "Fix the till");
        Check(s.Pc.Store.GetTask(s.TaskId) is { Status: TaskState.InProgress, Priority: "high", Pinned: true, Title: "Fix rounding" }, "the task is as asked");
        await s.Do(CommandState.Done, "task.launch", new { task = s.Task, provider = "codex" });
        Check(s.Desk.Launched.Single() is { Provider: "codex", Prompt: "It rounds wrong", Worktree: false } l && l.Task.Id == s.TaskId && l.Folder == s.Pc.Store.GetTask(s.TaskId).WorkFolder, "launched with its own prompt and folder");

        // It waits on another task: refused with its name, and shown on the phone, until you say Start anyway there.
        var till = s.Pc.Store.GetTask(s.TaskId);
        var (needed, neededKey) = s.Pc.Store.CreateTask(till.ProjectId, "Order paper");
        Check(s.Pc.Store.SetDependencies(s.TaskId, new[] { needed }) == null, "a dependency");
        await Until(() => s.View.State().Tasks.Single(t => t.Uid == s.Task).Waits?.Text == "Waits on " + neededKey, "the phone's line");
        var waiting = await s.Do(CommandState.Refused, "task.launch", new { task = s.Task });
        Check(waiting.Message == $"{till.Key} still waits on {neededKey} (Backlog). Nothing was started." && s.Desk.Launched.Count == 1, "refused: " + waiting.Message);
        await s.Do(CommandState.Done, "task.launch", new { task = s.Task, startWaiting = true });
        Check(s.Desk.Launched[1].StartWaiting && s.Desk.Launched[1].Task.Id == s.TaskId, "Start anyway goes along to the launch queue");
        // Closed: no line, but the phone still knows what to ask before an agent reopens it.
        s.Pc.Store.MoveTask(s.TaskId, TaskState.Resolved, byUser: true);
        await Until(() => s.View.State().Tasks.Single(t => t.Uid == s.Task) is { Waits: null, WaitsIfReopened: { } w } && w.Text == "Waits on " + neededKey, "a closed task's question");
        await s.Do(CommandState.Refused, "task.launch", new { task = s.Task });
        s.Pc.Store.MoveTask(s.TaskId, TaskState.InProgress, byUser: true);
        s.Desk.Launched.RemoveAt(1);
        s.Pc.Store.MoveTask(needed, TaskState.Resolved, byUser: true);
        await Until(() => s.View.State().Tasks.Single(t => t.Uid == s.Task).Waits == null, "the line goes");

        await s.Do(CommandState.Done, "task.create", new { project = s.Project, prompt = "Print receipts\nin colour", priority = "low" });
        var made = s.Pc.Store.ListTasks(false).Single(t => t.Prompt == "Print receipts\nin colour");
        Check(made is { Priority: "low", ProjectName: "shop" } && made.Title.StartsWith("Print receipts"), "created in that project: " + made.Title);
        await Until(() => s.Desk.Look(() => s.Desk.Did.Contains("filed False True")), "and a helper may name it");
        await s.Do(CommandState.Refused, "task.create", new { project = SkreetStore.NewUid(), prompt = "x" });
        await s.Do(CommandState.Done, "task.create", new { project = s.Project, prompt = "Start it", title = "Now", launch = true, worktree = true });
        Check(s.Desk.Launched[1] is { Task: null, Title: "Now", Worktree: true } n && n.Folder == Path.Combine(s.Pc.Folder, "shop"), "and started in its folder");
        s.Pc.Store.AddNeedsYou(s.TaskId, null, "agent", "decision", "Which?");
        await Until(() => s.View.State().Needs.Count == 1, "a question");
        await s.Do(CommandState.Done, "need.resolve", new { need = s.View.State().Needs.Single().Uid });
        await Until(() => s.View.State().Needs.Count == 0, "and it's gone everywhere");
        var list = s.View.State().Commands;
        Check(list.Count > 10 && list.All(x => x.Command != "chat.read" && x.Text == null && x.Owner == s.To) && s.Hub.Store.Db.Scalar("SELECT COUNT(*) FROM sync_commands WHERE args IS NOT NULL") is 0L, "their text is gone once they ended");
        Check(!Kept(s.Hub).Contains("planning"), "from every file");
    }

    // ---------------- C1, C2: once ----------------
    static async Task OnceOnly()
    {
        await using var s = await Setup.Start();
        var ids = new List<string>();
        foreach (var (command, args, expect) in s.All().Where(a => a.Command is not ("chat.stop" or "approval.answer" or "need.resolve")))
        {
            var id = SkreetStore.NewUid();
            ids.Add(id);
            var first = await s.Do(CommandState.Done, command, args, expect, id: id);
            var again = await s.Do(CommandState.Done, command, args, expect, id: id);   // the phone didn't get the answer
            Check(first.Message == again.Message, "the same answer");
        }
        const int did = 7;   // send, read, ask, clear, launch, move and file; the other three only change the task
        await Until(() => s.Desk.Look(() => s.Desk.Did.Count == did), "all carried out");
        for (int i = 0; i < 2; i++)
        {
            // The hub never got the results: it sends them all again.
            await s.Away();
            s.Hub.Store.Db.Exec("UPDATE sync_commands SET state='Delivered', message=NULL, ended_at=NULL");
            if (i == 0) await s.Back(); else await s.Reopen();
            foreach (var id in ids) await s.Is(id, CommandState.Done, "the old answer again");
            Check(s.Desk.Did.Count == (i == 0 ? did : 0), "nothing ran twice");
        }
        Check(s.Pc.Store.ListTasks(false).Count(t => t.Title == "New") == 1, "each did once");
    }

    static async Task Crash()
    {
        await using var s = await Setup.Start();
        s.Desk.Hang = _ => true;   // it went out, and SkreetOs closes before it could say so
        var sent = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "halfway" });
        await Until(() => s.Desk.Look(() => s.Desk.Did.Count == 1), "it went out");
        s.Busy();
        var queued = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "queued" });
        await s.Reopen();
        Check((await s.Is(sent.Id, CommandState.Unknown, "nobody knows")).Message.Contains("Check there"), "and it says to look");
        await s.Is(queued.Id, CommandState.Done, "the queued one runs after all");
        Check(s.Desk.Did.SequenceEqual(new[] { "send queued" }), "once: " + string.Join(", ", s.Desk.Did));
        // The hub restarts with one that waits and one that's there.
        s.Busy();
        var there = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "there" });
        await s.Away();
        var waits = await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "waits" });
        await s.Hub.Restart(s.Hub.Sync.Port);
        s.View = new SyncView(s.Hub.Sync, s.Hub.Store);
        await s.Back();
        await Until(() => s.Desk.Look(() => s.Desk.Chats[s.Chat].Queue.Count == 2), "both wait for the turn");
        s.Desk.EndTurn(s.Chat);
        await s.Is(there.Id, CommandState.Done, "there"); await s.Is(waits.Id, CommandState.Done, "waits");
        Check(s.Desk.Did.SequenceEqual(new[] { "send queued", "send there", "send waits" }), "each once and in order");
    }

    static async Task InOrder()
    {
        await using var s = await Setup.Start();
        await s.Away();
        await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "0" }, files: new[] { await Put(s, "takes longer") });
        for (int i = 1; i < 12; i++) await s.Order("chat.send", new { chat = s.Chat, text = i.ToString() });
        await s.Back();
        await Until(() => s.Desk.Look(() => s.Desk.Did.Count == 12), "all of them");
        Check(s.Desk.Chats[s.Chat].Got.SequenceEqual(Enumerable.Range(0, 12).Select(i => i.ToString())), "in the order they were written: " + string.Join(",", s.Desk.Chats[s.Chat].Got));
        for (int i = 0; i < 100; i++) s.Hub.Store.AddCommand(new CommandRow(0, SkreetStore.NewUid(), s.To, "x", null, null, false, "x", CommandState.Delivered, null, s.Hub.Now, s.Hub.Now.AddHours(1), null), Array.Empty<CommandFile>());
        Check((await s.Order("chat.read", new { chat = s.Chat })).Problem.Contains("Too much"), "no endless list");
    }

    // ---------------- C9: behind a turn ----------------
    static async Task Queued()
    {
        await using var s = await Setup.Start();
        var turn = Guid.NewGuid();
        async Task<string> Behind(string text)
        {
            var id = (await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text })).Id;
            await Until(() => s.Desk.Look(() => s.Desk.Chats[s.Chat].Queue.Count == 1), "behind the turn");
            return id;
        }
        s.Busy(turn: turn);
        var one = await Behind("one");
        Check(!s.Hub.Sync.Commands.Cancel(one), "too late to cancel");
        await s.Do(CommandState.Done, "chat.stop", new { chat = s.Chat, turn = turn.ToString("N") });
        await s.Is(one, CommandState.NotSent, "Stop");
        s.Busy();
        var two = await Behind("two");
        s.Desk.EndTurn(s.Chat, failed: true);
        await s.Is(two, CommandState.NotSent, "a failed turn");
        s.Busy();
        var three = await Behind("three");
        await s.Away();
        s.Hub.Now += TimeSpan.FromHours(25);
        s.Hub.Sync.Commands.Tick();
        Check(s.Row(three) is { State: CommandState.Delivered, Args: null }, "past its lifetime, its text is gone from the hub");
        s.Desk.EndTurn(s.Chat, failed: true);
        await s.Back();
        await s.Is(three, CommandState.NotSent, "the PC's word counts");
        s.Busy();
        var four = await Behind("four");
        await s.Away();
        s.Desk.EndTurn(s.Chat);
        await s.Back();
        await s.Is(four, CommandState.Done, "sent while the hub was away");
        await s.Away(); await s.Back();
        Check(s.Desk.Chats[s.Chat].Got.SequenceEqual(new[] { "four" }), "nothing is delivered again");
    }

    // ---------------- C3: how long they wait ----------------
    static async Task Lifetimes()
    {
        await using var s = await Setup.Start();
        await s.Away();
        foreach (var a in s.All().Where(a => a.Command is "chat.stop" or "approval.answer" or "orchestrator.clear")) Check((await s.Order(a.Command, a.Args)).Problem.Contains("offline"), a.Command + " doesn't wait");
        var waiting = s.All().Where(a => a.Command is not ("chat.stop" or "approval.answer" or "orchestrator.clear")).Append(("task.create", new { project = s.Project, prompt = "Now", launch = true }, "launch")).ToList();
        foreach (var life in new[] { TimeSpan.FromHours(24), TimeSpan.FromDays(7) })
            foreach (bool late in new[] { false, true })
            {
                var start = s.Hub.Now;
                s.Pc.Store.Db.Exec("UPDATE tasks SET status='Backlog', priority='medium', pinned=0, title='Fix the till' WHERE id=?", s.TaskId);
                var ids = new List<(string Id, string Name)>();
                foreach (var (command, args, expect) in waiting.Where(w => (w.Command is "chat.send" or "orchestrator.send" or "task.launch" || w.Expect == "launch") == (life.TotalHours == 24)))
                {
                    var row = await s.Do(CommandState.Waiting, command, args, expect == "launch" ? null : expect);
                    Check(row.Expires - row.Created == life, command + " waits " + life);
                    ids.Add((row.Id, command));
                }
                Check(ids.Count >= 4, "enough of them");
                s.Hub.Now = start + life + (late ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(-10));
                if (late) s.Hub.Sync.Commands.Tick();
                await s.Back();
                foreach (var (id, name) in ids) await s.Is(id, late ? CommandState.Expired : name == "need.resolve" ? CommandState.Refused : CommandState.Done, $"{name}, late: {late}");
                await s.Away();
            }
        Check(s.Desk.Launched.Count == 2, "the late ones never started");
        // Just in time for the hub, but not any more when its turn comes.
        s.Busy();
        var last = (await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "last second" })).Id;
        s.Hub.Now += TimeSpan.FromHours(24) - TimeSpan.FromMilliseconds(400);
        await s.Back();
        await Task.Delay(600);
        s.Desk.EndTurn(s.Chat);
        await Until(() => !s.Row(last).Open, "it ends");
        Check(!s.Desk.Chats[s.Chat].Got.Contains("last second") && s.Row(last).State is CommandState.NotSent or CommandState.Expired, "too late for its turn, so never sent");
    }

    static async Task Cancelled()
    {
        await using var s = await Setup.Start();
        await s.Away();
        var c = await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "never mind" }, files: new[] { await Put(s, "with it") });
        Check(s.View.State().Commands.Single().Text == "never mind" && Count(s.Hub.Files) == 1, "it waits, with its file");
        Check(s.View.Cancel(c.Id) && !s.View.Cancel(c.Id) && s.Row(c.Id) is { State: CommandState.Cancelled, Args: null }, "cancelled");
        Check(Count(s.Hub.Files) == 0 && !Kept(s.Hub).Contains("never mind"), "and gone from the hub");
        // It stays on the phone's list for as long as it waits, whatever ended since.
        var old = await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "still here" });
        foreach (var name in Enumerable.Repeat("chat.read", 70).Concat(Enumerable.Repeat("task.pin", 70)))
        {
            var id = SkreetStore.NewUid();
            s.Hub.Store.AddCommand(new CommandRow(0, id, s.To, name, null, null, false, "x", CommandState.Waiting, null, s.Hub.Now, s.Hub.Now.AddHours(1), null), Array.Empty<CommandFile>());
            s.Hub.Store.FinishCommand(id, CommandEnd.Done("Done"), s.Hub.Now);
        }
        var list = s.Hub.Sync.Commands.List();
        Check(list.Any(x => x.Id == old.Id) && list.Count is > 50 and < 70 && list.All(x => x.Command != "chat.read"), "what waits is always listed: " + list.Count);
        // The phone that asked is removed from the hub.
        s.Hub.Sync.Commands.Paired = phone => phone != Phone;
        s.Hub.Sync.Commands.Tick();
        Check(s.Row(old.Id) is { State: CommandState.Cancelled, Args: null }, "a removed phone's commands don't go out");
        s.Hub.Sync.Commands.Paired = _ => true;
        await s.Back();
        await s.Do(CommandState.Done, "orchestrator.send", new { text = "after" });
        Check(s.Desk.Did.Single() == "ask after", "never sent");
    }

    // ---------------- C4 ----------------
    static async Task ChangedMeanwhile()
    {
        await using var s = await Setup.Start();
        s.Pc.Store.MoveTask(s.TaskId, TaskState.InProgress, true);
        s.Pc.Store.SetPriority(s.TaskId, "high"); s.Pc.Store.SetPinned(s.TaskId, true); s.Pc.Store.Rename(s.TaskId, "Till");
        var moved = await s.Do(CommandState.Refused, "task.move", new { task = s.Task, to = "Qa" }, "Backlog");
        Check(moved.Message.Contains(s.Pc.Store.GetTask(s.TaskId).Key) && moved.Message.Contains("since you saw it"), moved.Message);
        await s.Do(CommandState.Refused, "task.priority", new { task = s.Task, priority = "low" }, "medium");
        await s.Do(CommandState.Refused, "task.pin", new { task = s.Task, pinned = false }, "false");
        await s.Do(CommandState.Refused, "task.rename", new { task = s.Task, title = "Mine" }, "Fix the till");
        await s.Do(CommandState.Refused, "task.move", new { task = s.Task, to = "InProgress" }, "InProgress");
        Check(s.Pc.Store.GetTask(s.TaskId) is { Status: TaskState.InProgress, Priority: "high", Pinned: true, Title: "Till" }, "nothing was overwritten");
        var shop = Path.Combine(s.Pc.Folder, "shop");
        Directory.Delete(shop);
        await s.Do(CommandState.Refused, "task.launch", new { task = s.Task });
        await s.Do(CommandState.Refused, "task.create", new { project = s.Project, prompt = "x" });
        Check(s.Desk.Launched.Count == 0, "not in a folder that's gone");
        // Its result can't be saved: then the change isn't either.
        Directory.CreateDirectory(shop);
        s.Pc.Store.Db.Exec("CREATE TRIGGER no BEFORE UPDATE ON sync_command_results WHEN NEW.state='Done' BEGIN SELECT RAISE(ABORT, 'no'); END");
        await s.Do(CommandState.Refused, "task.priority", new { task = s.Task, priority = "low" }, "high");
        Check(s.Pc.Store.GetTask(s.TaskId).Priority == "high", "all or nothing");
    }

    // ---------------- C5 ----------------
    static async Task BothAnswer()
    {
        await using var s = await Setup.Start();
        s.Desk.Look(() => s.Desk.Waiting.Add("a1"));
        var both = await Task.WhenAll(s.Order("approval.answer", new { approval = "a1", choice = "allow" }), s.Order("approval.answer", new { approval = "a1", choice = "deny" }));
        await Until(() => both.All(b => !s.Row(b.Command.Id).Open), "both ended");
        var ends = both.Select(b => s.Row(b.Command.Id)).ToList();
        Check(ends.Count(e => e.State == CommandState.Done) == 1 && s.Desk.Did.Count == 1 && ends.Single(e => e.State == CommandState.Refused).Message.Contains("already ended"), "one answer counts, and the other hears so");
        await s.Do(CommandState.Refused, "approval.answer", new { approval = "a1", choice = "allow" });
        s.Desk.Look(() => s.Desk.Waiting.Add("a2"));
        await s.Do(CommandState.Done, "approval.answer", new { approval = "a2", choice = "stop" });
        Check(s.Desk.Did.Count == 2 && s.Desk.Did[^1] == "answer DenyAndStop" && s.Desk.Did.All(d => !d.Contains("Session")), "what was chosen, and never for the whole chat");
    }

    // ---------------- S7, S3 ----------------
    static async Task KeysOnlyLive()
    {
        await using var s = await Setup.Start();
        foreach (var (command, args) in new (string, object)[] { ("chat.send", new { chat = s.Chat, text = "use " + Key }), ("orchestrator.send", new { text = "use " + Key }), ("task.create", new { project = s.Project, prompt = "use " + Key }), ("task.create", new { project = s.Project, prompt = "x", title = Key }) })
        {
            var asked = await s.Order(command, args);
            Check(asked.Secret != null && asked.Command == null && !asked.Secret.Message.Contains(Key), "asked first: " + command);
        }
        Check(s.Hub.Store.RecentCommands(DateTime.MinValue, 100).Count == 0, "and nothing is kept");
        s.Busy();
        var sent = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "use " + Key }, anyway: true);
        Check(sent is { Live: true, Args: null } && s.View.State().Commands.Single().Text == null, "online: passed on, not written down");
        Check(!Kept(s.Hub).Contains(Key[..24]), "not in one of the hub's files");
        await Until(() => s.Desk.Look(() => s.Desk.Chats[s.Chat].Queue.Count == 1), "it's there");
        s.Hub.Now += TimeSpan.FromMinutes(5);
        s.Hub.Sync.Commands.Tick();
        s.Desk.EndTurn(s.Chat);
        await s.Is(sent.Id, CommandState.Done, "it may wait for its turn over there");
        Check(s.Desk.Chats[s.Chat].Got.Single() == "use " + Key && !SyncChatsTests.Bytes(s.Pc.Store).Contains(Key[..24]), "whole, and not in the PC's list of commands either");
        // A key in the prompt a task was saved with: hidden in the copy, so the phone asks; the PC looks at its own.
        s.Pc.Store.SetPrompt(s.TaskId, "use " + Key);
        await Until(() => s.View.Task(s.Task).Prompt?.Contains('•') == true, "hidden in the copy");
        Check((await s.Order("task.launch", new { task = s.Task })).Secret != null && s.Desk.Launched.Count == 0, "asked for a launch too");
        await s.Do(CommandState.Done, "task.launch", new { task = s.Task }, anyway: true);
        Check(s.Desk.Launched.Single().Prompt == "use " + Key, "and then started");
        await s.Away();
        Check((await s.Order("chat.send", new { chat = s.Chat, text = "use " + Key }, anyway: true)).Problem.Contains("nothing was sent"), "offline: refused");
        Check(s.Hub.Store.OpenCommands().Count == 0 && !Kept(s.Hub).Contains(Key[..24]), "and not kept");
    }

    // ---------------- C7: attachments ----------------
    static async Task Attachments()
    {
        await using var s = await Setup.Start();
        var one = await Put(s, "first");
        await s.Do(CommandState.Done, "chat.send", new { chat = s.Chat, text = "look" }, files: new[] { one, await Put(s, "second", "two.txt") });
        Check(s.Desk.Files.Single().SequenceEqual(new[] { "first", "second" }), "both arrived whole");
        Check(Count(s.Hub.Files) == 0 && Count(s.Pc.Uploads) == 2, "gone from the hub, and the agent's now");
        Check((await s.Order("chat.send", new { chat = s.Chat, text = "again" }, files: new[] { one })).Problem.Contains("Add it again"), "only once");
        var other = await Put(s, "other", to: SkreetStore.NewUid());
        Check((await s.Order("chat.send", new { chat = s.Chat, text = "x" }, files: new[] { other })).Command == null, "not a file of another chat");
        // Refused, not sent and expired ones don't leave anything.
        s.Busy();
        var queued = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "q" }, files: new[] { await Put(s, "third") });
        await Until(() => s.Desk.Look(() => s.Desk.Chats[s.Chat].Queue.Count == 1), "behind the turn");
        await s.Pc.Sync.AllowControl(false);
        await s.Is(queued.Id, CommandState.NotSent, "turned off");
        await Until(() => Count(s.Hub.Files) == 1, "only the one that was never sent is left on the hub");
        await s.Allow();
        await s.Away();
        var late = await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "late" }, files: new[] { await Put(s, "fourth") });
        s.Hub.Now += TimeSpan.FromHours(25);
        s.Hub.Sync.Commands.Tick();
        Check(s.Row(late.Id).State == CommandState.Expired && Count(s.Hub.Files) == 1, "expired");
        await s.Hub.Restart(s.Hub.Sync.Port);
        Check(Count(s.Hub.Files) == 0, "a restart clears what belongs to nothing");
    }

    static async Task BadAttachments()
    {
        await using var s = await Setup.Start();
        using var other = await s.Add(new Window(), "Second");
        await s.Away();
        async Task<string> Sent(string text) => (await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "with " + text }, files: new[] { await Put(s, text) })).Id;
        string cut = await Sent("cut short"), changed = await Sent("changed"), gone = await Sent("gone"), good = await Sent("good");
        string PathOf(string id) => s.Hub.Store.CommandFiles(id).Single().Path;
        File.WriteAllText(PathOf(cut), "cut");
        File.WriteAllText(PathOf(changed), "chANGed");   // the same length
        File.Delete(PathOf(gone));
        // Only for the PC it's meant for, and only once its command went out.
        var file = s.Hub.Store.CommandFiles(good).Single().Id;
        foreach (var token in new[] { null, "x", other.Vault.Token, s.Pc.Vault.Token }) Check(await Get(s.Hub, file, token) is 401 or 404, "a file for the wrong one, or too early");
        await s.Back();
        await s.Is(good, CommandState.Done, "the good one");
        foreach (var id in new[] { cut, changed, gone }) await s.Is(id, CommandState.Refused, "a bad one");
        Check(s.Desk.Did.Single() == "send with good" && s.Desk.Files.Single().Single() == "good", "no agent got the others");
        Check(Count(s.Hub.Files) == 0 && Count(s.Pc.Uploads) == 1, "and nothing of them is left");
        Check(await Get(s.Hub, file, s.Pc.Vault.Token) == 404 && await Get(s.Hub, "..%2F..%2Fhub-key.p12", s.Pc.Vault.Token) == 404, "nor can it be fetched again");
        Check(await s.View.Files.Save(Phone, s.Chat, "x", new MemoryStream(new byte[10]), 5, TimeSpan.FromSeconds(5), default) == null, "more than was announced");
    }

    static async Task<int> Get(Hub hub, string file, string token)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } });
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{hub.Sync.Port}/sync/files/{file}");
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request);
        return (int)response.StatusCode;
    }

    // ---------------- C10: a task's changes ----------------
    internal static void AddChanges(Pc pc, long task, string key, string file, string before, string after)
    {
        var repo = Directory.CreateDirectory(Path.Combine(pc.Folder, "repo " + key)).FullName;
        void Run(params string[] args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "core.autocrlf=false" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Check(p.ExitCode == 0, "git " + args[0]);
        }
        Run("init", "-q");
        File.WriteAllText(Path.Combine(repo, file), before);
        Run("add", ".");
        Run("commit", "-qm", "First");
        var made = Git.CreateWorktree(repo, key);
        pc.Store.SetWorktree(task, made.Path, made.Branch, made.BaseBranch, made.BaseCommit);
        File.WriteAllText(Path.Combine(made.Path, file), after);
    }

    static async Task Changes()
    {
        await using var s = await Setup.Start();
        const string mark = "MARKER-IN-THE-CODE";
        AddChanges(s.Pc, s.TaskId, "SHOP-1", "till.cs", "int a = 1;\n", "int a = 2; // " + mark + "\n");
        var (changes, problem) = await s.View.TaskChanges(s.Task);
        Check(changes is { Files: 1 }, "which files changed: " + problem);
        var (diff, _) = await s.View.TaskDiff(s.Task, changes.Changes[0].Id);
        Check(diff.Lines.Any(l => l.Kind == "add" && l.Text.Contains(mark)), "and what in it");
        Check((await s.View.TaskDiff(s.Task, new string('0', 16))).Problem != null && (await s.View.TaskDiff(s.Task, "C:\\x")).Problem != null && (await s.View.TaskChanges(SkreetStore.NewUid())).Problem != null, "nothing else");
        var many = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => s.View.TaskDiff(s.Task, changes.Changes[0].Id)));
        Check(many.Count(m => m.Diff != null) is >= 1 and <= SyncCommands.MostViews && many.All(m => m.Diff != null || m.Problem != null), "many at once: some are asked to wait");
        Check(!Kept(s.Hub).Contains(mark), "nothing of it is on the hub");
        await s.Pc.Sync.AllowControl(false);
        await Until(() => s.Hub.Sync.Commands.ControlOf(s.To) == "off", "off");
        Check((await s.View.TaskChanges(s.Task)).Problem.Contains("Allow"), "not without a yes");
        await s.Allow();
        // It goes away while the hub waits for the answer.
        var asked = s.View.TaskChanges(s.Task);
        await s.Away();
        var end = await asked.WaitAsync(TimeSpan.FromSeconds(10));
        Check(end.Changes != null || end.Problem != null, "an answer or a reason, at once");
        Check((await s.View.TaskChanges(s.Task)).Problem.Contains("offline") && (await s.View.TaskDiff(s.Task, changes.Changes[0].Id)).Problem.Contains("offline"), "offline");
        Check(!Kept(s.Hub).Contains(mark), "still nothing on the hub");
    }

    // ---------------- W4 ----------------
    static async Task OtherVersions()
    {
        await using var s = await Setup.Start();
        // A PC from before commands.
        await s.Away();
        s.Pc.Restart("1.2");
        await s.Back();
        Check(s.View.State().Computers.Single(c => c.Uid == s.To).Control == "update", "an older PC");
        Check((await s.Order("chat.send", new { chat = s.Chat, text = "x" })).Problem.Contains("Update it there") && (await s.View.TaskChanges(s.Task)).Problem.Contains("Update it there"), "says what to update");
        s.Window.Set(s.Chat, c => c with { Activity = "Counting", Tone = "Working", Working = true });
        await Until(() => s.View.State().Chats.Single(c => c.Uid == s.Chat).Activity == "Counting", "and it still syncs");
        await s.Away();
        // And a hub from before commands.
        s.Pc.Restart();
        await s.Hub.Restart(s.Hub.Sync.Port, "1.2");
        await s.Back();
        Check(!s.Pc.Sync.HubTakesCommands, "the card can say so");
        await s.Pc.Sync.AllowControl(false);   // changes nothing there, and breaks nothing
        await Task.Delay(100);
        Check(s.Pc.Sync.Status.State == SyncState.Connected, "still connected");
    }

    // ---------------- P1, S2 ----------------
    static async Task BothProfiles()
    {
        await using var personal = await Setup.Start(title: "MARKPERSONAL");
        await using var work = await Setup.Start(kind: Profile.Work, title: "MARKWORK");
        await personal.Do(CommandState.Done, "chat.send", new { chat = personal.Chat, text = "SAYPERSONAL" });
        await work.Do(CommandState.Done, "chat.send", new { chat = work.Chat, text = "SAYWORK" });
        foreach (var target in new[] { work.To, work.Hub.Device, "x", "" }) Check((await personal.Order("orchestrator.send", new { text = "SAYPERSONAL" }, target: target)).Status == 404, "a computer of the other profile isn't there");
        await personal.Do(CommandState.Refused, "chat.send", new { chat = work.Chat, text = "SAYPERSONAL" });
        await personal.Do(CommandState.Refused, "task.launch", new { task = work.Task });
        foreach (var (at, mark) in new[] { (work, "PERSONAL"), (personal, "MARKWORK"), (personal, "SAYWORK") }) Check(!Kept(at.Hub).Contains(mark) && !SyncChatsTests.Bytes(at.Pc.Store).Contains(mark), "nothing of one is with the other: " + mark);
        Check(work.Desk.Did.Single() == "send SAYWORK" && personal.Desk.Did.Single() == "send SAYPERSONAL", "each did its own");
    }

    static async Task RemovedPc()
    {
        await using var s = await Setup.Start();
        await s.Away();
        var c = await s.Do(CommandState.Waiting, "chat.send", new { chat = s.Chat, text = "FORGOTTEN" }, files: new[] { await Put(s, "f") });
        await s.Back();
        await s.Is(c.Id, CommandState.Done, "sent");
        s.Busy();
        var last = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.Chat, text = "FORGOTTEN too" });
        s.Hub.Sync.Remove(s.To);
        Check(s.Row(last.Id) == null && s.Row(c.Id) == null && !Kept(s.Hub).Contains("FORGOTTEN"), "its commands go with it");
        Check((await s.Order("chat.send", new { chat = s.Chat, text = "x" })).Status == 404, "and it can't be asked for anything");
        await Until(() => s.Pc.Sync.Status.State == SyncState.Stopped, "cut off");
    }

    // ---------------- the hub's own ----------------
    static async Task HubItself()
    {
        await using var s = await Setup.Start();
        var chat = SkreetStore.NewUid();
        s.Hub.Store.SaveChat(new ChatRow(chat, "claude") { Title = "Mine" });
        Check((await s.Order("orchestrator.send", new { text = "x" }, target: s.Hub.Device)).Problem.Contains("isn't ready"), "nothing carries it out yet");
        var desk = new Desk(s.Hub.Store) { Chats = { [chat] = new Desk.Chat() } };
        s.Hub.Host = desk;
        await s.Hub.Restart(s.Hub.Sync.Port);
        s.View = new SyncView(s.Hub.Sync, s.Hub.Store);
        var task = (string)s.Hub.Store.Db.Scalar("SELECT uid FROM tasks LIMIT 1");
        Check(s.View.State().Computers[0].Control == "on" && s.View.TakesFiles(chat) && s.View.Task(task) != null, "by uid, like the others");
        Task<CommandRow> Do(CommandState state, string command, object args, string expect = null, string[] files = null) => s.Do(state, command, args, expect, files: files, target: s.Hub.Device);
        await Do(CommandState.Done, "task.move", new { task, to = "InProgress" }, "Backlog");
        Check(s.Hub.Store.GetTask(s.Hub.Store.IdOfUid("tasks", task).Value).Status == TaskState.InProgress, "moved");
        await Do(CommandState.Refused, "task.move", new { task, to = "InProgress" }, "Backlog");
        await Do(CommandState.Done, "chat.send", new { chat, text = "hi" }, files: new[] { await Put(s, "own file", to: chat) });
        Check(desk.Files.Single().Single() == "own file" && Count(s.Hub.Files) == 0, "with a file");
        await Do(CommandState.Refused, "chat.send", new { chat = s.Chat, text = "hi" });   // a PC's chat isn't the hub's
        desk.Look(() => desk.Chats[chat].Busy = true);
        var queued = await Do(CommandState.Delivered, "chat.send", new { chat, text = "queued" });
        s.Hub.Sync.Commands.Closing();
        s.Hub.Host = desk = new Desk(s.Hub.Store) { Chats = { [chat] = new Desk.Chat() } };
        await s.Hub.Restart(s.Hub.Sync.Port);
        await s.Is(queued.Id, CommandState.Done, "after the hub's own restart");
        Check(desk.Did.SequenceEqual(new[] { "send queued" }), "once");
    }

    // ---------------- the page's requests ----------------
    static async Task Page(Func<IRemoteHost> host)
    {
        await using var s = await Setup.Start();
        var auth = new RemoteAuth();
        var server = new RemoteServer(host(), auth, Path.Combine(s.Pc.Folder, "uploads"), "personal") { Others = s.View };
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var site = "http://127.0.0.1:" + server.Port;
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false }) { BaseAddress = new Uri(site) };
            async Task<(int Status, JsonElement Body)> Ask(string path, object body = null, string origin = null, byte[] file = null)
            {
                using var r = new HttpRequestMessage(body == null && file == null ? HttpMethod.Get : HttpMethod.Post, "/api/v2/" + path);
                if (file != null) { r.Content = new ByteArrayContent(file); r.Content.Headers.ContentType = new("application/octet-stream"); }
                else if (body != null) r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                if (r.Method == HttpMethod.Post) r.Headers.Add("Origin", origin ?? site);
                using var a = await http.SendAsync(r);
                return ((int)a.StatusCode, JsonDocument.Parse(await a.Content.ReadAsStringAsync()).RootElement.Clone());
            }
            object Send(string text, bool anyway = false, string[] files = null) => new { id = SkreetStore.NewUid(), target = s.To, command = "chat.send", args = new { chat = s.Chat, text }, sendAnyway = anyway, files };
            foreach (var path in new[] { "commands", "commands/x/cancel", $"chats/{s.Chat}/discard" }) Check((await Ask(path, Send("x"))).Status == 401, "unpaired: " + path);
            Check((await Ask($"chats/{s.Chat}/files?name=a.txt", file: new byte[3])).Status == 401 && (await Ask($"tasks/{s.Task}/changes")).Status == 401 && Count(s.Hub.Files) == 0, "nor a file or changes");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Pair(auth.NewCode(), "Phone"));
            Check((await Ask("commands", Send("x"), "http://evil.example")).Status == 403, "from another site");
            var ok = await Ask("commands", Send("hello"));
            Check(ok.Status == 200, "sent: " + ok);
            await s.Is(Util.Str(ok.Body, "id"), CommandState.Done, "sent");
            var asked = await Ask("commands", Send("use " + Key));
            Check(asked.Status == 422 && asked.Body.TryGetProperty("secret", out _) && !asked.Body.GetRawText().Contains(Key), "asked first");
            Check((await Ask("commands", Send("use " + Key, true))).Status == 200, "then sent anyway");
            Check((await Ask("commands", new { id = SkreetStore.NewUid(), target = s.To, command = "chat.send", args = new { chat = s.Chat, text = "x" }, permission = "auto" })).Status == 400, "an unknown field");
            Check((await Ask("commands", new { id = "1", target = s.To, command = "chat.send", args = new { chat = s.Chat, text = "x" } })).Status == 400, "no id");
            var file = await Ask($"chats/{s.Chat}/files?name=a.txt", file: Encoding.UTF8.GetBytes("from the phone"));
            Check(file.Status == 200 && Count(s.Hub.Files) == 1 && (await Ask($"chats/{SkreetStore.NewUid()}/files?name=a.txt", file: new byte[3])).Status == 404, "a file for a chat that's there");
            await s.Is(Util.Str((await Ask("commands", Send("", files: new[] { Util.Str(file.Body, "id") }))).Body, "id"), CommandState.Done, "with a file");
            Check(s.Desk.Files[^1].Single() == "from the phone", "and it arrives");
            Check((await Ask($"tasks/{s.Task}/changes")).Status == 409 && (await Ask($"tasks/{s.Task}/diff?file=C:%5Cx")).Status == 400, "no worktree, and never a path");
            Check((await Ask($"computers/{s.To}/orchestrator")).Status == 200 && (await Ask("computers/x/orchestrator")).Status == 404, "its orchestrator chat");
            await s.Away();
            var waits = await Ask("commands", Send("later"));
            Check(Util.Str(waits.Body, "state") == "Waiting" && (await Ask("state")).Body.GetProperty("commands").EnumerateArray().Any(c => Util.Str(c, "text") == "later"), "it waits, and the page can show it");
            var id = Util.Str(waits.Body, "id");
            Check((await Ask($"commands/{id}/cancel", new { })).Status == 200 && (await Ask($"commands/{id}/cancel", new { })).Status == 409, "cancelled once");
        }
        finally { await server.StopAsync(); }
    }
}
