using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkreetOs;
using Desk = SyncCommandsTests.Desk;
using Hub = SyncPairingTests.Hub;
using Pc = SyncPairingTests.Pc;
using Window = SyncChatsTests.Window;

// The hub and the profile's other PCs as a Windows PC sees them, and what it may ask of the hub (src/Sync/SyncOthers.cs, SyncPeers.cs,
// SyncHubCommands.cs; docs/SYNC.md 19). Real TLS and WebSockets on this computer, with a pretend hub that carries the commands out. Made-up data only,
// and no agent ever runs. Also compiled into the Linux checks.
static class SyncPeersTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync other computers: " + message);
    }
    static Task Until(Func<bool> done, string what) => SyncPairingTests.Until(done, what);
    static readonly string Key = "sk-ant-api03-" + "Hq3Lw8Vx2Rt6Ny1Kp4Hd7Gb9Mc5Js0Fu" + "Ae2Tz6Qw8Ex";   // made up
    static IReadOnlyDictionary<string, object> Args(object of) => JsonSerializer.SerializeToElement(of).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => (object)p.Value.GetString()
    });

    public static async Task Run(string temp, Func<IRemoteHost> host = null)
    {
        SyncPairingTests.UseFolder(Directory.CreateDirectory(Path.Combine(temp, "sync peers")).FullName);
        LostAnswers();
        var all = new List<(string Name, Func<Task> Run)>
        {
            ("seen", Seen), ("messages", Messages), ("an earlier yes", EarlierYes), ("a no while copying", NoWhileCopying), ("cut off in the first round", CutOff), ("a question about an order that's on its way", StillAtIt), ("a full line that ends", FullLine), ("answers that wait", Waiting), ("the hub's own chats", HubsChats), ("no yes", NoYes), ("raw orders", RawOrders), ("each command", Everything), ("taken back", TakenBack),
            ("removed", Removed), ("once", Once), ("the hub goes away", HubAway), ("keys", Keys), ("files", Files), ("changes", Changes), ("approvals", Approvals), ("other versions", OtherVersions), ("both profiles", BothProfiles), ("a lot", ALot)
        };
        if (host != null) all.Add(("the page", () => Page(host)));
        foreach (var (name, run) in all)
            try { await run(); }
            catch (Exception ex) { throw new InvalidOperationException($"Sync other computers ({name}): {ex.Message}", ex); }
    }

    // A hub with a task and an open chat of its own, and two PCs with one each.
    sealed class Setup : IAsyncDisposable
    {
        public Hub Hub;
        public Pc A, B;
        public Window Mine = new(), Wa = new(), Wb = new();
        public Desk Desk;
        public string HubChat, HubTask, HubProject, ChatA, ChatB, TaskB;
        public long HubTaskId;
        public SyncOthers Others => A.Sync.Others;

        public static async Task<Setup> Start(Profile kind = Profile.Personal, bool yes = false, string mark = "")
        {
            var s = new Setup { Hub = await Hub.Start(kind) };
            var shop = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(s.Hub.Store.FilePath), "hubshop" + mark)).FullName;
            s.HubTaskId = s.Hub.Store.CreateTask(s.Hub.Store.ProjectFor(shop), "Hub task" + mark).Id;
            s.HubChat = s.Mine.Add(s.Hub.Store, "Hub chat" + mark, "hub says one", "hub says two");
            s.Desk = new Desk(s.Hub.Store) { Chats = { [s.HubChat] = new Desk.Chat() } };
            (s.Hub.Host, s.Hub.Local) = (s.Desk, s.Mine);
            await s.Hub.Restart();
            (s.A, s.ChatA) = await s.Add(s.Wa, "A" + mark);
            (s.B, s.ChatB) = await s.Add(s.Wb, "B" + mark);
            s.HubTask = (string)s.Hub.Store.Db.Scalar("SELECT uid FROM tasks WHERE id=?", s.HubTaskId);
            s.HubProject = (string)s.Hub.Store.Db.Scalar("SELECT p.uid FROM projects p JOIN tasks t ON t.project_id=p.id WHERE t.id=?", s.HubTaskId);
            await Until(() => s.State() is var v && v.Tasks.Any(t => t.Uid == s.HubTask) && v.Tasks.Any(t => t.Title == "Task B" + mark) && v.Computers.Count == 2 && v.Computers.All(c => c.Online), "A sees them");
            s.TaskB = s.State().Tasks.Single(t => t.Title == "Task B" + mark).Uid;
            if (yes) await s.Allow();
            return s;
        }

        async Task<(Pc, string)> Add(Window w, string name)
        {
            var pc = new Pc(Hub.Kind) { Local = w };
            pc.Host = new Desk(pc.Store);
            pc.Restart();
            pc.Store.CreateTask(pc.Store.ProjectFor(Path.Combine(pc.Folder, "shop")), "Task " + name);
            var chat = w.Add(pc.Store, "Chat " + name, "one", "two");
            await pc.Join(Hub);
            return (pc, chat);
        }

        public RemoteOthers State() => Others.State();
        public RemoteComputer Of(string device) => State().Computers.SingleOrDefault(c => c.Uid == device);
        public async Task Allow(bool on = true)
        {
            Check(Hub.Sync.Allow(A.Device, on) == null, "the hub knows this PC");
            await Until(() => Of(Hub.Device)?.Control == (on ? "on" : "off"), "A hears it");
        }
        public Task<RemoteOrdered> Order(string command, object args, string expect = null, bool anyway = false, string[] files = null, string target = null) =>
            Others.Order(new OtherOrder(target ?? Hub.Device, command, Args(args), expect, anyway, files));
        public async Task<CommandRow> Do(CommandState state, string command, object args, string expect = null, bool anyway = false, string[] files = null)
        {
            var r = await Order(command, args, expect, anyway, files);
            Check(r.Command != null, $"{command} wasn't taken: {r.Problem}{r.Secret?.Message}");
            await Until(() => Hub.Store.Command(r.Command.Id) is { Open: false } || Hub.Store.Command(r.Command.Id)?.State == state, command);
            var row = Hub.Store.Command(r.Command.Id);
            Check(row.State == state, $"{command}: {row} instead of {state}");
            return row;
        }
        public List<string> Did => Desk.Look(() => Desk.Did.ToList());
        public void Busy(bool on = true, Guid turn = default) => Desk.Look(() => { (Desk.Chats[HubChat].Busy, Desk.Chats[HubChat].Turn) = (on, turn); return 0; });

        // Everything a PC could ask of the hub, right as it would be with a yes.
        public (string Command, object Args, string Expect)[] All => new (string, object, string)[]
        {
            ("chat.send", new { chat = HubChat, text = "hi" }, null), ("chat.stop", new { chat = HubChat, turn = SkreetStore.NewUid() }, null), ("approval.answer", new { approval = "ask", choice = "allow" }, null),
            ("task.launch", new { task = HubTask }, null), ("task.create", new { project = HubProject, prompt = "New one" }, null), ("task.move", new { task = HubTask, to = "InProgress" }, "Backlog"),
            ("task.priority", new { task = HubTask, priority = "high" }, "medium"), ("task.pin", new { task = HubTask, pinned = true }, "false"), ("task.rename", new { task = HubTask, title = "Other" }, "Hub task"), ("need.resolve", new { need = SkreetStore.NewUid() }, null),
            ("orchestrator.send", new { text = "hi" }, null), ("chat.read", new { chat = HubChat }, null)
        };

        public async ValueTask DisposeAsync() { A.Dispose(); B.Dispose(); await Hub.DisposeAsync(); }
    }

    // A PC's connection made by hand: anything can be sent over it.
    sealed class Raw : IDisposable
    {
        readonly SyncSocket ws;
        readonly Hub hub;
        public readonly List<JsonElement> Heard = new();
        public string Grant;
        Raw(SyncSocket ws, Hub hub) => (this.ws, this.hub) = (ws, hub);

        public static async Task<Raw> Open(Hub hub, Pc pc, string protocol = SyncRules.Protocol)
        {
            await pc.Sync.Stop();
            var raw = new Raw(await SyncPairingTests.Open(hub, pc.Vault.Token), hub);
            await raw.ws.Send(new { type = "hello", protocol, kind = Profiles.Name(hub.Kind), profileId = hub.Sync.ProfileId, deviceId = pc.Device }, default);
            await raw.ws.Receive(TimeSpan.FromSeconds(10), default);
            await raw.ws.Send(new { type = "ready", profileId = hub.Sync.ProfileId }, default);
            return raw;
        }
        public Task Send(object m) => ws.Send(m, default);
        // The first of that type, and with that id.
        public async Task<JsonElement> Next(string type, string id = null)
        {
            while (await ws.Receive(TimeSpan.FromSeconds(10), default) is JsonElement m)
            {
                Heard.Add(m);
                if (Util.Str(m, "type") == "allowed") Grant = Util.Str(m, "grant");
                if (Util.Str(m, "type") == type && (id == null || Util.Str(m, "id") == id)) return m;
            }
            throw new InvalidOperationException("the hub hung up before " + type + (Heard.Count > 0 ? ": " + Heard[^1] : ""));
        }
        public async Task<JsonElement> Order(string command, object args, string grant, string target = null, string id = null, string expect = null, object more = null)
        {
            id ??= SkreetStore.NewUid();
            var m = new Dictionary<string, object> { ["type"] = "order", ["profileId"] = hub.Sync.ProfileId, ["id"] = id, ["target"] = target ?? hub.Device, ["command"] = command, ["grant"] = grant, ["args"] = args, ["expect"] = expect };
            if (more != null) foreach (var p in JsonSerializer.SerializeToElement(more).EnumerateObject()) m[p.Name] = p.Value;
            await Send(m);
            return await Next("ordered", id);
        }
        public void Dispose() => ws.Dispose();
    }

    // ---------------- what a PC sees ----------------
    static async Task Seen()
    {
        await using var s = await Setup.Start();
        var v = s.State();
        Check(v.Computers[0] is { Hub: true, Here: false, Control: "off" } first && first.Uid == s.Hub.Device && v.Computers.Count(c => c.Hub) == 1, "the hub first");
        Check(v.Computers.Single(c => c.Uid == s.B.Device) is { Control: "phone", Online: true, CopiedUtc: not null, Allowed: null } && v.Computers.All(c => c.Uid != s.A.Device), "the other PC, and never this one: " + JsonSerializer.Serialize(v.Computers));
        Check(v.Tasks.All(t => t.Owner != s.A.Device) && v.Chats.All(c => c.Owner != s.A.Device && c.Uid != s.ChatA) && v.Chats.Any(c => c.Uid == s.HubChat) && v.Chats.Any(c => c.Uid == s.ChatB), "their tasks and chats");
        Check(s.Others.Task(s.HubTask) != null && s.Others.Task(SkreetStore.NewUid()) == null, "a task by itself");

        // What they're doing right now, on both sides.
        var turn = Guid.NewGuid();
        s.Wb.Set(s.ChatB, c => c with { Tone = "Working", Working = true, Activity = "Reading files", TurnId = turn });
        s.Mine.Set(s.HubChat, c => c with { Tone = "Working", Working = true, Activity = "Running tests", TurnId = turn });
        await Until(() => s.State().Chats.Single(c => c.Uid == s.ChatB) is { Tone: "Working", Activity: "Reading files", Open: true } && s.State().Chats.Single(c => c.Uid == s.HubChat) is { Tone: "Working", Activity: "Running tests" } h && h.TurnId == SyncId.ToDatabase(turn), "live state of both");
        Check(!SyncChatsTests.Bytes(s.A.Store).Contains("Reading files") && !SyncChatsTests.Bytes(s.Hub.Store).Contains("Reading files"), "live state is in no file");
        s.A.Store.CreateTask(s.A.Store.ProjectFor(Path.Combine(s.A.Folder, "shop")), "Mine alone");
        s.B.Store.Rename(s.B.Store.IdOfUid("tasks", s.TaskB).Value, "Task B, renamed", null);
        await Until(() => s.State().Tasks.Single(t => t.Uid == s.TaskB).Title == "Task B, renamed", "a change over there");
        Check(s.State().Tasks.All(t => t.Title != "Mine alone"), "this PC's own never come back");

        // B goes away.
        await s.B.Sync.Stop();
        await Until(() => s.Of(s.B.Device) is { Online: false, LastSeenUtc: not null }, "offline, and when it was last seen");
        Check(s.State().Chats.Single(c => c.Uid == s.ChatB) is { Tone: null, State: "Was working" } && s.State().Tasks.Any(t => t.Uid == s.TaskB), "its copy stays, and nobody claims it's still working");
        // The hub goes away.
        int port = s.Hub.Sync.Port;
        await s.Hub.Sync.StopAsync();
        await Until(() => s.Of(s.Hub.Device) is { Online: false, LastSeenUtc: not null }, "the hub is offline");
        Check(s.State().Computers.All(c => !c.Online) && s.State().Chats.All(c => c.Tone == null) && s.State().Tasks.Any(t => t.Uid == s.HubTask) && s.Of(s.B.Device).Notice.Contains("can't tell"), "all of it is from before");
        // SkreetOs starts again without the hub.
        await s.A.Sync.Stop();
        s.A.Restart();
        s.A.Sync.Start();
        await Until(() => s.State().Tasks.Any(t => t.Uid == s.HubTask) && s.State().Tasks.Any(t => t.Uid == s.TaskB), "still shown after a restart");
        Check(s.State().Computers is { Count: 2 } two && two.All(c => !c.Online && c.CopiedUtc != null) && two[0].Hub, "with how old it is");
        await s.Hub.Restart(port);
        await Until(() => s.Of(s.Hub.Device) is { Online: true }, "back");

        // This PC leaves: nothing of the others stays.
        await s.A.Sync.Unpair();
        Check(!s.Others.Paired && s.State().Computers.Count == 0 && s.State().Tasks.Count == 0 && !File.Exists(SyncReplica.FileFor(s.A.Store)), "unpaired: nothing is left, and the file is gone");
        using var never = new Pc(Profile.Personal);
        never.Sync.Start();
        Check(!never.Sync.Others.Paired && never.Sync.Others.State().Computers.Count == 0 && (await never.Sync.Others.Order(new OtherOrder(s.Hub.Device, "chat.send", Args(new { chat = s.HubChat, text = "x" })))).Command == null, "never paired: nothing at all");
    }

    // ---------------- messages ----------------
    static async Task Messages()
    {
        await using var s = await Setup.Start();
        async Task<OtherMessages> Read(long? before = null, string have = null) => await s.Others.Messages(s.ChatB, before, have);
        Check((await Read()).Problem != null, "B copies none");
        await s.B.Sync.CopyChatText(true, others: false);
        await Until(() => s.Hub.Sync.Copies.Texts(SyncId.FromDatabase(s.B.Device)).Count > 0, "for the phone");
        var no = await Read();
        Check(no.Messages == null && no.Problem.Contains("doesn't show its chat messages") && s.Of(s.B.Device) is { ChatText: false }, "not for other PCs: " + no.Problem);

        s.Wb.Write(s.ChatB, "ZEBRAMARK three");
        s.Wb.Write(s.ChatB, "the key is " + Key);
        await s.B.Sync.CopyChatText(true, others: true);
        await Until(() => s.Of(s.B.Device).ChatText, "A hears of the yes");
        await Until(() => Read().Result.Messages?.Count == 4, "all four");
        var m = await Read();
        Check(m.Messages.Select(x => x.Text).Take(3).SequenceEqual(new[] { "one", "two", "ZEBRAMARK three" }) && m.Messages[0].Role == "user" && m.Messages[1] is { Role: "agent", Who: "Claude" } && !m.Messages[3].Text.Contains(Key), "in order, with who said them, and keys hidden");
        Check((await Read(have: m.Rev)) is { Messages: null, Problem: null } same && same.Rev == m.Rev, "nothing new: nothing is sent");
        s.Wb.Write(s.ChatB, "five");
        await Until(() => Read(have: m.Rev).Result.Messages?.Count == 5, "what's new comes");
        for (int i = 0; i < 100; i++) s.Wb.Write(s.ChatB, "line " + i);
        await Until(() => Read().Result is { Earlier: true, Messages.Count: 60 } x && x.Messages[^1].Text == "line 99", "the newest 60");
        var last = await Read();
        var before = await Read(last.First);
        Check(before.Messages[^1].Text == "line 39" && before.First + before.Messages.Count == last.First && before.Load == last.Load, "and those before them");
        Check(!SyncChatsTests.Bytes(s.A.Store).Contains("ZEBRAMARK"), "none of it is kept on the PC that looks");

        // Only to whoever asked, and only what it asked for.
        using (var raw = await Raw.Open(s.Hub, s.A))
        {
            s.Wb.Write(s.ChatB, "GIRAFFEMARK");
            await Task.Delay(400);
            async Task<JsonElement> Ask(string owner, string chat) { var id = SkreetStore.NewUid(); await raw.Send(new { type = "chat.open", profileId = s.Hub.Sync.ProfileId, id, owner, chat }); return await raw.Next("chat.page", id); }
            Check(Util.Str(await Ask(s.Hub.Device, s.ChatB), "problem") != null && Util.Str(await Ask(s.B.Device, s.HubChat), "problem") != null && Util.Str(await Ask(s.A.Device, s.ChatA), "problem") != null && Util.Str(await Ask("x", s.ChatB), "problem") != null, "a chat only under its own computer");
            Check(!raw.Heard.Any(h => h.GetRawText().Contains("GIRAFFEMARK") || h.GetRawText().Contains("ZEBRAMARK")), "nobody opened it, so nothing was sent");
        }
        s.A.Sync.Start();
        await Until(() => s.Of(s.B.Device) is { Online: true, ChatText: true }, "connected again");
        Check((await Read()).Messages != null, "it can still be opened");
        // Taken back: at once, for the other PCs alone.
        await s.B.Sync.CopyChatText(true, others: false);
        await Until(() => !s.Of(s.B.Device).ChatText, "A hears the no");
        Check((await Read()).Messages == null && s.Hub.Sync.Copies.Texts(SyncId.FromDatabase(s.B.Device)).Count > 0, "not shown any more; the phone still can");
        await s.B.Sync.CopyChatText(true, others: true);
        await Until(() => Read().Result.Messages != null, "on again");
        await s.B.Sync.CopyChatText(false);
        await Until(() => Read().Result.Messages == null, "off for everyone");
    }

    // A no to the other PCs while a lot is still being copied: it doesn't wait for that.
    static async Task NoWhileCopying()
    {
        await using var s = await Setup.Start();
        for (int c = 0; c < 60; c++) s.Wb.Add(s.B.Store, "Long " + c, Enumerable.Range(0, 400).Select(i => "Some words " + i).ToArray());
        await s.B.Sync.CopyChatText(true, others: true);
        int Copied() => s.Hub.Sync.Copies.Texts(SyncId.FromDatabase(s.B.Device)).Count;
        await Until(() => Copied() > 1 && s.Hub.Store.Computers().Single(c => c.DeviceId == s.B.Device).SharesText, "some of it");
        await s.B.Sync.CopyChatText(true, others: false);
        await Until(() => !s.Hub.Store.Computers().Single(c => c.DeviceId == s.B.Device).SharesText, "the hub hears the no");
        Check(Copied() < 55, "before the rest was copied: " + Copied());
        await Until(() => Copied() >= 60, "and the copying for the phone goes on");
    }

    // What waits to be sent when the yes ends isn't sent any more, and a PC that asks without reading the answers isn't listened to for long.
    static async Task CutOff()
    {
        await using var s = await Setup.Start();
        await s.B.Sync.CopyChatText(true, others: true);
        SyncChats.Session session = null;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profile = s.Hub.Sync.ProfileId;
        session = new SyncChats(s.B.Store, s.Wb) { EveryText = TimeSpan.FromMilliseconds(20) }.Begin(profile, SyncId.FromDatabase(s.B.Device), (m, _, _) => { asked.TrySetResult(); return Task.FromResult(true); });
        using var cut = new CancellationTokenSource();
        var text = Task.Run(() => session.Text(new TaskCompletionSource().Task, cut.Token));   // the records never get that far
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(session.Take(JsonSerializer.SerializeToElement(new { type = "chat.have", profileId = profile, chats = Array.Empty<object>() })), "the hub's answer");
        await Task.Delay(200);
        Check(!text.IsCompleted, "it waits for the records");
        cut.Cancel();
        Check(await Task.WhenAny(text, Task.Delay(5000)) == text, "and ends with the connection");
    }

    // Holds a lock of the hub's from another thread, so what needs it takes its time.
    sealed class Held : IDisposable
    {
        readonly ManualResetEventSlim done = new();
        readonly Thread by;
        public Held(object what)
        {
            using var has = new ManualResetEventSlim();
            by = new Thread(() => { lock (what) { has.Set(); done.Wait(); } }) { IsBackground = true };
            by.Start();
            has.Wait();
        }
        public void Dispose() { done.Set(); by.Join(); }
    }
    static object Inside(object of, string field) => of.GetType().GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(of);

    static async Task StillAtIt()
    {
        await using var s = await Setup.Start(yes: true);
        var yes = s.Hub.Store.AllowedOf(s.A.Device);
        using var raw = await Raw.Open(s.Hub, s.A);
        var id = SkreetStore.NewUid();
        using (new Held(Inside(s.Hub.Sync.Commands.Files, "unsent")))
        {
            await raw.Send(new { type = "order", profileId = s.Hub.Sync.ProfileId, id, target = s.Hub.Device, command = "chat.send", grant = yes, args = new { chat = s.HubChat, text = "slow" }, files = new[] { SkreetStore.NewUid() } });
            await raw.Send(new { type = "order.ask", profileId = s.Hub.Sync.ProfileId, id });
            var said = await raw.Next("ordered", id);
            Check(!Util.Bool(said, "unknown") && Util.Bool(said, "unsure"), "nobody says that it never got there: " + said);
        }
        Check(Util.Str(await raw.Next("ordered", id), "problem")?.Contains("isn't on the hub any more") == true, "its own answer still comes");
        await raw.Send(new { type = "order.ask", profileId = s.Hub.Sync.ProfileId, id });
        Check(Util.Bool(await raw.Next("ordered", id), "unknown"), "after that it's sure");
    }

    // More questions than there's room for, and then something else ends the session: it doesn't wait for room that nobody makes any more.
    static async Task FullLine()
    {
        await using var s = await Setup.Start(yes: true);
        var yes = s.Hub.Store.AllowedOf(s.A.Device);
        using var raw = await Raw.Open(s.Hub, s.A);
        bool There() => s.Hub.Sync.Now().Single(c => c.Row.DeviceId == s.A.Device).Online;
        await Until(There, "connected");
        using (new Held(Inside(s.Hub.Sync.Commands.Files, "unsent")))
        {
            for (int i = 0; i < 20; i++)
                await raw.Send(new { type = "order", profileId = s.Hub.Sync.ProfileId, id = SkreetStore.NewUid(), target = s.Hub.Device, command = "chat.send", grant = yes, args = new { chat = s.HubChat, text = "x" }, files = new[] { SkreetStore.NewUid() } });
            await Task.Delay(500);
            s.Hub.Store.Db.Exec("ALTER TABLE sync_commands RENAME TO away");
            try { await Until(() => !There(), "the session ends"); }
            finally { s.Hub.Store.Db.Exec("ALTER TABLE away RENAME TO sync_commands"); }
        }
    }

    static async Task Waiting()
    {
        await using var s = await Setup.Start(yes: true);
        await s.B.Sync.CopyChatText(true, others: true);
        await Until(() => s.Hub.Sync.Copies.Texts(SyncId.FromDatabase(s.B.Device)).Count > 0, "copied");
        var peers = s.Hub.Sync.Peers;
        JsonElement About(string owner) => JsonSerializer.SerializeToElement(new { owner });
        Check(peers.MayShow(About(s.B.Device)) && peers.MayShow(About(s.Hub.Device)) && !peers.MayShow(About(SkreetStore.NewUid())), "may be shown");
        s.Mine.Ask("ask", s.HubChat, ApprovalRisk.High);
        // Tell, with a line that's full: the yes ends while the message waits.
        var went = new List<string>();
        using (var stop = new CancellationTokenSource())
        {
            bool first = true;
            var telling = peers.Tell(s.A.Device, (m, _, still) =>
            {
                var text = JsonSerializer.Serialize(m, JsonSerializerOptions.Web);
                if (first && text.Contains("\"detail\":\"ls\"")) { first = false; s.Hub.Sync.Allow(s.A.Device, false); }
                bool ok = still?.Invoke() != false;
                if (ok) lock (went) went.Add(text);
                return Task.FromResult(ok);
            }, stop.Token);
            await Until(() => { lock (went) return !first && went.Any(t => t.Contains("Run a made-up test")); }, "what it's about");
            stop.Cancel();
            try { await telling; } catch (OperationCanceledException) { }
        }
        Check(went.All(t => !t.Contains("\"detail\":\"ls\"")), "all of a permission request doesn't go to a PC whose yes just ended");
        await s.Allow();
        var yes = s.Hub.Store.AllowedOf(s.A.Device);
        using var raw = await Raw.Open(s.Hub, s.A);
        const int many = 3000;
        async Task Flood() { for (int i = 0; i < many; i++) await raw.Send(new { type = "chat.open", profileId = s.Hub.Sync.ProfileId, id = SkreetStore.NewUid(), owner = s.B.Device, chat = s.ChatB }); }
        var flood = Flood();
        int answered = 0;
        for (; answered < many; answered++) Check(Util.Str(await raw.Next("chat.page"), "problem") == null, "each is answered, none with an excuse");
        await flood;
        await s.B.Sync.CopyChatText(true, others: false);
        await Until(() => !peers.MayShow(About(s.B.Device)), "not any more");
        Check(!s.Hub.Sync.Commands.MayView(s.A.Device, JsonSerializer.SerializeToElement(new { control = SkreetStore.NewUid() })) && s.Hub.Sync.Commands.MayView(s.A.Device, JsonSerializer.SerializeToElement(new { control = yes })), "changes too");
    }

    // A PC that said yes when the question only named the hub and the phone.
    static async Task EarlierYes()
    {
        await using var s = await Setup.Start();
        await s.B.Sync.CopyChatText(true, others: true);
        await Until(() => s.Of(s.B.Device).ChatText, "on");
        await s.B.Sync.Stop();
        s.B.Store.Db.Exec("UPDATE sync_binding SET chat_others=NULL");   // as the version before this one left it
        Check(s.B.Store.ChatText() == ChatTextAnswer.Yes && s.B.Store.ChatTextForOthers() == null, "it has to be asked");
        s.B.Restart();
        s.B.Sync.Start();
        await Until(() => s.Of(s.B.Device) is { Online: true, ChatText: false }, "until then it's no");
        s.Wb.Write(s.ChatB, "more");
        await Until(() => s.Hub.Sync.Copies.Text(SyncId.FromDatabase(s.B.Device), SyncId.FromDatabase(s.ChatB), 10)?.Messages.Count == 3, "the phone goes on");
        Check((await s.Others.Messages(s.ChatB)).Messages == null, "but no other PC");
        await s.B.Sync.CopyChatText(true, others: true);
        await Until(() => s.Others.Messages(s.ChatB).Result.Messages?.Count == 3, "after the answer");
    }

    static async Task HubsChats()
    {
        await using var s = await Setup.Start();
        var m = await s.Others.Messages(s.HubChat);
        Check(m.Messages?.Select(x => x.Text).SequenceEqual(new[] { "hub says one", "hub says two" }) == true, "an open one: " + m.Problem);
        s.Mine.Do(() => s.Mine.Open[0].Chat.Messages.Add(new ChatMessage { Role = "user", Text = "asked with " + Key, Ts = DateTime.UtcNow, PhoneUtc = DateTime.UtcNow, PcName = "DESK" }));
        var next = await s.Others.Messages(s.HubChat, have: m.Rev);
        Check(next.Messages?[^1] is { Role: "user", Who: "You, from DESK" } said && !said.Text.Contains(Key), "whose message it is, and without the key");
        Check((await s.Others.Messages(s.HubChat, have: next.Rev)).Messages == null, "nothing new");
        s.Mine.Close(s.Hub.Store, s.HubChat);
        await Until(() => s.Others.Messages(s.HubChat).Result.Messages?.Count == 3, "a closed one, from its CLI's history");
        int reads = s.Mine.Reads;
        for (int i = 0; i < 5; i++) await s.Others.Messages(s.HubChat);
        Check(s.Mine.Reads == reads, "which isn't read again each time");
        Check(!SyncChatsTests.Bytes(s.A.Store).Contains("hub says") && !SyncChatsTests.Bytes(s.Hub.Store).Contains("hub says"), "kept nowhere");
    }

    // ---------------- the yes ----------------
    static async Task NoYes()
    {
        await using var s = await Setup.Start();
        s.Desk.Look(() => s.Desk.Waiting.Add("ask"));
        s.Busy();
        foreach (var (command, args, expect) in s.All)
        {
            var r = await s.Order(command, args, expect);
            Check(r.Command == null && r.Problem == SyncHubCommands.NotFromPc, $"{command} without a yes: {r}");
        }
        Check((await s.Others.TaskChanges(s.HubTask)).Problem == SyncHubCommands.NotFromPc, "nor its changes");
        Check(s.Hub.Store.RecentCommands(DateTime.MinValue, 100, s.A.Device).Count == 0 && s.Did.Count == 0, "and nothing is on the list");
    }

    // The hub decides by itself, whatever a PC sends.
    static async Task RawOrders()
    {
        await using var s = await Setup.Start();
        s.Desk.Look(() => s.Desk.Waiting.Add("ask"));
        s.Hub.Sync.Allow(s.B.Device, true);
        var bs = s.Hub.Store.AllowedOf(s.B.Device);
        using (var raw = await Raw.Open(s.Hub, s.A))
        {
            await raw.Next("allowed");
            Check(raw.Grant == null, "it hears that it's off");
            foreach (var grant in new[] { null, "", SkreetStore.NewUid(), SyncCommands.Own, bs })
                foreach (var (command, args, expect) in s.All)
                    Check(Util.Str(await raw.Order(command, args, grant, expect: expect), "problem") == SyncHubCommands.NotFromPc, $"{command} with the yes {grant ?? "(none)"}");
            // Nothing it says can turn it on.
            foreach (var m in new object[]
            {
                new { type = "allowed", profileId = s.Hub.Sync.ProfileId, on = true, grant = SkreetStore.NewUid() }, new { type = "allow", profileId = s.Hub.Sync.ProfileId, on = true, device = s.A.Device },
                new { type = "control", profileId = s.Hub.Sync.ProfileId, on = true, grant = bs }, new { type = "peer", profileId = s.Hub.Sync.ProfileId, owner = s.A.Device, on = true }
            }) await raw.Send(m);
            Check(Util.Str(await raw.Order("chat.send", new { chat = s.HubChat, text = "x" }, bs), "problem") == SyncHubCommands.NotFromPc && s.Hub.Store.AllowedOf(s.A.Device) == null, "a PC can't allow itself");
            // A file, before the yes: not taken, and nothing is written.
            using var http = Client(s.A.Vault.Token);
            using var refused = await http.PostAsync($"https://127.0.0.1:{s.Hub.Sync.Port}/sync/files?chat={s.HubChat}&name=a.txt", new ByteArrayContent(new byte[5]));
            Check(refused.StatusCode == HttpStatusCode.Forbidden && Count(s.Hub.Files) == 0, "nor a file");

            // With the yes: only for the hub, only what's on the list, and nothing else in it.
            s.Hub.Sync.Allow(s.A.Device, true);
            var yes = s.Hub.Store.AllowedOf(s.A.Device);
            Check(Util.Str(await raw.Order("chat.send", new { chat = s.HubChat, text = "x" }, bs), "problem") == SyncHubCommands.NotFromPc, "another PC's yes isn't this one's");
            foreach (var (command, args, expect) in s.All) Check(Util.Str(await raw.Order(command, args, yes, s.B.Device, expect: expect), "problem") == SyncHubCommands.OnlyPhone, command + " for another PC");
            foreach (var target in new[] { s.A.Device, "", "all", SkreetStore.NewUid() }) Check(Util.Str(await raw.Order("chat.send", new { chat = s.HubChat, text = "x" }, yes, target), "problem") == SyncHubCommands.OnlyPhone, "for " + target);
            foreach (var (command, args) in new (string, object)[]
            {
                ("orchestrator.send", new { text = "x" }), ("chat.read", new { chat = s.HubChat }), ("settings.set", new { name = "x" }), ("task.launch", new { task = s.HubTask, permission = "bypassPermissions" }), ("task.launch", new { task = s.HubTask, model = "x" }),
                ("task.create", new { project = s.HubProject, prompt = "p", folder = "/" }), ("task.create", new { project = "/home", prompt = "p" }), ("approval.answer", new { approval = "ask", choice = "session" }), ("chat.send", new { chat = s.HubChat, text = "x", files = new[] { "/etc/passwd" } })
            }) Check(await raw.Order(command, args, yes) is var r && Util.Str(r, "problem") != null && !(Util.Has(r, "command", out var c) && c.ValueKind == JsonValueKind.Object), $"{command} {JsonSerializer.Serialize(args)}");
            Check(Util.Str(await raw.Order("chat.send", new { chat = s.HubChat, text = "x" }, yes, more: new { permission = "auto" }), "problem") != null, "an unknown field");
            // Another computer's things under the hub's name.
            foreach (var (command, args) in new (string, object)[] { ("chat.send", new { chat = s.ChatB, text = "x" }), ("task.launch", new { task = s.TaskB }) })
            {
                var id = SkreetStore.NewUid();
                await raw.Order(command, args, yes, id: id);
                await Until(() => s.Hub.Store.Command(id) is { Open: false }, "over");
                Check(s.Hub.Store.Command(id).State == CommandState.Refused, command + " for a thing of another PC");
            }
            // The way the hub's commands go isn't one for PCs.
            var direct = SkreetStore.NewUid();
            await raw.Send(new { type = "command", profileId = s.Hub.Sync.ProfileId, id = direct, target = s.B.Device, command = "chat.send", control = yes, args = new { chat = s.ChatB, text = "x" } });
            Check(Util.Str(await raw.Next("result", direct), "state") == "Refused", "no command from PC to PC");
        }
        Check(s.Did.Count == 0 && ((Desk)s.B.Host).Did.Count == 0 && s.Hub.Store.GetTask(s.HubTaskId) is { Pinned: false, Status: TaskState.Backlog, Priority: "medium" }, "nothing happened anywhere: " + string.Join(", ", s.Did));
        Check(s.Hub.Store.OpenCommands().Count == 0, "and nothing waits");
    }

    static HttpClient Client(string token)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }
    static int Count(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length : 0;

    static async Task Everything()
    {
        await using var s = await Setup.Start(yes: true);
        var from = new List<string>();
        s.Desk.Hang = c => { from.Add(c.From); return false; };
        s.Desk.Launching = c => from.Add(c.From);
        await s.Do(CommandState.Done, "chat.send", new { chat = s.HubChat, text = "hello" });
        await s.Do(CommandState.Done, "task.move", new { task = s.HubTask, to = "InProgress" }, "Backlog");
        await s.Do(CommandState.Refused, "task.move", new { task = s.HubTask, to = "Qa" }, "Backlog");   // it isn't there any more
        await s.Do(CommandState.Done, "task.priority", new { task = s.HubTask, priority = "high" }, "medium");
        await s.Do(CommandState.Done, "task.pin", new { task = s.HubTask, pinned = true }, "false");
        await s.Do(CommandState.Done, "task.rename", new { task = s.HubTask, title = "Renamed" }, "Hub task");
        await s.Do(CommandState.Done, "task.create", new { project = s.HubProject, prompt = "Only file it", title = "Filed" });
        await s.Do(CommandState.Done, "task.create", new { project = s.HubProject, prompt = "Start it", title = "Started", launch = true });
        await s.Do(CommandState.Done, "task.launch", new { task = s.HubTask });
        var turn = Guid.NewGuid();
        s.Busy(true, turn);
        await s.Do(CommandState.Refused, "chat.stop", new { chat = s.HubChat, turn = SkreetStore.NewUid() });
        await s.Do(CommandState.Done, "chat.stop", new { chat = s.HubChat, turn = SyncId.ToDatabase(turn) });
        s.Hub.Store.AddNeedsYou(s.HubTaskId, null, "Claude", "decision", "Which one?");
        await Until(() => s.State().Needs.Any(n => n.Owner == s.Hub.Device), "it needs you");
        await s.Do(CommandState.Done, "need.resolve", new { need = s.State().Needs.Single(n => n.Owner == s.Hub.Device).Uid });
        Check(s.Hub.Store.GetTask(s.HubTaskId) is { Title: "Renamed", Priority: "high", Pinned: true }, "it's all on the hub");
        Check(from.Count == 3 && from.All(f => f == Environment.MachineName), "marked with this PC's name: " + string.Join(", ", from));
        await Until(() => s.State().Tasks.Any(t => t.Title == "Filed" && t.Owner == s.Hub.Device) && s.State().Tasks.Any(t => t.Title == "Renamed"), "and comes back here");
        Check(s.A.Store.ListTasks(false).All(t => t.Title is not ("Started" or "Filed" or "Renamed")), "never as this PC's own");
        await Until(() => s.State().Commands.Count >= 12, "the list");
        Check(s.State().Commands.All(c => c.Owner == s.Hub.Device), "of what it asked");
        // The phone's list and a PC's are apart.
        var view = new SyncView(s.Hub.Sync, s.Hub.Store);
        Check(view.State().Commands.Count == 0, "the phone doesn't see what a PC asked");
        var phone = await view.Order(new RemoteOrder(SkreetStore.NewUid(), s.Hub.Device, "chat.send", JsonSerializer.SerializeToElement(new { chat = s.HubChat, text = "from the phone" }), null, false, Array.Empty<string>(), null, "phone-1"));
        await Until(() => s.Did.Contains("send from the phone"), "the phone still works");
        await Task.Delay(300);
        Check(s.State().Commands.All(c => c.Id != phone.Command.Id) && !view.Cancel(s.State().Commands[0].Id), "nor the other way");
    }

    static async Task TakenBack()
    {
        await using var s = await Setup.Start(yes: true);
        var old = s.Hub.Store.AllowedOf(s.A.Device);
        s.Busy();
        var queued = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.HubChat, text = "behind the turn" });
        await s.Allow(false);
        await Until(() => s.Hub.Store.Command(queued.Id) is { Open: false }, "it's over");
        Check(s.Hub.Store.Command(queued.Id) is { State: CommandState.NotSent or CommandState.Cancelled } c && c.Message != null && c.Args == null, "what waited is cancelled, and its text is gone: " + s.Hub.Store.Command(queued.Id));
        s.Desk.EndTurn(s.HubChat);
        Check((await s.Order("chat.send", new { chat = s.HubChat, text = "x" })).Problem == SyncHubCommands.NotFromPc && s.Did.Count == 0, "and nothing goes out");
        // On again is another yes: one of before doesn't count.
        await s.Allow();
        Check(s.Hub.Store.AllowedOf(s.A.Device) is string now && now != old, "a new one");
        using (var raw = await Raw.Open(s.Hub, s.A)) Check(Util.Str(await raw.Order("chat.send", new { chat = s.HubChat, text = "late" }, old), "problem") == SyncHubCommands.NotFromPc, "an order from before");
        // Taken back while the order waits on the hub's list, before anything looked at it.
        var id = SkreetStore.NewUid();
        s.Hub.Store.AddCommand(new CommandRow(0, id, s.Hub.Device, "chat.send", s.HubChat, JsonSerializer.Serialize(new { args = new { chat = s.HubChat, text = "waited" }, expect = (string)null }), false, old, CommandState.Waiting, null, s.Hub.Now, s.Hub.Now.AddHours(1), null, null, s.A.Device), Array.Empty<CommandFile>());
        s.Hub.Sync.Commands.Tick();
        await Until(() => s.Hub.Store.Command(id) is { Open: false }, "over");
        Check(s.Hub.Store.Command(id).State == CommandState.Cancelled && s.Did.Count == 0, "never started");
        // Over and over while orders come in: only those whose yes was good at that moment run, and the last no holds.
        s.A.Sync.Start();
        await Until(() => s.Of(s.Hub.Device) is { Online: true, Control: "on" }, "connected");
        var going = Enumerable.Range(0, 20).Select(async i => { await Task.Delay(i * 7); await s.Order("chat.send", new { chat = s.HubChat, text = "race " + i }); }).ToList();
        for (int i = 0; i < 10; i++) { s.Hub.Sync.Allow(s.A.Device, i % 2 == 1); await Task.Delay(11); }
        s.Hub.Sync.Allow(s.A.Device, false);
        var had = s.Did.Count;
        await Task.WhenAll(going);
        await Task.Delay(200);
        Check(s.Did.Count <= had + 1 && s.Did.Distinct().Count() == s.Did.Count && s.Hub.Store.OpenCommands().Count == 0, "after the no nothing starts any more, and none ran twice");
    }

    static async Task Removed()
    {
        await using var s = await Setup.Start(yes: true);
        s.Hub.Sync.Remove(s.A.Device);
        await Until(() => s.A.Sync.Status.State == SyncState.Stopped, "out");
        Check((await s.Order("chat.send", new { chat = s.HubChat, text = "x" })).Command == null && s.Did.Count == 0, "removed");
        await s.A.Sync.Unpair();
        await s.A.Join(s.Hub);
        await Until(() => s.Of(s.Hub.Device) is { Online: true, Control: "off" }, "paired again: off");
        await s.Allow();
        s.Busy();
        var before = await s.Do(CommandState.Delivered, "chat.send", new { chat = s.HubChat, text = "words of before" });
        await s.A.Sync.Unpair();
        await s.A.Join(s.Hub);
        await Until(() => s.Of(s.Hub.Device) is { Online: true, Control: "off" }, "the same when the PC left by itself");
        Check(s.Hub.Store.Command(before.Id) is { Open: false, Args: null } && s.State().Commands.Count == 0, "what it asked in an earlier pairing is over, and isn't on its list: " + s.Hub.Store.Command(before.Id));
        using (var raw = await Raw.Open(s.Hub, s.A))
        {
            await raw.Send(new { type = "order.ask", profileId = s.Hub.Sync.ProfileId, id = before.Id });
            Check(Util.Bool(await raw.Next("ordered", before.Id), "unknown"), "nor can it be asked for");
        }
        s.A.Sync.Start();
        await Until(() => s.Of(s.Hub.Device) is { Online: true }, "connected again");
        Check((await s.Order("chat.send", new { chat = s.HubChat, text = "x" })).Problem == SyncHubCommands.NotFromPc, "it has to be allowed again");
        Check(s.Hub.Sync.Allow(SkreetStore.NewUid(), true) != null, "nobody else can be allowed");
        // A PC that leaves the hub's list goes from the others' screens.
        s.Hub.Sync.Remove(s.B.Device);
        await Until(() => s.State().Computers.Count == 1 && s.State().Tasks.All(t => t.Uid != s.TaskB), "B is gone here too");
    }

    // ---------------- at most once ----------------
    static async Task Once()
    {
        await using var s = await Setup.Start(yes: true);
        s.Hub.Sync.Allow(s.B.Device, true);
        string id = SkreetStore.NewUid(), yes = s.Hub.Store.AllowedOf(s.A.Device), bs = s.Hub.Store.AllowedOf(s.B.Device);
        object say = new { chat = s.HubChat, text = "once" };
        async Task<JsonElement> Ask(Raw raw, string about) { await raw.Send(new { type = "order.ask", profileId = s.Hub.Sync.ProfileId, id = about }); return await raw.Next("ordered", about); }
        using (var raw = await Raw.Open(s.Hub, s.A))
        {
            Check(Util.Bool(await Ask(raw, SkreetStore.NewUid()), "unknown"), "one that never arrived");
            for (int i = 0; i < 3; i++) Check(Util.Has(await raw.Order("chat.send", say, yes, id: id), "command", out _), "the same again is the same");
            await Until(() => s.Hub.Store.Command(id) is { State: CommandState.Done }, "done");
        }
        using (var raw = await Raw.Open(s.Hub, s.A)) Check(Util.Str((await Ask(raw, id)).GetProperty("command"), "state") == "Done", "asked over the next connection");
        using (var other = await Raw.Open(s.Hub, s.B))
        {
            Check(Util.Bool(await Ask(other, id), "unknown"), "another PC doesn't hear of it");
            Check(Util.Str(await other.Order("chat.send", say, bs, id: id), "problem") != null, "nor can it use the id");
        }
        Check(s.Did.Count(d => d == "send once") == 1, "once: " + string.Join(", ", s.Did));
    }

    // The answer gets lost, in every way: the order itself never goes out a second time.
    static void LostAnswers()
    {
        string hub = SkreetStore.NewUid(), me = SkreetStore.NewUid(), chat = SkreetStore.NewUid();
        var sent = new List<JsonElement>();
        JsonElement Say(object m) => JsonSerializer.SerializeToElement(m, JsonSerializerOptions.Web);
        SyncOthers.Line Line() => new((m, _) => { lock (sent) sent.Add(Say(m)); return Task.CompletedTask; }, (_, _, _) => throw new IOException(), true, default);
        var folder = Directory.CreateTempSubdirectory("skreetos-peers-").FullName;
        try
        {
            using var copies = SyncReplica.Open(Path.Combine(folder, "replica.db"), Profile.Personal, SkreetStore.NewUid());
            var o = new SyncOthers { AnswerWait = TimeSpan.FromMilliseconds(600) };
            Task<RemoteOrdered> Order(string text) => o.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text })));
            List<string> Types() { lock (sent) return sent.Select(m => Util.Str(m, "type")).ToList(); }
            string Id() { lock (sent) return Util.Str(sent.Last(m => Util.Str(m, "type") == "order"), "id"); }
            RemoteCommand Is(string id, string state) => new(id, hub, "chat.send", chat, state, null, null, DateTime.UtcNow, null, DateTime.UtcNow.AddHours(1));
            void Connect(SyncOthers.Line l) { o.Begin(copies, l); o.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me); }
            o.Open(hub, "p", null);

            using (new Held(Inside(o, "gate"))) Check(Task.Run(() => o.Paired).Wait(2000) && o.Paired, "whether it's paired is known at once, also while everything is put together");
            Check(Order("early").Result.Problem == SyncOthers.Offline && sent.Count == 0, "offline: nothing is sent, and nothing waits");
            var first = Line();
            Connect(first);
            Check(Types().Count == 0, "nor when it connects");
            // It got there; the answer didn't come.
            var a = Order("first");
            var id = Id();
            o.Ended(first);
            var second = Line();
            Connect(second);
            Check(Types().SequenceEqual(new[] { "order", "order.ask" }) && Util.Str(sent[1], "id") == id && !sent[1].GetRawText().Contains("first"), "only asked for, without its text");
            o.Take(Say(new { type = "ordered", id, command = Is(id, "Done") }), me);
            Check(a.Result.Command?.State == "Done", "and then it's known");
            // It never got there.
            a = Order("second");
            id = Id();
            o.Ended(second);
            var third = Line();
            Connect(third);
            o.Take(Say(new { type = "ordered", id, unknown = true }), me);
            Check(a.Result is { Command: null } r && r.Problem == SyncOthers.NotThere, "it can be sent again");
            // Nobody knows for a while.
            sent.Clear();
            a = Order("SECRETWORDS");
            id = Id();
            o.Ended(third);
            Check(a.Result.Problem == SyncOthers.NoAnswer, "it says that it doesn't know");
            Check(a.Result.Lost == id, "and which one it is on the list");
            Check(o.State().Commands.Single(c => c.Id == id) is { State: "Unknown", Text: null, EndedUtc: null } && !JsonSerializer.Serialize(o.State()).Contains("SECRETWORDS"), "and shows it, without its text");
            var fourth = Line();
            Connect(fourth);
            Check(Types().SequenceEqual(new[] { "order", "order.ask" }), "asked when it's back");
            o.Take(Say(new { type = "orders", list = new[] { Is(id, "Done") } }), me);
            Check(o.State().Commands.Single(c => c.Id == id).State == "Done", "and then it's told once");
            a = Order("fourth");
            id = Id();
            o.Ended(fourth);
            Check(a.Result.Problem == SyncOthers.NoAnswer, "again");
            sent.Clear();
            var fifth = Line();
            Connect(fifth);
            o.Take(Say(new { type = "ordered", id, unknown = true }), me);
            Check(o.State().Commands.Single(c => c.Id == id) is { State: "NotSent", EndedUtc: not null }, "it never got there");
            o.Ended(fifth);
            Connect(Line());
            Check(Types().Count(t => t == "order.ask") == 1 && Types().All(t => t != "order"), "and isn't asked for again, nor sent");
            // The hub had a problem of its own: that's no answer, whether someone still waits for it or not.
            sent.Clear();
            var sixth = Line();
            Connect(sixth);
            a = Order("sixth");
            id = Id();
            o.Take(Say(new { type = "ordered", id, unsure = true, problem = "busy", status = 503 }), me);
            Check(a.Result.Problem == SyncOthers.NoAnswer && Types().Count(t => t == "order.ask") == 1, "it doesn't say that nothing was done, and asks once more");
            o.Take(Say(new { type = "ordered", id, unsure = true, problem = "busy", status = 503 }), me);
            Check(o.State().Commands.Single(c => c.Id == id) is { State: "Unknown", EndedUtc: null } && Types().Count(t => t == "order.ask") == 1, "still not known, and not asked in circles");
            o.Ended(sixth);
            Connect(Line());
            Check(Types().Count(t => t == "order.ask") == 2 && Types().Count(t => t == "order") == 1, "asked again with the next connection, never sent again");
            // Back after so long that the hub may have thrown away what became of it: "never got here" doesn't mean that nothing was done any more.
            var away = new SyncOthers { AnswerWait = TimeSpan.FromMilliseconds(100), HubRemembers = TimeSpan.Zero };
            away.Open(hub, "p", null);
            var cut = Line();
            away.Begin(copies, cut);
            away.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            a = away.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "long ago" })));
            id = Id();
            away.Ended(cut);
            Check(a.Result.Lost == id, "no answer");
            away.Begin(copies, Line());
            away.Take(Say(new { type = "ordered", id, unknown = true }), me);
            var waiting = new SyncOthers { AnswerWait = TimeSpan.FromSeconds(5), HubRemembers = TimeSpan.Zero };
            waiting.Open(hub, "p", null);
            waiting.Begin(copies, Line());
            waiting.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            var still = waiting.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "slept through" })));
            waiting.Take(Say(new { type = "ordered", id = Id(), unknown = true }), me);
            Check(still.Result.Problem.Contains("Look on the hub"), "also to whoever still waits for the answer");
            Check(away.State().Commands.Single() is { State: "Unknown", EndedUtc: not null } longAgo && longAgo.Message.Contains("Look on the hub"), "it isn't said that nothing was done");
            // The hub's list forgets after a day. What was asked for here doesn't, until the app closes.
            var keeps = new SyncOthers { AnswerWait = TimeSpan.FromMilliseconds(600) };
            keeps.Open(hub, "p", null);
            keeps.Begin(copies, Line());
            keeps.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            var ids = new List<string>();
            RemoteCommand Now(int i) => keeps.State().Commands.Single(c => c.Id == ids[i]);
            void List(params RemoteCommand[] all) => keeps.Take(Say(new { type = "orders", list = all }), me);
            for (int i = 0; i < 3; i++)
            {
                var asking = keeps.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "kept " + i })));
                ids.Add(Id());
                keeps.Take(Say(new { type = "ordered", id = ids[i], command = Is(ids[i], "Delivered") }), me);
                Check(asking.Result.Command?.State == "Delivered", "taken");
            }
            var other = SkreetStore.NewUid();
            List(Is(other, "Delivered"));
            Check(Enumerable.Range(0, 3).All(i => Now(i).State == "Delivered") && keeps.State().Commands.Count == 4, "a list from just before it doesn't have it yet: that says nothing");
            List(Is(ids[0], "Refused") with { EndedUtc = DateTime.UtcNow, Message = "why not" }, Is(ids[1], "Done") with { EndedUtc = DateTime.UtcNow }, Is(ids[2], "Delivered"));
            Check(Now(0).State == "Refused" && Now(1).State == "Done" && Now(2).State == "Delivered" && keeps.State().Commands.Count == 3, "how far each one is, once, and not what was asked for before this app started");
            List();
            Check(Now(0) is { State: "Refused", Message: "why not" } && Now(1).State == "Done", "what became of them is still known when the hub forgot it");
            int Asks(string id) { lock (sent) return sent.Count(m => Util.Str(m, "type") == "order.ask" && Util.Str(m, "id") == id); }
            Check(Now(2) is { State: "Unknown", EndedUtc: null } && Asks(ids[2]) == 1 && Asks(ids[0]) + Asks(ids[1]) == 0, "one that ended unheard is asked for, and only that one");
            keeps.Take(Say(new { type = "ordered", id = ids[2], command = Is(ids[2], "Refused") with { EndedUtc = DateTime.UtcNow, Message = "after two days" } }), me);
            Check(Now(2) is { State: "Refused", Message: "after two days" }, "and then it's known");
            List();
            Check(Now(2).State == "Refused" && Asks(ids[2]) == 1, "for good");
            // Taken, and the connection ended before any list had it. The next list would, if it were still on its way.
            var line2 = Line();
            keeps.Begin(copies, line2);
            keeps.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            async Task<string> Took(string state)
            {
                var asking = keeps.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "more" })));
                var id = Id();
                keeps.Take(Say(new { type = "ordered", id, command = Is(id, state) with { EndedUtc = state == "Delivered" ? null : DateTime.UtcNow } }), me);
                await asking;
                return id;
            }
            ids.Add(Took("Delivered").Result);
            keeps.Ended(line2);
            keeps.Begin(copies, line2 = Line());
            keeps.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            Check(Now(3).State == "Delivered", "nothing is said before the hub's list is there");
            List();
            Check(Now(3) is { State: "Unknown", EndedUtc: null } && Asks(ids[3]) == 1, "it ended while this PC was away, so it's asked for");
            keeps.Take(Say(new { type = "ordered", id = ids[3], unknown = true }), me);
            Check(Now(3) is { State: "Unknown", EndedUtc: not null } none && none.Message.Contains("Look on the hub"), "a hub that forgot it doesn't mean that nothing was done");
            // What the hub took is asked for however many others got no answer.
            ids.Add(Took("Delivered").Result);
            List(Is(ids[4], "Delivered"));
            List();
            var quick = new List<Task<RemoteOrdered>>();
            for (int i = 0; i < 25; i++) quick.Add(keeps.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "no answer " + i }))));
            Task.WaitAll(quick.ToArray());
            Check(Now(4) is { State: "Unknown", EndedUtc: null } && keeps.State().Commands.Count(c => c is { State: "Unknown", EndedUtc: null }) == 26, "still asked for, and so are the others");
            keeps.Take(Say(new { type = "ordered", id = ids[4], command = Is(ids[4], "Done") with { EndedUtc = DateTime.UtcNow } }), me);
            Check(Now(4).State == "Done", "and heard");
            // The list says how it ended, and the connection breaks before its own answer.
            var told = keeps.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "told by the list" })));
            var toldId = Id();
            List(Is(toldId, "Refused") with { EndedUtc = DateTime.UtcNow, Message = "by the list" });
            Check(told.Result is { Lost: null, Command: { State: "Refused", Message: "by the list" } } && keeps.State().Commands.Single(c => c.Id == toldId).State == "Refused", "that's the answer");
            // Many more that went well don't push out the one that didn't, nor a task that's filed but has no agent.
            var half = keeps.Order(new OtherOrder(hub, "task.create", Args(new { prompt = "half" })));
            ids.Add(Id());
            keeps.Take(Say(new { type = "ordered", id = ids[5], command = Is(ids[5], "Done") with { Command = "task.create", EndedUtc = DateTime.UtcNow, Message = "ORB-001" + SyncCommand.NoAgent + "no room." } }), me);
            for (int i = 0; i < 400; i++) Took("Done").Wait();
            List();
            Check(half.Result.Command != null && Now(5).State == "Done" && Now(0).State == "Refused" && keeps.State().Commands.Count < 400, "a refused one stays, and the list doesn't grow for ever: " + keeps.State().Commands.Count);
            keeps.Clear();
            Check(keeps.State().Commands.Count == 0, "nothing of it stays after the pairing");
            keeps.Open(hub, "p", null);
            Check(keeps.State().Commands.Count == 0, "nor comes back with the next one");
            // Unsure again and again: asked on over the same connection, until it's known.
            var patient = new SyncOthers { AnswerWait = TimeSpan.FromMilliseconds(100), AskAgain = TimeSpan.FromMilliseconds(40) };
            patient.Open(hub, "p", null);
            patient.Begin(copies, Line());
            Check(patient.State().Computers.Single(c => c.Hub).Control == null, "before the hub said so, nobody knows if this PC may use it");
            patient.Take(Say(new { type = "allowed", on = false }), me);
            Check(patient.State().Computers.Single(c => c.Hub).Control == "off", "and then it does");
            string Control() => patient.State().Computers.Single(c => c.Hub).Control;
            patient.Begin(copies, Line());
            Check(Control() == "off", "a no is still a no with the next connection");
            patient.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            Check(Control() == "on", "until the hub says otherwise");
            var ends = Line();
            patient.Begin(copies, ends);
            Check(Control() == null, "a yes has to be said again");
            patient.Ended(ends);
            Check(Control() == null, "an ordinary break takes nothing back");
            patient.Begin(copies, ends = Line());
            patient.Take(Say(new { type = "allowed", on = false }), me);
            patient.Ended(ends);
            Check(Control() == "off", "what was taken back stays so when the hub can't be reached any more");
            patient.Begin(copies, Line());
            patient.Take(Say(new { type = "allowed", on = true, grant = SkreetStore.NewUid() }), me);
            sent.Clear();
            a = patient.Order(new OtherOrder(hub, "chat.send", Args(new { chat, text = "patient" })));
            id = Id();
            Check(a.Result.Lost == id, "no answer");
            for (int i = 0; i < 3; i++)
            {
                int asks = Types().Count(t => t == "order.ask");
                patient.Take(Say(new { type = "ordered", id, unsure = true, problem = "busy", status = 503 }), me);
                Check(SpinWait.SpinUntil(() => Types().Count(t => t == "order.ask") > asks, 3000), "asked again");
            }
            patient.Take(Say(new { type = "ordered", id, unknown = true }), me);
            Thread.Sleep(100);
            int last = Types().Count(t => t == "order.ask");
            Thread.Sleep(1000);
            Check(Types().Count(t => t == "order.ask") == last && Types().Count(t => t == "order") == 1, "and not any more once it's known");
            patient.Clear();
            // The hub may not speak of this PC, or send nonsense.
            foreach (var bad in new object[] { new { type = "peer", owner = me, online = true }, new { type = "peer", owner = "x" }, new { type = "allowed", on = true, grant = "x" }, new { type = "orders", list = 5 }, new { type = "orders", list = new object[] { null } }, new { type = "peer", owner = hub, live = new { chats = 5 } } })
            {
                bool taken = true;
                try { o.Take(Say(bad), me); } catch (SyncRefusedException) { taken = false; }
                Check(!taken, "taken: " + Say(bad));
            }
            Check(!o.Take(Say(new { type = "something" }), me), "what it doesn't know isn't its own");
            o.Clear();
            Check(!o.Paired && o.State().Commands.Count == 0 && Order("x").Result.Command == null, "unpaired: gone");
        }
        finally { Directory.Delete(folder, true); }
    }

    static async Task HubAway()
    {
        await using var s = await Setup.Start(yes: true);
        int port = s.Hub.Sync.Port;
        // The hub goes down with the order in its hands: it ran, and its answer is lost.
        s.Hub.Sync.Commands.Wait = TimeSpan.FromSeconds(20);
        s.Desk.Hang = _ => true;
        var asked = s.Order("chat.send", new { chat = s.HubChat, text = "halfway" });
        await Until(() => s.Did.Contains("send halfway"), "it's running");
        await s.Hub.Sync.StopAsync();
        await Until(() => s.Of(s.Hub.Device) is { Online: false }, "the hub is gone");
        var no = await s.Order("chat.send", new { chat = s.HubChat, text = "meanwhile" });
        Check(no.Problem == SyncOthers.Offline && !asked.IsCompleted, "nothing can be sent now");
        await s.Hub.Restart(port);
        var r = await asked;
        Check(r.Command != null, "what became of it: " + r.Problem);
        await Task.Delay(300);
        Check(s.Did.Count(d => d == "send halfway") == 1 && !s.Did.Contains("send meanwhile"), "once, and what was refused doesn't come later: " + string.Join(", ", s.Did));
        Check(s.Hub.Store.AllowedOf(s.A.Device) != null, "the yes is still there");
        // The PC is closed before it hears: the list has it.
        await s.A.Sync.Stop();
        s.A.Restart();
        s.A.Sync.Start();
        await Until(() => s.State().Commands.Any(c => c.Id == r.Command.Id), "on the list after a restart");
    }

    // ---------------- keys, files, changes ----------------
    static async Task Keys()
    {
        await using var s = await Setup.Start(yes: true);
        var r = await s.Order("chat.send", new { chat = s.HubChat, text = "use " + Key });
        Check(r is { Command: null, Secret: { } hit } && !hit.Masked.Contains(Key) && s.Did.Count == 0 && s.Hub.Store.RecentCommands(DateTime.MinValue, 10, s.A.Device).Count == 0, "asked first, before it leaves this PC");
        Check((await s.Order("task.create", new { project = s.HubProject, prompt = "p", title = "x " + Key })).Secret != null, "in a title too");
        // The hub looks for itself, also when a PC doesn't.
        using (var raw = await Raw.Open(s.Hub, s.A)) Check(Util.Has(await raw.Order("chat.send", new { chat = s.HubChat, text = "use " + Key }, s.Hub.Store.AllowedOf(s.A.Device)), "secret", out var found) && found.ValueKind == JsonValueKind.Object && !found.GetRawText().Contains(Key), "the hub asks as well");
        s.A.Sync.Start();
        await Until(() => s.Of(s.Hub.Device) is { Online: true, Control: "on" }, "back");
        s.Busy();
        await s.Do(CommandState.Delivered, "chat.send", new { chat = s.HubChat, text = "use " + Key }, anyway: true);
        void Nowhere(string when) => Check(!SyncChatsTests.Bytes(s.Hub.Store).Contains(Key) && !SyncChatsTests.Bytes(s.A.Store).Contains(Key) && !JsonSerializer.Serialize(s.State()).Contains(Key), "in no file and on no list, " + when);
        Nowhere("while it waits");
        s.Desk.EndTurn(s.HubChat);
        await Until(() => s.Did.Contains("send use " + Key), "sent as it was written");
        await Task.Delay(200);
        Nowhere("afterwards");
    }

    static async Task Files()
    {
        await using var s = await Setup.Start(yes: true);
        var note = Path.Combine(s.A.Folder, "my note é.txt");
        File.WriteAllText(note, "from the PC");
        await s.Do(CommandState.Done, "chat.send", new { chat = s.HubChat, text = "look" }, files: new[] { note });
        Check(s.Desk.Look(() => s.Desk.Files.Last().Single()) == "from the PC" && Count(s.Hub.Files) == 0, "with a message, and the waiting copy is gone");
        await s.Do(CommandState.Done, "task.create", new { project = s.HubProject, prompt = "with a file", launch = true }, files: new[] { note });
        Check(s.Desk.Look(() => s.Desk.Files.Last().Single()) == "from the PC", "with a new agent");
        Check((await s.Order("chat.send", new { chat = s.HubChat, text = "x" }, files: new[] { note + "2" })).Problem.Contains("can't be read"), "a file that's gone");
        Check((await s.Order("chat.send", new { chat = SkreetStore.NewUid(), text = "x" }, files: new[] { note })).Problem != null, "a chat that isn't the hub's");
        Check(!s.Did.Contains("send x"), "and then nothing is sent");
        // Taken back between the file and its order.
        using var http = Client(s.A.Vault.Token);
        string Post(string chat) => $"https://127.0.0.1:{s.Hub.Sync.Port}/sync/files?chat={chat}&name=a.txt";
        using (var up = await http.PostAsync(Post(s.HubChat), new ByteArrayContent(new byte[5]))) Check(up.IsSuccessStatusCode && Count(s.Hub.Files) == 1, "it waits there");
        // Another PC can't use it, and it goes when the yes ends while its order is being looked at.
        string mine;
        using (var up = await http.PostAsync(Post(s.HubChat), new ByteArrayContent(new byte[5]))) mine = Util.Str(JsonDocument.Parse(await up.Content.ReadAsStringAsync()).RootElement, "id");
        s.Hub.Sync.Allow(s.B.Device, true);
        Task<RemoteOrdered> Straight(string pc, Func<bool> current) => s.Hub.Sync.Commands.OrderFrom(pc, JsonSerializer.SerializeToElement(new { type = "order", profileId = s.Hub.Sync.ProfileId, id = SkreetStore.NewUid(), target = s.Hub.Device, command = "chat.send",
            grant = s.Hub.Store.AllowedOf(pc), args = new { chat = s.HubChat, text = "stolen" }, files = new[] { mine } }), _ => null, current);
        Check((await Straight(s.B.Device, () => true)).Problem?.Contains("isn't on the hub any more") == true, "a file of another PC");
        Check((await Straight(s.A.Device, () => { s.Hub.Sync.Allow(s.A.Device, false); return true; })).Problem == SyncHubCommands.NotFromPc && Count(s.Hub.Files) == 0 && !s.Did.Contains("send stolen"), "taken back just then: nothing is sent, and the file is gone: " + Count(s.Hub.Files));
        await Until(() => s.Of(s.Hub.Device)?.Control == "off", "A hears it");
        await s.Allow();
        using (var up = await http.PostAsync(Post(s.HubChat), new ByteArrayContent(new byte[5]))) Check(up.IsSuccessStatusCode && Count(s.Hub.Files) == 1, "with a new yes");
        await s.Allow(false);
        Check(Count(s.Hub.Files) == 0, "gone with the yes");
        using (var up = await http.PostAsync(Post(s.HubChat), new ByteArrayContent(new byte[5]))) Check(up.StatusCode == HttpStatusCode.Forbidden, "and no more");
    }

    static async Task Changes()
    {
        await using var s = await Setup.Start(yes: true);
        const string mark = "PENGUINMARK";
        var repo = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(s.Hub.Store.FilePath), "repo")).FullName;
        void Run(params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "core.autocrlf=false" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        Run("init", "-q");
        File.WriteAllText(Path.Combine(repo, "till.cs"), "int a = 1;\n");
        Run("add", ".");
        Run("commit", "-qm", "First");
        var made = Git.CreateWorktree(repo, "HUB-1");
        s.Hub.Store.SetWorktree(s.HubTaskId, made.Path, made.Branch, made.BaseBranch, made.BaseCommit);
        File.WriteAllText(Path.Combine(made.Path, "till.cs"), "int a = 2; // " + mark + "\n");
        var (changes, problem) = await s.Others.TaskChanges(s.HubTask);
        Check(changes is { Files: 1 }, "which files: " + problem);
        var (diff, _) = await s.Others.TaskDiff(s.HubTask, changes.Changes[0].Id);
        Check(diff.Lines.Any(l => l.Text.Contains(mark)), "and what in them");
        Check(!SyncChatsTests.Bytes(s.A.Store).Contains(mark) && !SyncChatsTests.Bytes(s.Hub.Store).Contains(mark), "kept in no database");
        Check((await s.Others.TaskChanges(s.TaskB)).Problem == SyncHubCommands.OnlyPhone && (await s.Others.TaskDiff(s.HubTask, "../x")).Problem != null, "nothing of another PC, nor a path");
        await s.Allow(false);
        Check((await s.Others.TaskChanges(s.HubTask)).Problem == SyncHubCommands.NotFromPc, "not without a yes");
        using var raw = await Raw.Open(s.Hub, s.A);
        foreach (var control in new[] { null, SyncCommands.Own, SkreetStore.NewUid() })
        {
            var id = SkreetStore.NewUid();
            await raw.Send(new { type = "view", profileId = s.Hub.Sync.ProfileId, id, view = "changes", task = s.HubTask, control });
            Check(Util.Str(await raw.Next("view.result", id), "problem") == SyncHubCommands.NotFromPc, "whatever it says");
        }
    }

    static async Task Approvals()
    {
        await using var s = await Setup.Start();
        s.Mine.Ask("ask", s.HubChat, ApprovalRisk.High);
        s.Wb.Ask("theirs", s.ChatB);
        s.Desk.Look(() => s.Desk.Waiting.Add("ask"));
        await Until(() => s.State().Approvals.Count == 2, "both are shown");
        Check(s.State().Approvals.All(a => string.IsNullOrEmpty(a.Detail) && a.Summary == "Run a made-up test"), "what it's about, not all of it");
        await s.Allow();
        await Until(() => s.State().Approvals.Single(a => a.Id == "ask").Detail == "ls" && string.IsNullOrEmpty(s.State().Approvals.Single(a => a.Id == "theirs").Detail), "all of it where it can be answered");
        // Two answers at once: the first counts.
        var both = await Task.WhenAll(s.Order("approval.answer", new { approval = "ask", choice = "allow" }), s.Order("approval.answer", new { approval = "ask", choice = "deny" }));
        await Until(() => s.Hub.Store.OpenCommands().Count == 0, "answered");
        Check(s.Did.Count(d => d.StartsWith("answer")) == 1 && both.Count(r => s.Hub.Store.Command(r.Command.Id).State == CommandState.Done) == 1, "one of them");
        Check((await s.Order("approval.answer", new { approval = "theirs", choice = "allow" }, target: s.B.Device)).Problem == SyncHubCommands.OnlyPhone, "never another PC's");
    }

    // ---------------- other versions ----------------
    static async Task OtherVersions()
    {
        await using var s = await Setup.Start(yes: true);
        // B is a version older: it goes on as before, and A says what to update.
        await s.B.Sync.CopyChatText(true, others: true);
        await s.B.Sync.Stop();
        s.B.Restart("1.3");
        s.B.Sync.Start();
        await Until(() => s.B.Sync.Status is { State: SyncState.Connected, UpToDate: true }, "an older PC syncs");
        await Until(() => s.Of(s.B.Device) is { Online: true, Notice: not null } b && b.Notice.Contains("Update it there"), "and A says so");
        Check(!s.B.Sync.HubShowsOthers && s.B.Sync.Others.State().Computers.First(c => c.Hub).Control == "update", "B itself knows none of this");
        // The hub is a version older.
        await s.Hub.Restart(s.Hub.Sync.Port, "1.3");
        await Until(() => s.A.Sync.Status is { State: SyncState.Connected, UpToDate: true } && !s.A.Sync.HubShowsOthers, "an older hub");
        s.Hub.Store.CreateTask(1, "After");
        await Until(() => s.State().Tasks.Any(t => t.Title == "After"), "records go on");
        Check(s.Of(s.Hub.Device) is { Control: "update", Notice: not null } && (await s.Order("chat.send", new { chat = s.HubChat, text = "x" })).Problem == SyncOthers.OldHub && (await s.Others.Messages(s.HubChat)).Problem == SyncOthers.OldHub, "and it says to update the hub");
        await s.Hub.Restart(s.Hub.Sync.Port);
        await Until(() => s.Of(s.Hub.Device) is { Online: true, Control: "on" }, "updated: it works by itself");
        // An older PC that sends what only a newer one may.
        using var raw = await Raw.Open(s.Hub, s.A, "1.3");
        await raw.Send(new { type = "order", profileId = s.Hub.Sync.ProfileId, id = SkreetStore.NewUid(), target = s.Hub.Device, command = "chat.send", grant = s.Hub.Store.AllowedOf(s.A.Device), args = new { chat = s.HubChat, text = "x" } });
        await Task.Delay(300);
        Check(s.Did.Count == 0 && s.Hub.Store.OpenCommands().Count == 0 && s.Hub.Store.RecentCommands(DateTime.MinValue, 100, s.A.Device).Count == 0, "isn't heard");
    }

    // ---------------- Personal and Work ----------------
    static async Task BothProfiles()
    {
        await using var p = await Setup.Start(Profile.Personal, yes: true, mark: " PERSONALMARK");
        await using var w = await Setup.Start(Profile.Work, yes: true, mark: " WORKMARK");
        foreach (var s in new[] { p, w }) await s.B.Sync.CopyChatText(true, others: true);
        await Until(() => p.Others.Messages(p.ChatB).Result.Messages != null && w.Others.Messages(w.ChatB).Result.Messages != null, "each its own");
        Check(!JsonSerializer.Serialize(p.State()).Contains("WORKMARK") && !JsonSerializer.Serialize(w.State()).Contains("PERSONALMARK"), "neither shows the other");
        Check((await p.Order("chat.send", new { chat = p.HubChat, text = "x" }, target: w.Hub.Device)).Command == null && (await p.Others.Messages(w.HubChat)).Messages == null, "nor can it name anything there");
        var crossed = await p.Order("chat.send", new { chat = w.HubChat, text = "x" });
        await Until(() => p.Hub.Store.OpenCommands().Count == 0, "over");
        Check(crossed.Command == null || p.Hub.Store.Command(crossed.Command.Id).State == CommandState.Refused, "a Work chat at the Personal hub");
        Check(p.Did.Count == 0 && w.Did.Count == 0, "nothing ran");
        foreach (var (s, other) in new[] { (p, "WORKMARK"), (w, "PERSONALMARK") })
            foreach (var store in new[] { s.Hub.Store, s.A.Store, s.B.Store }) Check(!SyncChatsTests.Bytes(store).Contains(other), "nothing crossed in any file");
    }

    // ---------------- a lot at once ----------------
    static async Task ALot()
    {
        await using var s = await Setup.Start(yes: true);
        // Written straight into the tables: a PC only has so many task numbers at a time.
        foreach (var (store, name) in new[] { (s.Hub.Store, "Many "), (s.B.Store, "Lots ") })
            store.Db.InTransaction(() =>
            {
                for (int i = 0; i < 6000; i++)
                    store.Db.Exec("INSERT INTO tasks(project_id, key, title, prompt, status, order_key, created_at, updated_at) VALUES(1,?,?,'Some words','Backlog','m',?,?)", "OLD-" + i, name + i, DateTime.UtcNow, DateTime.UtcNow);
                return 0;
            });
        long longest = 0;
        var took = Stopwatch.StartNew();
        while (true)
        {
            var one = Stopwatch.StartNew();
            var v = s.State();
            longest = Math.Max(longest, one.ElapsedMilliseconds);
            if (v.Tasks.Count(t => t.Title.StartsWith("Many")) == 6000 && v.Tasks.Count(t => t.Title.StartsWith("Lots")) == 6000) break;
            Check(took.Elapsed < TimeSpan.FromMinutes(4), "it takes too long");
            await Task.Delay(50);
        }
        var asked = Stopwatch.StartNew();
        await s.Do(CommandState.Done, "chat.send", new { chat = s.HubChat, text = "still quick" });
        long order = asked.ElapsedMilliseconds;
        s.B.Store.Rename(s.B.Store.IdOfUid("tasks", s.TaskB).Value, "One change", null);
        asked.Restart();
        await Until(() => s.State().Tasks.Any(t => t.Title == "One change"), "one change");
        Console.WriteLine($"  6,000 tasks on the hub and 6,000 on another PC: here after {took.Elapsed.TotalSeconds:0.0} s, at most {longest} ms to put together, one change after {asked.ElapsedMilliseconds} ms, an order in {order} ms.");
        Check(order < 5000 && asked.ElapsedMilliseconds < 5000 && longest < 5000, "it stays quick");
    }

    // ---------------- the phone's page ----------------
    static async Task Page(Func<IRemoteHost> host)
    {
        await using var s = await Setup.Start();
        var view = new SyncView(s.Hub.Sync, s.Hub.Store);
        var auth = new RemoteAuth();
        var server = new RemoteServer(host(), auth, Path.Combine(s.A.Folder, "uploads"), "personal") { Others = view };
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var site = "http://127.0.0.1:" + server.Port;
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false }) { BaseAddress = new Uri(site) };
            async Task<int> Allow(string pc, object body, string origin = null)
            {
                using var r = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/computers/{pc}/allow") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
                r.Headers.Add("Origin", origin ?? site);
                using var a = await http.SendAsync(r);
                return (int)a.StatusCode;
            }
            Check(await Allow(s.A.Device, new { on = true }) == 401, "only a paired phone");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", s.A.Vault.Token);
            Check(await Allow(s.A.Device, new { on = true }) == 401, "a PC's own token doesn't count there");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Pair(auth.NewCode(), "Phone"));
            Check(await Allow(s.A.Device, new { on = true }, "http://evil.example") == 403 && await Allow(s.A.Device, new { }) == 400 && await Allow(s.A.Device, new { on = "true" }) == 400 && await Allow(SkreetStore.NewUid(), new { on = true }) == 404 && await Allow("x", new { on = true }) == 404, "nothing by halves");
            Check(s.Hub.Store.AllowedOf(s.A.Device) == null && view.State().Computers.Single(c => c.Uid == s.A.Device).Allowed == false, "still off, and the page says so");
            Check(await Allow(s.A.Device, new { on = true }) == 200 && view.State().Computers.Single(c => c.Uid == s.A.Device).Allowed == true && view.State().Computers.Single(c => c.Uid == s.B.Device).Allowed == false, "that one PC");
            await Until(() => s.Of(s.Hub.Device)?.Control == "on", "and it hears it");
            Check(await Allow(s.A.Device, new { on = false }) == 200 && s.Hub.Store.AllowedOf(s.A.Device) == null, "taken back");
            await Until(() => s.Of(s.Hub.Device)?.Control == "off", "and it hears that");
        }
        finally { await server.StopAsync(); }
    }
}
