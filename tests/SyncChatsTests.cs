using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkreetOs;
using Hub = SyncPairingTests.Hub;
using Pc = SyncPairingTests.Pc;

// Chat text and live state from a PC to its hub, and what the phone gets of them (src/Sync/SyncChats.cs and SyncView.cs, /api/v2 in
// RemoteServer; docs/SYNC.md 7.4, 7.5, 7.8 and 12: R6, R10, C8, P1, S2, S3, S6, W4). Real TLS and WebSockets on this computer, with a
// pretend window. Made-up chats only. Also compiled into the Linux checks.
static class SyncChatsTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync chats: " + message);
    }
    static Task Until(Func<bool> done, string what) => SyncPairingTests.Until(done, what);
    static Guid G(string id) => SyncId.FromDatabase(id);

    // host: makes a phone web app host, for the page's side (null = skip that part).
    public static async Task Run(string temp, Func<IRemoteHost> host = null)
    {
        SyncPairingTests.UseFolder(Directory.CreateDirectory(Path.Combine(temp, "sync chats")).FullName);
        await OnlyAfterYes();
        await OffWhileAway();
        await LeavingForgets();
        await NoneMissingOrTwice();
        await WhileAway();
        await OnlyTheNewest();
        await OldOnesGo();
        await TwoPanes();
        await UnreadableHistory();
        await NoToolOutput();
        await TroubleWaitsLonger();
        await ProgressIsNoTrouble();
        await ReplacedWhileAway();
        await NoWhileWaiting();
        TextInTheFile();
        OnlyWhatsNew();
        ALotAtOnce();
        await NothingPrivate();
        await ApprovalFirst();
        await BothProfiles();
        await OtherVersions();
        await WhatAHubRefuses();
        await View();
        if (host != null) await Phone(host);
    }

    // ---------------- the pretend window ----------------
    internal sealed class Window : ILocalChats
    {
        readonly object gate = new();
        public readonly List<LocalChat> Open = new();
        public readonly List<LocalApproval> Approvals = new();
        public readonly Dictionary<string, List<ChatMessage>> Histories = new();   // by session id
        public int Reads;

        public Task<T> Look<T>(Func<LocalNow, T> look) { lock (gate) return Task.FromResult(look(new LocalNow(Open.ToList(), Approvals.ToList(), false, true))); }
        public IReadOnlyList<ChatMessage> Transcript(string provider, string sessionId) { lock (gate) { Reads++; return Histories.GetValueOrDefault(sessionId)?.ToList(); } }
        public void Do(Action change) { lock (gate) change(); }

        // A new chat in the database and open in the window.
        public string Add(SkreetStore store, string title, params string[] texts)
        {
            var uid = SkreetStore.NewUid();
            var chat = new ChatSession { Tool = "claude", SessionId = "session-" + uid };
            foreach (var t in texts) chat.Messages.Add(Say(t, chat.Messages.Count));
            store.SaveChat(new ChatRow(uid, "claude") { Title = title, SessionId = chat.SessionId });
            Do(() => Open.Add(new LocalChat(uid, chat, "Idle", null, false, null, 0)));
            return uid;
        }
        public void Set(string uid, Func<LocalChat, LocalChat> change) => Do(() => { int i = Open.FindIndex(c => c.Uid == uid); Open[i] = change(Open[i]); });
        public void Write(string uid, string text) => Do(() => { var m = Open.First(c => c.Uid == uid).Chat.Messages; m.Add(Say(text, m.Count)); });
        public void Close(SkreetStore store, string uid)
        {
            Do(() => { var c = Open.First(c => c.Uid == uid); Histories[c.Chat.SessionId] = c.Chat.Messages.ToList(); Open.Remove(c); });
            store.CloseChat(uid);
        }
        public string[] Texts(string uid) { lock (gate) return Open.First(c => c.Uid == uid).Chat.Messages.Select(m => m.Text).TakeLast(SyncReplica.KeepMessages).ToArray(); }
        public void Ask(string id, string chat, ApprovalRisk risk = ApprovalRisk.Low) => Do(() => Approvals.Add(new LocalApproval(
            new ApprovalRequest(id, "t", "s", "Bash", "Run a made-up test", "ls", null, Array.Empty<string>(), risk, null, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5)), chat, true)));
    }

    static ChatMessage Say(string text, int n, params string[] tools) =>
        new() { Role = n % 2 == 0 ? "user" : "assistant", Speaker = n % 2 == 0 ? null : "Claude", Text = text, Ts = DateTime.UtcNow, Tools = tools.Select(t => new ToolCall { Name = "Bash", Input = t }).ToList() };

    static Pc NewPc(Profile kind, Window window)
    {
        var pc = new Pc(kind) { Local = window };
        pc.Restart();
        return pc;
    }

    // What the hub has of a chat: null when nothing.
    static string[] On(Hub hub, Pc pc, string chat) => hub.Sync.Copies.Text(G(pc.Device), G(chat), 1000) is { } t ? t.Messages.Select(m => m.Text).ToArray() : null;
    static bool Whole(Hub hub, Pc pc, Window w, string chat) => On(hub, pc, chat) is string[] there && there.SequenceEqual(w.Texts(chat));
    static SyncHub.Seen Now(Hub hub, Pc pc) => hub.Sync.Now().Single(p => p.Row.DeviceId == pc.Device);

    // Every byte the hub keeps, also in files that are open.
    internal static string Bytes(SkreetStore store)
    {
        var all = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(store.FilePath), "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("-shm")))
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[f.Length];
            f.ReadExactly(bytes);
            all.Append(Encoding.Latin1.GetString(bytes));
        }
        return all.ToString();
    }

    // ---------------- the person's yes ----------------
    static async Task OnlyAfterYes()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "A plan", "ZEBRAMARK one", "ZEBRAMARK two");
        await pc.Join(hub);
        w.Set(chat, c => c with { Tone = "Working", Working = true, Activity = "Reading files", TurnId = Guid.NewGuid() });
        await Until(() => Now(hub, pc).Live?.Chats.Any(c => c.ChatUid == G(chat) && c.Activity == "Reading files") == true, "live state without the yes");
        await Task.Delay(200);
        void Nothing(string when) => Check(pc.Store.ChatText() == ChatTextAnswer.No && hub.Sync.Copies.Texts(G(pc.Device)).Count == 0 && !Now(hub, pc).Text && !Bytes(hub.Store).Contains("ZEBRAMARK"), "no messages before the yes, " + when);
        Nothing("just paired");
        // Paired by the version before this one: the same after a start, however often.
        await pc.Sync.Stop();
        pc.Restart();
        pc.Sync.Start();
        await Until(() => Now(hub, pc).Live != null, "connected again");
        await Task.Delay(150);
        Nothing("after a restart");
        Check(!Bytes(hub.Store).Contains("Reading files"), "live state is in no file");

        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat) && Now(hub, pc).Text, "copied after the yes");
        var m = hub.Sync.Copies.Text(G(pc.Device), G(chat), 10).Value.Messages;
        Check(m[0].Role == "user" && m[1] is { Role: "agent", Speaker: "Claude" } && m[1].Time != null, "who said it, and when");
        await pc.Sync.Stop();
        pc.Restart();
        w.Write(chat, "written while it was closed");
        pc.Sync.Start();
        await Until(() => Whole(hub, pc, w, chat), "the yes counts after a restart too");
        await hub.Restart(hub.Sync.Port);
        w.Write(chat, "after the hub's restart");
        await Until(() => Whole(hub, pc, w, chat), "and after the hub's");

        await pc.Sync.CopyChatText(false);
        await Until(() => pc.Store.ChatText() == ChatTextAnswer.No, "turned off");
        w.Write(chat, "GIRAFFEMARK");
        await Task.Delay(200);
        var bytes = Bytes(hub.Store);
        Check(hub.Sync.Copies.Texts(G(pc.Device)).Count == 0 && !bytes.Contains("ZEBRAMARK") && !bytes.Contains("GIRAFFEMARK") && !Now(hub, pc).Text, "the hub's messages are gone, also from its files, and no more come");
        Check(hub.Sync.Copies.Records(G(pc.Device)).Any(r => r.Uid == G(chat)) && Now(hub, pc).Live != null, "titles and live state stay");
        Check(pc.Store.Db.Query("SELECT 1 FROM chats WHERE sent_load IS NOT NULL OR sent_at IS NOT NULL").Count == 0, "no marks are left of what was sent");
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "and on again: all of it");
    }

    static async Task OffWhileAway()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "one");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "copied");
        await pc.Sync.Stop();
        await pc.Sync.CopyChatText(false);
        Check(pc.Store.ChatText() == ChatTextAnswer.Deleting && On(hub, pc, chat) != null, "the hub doesn't know yet, and the PC says so");
        pc.Restart();
        w.Write(chat, "two");
        pc.Sync.Start();
        await Until(() => pc.Store.ChatText() == ChatTextAnswer.No, "told when it's back");
        Check(On(hub, pc, chat) == null, "deleted then");
        // Off and on again before the hub heard of it.
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "on again");
        await pc.Sync.Stop();
        await pc.Sync.CopyChatText(false);
        await pc.Sync.CopyChatText(true);
        w.Write(chat, "three");
        pc.Sync.Start();
        await Until(() => Whole(hub, pc, w, chat), "the last answer counts");
        // Over and over while messages are on their way.
        for (int i = 0; i < 12; i++) { w.Write(chat, "more " + i); await pc.Sync.CopyChatText(i % 2 == 1); await Task.Delay(i * 3); }
        await Until(() => Whole(hub, pc, w, chat), "on in the end");
        await pc.Sync.CopyChatText(false);
        await Until(() => pc.Store.ChatText() == ChatTextAnswer.No && On(hub, pc, chat) == null, "off in the end");
    }

    // Unpair, Replace hub and the hub's own Remove delete the messages; another hub, or the same one later, has to be allowed anew.
    static async Task LeavingForgets()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        await using var next = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "ZEBRAMARK");
        async Task Yes(Hub at, string what) { await pc.Sync.CopyChatText(true); await Until(() => On(at, pc, chat) != null, what); }
        bool Clean(Hub at) => at.Sync.Copies.Texts(G(pc.Device)).Count == 0 && !Bytes(at.Store).Contains("ZEBRAMARK");
        await pc.Join(hub);
        await Yes(hub, "copied");
        Check(await pc.Sync.Unpair() && Clean(hub) && pc.Store.ChatText() == ChatTextAnswer.No, "Unpair deletes them and forgets the yes");
        try { await pc.Sync.CopyChatText(true); Check(false, "a yes without a hub"); } catch (SyncRefusedException) { }
        await pc.Join(hub);
        await Task.Delay(150);
        Check(Clean(hub) && pc.Store.ChatText() == ChatTextAnswer.No, "paired again: asked again");
        await Yes(hub, "copied again");
        await pc.Sync.Pair(next.Link(), replace: true);
        Check(Clean(hub) && pc.Store.ChatText() == ChatTextAnswer.No, "Replace hub deletes them on the old one and forgets the yes");
        await pc.Sync.Confirm();
        await Until(() => Now(next, pc).Live != null, "with the new hub");
        await Task.Delay(150);
        Check(Clean(next), "the new hub gets none before a new yes");
        await Yes(next, "copied to the new one");
        Check(next.Sync.Remove(pc.Device) && Clean(next), "--remove-pc deletes them");
    }

    // ---------------- all of it, once, in order ----------------
    // R6: written, reloaded and compacted while the line keeps breaking.
    static async Task NoneMissingOrTwice()
    {
        var r = new Random(36);
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chats = Enumerable.Range(0, 3).Select(i => w.Add(pc.Store, "Chat " + i, "start " + i)).ToArray();
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        int n = 0, breaks = 0;
        for (int step = 0; step < 150; step++)
        {
            var chat = chats[r.Next(3)];
            switch (r.Next(12))
            {
                case < 7: for (int i = r.Next(1, 40); i > 0; i--) w.Write(chat, "message " + ++n + new string('x', r.Next(2000))); break;
                case 7:   // reloaded: another list, with slightly different messages
                    w.Set(chat, c => { var again = new ChatSession { Tool = "claude", SessionId = c.Chat.SessionId }; foreach (var m in c.Chat.Messages) again.Messages.Add(Say(m.Text + "'", again.Messages.Count)); return c with { Chat = again }; });
                    break;
                case 8:   // compacted
                    w.Set(chat, c => { var again = new ChatSession { Tool = "claude", SessionId = "session-" + ++n }; again.Messages.Add(Say("summary " + n, 1)); return c with { Chat = again }; });
                    break;
                case 9:   // the last one grows
                    w.Do(() => { var m = w.Open.First(c => c.Uid == chat).Chat.Messages; m[^1].Text += " and more"; m[^1].Tools.Add(new ToolCall { Name = "Bash", Input = "ls" }); });
                    break;
                case 10: w.Set(chat, c => c with { Working = !c.Working }); break;
                case 11: breaks++; if (r.Next(2) == 0) await hub.Restart(hub.Sync.Port); else { await pc.Sync.Stop(); if (r.Next(2) == 0) pc.Restart(); pc.Sync.Start(); } break;
            }
            if (r.Next(3) == 0) await Task.Delay(r.Next(30));
        }
        foreach (var chat in chats) await Until(() => Whole(hub, pc, w, chat), "all of a chat after everything");
        await Task.Delay(100);
        foreach (var chat in chats) Check(Whole(hub, pc, w, chat), "and it stays that way");
        var tools = chats.SelectMany(c => hub.Sync.Copies.Text(G(pc.Device), G(c), 1000).Value.Messages).SelectMany(m => m.Tools).ToList();
        Check(tools.All(t => t == "Bash: ls"), "tool calls as one line");
        Console.WriteLine($"  {n} messages with {breaks} broken connections, reloads and compactions: all there, none twice.");
    }

    // R10: written with the hub away, the pane closed, SkreetOs started again.
    static async Task WhileAway()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "one", "two");
        var same = w.Add(pc.Store, "Nothing new", "a", "b");
        var gone = w.Add(pc.Store, "Its history is gone", "kept");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => new[] { chat, same, gone }.All(c => Whole(hub, pc, w, c)) && pc.Store.Db.Query("SELECT 1 FROM chats WHERE sent_at IS NOT NULL").Count == 3, "copied");
        await pc.Sync.Stop();
        for (int i = 0; i < 700; i++) w.Write(chat, "away " + i);
        pc.Store.SaveChat(new ChatRow(chat, "claude"), used: true);
        pc.Store.SaveChat(new ChatRow(gone, "claude"), used: true);
        var all = w.Texts(chat);
        foreach (var c in new[] { chat, same, gone }) w.Close(pc.Store, c);
        w.Histories.Remove("session-" + gone);
        var version = hub.Sync.Copies.TextVersions(G(pc.Device))[G(same)];
        w.Reads = 0;
        pc.Restart();
        pc.Sync.Start();
        await Until(() => On(hub, pc, chat)?.SequenceEqual(all) == true, "what was written with the hub away");
        await Task.Delay(200);
        Check(hub.Sync.Copies.TextVersions(G(pc.Device))[G(same)] == version && On(hub, pc, gone).Single() == "kept", "a chat without news isn't sent again, and one whose history is gone stays as it was");
        Check(w.Reads == 2, "each history is read once: " + w.Reads);
    }

    static async Task OnlyTheNewest()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Long", Enumerable.Range(0, 1200).Select(i => "m" + i).ToArray());
        var old = w.Add(pc.Store, "Old", "OLDMARK");
        pc.Store.Db.Exec("UPDATE chats SET active_at=? WHERE uid=?", DateTime.UtcNow.AddDays(-31), old);
        var unknown = SkreetStore.NewUid();   // a session of the CLI that was never held in SkreetOs
        w.Do(() => w.Open.Add(new LocalChat(unknown, new ChatSession { Tool = "claude", Messages = { Say("STRANGEMARK", 0) } }, "Idle", null, false, null, 0)));
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "the newest 500");
        var t = hub.Sync.Copies.Text(G(pc.Device), G(chat), 1000).Value;
        Check(t is { First: 700, Earlier: false, Messages.Count: 500 }, "numbers 700 to 1199: " + t.First);
        w.Write(chat, "one more");
        await Until(() => On(hub, pc, chat)[^1] == "one more", "and the next");
        Check(On(hub, pc, chat).Length == 500 && hub.Sync.Copies.Texts(G(pc.Device)).Single().Next == 1201, "still 500, and its number isn't 500");
        var page = hub.Sync.Copies.Text(G(pc.Device), G(chat), 60, 801).Value;
        Check(page is { First: 741, Earlier: true, Messages.Count: 60 } && page.Messages[^1].Text == "m800", "in pages, going back");
        var bytes = Bytes(hub.Store);
        Check(!bytes.Contains("OLDMARK") && !bytes.Contains("STRANGEMARK"), "nothing of a chat unused for 30 days, or not held in SkreetOs");
    }

    static async Task OldOnesGo()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "ZEBRAMARK");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "copied");
        await pc.Sync.Stop();
        await Until(() => !hub.Sync.IsConnected(pc.Device), "gone");
        hub.Now = hub.Now.AddDays(29);
        hub.Sync.Prune();
        Check(On(hub, pc, chat) != null, "kept for 29 days");
        hub.Now = hub.Now.AddDays(2);
        hub.Sync.Prune();
        Check(On(hub, pc, chat) == null && !Bytes(hub.Store).Contains("ZEBRAMARK") && hub.Sync.Copies.Records(G(pc.Device)).Count > 0, "gone after 30, without the PC's help, and the records stay");
    }

    // ---------------- found by the review ----------------
    // The same chat in two panes: it isn't sent over and over, and the pane that's working counts.
    static async Task TwoPanes()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "one", "two");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "copied");
        var second = new ChatSession { Tool = "claude", SessionId = "session-" + chat };
        foreach (var t in new[] { "one", "two", "three" }) second.Messages.Add(Say(t, second.Messages.Count));
        w.Do(() => w.Open.Insert(0, new LocalChat(chat, second, "Idle", null, false, null, 0)));
        string Version() => hub.Sync.Copies.TextVersions(G(pc.Device))[G(chat)];
        await Until(() => On(hub, pc, chat).Length == 3, "the one with the newest message");
        await Task.Delay(100);
        var before = Version();
        await Task.Delay(400);
        Check(Version() == before && On(hub, pc, chat).Length == 3, "two panes don't take turns");
        w.Do(() => { w.Open[0] = w.Open[0] with { Working = true }; second.Messages.Add(Say("four", 3)); });
        await Until(() => On(hub, pc, chat)[^1] == "four", "the one that's working");
        w.Do(() => w.Open[0] = w.Open[0] with { Working = false });
        await Task.Delay(200);
        before = Version();
        await Task.Delay(300);
        Check(Version() == before && On(hub, pc, chat).Length == 4, "and it stays that one");
        w.Do(() => second.Messages.Add(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "It stopped" }));   // an error, without a time
        await Until(() => On(hub, pc, chat).Length == 5, "also when its turn ended with an error");
        // The other one worked while the hub was away, and is done when it's back.
        await pc.Sync.Stop();
        w.Do(() => w.Open[1].Chat.Messages.Add(Say("five", 4)));
        pc.Sync.Start();
        await Until(() => On(hub, pc, chat)[^1] == "five", "also when nobody saw it work");
    }

    // A pane that can't read its chat says so in the chat. That doesn't replace what the hub has.
    static async Task UnreadableHistory()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "one", "two");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "copied");
        var note = new ChatMessage { Role = "assistant", Speaker = "SkreetOs", IsNote = true, Text = "Could not read this chat: PATHMARK", Ts = DateTime.UtcNow };
        w.Set(chat, c => c with { Chat = new ChatSession { Tool = "claude", SessionId = c.Chat.SessionId, Messages = { note } } });
        await Task.Delay(300);
        Check(On(hub, pc, chat).Length == 2 && !Bytes(hub.Store).Contains("PATHMARK"), "the hub keeps the messages");
    }

    // Codex's own events: a live chat shows what a command printed. The hub gets the command only, and gets it once.
    static async Task NoToolOutput()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "List the files");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "copied");
        var line = JsonDocument.Parse("{\"type\":\"item.completed\",\"item\":{\"id\":\"1\",\"type\":\"command_execution\",\"command\":\"cat notes.txt\",\"aggregated_output\":\"OUTPUTMARK\",\"exit_code\":0}}").RootElement;
        w.Do(() =>
        {
            var c = w.Open[0].Chat;
            ChatRunner.HandleCodex(line, c, c.Messages.Add, new ChatRunner.TurnActivity((_, _) => { }));
            Check(c.Messages[^1].Text == "OUTPUTMARK", "the PC shows it");
        });
        await Until(() => On(hub, pc, chat).Length == 2, "the command");
        await Task.Delay(150);
        var version = hub.Sync.Copies.TextVersions(G(pc.Device))[G(chat)];
        await Task.Delay(200);
        var last = hub.Sync.Copies.Text(G(pc.Device), G(chat), 10).Value.Messages[^1];
        Check(last.Tools.Single() == "shell (exit 0): cat notes.txt" && string.IsNullOrEmpty(last.Text) && !Bytes(hub.Store).Contains("OUTPUTMARK"), "without what it printed");
        Check(hub.Sync.Copies.TextVersions(G(pc.Device))[G(chat)] == version, "and it isn't sent again and again");

        // The CLIs' own histories, where a result can be in a message from "you". This is what a closed chat is read from.
        var folder = Path.Combine(Path.GetDirectoryName(pc.Store.FilePath), "histories");
        var results = new[] { "<task-notification><result>OUTPUTMARK</result></task-notification>", "<bash-stdout>OUTPUTMARK</bash-stdout><bash-stderr></bash-stderr>", "<bash-stderr>OUTPUTMARK</bash-stderr>",
            "<user_shell_command><result>OUTPUTMARK</result></user_shell_command>", "<subagent_notification>{\"x\":\"OUTPUTMARK\"}</subagent_notification>" };
        foreach (var tool in new[] { "claude", "codex" })
        {
            var id = Guid.NewGuid().ToString();
            var file = tool == "claude" ? Path.Combine(folder, tool, "made-up", id + ".jsonl") : Path.Combine(folder, tool, "2026", "12", "21", "rollout-2026-12-21T10-00-00-" + id + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            object User(string text) => tool == "claude"
                ? new { type = "user", sessionId = id, timestamp = "2026-12-21T10:00:00Z", cwd = folder, message = new { role = "user", content = text } }
                : new { type = "response_item", timestamp = "2026-12-21T10:00:00Z", payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text } } } };
            var lines = results.Append("A real question").Select(User).ToList();
            if (tool == "codex") lines.Insert(0, new { type = "session_meta", timestamp = "2026-12-21T10:00:00Z", payload = new { id, cwd = folder } });
            File.WriteAllLines(file, lines.Select(l => JsonSerializer.Serialize(l)));
            var source = Scanner.ById(tool);
            var session = source.List(Path.Combine(folder, tool)).Single();
            var read = source.Get(Path.Combine(folder, tool), session);
            Check(read.Count(m => m.Text.Contains("OUTPUTMARK")) == results.Length && !session.Title.Contains("OUTPUTMARK"), tool + ": the PC shows them, but not as the title: " + read.Count);
            var closed = SkreetStore.NewUid();
            pc.Store.SaveChat(new ChatRow(closed, tool) { SessionId = id }, used: true);
            w.Do(() => w.Histories[id] = read.ToList());
            await Until(() => On(hub, pc, closed)?.Length == read.Count, tool + ": a closed chat");
            Check(On(hub, pc, closed)[^1] == "A real question" && On(hub, pc, closed)[0] == ChatMessage.ResultStays, "with your own words");
        }
        w.Do(() => w.Open[0].Chat.Messages.Add(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Codex stopped (exit code 1).\nERROR OUTPUTMARK", CopyAs = "Codex stopped (exit code 1)." }));
        await Until(() => On(hub, pc, chat)[^1] == "Codex stopped (exit code 1).", "that it stopped, without its log");
        Check(!Bytes(hub.Store).Contains("OUTPUTMARK"), "nothing a tool returned is on the hub");
    }

    // Records that go well don't make trouble with the messages look like a new start.
    static async Task TroubleWaitsLonger()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "one");
        await pc.Join(hub);
        await Until(() => pc.Sync.Status.UpToDate, "up to date");
        using (var db = new SqliteDb(SyncReplica.FileFor(hub.Store))) db.Exec("CREATE TRIGGER full BEFORE INSERT ON messages BEGIN SELECT RAISE(FAIL, 'made up'); END");
        lock (pc.Waits) pc.Waits.Clear();
        await pc.Sync.CopyChatText(true);
        bool Longer() { lock (pc.Waits) return pc.Waits.Contains(16); }
        await Until(Longer, "it waits longer each time");
        using (var db = new SqliteDb(SyncReplica.FileFor(hub.Store))) db.Exec("DROP TRIGGER full");
        await Until(() => Whole(hub, pc, w, chat), "and goes on once the hub can save again");
        await Task.Delay(100);
        lock (pc.Waits) pc.Waits.Clear();
        await hub.Restart(hub.Sync.Port);
        await Until(() => { lock (pc.Waits) return pc.Waits.Count > 0; }, "the next break");
        lock (pc.Waits) Check(pc.Waits[0] == 1, "starts from one second again: " + pc.Waits[0]);
    }

    // A first copy over a line that keeps breaking: each chat that arrived counts as going well.
    static async Task ProgressIsNoTrouble()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        for (int i = 0; i < 25; i++) w.Add(pc.Store, "Chat " + i, Enumerable.Range(0, 300).Select(n => n + new string('z', 1500)).ToArray());
        await pc.Join(hub);
        await Until(() => pc.Sync.Status.UpToDate, "up to date");
        lock (pc.Waits) pc.Waits.Clear();
        await pc.Sync.CopyChatText(true);
        int There() => hub.Sync.Copies.Texts(G(pc.Device)).Count;
        for (int i = 0; i < 4; i++)
        {
            int had = There();
            await Until(() => There() >= had + 2, "some more");
            Check(There() < 25, "still copying");
            await hub.Restart(hub.Sync.Port);
        }
        await Until(() => There() == 25, "all of them");
        lock (pc.Waits) Check(pc.Waits.Count(s => s == 1) >= 3, "each break after progress starts from one second: " + string.Join(' ', pc.Waits));
    }

    static async Task ReplacedWhileAway()
    {
        var w = new Window();
        var old = await Hub.Start(Profile.Personal);
        await using var next = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        await pc.Join(old);
        await old.DisposeAsync();
        Check(!(await pc.Sync.Pair(next.Link(), replace: true)).OldHubTold, "Replace hub says that the old one couldn't be told");
        await pc.Sync.Confirm();
        await Until(() => pc.Sync.Status.UpToDate, "with the new one");
        await using var third = await Hub.Start(Profile.Personal);
        next.Sync.Remove(pc.Device);
        Check((await pc.Sync.Pair(third.Link(), replace: true)).OldHubTold, "nothing is left to say when it was removed there first");
    }

    // A no while a message waits for its turn: it doesn't go out any more.
    static async Task NoWhileWaiting()
    {
        using var stream = new MemoryStream();
        using var ws = new SyncSocket(System.Net.WebSockets.WebSocket.CreateFromStream(stream, new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true }));
        Check(!await ws.Send(new { type = "x" }, default, SyncOrder.Text, () => false) && stream.Length == 0, "nothing goes out after a no");
        Check(await ws.Send(new { type = "x" }, default, SyncOrder.Text, () => true) && stream.Length > 0, "and the next one can");

        var store = SyncPairingTests.PersonalStore();
        var w = new Window();
        w.Add(store, "Chat", "one");
        store.SaveBinding(new SyncBinding(new string('b', 32), "Personal", new string('c', 32), new string('D', 64), "127.0.0.1:1", true), new SyncKeyBlock(1, 4999));
        store.SetChatText(ChatTextAnswer.Yes);
        SyncChats.Session session = null;
        int sent = 0, off = 0;
        session = new SyncChats(store, w) { EveryText = TimeSpan.FromMilliseconds(5) }.Begin("p", Guid.NewGuid(), (m, order, still) =>
        {
            var e = JsonSerializer.SerializeToElement(m, JsonSerializerOptions.Web);
            if (Util.Str(e, "type") == "chat.text")
            {
                store.SetChatText(ChatTextAnswer.Deleting);   // while it waited
                if (!still()) return Task.FromResult(false);
                sent++;
            }
            else if (e.GetProperty("on").GetBoolean()) session.Take(JsonSerializer.SerializeToElement(new { type = "chat.have", chats = Array.Empty<object>() }));
            else { off++; session.Take(JsonSerializer.SerializeToElement(new { type = "chat.copied" })); }
            return Task.FromResult(true);
        });
        using var stop = new CancellationTokenSource();
        var running = session.Text(Task.CompletedTask, stop.Token);
        await Until(() => store.ChatText() == ChatTextAnswer.No, "the hub is told");
        stop.Cancel();
        try { await running; } catch (OperationCanceledException) { }
        Check(sent == 0 && off == 1, "no message went out");
        store.Dispose();
    }

    static SyncReplica NewCopies(out string folder)
    {
        folder = Directory.CreateTempSubdirectory("skreetos-text-").FullName;
        return SyncReplica.Open(Path.Combine(folder, "sync", "replica.db"), Profile.Personal, new string('b', 32));
    }
    static bool InFiles(string folder, string mark) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("-shm")).Any(f =>
    {
        using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return Encoding.Latin1.GetString(bytes).Contains(mark);
    });

    // Half a copy that was dropped with the connection is gone from the file too once the person says no, or after a restart.
    static void TextInTheFile()
    {
        Guid owner = Guid.NewGuid(), chat = Guid.NewGuid(), load = Guid.NewGuid();
        var some = Enumerable.Range(0, 100).Select(i => new SyncMessage("user", null, "ZEBRAMARK " + new string('q', 900), null, Array.Empty<string>())).ToList();
        var copies = NewCopies(out var folder);
        try
        {
            copies.SaveText(owner, chat, load, 0, some, true, true, DateTime.UtcNow);
            Check(InFiles(folder, "ZEBRAMARK"), "half of it is there");
            copies.DropUnfinishedText(owner);
            copies.RemoveText(owner);
            Check(!InFiles(folder, "ZEBRAMARK"), "nothing is left in the file after a no");
            copies.SaveText(owner, chat, load, 0, some, true, true, DateTime.UtcNow);
            copies.Dispose();
            copies = SyncReplica.Open(Path.Combine(folder, "sync", "replica.db"), Profile.Personal, new string('b', 32));
            Check(!InFiles(folder, "ZEBRAMARK"), "nor after a restart");

            copies.SaveText(owner, chat, load, 0, some, true, false, DateTime.UtcNow);
            var version = copies.TextVersions(owner)[chat];
            copies.RemoveText(owner);
            Thread.Sleep(2);
            copies.SaveText(owner, chat, load, 0, some, true, false, DateTime.UtcNow);
            Check(copies.TextVersions(owner)[chat] != version, "a version doesn't come back");
        }
        finally { copies.Dispose(); Directory.Delete(folder, true); }
    }

    // New messages don't make the hub read and filter every record again.
    static void OnlyWhatsNew()
    {
        var store = SyncPairingTests.PersonalStore();
        var copies = NewCopies(out var folder);
        try
        {
            var project = store.ProjectFor(Path.Combine(folder, "p"));
            for (int i = 0; i < 300; i++) store.CreateTask(project, "Task " + i);
            var own = new SyncOwner(store, Guid.NewGuid());
            own.Prepare(SyncOwner.Describe("1", null));
            void Copy()
            {
                var all = own.Snapshot();
                var id = SkreetStore.NewUid();
                var parts = all.Parts.ToList();
                copies.BeginSnapshot(own.Owner, id, all.At);
                foreach (var part in parts) copies.AddToSnapshot(own.Owner, id, part);
                copies.EndSnapshot(own.Owner, id, parts.Sum(p => p.Count), DateTime.UtcNow, all.Seen?.Invoke());
            }
            Copy();
            var first = copies.Records(own.Owner);
            var again = copies.Records(own.Owner, first);
            Check(first.Count >= 300 && again.Count == first.Count && again.Zip(first).All(x => ReferenceEquals(x.First, x.Second)), "what was read is used again");
            store.CreateTask(project, "One more");
            Copy();
            var after = copies.Records(own.Owner, first);
            Check(after.Any(r => r.Body is SyncTask { Title: "One more" }) && JsonSerializer.Serialize(after.Cast<object>()) == JsonSerializer.Serialize(copies.Records(own.Owner).Cast<object>()), "with what's new");
        }
        finally { copies.Dispose(); store.Dispose(); Directory.Delete(folder, true); }
    }

    static void ALotAtOnce()
    {
        var many = Enumerable.Range(0, 60).Select(i => new LocalApproval(new ApprovalRequest("a" + i, "t", "s", "Bash", new string('é', 2000), new string('é', 9000), "C:\\x", Array.Empty<string>(), ApprovalRisk.High, new string('é', 900), DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5)), SkreetStore.NewUid(), true)).ToList();
        var chats = Enumerable.Range(0, 250).Select(i => new LocalChat(SkreetStore.NewUid(), new ChatSession(), "Working", new string('é', 2000), true, Guid.NewGuid(), 1)).ToList();
        int size = JsonSerializer.SerializeToUtf8Bytes(SyncLive.From(new LocalNow(chats, many, false, false)), JsonSerializerOptions.Web).Length;
        Check(size < SyncRules.MaxMessage - 1024, "all of it fits in one message: " + size);
        Check(SyncLive.From(new LocalNow(chats.Take(3).ToList(), many.Take(2).ToList(), false, false)).Approvals[0].Detail.Length > 7000, "and a normal amount isn't cut short");
    }

    // ---------------- nothing private ----------------
    // S2, S3 and S6: everything a session says, as text.
    static async Task NothingPrivate()
    {
        var store = SyncPairingTests.PersonalStore();
        string body = new string('F', 40) + "Fake", key = "sk-ant-api03-" + body, password = "FakePass" + 9731;
        var w = new Window();
        var chat = w.Add(store, "Chat", "Use " + key, "password=" + password + " and " + key + " twice " + key, new string('a', 19_980) + " " + key, "ends with " + key);
        w.Do(() => w.Open[0].Chat.Messages.Add(Say("tools", 1, "curl -H 'Authorization: Bearer " + key + "'", new string('b', 180) + " " + key, "echo " + key)));
        w.Set(chat, c => c with { Activity = "Running " + new string('c', 470) + " " + key, Tone = "NeedsYou", Working = true });
        w.Do(() => w.Approvals.Add(new LocalApproval(new ApprovalRequest("a1", "TOKENMARK", "SESSIONMARK", "Bash", "Run " + key, new string('d', 7_980) + " " + key, "C:\\quiet", new[] { "RULEMARK" }, ApprovalRisk.High, "uses " + key, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5)), chat, true)));
        store.SaveBinding(new SyncBinding(new string('b', 32), "Personal", new string('c', 32), new string('D', 64), "127.0.0.1:1", true), new SyncKeyBlock(1, 4999));
        store.SetChatText(ChatTextAnswer.Yes);
        var heard = new StringBuilder();
        SyncChats.Session session = null;
        int texts = 0;
        // A hub that answers at once and keeps nothing.
        session = new SyncChats(store, w) { EveryLive = TimeSpan.FromMilliseconds(5), EveryText = TimeSpan.FromMilliseconds(5) }.Begin("p", Guid.NewGuid(), (m, order, still) =>
        {
            var text = JsonSerializer.Serialize(m, JsonSerializerOptions.Web);
            lock (heard) heard.Append(text).Append('\n');
            var e = JsonDocument.Parse(text).RootElement;
            object answer = Util.Str(e, "type") switch
            {
                "chat.copy" => new { type = "chat.have", chats = Array.Empty<object>() },
                "chat.text" => new { type = "chat.ack", chat = Util.Str(e, "chat"), load = Util.Str(e, "load"), next = Util.Num(e, "first") + e.GetProperty("messages").GetArrayLength() },
                _ => null
            };
            if (answer != null) session.Take(JsonSerializer.SerializeToElement(answer, JsonSerializerOptions.Web));
            if (Util.Str(e, "type") == "chat.text") Interlocked.Increment(ref texts);
            return Task.FromResult(true);
        });
        using var stop = new CancellationTokenSource();
        var running = new[] { session.Live(stop.Token), session.Text(Task.CompletedTask, stop.Token) };
        string Heard() { lock (heard) return heard.ToString(); }
        await Until(() => texts > 0 && Heard().Contains("\"live\""), "both kinds were said");
        w.Write(chat, "growing " + key[..30]);
        await Until(() => texts > 1, "the next one");
        stop.Cancel();
        try { await Task.WhenAll(running); } catch (OperationCanceledException) { }
        var said = Heard();
        foreach (var secret in new[] { body[..12], password, "TOKENMARK", "SESSIONMARK", "RULEMARK", "session-" + chat })
            Check(!said.Contains(secret), "this left the PC: " + secret);
        Check(said.Contains("•") || said.Contains("\\u2022"), "masked, not left out");
        Check(said.Contains("password=") && said.Contains("\"tools\":["), "the rest is there");
        store.Dispose();
    }

    // P1: a marker of one profile is nowhere on the other's hub, also with both on one machine.
    static async Task BothProfiles()
    {
        Window a = new(), b = new();
        await using var personal = await Hub.Start(Profile.Personal);
        await using var work = await Hub.Start(Profile.Work);
        using var home = NewPc(Profile.Personal, a);
        using var office = NewPc(Profile.Work, b);
        string mine = a.Add(home.Store, "PERSONALMARK title", "PERSONALMARK text"), theirs = b.Add(office.Store, "WORKMARK title", "WORKMARK text");
        a.Set(mine, c => c with { Activity = "PERSONALMARK doing" });
        b.Set(theirs, c => c with { Activity = "WORKMARK doing" });
        await home.Join(personal);
        await office.Join(work);
        await home.Sync.CopyChatText(true);
        await office.Sync.CopyChatText(true);
        await Until(() => Whole(personal, home, a, mine) && Whole(work, office, b, theirs), "each on its own hub");
        foreach (var (hub, pc, chat, own, other) in new[] { (personal, home, mine, "PERSONALMARK", "WORKMARK"), (work, office, theirs, "WORKMARK", "PERSONALMARK") })
        {
            var view = new SyncView(hub.Sync, hub.Store);
            await Until(() => view.State().Chats.Any(c => c.Uid == chat && c.Rev != null), "shown");
            string kept = Bytes(hub.Store), shown = JsonSerializer.Serialize(view.State()) + JsonSerializer.Serialize(view.Messages(chat));
            Check(kept.Contains(own) && !kept.Contains(other) && shown.Contains(own) && !shown.Contains(other), other + " isn't on the other hub, nor shown by it");
        }
        Check(!Bytes(home.Store).Contains("WORKMARK") && !Bytes(office.Store).Contains("PERSONALMARK"), "nor on the other PC");
    }

    // ---------------- in time ----------------
    // C8: a first copy of a lot of text and records, and an approval in the middle of it.
    static async Task ApprovalFirst()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var project = pc.Store.ProjectFor(Path.Combine(Path.GetDirectoryName(pc.Store.FilePath), "many"));
        for (int i = 0; i < 1500; i++) pc.Store.CreateTask(project, "Task " + i + " " + new string('y', 200));
        var chats = Enumerable.Range(0, 40).Select(i => w.Add(pc.Store, "Chat " + i, Enumerable.Range(0, 500).Select(n => n + new string('z', 1500)).ToArray())).ToList();
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => hub.Sync.Copies.Texts(G(pc.Device)).Count > 1 && pc.Sync.CopyingChats, "in the middle of the first copy");
        var longest = TimeSpan.Zero;
        for (int i = 0; i < 5; i++)
        {
            var id = "ask" + i;
            var clock = Stopwatch.StartNew();
            w.Ask(id, chats[0]);
            await Until(() => Now(hub, pc).Live?.Approvals.Any(a => a.Id == id) == true, "the approval");
            if (clock.Elapsed > longest) longest = clock.Elapsed;
        }
        bool still = hub.Sync.Copies.Texts(G(pc.Device)).Count < 40;
        Check(longest < TimeSpan.FromSeconds(1), $"an approval within a second: {longest.TotalMilliseconds:N0} ms");
        var rest = Stopwatch.StartNew();
        await Until(() => hub.Sync.Copies.Texts(G(pc.Device)).Count == 40 && !pc.Sync.CopyingChats, "and then all the rest");
        rest.Stop();
        Check(chats.All(c => Whole(hub, pc, w, c)), "whole");
        Console.WriteLine($"  40 chats of 500 messages: {rest.Elapsed.TotalSeconds:N1} s more. An approval during a first copy{(still ? "" : " (which had just finished)")}: {longest.TotalMilliseconds:N0} ms at most.");
    }

    // W4: a step 3 hub or PC goes on copying records, and nobody says anything the other doesn't know.
    static async Task OtherVersions()
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        await hub.Restart(hub.Sync.Port, protocol: "1.1");
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "ZEBRAMARK");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Task.Delay(150);
        Check(pc.Sync.Status is { State: SyncState.Connected, UpToDate: true } && !pc.Sync.HubTakesChats && hub.Sync.Copies.Records(G(pc.Device)).Any(r => r.Uid == G(chat)) && Now(hub, pc) is { Live: null, Text: false } && !Bytes(hub.Store).Contains("ZEBRAMARK"),
            "an older hub gets records and nothing else");
        await hub.Restart(hub.Sync.Port);
        await Until(() => Whole(hub, pc, w, chat) && pc.Sync.HubTakesChats, "once it's updated, the yes from before counts");

        using var older = new Pc(Profile.Personal);   // no window: says neither, like a step 3 PC
        older.Restart(protocol: "1.1");
        await older.Join(hub);
        Check(hub.Sync.Copies.Records(G(older.Device)).Count > 0 && Now(hub, older) is { Online: true, Live: null, Text: false }, "an older PC's records are copied as before");
        var other = new SyncView(hub.Sync, hub.Store).State().Computers.Single(c => c.Uid == older.Device);
        Check(other is { Online: true, ChatText: false }, "and it's shown without messages");
    }

    // ---------------- a PC that does what it shouldn't ----------------
    static async Task WhatAHubRefuses()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        using var second = new Pc(Profile.Personal);
        await pc.Join(hub);
        await second.Join(hub);
        await pc.Sync.Stop();
        await Until(() => !hub.Sync.IsConnected(pc.Device), "away");
        string chat = SkreetStore.NewUid(), load = SkreetStore.NewUid(), me = pc.Device, hubId = hub.Sync.ProfileId;
        var words = new[] { new { role = "user", text = "hello" } };
        object Text(string owner, long first, bool start, object messages) => new { type = "chat.text", profileId = hubId, owner, chat, load, first, start, more = false, active = "2026-01-01T00:00:00Z", messages };
        async Task<string> Says(params object[] all)
        {
            using var ws = await SyncPairingTests.Open(hub, pc.Vault.Token);
            await ws.Send(SyncPairingTests.Hello(hub, pc.Device), default);
            await ws.Receive(TimeSpan.FromSeconds(10), default);
            await ws.Send(new { type = "ready", profileId = hubId }, default);
            foreach (var m in all) await ws.Send(m, default);
            while (await ws.Receive(TimeSpan.FromSeconds(5), default) is JsonElement m)
                if (Util.Str(m, "type") is "refused" or "problem" or "chat.ack") return Util.Str(m, "code") ?? Util.Str(m, "type");
            return null;
        }
        object on = new { type = "chat.copy", profileId = hubId, owner = me, on = true };
        async Task No(string code, string what, params object[] all) { var said = await Says(all); Check(said == code, $"{what}: {said} instead of {code}"); }
        await No(SyncCode.Malformed, "messages without the PC's word that it may", Text(me, 0, true, words));
        await No(SyncCode.NotOwner, "messages in another PC's name", on, Text(second.Device, 0, true, words));
        await No(SyncCode.NotOwner, "deleting another PC's messages", new { type = "chat.copy", profileId = hubId, owner = second.Device, on = false });
        await No(SyncCode.NotOwner, "live state in another PC's name", new { type = "live", profileId = hubId, owner = second.Device, chats = words, approvals = words });
        await No(SyncCode.Malformed, "live state that isn't", new { type = "live", profileId = hubId, owner = me, chats = "x", approvals = words });
        await No(SyncCode.ProfileMismatch, "live state of another profile", new { type = "live", profileId = new string('9', 32), owner = me });
        foreach (var bad in new object[] { "x", new object[] { null }, Array.Empty<object>(), Enumerable.Repeat(words[0], SyncReplica.MostInOne + 1).ToArray(), new object[] { 1 } })
            await No(SyncCode.Malformed, "messages that aren't: " + Util.Clip(JsonSerializer.Serialize(bad), 20), on, Text(me, 0, true, bad));
        await No(SyncCode.Malformed, "a number below 0", on, Text(me, -1, true, words));
        await No("problem", "a number that can't be", on, Text(me, 5, false, words));
        Check(hub.Sync.Copies.Texts(G(me)).Count == 0 && hub.Sync.Copies.Texts(G(second.Device)).Count == 0, "nothing of all that was kept");
        await No("chat.ack", "and the right one is taken", on, Text(me, 0, true, words));
        Check(hub.Sync.Copies.Texts(G(me)).Count == 1, "and kept");
    }

    // ---------------- what's shown ----------------
    static async Task View()
    {
        Window a = new(), b = new();
        await using var hub = await Hub.Start(Profile.Personal);
        using var one = NewPc(Profile.Personal, a);
        using var two = NewPc(Profile.Personal, b);
        var (task, _) = one.Store.CreateTask(one.Store.ProjectFor(Path.Combine(Path.GetDirectoryName(one.Store.FilePath), "shop")), "Fix the till");
        one.Store.SetPrompt(task, "It rounds wrong");
        one.Store.AddNeedsYou(task, null, "agent", "decision", "Which rounding?");
        var chat = a.Add(one.Store, "Till", Enumerable.Range(0, 130).Select(i => "m" + i).ToArray());
        one.Store.SaveChat(new ChatRow(chat, "claude") { TaskId = task });
        var quiet = b.Add(two.Store, "Second", "not copied");
        await one.Join(hub);
        await two.Join(hub);
        await one.Sync.CopyChatText(true);
        var view = new SyncView(hub.Sync, hub.Store) { Notice = () => "Install it" };
        int told = 0;
        view.Changed += () => Interlocked.Increment(ref told);
        a.Set(chat, c => c with { Tone = "Working", Working = true, Activity = "Counting", Queued = 2 });
        a.Ask("ask", chat, ApprovalRisk.High);
        RemoteOthers s = null;
        await Until(() => { s = view.State(); return s.Approvals.Count == 1 && s.Chats.FirstOrDefault(c => c.Uid == chat) is { Rev: not null, Tone: "Working" } && s.Chats.Any(c => c.Uid == quiet) && s.Computers.All(c => c.Here || c.CopiedUtc != null); }, "everything is shown");
        Check(told > 0, "and it said that something changed");
        Check(s.Computers[0] is { Here: true, Online: true, Notice: "Install it" } && s.Computers.Count == 3 && s.Computers[0].Uid == hub.Device, "the hub itself comes first");
        var pc = s.Computers.Single(c => c.Uid == one.Device);
        Check(pc is { Here: false, Online: true, ChatText: true } && !s.Computers.Single(c => c.Uid == two.Device).ChatText, "which PC copies messages");
        var t = s.Tasks.Single(t => t.Title == "Fix the till");
        Check(t.Owner == one.Device && SkreetStore.IsUid(t.Uid) && t.Project == "shop" && view.Task(t.Uid) is { Prompt: "It rounds wrong" }, "its task: " + t);
        var c = s.Chats.Single(c => c.Uid == chat);
        Check(c is { Activity: "Counting", Queued: 2, Title: "Till" } && c.State == Tones.Label(AgentTone.Working) && c.TaskUid == t.Uid && c.TaskKey == t.Key, "its chat: " + c);
        Check(s.Needs.Single() is { Text: "Which rounding?" } need && need.TaskUid == t.Uid && s.Approvals.Single() is { Id: "ask", Risk: "High" } ask && ask.ChatUid == chat, "what needs you");
        await Until(() => view.Messages(chat) is { First: 70 }, "the newest messages");
        var page = view.Messages(chat);
        Check(page is { Earlier: true, Messages.Count: 60 } && page.Messages[^1].Text == "m129" && page.Messages[0].Role == "user" && page.Messages[1] is { Role: "agent", Who: "Claude" }, "in order, and who said them");
        Check(view.Messages(chat, 70) is { First: 10, Earlier: true } && view.Messages(chat, 10) is { First: 0, Earlier: false, Messages.Count: 10 }, "and the ones before");
        Check(view.Messages(quiet) == null && view.Messages("x") == null && view.Messages(SkreetStore.NewUid()) == null && view.Task(chat) == null, "nothing where there's nothing");

        await one.Sync.Stop();
        await Until(() => !(s = view.State()).Computers.Single(c => c.Uid == one.Device).Online, "away");
        c = s.Chats.Single(c => c.Uid == chat);
        Check(c is { Tone: null, State: "Was working", Activity: null, Rev: not null } && s.Approvals.Count == 0 && s.Needs.Count == 1 && s.Computers.Single(c => c.Uid == one.Device) is { LastSeenUtc: not null, ChatText: true }, "an absent PC: " + c);
        hub.Sync.Remove(one.Device);
        s = view.State();
        Check(s.Computers.Count == 2 && s.Tasks.All(t => t.Owner == two.Device) && s.Chats.All(c => c.Owner == two.Device) && view.Messages(chat) == null, "a removed PC is gone at once");
    }

    // A hub with two made-up PCs, to look at the phone's page in a browser until the process is ended:
    //   dotnet run --project tests -- --sync-phone 8399
    public static async Task Show(string temp, int port, IRemoteHost host)
    {
        SyncPairingTests.UseFolder(temp);
        Window a = new(), b = new();
        await using var hub = await Hub.Start(Profile.Personal);
        hub.Now = DateTime.UtcNow;
        using var desk = NewPc(Profile.Personal, a);
        using var laptop = NewPc(Profile.Personal, b);
        string Named(string name, string uid) { var pc = name == "desk" ? desk : laptop; pc.Store.SaveChat(new ChatRow(uid, "claude") { Name = name == "desk" ? "Fable 5.2" : "Sonnet 5.5" }); return uid; }
        var shop = desk.Store.ProjectFor(Path.Combine(temp, "shop"));
        var (till, _) = desk.Store.CreateTask(shop, "Fix rounding at the till when a customer pays part in cash");
        desk.Store.SetPrompt(till, "The total is one cent off when part is paid in cash. Find out why, fix it and add a test.");
        desk.Store.CreateTask(shop, "Print receipts in the customer's language");
        desk.Store.AddNeedsYou(till, null, "Fable 5.2", "decision", "Round half up, or to even? The old receipts did half up.");
        // What the phone asks of the desk is carried out by a pretend window; the laptop is offline.
        var window = new SyncCommandsTests.Desk(desk.Store) { Waiting = { "ask" }, Said = (to, text) => a.Write(to, text) };
        desk.Host = window;
        desk.Restart();
        laptop.Host = new SyncCommandsTests.Desk(laptop.Store);
        laptop.Restart();
        SyncCommandsTests.AddChanges(desk, till, "SHO-001", "Till.cs", "decimal Total() => lines.Sum(l => Math.Round(l.Price, 2));\n", "decimal Total() => Math.Round(lines.Sum(l => l.Price), 2);\n");
        var chat = Named("desk", a.Add(desk.Store, "Fix rounding at the till", "The total is one cent off when part is paid in cash.", "I found it: **two** roundings, in `Till.Total` and again in `Receipt`.\n\n- the first rounds each line\n- the second rounds the sum"));
        desk.Store.SaveChat(new ChatRow(chat, "claude") { TaskId = till, Name = "Fable 5.2" });
        for (int i = 0; i < 90; i++) a.Write(chat, i % 2 == 0 ? "And line " + i + "?" : "Checked line " + i + ". It's right now.");
        a.Do(() => a.Open[0].Chat.Messages.Add(Say("I ran the tests.", 1, "dotnet test", "git diff --stat")));
        for (int i = 0; i < 3; i++) { var old = a.Add(desk.Store, "An earlier question " + i, "Hello"); a.Close(desk.Store, old); }
        Named("laptop", b.Add(laptop.Store, "Plan the garden", "Where do the beans go?", "By the fence."));
        await desk.Join(hub);
        await laptop.Join(hub);
        await laptop.Sync.AllowControl(true);   // offline in a moment, so what's sent to it waits
        using var third = NewPc(Profile.Personal, new Window());   // doesn't allow anything yet
        await third.Join(hub);
        Directory.CreateDirectory(Path.Combine(temp, "shop"));
        await desk.Sync.CopyChatText(true);
        await desk.Sync.AllowControl(true);
        var turn = Guid.NewGuid();
        window.Look(() => window.Chats[chat] = new SyncCommandsTests.Desk.Chat { Busy = true, Turn = turn });
        await Until(() => hub.Sync.Copies.Texts(G(desk.Device)).Count > 0, "copied");
        await laptop.Sync.Stop();
        hub.Store.Db.Exec("UPDATE sync_computers SET last_seen_at=? WHERE device_id=?", DateTime.UtcNow.AddHours(-3), laptop.Device);
        a.Set(chat, c => c with { Tone = "NeedsYou", Working = true, Activity = "Asking permission: Bash · dotnet test", TurnId = turn });
        a.Ask("ask", chat, ApprovalRisk.High);
        var auth = new RemoteAuth();
        var server = new RemoteServer(host, auth, Path.Combine(temp, "uploads"), "personal") { Others = new SyncView(hub.Sync, hub.Store) { Notice = () => "The phone's port isn't held by systemd yet. (An example.)" } };
        await server.StartAsync(new[] { IPAddress.Loopback }, port, "local");
        Console.WriteLine($"http://127.0.0.1:{port}/#pair={auth.NewCode()}");
        int going = 0;
        for (int i = 1; ; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(0.5));
            hub.Now = DateTime.UtcNow;
            if (i % 60 == 0) a.Write(chat, "Something new, number " + i / 60);
            // The turn goes on once its question is answered, and is over a while later, or when it's stopped.
            var (asks, busy, queued) = window.Look(() => (window.Waiting.Count > 0, window.Chats[chat].Busy, window.Chats[chat].Queue.Count));
            if (!asks) a.Do(() => a.Approvals.Clear());
            a.Set(chat, c => c with { Tone = !busy ? "Review" : asks ? "NeedsYou" : "Working", Working = busy, Activity = !busy ? null : asks ? "Asking permission: Bash · dotnet test" : "Running the tests", TurnId = busy ? turn : null, Queued = queued });
            if (!asks && busy && ++going > 60) window.EndTurn(chat);
        }
    }

    // The hub's phone port: the page's requests, with the token in a header.
    static async Task Phone(Func<IRemoteHost> host)
    {
        var w = new Window();
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = NewPc(Profile.Personal, w);
        var chat = w.Add(pc.Store, "Chat", "one");
        await pc.Join(hub);
        await pc.Sync.CopyChatText(true);
        await Until(() => Whole(hub, pc, w, chat), "copied");
        var auth = new RemoteAuth();
        var server = new RemoteServer(host(), auth, Path.Combine(Path.GetDirectoryName(hub.Store.FilePath), "uploads"), "personal");
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var site = "http://127.0.0.1:" + server.Port;
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false }) { BaseAddress = new Uri(site) };
            async Task<(int Status, JsonElement Body)> Ask(string path)
            {
                using var a = await http.GetAsync("/api/v2/" + path);
                return ((int)a.StatusCode, JsonDocument.Parse(await a.Content.ReadAsStringAsync()).RootElement.Clone());
            }
            foreach (var path in new[] { "state", "events", "chats/" + chat + "/messages", "tasks/x" }) Check((await Ask(path)).Status == 401, "unpaired: " + path);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Pair(auth.NewCode(), "Phone"));
            Check((await Ask("state")).Status == 404, "before sync runs there's nothing to show");

            // The stream is open first, and gets the computers as soon as the hub knows them.
            using var stream = await http.GetAsync("/api/v2/events", HttpCompletionOption.ResponseHeadersRead);
            var lines = new StringBuilder();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
                    while (await reader.ReadLineAsync() is string l) lock (lines) lines.Append(l).Append('\n');
                }
                catch (Exception) { }   // the server stopped
            });
            string Heard() { lock (lines) return lines.ToString(); }
            await Until(() => Heard().Contains("event: options"), "the hub's own parts");
            Check(!Heard().Contains("event: computers"), "no computers yet");
            server.Others = new SyncView(hub.Sync, hub.Store);
            await Until(() => Heard().Contains("event: otherApprovals") && Heard().Contains(chat), "then the other computers'");

            var clock = Stopwatch.StartNew();
            w.Ask("ask", chat);
            await Until(() => Heard().Contains("Run a made-up test"), "an approval on the phone");
            var approval = clock.ElapsedMilliseconds;
            int before = Heard().Length;
            clock.Restart();
            w.Write(chat, "two");
            await Until(() => Heard()[before..].Contains("event: otherChats"), "the stream says that a chat has news");
            JsonElement messages = default;
            await Until(() => (messages = Ask("chats/" + chat + "/messages").Result.Body).GetProperty("messages").GetArrayLength() == 2, "a new message on the phone");
            var text = clock.ElapsedMilliseconds;
            Check(messages.GetProperty("messages")[1].GetProperty("text").GetString() == "two", "the right one");
            Check(approval < 1000 && text < 2000, $"in time: {approval} and {text} ms");
            Console.WriteLine($"  On the phone after {approval} ms (an approval) and {text} ms (a message).");
            using var post = new HttpRequestMessage(HttpMethod.Post, "/api/v2/chats/" + chat + "/messages") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            post.Headers.Add("Origin", site);
            using var refused = await http.SendAsync(post);
            Check((int)refused.StatusCode == 404 && (await Ask("chats/nope/messages")).Status == 404, "to look at only");
        }
        finally { await server.StopAsync(); }
    }
}
