using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SkreetOs;
using Hub = SyncPairingTests.Hub;
using Pc = SyncPairingTests.Pc;

// Records from a PC to its hub and on to the profile's other PCs (src/Sync/SyncFlow.cs with SyncOwner and SyncReplica; docs/SYNC.md 7.3, 10 and
// 12: P1, S2, R1, R2, R3, R5, R7, R8, W3). Some with real TLS and WebSockets on this computer, some over a line that drops, repeats and
// records what's said. Made-up data only. Also compiled into the Linux checks.
static class SyncRecordsTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync records: " + message);
    }

    static Task Until(Func<bool> done, string what) => SyncPairingTests.Until(done, what);

    static string root;

    // half: 1 or 2, which can run at the same time in two processes. 0: both.
    public static async Task Run(string temp, int half = 0)
    {
        root = Directory.CreateDirectory(Path.Combine(temp, "sync records")).FullName;
        SyncPairingTests.UseFolder(root);
        if (half != 2) await First();
        if (half != 1) await Second();
    }

    static async Task First()
    {
        await BrokenLine();
        await ChangedWhileSending();
        await NothingPrivate();
        await BothProfiles();
        await PairedBefore();
        await TwoPcs();
        await RestoredBackup();
    }

    static async Task Second()
    {
        RestoredInTheMiddle();
        SnapshotAndBatch();
        SeenFurtherOn();
        BrokenFirstCopy();
        TakenNumbers();
        BesideGit();
        await TooMuch();
        await OneSession();
        await DamagedWhileIdle();
        SlowGit();
        await OtherProfilesFolder();
        await Leaving();
        await ReplaceHub();
        await OlderHub();
        await HubTrouble();
        await MoreNumbers();
        await HubHadNumbers();
        await ThreePcsNewHub();
        await RestoredHub();
        await LeftBefore();
        await StaysQuick();
    }

    // ---------------- helpers ----------------
    static Guid G(string device) => Guid.ParseExact(device, "N");

    // What a copy should hold: the owner's records as they'd be sent now, without the numbers around them.
    static SortedDictionary<string, string> Of(SkreetStore store, string device) =>
        Plain(new SyncOwner(store, G(device)).Parts(store.Position() ?? new(1, SkreetStore.NewUid())).SelectMany(p => p));   // not Snapshot(), which makes a line to begin at
    static SortedDictionary<string, string> Of(SyncReplica copy, string device) => Plain(copy.Records(G(device)));
    static SortedDictionary<string, string> Plain(IEnumerable<ISyncRecord> records)
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in records.Where(r => !r.Deleted)) all.Add(r.Type + " " + r.Uid, SyncWire.Data(r));
        return all;
    }
    static bool Same(SortedDictionary<string, string> a, SortedDictionary<string, string> b) => a.SequenceEqual(b);

    static Task Copied(Pc pc, Hub hub, string what) =>
        Until(() => pc.Sync.Status.UpToDate && Same(Of(pc.Store, pc.Device), Of(hub.Sync.Copies, pc.Device)), what + ": " + pc.Sync.Status);

    // Every file of a folder, as its bytes are on disk (also ones that are open).
    static string Bytes(string dir)
    {
        var all = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[f.Length];
            f.ReadExactly(bytes);
            all.Append(Encoding.Latin1.GetString(bytes));
        }
        return all.ToString();
    }
    static string DirOf(SkreetStore s) => Path.GetDirectoryName(s.FilePath);

    // Some of everything that syncs, and changes to it.
    static void Work(SkreetStore s, Random r, int steps, string word)
    {
        string dir = DirOf(s);
        for (int i = 0; i < steps; i++)
        {
            var tasks = s.Db.Query("SELECT id FROM tasks").Select(t => (long)t["id"]).ToList();
            long Any() => tasks[r.Next(tasks.Count)];
            switch (tasks.Count == 0 ? 0 : r.Next(12))
            {
                case 0: case 1: s.CreateTask(s.ProjectFor(Path.Combine(dir, new[] { "alpha", "beta", "gamma" }[r.Next(3)])), word + " task " + r.Next()); break;
                case 2: s.Rename(Any(), word + " renamed " + r.Next()); break;
                case 3: s.SetPrompt(Any(), word + " prompt " + r.Next()); break;
                case 4: s.SetPinned(Any(), r.Next(2) == 0); break;
                case 5: s.AddNeedsYou(Any(), null, "agent", "decision", word + " need " + r.Next()); break;
                case 6: s.AddOrchestratorMessage("you", word + " says " + r.Next()); break;
                case 7: if (r.Next(10) == 0) s.ClearOrchestrator(); break;
                case 8: s.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { Title = word + " chat " + r.Next(), TaskId = Any() }); break;
                case 9: s.Db.Exec("INSERT INTO agents(task_id, provider, title, activity, created_at, updated_at) VALUES(?, 'claude', ?, 'working', ?, ?)", Any(), word + " agent", DateTime.UtcNow, DateTime.UtcNow); break;
                case 10: s.Db.Exec("DELETE FROM needs_you WHERE id = (SELECT MIN(id) FROM needs_you)"); break;
                case 11: s.Db.Exec("DELETE FROM agents WHERE id = (SELECT MAX(id) FROM agents)"); break;
            }
        }
    }

    // ---------------- a line without sockets ----------------
    // Both sides as in a real session, but what they say goes through here as text: written down, given twice now and then, and cut off
    // after so many messages.
    sealed class Side
    {
        public SkreetStore Store;
        public string Device;
        public SyncReplica Copies;
        public bool Hub;
    }

    static readonly string LineProfile = SkreetStore.NewUid();

    // Returns true when both sides had everything before the line was cut.
    static async Task<bool> Talk(Side pc, Side hub, int cutAfter, Random r, StringBuilder heard = null, Action<string> onMessage = null)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int said = 0;
        var up = new bool[2];
        var lines = new[] { Channel.CreateUnbounded<string>(), Channel.CreateUnbounded<string>() };
        SyncFlow Flow(Side me, Side other, int n) => new(LineProfile, me.Copies, (m, _) =>
        {
            var text = JsonSerializer.Serialize(m, JsonSerializerOptions.Web);
            bool twice;
            lock (lines)
            {
                if (++said > cutAfter) { stop.Cancel(); throw new WebSocketException("cut"); }
                heard?.Append(text).Append('\n');
                // An answer or a batch that comes twice.
                twice = r != null && r.Next(10) == 0 && (text.StartsWith("{\"type\":\"ack\"") || text.StartsWith("{\"type\":\"changes\""));
            }
            onMessage?.Invoke(text);
            lines[n].Writer.TryWrite(text);
            if (twice) lines[n].Writer.TryWrite(text);
            return Task.CompletedTask;
        })
        {
            Own = new SyncOwner(me.Store, G(me.Device)), Every = TimeSpan.FromMilliseconds(5),
            Relayed = me.Hub ? () => Array.Empty<ISyncSource>() : null, Listed = me.Hub ? null : _ => { },
            Keys = me.Hub ? () => me.Copies.HighestKeys(G(other.Device)) : null, KeysSeen = me.Hub ? null : me.Store.NoteHighestKeys,
            Writing = (owners, write) => { if (owners.Any(o => o != G(other.Device))) throw SyncRules.Refusal(SyncCode.NotOwner); write(); },
            UpToDate = all => { lock (up) { up[n] = all; if (up[0] && up[1]) stop.CancelAfter(30); } }
        };
        SyncFlow a = Flow(pc, hub, 0), b = Flow(hub, pc, 1);
        async Task Hear(SyncFlow flow, int from)
        {
            await foreach (var text in lines[from].Reader.ReadAllAsync(stop.Token)) flow.Take(JsonDocument.Parse(text).RootElement.Clone());
        }
        var parts = new[] { Task.Run(() => a.Run(stop.Token)), Task.Run(() => b.Run(stop.Token)), Task.Run(() => Hear(a, 1)), Task.Run(() => Hear(b, 0)) };
        await Task.WhenAny(parts);
        stop.Cancel();
        try { await Task.WhenAll(parts); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        return up[0] && up[1];
    }

    static Side NewSide(Profile p, bool hub = false)
    {
        var store = SyncPairingTests.NewStore(p, out _);
        var side = new Side { Store = store, Device = SkreetStore.NewUid(), Hub = hub };
        side.Copies = SyncReplica.Open(SyncReplica.FileFor(store), p, LineProfile);
        new SyncOwner(store, G(side.Device)).Prepare(new SyncComputer(p + " test", "windows", "1", null, null));
        return side;
    }

    static void Close(params Side[] sides) { foreach (var s in sides) { s.Copies.Dispose(); s.Store.Dispose(); } }

    // R1, and R2 for the session: cut anywhere, over and over, also in the middle of a snapshot, and with the copies closed and opened again.
    static async Task BrokenLine()
    {
        var r = new Random(35);
        Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, hub: true);
        Work(pc.Store, r, 700, "First");
        long rev = 0;
        int cuts = 0, whole = 0;
        for (int round = 0; round < 60; round++)
        {
            Work(pc.Store, r, r.Next(60), "Later");
            if (r.Next(3) == 0) Work(hub.Store, r, r.Next(10), "Hub");
            if (await Talk(pc, hub, r.Next(1, 25), r)) whole++; else cuts++;
            var at = hub.Copies.Position(G(pc.Device));
            Check((at?.Rev ?? 0) >= rev, "rev never goes back: " + at + " after " + rev);
            rev = at?.Rev ?? 0;
            if (r.Next(6) == 0)
                foreach (var side in new[] { pc, hub })
                {
                    side.Copies.Dispose();
                    side.Copies = SyncReplica.Open(SyncReplica.FileFor(side.Store), Profile.Personal, LineProfile);
                }
        }
        Check(cuts > 10 && whole > 5, $"some rounds were cut and some weren't: {cuts} / {whole}");
        Check(await Talk(pc, hub, int.MaxValue, null), "the last one isn't cut");
        Check(Same(Of(pc.Store, pc.Device), Of(hub.Copies, pc.Device)) && Of(hub.Copies, pc.Device).Count > 200, "the hub's copy is what the PC has");
        Check(Same(Of(hub.Store, hub.Device), Of(pc.Copies, hub.Device)), "and the PC's copy is what the hub has");

        // Nothing new: not one record goes out.
        var heard = new StringBuilder();
        Check(await Talk(pc, hub, int.MaxValue, null, heard) && !heard.ToString().Contains("\"records\""), "a connection without news sends no records");
        Close(pc, hub);
    }

    // R8: rows change, go and come while the snapshot is on its way.
    static async Task ChangedWhileSending()
    {
        var r = new Random(8);
        Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, hub: true);
        Work(pc.Store, r, 1500, "Before");
        int parts = 0;
        Check(await Talk(pc, hub, int.MaxValue, null, null, text =>
        {
            if (!text.StartsWith("{\"type\":\"snapshot.") || !text.Contains("\"owner\":\"" + pc.Device)) return;
            parts++;
            Work(pc.Store, r, 25, "During");
            pc.Store.Db.Exec("DELETE FROM chats WHERE id IN (SELECT id FROM chats ORDER BY id LIMIT 1)");
        }), "it gets there");
        Check(parts > 4, "in several parts: " + parts);
        await Talk(pc, hub, int.MaxValue, null);   // the last changes may have come after it said so
        Check(Same(Of(pc.Store, pc.Device), Of(hub.Copies, pc.Device)), "what changed during the snapshot came after it");
        Close(pc, hub);
    }

    // S2: a marker word in everything that never syncs, and made-up keys in what does.
    static async Task NothingPrivate()
    {
        const string marker = "ZEBRAMARK";
        string key = "sk-ant-api03-" + new string('F', 40) + "Fake", password = "FakePass" + 9731;
        Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, hub: true);
        var s = pc.Store;
        var (task, _) = s.CreateTask(s.ProjectFor(Path.Combine(DirOf(s), "quiet")), "Use " + key);
        var now = DateTime.UtcNow;
        s.SetPrompt(task, "Sign in with password=" + password + " and go on");
        s.Db.Exec("UPDATE tasks SET worktree=?, base_commit=? WHERE id=?", "C:\\" + marker + "\\wt", marker, task);
        s.Db.Exec("INSERT INTO agents(task_id, provider, provider_session_id, folder, role, title, created_at, updated_at) VALUES(?, 'claude', ?, ?, ?, ?, ?, ?)", task, marker, "C:\\" + marker, marker, "Uses " + key, now, now);
        s.Db.Exec("INSERT INTO schedules(task_id, fire_at, provider, model, effort, permission, created_at) VALUES(?, ?, 'claude', ?, ?, ?, ?)", task, now, marker, marker, marker, now);
        s.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { Title = "Chat with " + key, SessionId = marker });
        s.AddOrchestratorMessage("you", "The key is " + key);
        // SkreetOs's own pairing link, pasted into the wrong box. The code is on screen for 10 minutes.
        string code = "QWER-TY78", link = SyncLink.Make("100.64.0.10", 8387, Profile.Personal, SkreetStore.NewUid(), new string('E', 64), code);
        s.AddOrchestratorMessage("you", "Pair it with " + link + " please");
        s.Rename(s.CreateTask(s.ProjectFor(Path.Combine(DirOf(s), "quiet")), "Link").Id, link);
        s.SetPrompt(task, (string)s.Db.Scalar("SELECT prompt FROM tasks WHERE id=?", task) + "\nlink: (" + link + ")");
        s.AddNeedsYou(task, marker, "agent", "decision", "Is " + key + " right?");
        s.StartRun(1, marker, marker);
        s.Event(marker, data: marker);
        var heard = new StringBuilder();
        Check(await Talk(pc, hub, int.MaxValue, null, heard), "sent");
        foreach (var (where, text) in new[] { ("the traffic", heard.ToString()), ("the hub's files", Bytes(DirOf(hub.Store))) })
        {
            Check(!text.Contains(marker), "nothing private in " + where);
            Check(!text.Contains(key) && !text.Contains(new string('F', 20)) && !text.Contains(password), "no key in " + where);
            Check(!text.Contains(code) && !text.Contains(new string('E', 20)), "no pairing link in " + where);
        }
        Check(Of(hub.Copies, pc.Device).Values.Any(v => v.Contains("go on")), "the text around them is there");
        Check((string)s.Db.Scalar("SELECT title FROM tasks WHERE id=?", task) == "Use " + key, "the PC's own text isn't changed");
        Close(pc, hub);
    }

    // ---------------- with real connections ----------------
    // P1: both profiles at once on one computer. Neither side ever holds or hears a word of the other.
    static async Task BothProfiles()
    {
        await using var personal = await Hub.Start(Profile.Personal);
        await using var work = await Hub.Start(Profile.Work);
        using var home = new Pc(Profile.Personal);
        using var home2 = new Pc(Profile.Personal);
        using var office = new Pc(Profile.Work);
        var r = new Random(1);
        Work(home.Store, r, 120, "PINEAPPLE"); Work(home2.Store, r, 60, "PINEAPPLE"); Work(personal.Store, r, 30, "PINEAPPLE");
        Work(office.Store, r, 120, "STAPLER"); Work(work.Store, r, 30, "STAPLER");
        await Task.WhenAll(home.Join(personal), office.Join(work));
        await home2.Join(personal);
        await Copied(home, personal, "home"); await Copied(home2, personal, "home 2"); await Copied(office, work, "office");

        // Each is also pointed at the other's hub, with its own pairing: refused, and still nothing crosses.
        foreach (var (pc, wrong, right) in new[] { (home, work, personal), (office, personal, work) })
        {
            int own = right.Sync.Port;
            await pc.Sync.Stop();
            SyncPairingTests.Move(pc, wrong.Sync.Port);
            await pc.Stops(SyncCode.WrongHub, "the other profile's hub");
            SyncPairingTests.Move(pc, own);
            pc.Sync.Start();
            Work(pc.Store, r, 20, pc == home ? "PINEAPPLE" : "STAPLER");
            await Copied(pc, right, "back at its own hub");
        }
        foreach (var s in new[] { home.Store, home2.Store, personal.Store }) Check(Bytes(DirOf(s)) is var all && all.Contains("PINEAPPLE") && !all.Contains("STAPLER") && !all.Contains("markerWork"), "no Work word in a Personal folder");
        foreach (var s in new[] { office.Store, work.Store }) Check(Bytes(DirOf(s)) is var all && all.Contains("STAPLER") && !all.Contains("PINEAPPLE") && !all.Contains("markerPersonal"), "no Personal word in a Work folder");

        // The same with everything that's said written down.
        Side a = NewSide(Profile.Personal), b = NewSide(Profile.Personal, true), c = NewSide(Profile.Work), d = NewSide(Profile.Work, true);
        Work(a.Store, r, 50, "PINEAPPLE"); Work(c.Store, r, 50, "STAPLER");
        StringBuilder one = new(), two = new();
        Check((await Task.WhenAll(Talk(a, b, int.MaxValue, null, one), Talk(c, d, int.MaxValue, null, two))).All(x => x), "both profiles at once");
        Check(one.ToString().Contains("PINEAPPLE") && !one.ToString().Contains("STAPLER") && two.ToString().Contains("STAPLER") && !two.ToString().Contains("PINEAPPLE"), "nor in what's said");
        Close(a, b, c, d);
        Console.WriteLine("  Personal and Work side by side: nothing crossed.");
    }

    // A PC that was paired by the version before this one (database version 6): tracking starts by itself, then everything is copied.
    static async Task PairedBefore()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        Work(pc.Store, new Random(6), 80, "Old");
        await pc.Join(hub);
        await pc.Sync.Stop();
        await Until(() => !hub.Sync.IsConnected(pc.Device), "the session to end");
        // As version 6 left it: a confirmed pairing, no triggers, no ids, and a hub without a copy.
        pc.Store.StopTracking();
        var file = pc.Store.FilePath;
        foreach (var t in new[] { "projects", "tasks", "agents", "schedules", "needs_you", "orchestrator_messages" }) pc.Store.Db.Exec($"UPDATE {t} SET uid=NULL");
        foreach (var sql in new[] { "ALTER TABLE projects DROP COLUMN repo", "ALTER TABLE sync_binding DROP COLUMN bound_profile_id", "ALTER TABLE sync_binding DROP COLUMN used_to", "ALTER TABLE sync_binding DROP COLUMN known_to",
            "ALTER TABLE sync_binding DROP COLUMN synced_at", "ALTER TABLE sync_binding DROP COLUMN chat_text", "ALTER TABLE chats DROP COLUMN sent_at", "DROP TABLE sync_self", "ALTER TABLE sync_binding DROP COLUMN chat_others", "ALTER TABLE sync_computers DROP COLUMN shares_text", "ALTER TABLE sync_computers DROP COLUMN allowed", "ALTER TABLE sync_binding DROP COLUMN control", "ALTER TABLE sync_computers DROP COLUMN control", "DROP TABLE sync_commands", "DROP TABLE sync_command_files", "DROP TABLE sync_command_results", "DROP TABLE sync_keys", "DROP TABLE owed_worktrees", "DROP TABLE task_dependencies", "PRAGMA user_version=6" }) pc.Store.Db.Exec(sql);
        pc.Store.Dispose();
        SyncReplica.Delete(SyncReplica.FileFor(pc.Store), Profile.Personal, hub.Sync.ProfileId);
        hub.Sync.Copies.Remove(G(pc.Device));

        pc.Store = new SkreetStore(file);
        Check(pc.Store.RecordsReady && !pc.Store.Tracking && pc.Store.Binding() is { Bound: true, Paired: true } row && row.BoundTo == hub.Sync.ProfileId && row.UsedTo == 4999, "it's still paired after the upgrade");
        pc.Restart();
        pc.Sync.Start();
        await Copied(pc, hub, "copied without pairing again");
        Check(pc.Store.Tracking && pc.Store.Binding().Synced != null, "tracking is on, and the last sync is saved");
    }

    // R7, and records of the hub itself. R5: all three make a task for a project of the same name while apart.
    static async Task TwoPcs()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var one = new Pc(Profile.Personal);
        using var two = new Pc(Profile.Personal);
        var r = new Random(7);
        Work(one.Store, r, 150, "One"); Work(two.Store, r, 30, "Two"); Work(hub.Store, r, 20, "Hub");
        await one.Join(hub);
        await two.Join(hub);
        SyncReplica Copy(Pc pc) => SyncReplica.Open(SyncReplica.FileFor(pc.Store), Profile.Personal, hub.Sync.ProfileId);
        async Task Everywhere(string what)
        {
            await Copied(one, hub, what); await Copied(two, hub, what);
            using SyncReplica a = Copy(one), b = Copy(two);
            await Until(() => Same(Of(one.Store, one.Device), Of(b, one.Device)) && Same(Of(two.Store, two.Device), Of(a, two.Device)) && Same(Of(hub.Store, hub.Device), Of(a, hub.Device)) && Same(Of(hub.Store, hub.Device), Of(b, hub.Device)), what + ": the PCs have each other's");
            Check(!a.Owners().Contains(G(one.Device)) && !b.Owners().Contains(G(two.Device)), "nobody holds a copy of itself");
        }
        await Everywhere("at first");

        // Two is away; one starts its list over, so the hub gets a new snapshot, and more changes.
        await two.Sync.Stop();
        await one.Sync.Stop();
        one.Store.StopTracking();
        Work(one.Store, r, 80, "Meanwhile");
        one.Sync.Start();
        await Copied(one, hub, "one's second snapshot");
        Work(one.Store, r, 40, "After");
        string folder = Path.Combine(root, "shared", "repo");
        var here = one.Store.CreateTask(one.Store.ProjectFor(folder), "Same project");
        var there = two.Store.CreateTask(two.Store.ProjectFor(folder), "Same project");
        var hubs = hub.Store.CreateTask(hub.Store.ProjectFor(folder), "Same project");
        Check(new[] { here.Key, there.Key, hubs.Key }.SequenceEqual(new[] { "REP-001", "REP-10001", "REP-5001" }), $"each has its own numbers: {here.Key}, {there.Key}, {hubs.Key}");
        two.Sync.Start();
        await Everywhere("after being away");

        // R4 in the real thing: what's in the copies isn't in anyone's own database.
        Check(one.Store.TaskIdForKey(there.Key) == null && hub.Store.TaskIdForKey(here.Key) == null && one.Store.ListTasks(false).All(t => t.Key != hubs.Key), "a copied task isn't a task here");

        // One leaves: its copies go from the hub and from the other PC.
        Check(hub.Sync.Remove(one.Device), "removed");
        using (var b = Copy(two)) await Until(() => !b.Owners().Contains(G(one.Device)), "the other PC lets go of its copy too");
        Check(!hub.Sync.Copies.Owners().Contains(G(one.Device)) && hub.Store.Tracking, "and the hub has none");
        await Until(() => one.Sync.Status is { State: SyncState.Stopped, Code: SyncCode.Unpaired }, "the removed PC stops");
        Check(one.Store.ListTasks(false).Count > 0, "with its own tasks as they were");
        Check(hub.Sync.Remove(two.Device) && !hub.Store.Tracking, "a hub without PCs lists no changes");
    }

    // R3 with everything: skreetos.db put back from a backup, then more changes than it had missed.
    static async Task RestoredBackup()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        var folder = Path.Combine(root, "restored");
        string New(string title) => pc.Store.CreateTask(pc.Store.ProjectFor(folder), title).Key;
        await pc.Join(hub);
        New("Kept");
        await Copied(pc, hub, "before");
        await pc.Sync.Stop();
        var backup = pc.Store.FilePath + ".backup";
        DbBackup.Run(pc.Store.FilePath, backup, overwrite: false);
        pc.Sync.Start();
        var lost = New("Lost with the restore");
        await Copied(pc, hub, "after the backup");
        Check(Of(hub.Sync.Copies, pc.Device).Values.Any(v => v.Contains(lost)), "the hub knows the later task");

        await pc.Sync.Stop();
        var file = pc.Store.FilePath;
        pc.Store.Dispose();
        foreach (var end in new[] { "-wal", "-shm" }) File.Delete(file + end);
        File.Copy(backup, file, true);
        pc.Store = new SkreetStore(file);
        Work(pc.Store, new Random(3), 60, "Again");
        pc.Restart();
        pc.Sync.Start();
        await Copied(pc, hub, "after the restore");
        Check(!Of(hub.Sync.Copies, pc.Device).Values.Any(v => v.Contains("Lost with")), "what the owner no longer has is gone from the copy");
        var next = New("Next");
        Check(next != lost && string.CompareOrdinal(next, lost) > 0, $"a number the hub has seen isn't used again: {next} after {lost}");
    }

    // Unpairing: no copy stays on either side, no change is listed any more, and nothing of the PC's own is touched.
    static async Task Leaving()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        Work(pc.Store, new Random(4), 60, "GONEWORD"); Work(hub.Store, new Random(5), 20, "HUBWORD");
        await pc.Join(hub);
        await Copied(pc, hub, "copied");
        var file = SyncReplica.FileFor(pc.Store);
        await Until(() => Bytes(Path.GetDirectoryName(file)).Contains("HUBWORD"), "the hub's records are here");
        int tasks = pc.Store.ListTasks(false).Count;
        Check(await pc.Sync.Unpair(), "unpaired");
        Check(!File.Exists(file) && !File.Exists(file + "-wal") && !pc.Store.Tracking && pc.Store.Position() == null, "the PC's copies and its list of changes are gone");
        Check(!Bytes(DirOf(pc.Store)).Contains("HUBWORD") && pc.Store.ListTasks(false).Count == tasks, "its own tasks aren't");
        Check(!Bytes(DirOf(hub.Store)).Contains("GONEWORD"), "nothing of the PC is left in the hub's files");

        // Without the hub, and closed in the middle: the next start tidies up.
        await pc.Join(hub);
        await Copied(pc, hub, "again");
        await hub.Sync.StopAsync();
        Check(!await pc.Sync.Unpair() && !File.Exists(file), "the copies go also when the hub can't be reached");
        SyncReplica.Open(file, Profile.Personal, hub.Sync.ProfileId).Dispose();
        pc.Store.StartTracking();
        pc.Restart();
        pc.Sync.Start();
        await Until(() => !File.Exists(file) && !pc.Store.Tracking, "left over from unpairing");

        // --remove-pc while PCs can't connect.
        hub.Sync.Dispose();
        Check(SyncHub.Remove(hub.Store, pc.Device) && !Bytes(DirOf(hub.Store)).Contains("GONEWORD"), "removing works without the port too");
        await hub.Restart();
    }

    // R11's second half: a new hub for two PCs, in the other order.
    static async Task ReplaceHub()
    {
        await using var old = await Hub.Start(Profile.Personal);
        await using var next = await Hub.Start(Profile.Personal);
        await using var work = await Hub.Start(Profile.Work);
        using var one = new Pc(Profile.Personal);
        using var two = new Pc(Profile.Personal);
        await one.Join(old); await two.Join(old);
        var folder = Path.Combine(root, "numbers");
        var keys = new List<string>();
        void Make(params SkreetStore[] stores) { foreach (var s in stores) for (int i = 0; i < 3; i++) keys.Add(s.CreateTask(s.ProjectFor(folder), "x").Key); }
        Make(one.Store, two.Store, old.Store);
        await Copied(one, old, "with the old hub");

        async Task Refused(Task pairing, string code, string what)
        {
            try { await pairing; }
            catch (SyncRefusedException ex) { Check(ex.Code == code, what + ": " + ex.Code); return; }
            throw new InvalidOperationException("Sync records: not refused: " + what);
        }
        string Kept() => JsonSerializer.Serialize(one.Copy) + one.Vault.Token + one.Store.Binding().Binding;
        var before = Kept();
        await Refused(one.Sync.Pair(next.Link()), SyncCode.ProfileReplaced, "another hub without choosing Replace");
        await Refused(one.Sync.Pair(work.Link(), replace: true), SyncCode.ProfileMismatch, "a hub of the other kind can't replace it");
        await Refused(one.Sync.Pair(old.Link(), replace: true), SyncCode.AlreadyPaired, "the same hub isn't a replacement");
        await Refused(one.Sync.Pair("nothing", replace: true), SyncCode.BadLink, "a broken link");
        Check(one.Sync.Status.State == SyncState.Connected && Kept() == before, "refusals leave the old pairing as it was");

        // Chosen, then not confirmed: still bound to the old one, and to nothing new.
        await two.Sync.Pair(next.Link(), replace: true);
        Check(!File.Exists(SyncReplica.FileFor(two.Store)) && old.Store.Computers().Count == 1, "the old hub was told and the copies are gone");
        await two.Sync.Unpair();
        Check(two.Store.Binding() is { Paired: false, Bound: true } back && back.BoundTo == old.Sync.ProfileId && next.Store.Computers().Count == 0, "Cancel leaves it bound to the hub it had");

        foreach (var pc in new[] { two, one })
        {
            await pc.Sync.Pair(next.Link(), replace: true);
            await pc.Sync.Confirm();
            await Copied(pc, next, "with the new hub");
        }
        Check(one.Store.Binding() is { Bound: true } row && row.BoundTo == next.Sync.ProfileId && old.Store.Computers().Count == 0, "bound to the new one now");
        await Refused(one.Sync.Pair(old.Link()), SyncCode.ProfileReplaced, "and not to the old one");
        Make(one.Store, two.Store, next.Store);
        Check(keys.Distinct().Count() == keys.Count, "no key is used twice: " + string.Join(" ", keys));
    }

    // The hub updates later than the PC: nothing is sent, the PC says why, and it goes on by itself.
    static async Task OlderHub()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        int port = hub.Sync.Port;
        await hub.Restart(port, "1.0");
        await pc.Join(hub);
        await Task.Delay(150);
        Check(!pc.Sync.Status.UpToDate && pc.Sync.Status.Message?.Contains("older version") == true && hub.Sync.Copies.Position(G(pc.Device)) == null, "an older hub gets nothing: " + pc.Sync.Status);
        await hub.Restart(port);
        await Copied(pc, hub, "after the hub's update");
    }

    // A hub that can't save (a full disk): nothing is acknowledged, the PC says so, and it all arrives later.
    static async Task HubTrouble()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await Copied(pc, hub, "at first");
        using (var other = new SqliteDb(SyncReplica.FileFor(hub.Store)))
        {
            other.Exec("CREATE TRIGGER full BEFORE INSERT ON records BEGIN SELECT RAISE(ABORT, 'database or disk is full'); END");
            var position = hub.Sync.Copies.Position(G(pc.Device));
            pc.Store.CreateTask(pc.Store.ProjectFor(Path.Combine(root, "full")), "Waits");
            await Until(() => pc.Sync.Status.Message?.Contains("disk may be full") == true, "the PC says what's wrong: " + pc.Sync.Status);
            Check(pc.Sync.Status.Synced != null && hub.Sync.Copies.Position(G(pc.Device)) == position, "with the last sync; nothing counts as saved");
            other.Exec("DROP TRIGGER full");
        }
        await Copied(pc, hub, "once there's room");
    }

    // 6.3: nearly out of numbers, the PC gets another block, once.
    static async Task MoreNumbers()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        var folder = Path.Combine(root, "many");
        pc.Store.CreateTask(pc.Store.ProjectFor(folder), "First");
        pc.Store.Db.Exec("UPDATE projects SET next_number=4950 WHERE prefix='MAN'");
        Check(pc.Store.CreateTask(pc.Store.ProjectFor(folder), "Near the end").Key == "MAN-4950", "the block it has");
        await Until(() => pc.Store.Binding().Block.Start == 10001, "another block: " + pc.Store.Binding().Block);
        Check(pc.Store.CreateTask(pc.Store.ProjectFor(folder), "In the next").Key == "MAN-10001" && hub.Store.Computers().Single().Block == pc.Store.Binding().Block, "both know it");
        await Task.Delay(200);
        Check(hub.Store.Computers().Single().Block.Start == 10001, "only one");
        await Until(() => Shown(hub.Sync.Copies, pc.Device) == 10001, "its own record shows it without connecting again: " + Shown(hub.Sync.Copies, pc.Device));

        // The hub goes on in another block by itself.
        hub.Store.CreateTask(hub.Store.ProjectFor(folder), "Hub");
        hub.Store.Db.Exec("UPDATE projects SET next_number=10000 WHERE prefix='MAN'");
        Check(hub.Store.CreateTask(hub.Store.ProjectFor(folder), "Hub's next").Key == "MAN-15001", "the hub's next block");
        using var there = SyncReplica.Open(SyncReplica.FileFor(pc.Store), Profile.Personal, hub.Sync.ProfileId);
        await Until(() => Shown(there, hub.Device) == 15001, "and the hub's record shows its own: " + Shown(there, hub.Device));
    }

    static int? Shown(SyncReplica copy, string device) => copy.Records(G(device)).Select(r => r.Body).OfType<SyncComputer>().SingleOrDefault()?.KeyBlock?.Start;

    // ---------------- found in review ----------------
    // One step of a session: the next batch, or a whole snapshot. False when there was nothing.
    static bool Step(SyncReplica copy, ISyncSource from)
    {
        var o = from.Owner;
        if (from.After(copy.Position(o), copy.Seen(o)) is SyncBatch batch)
        {
            if (batch.To == batch.From) return false;
            copy.Apply(o, batch, DateTime.UtcNow);
            return true;
        }
        Whole(copy, from);
        return true;
    }

    static void Whole(SyncReplica copy, ISyncSource from, Action during = null)
    {
        var s = from.Snapshot();
        var id = SkreetStore.NewUid();
        copy.BeginSnapshot(from.Owner, id, s.At);
        during?.Invoke();
        long n = 0;
        foreach (var part in s.Parts) { copy.AddToSnapshot(from.Owner, id, part); n += part.Count; }
        copy.EndSnapshot(from.Owner, id, n, DateTime.UtcNow, s.Seen());
    }

    // R3 at the worst moment: the copy ends at a change the backup has too, but its records are newer. Also at a PC that has them from the hub.
    static void RestoredInTheMiddle()
    {
        foreach (var snapshot in new[] { false, true })
            foreach (var relayed in new[] { false, true })
            {
                Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, true), far = NewSide(Profile.Personal);
                var me = G(pc.Device);
                var own = new SyncOwner(pc.Store, me);
                long project = pc.Store.ProjectFor(Path.Combine(root, "middle"));
                var ids = Enumerable.Range(0, 230).Select(i => pc.Store.CreateTask(project, "Task " + i).Id).ToList();
                void Pass(bool all) { while (relayed && Step(far.Copies, hub.Copies.Source(me)) && all) { } }
                while (Step(hub.Copies, own)) { }
                Pass(true);

                var backup = pc.Store.FilePath + ".backup";
                void Save() => DbBackup.Run(pc.Store.FilePath, backup, overwrite: false);
                if (snapshot)
                {
                    // Changed and deleted after the snapshot's place, before they were read; the line breaks right after its end.
                    Save();
                    Whole(hub.Copies, own, () => { pc.Store.Rename(ids[3], "Newer"); pc.Store.Db.Exec("DELETE FROM tasks WHERE id=?", ids[4]); });
                }
                else
                {
                    // The first change comes again after 200 others, so the first batch ends before its newest one.
                    pc.Store.Rename(ids[0], "In the backup");
                    foreach (var id in ids.Skip(1).Take(200)) pc.Store.Rename(id, "Changed " + id);
                    Save();
                    pc.Store.Rename(ids[0], "Newer");
                    Step(hub.Copies, own);
                }
                Pass(false);
                var file = pc.Store.FilePath;
                pc.Store.Dispose();
                foreach (var end in new[] { "-wal", "-shm" }) File.Delete(file + end);
                File.Copy(backup, file, true);
                pc.Store = new SkreetStore(file);
                own = new SyncOwner(pc.Store, me);
                while (Step(hub.Copies, own)) { }
                Pass(true);
                string what = $"after a restore in the middle of {(snapshot ? "a snapshot" : "batches")}";
                Check(Same(Of(pc.Store, pc.Device), Of(hub.Copies, pc.Device)), what + ": the hub");
                Check(!relayed || Same(Of(pc.Store, pc.Device), Of(far.Copies, pc.Device)), what + ": the other PC");
                Close(pc, hub, far);
            }
    }

    // A batch in the middle of a snapshot of the same owner: what was saved and acknowledged isn't put back by the snapshot's end.
    static void SnapshotAndBatch()
    {
        Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, true);
        var own = new SyncOwner(pc.Store, G(pc.Device));
        long project = pc.Store.ProjectFor(Path.Combine(root, "mixed"));
        pc.Store.CreateTask(project, "One");
        while (Step(hub.Copies, own)) { }
        bool refused = false;
        try { Whole(hub.Copies, own, () => { pc.Store.CreateTask(project, "Two"); Step(hub.Copies, own); }); }
        catch (SyncTroubleException) { refused = true; }
        Check(refused && Same(Of(pc.Store, pc.Device), Of(hub.Copies, pc.Device)), "the older snapshot doesn't count any more");
        Close(pc, hub);
    }

    // What was seen but hasn't come yet has a place in the hub's list, further on than its copy. It's not where the copy ends.
    static void SeenFurtherOn()
    {
        Side hub = NewSide(Profile.Personal, true);
        var owner = Guid.NewGuid();
        SyncPosition P(long rev) => new(rev, SkreetStore.NewUid());
        SyncPosition start = P(10), seen = P(600), end = P(400);
        var now = DateTime.UtcNow;
        var id = SkreetStore.NewUid();
        hub.Copies.BeginSnapshot(owner, id, start);
        hub.Copies.EndSnapshot(owner, id, 0, now.AddDays(-40), seen);
        var source = hub.Copies.Source(owner);
        Check(source.After(seen, seen) is { Records.Count: 0 } wait && wait.To == seen, "someone who is further than a restored hub waits for it");
        hub.Copies.Apply(owner, new SyncBatch(start, end, [], P(800)), now);
        Check(source.After(end, hub.Copies.Seen(owner)) is { Records.Count: 0 } none && none.To == end, "an old place further on doesn't push out the end of the copy");
        Close(hub);
    }

    // The first copy breaks off, and the PC goes back to a backup: the numbers that were in it are still taken.
    static void BrokenFirstCopy()
    {
        Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, true);
        pc.Store.CreateTask(pc.Store.ProjectFor(Path.Combine(root, "broken")), "One");
        try { Whole(hub.Copies, new HalfOwner(new SyncOwner(pc.Store, G(pc.Device)))); } catch (IOException) { }
        Check(hub.Copies.Position(G(pc.Device)) == null && hub.Store.HighestIn(new SyncKeyBlock(1, 4999), hub.Copies.HighestKeys()).GetValueOrDefault("BRO") == 1, "a number from half a copy counts");
        Close(pc, hub);
    }
    // Everything but the end.
    sealed class HalfOwner(ISyncSource whole) : ISyncSource
    {
        public Guid Owner => whole.Owner;
        public SyncBatch After(SyncPosition p, SyncPosition seen = null) => null;
        public SyncSnapshot Snapshot() { var s = whole.Snapshot(); return s with { Seen = () => throw new IOException("cut") }; }
    }

    // Only prefixes that can be right, and never so many that a message gets too large.
    static void TakenNumbers()
    {
        Side hub = NewSide(Profile.Personal, true);
        IEnumerable<KeyValuePair<string, long>> Many()
        {
            for (char a = 'A'; a <= 'Z'; a++) for (char b = 'A'; b <= 'Z'; b++) for (char c = 'A'; c <= 'Z'; c++) yield return new($"{a}{b}{c}", 7);
        }
        var taken = hub.Store.HighestIn(new SyncKeyBlock(1, 4999), new KeyValuePair<string, long>[] { new(new string('X', 5000), 5), new("a-b", 5), new("OK", 5), new("OK", 6000) }.Concat(Many()));
        Check(taken["OK"] == 5 && taken.Keys.All(k => k.Length is 2 or 3) && JsonSerializer.Serialize(taken).Length < 60_000, $"{taken.Count} prefixes");

        // A copy that makes no sense says nothing, instead of stopping Unpair.
        var file = SyncReplica.FileFor(hub.Store);
        var id = SkreetStore.NewUid();
        hub.Copies.BeginSnapshot(Guid.NewGuid(), id, new(1, SkreetStore.NewUid()));
        using (var other = new SqliteDb(file)) other.Exec("INSERT INTO records(owner, type, uid, rev, change_id, data) VALUES('x', 'computer', 'x', 1, 'x', 'null')");
        Check(SyncReplica.HighestNumber(file, Profile.Personal) == 0, "a computer without anything in it");
        Close(hub);
    }

    // A worktree here whose repository is in the other profile's folder: git isn't asked for that one's address.
    static void BesideGit()
    {
        if (!Git.Available) return;
        var before = Platform.Home;
        var side = NewSide(Profile.Personal);
        try
        {
            Platform.UseHome(Directory.CreateDirectory(Path.Combine(root, "stand-in home")).FullName);
            var foreign = Directory.CreateDirectory(Path.Combine(Platform.DataDirOf(Profiles.Other(Profiles.Current)), "repo")).FullName;
            var here = Path.Combine(root, "linked worktree");
            void Do(params string[] args) { var r = Git.Run(foreign, args); Check(r.Ok, "git " + args[0] + ": " + r.Message); }
            Do("init", "-q");
            Do("-c", "user.name=Test", "-c", "user.email=test@host.test", "commit", "-q", "--allow-empty", "-m", "x");
            Do("remote", "add", "origin", "https://host.test/foreign/repo");
            Do("worktree", "add", "-q", "-b", "side", here);
            Check(Profiles.Refusal(here) == null && Profiles.Refusal(foreign) != null, "only the repository is the other profile's");
            long id = side.Store.ProjectFor(here);
            side.Store.Db.Exec("UPDATE projects SET folder=? WHERE id=?", here, id);
            new SyncOwner(side.Store, G(side.Device)).RefreshRepos();
            Check(side.Store.Db.Scalar("SELECT repo FROM projects WHERE id=?", id) == null, "its address isn't read");
        }
        finally { Platform.UseHome(before); Close(side); }
    }

    // What a paired computer may not do to the memory of the other, or to what's passed on.
    static async Task TooMuch()
    {
        Side pc = NewSide(Profile.Personal), hub = NewSide(Profile.Personal, true);
        var own = new SyncOwner(pc.Store, G(pc.Device));
        pc.Store.CreateTask(pc.Store.ProjectFor(Path.Combine(root, "much")), "One");
        Whole(hub.Copies, own);
        var at = hub.Copies.Position(G(pc.Device));
        object Place(SyncPosition p) => new { rev = p.Rev, changeId = p.ChangeId };
        SyncFlow Flow(Func<object, Task> send) => new(LineProfile, hub.Copies, (m, _) => send(m)) { Own = new SyncOwner(hub.Store, G(hub.Device)), Writing = (_, write) => write() };
        // Compact as it arrives, six times as large when written by this program: it could never be sent on.
        var to = new SyncPosition(at.Rev + 1, SkreetStore.NewUid());
        var text = JsonSerializer.Serialize(new { type = "changes", owner = pc.Device, from = Place(at), to = Place(to), records = new[] { new { type = "chat", uid = Guid.NewGuid(), owner = G(pc.Device), rev = to.Rev, changeId = G(to.ChangeId), deleted = false,
            data = new { name = "LONGNAME", created = DateTime.UtcNow, lastActive = DateTime.UtcNow } } } }, JsonSerializerOptions.Web).Replace("LONGNAME", new string('é', 200_000));
        var flow = Flow(_ => Task.CompletedTask);
        string code = null;
        try { flow.Take(JsonDocument.Parse(text).RootElement.Clone()); } catch (SyncRefusedException ex) { code = ex.Code; }
        Check(code == SyncCode.Malformed && hub.Copies.Position(G(pc.Device)) == at, "a record that is too large to pass on isn't taken");

        // The same batch over and over, and nobody listens to the answers.
        var again = JsonSerializer.SerializeToElement(new { type = "changes", owner = pc.Device, from = Place(at), to = Place(at), records = Array.Empty<object>() }, JsonSerializerOptions.Web);
        code = null;
        int taken = 0;
        try { for (; taken < SyncFlow.MostAnswers * 2; taken++) flow.Take(again); } catch (SyncRefusedException ex) { code = ex.Code; }
        Check(code == SyncCode.Malformed && taken == SyncFlow.MostAnswers, $"answers don't pile up: {code} after {taken}");
        Close(pc, hub);
        await Task.CompletedTask;
    }

    // Many connections of one PC at once: one stays, and removing the PC ends that one too.
    static async Task OneSession()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await pc.Sync.Stop();
        for (int round = 0; round < 4; round++)
        {
            var open = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                var ws = await SyncPairingTests.Open(hub, pc.Vault.Token);
                await ws.Send(SyncPairingTests.Hello(hub, pc.Device), default);
                await ws.Receive(TimeSpan.FromSeconds(10), default);
                await ws.Send(new { type = "ready", profileId = hub.Sync.ProfileId }, default);
                return ws;
            })));
            var ended = open.Select(ws => Task.Run(async () => { try { while (await ws.Receive(default) != null) { } } catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException) { } })).ToList();
            await Until(() => ended.Count(t => t.IsCompleted) == 7, "seven of eight end: " + ended.Count(t => t.IsCompleted));
            await Task.Delay(50);
            Check(ended.Count(t => t.IsCompleted) == 7 && hub.Sync.IsConnected(pc.Device), "one stays");
            if (round < 3) { foreach (var ws in open) ws.Dispose(); continue; }
            hub.Sync.Remove(pc.Device);
            await Until(() => ended.All(t => t.IsCompleted), "removing the PC ends the last one");
            foreach (var ws in open) ws.Dispose();
        }
    }

    // The hub's file turns out damaged through one PC. The other one, connected and with nothing new, sends its records again as well.
    static async Task DamagedWhileIdle()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var one = new Pc(Profile.Personal);
        using var two = new Pc(Profile.Personal);
        Work(one.Store, new Random(12), 30, "One"); Work(two.Store, new Random(13), 30, "Two");
        await one.Join(hub); await two.Join(hub);
        await Copied(one, hub, "one"); await Copied(two, hub, "two");
        using (var other = new SqliteDb(SyncReplica.FileFor(hub.Store))) other.Exec("UPDATE records SET data='{' WHERE owner=?", one.Device);
        bool noticed = false;
        try { hub.Sync.Copies.Records(G(one.Device)); } catch (SyncTroubleException) { noticed = true; }
        Check(noticed, "the damage is noticed");
        async Task Back(Pc pc, string what) => await Until(() => Same(Of(pc.Store, pc.Device), Of(hub.Sync.Copies, pc.Device)), what + " is copied again: " + pc.Sync.Status);
        await Back(one, "one"); await Back(two, "two");
    }

    // Getting ready to send doesn't wait for git, and looking up addresses can be stopped.
    static void SlowGit()
    {
        var side = NewSide(Profile.Personal);
        side.Store.ProjectFor(Path.Combine(root, "not there"));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        bool stopped = false;
        try { new SyncOwner(side.Store, G(side.Device)).RefreshRepos(stop.Token); } catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "looking up addresses can be stopped");
        if (Git.Available)
        {
            var repo = Directory.CreateDirectory(Path.Combine(root, "with address")).FullName;
            Check(Git.Run(repo, "init", "-q").Ok && Git.Run(repo, "remote", "add", "origin", "https://host.test/me/app").Ok, "a repository");
            long id = side.Store.ProjectFor(repo);
            var own = new SyncOwner(side.Store, G(side.Device));
            own.Prepare(new SyncComputer("Test", "windows", "1", null, null));
            Check(side.Store.Db.Scalar("SELECT repo FROM projects WHERE id=?", id) == null, "getting ready asks git nothing");
            own.RefreshRepos();
            Check((string)side.Store.Db.Scalar("SELECT repo FROM projects WHERE id=?", id) == "host.test/me/app", "that's a step of its own");
        }
        Close(side);
    }

    // A project that points into the other profile's folder: neither where it is nor its address is read or sent.
    static async Task OtherProfilesFolder()
    {
        var side = NewSide(Profile.Personal);
        var foreign = Path.Combine(Platform.DataDirOf(Profiles.Other(Profiles.Current)), "FOREIGNFOLDER");   // only named: nothing is made there
        long id = side.Store.ProjectFor(Path.Combine(root, "own"));
        side.Store.Db.Exec("UPDATE projects SET folder=?, repo='host.test/foreign/repo' WHERE id=?", foreign, id);
        var own = new SyncOwner(side.Store, G(side.Device));
        string Sent() => string.Join("\n", own.Snapshot().Parts.SelectMany(p => p).Select(SyncWire.Data));
        Check(!Sent().Contains("FOREIGNFOLDER") && !Sent().Contains("foreign/repo"), "not sent, also when it was looked up earlier");
        own.RefreshRepos();
        Check(side.Store.Db.Scalar("SELECT repo FROM projects WHERE id=?", id) == null, "and the address is forgotten");
        Close(side);
        await Task.CompletedTask;
    }

    // The hub had tasks before the first PC came. That PC has the first block, where those numbers are.
    static async Task HubHadNumbers()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        var folder = Path.Combine(root, "earlier");
        var keys = Enumerable.Range(0, 3).Select(_ => hub.Store.CreateTask(hub.Store.ProjectFor(folder), "Hub").Key).ToList();
        await pc.Join(hub);
        keys.Add(pc.Store.CreateTask(pc.Store.ProjectFor(folder), "PC").Key);
        // Another PC, with a task made the moment it's paired, before anything was copied.
        await using var second = await Hub.Start(Profile.Personal);
        using var quick = new Pc(Profile.Personal);
        second.Store.CreateTask(second.Store.ProjectFor(folder), "Hub");
        await quick.Sync.Pair(second.Link());
        var confirmed = quick.Sync.Confirm();
        await Until(() => quick.Store.Binding().Binding.Confirmed, "confirmed");
        Check(quick.Store.CreateTask(quick.Store.ProjectFor(folder), "PC").Key == "EAR-002", "it knows from the start which are taken");
        await confirmed;
        keys.Add(hub.Store.CreateTask(hub.Store.ProjectFor(folder), "Hub").Key);
        Check(keys[3] == "EAR-004" && keys.Distinct().Count() == 5, "the PC goes on above the hub's: " + string.Join(" ", keys));
    }

    // R11 with three PCs, each making tasks as soon as it has the new hub, in every order.
    static async Task ThreePcsNewHub()
    {
        foreach (var order in new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } })
        {
            await using var old = await Hub.Start(Profile.Personal);
            await using var next = await Hub.Start(Profile.Personal);
            var pcs = Enumerable.Range(0, 3).Select(_ => new Pc(Profile.Personal)).ToArray();
            try
            {
                var folder = Path.Combine(root, "three");
                var keys = new List<string>();
                void Make(params SkreetStore[] stores) { foreach (var s in stores) for (int i = 0; i < 2; i++) keys.Add(s.CreateTask(s.ProjectFor(folder), "x").Key); }
                foreach (var pc in pcs) await pc.Join(old);
                Make(pcs.Select(p => p.Store).Append(old.Store).ToArray());
                foreach (var pc in pcs)
                    using (var copy = SyncReplica.Open(SyncReplica.FileFor(pc.Store), Profile.Personal, old.Sync.ProfileId))
                        await Until(() => pcs.Where(p => p != pc).All(p => Same(Of(p.Store, p.Device), Of(copy, p.Device))), "each knows the others");
                foreach (int i in order)
                {
                    await pcs[i].Sync.Pair(next.Link(), replace: true);
                    await pcs[i].Sync.Confirm();
                    await Copied(pcs[i], next, "with the new hub");
                    Make(pcs[i].Store, next.Store);
                }
                Make(pcs.Select(p => p.Store).Append(next.Store).ToArray());
                Check(keys.Distinct().Count() == keys.Count, "no key twice with three PCs: " + string.Join(" ", keys));
            }
            finally { foreach (var pc in pcs) pc.Dispose(); }
        }
    }

    // A computer that left the old hub, and whose copies are gone everywhere, still had its numbers.
    static async Task LeftBefore()
    {
        await using var old = await Hub.Start(Profile.Personal);
        await using var next = await Hub.Start(Profile.Personal);
        using var one = new Pc(Profile.Personal);
        using var two = new Pc(Profile.Personal);
        using var three = new Pc(Profile.Personal);
        foreach (var pc in new[] { one, two, three }) await pc.Join(old);
        var block = three.Store.Binding().Block;
        var file = SyncReplica.FileFor(one.Store);
        await Until(() => SyncReplica.HighestNumber(file, Profile.Personal) == block.End, "one knows the third one's block");
        await three.Sync.Unpair();
        await Until(() => one.Store.Binding().KnownTo == block.End && SyncReplica.HighestNumber(file, Profile.Personal) < block.End, "its copy goes, its numbers stay known");
        await one.Sync.Pair(next.Link(), replace: true);
        await one.Sync.Confirm();
        Check(one.Store.Binding().Block.Start > block.End && next.Store.Hub().Block.Start > block.End, "the new hub gives out none of them");
    }

    // The hub's own database put back from a backup: it has forgotten a block it gave out. That one stays its PC's.
    static async Task RestoredHub()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var one = new Pc(Profile.Personal);
        using var two = new Pc(Profile.Personal);
        using var three = new Pc(Profile.Personal);
        var folder = Path.Combine(root, "forgot");
        var keys = new List<string>();
        void Make(params Pc[] pcs) { foreach (var pc in pcs) for (int i = 0; i < 2; i++) keys.Add(pc.Store.CreateTask(pc.Store.ProjectFor(folder), "x").Key); }
        await one.Join(hub); await two.Join(hub);
        Make(one, two);
        await Copied(one, hub, "one"); await Copied(two, hub, "two");
        await one.Sync.Stop(); await two.Sync.Stop();
        var was = hub.Store.Hub();
        // As the backup has it: before "one" got a new block.
        var early = hub.Store.AnotherBlock(one.Device);   // and one before that, which has numbers too
        one.Store.SaveBlock(early);
        Make(one);
        var given = hub.Store.AnotherBlock(one.Device);
        one.Store.SaveBlock(given);
        Make(one);
        hub.Store.Db.Exec("UPDATE sync_hub SET next_block=?", was.NextBlock);
        hub.Store.Db.Exec("UPDATE sync_computers SET block_start=1, block_end=4999 WHERE device_id=?", one.Device);
        // "two" gets that same block before "one" is back.
        var twice = hub.Store.AnotherBlock(two.Device);
        Check(twice == early, "the restored hub gives it out again");
        two.Sync.Start();
        await Copied(two, hub, "two is back");
        Make(two);   // may repeat one: nobody could know yet
        keys = keys.Distinct().ToList();
        one.Sync.Start();
        await Copied(one, hub, "one is back");
        await Until(() => two.Store.Binding().Block != early, "two goes on in another block");
        Check(one.Store.Binding().Block == given && hub.Store.Computers().Single(c => c.DeviceId == one.Device).Block == given, "one keeps its own");
        await three.Join(hub);
        Make(one, two, three);
        Check(keys.Distinct().Count() == keys.Count && new[] { one, two, three }.Select(p => p.Store.Binding().Block.Start).Append(hub.Store.Hub().Block.Start).Distinct().Count() == 4, "no key twice from then on: " + string.Join(" ", keys));
    }

    // W3: while a lot is copied, or the hub talks nonsense or not at all, what the window does with the database stays quick.
    static async Task StaysQuick()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        var folder = Path.Combine(root, "large");
        long project = pc.Store.ProjectFor(folder);
        pc.Store.Db.InTransaction(() =>
        {
            var text = string.Concat(Enumerable.Repeat("Some words that make this prompt long. ", 60));
            for (int i = 0; i < 6000; i++)
                pc.Store.Db.Exec("INSERT INTO tasks(project_id, key, title, prompt, status, order_key, created_at, updated_at) VALUES(?,?,?,?,'Backlog','m',?,?)", project, "OLD-" + i, "Task " + i, text, DateTime.UtcNow, DateTime.UtcNow);
            return 0;
        });
        var slowest = TimeSpan.Zero;
        void Use()
        {
            var clock = Stopwatch.StartNew();
            pc.Store.SetPinned(1, true);
            pc.Store.Db.Scalar("SELECT COUNT(*) FROM tasks");
            pc.Store.Binding();
            if (clock.Elapsed > slowest) slowest = clock.Elapsed;
        }
        var total = Stopwatch.StartNew();
        await pc.Sync.Pair(hub.Link());
        await pc.Sync.Confirm();
        while (!pc.Sync.Status.UpToDate)
        {
            Use();
            await Task.Delay(5);
            if (total.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Sync records: a large first copy: " + pc.Sync.Status);
        }
        var took = total.Elapsed;
        await Copied(pc, hub, "6,000 tasks");
        Console.WriteLine($"  6,000 tasks copied in {took.TotalSeconds:0.0} s; the database never kept the window waiting longer than {slowest.TotalMilliseconds:0} ms.");
        Check(slowest < TimeSpan.FromSeconds(1), "the window waited " + slowest);
        await SyncPairingTests.BadHubs(pc, hub, Use);
        Check(slowest < TimeSpan.FromSeconds(1), "the window waited for a bad hub: " + slowest);
    }
}
